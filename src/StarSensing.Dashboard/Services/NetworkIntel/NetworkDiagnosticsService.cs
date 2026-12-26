using System.Text;

namespace StarSensing.Dashboard.Services.NetworkIntel;

/// <summary>
/// Deterministic 6-step troubleshooting chain, honest heuristic diagnostic engine,
/// outage pattern analyzer, and Markdown report generator.
/// </summary>
public sealed class NetworkDiagnosticsService
{
    public IReadOnlyList<DiagnosticStep> RunTroubleshooting(
        NetworkProbeSample? latest,
        IReadOnlyList<ChannelScore> channels,
        NetworkIntelConfig cfg)
    {
        var steps = new List<DiagnosticStep>();
        if (latest == null)
        {
            steps.Add(new DiagnosticStep(1, "Telemetry Check", "WARN", "No probe sample collected yet.", "Wait 5–10 seconds or click Run Check Now."));
            return steps;
        }

        // 1. Wi-Fi Link
        steps.Add(latest.WifiConnected
            ? new DiagnosticStep(1, "Wi-Fi Link", "PASS", $"Connected to '{latest.Ssid}' (Ch {latest.Channel}, {latest.RxMbps:F0}/{latest.TxMbps:F0} Mbps).", "Link is active.")
            : new DiagnosticStep(1, "Wi-Fi Link", "FAIL", "Wi-Fi adapter is disconnected.", "Reconnect to a Wi-Fi network in Operations."));

        // 2. Signal Strength
        string sigStatus = !latest.WifiConnected ? "FAIL" : latest.RssiDbm >= -67 ? "PASS" : latest.RssiDbm >= cfg.DeadZoneThresholdDbm ? "WARN" : "FAIL";
        steps.Add(new DiagnosticStep(2, "Signal Strength", sigStatus, $"Estimated ~{latest.RssiDbm} dBm ({latest.SignalPct}%).",
            sigStatus == "PASS" ? "Strong RF signal." : "Move closer to the AP, reduce obstacles, or switch to 5 GHz if nearby."));

        // 3. Local Gateway
        string gwStatus = !latest.GatewayLatencyMs.HasValue ? "FAIL" : latest.GatewayLatencyMs.Value <= 20 ? "PASS" : "WARN";
        steps.Add(new DiagnosticStep(3, "Gateway Ping", gwStatus,
            latest.GatewayLatencyMs.HasValue ? $"{latest.GatewayIp} → {latest.GatewayLatencyMs:F1} ms." : $"Gateway '{latest.GatewayIp}' did not respond.",
            gwStatus == "PASS" ? "Local LAN hop looks healthy." : "Issue is local (Wi-Fi interference, router load, or weak signal)."));

        // 4. DNS Resolution
        steps.Add(latest.DnsOk
            ? new DiagnosticStep(4, "DNS Resolution", "PASS", $"'{cfg.DnsTestHostname}' resolved in {latest.DnsLatencyMs:F1} ms.", "DNS looks healthy.")
            : new DiagnosticStep(4, "DNS Resolution", "FAIL", $"Failed resolving '{cfg.DnsTestHostname}'.", "Test alternate DNS (1.1.1.1 / 8.8.8.8) or flush DNS cache."));

        // 5. Internet Reachability & Loss
        string netStatus = !latest.InternetLatencyMs.HasValue || latest.PacketLossPct >= 100 ? "FAIL"
            : latest.PacketLossPct > 0 || latest.InternetLatencyMs.Value > 120 ? "WARN" : "PASS";
        steps.Add(new DiagnosticStep(5, "Internet Reachability", netStatus,
            latest.InternetLatencyMs.HasValue ? $"{cfg.InternetPingTarget} → {latest.InternetLatencyMs:F1} ms, loss {latest.PacketLossPct:F0}%." : $"{cfg.InternetPingTarget} unreachable (100% loss).",
            netStatus == "PASS" ? "Upstream internet path looks healthy." : (gwStatus == "PASS" ? "Local hop is OK — likely ISP/modem upstream issue." : "Resolve local gateway hop first.")));

        // 6. Channel Congestion
        var cur = channels.FirstOrDefault(c => c.IsCurrent);
        var rec = channels.FirstOrDefault(c => c.Band == cur?.Band && c.IsRecommended);
        if (cur != null)
        {
            string chStatus = cur.InterferenceScore < 45 ? "PASS" : cur.InterferenceScore < 70 ? "WARN" : "FAIL";
            string advice = rec != null && rec.Channel != cur.Channel
                ? $"Consider switching router from Ch {cur.Channel} → Ch {rec.Channel} ({rec.Rating})."
                : "Current channel is near optimal among observed APs.";
            steps.Add(new DiagnosticStep(6, "Channel Congestion", chStatus, $"Ch {cur.Channel} ({cur.Band}): {cur.ApCount} AP(s), {cur.OverlappingApCount} overlapping, score {cur.InterferenceScore:F0}/100 ({cur.Rating}).", advice));
        }

        return steps;
    }

