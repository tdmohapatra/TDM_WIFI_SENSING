using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace StarSensing.Launcher;

public enum ManagedServiceId { Sql, Python, Engine, Dashboard }

public enum ManagedServiceState { Stopped, Starting, Running, External, Stopping, Missing, Error }

public sealed record ServiceSnapshot(
    ManagedServiceId Id,
    ManagedServiceState State,
    string StatusText,
    int? Pid,
    DateTimeOffset? StartedAt,
    string DetailText);

public sealed record LogEntry(DateTimeOffset Timestamp, string Source, string Message, bool IsError = false)
{
    public string Formatted => $"[{Timestamp.LocalDateTime:HH:mm:ss}] [{Source,-9}] {Message}";
}

/// <summary>
/// Supervises SQL Server, Python ML (:5051), Engine (:5050), and Dashboard with ordered
/// one-click Start All / Stop All, per-service control, health probes, and bounded log capture.
/// </summary>
public sealed class ServiceManager : IDisposable
{
    private const int MaxLogEntries = 600;
    private readonly ServicePaths _paths;
    private readonly Dictionary<ManagedServiceId, Process?> _owned = new();
    private readonly Dictionary<ManagedServiceId, DateTimeOffset?> _startedAt = new();
    private readonly Dictionary<ManagedServiceId, ManagedServiceState> _transient = new();
    private readonly List<LogEntry> _logs = new(MaxLogEntries);
    private readonly object _logLock = new();
    private readonly object _procLock = new();
    private readonly Timer _pollTimer;
    private volatile bool _disposed;
    private int _pollingFlag;

    public ServicePaths Paths => _paths;
    public event Action<IReadOnlyDictionary<ManagedServiceId, ServiceSnapshot>>? SnapshotsUpdated;
    public event Action<LogEntry>? LogAdded;

    public ServiceManager(ServicePaths paths)
    {
        _paths = paths;
        foreach (ManagedServiceId id in Enum.GetValues<ManagedServiceId>())
        {
            _owned[id] = null;
            _startedAt[id] = null;
        }

        _pollTimer = new Timer(_ => _ = PollAsync(), null, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(1500));
        Log("System", $"Launcher ready ({_paths.ModeLabel}) — Root: {_paths.RootDir}");
    }

    public IReadOnlyList<LogEntry> GetLogsSnapshot()
    {
        lock (_logLock) return _logs.ToList();
    }

    public void ClearLogs()
    {
        lock (_logLock) _logs.Clear();
    }

    public bool HasAnyRunningService()
    {
        foreach (var kv in _owned)
        {
            if (kv.Value != null && !kv.Value.HasExited) return true;
        }
        return false;
    }

    public async Task StartAllAsync(bool includePython)
    {
        Log("System", includePython ? "Starting full stack (Python → Engine → Dashboard)..." : "Starting Engine → Dashboard (C# Fallback)...");

        var sqlState = await QuerySqlServiceStateAsync();
        if (sqlState != ManagedServiceState.Running)
            Log("SQL", "SQL Server is offline — live sensing works, but SQL persistence/replay is UNAVAILABLE until SQL is started.", isError: false);
        else
            Log("SQL", $"SQL service '{_paths.SqlServiceName}' is running.");

        if (includePython)
        {
            if (_paths.PythonExe == null || _paths.PythonScript == null)
            {
                Log("Python", "Python venv/server.py not found — Engine will run C# rule-based fallback.", isError: false);
            }
            else
            {
                await StartServiceAsync(ManagedServiceId.Python);
                bool pyReady = await WaitForTcpPortAsync(_paths.PythonPort, 35);
                Log("Python", pyReady
                    ? $"gRPC port :{_paths.PythonPort} is ready."
                    : $"Port :{_paths.PythonPort} not ready after 35s — Engine will use C# fallback until ready.", !pyReady);
            }
        }

        await StartServiceAsync(ManagedServiceId.Engine);
        bool engReady = await WaitForTcpPortAsync(_paths.EnginePort, 20);
        Log("Engine", engReady
            ? $"gRPC port :{_paths.EnginePort} is ready."
            : $"Port :{_paths.EnginePort} did not respond within 20s.", !engReady);

        await StartServiceAsync(ManagedServiceId.Dashboard);
        await PollAsync();
    }

