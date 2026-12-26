using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StarSensing.Core.Protos;
using StarSensing.Dashboard.Services;
using StarSensing.Dashboard.Services.NetworkIntel;

namespace StarSensing.Dashboard.ViewModels;

/// <summary>
/// Single cached ViewModel coordinating all STAR_SENSING v4.1.0 Network Intelligence capabilities.
/// Runs completely independently of Engine (:5050), Python (:5051), and SQL Server.
/// Reuses the existing shared NetworkFilterManager and SpatialMemoryStore — zero duplicate scanners.
/// </summary>
public sealed partial class NetworkIntelViewModel : ObservableObject, IDisposable
{
    private readonly NetworkFilterManager _filter;
    private readonly EnvironmentStreamService _envStream;
    private readonly SpatialMemoryStore _spatialMemory;
    private readonly NetworkIntelStore _store;
    private readonly NetworkProbeService _probe;
    private readonly ChannelAnalysisService _channels = new();
    private readonly WifiSecurityAuditService _security = new();
    private readonly NetworkAlertService _alerts = new();
    private readonly NetworkDiagnosticsService _diagnostics = new();
    private readonly DispatcherTimer _uiRefreshTimer;

    private readonly Dictionary<string, double> _baselineRssi = new(StringComparer.OrdinalIgnoreCase);
    private NetworkIntelConfig _config;
    private DateTimeOffset _lastPersistUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastSecurityAuditUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public ObservableCollection<NetworkProbeSample> Samples { get; } = new();
    public ObservableCollection<NetworkProbeSample> FilteredHistory { get; } = new();
    public ObservableCollection<NetworkOutageEvent> Outages { get; } = new();
    public ObservableCollection<OutageBucket> OutagePatterns { get; } = new();
    public ObservableCollection<NetworkAlert> ActiveAlerts { get; } = new();
    public ObservableCollection<NetworkAlert> AlertHistory { get; } = new();
    public ObservableCollection<ChannelScore> Channels { get; } = new();
    public ObservableCollection<DiagnosticStep> DiagnosticSteps { get; } = new();
    public ObservableCollection<SecurityFinding> SecurityFindings { get; } = new();
    public ObservableCollection<CoverageSpot> CoverageSpots { get; } = new();
    public ObservableCollection<RfChangeItem> RfChanges { get; } = new();
    public ObservableCollection<AlertRuleConfig> AlertRules { get; } = new();
    public ObservableCollection<string> RecentEvents { get; } = new();

    public event Action? TelemetryUpdated;
    public event Action? ChannelsUpdated;
    public event Action? CoverageUpdated;

    [ObservableProperty] private NetworkIntelSection _activeSection = NetworkIntelSection.NetworkOverview;
    [ObservableProperty] private string _statusMessage = "Network Intelligence ready — monitoring independently of RF sensing.";

    // ── Live Overview KPIs ──
    [ObservableProperty] private string _wifiStateText = "Checking...";
    [ObservableProperty] private string _ssidText = "—";
    [ObservableProperty] private string _adapterText = "—";
    [ObservableProperty] private string _linkDetailsText = "—";
    [ObservableProperty] private int _healthScore;
    [ObservableProperty] private string _healthScoreText = "--";
    [ObservableProperty] private string _healthLabel = "INITIALIZING";
    [ObservableProperty] private string _healthColorHex = "#00F0D0";
    [ObservableProperty] private string _gatewayLatencyText = "N/A";
    [ObservableProperty] private string _internetLatencyText = "N/A";
    [ObservableProperty] private string _packetLossText = "N/A";
    [ObservableProperty] private string _jitterText = "N/A";
    [ObservableProperty] private string _dnsHealthText = "N/A";
    [ObservableProperty] private string _gatewayIpText = "—";
    [ObservableProperty] private int _activeAlertCount;
    [ObservableProperty] private int _outageCount;
    [ObservableProperty] private string _channelAdviceBanner = "Waiting for Wi-Fi channel observations...";
    [ObservableProperty] private string _aiDiagnosticText = "Collecting initial probe samples...";
    [ObservableProperty] private string _securitySummaryText = "Click 'Run Security Audit' to inspect nearby AP encryption posture.";
    [ObservableProperty] private string _historySearch = "";
    [ObservableProperty] private string _alertSeverityFilter = "ALL";
    [ObservableProperty] private string _newSpotLabel = "Living Room";
    [ObservableProperty] private string _reportTitle = "Daily Network Report";
    [ObservableProperty] private string _reportMarkdown = "";
    [ObservableProperty] private string _dataStatsText = "";
    [ObservableProperty] private int _band24Count;
    [ObservableProperty] private int _band5Count;
    [ObservableProperty] private int _strongApCount;
    [ObservableProperty] private int _fairApCount;
    [ObservableProperty] private int _weakApCount;
    [ObservableProperty] private string _storageDirText = "";

