using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace StarSensing.Launcher;

public sealed record DiagnosticItem(string Component, string Status, string Detail);

/// <summary>
/// Collects system diagnostics and exports/copies reports with strict secret redaction.
/// </summary>
public sealed class DiagnosticsService
{
    private static readonly Regex SecretRegex = new(
        @"(?i)(password|pwd|token|secret|api[_-]?key|setup_install_password)(\s*[""']?\s*[=:]\s*)(?:""[^""]*""|'[^']*'|[^;\r\n""']+)",
        RegexOptions.Compiled);
    private static readonly Regex BearerRegex = new(
        @"(?i)(Bearer\s+)\S+",
        RegexOptions.Compiled);

    private readonly ServicePaths _paths;
    private readonly SqlSetupService _sql;
    private readonly PythonSetupService _python;

    public DiagnosticsService(ServicePaths paths, SqlSetupService sql, PythonSetupService python)
    {
        _paths = paths;
        _sql = sql;
        _python = python;
    }

    public async Task<IReadOnlyList<DiagnosticItem>> RunAsync(string server, string database, bool useWinAuth, string? sqlUser, string? sqlPwd)
    {
        var items = new List<DiagnosticItem>
        {
            new(".NET Runtime", "OK", $"{RuntimeInformation.FrameworkDescription} ({RuntimeInformation.ProcessArchitecture})"),
            new("Windows OS", "OK", RuntimeInformation.OSDescription),
            new("Mode / Root", "OK", $"{_paths.ModeLabel} · {_paths.RootDir}")
        };

        // Wi-Fi adapter check
        string wifi = await RunCmdAsync("netsh", "wlan show interfaces");
        bool hasWifi = wifi.Contains("Name", StringComparison.OrdinalIgnoreCase) && !wifi.Contains("There is no wireless interface", StringComparison.OrdinalIgnoreCase);
        items.Add(new("Wi-Fi Adapter", hasWifi ? "OK" : "WARN", hasWifi ? "Wireless interface detected" : "No active Wi-Fi interface found"));

        // Windows Location Services
        string locStatus = CheckLocationServices();
        items.Add(new("Location Services", locStatus == "Allow" ? "OK" : "WARN", $"Consent: {locStatus} (needed for Windows Wi-Fi scans)"));

        // SQL Server
        var instances = await _sql.DetectInstancesAsync();
        items.Add(new("SQL Instances", instances.Count > 0 ? "OK" : "MISSING",
            instances.Count > 0 ? string.Join(", ", instances.Select(i => $"{i.ServiceName}={i.Status}")) : "No local SQL Server services detected"));

        var sqlCheck = await _sql.ValidateAsync(server, database, useWinAuth, sqlUser, sqlPwd);
        items.Add(new("SQL Connection", sqlCheck.Connected ? "OK" : "FAIL", Redact(sqlCheck.Message)));
        items.Add(new("Database Schema", sqlCheck.DatabaseExists && sqlCheck.MissingTables.Count == 0 ? "OK" : "WARN",
            sqlCheck.DatabaseExists ? $"{sqlCheck.ExistingTables.Count} table(s) present, {sqlCheck.MissingTables.Count} missing" : "Database not created yet"));

        // Python
        var py = await _python.InspectAsync();
        items.Add(new("Python", py.HasVenv ? "OK" : "WARN", py.SystemPythonText));
        items.Add(new("Python venv", py.HasVenv ? "OK" : "MISSING", py.HasVenv ? "Found" : "Missing (C# fallback available)"));
        items.Add(new("Python ML Deps", py.HasTensorFlow && py.HasGrpc ? "OK" : "WARN", py.PackagesText));
        items.Add(new("ML Models", py.Models.All(m => m.Status == "PRESENT") ? "OK" : "WARN",
            string.Join(", ", py.Models.Select(m => $"{m.Name}={m.Status}"))));

        // Ports & binaries
        bool p5050 = await IsPortOpenAsync(_paths.EnginePort);
        bool p5051 = await IsPortOpenAsync(_paths.PythonPort);
        items.Add(new($"Engine Port :{_paths.EnginePort}", p5050 ? "LISTENING" : "IDLE", p5050 ? "Accepting gRPC connections" : "Not running"));
        items.Add(new($"Python Port :{_paths.PythonPort}", p5051 ? "LISTENING" : "IDLE", p5051 ? "Accepting gRPC connections" : "Not running"));
        items.Add(new("Dashboard EXE", _paths.DashboardExe != null ? "OK" : "MISSING", _paths.DashboardExe ?? "Not built/found"));

        return items;
    }

    public static string FormatRedactedReport(IEnumerable<DiagnosticItem> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"STAR_SENSING Diagnostics Report ({DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine(new string('=', 64));
        foreach (var item in items)
            sb.AppendLine($"[{item.Status,-9}] {item.Component,-20} : {Redact(item.Detail)}");
        sb.AppendLine(new string('=', 64));
        sb.AppendLine("Note: Passwords, tokens, and connection secrets are automatically redacted.");
        return sb.ToString();
    }

    public static string Redact(string text) =>
        string.IsNullOrEmpty(text)
            ? ""
            : BearerRegex.Replace(SecretRegex.Replace(text, "$1$2***REDACTED***"), "$1***REDACTED***");

    private static string CheckLocationServices()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location");
            return key?.GetValue("Value")?.ToString() ?? "Unknown";
        }
        catch { return "Unknown"; }
    }

    private static async Task<bool> IsPortOpenAsync(int port)
    {
        try
        {
            using var c = new TcpClient();
            using var cts = new CancellationTokenSource(250);
            await c.ConnectAsync("127.0.0.1", port, cts.Token);
            return c.Connected;
        }
        catch { return false; }
    }

    private static async Task<string> RunCmdAsync(string exe, string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe, Arguments = args, UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardOutput = true
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            string s = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            return s;
        }
        catch { return ""; }
    }
}