    public string BuildHeuristicDiagnosticSummary(
        IReadOnlyList<NetworkProbeSample> samples,
        IReadOnlyList<NetworkOutageEvent> outages,
        IReadOnlyList<ChannelScore> channels)
    {
        var sb = new StringBuilder();
        sb.AppendLine("HEURISTIC DIAGNOSTIC ENGINE (Rule-Based Statistical Analysis — NOT a Cloud LLM)");
        sb.AppendLine(new string('─', 74));
        if (samples.Count == 0)
        {
            sb.AppendLine("Insufficient telemetry — wait for probe samples to accumulate.");
            return sb.ToString();
        }

        var recent = samples.TakeLast(30).ToList();
        double avgHealth = recent.Average(s => s.HealthScore);
        double avgLoss = recent.Average(s => s.PacketLossPct);
        var gwVals = recent.Where(s => s.GatewayLatencyMs.HasValue).Select(s => s.GatewayLatencyMs!.Value).ToList();
        var netVals = recent.Where(s => s.InternetLatencyMs.HasValue).Select(s => s.InternetLatencyMs!.Value).ToList();
        double avgGw = gwVals.Count > 0 ? gwVals.Average() : -1;
        double avgNet = netVals.Count > 0 ? netVals.Average() : -1;
        double avgJitter = recent.Average(s => s.JitterMs);

        sb.AppendLine($"Window: last {recent.Count} probe sample(s) · Avg Health {avgHealth:F0}/100 · Avg Loss {avgLoss:F1}% · Jitter {avgJitter:F1} ms");
        sb.AppendLine();

        bool foundFinding = false;
        if (avgGw > 25)
        {
            sb.AppendLine("• [LOCAL WI-FI / LAN] Elevated gateway latency (>25 ms avg). Probable cause: Wi-Fi congestion, weak RSSI, or router CPU load.");
            foundFinding = true;
        }
        if (avgGw >= 0 && avgGw <= 15 && avgNet > 120)
        {
            sb.AppendLine("• [ISP / UPSTREAM] Local gateway hop is fast, but internet RTT is elevated (>120 ms). Likely ISP routing/congestion.");
            foundFinding = true;
        }
        if (recent.Count(s => !s.DnsOk) >= 2)
        {
            sb.AppendLine("• [DNS] Multiple DNS lookup failures observed. Consider testing 1.1.1.1 / 8.8.8.8.");
            foundFinding = true;
        }
        if (outages.Count >= 2)
        {
            var topLayer = outages.GroupBy(o => o.Layer).OrderByDescending(g => g.Count()).First().Key;
            sb.AppendLine($"• [RECURRING OUTAGES] {outages.Count} outage(s) recorded; dominant fault layer: {topLayer}.");
            foundFinding = true;
        }
        var curCh = channels.FirstOrDefault(c => c.IsCurrent);
        var recCh = curCh != null ? channels.FirstOrDefault(c => c.Band == curCh.Band && c.IsRecommended) : null;
        if (curCh != null && recCh != null && curCh.Channel != recCh.Channel && curCh.InterferenceScore - recCh.InterferenceScore >= 15)
        {
            sb.AppendLine($"• [CHANNEL] Ch {curCh.Channel} interference ({curCh.InterferenceScore:F0}) is significantly worse than Ch {recCh.Channel} ({recCh.InterferenceScore:F0}).");
            foundFinding = true;
        }
        if (!foundFinding)
            sb.AppendLine("• [NOMINAL] No significant anomaly signatures detected in the current window.");

        return sb.ToString();
    }