    // ── Editable Settings Bindings ──
    [ObservableProperty] private bool _monitoringEnabled = true;
    [ObservableProperty] private int _probeIntervalSeconds = 10;
    [ObservableProperty] private int _probeTimeoutMs = 2000;
    [ObservableProperty] private string _internetPingTarget = "1.1.1.1";
    [ObservableProperty] private string _dnsTestHostname = "cloudflare.com";
    [ObservableProperty] private string _gatewayOverrideIp = "";
    [ObservableProperty] private int _deadZoneThresholdDbm = -75;
    [ObservableProperty] private int _retentionDays = 7;

    public NetworkIntelViewModel(
        NetworkFilterManager filter,
        EnvironmentStreamService envStream,
        SpatialMemoryStore spatialMemory,
        NetworkIntelStore? store = null)
    {
        _filter = filter;
        _envStream = envStream;
        _spatialMemory = spatialMemory;
        _store = store ?? new NetworkIntelStore();
        _config = _store.LoadConfig();
        StorageDirText = _store.StorageDirectory;
        ApplyConfigToFields(_config);

        foreach (var s in _store.LoadSamples()) Samples.Add(s);
        foreach (var o in _store.LoadOutages()) Outages.Add(o);
        foreach (var sp in _store.LoadSpots()) CoverageSpots.Add(sp);
        _alerts.LoadHistory(_store.LoadAlerts());
        RefreshAlertCollections();
        RefreshFilteredHistory();
        RefreshDataStats();
        RefreshOutagePatterns();

        _probe = new NetworkProbeService(() => _config);
        _probe.SampleRecorded += OnSampleRecorded;
        _probe.OutageUpdated += OnOutageUpdated;
        _envStream.StateReceived += OnEnvState;

        _uiRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _uiRefreshTimer.Tick += (_, _) => PeriodicRefresh();
        _uiRefreshTimer.Start();

        _probe.Start();
        PeriodicRefresh();
        GenerateDailyReport();
    }

    partial void OnHistorySearchChanged(string value) => RefreshFilteredHistory();
    partial void OnAlertSeverityFilterChanged(string value) => RefreshAlertCollections();
    partial void OnActiveSectionChanged(NetworkIntelSection value)
    {
        switch (value)
        {
            case NetworkIntelSection.DailyReports: GenerateDailyReport(); break;
            case NetworkIntelSection.WeeklyReports: GenerateWeeklyReport(); break;
            case NetworkIntelSection.CoverageReports: GenerateCoverageReport(); break;
            case NetworkIntelSection.DataManagement: RefreshDataStats(); break;
            case NetworkIntelSection.WiFiInterference:
            case NetworkIntelSection.ChannelAdvisor: RefreshChannels(); break;
            case NetworkIntelSection.SmartTroubleshooting: RunTroubleshooting(); break;
            case NetworkIntelSection.AiDiagnostics: RefreshAiDiagnostics(); break;
            case NetworkIntelSection.OutagePatternAnalysis: RefreshOutagePatterns(); break;
            case NetworkIntelSection.DeadZoneAnalyzer:
            case NetworkIntelSection.CoverageMap:
            case NetworkIntelSection.RfChangeDetector: RefreshCoverageAndRfChanges(); break;
            case NetworkIntelSection.InternetStability:
            case NetworkIntelSection.PerformanceMonitor:
            case NetworkIntelSection.NetworkAnalytics: TelemetryUpdated?.Invoke(); break;
        }
    }

