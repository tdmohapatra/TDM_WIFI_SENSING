using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace StarSensing.Launcher;

public partial class MainWindow : Window
{
    private readonly ServicePaths _paths;
    private readonly ServiceManager _manager;
    private readonly SqlSetupService _sqlService = new();
    private readonly PythonSetupService _pythonService;
    private readonly DiagnosticsService _diagService;
    private readonly PerformanceMonitorService _perfMonitor = new();
    private readonly LabeledSessionService _sessionService = new();
    private readonly DispatcherTimer _perfTimer;
    private Guid? _activeSessionId;
    private DateTimeOffset? _activeSessionStart;
    private IReadOnlyList<DiagnosticItem> _lastDiag = Array.Empty<DiagnosticItem>();
    private CancellationTokenSource? _pyTaskCts;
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
        _pythonService = new PythonSetupService(_paths);
        _diagService = new DiagnosticsService(_paths, _sqlService, _pythonService);

        ModeText.Text = $"{_paths.ModeLabel}  ·  v{typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "4.0.0"}";
        if (_paths.PythonExe == null)
            IncludePythonCheck.IsChecked = false;

        RecLabelCombo.ItemsSource = LabeledSessionService.ValidLabels;
        RecLabelCombo.SelectedIndex = 0;

        _perfTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _perfTimer.Tick += (_, _) => SamplePerf();

        SqlServerBox.Text = _paths.EnvVars.GetValueOrDefault("SQL_SERVER", "localhost");
        SqlDbBox.Text = _paths.EnvVars.GetValueOrDefault("SQL_DATABASE", "StarSensing");
        bool isSqlAuth = _paths.EnvVars.GetValueOrDefault("SQL_AUTH_MODE", "Windows").Equals("Sql", StringComparison.OrdinalIgnoreCase);
        SqlWinAuthCheck.IsChecked = !isSqlAuth;
        SqlUserBox.Text = _paths.EnvVars.GetValueOrDefault("SQL_USER", "");
        SqlCredsPanel.Visibility = isSqlAuth ? Visibility.Visible : Visibility.Collapsed;

        _manager.SnapshotsUpdated += OnSnapshotsUpdated;
        _manager.LogAdded += OnLogAdded;
        Closing += OnWindowClosing;

