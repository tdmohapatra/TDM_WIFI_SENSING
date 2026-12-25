using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace StarSensing.Launcher;

public partial class MainWindow : Window
{
    private readonly ServicePaths _paths;
    private readonly ServiceManager _manager;
    private string _logFilter = "All";
    private bool _busy;

    private static readonly SolidColorBrush _green = Freeze("#22C55E");
    private static readonly SolidColorBrush _amber = Freeze("#EAB308");
    private static readonly SolidColorBrush _red = Freeze("#EF4444");
    private static readonly SolidColorBrush _cyan = Freeze("#00F0D0");
    private static readonly SolidColorBrush _muted = Freeze("#64748B");
    private static readonly SolidColorBrush _pillBgActive = Freeze("#0C3D3D");
    private static readonly SolidColorBrush _pillBgIdle = Freeze("#162038");

    public MainWindow()
    {
        InitializeComponent();
        _paths = new ServicePaths();
        _manager = new ServiceManager(_paths);

        ModeText.Text = $"{_paths.ModeLabel}  ·  v{typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "3.5.0"}";
        if (_paths.PythonExe == null)
            IncludePythonCheck.IsChecked = false;

        _manager.SnapshotsUpdated += OnSnapshotsUpdated;
        _manager.LogAdded += OnLogAdded;
        Closing += OnWindowClosing;

        RebuildLogView();
    }

    private void OnSnapshotsUpdated(IReadOnlyDictionary<ManagedServiceId, ServiceSnapshot> snaps)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ApplyCard(snaps[ManagedServiceId.Sql], SqlDot, SqlPill, SqlStatusText, SqlDetailText, null, SqlStartBtn, SqlStopBtn, null);
            ApplyCard(snaps[ManagedServiceId.Python], PyDot, PyPill, PyStatusText, PyDetailText, PyMetaText, PyStartBtn, PyStopBtn, PyRestartBtn);
            ApplyCard(snaps[ManagedServiceId.Engine], EngDot, EngPill, EngStatusText, EngDetailText, EngMetaText, EngStartBtn, EngStopBtn, EngRestartBtn);
            ApplyCard(snaps[ManagedServiceId.Dashboard], DashDot, DashPill, DashStatusText, DashDetailText, DashMetaText, DashStartBtn, DashStopBtn, DashRestartBtn);

            bool engOn = IsRunningLike(snaps[ManagedServiceId.Engine].State);
            bool pyOn = IsRunningLike(snaps[ManagedServiceId.Python].State);
            bool dashOn = IsRunningLike(snaps[ManagedServiceId.Dashboard].State);
            bool sqlOn = IsRunningLike(snaps[ManagedServiceId.Sql].State);