    private void OnSampleRecorded(NetworkProbeSample sample)
    {
        RunOnUi(() =>
        {
            Samples.Add(sample);
            while (Samples.Count > _config.MaxSamples)
                Samples.RemoveAt(0);

            var raised = _alerts.EvaluateSample(sample, _config);
            foreach (var a in raised)
                RecentEvents.Insert(0, $"[{a.TimeText}] {a.Severity}: {a.Title} — {a.Message}");
            if (raised.Count == 0)
                RecentEvents.Insert(0, $"[{sample.TimeText}] Probe OK · Health {sample.HealthScore}/100 · GW {FmtMs(sample.GatewayLatencyMs)} · Inet {FmtMs(sample.InternetLatencyMs)}");
            while (RecentEvents.Count > 50) RecentEvents.RemoveAt(RecentEvents.Count - 1);

            ApplyLatestSampleToKpis(sample);
            RefreshAlertCollections();
            RefreshFilteredHistory();
            TelemetryUpdated?.Invoke();

            if ((DateTimeOffset.UtcNow - _lastPersistUtc).TotalSeconds >= 30)
            {
                _lastPersistUtc = DateTimeOffset.UtcNow;
                PersistSafe();
            }
        });
    }

    private void OnOutageUpdated(NetworkOutageEvent outage)
    {
        RunOnUi(() =>
        {
            if (!Outages.Any(o => o.OutageId == outage.OutageId))
            {
                Outages.Insert(0, outage);
                while (Outages.Count > 500) Outages.RemoveAt(Outages.Count - 1);
            }
            OutageCount = Outages.Count;
            RefreshOutagePatterns();
            _store.SaveOutages(Outages);
        });
    }

    private void OnEnvState(EnvironmentStateMsg state)
    {
        // Consume RF disturbance updates independently without blocking Engine/Python.
        if (state.Disturbances.Count == 0) return;
        foreach (var d in state.Disturbances.Where(x => x.AttenuationDb >= 4.5 && x.DurationMs >= 20000))
        {
            _alerts.RaiseExternal("rf_change", "INFO", "Persistent RF Attenuation",
                $"{d.Label}: -{d.AttenuationDb:F1} dB ({d.DurationMs / 1000.0:F0}s, {d.SupportingApCount} APs).", _config);
        }
    }

    private void PeriodicRefresh()
    {
        if (_disposed) return;
        RefreshChannels();
        RefreshCoverageAndRfChanges();
        if (Samples.Count > 0 && DiagnosticSteps.Count == 0)
            RunTroubleshooting();

        if (_config.MonitoringEnabled &&
            (DateTimeOffset.UtcNow - _lastSecurityAuditUtc).TotalSeconds >= Math.Max(60, _config.SecurityAuditIntervalSeconds))
        {
            _lastSecurityAuditUtc = DateTimeOffset.UtcNow;
            _ = RunSecurityAuditInternalAsync(silent: true);
        }
    }

    private void ApplyLatestSampleToKpis(NetworkProbeSample s)
    {
        var link = _probe.LatestLink;
        WifiStateText = s.WifiConnected ? "CONNECTED" : "DISCONNECTED";
        SsidText = s.WifiConnected ? $"{s.Ssid} (Ch {s.Channel})" : "No Wi-Fi Link";
        AdapterText = string.IsNullOrWhiteSpace(link.AdapterName) ? "N/A" : link.AdapterName;
        LinkDetailsText = s.WifiConnected ? $"{link.RadioType} · {link.Authentication} · RX {s.RxMbps:F0} / TX {s.TxMbps:F0} Mbps" : "Disconnected";
        GatewayIpText = string.IsNullOrWhiteSpace(s.GatewayIp) ? "N/A" : s.GatewayIp;

        HealthScore = s.HealthScore;
        HealthScoreText = $"{s.HealthScore}";
        HealthLabel = s.StatusSummary.ToUpperInvariant();
        HealthColorHex = s.HealthScore >= 85 ? "#22C55E" : s.HealthScore >= 65 ? "#EAB308" : "#EF4444";

        GatewayLatencyText = FmtMs(s.GatewayLatencyMs);
        InternetLatencyText = FmtMs(s.InternetLatencyMs);
        PacketLossText = $"{s.PacketLossPct:F0}%";
        JitterText = $"{s.JitterMs:F1} ms";
        DnsHealthText = s.DnsOk ? $"OK ({FmtMs(s.DnsLatencyMs)})" : "FAILED";
    }