        RebuildLogView();
        RefreshConfigSummary();
        _ = LoadSqlInstancesAsync();
    }

    private void RefreshConfigSummary()
    {
        string auth = SqlWinAuthCheck.IsChecked == true
            ? "Windows Integrated Authentication"
            : $"SQL Auth (User: {SqlUserBox.Text}, DPAPI password stored: {SecretStore.HasSavedSqlPassword})";

        ConfigSummaryText.Text = $"""
            STAR_SENSING CONFIGURATION SUMMARY (no secrets shown)
            ======================================================
            Mode             : {_paths.ModeLabel}
            Root Directory   : {_paths.RootDir}
            Engine EXE       : {_paths.EngineExe ?? "NOT FOUND"}
            Engine Port      : :{_paths.EnginePort}
            Dashboard EXE    : {_paths.DashboardExe ?? "NOT FOUND"}
            Python Dir       : {_pythonService.PythonDir}
            Python venv      : {(File.Exists(_pythonService.VenvPython) ? _pythonService.VenvPython : "MISSING (C# fallback available)")}
            Python Port      : :{_paths.PythonPort}
            SQL Service      : {_paths.SqlServiceName}
            SQL Server       : {SqlServerBox.Text}
            SQL Database     : {SqlDbBox.Text}
            SQL Auth Mode    : {auth}

            SYSTEM REQUIREMENTS
            -------------------
            • Windows 10/11 (64-bit) with Wi-Fi adapter & Location Services enabled
            • .NET 10 SDK (or published self-contained win-x64 bundle)
            • SQL Server Express/Developer (optional — live sensing works offline)
            • Python 3.10+ + venv + requirements.txt (optional — C# rule fallback)
            """;
    }

    // ── Control Center Tab ──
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
                    : "Python ML + Engine + Dashboard running (SQL Server offline — no persistence).";
            else if (engOn && dashOn)
                SummaryText.Text = "Engine + Dashboard running (C# rule fallback active).";
            else if (!engOn && !pyOn && !dashOn)
                SummaryText.Text = "All sensing services stopped — click START ALL to launch.";
            else
                SummaryText.Text = $"Partial stack active — Python: {snaps[ManagedServiceId.Python].StatusText} | Engine: {snaps[ManagedServiceId.Engine].StatusText} | Dashboard: {snaps[ManagedServiceId.Dashboard].StatusText}";
        });
    }

    private void ApplyCard(ServiceSnapshot snap, Ellipse dot, Border pill, TextBlock statusText, TextBlock detailText,
        TextBlock? metaText, Button startBtn, Button stopBtn, Button? restartBtn)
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
        if (restartBtn != null) restartBtn.IsEnabled = !busyOrMissing && running;
    }

    private static bool IsRunningLike(ManagedServiceState s) => s is ManagedServiceState.Running or ManagedServiceState.External;

    private async Task RunBusyAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        StartAllBtn.IsEnabled = false;
        StopAllBtn.IsEnabled = false;
        try { await action(); }
        catch (Exception ex) { SummaryText.Text = $"Operation error: {DiagnosticsService.Redact(ex.Message)}"; }
        finally { _busy = false; StartAllBtn.IsEnabled = true; StopAllBtn.IsEnabled = true; }
    }

    private async void OnStartAll(object sender, RoutedEventArgs e) => await RunBusyAsync(() => _manager.StartAllAsync(IncludePythonCheck.IsChecked == true));
    private async void OnStopAll(object sender, RoutedEventArgs e) => await RunBusyAsync(() => _manager.StopAllAsync());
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
    private void OnOpenFolder(object sender, RoutedEventArgs e) { try { Process.Start(new ProcessStartInfo { FileName = _paths.RootDir, UseShellExecute = true }); } catch { } }

    // ── SQL Server Setup Wizard ──
    private async Task LoadSqlInstancesAsync()
    {
        var list = await _sqlService.DetectInstancesAsync();
        SqlInstancesCombo.ItemsSource = list;
        if (list.Count > 0)
        {
            SqlInstancesCombo.SelectedItem = list.FirstOrDefault(i => i.ServiceName.Equals(_paths.SqlServiceName, StringComparison.OrdinalIgnoreCase)) ?? list[0];
            SqlWizardStatus.Text = $"Detected {list.Count} local SQL Server instance(s).";
        }
        else
        {
            SqlWizardStatus.Text = "No local SQL Server services detected. Install SQL Server Express if persistence/replay is desired.";
        }
    }

    private async void OnSqlDetect(object sender, RoutedEventArgs e) => await LoadSqlInstancesAsync();

    private void OnSqlInstanceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SqlInstancesCombo.SelectedItem is SqlInstanceInfo info)
            SqlServerBox.Text = info.ServerAddress;
    }

    private async void OnSqlStartSelected(object sender, RoutedEventArgs e)
    {
        if (SqlInstancesCombo.SelectedItem is SqlInstanceInfo info)
            _paths.EnvVars["SQL_SERVICE_NAME"] = info.ServiceName;
        await RunBusyAsync(() => _manager.StartServiceAsync(ManagedServiceId.Sql));
        await LoadSqlInstancesAsync();
    }

    private void OnSqlAuthModeChanged(object sender, RoutedEventArgs e)
    {
        if (SqlCredsPanel == null) return;
        SqlCredsPanel.Visibility = SqlWinAuthCheck.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        RefreshConfigSummary();
    }

    private string? GetSqlPasswordForUse() =>
        !string.IsNullOrEmpty(SqlPwdBox.Password) ? SqlPwdBox.Password : SecretStore.LoadSqlPassword();

    private async void OnSqlTest(object sender, RoutedEventArgs e)
    {
        SqlWizardStatus.Text = "Testing SQL connection and inspecting schema...";
        bool winAuth = SqlWinAuthCheck.IsChecked == true;
        var res = await _sqlService.ValidateAsync(SqlServerBox.Text, SqlDbBox.Text, winAuth, SqlUserBox.Text, winAuth ? null : GetSqlPasswordForUse());
        SqlWizardStatus.Text = DiagnosticsService.Redact(res.Message);
        SqlWizardStatus.Foreground = res.Connected ? _green : _red;
        SqlTablesText.Text = res.Connected
            ? $"Present ({res.ExistingTables.Count}): {(res.ExistingTables.Count > 0 ? string.Join(", ", res.ExistingTables) : "none")}\n" +
              $"Missing ({res.MissingTables.Count}): {(res.MissingTables.Count > 0 ? string.Join(", ", res.MissingTables) : "none")}"
            : "Connection failed — cannot inspect tables.";
    }

    private async void OnSqlInitSchema(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            $"Create database '{SqlDbBox.Text}' (if missing) and initialize any missing tables on '{SqlServerBox.Text}'?\n\nThis operation is non-destructive and will NEVER delete existing databases or records.",
            "Confirm Non-Destructive Schema Initialization",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            bool winAuth = SqlWinAuthCheck.IsChecked == true;
            string msg = await _sqlService.EnsureDatabaseAndSchemaAsync(SqlServerBox.Text, SqlDbBox.Text, winAuth, SqlUserBox.Text, winAuth ? null : GetSqlPasswordForUse());
            SqlWizardStatus.Text = msg;
            SqlWizardStatus.Foreground = _green;
            OnSqlTest(sender, e);
        }
        catch (Exception ex)
        {
            SqlWizardStatus.Text = $"Schema init failed: {DiagnosticsService.Redact(ex.Message)}";
            SqlWizardStatus.Foreground = _red;
        }
    }

    private void OnSqlSaveConfig(object sender, RoutedEventArgs e)
    {
        bool winAuth = SqlWinAuthCheck.IsChecked == true;
        string svc = (SqlInstancesCombo.SelectedItem as SqlInstanceInfo)?.ServiceName ?? _paths.SqlServiceName;
        SqlSetupService.SaveConfiguration(_paths, SqlServerBox.Text, SqlDbBox.Text, svc, winAuth, SqlUserBox.Text, winAuth ? null : GetSqlPasswordForUse());
        SqlWizardStatus.Text = winAuth
            ? "Saved Windows Auth config to appsettings.json and .env (no passwords stored)."
            : "Saved SQL Auth config (username/server only in files; password encrypted via Windows DPAPI).";
        SqlWizardStatus.Foreground = _cyan;
        RefreshConfigSummary();
    }

    // ── Python ML Setup Wizard ──
    private async void OnPyCheck(object sender, RoutedEventArgs e)
    {
        PyEnvSummaryText.Text = "Inspecting Python environment...";
        var rep = await _pythonService.InspectAsync();
        PyEnvSummaryText.Text = $"System: {rep.SystemPythonText}\nVenv: {rep.VenvText}\nPackages: {rep.PackagesText}\nPort: {rep.PortStatusText}";
        PyModelsList.ItemsSource = rep.Models;
        RefreshConfigSummary();
    }

    private async Task RunPyOpAsync(string label, Func<CancellationToken, Task<int>> op)
    {
        if (_pyTaskCts != null) { AppendPyLog("Another Python setup task is already running."); return; }
        _pyTaskCts = new CancellationTokenSource();
        PyCancelBtn.IsEnabled = true;
        PyCheckBtn.IsEnabled = PyVenvBtn.IsEnabled = PyDepsBtn.IsEnabled = PyTrainBtn.IsEnabled = false;
        AppendPyLog($"=== {label} ===");
        try
        {
            int code = await op(_pyTaskCts.Token);
            AppendPyLog($"=== {label} finished (exit code {code}) ===");
        }
        finally
        {
            _pyTaskCts.Dispose();
            _pyTaskCts = null;
            PyCancelBtn.IsEnabled = false;
            PyCheckBtn.IsEnabled = PyVenvBtn.IsEnabled = PyDepsBtn.IsEnabled = PyTrainBtn.IsEnabled = true;
            OnPyCheck(this, new RoutedEventArgs());
        }
    }

    private async void OnPyCreateVenv(object sender, RoutedEventArgs e)
    {
        await RunPyOpAsync("Create venv", ct => _pythonService.CreateVenvAsync(AppendPyLog, ct));
        _paths.RefreshPythonPaths();
    }

    private async void OnPyInstallDeps(object sender, RoutedEventArgs e) =>
        await RunPyOpAsync("Install requirements.txt", ct => _pythonService.InstallDependenciesAsync(AppendPyLog, ct));

    private async void OnPyVerifyModels(object sender, RoutedEventArgs e)
    {
        AppendPyLog("=== Verify Keras/sklearn models ===");
        string res = await _pythonService.VerifyModelsAsync(CancellationToken.None);
        AppendPyLog(res);
    }

    private async void OnPyTestServer(object sender, RoutedEventArgs e)
    {
        var rep = await _pythonService.InspectAsync();
        AppendPyLog($"Port probe: {rep.PortStatusText}");
    }

    private string BuildActiveSqlConnectionString()
    {
        bool winAuth = SqlWinAuthCheck.IsChecked == true;
        return SqlSetupService.BuildConnectionString(SqlServerBox.Text, SqlDbBox.Text, winAuth, SqlUserBox.Text, winAuth ? null : GetSqlPasswordForUse());
    }

    private async void OnPyTrainModels(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "Train LSTM & CNN models from REAL completed sessions in dbo.Labeled_Sessions?\n\n" +
            "• Never uses synthetic data or heuristic self-labels.\n" +
            "• Splits train/test by WHOLE session (no leakage) and compares against the rule baseline.\n" +
            "• Candidates are ONLY promoted to models\\*.keras when holdout F1 >= rule baseline.\n" +
            "• Existing models are backed up to models\\backups\\ first.",
            "Confirm Real Ground-Truth Training",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        string cs = BuildActiveSqlConnectionString();
        await RunPyOpAsync("Train real ground-truth models (20 epochs)", ct => _pythonService.TrainModelsAsync(20, AppendPyLog, ct, cs));
    }

    private void OnPyCancelTask(object sender, RoutedEventArgs e) => _pyTaskCts?.Cancel();

    private void AppendPyLog(string line)
    {
        Dispatcher.BeginInvoke(() =>
        {
            PySetupLogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {DiagnosticsService.Redact(line)}{Environment.NewLine}");
            PySetupLogBox.ScrollToEnd();
        });
    }

    // ── Diagnostics Tab ──
    private async void OnRunDiagnostics(object sender, RoutedEventArgs e)
    {
        bool winAuth = SqlWinAuthCheck.IsChecked == true;
        _lastDiag = await _diagService.RunAsync(SqlServerBox.Text, SqlDbBox.Text, winAuth, SqlUserBox.Text, winAuth ? null : GetSqlPasswordForUse());
        DiagList.ItemsSource = _lastDiag;
    }

    private void OnCopyDiagReport(object sender, RoutedEventArgs e)
    {
        if (_lastDiag.Count == 0) { MessageBox.Show("Run Diagnostics first."); return; }
        Clipboard.SetText(DiagnosticsService.FormatRedactedReport(_lastDiag));
    }

    private void OnExportDiagReport(object sender, RoutedEventArgs e)
    {
        if (_lastDiag.Count == 0) { MessageBox.Show("Run Diagnostics first."); return; }
        var dlg = new SaveFileDialog { Filter = "Text Report (*.txt)|*.txt", FileName = $"star_sensing_diagnostics_{DateTime.Now:yyyyMMdd_HHmm}.txt" };
        if (dlg.ShowDialog() == true)
            File.WriteAllText(dlg.FileName, DiagnosticsService.FormatRedactedReport(_lastDiag));
    }

    // ── Performance & Accuracy Tab ──
    private void OnMainTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_perfTimer == null || !ReferenceEquals(sender, MainTabs)) return;
        if (PerfTab?.IsSelected == true)
        {
            SamplePerf();
            _ = LoadSessionsAsync();
            _perfTimer.Start();
        }
        else
        {
            _perfTimer.Stop();
        }
    }

    private void SamplePerf()
    {
        PerfList.ItemsSource = _perfMonitor.SampleAll();
        PerfStatusText.Text = _perfMonitor.IsBenchmarking
            ? $"Recording benchmark — {_perfMonitor.SampleCount}/240 samples captured (started {_perfMonitor.BenchmarkStartedAt?.LocalDateTime:HH:mm:ss}). UI FPS ≠ RF scan Hz."
            : $"Live snapshot ({_perfMonitor.SampleCount} benchmark samples stored) — polls only while this tab is visible. UI FPS ≠ RF scan Hz.";

        if (_activeSessionId.HasValue && _activeSessionStart.HasValue)
        {
            var elapsed = DateTimeOffset.UtcNow - _activeSessionStart.Value;
            SessionRecStatusText.Text = $"● RECORDING '{RecLabelCombo.SelectedItem}' ({elapsed:mm\\:ss})";
            SessionRecStatusText.Foreground = _red;
        }
    }

    private async Task LoadSessionsAsync()
    {
        try
        {
            var (rows, summary) = await _sessionService.GetSessionsAsync(BuildActiveSqlConnectionString());
            SessionsList.ItemsSource = rows;
            SessionSummaryText.Text = summary;
        }
        catch (Exception ex)
        {
            SessionSummaryText.Text = $"SQL unavailable — cannot load dbo.Labeled_Sessions ({DiagnosticsService.Redact(ex.Message)})";
        }
    }

    private async void OnRecStart(object sender, RoutedEventArgs e)
    {
        string label = RecLabelCombo.SelectedItem?.ToString() ?? "empty_room";
        try
        {
            var id = await _sessionService.StartSessionAsync(BuildActiveSqlConnectionString(), label, RecNotesBox.Text);
            _activeSessionId = id;
            _activeSessionStart = DateTimeOffset.UtcNow;
            RecStartBtn.IsEnabled = false;
            RecStopBtn.IsEnabled = true;
            RecLabelCombo.IsEnabled = false;
            SessionRecStatusText.Text = $"● RECORDING '{label}' (00:00)";
            SessionRecStatusText.Foreground = _red;
            await LoadSessionsAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(DiagnosticsService.Redact(ex.Message), "Failed to start labeled session", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnRecStop(object sender, RoutedEventArgs e)
    {
        if (!_activeSessionId.HasValue) return;
        try
        {
            await _sessionService.EndSessionAsync(BuildActiveSqlConnectionString(), _activeSessionId.Value);
            _activeSessionId = null;
            _activeSessionStart = null;
            RecStartBtn.IsEnabled = true;
            RecStopBtn.IsEnabled = false;
            RecLabelCombo.IsEnabled = true;
            SessionRecStatusText.Text = "Saved session";
            SessionRecStatusText.Foreground = _green;
            RecNotesBox.Clear();
            await LoadSessionsAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(DiagnosticsService.Redact(ex.Message), "Failed to stop labeled session", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnRecDelete(object sender, RoutedEventArgs e)
    {
        if (SessionsList.SelectedItem is not LabeledSessionRow row) return;
        if (_activeSessionId == row.SessionId) { MessageBox.Show("Stop the active recording before deleting it."); return; }
        var confirm = MessageBox.Show($"Delete labeled session '{row.Label}' ({row.StartedText}, {row.DurationText})?", "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;
        try
        {
            await _sessionService.DeleteSessionAsync(BuildActiveSqlConnectionString(), row.SessionId);
            await LoadSessionsAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(DiagnosticsService.Redact(ex.Message), "Delete failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnRecRefresh(object sender, RoutedEventArgs e) => await LoadSessionsAsync();

    private void OnPerfStart(object sender, RoutedEventArgs e)
    {
        _perfMonitor.StartBenchmark();
        PerfStartBtn.IsEnabled = false;
        PerfStopBtn.IsEnabled = true;
        SamplePerf();
        _perfTimer.Start();
    }

    private void OnPerfStop(object sender, RoutedEventArgs e)
    {
        _perfMonitor.StopBenchmark();
        PerfStartBtn.IsEnabled = true;
        PerfStopBtn.IsEnabled = false;
        SamplePerf();
    }

    private void OnPerfExport(object sender, RoutedEventArgs e)
    {
        var report = DiagnosticsService.Redact(_perfMonitor.BuildReport());
        var dlg = new SaveFileDialog
        {
            Filter = "Text Report (*.txt)|*.txt",
            FileName = $"star_sensing_perf_{DateTime.Now:yyyyMMdd_HHmm}.txt"
        };
        if (dlg.ShowDialog() == true)
            File.WriteAllText(dlg.FileName, report);
    }

    // ── Logs & Shutdown ──
    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag) { _logFilter = tag; RebuildLogView(); }
    }

    private void OnLogAdded(LogEntry entry)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_logFilter != "All" && !entry.Source.Equals(_logFilter, StringComparison.OrdinalIgnoreCase)) return;
            LogBox.AppendText(entry.Formatted + Environment.NewLine);
            if (AutoScrollCheck.IsChecked == true) LogBox.ScrollToEnd();
        });
    }

    private void RebuildLogView()
    {
        if (LogBox == null) return;
        var sb = new StringBuilder();
        foreach (var entry in _manager.GetLogsSnapshot())
        {
            if (_logFilter != "All" && !entry.Source.Equals(_logFilter, StringComparison.OrdinalIgnoreCase)) continue;
            sb.AppendLine(entry.Formatted);
        }
        LogBox.Text = sb.ToString();
        if (AutoScrollCheck?.IsChecked == true) LogBox.ScrollToEnd();
    }

    private void OnCopyLogs(object sender, RoutedEventArgs e) { if (!string.IsNullOrEmpty(LogBox.Text)) Clipboard.SetText(LogBox.Text); }
    private void OnClearLogs(object sender, RoutedEventArgs e) { _manager.ClearLogs(); LogBox.Clear(); }

    private async void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _perfTimer.Stop();
        var cts = _pyTaskCts;
        if (cts != null) { try { cts.Cancel(); } catch { } }

        if (_activeSessionId.HasValue)
        {
            var endChoice = MessageBox.Show(
                "A ground-truth labeled session is currently recording.\n\nYes = Stop & save session before closing\nNo = Leave unfinished\nCancel = Stay open",
                "Active Labeled Session", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
            if (endChoice == MessageBoxResult.Cancel) { e.Cancel = true; _perfTimer.Start(); return; }
            if (endChoice == MessageBoxResult.Yes)
            {
                e.Cancel = true;
                try { await _sessionService.EndSessionAsync(BuildActiveSqlConnectionString(), _activeSessionId.Value); } catch { }
                _activeSessionId = null;
                _activeSessionStart = null;
                Closing -= OnWindowClosing;
                if (_manager.HasAnyRunningService())
                    await _manager.StopAllAsync();
                _manager.Dispose();
                Close();
                return;
            }
        }

        if (!_manager.HasAnyRunningService()) { _manager.Dispose(); return; }

        var choice = MessageBox.Show(
            "Stop STAR_SENSING services started by this launcher before closing?\n\nYes = Stop Dashboard, Engine & Python\nNo = Leave them running\nCancel = Stay open",
            "STAR_SENSING Control Center", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

        if (choice == MessageBoxResult.Cancel) { e.Cancel = true; return; }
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
