using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StarSensing.Core.Models;
using StarSensing.Core.Protos;
using StarSensing.Dashboard.Models;
using StarSensing.Dashboard.Services;

namespace StarSensing.Dashboard.ViewModels;

public enum LiveVisualizationMode
{
    Combined = 0,
    Motion = 1,
    RfStrength = 2,
    Zones = 3,
    Disturbances = 4
}

public enum LiveTimelineEventKind
{
    Motion,
    Zone,
    Anomaly,
    Disturbance,
    Connection,
    SourceSwitch
}

public sealed class LiveTimelineEvent
{
    public DateTimeOffset Timestamp { get; init; }
    public LiveTimelineEventKind Kind { get; init; }
    public string Category { get; init; } = "";
    public string Message { get; init; } = "";
    public string ColorHex { get; init; } = "#00F0D0";
    public string? ZoneId { get; init; }
    public string? Bssid { get; init; }
    public double Confidence { get; init; }
    public bool IsHistorical { get; init; }

    public string TimeText => Timestamp.LocalDateTime.ToString("HH:mm:ss");
    public string Provenance => IsHistorical ? "HISTORICAL" : "LIVE";
}

public sealed class LiveApMarker
{
    public string Bssid { get; init; } = "";
    public string Ssid { get; init; } = "";
    public int RssiDbm { get; init; }
    public double DistanceMeters { get; init; }
    public double BearingDeg { get; init; }
    public string BearingSource { get; init; } = "estimated";
    public string BearingSourceLabel { get; init; } = "ESTIMATED";
    public double EastM { get; init; }
    public double NorthM { get; init; }
    public double Variance { get; init; }
    public double MotionConfidence { get; init; }
    public int SignalQuality { get; init; }
    public int Channel { get; init; }
    public string Band { get; init; } = "";
    public bool IsFresh { get; init; }
    public bool IsAnomaly { get; init; }
    public long SampleAgeMs { get; init; }
    public string DisturbanceLabel { get; init; } = "STABLE";
    public string ColorHex { get; init; } = "#4C7DFF";
}

/// <summary>
/// ViewModel for the unified STAR_SENSING V3.5 Live Sensing Command Center.
/// Reuses existing shared services exclusively — never creates duplicate gRPC streams.
/// </summary>
public sealed partial class LiveSensingViewModel : ObservableObject, IDisposable
{
    public const int FloorSize = SpatialMemoryStore.GridSize;
    public const double MinViewportMeters = 0.5;
    public const double MaxViewportMeters = 50.0;
    public const double DefaultViewportMeters = 15.0;
    private const int DefaultApLimit = 20;
    private const int OnlineCutoffSeconds = 18;
    private const int MaxTrailSamples = 360;
    private const int MaxTimelineEvents = 120;

    private readonly NetworkFilterManager _filter;
    private readonly EnvironmentStreamService _envStream;
    private readonly MeasurementStreamService _measurementStream;
    private readonly BearingStoreService _bearingStore;
    private readonly CompassService _compass;
    private readonly SpatialMemoryStore _spatialMemory;
    private readonly SensingDataService _sensingData;
    private readonly TimeRangeService _timeRange;
    private readonly HistoricalTimelineService _timeline;
    private readonly DispatcherTimer _ageTimer;

    private readonly Dictionary<string, (double MotionPct, bool IsUncertain)> _prevZoneState = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _prevApRssi = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _seenDisturbanceIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<double> _recentConfidence = new();
    private readonly Dictionary<string, (double X, double Y)> _lastTrailZonePos = new(StringComparer.OrdinalIgnoreCase);
    private readonly SensingThresholdsConfig _thresholds;
    private readonly ActivitySequenceTracker _sequenceTracker;

    private long _trailSequence;
    private bool _disposed;
    private bool? _lastConnected;
    private string? _lastSource;
    private DateTimeOffset? _lastFreshUtc;
    private DateTimeOffset? _lastEnvUtc;
    private double _previousMotionPct;

    public double[,] SurfaceGrid { get; } = new double[FloorSize, FloorSize];
    public List<LiveApMarker> VisibleAps { get; } = new();
    public List<MotionTrailSample> MotionTrails { get; } = new();
    public IReadOnlyList<ActivityTransitionArc> ActivityTransitions => _sequenceTracker.ActiveArcs;
    public double ActivitySequenceExpirationSec => _sequenceTracker.TrailExpirationSeconds;

    public ObservableCollection<SpatialBlockZone> ActiveZones { get; } = new();
    public ObservableCollection<RfDisturbanceMsg> ActiveDisturbances { get; } = new();
    public ObservableCollection<SpatialHotspot> PersistentHotspots { get; } = new();
    public ObservableCollection<LiveTimelineEvent> TimelineEvents { get; } = new();

    public event Action? SurfaceUpdated;
    public event Action? SceneUpdated;
    public event Action? CameraResetRequested;
    public event Action? CameraFitRequested;

    public TimeRangeService TimeRange => _timeRange;
    public HistoricalTimelineService Timeline => _timeline;
    public BearingStoreService BearingStore => _bearingStore;
    public SpatialMemoryStore SpatialMemory => _spatialMemory;