            if (engOn && dashOn && pyOn)
                SummaryText.Text = sqlOn
                    ? "All services running — Full ML + SQL history active."
                    : "Python ML + Engine + Dashboard running (SQL Server stopped).";
            else if (engOn && dashOn)
                SummaryText.Text = "Engine + Dashboard running (C# rule fallback active).";
            else if (!engOn && !pyOn && !dashOn)
                SummaryText.Text = "All sensing services stopped — click START ALL to launch.";
            else
                SummaryText.Text = $"Partial stack active — Python: {snaps[ManagedServiceId.Python].StatusText} | Engine: {snaps[ManagedServiceId.Engine].StatusText} | Dashboard: {snaps[ManagedServiceId.Dashboard].StatusText}";
        });
    }

    private void ApplyCard(
        ServiceSnapshot snap,
        Ellipse dot,
        Border pill,
        TextBlock statusText,
        TextBlock detailText,
        TextBlock? metaText,
        Button startBtn,
        Button stopBtn,
        Button? restartBtn)
    {
        var color = snap.State switch
        {
            ManagedServiceState.Running => _green,
            ManagedServiceState.External => _cyan,
            ManagedServiceState.Starting or ManagedServiceState.Stopping => _amber,
            ManagedServiceState.Error => _red,
            ManagedServiceState.Missing => _amber,
            _ => _muted
        };

        dot.Fill = color;
        pill.Background = IsRunningLike(snap.State) ? _pillBgActive : _pillBgIdle;
        pill.BorderBrush = color;
        statusText.Text = snap.StatusText;
        statusText.Foreground = color;
        detailText.Text = snap.DetailText;

        if (metaText != null)
        {
            string pid = snap.Pid.HasValue ? snap.Pid.Value.ToString() : "—";
            string up = snap.StartedAt.HasValue ? (DateTimeOffset.UtcNow - snap.StartedAt.Value).ToString(@"hh\:mm\:ss") : "—";
            metaText.Text = $"PID: {pid}  ·  Uptime: {up}";
        }

        bool busyOrMissing = _busy || snap.State == ManagedServiceState.Missing;
        bool running = IsRunningLike(snap.State);
        startBtn.IsEnabled = !busyOrMissing && !running && snap.State != ManagedServiceState.Starting;
        stopBtn.IsEnabled = !_busy && (running || snap.State == ManagedServiceState.Starting);
        if (restartBtn != null)
            restartBtn.IsEnabled = !busyOrMissing && running;
    }

    private static bool IsRunningLike(ManagedServiceState s) =>
        s is ManagedServiceState.Running or ManagedServiceState.External;

    private async Task RunBusyAsync(Func<Task> action)
    {
        _busy = true;
        StartAllBtn.IsEnabled = false;
        StopAllBtn.IsEnabled = false;
        try { await action(); }
        finally
        {
            _busy = false;
            StartAllBtn.IsEnabled = true;
            StopAllBtn.IsEnabled = true;
        }
    }

    private async void OnStartAll(object sender, RoutedEventArgs e) =>
        await RunBusyAsync(() => _manager.StartAllAsync(IncludePythonCheck.IsChecked == true));

    private async void OnStopAll(object sender, RoutedEventArgs e) =>
        await RunBusyAsync(() => _manager.StopAllAsync());

    private async void OnRefresh(object sender, RoutedEventArgs e) => await _manager.PollAsync();
    private async void OnSqlStart(object sender, RoutedEventArgs e) => await RunBusyAsync(() => _manager.StartServiceAsync(ManagedServiceId.Sql));
    private async void OnSqlStop(object sender, RoutedEventArgs e) => await RunBusyAsync(() => _manager.StopServiceAsync(ManagedServiceId.Sql));
    private async void OnPyStart(object sender, RoutedEventArgs e) => await RunBusyAsync(() => _manager.StartServiceAsync(ManagedServiceId.Python));
    private async void OnPyStop(object sender, RoutedEventArgs e) => await RunBusyAsync(() => _manager.StopServiceAsync(ManagedServiceId.Python));
    private async void OnPyRestart(object sender, RoutedEventArgs e) => await RunBusyAsync(() => _manager.RestartServiceAsync(ManagedServiceId.Python));
    private async void OnEngStart(object sender, RoutedEventArgs e) => await RunBusyAsync(() => _manager.StartServiceAsync(ManagedServiceId.Engine));
    private async void OnEngStop(object sender, RoutedEventArgs e) => await RunBusyAsync(() => _manager.StopServiceAsync(ManagedServiceId.Engine));
    private async void OnEngRestart(object sender, RoutedEventArgs e) => await RunBusyAsync(() => _manager.RestartServiceAsync(ManagedServiceId.Engine));
    private async void OnDashStart(object sender, RoutedEventArgs e) => await RunBusyAsync(() => _manager.StartServiceAsync(ManagedServiceId.Dashboard));
    private async void OnDashStop(object sender, RoutedEventArgs e) => await RunBusyAsync(() => _manager.StopServiceAsync(ManagedServiceId.Dashboard));
    private async void OnDashRestart(object sender, RoutedEventArgs e) => await RunBusyAsync(() => _manager.RestartServiceAsync(ManagedServiceId.Dashboard));

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo { FileName = _paths.RootDir, UseShellExecute = true }); }
        catch { }
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag)
        {
            _logFilter = tag;
            RebuildLogView();
        }
    }

    private void OnLogAdded(LogEntry entry)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_logFilter != "All" && !entry.Source.Equals(_logFilter, StringComparison.OrdinalIgnoreCase))
                return;
            LogBox.AppendText(entry.Formatted + Environment.NewLine);
            if (AutoScrollCheck.IsChecked == true)
                LogBox.ScrollToEnd();
        });
    }

    private void RebuildLogView()
    {
        if (LogBox == null) return;
        var sb = new StringBuilder();
        foreach (var entry in _manager.GetLogsSnapshot())
        {
            if (_logFilter != "All" && !entry.Source.Equals(_logFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            sb.AppendLine(entry.Formatted);
        }
        LogBox.Text = sb.ToString();
        if (AutoScrollCheck?.IsChecked == true)
            LogBox.ScrollToEnd();
    }

    private void OnCopyLogs(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(LogBox.Text))
            Clipboard.SetText(LogBox.Text);
    }

    private void OnClearLogs(object sender, RoutedEventArgs e)
    {
        _manager.ClearLogs();
        LogBox.Clear();
    }

    private async void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_manager.HasAnyRunningService())
        {
            _manager.Dispose();
            return;
        }

        var choice = MessageBox.Show(
            "Stop STAR_SENSING services started by this launcher before closing?\n\nYes = Stop Dashboard, Engine & Python\nNo = Leave them running\nCancel = Stay open",
            "STAR_SENSING Control Center",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        if (choice == MessageBoxResult.Cancel)
        {
            e.Cancel = true;
            return;
        }

        if (choice == MessageBoxResult.Yes)
        {
            e.Cancel = true;
            Closing -= OnWindowClosing;
            await RunBusyAsync(() => _manager.StopAllAsync());
            _manager.Dispose();
            Close();
            return;
        }

        _manager.Dispose();
    }

    private static SolidColorBrush Freeze(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
}
