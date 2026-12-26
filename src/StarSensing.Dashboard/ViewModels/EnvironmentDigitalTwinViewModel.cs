using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StarSensing.Core.Models;
using StarSensing.Core.Protos;
using StarSensing.Dashboard.Models;
using StarSensing.Dashboard.Services;

namespace StarSensing.Dashboard.ViewModels;

public enum TwinEditTool
{
    Select = 0,
    Wall = 1,
    Room = 2,
    Door = 3,
    Window = 4,
    Furniture = 5,
    Obstacle = 6
}

/// <summary>
/// ViewModel for the STAR_SENSING v3.7.0 Environment Digital Twin workspace.
/// Reuses existing shared streams exclusively — never creates duplicate gRPC connections.
/// All user-drawn geometry is explicitly tagged USER-DEFINED GEOMETRY.
/// </summary>
public sealed partial class EnvironmentDigitalTwinViewModel : ObservableObject, IDisposable
{
    public const int CoverageGridSize = 96;
    private const int DefaultApLimit = 20;
    private const int OnlineCutoffSeconds = 18;
    private const int MaxUndoDepth = 30;
    private static readonly JsonSerializerOptions SnapshotOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly EnvironmentMapService _mapService;
    private readonly NetworkFilterManager _filter;
    private readonly EnvironmentStreamService _envStream;
    private readonly MeasurementStreamService _measurementStream;
    private readonly BearingStoreService _bearingStore;
    private readonly CompassService _compass;
    private readonly SpatialMemoryStore _spatialMemory;
    private readonly SensingDataService _sensingData;
    private readonly TimeRangeService _timeRange;
    private readonly HistoricalTimelineService _timeline;

    private readonly Stack<string> _undoStack = new();
    private readonly Stack<string> _redoStack = new();
    private readonly SensingThresholdsConfig _thresholds;
    private readonly AttenuationSuggestionEngine _suggestionEngine;
    private bool _userModified;
    private bool _disposed;

    public double[,] CoverageGrid { get; } = new double[CoverageGridSize, CoverageGridSize];
    public List<LiveApMarker> VisibleAps { get; } = new();

    public ObservableCollection<EnvironmentMapSummary> Environments { get; } = new();
    public ObservableCollection<SpatialBlockZone> ActiveZones { get; } = new();
    public ObservableCollection<RfDisturbanceMsg> ActiveDisturbances { get; } = new();
    public ObservableCollection<AttenuationSuggestion> AttenuationSuggestions { get; } = new();
    public ObservableCollection<SpatialHotspot> PersistentHotspots { get; } = new();

    public event Action? SceneDirty;
    public event Action? CoverageDirty;
    public event Action? CameraResetRequested;
    public event Action? CameraFitRequested;

    public TimeRangeService TimeRange => _timeRange;
    public HistoricalTimelineService Timeline => _timeline;
    public BearingStoreService BearingStore => _bearingStore;

    // ── Active Environment ──
    [ObservableProperty] private EnvironmentMap _currentMap = EnvironmentMapService.CreateStarterEnvironment("Default Workspace");
    [ObservableProperty] private EnvironmentMapSummary? _selectedEnvironment;
    [ObservableProperty] private string _environmentName = "Default Workspace";
    [ObservableProperty] private double _floorWidthMeters = 12.0;
    [ObservableProperty] private double _floorLengthMeters = 10.0;
    [ObservableProperty] private string _statusBanner = "USER-DEFINED GEOMETRY · Ready";
    [ObservableProperty] private string _provenanceText = "LIVE · USER-DEFINED GEOMETRY · ESTIMATED COVERAGE";

