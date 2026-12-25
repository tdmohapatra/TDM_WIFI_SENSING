using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StarSensing.Core.Protos;
using StarSensing.Dashboard.Services;

namespace StarSensing.Dashboard.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly GrpcClientService _grpcService;
    private readonly BearingStoreService _bearingStore = new();
    private readonly NetworkFilterManager _networkFilterManager;
    private readonly MeasurementStreamService _measurementStream;
    private readonly EnvironmentStreamService _environmentStream;
    private readonly SensingDataService _sensingData = new();
    private readonly CompassService _compass = new();
    private readonly TimeRangeService _timeRange = new();
    private readonly HistoricalTimelineService _timeline;

    [ObservableProperty] private string _connectionStatus = "Connecting to Engine (:5050)...";
    [ObservableProperty] private string _engineBadge = "ENGINE: CONNECTING";
    [ObservableProperty] private string _mlBadge = "ML: WAITING";
    [ObservableProperty] private string _rateBadge = "RF: calibrating";
    [ObservableProperty] private string _locationBadge = "LOCATION UNCERTAIN";
    [ObservableProperty] private bool _isEngineOnline;
    [ObservableProperty] private bool _isPythonActive;
    [ObservableProperty] private bool _isLocationUncertain = true;

    [ObservableProperty] private bool _soundEnabled = true;
    [ObservableProperty] private bool _clickSoundEnabled = false;
    [ObservableProperty] private bool _isSidebarExpanded = true;
    [ObservableProperty] private int _selectedTabIndex;

    public GridLength SidebarWidth => new(IsSidebarExpanded ? 210 : 64);
    public Visibility SidebarLabelVisibility => IsSidebarExpanded ? Visibility.Visible : Visibility.Collapsed;

    partial void OnSoundEnabledChanged(bool value) => SoundService.Enabled = value;
    partial void OnClickSoundEnabledChanged(bool value) => SoundService.ClicksEnabled = value;
    partial void OnIsSidebarExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(SidebarWidth));
        OnPropertyChanged(nameof(SidebarLabelVisibility));
    }

    public TimeRangeService TimeRange => _timeRange;
    public HistoricalTimelineService Timeline => _timeline;
    public BearingStoreService BearingStore => _bearingStore;
    public CompassService Compass => _compass;

    public SignalMonitorViewModel SignalMonitorVM { get; }
    public HeatmapViewModel HeatmapVM { get; }
    public RadarViewModel RadarVM { get; }
    public MotionViewModel MotionVM { get; }
    public AreaMapViewModel AreaMapVM { get; }
    public NetworkOpsViewModel NetworkOpsVM { get; }
    public SolidViewViewModel SolidViewVM { get; }

    public MainViewModel()
    {
        SoundService.ClicksEnabled = _clickSoundEnabled;
        _networkFilterManager = new NetworkFilterManager(_bearingStore);
        _grpcService = new GrpcClientService();
        _measurementStream = new MeasurementStreamService(_networkFilterManager);
        _environmentStream = new EnvironmentStreamService(_networkFilterManager);
        _timeline = new HistoricalTimelineService(_sensingData, _timeRange);
        _compass.Initialize();
        _ = _bearingStore.InitializeAsync();

        _environmentStream.ConnectionChanged += OnStreamConnectionChanged;
        _environmentStream.StateReceived += UpdateStatusFromState;

        ConnectCommand.Execute(null);

        SignalMonitorVM = new SignalMonitorViewModel(_grpcService, _networkFilterManager, _environmentStream, _bearingStore, _measurementStream);
        HeatmapVM = new HeatmapViewModel(_grpcService, _networkFilterManager, _environmentStream, _bearingStore, _timeRange, _timeline, _sensingData, _measurementStream);
        RadarVM = new RadarViewModel(_grpcService, _networkFilterManager, _environmentStream, _measurementStream);
        MotionVM = new MotionViewModel(_environmentStream, _sensingData, _timeRange, _timeline);
        AreaMapVM = new AreaMapViewModel(_grpcService, _networkFilterManager, _environmentStream, _bearingStore, _compass, _timeline, _timeRange, _measurementStream);
        NetworkOpsVM = new NetworkOpsViewModel();
        SolidViewVM = new SolidViewViewModel(_grpcService, _networkFilterManager, _environmentStream, _measurementStream);

        _measurementStream.Start(_grpcService);
        _environmentStream.Start(_grpcService);
    }

    private void OnStreamConnectionChanged(bool connected)
    {
        var disp = Application.Current?.Dispatcher;
        void Apply()
        {
            IsEngineOnline = connected;
            if (!connected)
            {
                EngineBadge = "ENGINE: RECONNECTING";
                MlBadge = "ML: OFFLINE";
                IsPythonActive = false;
                ConnectionStatus = "Reconnecting to Engine (:5050)...";
            }
            else if (_environmentStream.LatestState == null)
            {
                EngineBadge = "ENGINE: ONLINE";
                ConnectionStatus = "Connected to Engine (:5050) · Waiting for fresh scan...";
            }
        }
        if (disp != null && !disp.CheckAccess()) disp.BeginInvoke(Apply);
        else Apply();
    }

    private void UpdateStatusFromState(EnvironmentStateMsg state)
    {
        IsEngineOnline = true;
        EngineBadge = "ENGINE: ONLINE";

        string src = string.IsNullOrWhiteSpace(state.Source) ? "Unknown" : state.Source;
        IsPythonActive = string.Equals(src, "Python", StringComparison.OrdinalIgnoreCase);
        MlBadge = IsPythonActive
            ? (string.IsNullOrWhiteSpace(state.ModelHealth) ? "PYTHON ML" : $"PYTHON · {state.ModelHealth}")
            : "FALLBACK RULE";

        string rate = state.EffectiveSampleRateHz > 0 ? $"{state.EffectiveSampleRateHz:F2} Hz" : "calibrating";
        RateBadge = $"{rate} · {state.FreshApCount} fresh / {state.DuplicateApCount} cached";

        string loc = string.IsNullOrWhiteSpace(state.LocationStatus) ? "LOCATION UNCERTAIN" : state.LocationStatus;
        IsLocationUncertain = !string.Equals(loc, "OK", StringComparison.OrdinalIgnoreCase);
        LocationBadge = IsLocationUncertain ? "LOCATION UNCERTAIN" : "LOCATION OK";

        ConnectionStatus = $"Engine OK · {src} · {RateBadge} · {state.ModelHealth} · {LocationBadge}";
    }

    [RelayCommand] private void ToggleSidebar() => IsSidebarExpanded = !IsSidebarExpanded;
    [RelayCommand] private void Navigate(string indexStr) { if (int.TryParse(indexStr, out var i)) SelectedTabIndex = i; }

    [RelayCommand]
    private void Connect()
    {
        try
        {
            _grpcService.Connect();
            ConnectionStatus = "Connecting to Engine (:5050)...";
            _measurementStream.Start(_grpcService);
            _environmentStream.Start(_grpcService);
        }
        catch
        {
            IsEngineOnline = false;
            EngineBadge = "ENGINE: OFFLINE";
            ConnectionStatus = "Failed to connect to Engine (:5050)";
        }
    }

    public void Dispose()
    {
        _measurementStream.Dispose();
        _environmentStream.Dispose();
        _compass.Dispose();
    }
}
