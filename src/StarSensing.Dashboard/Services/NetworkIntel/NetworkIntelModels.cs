namespace StarSensing.Dashboard.Services.NetworkIntel;

public enum NetworkIntelSection
{
    NetworkOverview = 0,
    InternetStability,
    PerformanceMonitor,
    WiFiInterference,
    ChannelAdvisor,
    SmartTroubleshooting,
    AiDiagnostics,
    OutagePatternAnalysis,
    NetworkHistory,
    DeadZoneAnalyzer,
    CoverageMap,
    RfChangeDetector,
    WiFiSecurityMonitor,
    RealTimeAlerts,
    AlertHistory,
    DailyReports,
    WeeklyReports,
    CoverageReports,
    NetworkAnalytics,
    MonitoringSettings,
    AlertConfiguration,
    DataManagement
}

public sealed class AlertRuleConfig
{
    public string RuleId { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public double Threshold { get; set; }
    public string Unit { get; set; } = "";
    public string Severity { get; set; } = "WARNING";
    public int CooldownSeconds { get; set; } = 60;
}

public sealed class NetworkIntelConfig
{
    public int SchemaVersion { get; set; } = 1;
    public bool MonitoringEnabled { get; set; } = true;
    public int ProbeIntervalSeconds { get; set; } = 10;
    public int ProbeTimeoutMs { get; set; } = 2000;
    public int SecurityAuditIntervalSeconds { get; set; } = 60;
    public string InternetPingTarget { get; set; } = "1.1.1.1";
    public string DnsTestHostname { get; set; } = "cloudflare.com";
    public string? GatewayOverrideIp { get; set; }
    public int DeadZoneThresholdDbm { get; set; } = -75;
    public int RetentionDays { get; set; } = 7;
    public int MaxSamples { get; set; } = 10080;
    public List<AlertRuleConfig> Rules { get; set; } = CreateDefaultRules();

