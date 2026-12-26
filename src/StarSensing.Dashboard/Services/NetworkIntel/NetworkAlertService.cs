namespace StarSensing.Dashboard.Services.NetworkIntel;

/// <summary>
/// Evaluates configurable alert rules with cooldown suppression and active/history lifecycle.
/// </summary>
public sealed class NetworkAlertService
{
    private readonly Dictionary<string, DateTimeOffset> _lastRaised = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<NetworkAlert> _history = new();

    public IReadOnlyList<NetworkAlert> History => _history;
    public IReadOnlyList<NetworkAlert> ActiveAlerts => _history.Where(a => a.IsActive).OrderByDescending(a => a.RaisedUtc).ToList();

    public void LoadHistory(IEnumerable<NetworkAlert> saved)
    {
        _history.Clear();
        _history.AddRange(saved.TakeLast(1000));
    }

    public IReadOnlyList<NetworkAlert> EvaluateSample(NetworkProbeSample sample, NetworkIntelConfig cfg)
    {
        var raised = new List<NetworkAlert>();
        var now = sample.TimestampUtc;
        var rules = cfg.Rules.ToDictionary(r => r.RuleId, StringComparer.OrdinalIgnoreCase);

        void Check(string ruleId, bool triggered, string title, string message)
        {
            if (!rules.TryGetValue(ruleId, out var rule) || !rule.Enabled) return;

            var existingActive = _history.FirstOrDefault(a => a.IsActive && a.RuleId.Equals(ruleId, StringComparison.OrdinalIgnoreCase));
            if (!triggered)
            {
                if (existingActive != null) existingActive.ResolvedUtc = now;
                return;
            }
            if (existingActive != null) return;
            if (_lastRaised.TryGetValue(ruleId, out var last) && (now - last).TotalSeconds < Math.Max(10, rule.CooldownSeconds))
                return;

            var alert = new NetworkAlert
            {
                RuleId = ruleId,
                Severity = rule.Severity,
                Title = title,
                Message = message,
                RaisedUtc = now
            };
            _history.Add(alert);
            _lastRaised[ruleId] = now;
            raised.Add(alert);
            Trim();
        }

        double gwThresh = rules.GetValueOrDefault("high_gw_latency")?.Threshold ?? 25;
        double inetThresh = rules.GetValueOrDefault("high_inet_latency")?.Threshold ?? 150;
        double lossThresh = rules.GetValueOrDefault("packet_loss")?.Threshold ?? 20;
        double rssiThresh = rules.GetValueOrDefault("weak_rssi")?.Threshold ?? -78;

        Check("outage", !sample.WifiConnected || !sample.GatewayLatencyMs.HasValue || !sample.InternetLatencyMs.HasValue,
            "Connectivity Outage", sample.StatusSummary);
        Check("high_gw_latency", sample.GatewayLatencyMs.HasValue && sample.GatewayLatencyMs.Value > gwThresh,
            "High Gateway Latency", $"Gateway {sample.GatewayIp} responded in {sample.GatewayLatencyMs:F1} ms (limit {gwThresh:F0} ms).");
        Check("high_inet_latency", sample.InternetLatencyMs.HasValue && sample.InternetLatencyMs.Value > inetThresh,
            "High Internet Latency", $"Internet latency {sample.InternetLatencyMs:F1} ms (limit {inetThresh:F0} ms).");
        Check("packet_loss", sample.PacketLossPct >= lossThresh && sample.WifiConnected,
            "Packet Loss Detected", $"Observed {sample.PacketLossPct:F0}% loss (limit {lossThresh:F0}%).");
        Check("dns_failure", sample.WifiConnected && !sample.DnsOk,
            "DNS Resolution Failure", $"DNS lookup for '{cfg.DnsTestHostname}' failed.");
        Check("weak_rssi", sample.WifiConnected && sample.RssiDbm < rssiThresh,
            "Weak Wi-Fi Signal", $"Connected AP '{sample.Ssid}' at ~{sample.RssiDbm} dBm (limit {rssiThresh:F0} dBm).");

        return raised;
    }

    public NetworkAlert? RaiseExternal(string ruleId, string severity, string title, string message, NetworkIntelConfig cfg)
    {
        var rule = cfg.Rules.FirstOrDefault(r => r.RuleId.Equals(ruleId, StringComparison.OrdinalIgnoreCase));
        if (rule != null && !rule.Enabled) return null;
        var now = DateTimeOffset.UtcNow;
        int cd = rule?.CooldownSeconds ?? 120;
        if (_lastRaised.TryGetValue(ruleId, out var last) && (now - last).TotalSeconds < cd) return null;

        var alert = new NetworkAlert { RuleId = ruleId, Severity = severity, Title = title, Message = message, RaisedUtc = now };
        _history.Add(alert);
        _lastRaised[ruleId] = now;
        Trim();
        return alert;
    }

    public void Acknowledge(string alertId)
    {
        var a = _history.FirstOrDefault(x => x.AlertId == alertId);
        if (a != null) a.Acknowledged = true;
    }

    public void Dismiss(string alertId)
    {
        var a = _history.FirstOrDefault(x => x.AlertId == alertId);
        if (a != null) a.Dismissed = true;
    }

    public void ClearHistory() => _history.Clear();

    private void Trim()
    {
        if (_history.Count > 1000)
            _history.RemoveRange(0, _history.Count - 1000);
    }
}