    public async Task StopAllAsync()
    {
        Log("System", "Stopping Dashboard, Engine, and Python (leaving SQL Server untouched)...");
        await StopServiceAsync(ManagedServiceId.Dashboard);
        await StopServiceAsync(ManagedServiceId.Engine);
        await StopServiceAsync(ManagedServiceId.Python);
        await PollAsync();
    }

    public async Task RestartServiceAsync(ManagedServiceId id)
    {
        await StopServiceAsync(id);
        await Task.Delay(500);
        await StartServiceAsync(id);
        if (id == ManagedServiceId.Python) await WaitForTcpPortAsync(_paths.PythonPort, 30);
        if (id == ManagedServiceId.Engine) await WaitForTcpPortAsync(_paths.EnginePort, 15);
        await PollAsync();
    }

    public async Task StartServiceAsync(ManagedServiceId id)
    {
        switch (id)
        {
            case ManagedServiceId.Sql:
                await ControlSqlServiceAsync(start: true);
                break;

            case ManagedServiceId.Python:
                if (await IsTcpOpenAsync(_paths.PythonPort))
                {
                    Log("Python", $"Already listening on :{_paths.PythonPort}.");
                    return;
                }
                if (_paths.PythonExe == null || _paths.PythonScript == null || _paths.PythonWorkDir == null)
                {
                    Log("Python", "Python venv or server.py not found.", isError: true);
                    return;
                }
                _transient[id] = ManagedServiceState.Starting;
                StartManagedProcess(id, _paths.PythonExe, "server.py", _paths.PythonWorkDir, captureOutput: true, isPython: true);
                break;

            case ManagedServiceId.Engine:
                if (await IsTcpOpenAsync(_paths.EnginePort))
                {
                    Log("Engine", $"Already listening on :{_paths.EnginePort}.");
                    return;
                }
                if (_paths.EngineExe == null || _paths.EngineWorkDir == null)
                {
                    Log("Engine", "StarSensing.Engine.exe not found. Build or publish the solution first.", isError: true);
                    return;
                }
                _transient[id] = ManagedServiceState.Starting;
                StartManagedProcess(id, _paths.EngineExe, "", _paths.EngineWorkDir, captureOutput: true, isPython: false);
                break;

            case ManagedServiceId.Dashboard:
                if (Process.GetProcessesByName("StarSensing.Dashboard").Length > 0)
                {
                    Log("Dashboard", "Dashboard is already running.");
                    return;
                }
                if (_paths.DashboardExe == null || _paths.DashboardWorkDir == null)
                {
                    Log("Dashboard", "StarSensing.Dashboard.exe not found. Build or publish the solution first.", isError: true);
                    return;
                }
                _transient[id] = ManagedServiceState.Starting;
                StartManagedProcess(id, _paths.DashboardExe, "", _paths.DashboardWorkDir, captureOutput: false, isPython: false);
                break;
        }
        await PollAsync();
    }

    public async Task StopServiceAsync(ManagedServiceId id)
    {
        if (id == ManagedServiceId.Sql)
        {
            await ControlSqlServiceAsync(start: false);
            await PollAsync();
            return;
        }

        _transient[id] = ManagedServiceState.Stopping;
        string name = id.ToString();

        var owned = _owned[id];
        if (owned != null)
        {
            try
            {
                if (!owned.HasExited)
                {
                    if (id == ManagedServiceId.Dashboard)
                    {
                        owned.CloseMainWindow();
                        if (!owned.WaitForExit(2500))
                            owned.Kill(entireProcessTree: true);
                    }
                    else
                    {
                        owned.Kill(entireProcessTree: true);
                        owned.WaitForExit(3000);
                    }
                }
            }
            catch (Exception ex)
            {
                Log(name, $"Stop error: {ex.Message}", isError: true);
            }
            finally
            {
                owned.Dispose();
                _owned[id] = null;
                _startedAt[id] = null;
            }
        }

        // Also clean up any externally launched instances when user explicitly clicks Stop.
        await StopExternalIfPresentAsync(id);
        _transient.Remove(id);
        Log(name, "Stopped.");
        await PollAsync();
    }