    // ── Mode & Editor State ──
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Is2DMode))]
    [NotifyPropertyChangedFor(nameof(ModeButtonText))]
    private bool _is3DMode = true;

    public bool Is2DMode => !Is3DMode;
    public string ModeButtonText => Is3DMode ? "3D View" : "2D Floor Plan";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsViewMode))]
    [NotifyPropertyChangedFor(nameof(LeftToolWidth))]
    private bool _isEditMode;

    public bool IsViewMode => !IsEditMode;
    public GridLength LeftToolWidth => IsFullscreen ? new GridLength(0) : new GridLength(168);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LeftToolWidth))]
    [NotifyPropertyChangedFor(nameof(RightPanelWidth))]
    [NotifyPropertyChangedFor(nameof(TimelineVisibility))]
    [NotifyPropertyChangedFor(nameof(FullscreenText))]
    private bool _isFullscreen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RightPanelWidth))]
    private bool _isInspectorExpanded = true;

    public GridLength RightPanelWidth => (!IsFullscreen && IsInspectorExpanded) ? new GridLength(290) : new GridLength(0);
    public Visibility TimelineVisibility => IsFullscreen ? Visibility.Collapsed : Visibility.Visible;
    public string FullscreenText => IsFullscreen ? "Exit Fullscreen" : "Fullscreen";

    [ObservableProperty] private TwinEditTool _activeTool = TwinEditTool.Select;
    [ObservableProperty] private bool _canUndo;
    [ObservableProperty] private bool _canRedo;
    [ObservableProperty] private bool _snapToGrid = true;

    // ── 7 Visual Layers + Grid ──
    [ObservableProperty] private bool _showGrid = true;
    [ObservableProperty] private bool _showWalls = true;
    [ObservableProperty] private bool _showObjects = true;
    [ObservableProperty] private bool _showAps = true;
    [ObservableProperty] private bool _showCoverage = true;
    [ObservableProperty] private bool _showMotion = true;
    [ObservableProperty] private bool _showDisturbances = true;
    [ObservableProperty] private bool _showHistory = true;
    [ObservableProperty] private bool _coverageSelectedApOnly;

    // ── Selection & Inspector ──
    [ObservableProperty] private EnvironmentWall? _selectedWall;
    [ObservableProperty] private EnvironmentObject? _selectedObject;
    [ObservableProperty] private string? _selectedApBssid;
    [ObservableProperty] private string? _selectedZoneId;
    [ObservableProperty] private string? _selectedDisturbanceId;

    [ObservableProperty] private bool _hasObjectSelection;
    [ObservableProperty] private bool _hasWallSelection;
    [ObservableProperty] private string _selName = "";
    [ObservableProperty] private double _selWidth = 1.0;
    [ObservableProperty] private double _selDepth = 0.6;
    [ObservableProperty] private double _selHeight = 0.8;
    [ObservableProperty] private double _selThickness = 0.15;
    [ObservableProperty] private double _selRotation;
    [ObservableProperty] private string _selMaterial = "";
    [ObservableProperty] private string _selAssociatedDisturbance = "";
    [ObservableProperty] private string _selectedApSummary = "Click an AP marker to inspect measured RSSI and bearing source.";
    [ObservableProperty] private string _selectedDisturbanceSummary = "None selected";

    // ── Live Intelligence Readouts ──
    [ObservableProperty] private string _motionConfidenceText = "NO DATA";
    [ObservableProperty] private string _activityClassification = "NO DATA";
    [ObservableProperty] private string _locationStatus = "LOCATION UNCERTAIN";
    [ObservableProperty] private bool _isLocationUncertain = true;
    [ObservableProperty] private int _activeDisturbanceCount;
    [ObservableProperty] private string _disturbanceLabel = "INSUFFICIENT EVIDENCE";
    [ObservableProperty] private int _suggestionCount;
    [ObservableProperty] private AttenuationSuggestion? _selectedSuggestion;
    [ObservableProperty] private string _suggestionEvidenceText = "No qualifying attenuation suggestion (>= 4.5 dB for >= 20s) yet.";
    [ObservableProperty] private string _apCountText = "0 online / 0 total";
    [ObservableProperty] private string _compassText = "N/A";
    [ObservableProperty] private string _lastEventText = "No motion events yet";

    public EnvironmentDigitalTwinViewModel(
        NetworkFilterManager filter,
        EnvironmentStreamService envStream,
        MeasurementStreamService measurementStream,
        BearingStoreService bearingStore,
        CompassService compass,
        SpatialMemoryStore spatialMemory,
        SensingDataService sensingData,
        TimeRangeService timeRange,
        HistoricalTimelineService timeline,
        EnvironmentMapService? mapService = null)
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
        _mapService = mapService ?? new EnvironmentMapService();
        _thresholds = SensingThresholdsConfig.Load();
        _suggestionEngine = new AttenuationSuggestionEngine(
            minAttenuationDb: _thresholds.MinAttenuationDb,
            minDurationSeconds: _thresholds.MinDurationSec);
        SuggestionEvidenceText = $"No qualifying attenuation suggestion (>= {_thresholds.MinAttenuationDb:F1} dB for >= {_thresholds.MinDurationSec:F0}s).";

        CompassText = _compass.StatusText;

        _envStream.StateReceived += OnEnvironmentState;
        _measurementStream.BatchReceived += OnMeasurementBatch;
        _bearingStore.BearingsChanged += OnBearingsChanged;
        _timeline.FrameChanged += OnHistoricalFrame;
        _timeRange.PropertyChanged += OnTimeRangeChanged;

        _ = InitializeAsync();
        if (_envStream.LatestState != null)
            OnEnvironmentState(_envStream.LatestState);
        RefreshVisibleAps();
        RebuildCoverageGrid();
    }

    public EnvironmentFloor ActiveFloor => CurrentMap.GetActiveFloor();

    public async Task InitializeAsync()
    {
        var loaded = await _mapService.LoadOrCreateDefaultAsync();
        RunOnUi(() =>
        {
            if (!_userModified)
                ApplyLoadedMap(loaded);
            RefreshEnvironmentList();
        });
    }

    private void RefreshEnvironmentList()
    {
        Environments.Clear();
        foreach (var s in _mapService.ListEnvironments())
            Environments.Add(s);
        SelectedEnvironment = Environments.FirstOrDefault(e => e.EnvironmentId == CurrentMap.EnvironmentId);
    }

    private void ApplyLoadedMap(EnvironmentMap map)
    {
        CurrentMap = map;
        var f = map.GetActiveFloor();
        EnvironmentName = map.Name;
        FloorWidthMeters = f.WidthMeters;
        FloorLengthMeters = f.LengthMeters;

        ShowGrid = map.Display.ShowGrid;
        ShowWalls = map.Display.ShowWalls;
        ShowObjects = map.Display.ShowObjects;
        ShowAps = map.Display.ShowAps;
        ShowCoverage = map.Display.ShowCoverage;
        ShowMotion = map.Display.ShowMotion;
        ShowDisturbances = map.Display.ShowDisturbances;
        ShowHistory = map.Display.ShowHistory;

        _undoStack.Clear();
        _redoStack.Clear();
        UpdateUndoRedoFlags();
        ClearSelection();
        RebuildCoverageGrid();
        SceneDirty?.Invoke();
    }

    partial void OnSelectedEnvironmentChanged(EnvironmentMapSummary? value)
    {
        if (value == null || value.EnvironmentId == CurrentMap.EnvironmentId) return;
        _ = LoadSelectedAsync(value.EnvironmentId);
    }

    private async Task LoadSelectedAsync(string id)
    {
        var map = await _mapService.LoadAsync(id);
        if (map != null)
            RunOnUi(() =>
            {
                ApplyLoadedMap(map);
                StatusBanner = $"Loaded '{map.Name}' (USER-DEFINED GEOMETRY)";
            });
    }

    partial void OnShowGridChanged(bool value) { CurrentMap.Display.ShowGrid = value; SceneDirty?.Invoke(); }
    partial void OnShowWallsChanged(bool value) { CurrentMap.Display.ShowWalls = value; SceneDirty?.Invoke(); }
    partial void OnShowObjectsChanged(bool value) { CurrentMap.Display.ShowObjects = value; SceneDirty?.Invoke(); }
    partial void OnShowApsChanged(bool value) { CurrentMap.Display.ShowAps = value; SceneDirty?.Invoke(); }
    partial void OnShowCoverageChanged(bool value) { CurrentMap.Display.ShowCoverage = value; RebuildCoverageGrid(); SceneDirty?.Invoke(); }
    partial void OnShowMotionChanged(bool value) { CurrentMap.Display.ShowMotion = value; SceneDirty?.Invoke(); }
    partial void OnShowDisturbancesChanged(bool value) { CurrentMap.Display.ShowDisturbances = value; SceneDirty?.Invoke(); }
    partial void OnShowHistoryChanged(bool value) { CurrentMap.Display.ShowHistory = value; SceneDirty?.Invoke(); }
    partial void OnCoverageSelectedApOnlyChanged(bool value) { RebuildCoverageGrid(); SceneDirty?.Invoke(); }
    partial void OnIs3DModeChanged(bool value) => SceneDirty?.Invoke();

    // ── Environment CRUD Commands ──
    [RelayCommand]
    private async Task NewEnvironment()
    {
        var map = EnvironmentMapService.CreateStarterEnvironment($"Environment {Environments.Count + 1}");
        await _mapService.SaveAsync(map);
        ApplyLoadedMap(map);
        RefreshEnvironmentList();
        StatusBanner = $"Created '{map.Name}' (USER-DEFINED GEOMETRY)";
    }

    [RelayCommand]
    private async Task SaveEnvironment()
    {
        CurrentMap.Name = string.IsNullOrWhiteSpace(EnvironmentName) ? "Unnamed Environment" : EnvironmentName.Trim();
        var f = ActiveFloor;
        f.WidthMeters = Math.Clamp(FloorWidthMeters, 2.0, 200.0);
        f.LengthMeters = Math.Clamp(FloorLengthMeters, 2.0, 200.0);
        await _mapService.SaveAsync(CurrentMap);
        RefreshEnvironmentList();
        StatusBanner = $"Saved '{CurrentMap.Name}' atomically → JSON";
    }

    [RelayCommand]
    private async Task DuplicateEnvironment()
    {
        var copy = await _mapService.DuplicateAsync(CurrentMap, $"{CurrentMap.Name} (Copy)");
        ApplyLoadedMap(copy);
        RefreshEnvironmentList();
        StatusBanner = $"Duplicated → '{copy.Name}'";
    }

    public async Task ExportToFileAsync(string path)
    {
        await _mapService.ExportAsync(CurrentMap, path);
        StatusBanner = $"Exported '{CurrentMap.Name}' → {System.IO.Path.GetFileName(path)}";
    }

    public async Task ImportFromFileAsync(string path)
    {
        var imported = await _mapService.ImportAsync(path);
        ApplyLoadedMap(imported);
        RefreshEnvironmentList();
        StatusBanner = $"Imported '{imported.Name}' (new copy, no overwrite)";
    }

    [RelayCommand] private void Toggle3D() => Is3DMode = !Is3DMode;
    [RelayCommand] private void Set2D() => Is3DMode = false;
    [RelayCommand] private void Set3D() => Is3DMode = true;
    [RelayCommand] private void ToggleEditMode() => IsEditMode = !IsEditMode;
    [RelayCommand] private void ToggleFullscreen() => IsFullscreen = !IsFullscreen;
    [RelayCommand] private void ToggleInspector() => IsInspectorExpanded = !IsInspectorExpanded;
    [RelayCommand] private void ResetCamera() => CameraResetRequested?.Invoke();
    [RelayCommand] private void FitCamera() => CameraFitRequested?.Invoke();

    [RelayCommand]
    private void SetTool(string tool)
    {
        if (Enum.TryParse<TwinEditTool>(tool, ignoreCase: true, out var parsed))
        {
            ActiveTool = parsed;
            if (parsed != TwinEditTool.Select) IsEditMode = true;
        }
    }

    [RelayCommand]
    private void ApplyFloorDimensions()
    {
        PushUndoSnapshot();
        var f = ActiveFloor;
        f.WidthMeters = Math.Clamp(FloorWidthMeters, 2.0, 200.0);
        f.LengthMeters = Math.Clamp(FloorLengthMeters, 2.0, 200.0);
        RebuildCoverageGrid();
        SceneDirty?.Invoke();
        CameraFitRequested?.Invoke();
        StatusBanner = $"Floor resized to {f.WidthMeters:F1} m × {f.LengthMeters:F1} m";
    }

    // ── Undo / Redo (JSON snapshots of ActiveFloor) ──
    public void PushUndoSnapshot()
    {
        _userModified = true;
        var snap = JsonSerializer.Serialize(ActiveFloor, SnapshotOpts);
        _undoStack.Push(snap);
        while (_undoStack.Count > MaxUndoDepth)
        {
            var items = _undoStack.ToArray();
            _undoStack.Clear();
            for (int i = Math.Min(items.Length, MaxUndoDepth) - 1; i >= 0; i--)
                _undoStack.Push(items[i]);
        }
        _redoStack.Clear();
        UpdateUndoRedoFlags();
    }

    [RelayCommand]
    private void Undo()
    {
        if (_undoStack.Count == 0) return;
        _redoStack.Push(JsonSerializer.Serialize(ActiveFloor, SnapshotOpts));
        RestoreFloorSnapshot(_undoStack.Pop());
        UpdateUndoRedoFlags();
        StatusBanner = "Undid last geometry edit";
    }

    [RelayCommand]
    private void Redo()
    {
        if (_redoStack.Count == 0) return;
        _undoStack.Push(JsonSerializer.Serialize(ActiveFloor, SnapshotOpts));
        RestoreFloorSnapshot(_redoStack.Pop());
        UpdateUndoRedoFlags();
        StatusBanner = "Redid geometry edit";
    }

    private void RestoreFloorSnapshot(string json)
    {
        var restored = JsonSerializer.Deserialize<EnvironmentFloor>(json, SnapshotOpts);
        if (restored == null) return;
        int idx = CurrentMap.Floors.FindIndex(f => f.FloorId == restored.FloorId);
        if (idx >= 0) CurrentMap.Floors[idx] = restored;
        else CurrentMap.Floors[0] = restored;
        FloorWidthMeters = restored.WidthMeters;
        FloorLengthMeters = restored.LengthMeters;
        ClearSelection();
        RebuildCoverageGrid();
        SceneDirty?.Invoke();
    }

    private void UpdateUndoRedoFlags()
    {
        CanUndo = _undoStack.Count > 0;
        CanRedo = _redoStack.Count > 0;
    }

    // ── Editing Operations ──
    public EnvironmentWall AddWall(double x1, double y1, double x2, double y2)
    {
        PushUndoSnapshot();
        var w = new EnvironmentWall
        {
            Name = $"Wall {ActiveFloor.Walls.Count + 1}",
            X1 = Snap(x1),
            Y1 = Snap(y1),
            X2 = Snap(x2),
            Y2 = Snap(y2),
            ThicknessMeters = 0.15,
            HeightMeters = 2.6,
            MaterialHint = "Drywall",
            AttenuationDbHint = 3.0,
            UserDefined = true
        };
        ActiveFloor.Walls.Add(w);
        SelectWall(w);
        RebuildCoverageGrid();
        SceneDirty?.Invoke();
        StatusBanner = $"Added user-defined wall ({w.LengthMeters:F2} m)";
        return w;
    }

    public EnvironmentObject AddObject(EnvironmentObjectKind kind, double x, double y)
    {
        PushUndoSnapshot();
        var (w, d, h, color, mat) = kind switch
        {
            EnvironmentObjectKind.Room => (4.0, 3.5, 0.02, "#15213B", "Floor"),
            EnvironmentObjectKind.Door => (0.9, 0.12, 2.1, "#0EA5E9", "Wood"),
            EnvironmentObjectKind.Window => (1.5, 0.12, 1.2, "#38BDF8", "Glass"),
            EnvironmentObjectKind.Obstacle => (0.9, 0.9, 1.5, "#7C3AED", "Barrier"),
            _ => (1.4, 0.7, 0.8, "#334155", "Wood")
        };
        var obj = new EnvironmentObject
        {
            Kind = kind,
            Name = $"{kind} {ActiveFloor.Objects.Count + 1}",
            X = Snap(x),
            Y = Snap(y),
            WidthMeters = w,
            DepthMeters = d,
            HeightMeters = h,
            ColorHex = color,
            MaterialHint = mat,
            UserDefined = true
        };
        ActiveFloor.Objects.Add(obj);
        SelectObject(obj);
        SceneDirty?.Invoke();
        StatusBanner = $"Added user-defined {kind}";
        return obj;
    }

    public void SelectWall(EnvironmentWall wall)
    {
        SelectedWall = wall;
        SelectedObject = null;
        HasWallSelection = true;
        HasObjectSelection = false;
        SelName = wall.Name;
        SelThickness = wall.ThicknessMeters;
        SelHeight = wall.HeightMeters;
        SelMaterial = wall.MaterialHint;
        SelAssociatedDisturbance = wall.AssociatedDisturbanceId ?? "";
        SceneDirty?.Invoke();
    }

    public void SelectObject(EnvironmentObject obj)
    {
        SelectedObject = obj;
        SelectedWall = null;
        HasObjectSelection = true;
        HasWallSelection = false;
        SelName = obj.Name;
        SelWidth = obj.WidthMeters;
        SelDepth = obj.DepthMeters;
        SelHeight = obj.HeightMeters;
        SelRotation = obj.RotationDeg;
        SelMaterial = obj.MaterialHint;
        SelAssociatedDisturbance = obj.AssociatedDisturbanceId ?? "";
        SceneDirty?.Invoke();
    }

    public void SelectAp(string bssid)
    {
        SelectedApBssid = bssid;
        var ap = VisibleAps.FirstOrDefault(a => string.Equals(a.Bssid, bssid, StringComparison.OrdinalIgnoreCase));
        if (ap != null)
        {
            SelectedApSummary = $"{ap.Ssid} ({ap.Bssid})\nRSSI: {ap.RssiDbm} dBm (MEASURED) · Q: {ap.SignalQuality}%\n" +
                                $"Est. ~{ap.DistanceMeters:F1} m @ {ap.BearingDeg:F0}° ({ap.BearingSourceLabel})\n" +
                                $"Var: {ap.Variance:F2} · Age: {(ap.IsFresh ? "Fresh" : $"{ap.SampleAgeMs / 1000.0:F1}s cached")}";
        }
        if (CoverageSelectedApOnly) RebuildCoverageGrid();
        SceneDirty?.Invoke();
    }

    [RelayCommand]
    private void ApplySelectedProperties()
    {
        if (SelectedObject != null)
        {
            PushUndoSnapshot();
            SelectedObject.Name = SelName;
            SelectedObject.WidthMeters = Math.Clamp(SelWidth, 0.2, 200.0);
            SelectedObject.DepthMeters = Math.Clamp(SelDepth, 0.05, 200.0);
            SelectedObject.HeightMeters = Math.Clamp(SelHeight, 0.02, 15.0);
            SelectedObject.RotationDeg = BearingStoreService.NormalizeDeg(SelRotation);
            SelectedObject.MaterialHint = SelMaterial;
            StatusBanner = $"Updated '{SelectedObject.Name}'";
            SceneDirty?.Invoke();
        }
        else if (SelectedWall != null)
        {
            PushUndoSnapshot();
            SelectedWall.Name = SelName;
            SelectedWall.ThicknessMeters = Math.Clamp(SelThickness, 0.05, 2.0);
            SelectedWall.HeightMeters = Math.Clamp(SelHeight, 0.3, 15.0);
            SelectedWall.MaterialHint = SelMaterial;
            RebuildCoverageGrid();
            StatusBanner = $"Updated wall '{SelectedWall.Name}'";
            SceneDirty?.Invoke();
        }
    }

    [RelayCommand]
    private void DeleteSelected()
    {
        if (SelectedObject != null)
        {
            PushUndoSnapshot();
            ActiveFloor.Objects.Remove(SelectedObject);
            ClearSelection();
            SceneDirty?.Invoke();
            StatusBanner = "Deleted selected object";
        }
        else if (SelectedWall != null)
        {
            PushUndoSnapshot();
            ActiveFloor.Walls.Remove(SelectedWall);
            ClearSelection();
            RebuildCoverageGrid();
            SceneDirty?.Invoke();
            StatusBanner = "Deleted selected wall";
        }
    }

    [RelayCommand]
    private void AssociateActiveDisturbance()
    {
        var dist = ActiveDisturbances.FirstOrDefault(d => d.Id == SelectedDisturbanceId)
                   ?? ActiveDisturbances.FirstOrDefault();
        if (dist == null)
        {
            StatusBanner = "No active RF disturbance to associate";
            return;
        }
        if (SelectedObject != null)
        {
            PushUndoSnapshot();
            SelectedObject.AssociatedDisturbanceId = dist.Id;
            SelAssociatedDisturbance = dist.Id;
            StatusBanner = $"Linked observation '{dist.Label}' → user object '{SelectedObject.Name}' (interpretation only)";
            SceneDirty?.Invoke();
        }
        else if (SelectedWall != null)
        {
            PushUndoSnapshot();
            SelectedWall.AssociatedDisturbanceId = dist.Id;
            SelAssociatedDisturbance = dist.Id;
            StatusBanner = $"Linked observation '{dist.Label}' → user wall '{SelectedWall.Name}' (interpretation only)";
            SceneDirty?.Invoke();
        }
        else
        {
            StatusBanner = "Select a user-defined wall or object first";
        }
    }

    [RelayCommand]
    private void ConfirmSuggestionAsSuspectedObstacle(AttenuationSuggestion? suggestion)
    {
        var sug = suggestion ?? SelectedSuggestion ?? AttenuationSuggestions.FirstOrDefault();
        if (sug == null)
        {
            StatusBanner = "No attenuation suggestion selected";
            return;
        }

        // Preserve Undo/Redo and never claim verified geometry, material, or exact coordinates.
        PushUndoSnapshot();
        double size = Math.Clamp(sug.RadiusMeters * 1.4, 0.8, 3.5);
        var suspected = new EnvironmentObject
        {
            Kind = EnvironmentObjectKind.Obstacle,
            Name = $"Suspected Obstacle ({sug.AttenuationDb:F1} dB)",
            X = Snap(sug.WorldX),
            Y = Snap(sug.WorldY),
            WidthMeters = size,
            DepthMeters = size,
            HeightMeters = 1.4,
            ColorHex = "#6B21A8",
            MaterialHint = "Unknown (unconfirmed)",
            Notes = $"SUSPECTED OBSTACLE — UNCONFIRMED RF SHADOW (no verified shape, material, or exact location).\n{sug.FormatEvidenceReport()}",
            UserDefined = true,
            AssociatedDisturbanceId = sug.DisturbanceId
        };
        ActiveFloor.Objects.Add(suspected);
        _suggestionEngine.MarkConfirmed(sug.SuggestionId);
        RefreshSuggestionCollection();
        SelectObject(suspected);
        StatusBanner = $"Confirmed '{suspected.Name}' as user-marked suspected obstacle (unconfirmed shape/material)";
    }

    [RelayCommand]
    private void DismissSuggestion(AttenuationSuggestion? suggestion)
    {
        var sug = suggestion ?? SelectedSuggestion ?? AttenuationSuggestions.FirstOrDefault();
        if (sug == null) return;
        _suggestionEngine.Dismiss(sug.SuggestionId);
        if (SelectedSuggestion?.SuggestionId == sug.SuggestionId)
            SelectedSuggestion = null;
        RefreshSuggestionCollection();
        StatusBanner = "Dismissed POSSIBLE ATTENUATION REGION suggestion";
        SceneDirty?.Invoke();
    }

    [RelayCommand]
    private void ViewSuggestionEvidence(AttenuationSuggestion? suggestion)
    {
        var sug = suggestion ?? SelectedSuggestion ?? AttenuationSuggestions.FirstOrDefault();
        if (sug == null)
        {
            SuggestionEvidenceText = $"No qualifying attenuation suggestion (>= {_thresholds.MinAttenuationDb:F1} dB for >= {_thresholds.MinDurationSec:F0}s).";
            return;
        }
        SelectedSuggestion = sug;
        SuggestionEvidenceText = sug.FormatEvidenceReport();
        StatusBanner = $"Viewing evidence for {sug.Label} (-{sug.AttenuationDb:F1} dB)";
    }

    private void RefreshSuggestionCollection()
    {
        var list = _suggestionEngine.GetVisibleSuggestions();
        AttenuationSuggestions.Clear();
        foreach (var s in list) AttenuationSuggestions.Add(s);
        SuggestionCount = AttenuationSuggestions.Count;
        if (SelectedSuggestion == null && AttenuationSuggestions.Count > 0)
            SelectedSuggestion = AttenuationSuggestions[0];
        SuggestionEvidenceText = SelectedSuggestion != null
            ? SelectedSuggestion.FormatEvidenceReport()
            : $"No qualifying attenuation suggestion (>= {_thresholds.MinAttenuationDb:F1} dB for >= {_thresholds.MinDurationSec:F0}s).";
    }

    public void ClearSelection()
    {
        SelectedObject = null;
        SelectedWall = null;
        HasObjectSelection = false;
        HasWallSelection = false;
        SelName = "";
        SelAssociatedDisturbance = "";
        SceneDirty?.Invoke();
    }

    public double Snap(double v) => SnapToGrid ? Math.Round(v * 4.0) / 4.0 : v;

    // ── Live Streams & Replay ──
    private void OnTimeRangeChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(TimeRangeService.IsLiveMode) or nameof(TimeRangeService.RangeMinutes)))
            return;
        ProvenanceText = _timeRange.IsLiveMode
            ? "LIVE · USER-DEFINED GEOMETRY · ESTIMATED COVERAGE"
            : $"HISTORICAL REPLAY ({_timeRange.RangeMinutes}m) · USER-DEFINED GEOMETRY";
        SceneDirty?.Invoke();
    }

    private void OnBearingsChanged()
    {
        RunOnUi(() =>
        {
            RefreshVisibleAps();
            RebuildCoverageGrid();
            SceneDirty?.Invoke();
        });
    }

    private void OnMeasurementBatch(MeasurementBatch batch)
    {
        if (!_timeRange.IsLiveMode || _disposed) return;
        RefreshVisibleAps();
        RebuildCoverageGrid();
        SceneDirty?.Invoke();
    }

    private void OnEnvironmentState(EnvironmentStateMsg state)
    {
        if (!_timeRange.IsLiveMode || _disposed) return;

        MotionConfidenceText = $"{state.MotionConfidence * 100:F0}%";
        ActivityClassification = state.Classification switch
        {
            EnvironmentClass.HighActivity => "HIGH ACTIVITY",
            EnvironmentClass.ModerateActivity => "MODERATE ACTIVITY",
            EnvironmentClass.LowActivity => "LOW ACTIVITY",
            EnvironmentClass.Transition => "TRANSITION",
            _ => "STATIC"
        };
        LocationStatus = string.IsNullOrWhiteSpace(state.LocationStatus) ? "LOCATION UNCERTAIN" : state.LocationStatus;
        IsLocationUncertain = !string.Equals(LocationStatus, "OK", StringComparison.OrdinalIgnoreCase);

        ActiveZones.Clear();
        foreach (var z in state.Zones)
        {
            double span = LiveSensingViewModel.MaxViewportMeters * 2.0;
            double east = (z.X - 0.5) * span;
            double north = (z.Y - 0.5) * span;
            ActiveZones.Add(new SpatialBlockZone
            {
                ZoneId = z.ZoneId,
                Name = z.Name,
                NormalizedX = z.X,
                NormalizedY = z.Y,
                RadiusNorm = z.Radius,
                MotionPct = z.MotionConfidence * 100.0,
                OccupancyPct = z.OccupancyConfidence * 100.0,
                DistanceMeters = Math.Sqrt(east * east + north * north),
                BearingDeg = BearingStoreService.NormalizeDeg(Math.Atan2(east, north) * 180.0 / Math.PI),
                Uncertainty = z.Uncertainty,
                IsUncertain = z.IsUncertain,
                StatusLabel = z.StatusLabel,
                SupportingApCount = z.SupportingApCount
            });
        }

        ActiveDisturbances.Clear();
        foreach (var d in state.Disturbances) ActiveDisturbances.Add(d);
        ActiveDisturbanceCount = ActiveDisturbances.Count;
        DisturbanceLabel = ActiveDisturbances.Count > 0 ? ActiveDisturbances[0].Label : "INSUFFICIENT EVIDENCE";
        if (ActiveDisturbances.Count > 0)
            SelectedDisturbanceSummary = $"{ActiveDisturbances[0].Label} ({ActiveDisturbances[0].AttenuationDb:F1} dB · {ActiveDisturbances[0].SupportingApCount} APs)";

        bool hasCal = VisibleAps.Any(a => a.BearingSource is "manual" or "compass");
        _suggestionEngine.Evaluate(
            state.Disturbances,
            isFresh: state.FreshApCount > 0,
            viewportSpanMeters: LiveSensingViewModel.MaxViewportMeters * 2.0,
            hasCalibratedBearing: hasCal,
            nowUtc: DateTimeOffset.UtcNow,
            apLabelLookup: bssid =>
            {
                var ap = VisibleAps.FirstOrDefault(a => string.Equals(a.Bssid, bssid, StringComparison.OrdinalIgnoreCase));
                return ap == null ? bssid : $"{ap.Ssid} ({ap.Bssid}, {ap.BearingSourceLabel})";
            });
        RefreshSuggestionCollection();

        if (state.ActiveEvents.Count > 0)
            LastEventText = state.ActiveEvents[0].Description;

        PersistentHotspots.Clear();
        foreach (var h in _spatialMemory.ExtractHotspots(LiveSensingViewModel.MaxViewportMeters, 6))
            PersistentHotspots.Add(h);

        RefreshVisibleAps();
        RebuildCoverageGrid();
        SceneDirty?.Invoke();
    }

    private void OnHistoricalFrame(ReplayFrame frame)
    {
        if (_timeRange.IsLiveMode || _disposed) return;
        RunOnUi(() =>
        {
            MotionConfidenceText = $"{frame.MotionConfidence * 100:F0}%";
            ActivityClassification = frame.Classification;
            LocationStatus = frame.LocationStatus;
            IsLocationUncertain = !string.Equals(LocationStatus, "OK", StringComparison.OrdinalIgnoreCase);

            ActiveZones.Clear();
            foreach (var z in frame.Zones)
            {
                double span = LiveSensingViewModel.MaxViewportMeters * 2.0;
                double east = (z.X - 0.5) * span;
                double north = (z.Y - 0.5) * span;
                ActiveZones.Add(new SpatialBlockZone
                {
                    ZoneId = z.ZoneId,
                    Name = z.Name,
                    NormalizedX = z.X,
                    NormalizedY = z.Y,
                    RadiusNorm = z.Radius,
                    MotionPct = z.MotionConfidence * 100.0,
                    OccupancyPct = z.OccupancyConfidence * 100.0,
                    DistanceMeters = Math.Sqrt(east * east + north * north),
                    BearingDeg = BearingStoreService.NormalizeDeg(Math.Atan2(east, north) * 180.0 / Math.PI),
                    Uncertainty = z.Uncertainty,
                    IsUncertain = z.IsUncertain,
                    StatusLabel = z.StatusLabel,
                    SupportingApCount = z.SupportingApCount
                });
            }

            ActiveDisturbances.Clear();
            foreach (var d in frame.Disturbances)
            {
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
            DisturbanceLabel = ActiveDisturbances.Count > 0 ? ActiveDisturbances[0].Label : "INSUFFICIENT EVIDENCE";
            SceneDirty?.Invoke();
        });
    }

    private void RefreshVisibleAps()
    {
        var now = DateTimeOffset.UtcNow;
        var all = _filter.Networks;
        var online = all.Where(n => n.LastSeen is DateTimeOffset ls && (now - ls).TotalSeconds <= OnlineCutoffSeconds).ToList();

        VisibleAps.Clear();
        foreach (var n in online.OrderByDescending(x => x.LatestRssi).Take(DefaultApLimit))
        {
            double bearing;
            string srcLabel;
            if (_bearingStore.TryGetBearing(n.Bssid, out var deg, out var src))
            {
                bearing = BearingStoreService.NormalizeDeg(deg - _bearingStore.NorthOffsetDeg);
                srcLabel = src switch { "manual" => "CALIBRATED", "compass" => "COMPASS", "location" => "SAVED LOC", _ => "ESTIMATED" };
            }
            else
            {
                bearing = BearingStoreService.NormalizeDeg(n.BearingDegrees - _bearingStore.NorthOffsetDeg);
                srcLabel = "ESTIMATED";
            }

            double dist = Math.Clamp(n.DistanceMeters, 0.25, 45.0);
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
                SampleAgeMs = n.SampleAgeMs,
                ColorHex = n.ChartColorHex
            });
        }
        ApCountText = $"{online.Count} online / {all.Count} total (Top {VisibleAps.Count})";
    }

    /// <summary>
    /// Computes ESTIMATED COVERAGE across the active floor using path-loss + simple wall attenuation.
    /// Explicitly NOT measured coverage (a single laptop cannot measure every room point directly).
    /// </summary>
    public void RebuildCoverageGrid()
    {
        Array.Clear(CoverageGrid, 0, CoverageGrid.Length);
        if (!ShowCoverage || VisibleAps.Count == 0)
        {
            CoverageDirty?.Invoke();
            return;
        }

        var floor = ActiveFloor;
        double hw = floor.WidthMeters * 0.5;
        double hl = floor.LengthMeters * 0.5;
        var walls = floor.Walls;
        var sources = (CoverageSelectedApOnly && !string.IsNullOrEmpty(SelectedApBssid))
            ? VisibleAps.Where(a => string.Equals(a.Bssid, SelectedApBssid, StringComparison.OrdinalIgnoreCase)).ToList()
            : VisibleAps.Take(6).ToList();

        for (int r = 0; r < CoverageGridSize; r++)
        {
            double ny = (r / (double)(CoverageGridSize - 1)) * 2.0 - 1.0;
            double wy = ny * hl;
            for (int c = 0; c < CoverageGridSize; c++)
            {
                double nx = (c / (double)(CoverageGridSize - 1)) * 2.0 - 1.0;
                double wx = nx * hw;

                double bestNorm = 0;
                foreach (var ap in sources)
                {
                    double dx = wx - ap.EastM, dy = wy - ap.NorthM;
                    double dist = Math.Max(0.4, Math.Sqrt(dx * dx + dy * dy));
                    double estRssi = -40.0 - 27.0 * Math.Log10(dist);

                    // Light wall attenuation penalty for user-defined walls crossed by line of sight.
                    if (ShowWalls && walls.Count > 0)
                    {
                        foreach (var w in walls)
                        {
                            if (SegmentsIntersect(ap.EastM, ap.NorthM, wx, wy, w.X1, w.Y1, w.X2, w.Y2))
                                estRssi -= w.AttenuationDbHint;
                        }
                    }

                    double norm = Math.Clamp((estRssi + 95.0) / 60.0, 0, 1);
                    if (norm > bestNorm) bestNorm = norm;
                }
                CoverageGrid[r, c] = bestNorm;
            }
        }
        CoverageDirty?.Invoke();
    }

    private static bool SegmentsIntersect(double ax, double ay, double bx, double by, double cx, double cy, double dx, double dy)
    {
        double d1 = Cross(cx, cy, dx, dy, ax, ay);
        double d2 = Cross(cx, cy, dx, dy, bx, by);
        double d3 = Cross(ax, ay, bx, by, cx, cy);
        double d4 = Cross(ax, ay, bx, by, dx, dy);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    private static double Cross(double ox, double oy, double ax, double ay, double bx, double by) =>
        (ax - ox) * (by - oy) - (ay - oy) * (bx - ox);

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
        _envStream.StateReceived -= OnEnvironmentState;
        _measurementStream.BatchReceived -= OnMeasurementBatch;
        _bearingStore.BearingsChanged -= OnBearingsChanged;
        _timeline.FrameChanged -= OnHistoricalFrame;
        _timeRange.PropertyChanged -= OnTimeRangeChanged;
    }
}