    private void RefreshChannels()
    {
        int curCh = _probe.LatestLink.Channel;
        var list = _channels.Analyze(_filter.Networks, curCh);
        Channels.Clear();
        foreach (var c in list) Channels.Add(c);

        var rec24 = list.FirstOrDefault(c => c.Band == "2.4 GHz" && c.IsRecommended);
        var rec5 = list.FirstOrDefault(c => c.Band == "5 GHz" && c.IsRecommended);
        ChannelAdviceBanner = $"2.4 GHz recommended: Ch {rec24?.Channel ?? 1} ({rec24?.Rating ?? "N/A"})  ·  5 GHz recommended: Ch {rec5?.Channel ?? 36} ({rec5?.Rating ?? "N/A"})  ·  Current: {(curCh > 0 ? $"Ch {curCh}" : "N/A")}";
        ChannelsUpdated?.Invoke();
    }

    private void RefreshCoverageAndRfChanges()
    {
        var now = DateTimeOffset.UtcNow;
        var online = _filter.Networks.Where(n => n.LastSeen is DateTimeOffset ls && (now - ls).TotalSeconds <= 25).ToList();
        Band24Count = online.Count(n => n.Channel is >= 1 and <= 14);
        Band5Count = online.Count(n => n.Channel >= 36);
        StrongApCount = online.Count(n => n.LatestRssi >= -60);
        FairApCount = online.Count(n => n.LatestRssi is < -60 and >= -75);
        WeakApCount = online.Count(n => n.LatestRssi < -75);

        RfChanges.Clear();
        foreach (var n in online.OrderBy(x => x.LatestRssi))
        {
            if (!_baselineRssi.TryGetValue(n.Bssid, out var baseVal))
            {
                _baselineRssi[n.Bssid] = n.LatestRssi;
                continue;
            }
            double delta = n.LatestRssi - baseVal;
            if (Math.Abs(delta) >= 3.0)
            {
                string cls = delta <= -4.5 ? "POSSIBLE ATTENUATION" : delta >= 4.5 ? "SIGNAL INCREASE" : "MINOR DRIFT";
                RfChanges.Add(new RfChangeItem(n.Ssid, n.Bssid, Math.Round(baseVal, 1), n.LatestRssi, Math.Round(delta, 1), cls,
                    "Measured RSSI vs session baseline (not confirmed physical obstacle)"));
            }
            else
            {
                _baselineRssi[n.Bssid] = baseVal * 0.96 + n.LatestRssi * 0.04;
            }
        }
        CoverageUpdated?.Invoke();
    }