    private void StartManagedProcess(ManagedServiceId id, string exe, string args, string workDir, bool captureOutput, bool isPython)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = captureOutput,
            RedirectStandardOutput = captureOutput,
            RedirectStandardError = captureOutput
        };

        foreach (var kv in _paths.EnvVars)
        {
            if (kv.Key.Equals("SETUP_INSTALL_PASSWORD", StringComparison.OrdinalIgnoreCase)) continue;
            psi.Environment[kv.Key] = kv.Value;
        }
        // Inject DPAPI-decrypted SQL password ONLY into child process memory when SQL Auth is enabled.
        if (_paths.EnvVars.TryGetValue("SQL_AUTH_MODE", out var authMode) &&
            authMode.Equals("Sql", StringComparison.OrdinalIgnoreCase))
        {
            string? pwd = SecretStore.LoadSqlPassword();
            if (!string.IsNullOrEmpty(pwd))
            {
                string server = _paths.EnvVars.GetValueOrDefault("SQL_SERVER", "localhost");
                string db = _paths.EnvVars.GetValueOrDefault("SQL_DATABASE", "StarSensing");
                string user = _paths.EnvVars.GetValueOrDefault("SQL_USER", "");
                string fullCs = SqlSetupService.BuildConnectionString(server, db, useWindowsAuth: false, user, pwd);
                psi.Environment["SQL_CONNECTION_STRING"] = fullCs;
                psi.Environment["STAR_SENSING_CS"] = fullCs;
                if (id == ManagedServiceId.Engine)
                    psi.Environment["ConnectionStrings__StarSensing"] = fullCs;
            }
        }
        if (isPython)
            psi.Environment["PYTHONUNBUFFERED"] = "1";

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        string srcName = id.ToString();

        if (captureOutput)
        {
            proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log(srcName, e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log(srcName, e.Data, isError: !e.Data.Contains("oneDNN") && !e.Data.Contains("INFO")); };
        }

        proc.Exited += (_, _) =>
        {
            if (_disposed) return;
            int exitCode = -1;
            try { exitCode = proc.ExitCode; } catch { }
            lock (_procLock)
            {
                if (ReferenceEquals(_owned.GetValueOrDefault(id), proc))
                {
                    _owned[id] = null;
                    _startedAt[id] = null;
                    _transient.Remove(id);
                }
            }
            Log(srcName, $"Exited (code {exitCode}).");
            _ = PollAsync();
        };

        try
        {
            proc.Start();
            if (captureOutput)
            {
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
            }
            lock (_procLock)
            {
                _owned[id] = proc;
                _startedAt[id] = DateTimeOffset.UtcNow;
                _transient.Remove(id);
            }
            Log(srcName, $"Started (PID {proc.Id}).");
        }
        catch (Exception ex)
        {
            _transient[id] = ManagedServiceState.Error;
            Log(srcName, $"Failed to start: {ex.Message}", isError: true);
            proc.Dispose();
        }
    }

    private async Task StopExternalIfPresentAsync(ManagedServiceId id)
    {
        try
        {
            if (id == ManagedServiceId.Dashboard)
            {
                foreach (var p in Process.GetProcessesByName("StarSensing.Dashboard"))
                {
                    p.CloseMainWindow();
                    if (!p.WaitForExit(2000)) p.Kill(entireProcessTree: true);
                    p.Dispose();
                }
            }
            else if (id == ManagedServiceId.Engine)
            {
                foreach (var p in Process.GetProcessesByName("StarSensing.Engine"))
                {
                    p.Kill(entireProcessTree: true);
                    p.Dispose();
                }
                await KillPortListenerAsync(_paths.EnginePort);
            }
            else if (id == ManagedServiceId.Python)
            {
                await KillPortListenerAsync(_paths.PythonPort);
            }
        }
        catch { /* Best-effort cleanup */ }
    }

    private static async Task KillPortListenerAsync(int port)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -Command \"Get-NetTCPConnection -LocalPort {port} -State Listen -ErrorAction SilentlyContinue | ForEach-Object {{ Stop-Process -Id $_.OwningProcess -Force -ErrorAction SilentlyContinue }}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p != null) await p.WaitForExitAsync();
        }
        catch { }
    }

    private async Task ControlSqlServiceAsync(bool start)
    {
        string verb = start ? "start" : "stop";
        Log("SQL", $"Requesting '{verb}' on service '{_paths.SqlServiceName}'...");
        var (code, output) = await RunScAsync($"{verb} \"{_paths.SqlServiceName}\"");
        if (code == 5)
        {
            Log("SQL", "Administrator permission required — prompting UAC...");
            try
            {
                using var elev = Process.Start(new ProcessStartInfo
                {
                    FileName = "sc.exe",
                    Arguments = $"{verb} \"{_paths.SqlServiceName}\"",
                    Verb = "runas",
                    UseShellExecute = true
                });
                if (elev != null) await elev.WaitForExitAsync();
            }
            catch (Exception ex)
            {
                Log("SQL", $"UAC cancelled or failed: {ex.Message}", isError: true);
            }
        }
        else if (code != 0)
        {
            Log("SQL", $"sc.exe {verb} returned {code}: {output.Trim()}", isError: true);
        }
        else
        {
            Log("SQL", $"Service '{_paths.SqlServiceName}' {verb} command sent.");
        }
    }

    private async Task<ManagedServiceState> QuerySqlServiceStateAsync()
    {
        var (code, output) = await RunScAsync($"query \"{_paths.SqlServiceName}\"");
        if (code != 0)
            return await IsTcpOpenAsync(_paths.SqlPort) ? ManagedServiceState.External : ManagedServiceState.Missing;

        if (output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase)) return ManagedServiceState.Running;
        if (output.Contains("START_PENDING", StringComparison.OrdinalIgnoreCase)) return ManagedServiceState.Starting;
        if (output.Contains("STOP_PENDING", StringComparison.OrdinalIgnoreCase)) return ManagedServiceState.Stopping;
        return ManagedServiceState.Stopped;
    }

    private static async Task<(int ExitCode, string Output)> RunScAsync(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return (-1, "");
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            string text = await outTask;
            string err = await errTask;
            return (p.ExitCode, string.IsNullOrWhiteSpace(err) ? text : text + "\n" + err);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    public async Task PollAsync()
    {
        if (_disposed || Interlocked.CompareExchange(ref _pollingFlag, 1, 0) != 0) return;
        try
        {
            var result = new Dictionary<ManagedServiceId, ServiceSnapshot>();

            // SQL Server
            var sqlState = await QuerySqlServiceStateAsync();
            result[ManagedServiceId.Sql] = new ServiceSnapshot(
                ManagedServiceId.Sql,
                sqlState,
                FormatState(sqlState),
                null,
                null,
                $"Service: {_paths.SqlServiceName} · Optional (history/replay)");

            // Python ML
            var pyOwned = _owned[ManagedServiceId.Python];
            bool pyAlive = pyOwned != null && !pyOwned.HasExited;
            bool pyPort = await IsTcpOpenAsync(_paths.PythonPort);
            var pyState = _transient.TryGetValue(ManagedServiceId.Python, out var pyT) ? pyT
                : _paths.PythonExe == null ? ManagedServiceState.Missing
                : pyAlive ? (pyPort ? ManagedServiceState.Running : ManagedServiceState.Starting)
                : pyPort ? ManagedServiceState.External
                : ManagedServiceState.Stopped;
            result[ManagedServiceId.Python] = new ServiceSnapshot(
                ManagedServiceId.Python, pyState,
                pyState == ManagedServiceState.Running ? $"RUNNING · :{_paths.PythonPort}" : FormatState(pyState),
                pyAlive ? pyOwned!.Id : null,
                pyAlive ? _startedAt[ManagedServiceId.Python] : null,
                _paths.PythonExe == null ? "Python venv not found (Engine uses C# fallback)" : $"Port :{_paths.PythonPort} · Optional ML (LSTM/CNN/Zones)");

            // Engine
            var engOwned = _owned[ManagedServiceId.Engine];
            bool engAlive = engOwned != null && !engOwned.HasExited;
            bool engPort = await IsTcpOpenAsync(_paths.EnginePort);
            var engExtProcs = Process.GetProcessesByName("StarSensing.Engine");
            var engState = _transient.TryGetValue(ManagedServiceId.Engine, out var engT) ? engT
                : _paths.EngineExe == null && !engPort ? ManagedServiceState.Missing
                : engAlive ? (engPort ? ManagedServiceState.Running : ManagedServiceState.Starting)
                : engPort || engExtProcs.Length > 0 ? ManagedServiceState.External
                : ManagedServiceState.Stopped;
            int? engPid = engAlive ? engOwned!.Id : (engExtProcs.Length > 0 ? engExtProcs[0].Id : null);
            foreach (var p in engExtProcs) p.Dispose();
            result[ManagedServiceId.Engine] = new ServiceSnapshot(
                ManagedServiceId.Engine, engState,
                engState == ManagedServiceState.Running ? $"RUNNING · :{_paths.EnginePort}" : FormatState(engState),
                engPid,
                engAlive ? _startedAt[ManagedServiceId.Engine] : null,
                _paths.EngineExe == null ? "Engine executable missing — build solution" : $"Port :{_paths.EnginePort} · Wi-Fi scanner & gRPC");

            // Dashboard
            var dashOwned = _owned[ManagedServiceId.Dashboard];
            bool dashAlive = dashOwned != null && !dashOwned.HasExited;
            var dashExtProcs = Process.GetProcessesByName("StarSensing.Dashboard");
            var dashState = _transient.TryGetValue(ManagedServiceId.Dashboard, out var dashT) ? dashT
                : _paths.DashboardExe == null && dashExtProcs.Length == 0 ? ManagedServiceState.Missing
                : dashAlive ? ManagedServiceState.Running
                : dashExtProcs.Length > 0 ? ManagedServiceState.External
                : ManagedServiceState.Stopped;
            int? dashPid = dashAlive ? dashOwned!.Id : (dashExtProcs.Length > 0 ? dashExtProcs[0].Id : null);
            foreach (var p in dashExtProcs) p.Dispose();
            result[ManagedServiceId.Dashboard] = new ServiceSnapshot(
                ManagedServiceId.Dashboard, dashState,
                FormatState(dashState),
                dashPid,
                dashAlive ? _startedAt[ManagedServiceId.Dashboard] : null,
                _paths.DashboardExe == null ? "Dashboard executable missing — build solution" : "WPF v4.0 Live Sensing & Digital Twin");

            SnapshotsUpdated?.Invoke(result);
        }
        catch (Exception ex)
        {
            Log("System", $"Poll error: {ex.Message}", isError: true);
        }
        finally
        {
            Interlocked.Exchange(ref _pollingFlag, 0);
        }
    }

    private static string FormatState(ManagedServiceState s) => s switch
    {
        ManagedServiceState.Running => "RUNNING",
        ManagedServiceState.External => "RUNNING (EXT)",
        ManagedServiceState.Starting => "STARTING...",
        ManagedServiceState.Stopping => "STOPPING...",
        ManagedServiceState.Missing => "NOT FOUND",
        ManagedServiceState.Error => "ERROR",
        _ => "STOPPED"
    };

    private static async Task<bool> WaitForTcpPortAsync(int port, int timeoutSec)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < timeoutSec)
        {
            if (await IsTcpOpenAsync(port)) return true;
            await Task.Delay(350);
        }
        return false;
    }

    private static async Task<bool> IsTcpOpenAsync(int port)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(250);
            await client.ConnectAsync("127.0.0.1", port, cts.Token);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private void Log(string source, string message, bool isError = false)
    {
        var entry = new LogEntry(DateTimeOffset.UtcNow, source, DiagnosticsService.Redact(message.TrimEnd()), isError);
        lock (_logLock)
        {
            _logs.Add(entry);
            while (_logs.Count > MaxLogEntries)
                _logs.RemoveAt(0);
        }
        LogAdded?.Invoke(entry);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer.Dispose();
        foreach (var kv in _owned)
            kv.Value?.Dispose();
    }
}