    public IReadOnlyList<OutageBucket> AnalyzeOutagePatterns(IReadOnlyList<NetworkOutageEvent> outages)
    {
        if (outages.Count == 0) return [];
        return outages
            .GroupBy(o => $"{o.StartedUtc.LocalDateTime.Hour:00}:00–{o.StartedUtc.LocalDateTime.Hour:00}:59")
            .OrderBy(g => g.Key)
            .Select(g => new OutageBucket(
                g.Key,
                g.Count(),
                Math.Round(g.Sum(x => x.DurationSeconds), 1),
                g.GroupBy(x => x.Layer).OrderByDescending(lg => lg.Count()).First().Key))
            .ToList();
    }

    public string BuildMarkdownReport(
        string title,
        TimeSpan window,
        IReadOnlyList<NetworkProbeSample> allSamples,
        IReadOnlyList<NetworkAlert> allAlerts,
        IReadOnlyList<NetworkOutageEvent> allOutages,
        IReadOnlyList<CoverageSpot> spots,
        IReadOnlyList<SecurityFinding> security)
    {
        var cutoff = DateTimeOffset.UtcNow - window;
        var sList = allSamples.Where(s => s.TimestampUtc >= cutoff).ToList();
        var aList = allAlerts.Where(a => a.RaisedUtc >= cutoff).ToList();
        var oList = allOutages.Where(o => o.StartedUtc >= cutoff).ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"# STAR_SENSING v4.1.0 — {title}");
        sb.AppendLine($"Generated: `{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}`  ");
        sb.AppendLine($"Window: last `{window.TotalHours:F0}` hour(s) (`{sList.Count}` measured probe sample(s))");
        sb.AppendLine();

        if (sList.Count == 0)
        {
            sb.AppendLine("> No probe samples recorded inside this window yet.");
            return sb.ToString();
        }

        double spanHours = (sList[^1].TimestampUtc - sList[0].TimestampUtc).TotalHours;
        if (spanHours < window.TotalHours * 0.5)
            sb.AppendLine($"> Note: Actual captured span is `{spanHours:F1} h` (less than requested `{window.TotalHours:F0} h` window).");
        sb.AppendLine();

        var gw = sList.Where(x => x.GatewayLatencyMs.HasValue).Select(x => x.GatewayLatencyMs!.Value).ToList();
        var inet = sList.Where(x => x.InternetLatencyMs.HasValue).Select(x => x.InternetLatencyMs!.Value).ToList();
        var dns = sList.Where(x => x.DnsLatencyMs.HasValue).Select(x => x.DnsLatencyMs!.Value).ToList();

        sb.AppendLine("## Summary Metrics");
        sb.AppendLine($"- **Avg Health Score:** `{sList.Average(x => x.HealthScore):F0} / 100` (min `{sList.Min(x => x.HealthScore)}`, max `{sList.Max(x => x.HealthScore)}`)");
        sb.AppendLine($"- **Avg Gateway Latency:** `{(gw.Count > 0 ? $"{gw.Average():F1} ms" : "N/A")}`");
        sb.AppendLine($"- **Avg Internet Latency:** `{(inet.Count > 0 ? $"{inet.Average():F1} ms" : "N/A")}`");
        sb.AppendLine($"- **Avg DNS Latency:** `{(dns.Count > 0 ? $"{dns.Average():F1} ms" : "N/A")}` (`{sList.Count(x => x.DnsOk) * 100.0 / sList.Count:F1}%` success)");
        sb.AppendLine($"- **Avg Packet Loss:** `{sList.Average(x => x.PacketLossPct):F1}%`");
        sb.AppendLine($"- **Outages:** `{oList.Count}` (total duration `{oList.Sum(x => x.DurationSeconds):F0} s`)");
        sb.AppendLine($"- **Alerts Raised:** `{aList.Count}` (critical `{aList.Count(x => x.Severity == "CRITICAL")}`)");
        sb.AppendLine($"- **Logged Coverage Spots:** `{spots.Count}` (`{spots.Count(x => x.IsDeadZone)}` dead-zone spots)");
        if (security.Count > 0)
            sb.AppendLine($"- **Security Audit:** `{security.Count(x => x.Severity == "HIGH")}` HIGH, `{security.Count(x => x.Severity == "MEDIUM")}` MEDIUM, `{security.Count(x => x.Severity == "LOW")}` LOW");
        sb.AppendLine();
        sb.AppendLine("*All metrics derive strictly from real local probe observations and netsh/RSSI scans.*");
        return sb.ToString();
    }
}