    public static List<AlertRuleConfig> CreateDefaultRules() =>
    [
        new() { RuleId = "high_gw_latency", Name = "High Gateway Latency", Threshold = 25, Unit = "ms", Severity = "WARNING", CooldownSeconds = 60 },
        new() { RuleId = "high_inet_latency", Name = "High Internet Latency", Threshold = 150, Unit = "ms", Severity = "WARNING", CooldownSeconds = 60 },
        new() { RuleId = "packet_loss", Name = "Packet Loss", Threshold = 20, Unit = "%", Severity = "CRITICAL", CooldownSeconds = 45 },
        new() { RuleId = "dns_failure", Name = "DNS Resolution Failure", Threshold = 1, Unit = "fail", Severity = "CRITICAL", CooldownSeconds = 60 },
        new() { RuleId = "weak_rssi", Name = "Weak Wi-Fi Signal", Threshold = -78, Unit = "dBm", Severity = "WARNING", CooldownSeconds = 90 },
        new() { RuleId = "outage", Name = "Internet / Gateway Outage", Threshold = 1, Unit = "fail", Severity = "CRITICAL", CooldownSeconds = 30 },
        new() { RuleId = "open_wifi", Name = "Open / Weak-Encryption AP", Threshold = 1, Unit = "ap", Severity = "WARNING", CooldownSeconds = 300 },
        new() { RuleId = "rf_change", Name = "Persistent RF Attenuation", Threshold = 4.5, Unit = "dB", Severity = "INFO", CooldownSeconds = 120 },
    ];
}

public sealed record WifiLinkSnapshot
{
    public bool IsConnected { get; init; }
    public string AdapterName { get; init; } = "N/A";
    public string Ssid { get; init; } = "Disconnected";
    public string Bssid { get; init; } = "";
    public string RadioType { get; init; } = "N/A";
    public string Authentication { get; init; } = "N/A";
    public int Channel { get; init; }
    public int SignalPct { get; init; }
    public int EstimatedRssiDbm { get; init; }
    public double RxRateMbps { get; init; }
    public double TxRateMbps { get; init; }
    public string GatewayIp { get; init; } = "";
}

public sealed record NetworkProbeSample
{
    public DateTimeOffset TimestampUtc { get; init; }
    public bool WifiConnected { get; init; }
    public string Ssid { get; init; } = "";
    public string Bssid { get; init; } = "";
    public int Channel { get; init; }
    public int SignalPct { get; init; }
    public int RssiDbm { get; init; }
    public double RxMbps { get; init; }
    public double TxMbps { get; init; }
    public string GatewayIp { get; init; } = "";
    public double? GatewayLatencyMs { get; init; }
    public double? InternetLatencyMs { get; init; }
    public double? DnsLatencyMs { get; init; }
    public bool DnsOk { get; init; }
    public double PacketLossPct { get; init; }
    public double JitterMs { get; init; }
    public int HealthScore { get; init; }
    public string StatusSummary { get; init; } = "Initializing";
    public string TimeText => TimestampUtc.LocalDateTime.ToString("HH:mm:ss");
    public string DateTimeText => TimestampUtc.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
}

public sealed class NetworkOutageEvent
{
    public string OutageId { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public DateTimeOffset StartedUtc { get; set; }
    public DateTimeOffset? EndedUtc { get; set; }
    public string Layer { get; set; } = "Internet";
    public string Cause { get; set; } = "";
    public int FailedSamples { get; set; }
    public double DurationSeconds => ((EndedUtc ?? DateTimeOffset.UtcNow) - StartedUtc).TotalSeconds;
    public string TimeText => StartedUtc.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
    public string DurationText => EndedUtc == null ? $"{DurationSeconds:F0}s (ongoing)" : $"{DurationSeconds:F0}s";
}

public sealed class NetworkAlert
{
    public string AlertId { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string RuleId { get; set; } = "";
    public string Severity { get; set; } = "WARNING";
    public string Title { get; set; } = "";
    public string Message { get; set; } = "";
    public DateTimeOffset RaisedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ResolvedUtc { get; set; }
    public bool Acknowledged { get; set; }
    public bool Dismissed { get; set; }
    public bool IsActive => ResolvedUtc == null && !Dismissed;
    public string TimeText => RaisedUtc.LocalDateTime.ToString("HH:mm:ss");
    public string DateTimeText => RaisedUtc.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
    public string ColorHex => Severity.ToUpperInvariant() switch
    {
        "CRITICAL" => "#EF4444",
        "WARNING" => "#EAB308",
        _ => "#00F0D0"
    };
}

public sealed record ChannelScore(
    string Band,
    int Channel,
    int ApCount,
    int OverlappingApCount,
    int StrongestRssiDbm,
    double InterferenceScore,
    string Rating,
    bool IsCurrent,
    bool IsRecommended);

public sealed record DiagnosticStep(
    int Order,
    string CheckName,
    string Status,
    string Detail,
    string Recommendation)
{
    public string ColorHex => Status switch
    {
        "PASS" => "#22C55E",
        "WARN" => "#EAB308",
        "FAIL" => "#EF4444",
        _ => "#94A3B8"
    };
}

public sealed record SecurityFinding(
    string Ssid,
    string Bssid,
    string Encryption,
    string Severity,
    string Issue,
    int SignalPct,
    int Channel,
    DateTimeOffset ObservedUtc)
{
    public string ColorHex => Severity switch
    {
        "HIGH" => "#EF4444",
        "MEDIUM" => "#F97316",
        "LOW" => "#EAB308",
        _ => "#22C55E"
    };
}

public sealed class CoverageSpot
{
    public string SpotId { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Label { get; set; } = "Room Spot";
    public string Ssid { get; set; } = "";
    public string Bssid { get; set; } = "";
    public int RssiDbm { get; set; }
    public int Channel { get; set; }
    public bool IsDeadZone { get; set; }
    public DateTimeOffset RecordedUtc { get; set; } = DateTimeOffset.UtcNow;
    public string TimeText => RecordedUtc.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
    public string StatusLabel => IsDeadZone ? "DEAD ZONE" : "OK";
}

public sealed record RfChangeItem(
    string Ssid,
    string Bssid,
    double BaselineRssi,
    int CurrentRssi,
    double DeltaDb,
    string Classification,
    string EvidenceNote);

public sealed record OutageBucket(string Bucket, int Count, double TotalDurationSec, string DominantLayer);