    private void RefreshFilteredHistory()
    {
        FilteredHistory.Clear();
        string q = (HistorySearch ?? "").Trim();
        foreach (var s in Samples.Reverse().Take(300))
        {
            if (q.Length > 0 &&
                !s.Ssid.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !s.StatusSummary.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !s.GatewayIp.Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;
            FilteredHistory.Add(s);
        }
    }

    private void RefreshAlertCollections()
    {
        ActiveAlerts.Clear();
        foreach (var a in _alerts.ActiveAlerts) ActiveAlerts.Add(a);
        ActiveAlertCount = ActiveAlerts.Count;

        AlertHistory.Clear();
        string filt = (AlertSeverityFilter ?? "ALL").ToUpperInvariant();
        foreach (var a in _alerts.History.AsEnumerable().Reverse().Take(300))
        {
            if (filt != "ALL" && !a.Severity.Equals(filt, StringComparison.OrdinalIgnoreCase)) continue;
            AlertHistory.Add(a);
        }
    }

    private void RefreshOutagePatterns()
    {
        OutagePatterns.Clear();
        foreach (var b in _diagnostics.AnalyzeOutagePatterns(Outages))
            OutagePatterns.Add(b);
        OutageCount = Outages.Count;
    }

    private void RefreshDataStats()
    {
        long bytes = _store.GetTotalDiskBytes();
        DataStatsText = $"Samples: {Samples.Count}  ·  Alerts: {_alerts.History.Count}  ·  Outages: {Outages.Count}  ·  Spots: {CoverageSpots.Count}  ·  Disk: {bytes / 1024.0:F1} KB";
    }

    private void ApplyConfigToFields(NetworkIntelConfig c)
    {
        MonitoringEnabled = c.MonitoringEnabled;
        ProbeIntervalSeconds = c.ProbeIntervalSeconds;
        ProbeTimeoutMs = c.ProbeTimeoutMs;
        InternetPingTarget = c.InternetPingTarget;
        DnsTestHostname = c.DnsTestHostname;
        GatewayOverrideIp = c.GatewayOverrideIp ?? "";
        DeadZoneThresholdDbm = c.DeadZoneThresholdDbm;
        RetentionDays = c.RetentionDays;

        AlertRules.Clear();
        foreach (var r in c.Rules) AlertRules.Add(r);
    }

    private void PersistSafe()
    {
        try
        {
            _store.SaveSamples(Samples, _config.MaxSamples);
            _store.SaveAlerts(_alerts.History);
            _store.SaveOutages(Outages);
            _store.SaveSpots(CoverageSpots);
        }
        catch { /* Non-fatal; never interfere with sensing */ }
    }

    // ── Commands ──
    [RelayCommand] private async Task RunProbeNowAsync() { StatusMessage = "Running probe..."; await _probe.RunSingleProbeAsync(); StatusMessage = $"Probe complete · Health {HealthScore}/100"; }

    [RelayCommand]
    private void RunTroubleshooting()
    {
        RefreshChannels();
        DiagnosticSteps.Clear();
        foreach (var s in _diagnostics.RunTroubleshooting(_probe.LatestSample ?? Samples.LastOrDefault(), Channels, _config))
            DiagnosticSteps.Add(s);
        RefreshAiDiagnostics();
        StatusMessage = $"Completed {DiagnosticSteps.Count}-step network troubleshooting check.";
    }

    [RelayCommand]
    private void RefreshAiDiagnostics()
    {
        AiDiagnosticText = _diagnostics.BuildHeuristicDiagnosticSummary(Samples, Outages, Channels);
    }

    [RelayCommand]
    private async Task RunSecurityAuditAsync() => await RunSecurityAuditInternalAsync(silent: false);

    private async Task RunSecurityAuditInternalAsync(bool silent)
    {
        if (!silent) StatusMessage = "Running read-only Wi-Fi encryption audit...";
        var res = await _security.RunAuditAsync();
        RunOnUi(() =>
        {
            SecurityFindings.Clear();
            foreach (var f in res) SecurityFindings.Add(f);
            int hi = res.Count(x => x.Severity == "HIGH"), med = res.Count(x => x.Severity == "MEDIUM"), lo = res.Count(x => x.Severity == "LOW");
            SecuritySummaryText = $"Last audit {DateTime.Now:HH:mm:ss}: {res.Count} BSSID(s) · {hi} HIGH · {med} MEDIUM · {lo} LOW (heuristic indicators only)";
            if (hi > 0)
            {
                _alerts.RaiseExternal("open_wifi", "WARNING", "Open/Weak AP Detected",
                    $"{hi} high-risk AP(s) (Open/WEP) observed during Wi-Fi security audit.", _config);
                RefreshAlertCollections();
            }
            if (!silent) StatusMessage = SecuritySummaryText;
        });
    }

    [RelayCommand] private void AcknowledgeAlert(NetworkAlert? a) { if (a == null) return; _alerts.Acknowledge(a.AlertId); RefreshAlertCollections(); _store.SaveAlerts(_alerts.History); }
    [RelayCommand] private void DismissAlert(NetworkAlert? a) { if (a == null) return; _alerts.Dismiss(a.AlertId); RefreshAlertCollections(); _store.SaveAlerts(_alerts.History); }
    [RelayCommand] private void ClearAlertHistory() { _alerts.ClearHistory(); RefreshAlertCollections(); _store.SaveAlerts(_alerts.History); RefreshDataStats(); StatusMessage = "Alert history cleared."; }

    [RelayCommand]
    private void LogCoverageSpot()
    {
        var s = _probe.LatestSample;
        if (s == null || !s.WifiConnected) { StatusMessage = "Cannot log spot — Wi-Fi disconnected or no probe sample yet."; return; }
        var spot = new CoverageSpot
        {
            Label = string.IsNullOrWhiteSpace(NewSpotLabel) ? $"Spot {CoverageSpots.Count + 1}" : NewSpotLabel.Trim(),
            Ssid = s.Ssid,
            Bssid = s.Bssid,
            RssiDbm = s.RssiDbm,
            Channel = s.Channel,
            IsDeadZone = s.RssiDbm < DeadZoneThresholdDbm,
            RecordedUtc = DateTimeOffset.UtcNow
        };
        CoverageSpots.Insert(0, spot);
        _store.SaveSpots(CoverageSpots);
        RefreshDataStats();
        StatusMessage = $"Logged '{spot.Label}': {spot.RssiDbm} dBm ({spot.StatusLabel})";
    }

    [RelayCommand] private void ResetRfBaseline() { _baselineRssi.Clear(); RfChanges.Clear(); StatusMessage = "RF session baseline cleared — recapturing from live RSSI."; }

    [RelayCommand]
    private void GenerateDailyReport()
    {
        ReportTitle = "Daily Network Report (24h)";
        ReportMarkdown = _diagnostics.BuildMarkdownReport(ReportTitle, TimeSpan.FromHours(24), Samples, _alerts.History, Outages, CoverageSpots, SecurityFindings);
    }

    [RelayCommand]
    private void GenerateWeeklyReport()
    {
        ReportTitle = "Weekly Network Report (7d)";
        ReportMarkdown = _diagnostics.BuildMarkdownReport(ReportTitle, TimeSpan.FromDays(7), Samples, _alerts.History, Outages, CoverageSpots, SecurityFindings);
    }

    [RelayCommand]
    private void GenerateCoverageReport()
    {
        ReportTitle = "Wi-Fi Coverage & Security Report";
        var sb = new StringBuilder();
        sb.AppendLine($"# STAR_SENSING v4.1.0 — {ReportTitle}");
        sb.AppendLine($"Generated: `{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}`  ");
        sb.AppendLine($"Online APs: `2.4 GHz: {Band24Count}` · `5 GHz: {Band5Count}`  ");
        sb.AppendLine($"Signal Tiers: `Strong (≥-60 dBm): {StrongApCount}` · `Fair (-60..-75): {FairApCount}` · `Weak (<-75): {WeakApCount}`  ");
        sb.AppendLine($"Dead-Zone Threshold: `{DeadZoneThresholdDbm} dBm` · Logged Spots: `{CoverageSpots.Count}` (`{CoverageSpots.Count(x => x.IsDeadZone)}` dead zones)  ");
        sb.AppendLine();
        sb.AppendLine("## Logged Room Spots");
        if (CoverageSpots.Count == 0) sb.AppendLine("- None recorded yet. Use **Coverage & Environment → Wi-Fi Dead Zone Analyzer** to log spots.");
        else foreach (var sp in CoverageSpots.Take(30)) sb.AppendLine($"- `{sp.Label}`: `{sp.RssiDbm} dBm` ({sp.StatusLabel}) — {sp.Ssid} Ch {sp.Channel}");
        sb.AppendLine();
        sb.AppendLine("## Security Summary");
        sb.AppendLine(SecuritySummaryText);
        ReportMarkdown = sb.ToString();
    }

    [RelayCommand]
    private void SaveSettings()
    {
        _config.MonitoringEnabled = MonitoringEnabled;
        _config.ProbeIntervalSeconds = Math.Clamp(ProbeIntervalSeconds, 3, 300);
        _config.ProbeTimeoutMs = Math.Clamp(ProbeTimeoutMs, 500, 10000);
        _config.InternetPingTarget = string.IsNullOrWhiteSpace(InternetPingTarget) ? "1.1.1.1" : InternetPingTarget.Trim();
        _config.DnsTestHostname = string.IsNullOrWhiteSpace(DnsTestHostname) ? "cloudflare.com" : DnsTestHostname.Trim();
        _config.GatewayOverrideIp = string.IsNullOrWhiteSpace(GatewayOverrideIp) ? null : GatewayOverrideIp.Trim();
        _config.DeadZoneThresholdDbm = Math.Clamp(DeadZoneThresholdDbm, -95, -45);
        _config.RetentionDays = Math.Clamp(RetentionDays, 1, 90);
        _config.Rules = AlertRules.ToList();
        _store.SaveConfig(_config);
        ApplyConfigToFields(_config);
        StatusMessage = "Saved Network Intelligence settings atomically (hot-applied).";
    }

    [RelayCommand]
    private void PurgeOldRecords()
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(1, _config.RetentionDays));
        int removed = 0;
        for (int i = Samples.Count - 1; i >= 0; i--)
            if (Samples[i].TimestampUtc < cutoff) { Samples.RemoveAt(i); removed++; }
        for (int i = Outages.Count - 1; i >= 0; i--)
            if (Outages[i].StartedUtc < cutoff) Outages.RemoveAt(i);
        PersistSafe();
        RefreshFilteredHistory();
        RefreshOutagePatterns();
        RefreshDataStats();
        StatusMessage = $"Purged {removed} probe sample(s) older than {_config.RetentionDays} day(s). SQL Server data untouched.";
    }

    public void ExportHistoryCsv(string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("TimestampUtc,WifiConnected,Ssid,Bssid,Channel,RssiDbm,RxMbps,TxMbps,GatewayIp,GatewayMs,InternetMs,DnsOk,DnsMs,LossPct,JitterMs,HealthScore,Status");
        foreach (var s in Samples)
            sb.AppendLine($"{s.TimestampUtc:o},{s.WifiConnected},\"{s.Ssid.Replace("\"", "\"\"")}\",{s.Bssid},{s.Channel},{s.RssiDbm},{s.RxMbps},{s.TxMbps},{s.GatewayIp},{s.GatewayLatencyMs},{s.InternetLatencyMs},{s.DnsOk},{s.DnsLatencyMs},{s.PacketLossPct},{s.JitterMs},{s.HealthScore},\"{s.StatusSummary}\"");
        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        StatusMessage = $"Exported {Samples.Count} sample(s) → {Path.GetFileName(path)}";
    }

    public void ExportAlertsCsv(string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("RaisedUtc,ResolvedUtc,Severity,RuleId,Title,Message,Acknowledged,Dismissed");
        foreach (var a in _alerts.History)
            sb.AppendLine($"{a.RaisedUtc:o},{a.ResolvedUtc:o},{a.Severity},{a.RuleId},\"{a.Title.Replace("\"", "\"\"")}\",\"{a.Message.Replace("\"", "\"\"")}\",{a.Acknowledged},{a.Dismissed}");
        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        StatusMessage = $"Exported {_alerts.History.Count} alert(s) → {Path.GetFileName(path)}";
    }

    public void ExportAllJson(string path)
    {
        _store.ExportAll(path, _config, Samples, _alerts.History, Outages, CoverageSpots);
        StatusMessage = $"Exported Network Intelligence bundle → {Path.GetFileName(path)}";
    }

    public void SaveReportMarkdown(string path)
    {
        File.WriteAllText(path, ReportMarkdown ?? "", Encoding.UTF8);
        StatusMessage = $"Saved report → {Path.GetFileName(path)}";
    }

    private static string FmtMs(double? ms) => ms.HasValue ? $"{ms.Value:F1} ms" : "N/A";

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
        _uiRefreshTimer.Stop();
        _envStream.StateReceived -= OnEnvState;
        _probe.SampleRecorded -= OnSampleRecorded;
        _probe.OutageUpdated -= OnOutageUpdated;
        PersistSafe();
        _probe.Dispose();
    }
}