    // ── Modes & Layer Toggles ──
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsModeCombined))]
    [NotifyPropertyChangedFor(nameof(IsModeMotion))]
    [NotifyPropertyChangedFor(nameof(IsModeRfStrength))]
    [NotifyPropertyChangedFor(nameof(IsModeZones))]
    [NotifyPropertyChangedFor(nameof(IsModeDisturbances))]
    [NotifyPropertyChangedFor(nameof(ModeDescription))]
    private LiveVisualizationMode _activeMode = LiveVisualizationMode.Combined;

    public bool IsModeCombined => ActiveMode == LiveVisualizationMode.Combined;
    public bool IsModeMotion => ActiveMode == LiveVisualizationMode.Motion;
    public bool IsModeRfStrength => ActiveMode == LiveVisualizationMode.RfStrength;
    public bool IsModeZones => ActiveMode == LiveVisualizationMode.Zones;
    public bool IsModeDisturbances => ActiveMode == LiveVisualizationMode.Disturbances;

    public string ModeDescription => ActiveMode switch
    {
        LiveVisualizationMode.Motion => "Motion confidence, intensity surface & fading activity trails",
        LiveVisualizationMode.RfStrength => "RSSI-derived strength field & calibrated AP bearings",
        LiveVisualizationMode.Zones => "Probabilistic activity zones, AP support & uncertainty halos",
        LiveVisualizationMode.Disturbances => "Persistent attenuation & possible environmental RF changes",
        _ => "AP markers, activity zones, motion surface & RF disturbances"
    };

    [ObservableProperty] private bool _showAps = true;
    [ObservableProperty] private bool _showZones = true;
    [ObservableProperty] private bool _showTrails = true;
    [ObservableProperty] private bool _showActivitySequence = true;
    [ObservableProperty] private bool _showDisturbances = true;
    [ObservableProperty] private double _viewportMeters = DefaultViewportMeters;
    [ObservableProperty] private double _confidenceThreshold = 0.05;
    [ObservableProperty] private double _trailDurationSeconds = 28.0;

    // ── Panel / Layout State ──
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IntelPanelWidth))]
    private bool _isIntelPanelExpanded = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IntelPanelWidth))]
    [NotifyPropertyChangedFor(nameof(TimelineVisibility))]
    [NotifyPropertyChangedFor(nameof(FullscreenButtonText))]
    private bool _isFullscreen;

    public GridLength IntelPanelWidth => (!IsFullscreen && IsIntelPanelExpanded) ? new GridLength(320) : new GridLength(0);
    public Visibility TimelineVisibility => IsFullscreen ? Visibility.Collapsed : Visibility.Visible;
    public string FullscreenButtonText => IsFullscreen ? "Exit Fullscreen" : "Fullscreen";

    // ── Selection State ──
    [ObservableProperty] private string? _selectedApBssid;
    [ObservableProperty] private string? _selectedZoneId;
    [ObservableProperty] private LiveTimelineEvent? _selectedTimelineEvent;
    [ObservableProperty] private bool _hasSelection;
    [ObservableProperty] private string _selectionTitle = "";
    [ObservableProperty] private string _selectionProvenance = "";
    [ObservableProperty] private string _selectionDetails = "";

    // ── Group 1: Motion Intelligence ──
    [ObservableProperty] private double _motionConfidencePct;
    [ObservableProperty] private string _motionConfidenceText = "NO DATA";
    [ObservableProperty] private string _activityClassification = "NO DATA";
    [ObservableProperty] private string _confidenceTrend = "—";
    [ObservableProperty] private string _detectionStatus = "WAITING FOR DATA";
    [ObservableProperty] private string _confidenceModeLabel = "Measured RF (rule)";
    [ObservableProperty] private bool _motionActive;

    // ── Group 2: Spatial Activity ──
    [ObservableProperty] private int _activeZoneCount;
    [ObservableProperty] private string _topZoneSummary = "NO ACTIVE ZONES";
    [ObservableProperty] private string _topZoneSupportText = "N/A";
    [ObservableProperty] private string _locationStatus = "LOCATION UNCERTAIN";
    [ObservableProperty] private bool _isLocationUncertain = true;

    // ── Group 3: ML Inference ──
    [ObservableProperty] private string _mlSourceText = "N/A";
    [ObservableProperty] private bool _isPythonActive;
    [ObservableProperty] private string _lstmScoreText = "N/A";
    [ObservableProperty] private string _cnnScoreText = "N/A";
    [ObservableProperty] private string _stabilityIndexText = "N/A";
    [ObservableProperty] private string _modelHealthText = "MODEL UNAVAILABLE";
    [ObservableProperty] private string _modelHealthLstm = "Unavailable";
    [ObservableProperty] private string _modelHealthCnn = "Unavailable";
    [ObservableProperty] private string _modelHealthSpatial = "Unavailable";
    [ObservableProperty] private string _modelHealthMotionMl = "Unavailable";
    [ObservableProperty] private string _modelVersionText = "N/A";

    // ── Group 4: RF Disturbances ──
    [ObservableProperty] private int _activeDisturbanceCount;
    [ObservableProperty] private int _persistentAttenuationCount;
    [ObservableProperty] private string _disturbanceSummary = "INSUFFICIENT EVIDENCE";
    [ObservableProperty] private string _disturbanceConfidenceText = "N/A";

    // ── Group 5: Sensor Health ──
    [ObservableProperty] private string _engineStateText = "CONNECTING";
    [ObservableProperty] private bool _isEngineOnline;
    [ObservableProperty] private string _effectiveRateText = "N/A";
    [ObservableProperty] private string _lastFreshText = "N/A";
    [ObservableProperty] private string _freshCachedText = "0 fresh / 0 cached";
    [ObservableProperty] private string _dataAgeText = "NO DATA";
    [ObservableProperty] private string _compassStatusText = "N/A";
    [ObservableProperty] private double _northOffsetDeg;
    [ObservableProperty] private string _apCapStatusText = "Top 20 online (0 / 0)";
    [ObservableProperty] private string _timelineHintText = "Live events stream automatically · Switch to History for SQL replay";
    [ObservableProperty] private string _provenanceBanner = "LIVE · MEASURED / ESTIMATED / CALIBRATED";

    public string ViewportRangeText => ViewportMeters < 1.0
        ? $"{ViewportMeters * 100:F0} cm"
        : $"{ViewportMeters:F1} m";

    public LiveSensingViewModel(
        NetworkFilterManager filter,
        EnvironmentStreamService envStream,
        MeasurementStreamService measurementStream,
        BearingStoreService bearingStore,
        CompassService compass,
        SpatialMemoryStore spatialMemory,
        SensingDataService sensingData,
        TimeRangeService timeRange,
        HistoricalTimelineService timeline)
    {
        _filter = filter;
        _envStream = envStream;
        _measurementStream = measurementStream;
        _bearingStore = bearingStore;
        _compass = compass;
        _spatialMemory = spatialMemory;
        _sensingData = sensingData;
        _timeRange = timeRange;
        _timeline = timeline;
        _thresholds = SensingThresholdsConfig.Load();
        _sequenceTracker = new ActivitySequenceTracker(
            minActivityIncreasePct: _thresholds.MinActivityIncreasePct,
            minIndependentAps: _thresholds.MinIndependentAps,
            minWindowSeconds: _thresholds.MinWindowSec,
            maxWindowSeconds: _thresholds.MaxWindowSec,
            maxVisibleTransitions: _thresholds.MaxVisibleTransitions,
            trailExpirationSeconds: _thresholds.TrailExpirationSec);

        NorthOffsetDeg = _bearingStore.NorthOffsetDeg;
        CompassStatusText = _compass.StatusText;

        _envStream.StateReceived += OnEnvironmentState;
        _envStream.ConnectionChanged += OnConnectionChanged;
        _measurementStream.BatchReceived += OnMeasurementBatch;
        _bearingStore.BearingsChanged += OnBearingsChanged;
        _timeline.FrameChanged += OnHistoricalFrame;
        _timeRange.PropertyChanged += OnTimeRangeChanged;

        if (_envStream.LatestState != null)
            OnEnvironmentState(_envStream.LatestState);
        else
            OnConnectionChanged(_envStream.IsConnected);

        RefreshVisibleAps();
        RefreshHotspots();

        _ageTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _ageTimer.Tick += (_, _) => UpdateFreshnessAges();
        _ageTimer.Start();
    }

    partial void OnActiveModeChanged(LiveVisualizationMode value)
    {
        RebuildSurfaceFromCurrentState();
        SceneUpdated?.Invoke();
    }

    partial void OnViewportMetersChanged(double value)
    {
        OnPropertyChanged(nameof(ViewportRangeText));
        SceneUpdated?.Invoke();
    }

    partial void OnShowApsChanged(bool value) => SceneUpdated?.Invoke();
    partial void OnShowZonesChanged(bool value) => SceneUpdated?.Invoke();
    partial void OnShowTrailsChanged(bool value) => SceneUpdated?.Invoke();
    partial void OnShowActivitySequenceChanged(bool value) => SceneUpdated?.Invoke();
    partial void OnShowDisturbancesChanged(bool value) => SceneUpdated?.Invoke();
    partial void OnConfidenceThresholdChanged(double value) => SceneUpdated?.Invoke();

    partial void OnSelectedTimelineEventChanged(LiveTimelineEvent? value)
    {
        if (value == null) return;
        if (!string.IsNullOrEmpty(value.ZoneId))
        {
            SelectZone(value.ZoneId);
        }
        else if (!string.IsNullOrEmpty(value.Bssid))
        {
            SelectAp(value.Bssid);
        }
    }

    [RelayCommand] private void SetMode(string mode)
    {
        if (Enum.TryParse<LiveVisualizationMode>(mode, ignoreCase: true, out var parsed))
            ActiveMode = parsed;
    }

    [RelayCommand] private void ToggleIntelPanel() => IsIntelPanelExpanded = !IsIntelPanelExpanded;
    [RelayCommand] private void ToggleFullscreen() => IsFullscreen = !IsFullscreen;
    [RelayCommand] private void ResetCamera() => CameraResetRequested?.Invoke();
    [RelayCommand] private void FitCamera() => CameraFitRequested?.Invoke();
    [RelayCommand] private void ClearSelection()
    {
        SelectedApBssid = null;
        SelectedZoneId = null;
        HasSelection = false;
        SelectionTitle = "";
        SelectionProvenance = "";
        SelectionDetails = "";
        SceneUpdated?.Invoke();
    }

    public void SelectAp(string bssid)
    {
        var ap = VisibleAps.FirstOrDefault(a => string.Equals(a.Bssid, bssid, StringComparison.OrdinalIgnoreCase));
        if (ap == null)
        {
            var net = _filter.GetNetwork(bssid);
            if (net == null) return;
            SelectedApBssid = net.Bssid;
            SelectedZoneId = null;
            HasSelection = true;
            SelectionTitle = $"{net.Ssid} ({net.Bssid})";
            SelectionProvenance = $"{net.BearingSourceText.ToUpperInvariant()} BEARING · ESTIMATED DISTANCE";
            SelectionDetails = $"RSSI: {net.LatestRssi} dBm · Dist: ~{net.DistanceText} · Bearing: {net.BearingDegrees:F0}°\n" +
                               $"Var: {net.Variance:F2} · Motion: {net.MotionConfidenceText} · {(net.IsFresh ? "Fresh" : "Cached")}";
        }
        else
        {
            SelectedApBssid = ap.Bssid;
            SelectedZoneId = null;
            HasSelection = true;
            SelectionTitle = $"{ap.Ssid}  ·  {ap.RssiDbm} dBm";
            SelectionProvenance = $"MEASURED RSSI · {ap.BearingSourceLabel} BEARING";
            SelectionDetails = $"{ap.Bssid}  ·  {ap.Band} Ch {ap.Channel}  ·  Q {ap.SignalQuality}%\n" +
                               $"Est. ~{FormatDist(ap.DistanceMeters)} @ {ap.BearingDeg:F0}° · Var {ap.Variance:F2} · Motion {ap.MotionConfidence * 100:F0}%\n" +
                               $"State: {(ap.IsFresh ? "Fresh" : $"Cached ({ap.SampleAgeMs / 1000.0:F1}s)")} · {ap.DisturbanceLabel}";
        }
        SceneUpdated?.Invoke();
    }

    public void SelectZone(string zoneId)
    {
        var z = ActiveZones.FirstOrDefault(x => string.Equals(x.ZoneId, zoneId, StringComparison.OrdinalIgnoreCase));
        if (z == null) return;
        SelectedZoneId = z.ZoneId;
        SelectedApBssid = null;
        HasSelection = true;
        SelectionTitle = z.Name;
        SelectionProvenance = z.IsUncertain ? "UNCERTAIN · PROBABILISTIC ZONE" : "ESTIMATED · PROBABILISTIC ZONE";
        SelectionDetails = $"Status: {z.StatusLabel} · Support: {z.SupportingApCount} AP(s)\n" +
                           $"Motion: {z.MotionPct:F0}% · Occ: {z.OccupancyPct:F0}% · Uncertainty: {z.Uncertainty * 100:F0}%\n" +
                           $"Approx: ~{z.DistanceLabel} @ {z.BearingDeg:F0}° (not an exact coordinate)";
        SceneUpdated?.Invoke();
    }

    public void TickTrails(float dt)
    {
        if (!_timeRange.IsLiveMode) return;
        double maxAge = Math.Max(5.0, TrailDurationSeconds);
        for (int i = MotionTrails.Count - 1; i >= 0; i--)
        {
            MotionTrails[i].Age += dt;
            if (MotionTrails[i].Age > maxAge)
                MotionTrails.RemoveAt(i);
        }
        _sequenceTracker.Prune(DateTimeOffset.UtcNow);
    }

    private void OnTimeRangeChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(TimeRangeService.IsLiveMode) or nameof(TimeRangeService.RangeMinutes)))
            return;

        if (_timeRange.IsLiveMode)
        {
            ProvenanceBanner = "LIVE · MEASURED / ESTIMATED / CALIBRATED";
            TimelineHintText = "Live events stream automatically · Switch to History for SQL replay";
            if (_envStream.LatestState != null)
                OnEnvironmentState(_envStream.LatestState);
            else
                RefreshVisibleAps();
        }
        else
        {
            _sequenceTracker.Clear();
            ProvenanceBanner = $"HISTORICAL REPLAY ({_timeRange.RangeMinutes}m WINDOW)";
            TimelineHintText = "Loading SQL history... Use Reload SQL if database started recently.";
            _ = LoadHistoricalEventsAsync();
        }
        SceneUpdated?.Invoke();
    }

    private async Task LoadHistoricalEventsAsync()
    {
        var events = await _sensingData.GetRecentMotionEventsAsync(40);
        var from = _timeRange.FromUtc;
        var filtered = events.Where(ev => ev.Timestamp >= from).ToList();

        RunOnUi(() =>
        {
            if (_timeRange.IsLiveMode) return;
            if (filtered.Count == 0 && _timeline.FrameCount == 0)
            {
                TimelineHintText = "No SQL history in range (or SQL Server is offline) — playback disabled.";
                return;
            }

            foreach (var ev in filtered.OrderBy(x => x.Timestamp))
            {
                AddTimelineEvent(new LiveTimelineEvent
                {
                    Timestamp = ev.Timestamp,
                    Kind = LiveTimelineEventKind.Motion,
                    Category = "MOTION",
                    Message = string.IsNullOrWhiteSpace(ev.Description)
                        ? $"Motion event ({ev.Confidence * 100:F0}%, {ev.AffectedApCount} APs)"
                        : ev.Description,
                    ColorHex = ev.Confidence >= 0.6 ? "#EF4444" : "#F97316",
                    Confidence = ev.Confidence,
                    IsHistorical = true
                });
            }
            TimelineHintText = $"Loaded {_timeline.FrameCount} replay frame(s) · {filtered.Count} stored motion event(s)";
        });
    }

    private void OnConnectionChanged(bool connected)
    {
        RunOnUi(() =>
        {
            IsEngineOnline = connected;
            EngineStateText = connected ? "ONLINE" : "RECONNECTING";

            if (!connected)
            {
                _sequenceTracker.Clear();
                MotionConfidencePct = 0;
                MotionConfidenceText = "NO DATA";
                ActivityClassification = "NO DATA";
                MlSourceText = "OFFLINE";
                IsPythonActive = false;
                LstmScoreText = "N/A";
                CnnScoreText = "N/A";
                ModelHealthText = "MODEL UNAVAILABLE";
                UpdateStructuredModelHealth("", isPythonActive: false);
                if (_lastEnvUtc == null)
                    DetectionStatus = "ENGINE DISCONNECTED";
            }

            if (_lastConnected != connected)
            {
                _lastConnected = connected;
                AddTimelineEvent(new LiveTimelineEvent
                {
                    Timestamp = DateTimeOffset.UtcNow,
                    Kind = LiveTimelineEventKind.Connection,
                    Category = "SENSOR",
                    Message = connected ? "Engine gRPC stream connected (:5050)" : "Engine gRPC disconnected — reconnecting",
                    ColorHex = connected ? "#22C55E" : "#EF4444"
                });
            }
            SceneUpdated?.Invoke();
        });
    }

    private void OnBearingsChanged()
    {
        RunOnUi(() =>
        {
            NorthOffsetDeg = _bearingStore.NorthOffsetDeg;
            RefreshVisibleAps();
            RebuildSurfaceFromCurrentState();
            SceneUpdated?.Invoke();
        });
    }

    private void OnMeasurementBatch(MeasurementBatch batch)
    {
        if (!_timeRange.IsLiveMode) return;

        bool hasFresh = false;
        foreach (var m in batch.Measurements)
        {
            if (!m.IsDuplicate)
            {
                hasFresh = true;
                break;
            }
        }
        if (hasFresh)
        {
            _lastFreshUtc = DateTimeOffset.UtcNow;
            LastFreshText = _lastFreshUtc.Value.LocalDateTime.ToString("HH:mm:ss");
        }

        RefreshVisibleAps();
        if (ActiveMode == LiveVisualizationMode.RfStrength)
            RebuildSurfaceFromCurrentState();
        SceneUpdated?.Invoke();
    }

    private void OnEnvironmentState(EnvironmentStateMsg state)
    {
        if (!_timeRange.IsLiveMode || _disposed) return;

        _lastEnvUtc = DateTimeOffset.UtcNow;
        IsEngineOnline = true;
        EngineStateText = "ONLINE";
        if (state.FreshApCount > 0)
        {
            _lastFreshUtc = _lastEnvUtc;
            LastFreshText = _lastFreshUtc.Value.LocalDateTime.ToString("HH:mm:ss");
        }

        // Group 1: Motion Intelligence
        double confPct = Math.Clamp(state.MotionConfidence * 100.0, 0, 100);
        MotionConfidencePct = confPct;
        MotionConfidenceText = $"{confPct:F0}%";
        ActivityClassification = FormatClassification(state.Classification);
        MotionActive = state.MotionActive;
        DetectionStatus = state.MotionActive ? "MOTION ACTIVE" : "STABLE / MONITORING";

        _recentConfidence.Enqueue(confPct);
        while (_recentConfidence.Count > 8) _recentConfidence.Dequeue();
        double delta = confPct - _previousMotionPct;
        ConfidenceTrend = _recentConfidence.Count < 2 ? "—"
            : delta >= 5 ? $"↑ Rising (+{delta:F0}%)"
            : delta <= -5 ? $"↓ Falling ({delta:F0}%)"
            : "→ Steady";
        _previousMotionPct = confPct;

        // Group 2: Spatial Activity
        string loc = string.IsNullOrWhiteSpace(state.LocationStatus) ? "LOCATION UNCERTAIN" : state.LocationStatus;
        LocationStatus = loc;
        IsLocationUncertain = !string.Equals(loc, "OK", StringComparison.OrdinalIgnoreCase);

        ActiveZones.Clear();
        foreach (var z in state.Zones)
        {
            var (dist, brg) = NormToPolar(z.X, z.Y);
            var item = new SpatialBlockZone
            {
                ZoneId = z.ZoneId,
                Name = z.Name,
                NormalizedX = z.X,
                NormalizedY = z.Y,
                RadiusNorm = z.Radius,
                MotionPct = z.MotionConfidence * 100.0,
                OccupancyPct = z.OccupancyConfidence * 100.0,
                DistanceMeters = dist,
                BearingDeg = brg,
                Uncertainty = z.Uncertainty,
                IsUncertain = z.IsUncertain,
                StatusLabel = string.IsNullOrWhiteSpace(z.StatusLabel) ? (z.IsUncertain ? "LOCATION UNCERTAIN" : "ACTIVE") : z.StatusLabel,
                SupportingApCount = z.SupportingApCount
            };
            ActiveZones.Add(item);

            bool significantShift = !_prevZoneState.TryGetValue(item.ZoneId, out var prev) ||
                                    Math.Abs(item.MotionPct - prev.MotionPct) >= 18.0 ||
                                    item.IsUncertain != prev.IsUncertain;
            if (significantShift && item.MotionPct >= 15.0)
            {
                AddTimelineEvent(new LiveTimelineEvent
                {
                    Timestamp = DateTimeOffset.UtcNow,
                    Kind = LiveTimelineEventKind.Zone,
                    Category = "ZONE",
                    Message = item.IsUncertain
                        ? $"{item.Name}: LOCATION UNCERTAIN (~{item.DistanceLabel}, {item.MotionPct:F0}%)"
                        : $"{item.Name}: {item.MotionPct:F0}% motion ({item.SupportingApCount} APs)",
                    ColorHex = item.IsUncertain ? "#EAB308" : "#F97316",
                    ZoneId = item.ZoneId,
                    Confidence = z.MotionConfidence
                });
            }
            _prevZoneState[item.ZoneId] = (item.MotionPct, item.IsUncertain);

            if (item.MotionPct >= 12.0)
                RecordTrail(item.ZoneId, item.NormalizedX, item.NormalizedY, (float)z.MotionConfidence, false, true, item.IsUncertain, item.Name);

            var seqArc = _sequenceTracker.RecordObservation(
                item.ZoneId,
                item.Name,
                item.NormalizedX,
                item.NormalizedY,
                item.MotionPct,
                item.SupportingApCount,
                isFresh: state.FreshApCount > 0,
                isUncertain: item.IsUncertain,
                timestampUtc: _lastEnvUtc.Value);
            if (seqArc != null)
            {
                AddTimelineEvent(new LiveTimelineEvent
                {
                    Timestamp = seqArc.TimestampUtc,
                    Kind = LiveTimelineEventKind.Zone,
                    Category = "SEQUENCE",
                    Message = $"{seqArc.Label}: {seqArc.FromZoneName} → {seqArc.ToZoneName} (+{seqArc.DeltaPct:F0} pts, {seqArc.SupportingAps} APs)",
                    ColorHex = seqArc.IsUncertain ? "#EAB308" : "#00F0D0",
                    ZoneId = seqArc.ToZoneId,
                    Confidence = Math.Clamp(seqArc.DeltaPct / 100.0, 0.1, 1.0)
                });
            }
        }
        ActiveZoneCount = ActiveZones.Count;
        var topZone = ActiveZones.OrderByDescending(z => z.MotionPct).FirstOrDefault();
        TopZoneSummary = topZone == null
            ? "NO ACTIVE ZONES"
            : topZone.IsUncertain
                ? $"{topZone.Name} · UNCERTAIN ({topZone.MotionPct:F0}%)"
                : $"{topZone.Name} · {topZone.MotionPct:F0}% · ~{topZone.DistanceLabel}";
        TopZoneSupportText = topZone == null ? "N/A" : $"{topZone.SupportingApCount} AP(s) · Unc {topZone.Uncertainty * 100:F0}%";

        // Group 3: ML Inference
        string src = string.IsNullOrWhiteSpace(state.Source) ? "Unknown" : state.Source;
        IsPythonActive = string.Equals(src, "Python", StringComparison.OrdinalIgnoreCase);
        string mh = state.ModelHealth ?? "";
        bool mlEnsembleActive = IsPythonActive && mh.Contains("ml=ensemble-active", StringComparison.OrdinalIgnoreCase);
        ConfidenceModeLabel = !IsPythonActive
            ? "Measured RF (C# rule fallback)"
            : mlEnsembleActive
                ? "Validated ML ensemble active"
                : "Measured RF (ML exp. only)";
        MlSourceText = IsPythonActive ? "Python ML (:5051)" : "C# Fallback Rule";
        LstmScoreText = IsPythonActive ? $"{state.LstmMotionConfidence * 100:F0}%" : "N/A";
        CnnScoreText = IsPythonActive ? $"{state.CnnActivityScore * 100:F0}%" : "N/A";
        StabilityIndexText = $"{state.StabilityIndex * 100:F0}%";
        ModelHealthText = string.IsNullOrWhiteSpace(state.ModelHealth)
            ? (IsPythonActive ? "OK" : "MODEL UNAVAILABLE")
            : state.ModelHealth;
        UpdateStructuredModelHealth(ModelHealthText, IsPythonActive);
        ModelVersionText = string.IsNullOrWhiteSpace(state.ModelVersion) ? "N/A" : state.ModelVersion;

        if (_lastSource != null && !string.Equals(_lastSource, src, StringComparison.OrdinalIgnoreCase))
        {
            AddTimelineEvent(new LiveTimelineEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                Kind = LiveTimelineEventKind.SourceSwitch,
                Category = "ML",
                Message = IsPythonActive ? "Switched back to Python ML inference" : "Switched to C# rule fallback",
                ColorHex = IsPythonActive ? "#00F0D0" : "#EAB308"
            });
        }
        _lastSource = src;

        // Group 4: RF Disturbances
        ActiveDisturbances.Clear();
        int persistent = 0;
        double peakDistScore = 0;
        foreach (var d in state.Disturbances)
        {
            ActiveDisturbances.Add(d);
            if (d.IsPersistent) persistent++;
            if (d.Score > peakDistScore) peakDistScore = d.Score;

            if (_seenDisturbanceIds.Add(d.Id))
            {
                AddTimelineEvent(new LiveTimelineEvent
                {
                    Timestamp = DateTimeOffset.UtcNow,
                    Kind = LiveTimelineEventKind.Disturbance,
                    Category = "DISTURBANCE",
                    Message = $"{d.Label} ({d.AttenuationDb:F1} dB · {d.SupportingApCount} APs)",
                    ColorHex = "#A855F7",
                    Bssid = string.IsNullOrWhiteSpace(d.Bssid) ? null : d.Bssid,
                    Confidence = d.Score
                });
            }
        }
        if (_seenDisturbanceIds.Count > 200) _seenDisturbanceIds.Clear();

        ActiveDisturbanceCount = ActiveDisturbances.Count;
        PersistentAttenuationCount = persistent;
        DisturbanceSummary = ActiveDisturbances.Count == 0
            ? (PersistentHotspots.Any(h => h.Kind == SpatialHotspotKind.Obstacle)
                ? "PERSISTENT ATTENUATION (memory)"
                : "INSUFFICIENT EVIDENCE")
            : ActiveDisturbances[0].Label;
        DisturbanceConfidenceText = ActiveDisturbances.Count == 0 ? "N/A" : $"{peakDistScore * 100:F0}%";

        // Group 5: Sensor Health
        EffectiveRateText = state.EffectiveSampleRateHz > 0 ? $"{state.EffectiveSampleRateHz:F2} Hz" : "calibrating";
        FreshCachedText = $"{state.FreshApCount} fresh / {state.DuplicateApCount} cached";
        NorthOffsetDeg = _bearingStore.NorthOffsetDeg;
        CompassStatusText = _compass.StatusText;

        // Real motion & anomaly events
        foreach (var ev in state.ActiveEvents)
        {
            AddTimelineEvent(new LiveTimelineEvent
            {
                Timestamp = ev.Timestamp?.ToDateTimeOffset() ?? DateTimeOffset.UtcNow,
                Kind = LiveTimelineEventKind.Motion,
                Category = "MOTION",
                Message = string.IsNullOrWhiteSpace(ev.Description) ? $"Motion detected ({ev.Confidence * 100:F0}%)" : ev.Description,
                ColorHex = ev.Confidence >= 0.65 ? "#EF4444" : "#F97316",
                Bssid = ev.AffectedBssids.Count > 0 ? ev.AffectedBssids[0] : null,
                Confidence = ev.Confidence
            });
        }

        foreach (var sig in state.Signals)
        {
            if (sig.IsAnomaly)
            {
                AddTimelineEvent(new LiveTimelineEvent
                {
                    Timestamp = DateTimeOffset.UtcNow,
                    Kind = LiveTimelineEventKind.Anomaly,
                    Category = "ANOMALY",
                    Message = $"RSSI anomaly on {(string.IsNullOrWhiteSpace(sig.Ssid) ? sig.Bssid : sig.Ssid)} ({sig.RawRssi} dBm)",
                    ColorHex = "#EF4444",
                    Bssid = sig.Bssid,
                    Confidence = sig.MotionConfidence
                });
            }
        }

        RefreshVisibleAps();
        RefreshHotspots();
        RebuildSurfaceFromCurrentState();
        if (!string.IsNullOrEmpty(SelectedApBssid)) SelectAp(SelectedApBssid);
        else if (!string.IsNullOrEmpty(SelectedZoneId)) SelectZone(SelectedZoneId);
        SceneUpdated?.Invoke();
    }

    private void OnHistoricalFrame(ReplayFrame frame)
    {
        if (_timeRange.IsLiveMode || _disposed) return;

        RunOnUi(() =>
        {
            ProvenanceBanner = $"HISTORICAL · {frame.Timestamp.LocalDateTime:HH:mm:ss}";
            MotionConfidencePct = frame.MotionConfidence * 100.0;
            MotionConfidenceText = $"{MotionConfidencePct:F0}%";
            ActivityClassification = frame.Classification;
            DetectionStatus = "REPLAY FRAME";
            ConfidenceTrend = "HISTORICAL";
            LocationStatus = string.IsNullOrWhiteSpace(frame.LocationStatus) ? "LOCATION UNCERTAIN" : frame.LocationStatus;
            IsLocationUncertain = !string.Equals(LocationStatus, "OK", StringComparison.OrdinalIgnoreCase);

            IsPythonActive = string.Equals(frame.Source, "Python", StringComparison.OrdinalIgnoreCase);
            MlSourceText = $"Replay · {frame.Source}";
            LstmScoreText = frame.LstmMotionConfidence > 0 ? $"{frame.LstmMotionConfidence * 100:F0}%" : "N/A";
            CnnScoreText = frame.CnnActivityScore > 0 ? $"{frame.CnnActivityScore * 100:F0}%" : "N/A";
            StabilityIndexText = $"{frame.StabilityIndex * 100:F0}%";
            ModelHealthText = string.IsNullOrWhiteSpace(frame.ModelHealth) ? "N/A" : frame.ModelHealth;
            UpdateStructuredModelHealth(ModelHealthText, IsPythonActive);
            ModelVersionText = string.IsNullOrWhiteSpace(frame.ModelVersion) ? "N/A" : frame.ModelVersion;
            EffectiveRateText = frame.EffectiveSampleRateHz > 0 ? $"{frame.EffectiveSampleRateHz:F2} Hz" : "N/A";
            FreshCachedText = $"{frame.FreshApCount} fresh / {frame.DuplicateApCount} cached";
            LastFreshText = frame.Timestamp.LocalDateTime.ToString("HH:mm:ss");
            DataAgeText = "HISTORICAL";

            ActiveZones.Clear();
            foreach (var z in frame.Zones)
            {
                var (dist, brg) = NormToPolar(z.X, z.Y);
                ActiveZones.Add(new SpatialBlockZone
                {
                    ZoneId = z.ZoneId,
                    Name = z.Name,
                    NormalizedX = z.X,
                    NormalizedY = z.Y,
                    RadiusNorm = z.Radius,
                    MotionPct = z.MotionConfidence * 100.0,
                    OccupancyPct = z.OccupancyConfidence * 100.0,
                    DistanceMeters = dist,
                    BearingDeg = brg,
                    Uncertainty = z.Uncertainty,
                    IsUncertain = z.IsUncertain,
                    StatusLabel = z.StatusLabel,
                    SupportingApCount = z.SupportingApCount
                });
            }
            ActiveZoneCount = ActiveZones.Count;
            var topZ = ActiveZones.OrderByDescending(z => z.MotionPct).FirstOrDefault();
            TopZoneSummary = topZ == null ? "NO ACTIVE ZONES" : $"{topZ.Name} · {topZ.MotionPct:F0}%";
            TopZoneSupportText = topZ == null ? "N/A" : $"{topZ.SupportingApCount} AP(s)";

            ActiveDisturbances.Clear();
            int pers = 0;
            foreach (var d in frame.Disturbances)
            {
                if (d.IsPersistent) pers++;
                ActiveDisturbances.Add(new RfDisturbanceMsg
                {
                    Id = d.DisturbanceId,
                    Bssid = d.Bssid,
                    Label = d.Label,
                    X = d.X,
                    Y = d.Y,
                    Score = d.Score,
                    AttenuationDb = d.AttenuationDb,
                    SupportingApCount = d.SupportingApCount,
                    IsPersistent = d.IsPersistent,
                    DurationMs = d.DurationMs,
                    IsUncertain = d.IsUncertain
                });
            }
            ActiveDisturbanceCount = ActiveDisturbances.Count;
            PersistentAttenuationCount = pers;
            DisturbanceSummary = ActiveDisturbances.Count > 0 ? ActiveDisturbances[0].Label : "INSUFFICIENT EVIDENCE";
            DisturbanceConfidenceText = ActiveDisturbances.Count > 0 ? $"{ActiveDisturbances.Max(d => d.Score) * 100:F0}%" : "N/A";

            RebuildSurfaceFromCurrentState();
            SceneUpdated?.Invoke();
        });
    }

    private void RefreshVisibleAps()
    {
        var now = DateTimeOffset.UtcNow;
        var all = _filter.Networks;
        int onlineCount = 0;
        var candidates = new List<SelectableNetwork>();

        foreach (var n in all)
        {
            if (n.LastSeen is DateTimeOffset ls && (now - ls).TotalSeconds <= OnlineCutoffSeconds)
            {
                onlineCount++;
                candidates.Add(n);
            }
        }

        VisibleAps.Clear();
        foreach (var n in candidates.OrderByDescending(x => x.LatestRssi).Take(DefaultApLimit))
        {
            double bearing = ResolveBearing(n, out var srcLabel);
            double dist = Math.Clamp(n.DistanceMeters, 0.25, MaxViewportMeters);
            var (east, north) = BearingStoreService.PolarToMeters(bearing, dist);

            VisibleAps.Add(new LiveApMarker
            {
                Bssid = n.Bssid,
                Ssid = n.Ssid,
                RssiDbm = n.LatestRssi,
                DistanceMeters = dist,
                BearingDeg = bearing,
                BearingSource = n.BearingSource,
                BearingSourceLabel = srcLabel,
                EastM = east,
                NorthM = north,
                Variance = n.Variance,
                MotionConfidence = n.MotionConfidence,
                SignalQuality = n.SignalQuality,
                Channel = n.Channel,
                Band = n.Band,
                IsFresh = n.IsFresh,
                IsAnomaly = n.IsAnomaly,
                SampleAgeMs = n.SampleAgeMs,
                DisturbanceLabel = n.DisturbanceLabel,
                ColorHex = n.ChartColorHex
            });
            _prevApRssi[n.Bssid] = n.LatestRssi;
        }

        ApCapStatusText = $"Top {VisibleAps.Count} online ({onlineCount} online / {all.Count} total)";
    }

    private double ResolveBearing(SelectableNetwork n, out string label)
    {
        if (_bearingStore.TryGetBearing(n.Bssid, out var deg, out var src))
        {
            label = src switch
            {
                "manual" => "CALIBRATED",
                "compass" => "COMPASS",
                "location" => "SAVED LOC",
                _ => "ESTIMATED"
            };
            return BearingStoreService.NormalizeDeg(deg - _bearingStore.NorthOffsetDeg);
        }
        label = "ESTIMATED";
        return BearingStoreService.NormalizeDeg(n.BearingDegrees - _bearingStore.NorthOffsetDeg);
    }

    private void RefreshHotspots()
    {
        PersistentHotspots.Clear();
        foreach (var h in _spatialMemory.ExtractHotspots(MaxViewportMeters, maxPerKind: 6))
            PersistentHotspots.Add(h);
    }

    private void RebuildSurfaceFromCurrentState()
    {
        Array.Clear(SurfaceGrid, 0, SurfaceGrid.Length);

        switch (ActiveMode)
        {
            case LiveVisualizationMode.RfStrength:
                foreach (var ap in VisibleAps)
                {
                    var (nx, ny) = BearingStoreService.MetersPolarToNormalized(ap.BearingDeg, ap.DistanceMeters, MaxViewportMeters);
                    double strength = Math.Clamp((ap.RssiDbm + 100.0) / 80.0, 0.05, 1.0);
                    SplatGaussian(nx, ny, strength, radiusCells: 12);
                }
                break;

            case LiveVisualizationMode.Disturbances:
                for (int r = 0; r < FloorSize; r++)
                for (int c = 0; c < FloorSize; c++)
                    SurfaceGrid[r, c] = Math.Max(_spatialMemory.ObstacleMemory[r, c], _spatialMemory.PersistentMemory[r, c]);
                foreach (var d in ActiveDisturbances)
                    SplatGaussian(d.X, d.Y, Math.Clamp(d.Score, 0.15, 1.0), radiusCells: 10);
                break;

            case LiveVisualizationMode.Motion:
                foreach (var z in ActiveZones)
                    SplatGaussian(z.NormalizedX, z.NormalizedY, Math.Clamp(z.MotionPct / 100.0, 0.05, 1.0), radiusCells: Math.Max(8, (int)(z.RadiusNorm * 65)));
                foreach (var ap in VisibleAps)
                {
                    double m = Math.Max(ap.MotionConfidence, Math.Min(1.0, ap.Variance / 6.0));
                    if (m < 0.08) continue;
                    var (nx, ny) = BearingStoreService.MetersPolarToNormalized(ap.BearingDeg, ap.DistanceMeters, MaxViewportMeters);
                    SplatGaussian(nx, ny, m * 0.65, radiusCells: 8);
                }
                break;

            case LiveVisualizationMode.Zones:
                foreach (var z in ActiveZones)
                    SplatGaussian(z.NormalizedX, z.NormalizedY, Math.Clamp(Math.Max(z.MotionPct, z.OccupancyPct) / 100.0, 0.08, 1.0), radiusCells: Math.Max(9, (int)(z.RadiusNorm * 70)));
                break;

            default: // Combined
                foreach (var z in ActiveZones)
                    SplatGaussian(z.NormalizedX, z.NormalizedY, Math.Clamp(Math.Max(z.MotionPct / 100.0, z.OccupancyPct / 140.0), 0.08, 1.0), radiusCells: Math.Max(9, (int)(z.RadiusNorm * 68)));
                foreach (var ap in VisibleAps)
                {
                    double m = Math.Max(ap.MotionConfidence, Math.Min(1.0, ap.Variance / 6.0));
                    if (m < 0.08) continue;
                    var (nx, ny) = BearingStoreService.MetersPolarToNormalized(ap.BearingDeg, ap.DistanceMeters, MaxViewportMeters);
                    SplatGaussian(nx, ny, m * 0.45, radiusCells: 7);
                }
                break;
        }

        SurfaceUpdated?.Invoke();
    }

    private void SplatGaussian(double nx, double ny, double peak, int radiusCells)
    {
        int cx = Math.Clamp((int)Math.Round(nx * (FloorSize - 1)), 0, FloorSize - 1);
        int cy = Math.Clamp((int)Math.Round(ny * (FloorSize - 1)), 0, FloorSize - 1);
        double sigma2 = Math.Max(1.0, radiusCells * radiusCells * 0.28);

        int r0 = Math.Max(0, cy - radiusCells);
        int r1 = Math.Min(FloorSize - 1, cy + radiusCells);
        int c0 = Math.Max(0, cx - radiusCells);
        int c1 = Math.Min(FloorSize - 1, cx + radiusCells);

        for (int r = r0; r <= r1; r++)
        {
            int dr = r - cy;
            for (int c = c0; c <= c1; c++)
            {
                int dc = c - cx;
                double d2 = dr * dr + dc * dc;
                if (d2 > radiusCells * radiusCells) continue;
                double v = peak * Math.Exp(-d2 / (2.0 * sigma2));
                if (v > SurfaceGrid[r, c])
                    SurfaceGrid[r, c] = Math.Min(1.0, v);
            }
        }
    }

    private void RecordTrail(string zoneId, double nx, double ny, float strength, bool isObstacle, bool isInferred, bool isUncertain, string label)
    {
        if (_lastTrailZonePos.TryGetValue(zoneId, out var prev))
        {
            double dx = nx - prev.X, dy = ny - prev.Y;
            if (dx * dx + dy * dy < 0.0001 && MotionTrails.Count > 0) return;
        }
        _lastTrailZonePos[zoneId] = (nx, ny);
        MotionTrails.Add(new MotionTrailSample
        {
            ZoneId = zoneId,
            NormalizedX = nx,
            NormalizedY = ny,
            Strength = Math.Clamp(strength, 0.1f, 1f),
            Sequence = ++_trailSequence,
            IsObstacle = isObstacle,
            IsInferred = isInferred,
            IsUncertain = isUncertain,
            Label = label,
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        while (MotionTrails.Count > MaxTrailSamples)
            MotionTrails.RemoveAt(0);
    }

    private void AddTimelineEvent(LiveTimelineEvent ev)
    {
        // Deduplicate near-identical consecutive messages within 3 seconds.
        if (TimelineEvents.Count > 0)
        {
            var head = TimelineEvents[0];
            if (head.Category == ev.Category && head.Message == ev.Message &&
                Math.Abs((ev.Timestamp - head.Timestamp).TotalSeconds) < 3.0)
                return;
        }

        TimelineEvents.Insert(0, ev);
        while (TimelineEvents.Count > MaxTimelineEvents)
            TimelineEvents.RemoveAt(TimelineEvents.Count - 1);
    }

    private void UpdateFreshnessAges()
    {
        if (!_timeRange.IsLiveMode) return;
        if (_lastFreshUtc == null)
        {
            DataAgeText = "NO DATA";
            return;
        }
        double age = Math.Max(0, (DateTimeOffset.UtcNow - _lastFreshUtc.Value).TotalSeconds);
        DataAgeText = age < 1.0 ? "< 1s ago" : $"{age:F0}s ago";
    }

    private static (double DistM, double BearingDeg) NormToPolar(double nx, double ny)
    {
        double span = MaxViewportMeters * 2.0;
        double east = (nx - 0.5) * span;
        double north = (ny - 0.5) * span;
        double dist = Math.Sqrt(east * east + north * north);
        double bearing = BearingStoreService.NormalizeDeg(Math.Atan2(east, north) * 180.0 / Math.PI);
        return (dist, bearing);
    }

    private void UpdateStructuredModelHealth(string raw, bool isPythonActive)
    {
        if (!isPythonActive)
        {
            ModelHealthLstm = "Offline";
            ModelHealthCnn = "Offline";
            ModelHealthSpatial = "C# Fallback";
            ModelHealthMotionMl = "C# Fallback";
            return;
        }

        var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in (raw ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && eq < part.Length - 1)
                kv[part[..eq].Trim()] = part[(eq + 1)..].Trim();
        }

        ModelHealthLstm = FormatModelTag(kv.GetValueOrDefault("lstm"), experimental: true);
        ModelHealthCnn = FormatModelTag(kv.GetValueOrDefault("cnn"), experimental: true);
        ModelHealthSpatial = kv.GetValueOrDefault("zone") switch
        {
            "spatial-cluster" => "Cluster-Based",
            string s when s.Contains("keras", StringComparison.OrdinalIgnoreCase) => "ML Zone Model",
            string s when !string.IsNullOrWhiteSpace(s) => s,
            _ => "Cluster-Based"
        };
        ModelHealthMotionMl = kv.GetValueOrDefault("ml") switch
        {
            "ensemble-active" => "Ensemble Active",
            "experimental-only" => "Experimental Only",
            _ => "Experimental Only"
        };
    }

    private static string FormatModelTag(string? raw, bool experimental) => raw?.ToLowerInvariant() switch
    {
        "keras" => experimental ? "Keras (Experimental)" : "Keras",
        "fallback" or "unavailable" or "missing" or null or "" => "Unavailable",
        _ => raw
    };

    private static string FormatClassification(EnvironmentClass cls) => cls switch
    {
        EnvironmentClass.HighActivity => "HIGH ACTIVITY",
        EnvironmentClass.ModerateActivity => "MODERATE ACTIVITY",
        EnvironmentClass.LowActivity => "LOW ACTIVITY",
        EnvironmentClass.Transition => "TRANSITION",
        _ => "STATIC"
    };

    private static string FormatDist(double m) => m < 1.0 ? $"{m * 100:F0} cm" : $"{m:F1} m";

    private static void RunOnUi(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp == null || disp.CheckAccess()) action();
        else disp.BeginInvoke(action, DispatcherPriority.Background);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ageTimer.Stop();
        _envStream.StateReceived -= OnEnvironmentState;
        _envStream.ConnectionChanged -= OnConnectionChanged;
        _measurementStream.BatchReceived -= OnMeasurementBatch;
        _bearingStore.BearingsChanged -= OnBearingsChanged;
        _timeline.FrameChanged -= OnHistoricalFrame;
        _timeRange.PropertyChanged -= OnTimeRangeChanged;
    }
}
