using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace StarSensing.Dashboard.Services.NetworkIntel;

/// <summary>
/// Independent background network stability probe service.
/// Runs completely decoupled from Engine (:5050), Python (:5051), and SQL Server.
/// Never invents measurements — unavailable probes return null/false honestly.
/// </summary>
public sealed class NetworkProbeService : IDisposable
{
    private readonly Func<NetworkIntelConfig> _configProvider;
    private readonly Queue<double> _recentInetLatencies = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _disposed;

    public NetworkProbeSample? LatestSample { get; private set; }
    public WifiLinkSnapshot LatestLink { get; private set; } = new();
    public NetworkOutageEvent? ActiveOutage { get; private set; }

    public event Action<NetworkProbeSample>? SampleRecorded;
    public event Action<NetworkOutageEvent>? OutageUpdated;

    public NetworkProbeService(Func<NetworkIntelConfig> configProvider)
    {
        _configProvider = configProvider;
    }

    public void Start()
    {
        if (_disposed || _loopTask != null) return;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public async Task<NetworkProbeSample> RunSingleProbeAsync(CancellationToken ct = default)
    {
        var cfg = _configProvider();
        int timeoutMs = Math.Clamp(cfg.ProbeTimeoutMs, 500, 10000);

        var link = await ReadWifiLinkAsync(ct);
        LatestLink = link;

        string gwIp = !string.IsNullOrWhiteSpace(cfg.GatewayOverrideIp)
            ? cfg.GatewayOverrideIp!.Trim()
            : link.GatewayIp;

        double? gwMs = null;
        if (!string.IsNullOrWhiteSpace(gwIp))
            gwMs = await PingOnceAsync(gwIp, timeoutMs);

        // Send 2 quick ICMP probes to internet target to measure loss honestly (0/50/100%).
        int sent = 2;
        int okCount = 0;
        var okTimes = new List<double>(sent);
        string target = string.IsNullOrWhiteSpace(cfg.InternetPingTarget) ? "1.1.1.1" : cfg.InternetPingTarget.Trim();
        for (int i = 0; i < sent; i++)
        {
            if (ct.IsCancellationRequested) break;
            var ms = await PingOnceAsync(target, timeoutMs);
            if (ms.HasValue)
            {
                okCount++;
                okTimes.Add(ms.Value);
            }
        }
        double? inetMs = okTimes.Count > 0 ? Math.Round(okTimes.Average(), 1) : null;
        double lossPct = sent > 0 ? Math.Round((sent - okCount) * 100.0 / sent, 0) : 100.0;

        double jitterMs = 0.0;
        if (inetMs.HasValue)
        {
            if (_recentInetLatencies.Count > 0)
            {
                double prev = _recentInetLatencies.Last();
                jitterMs = Math.Round(Math.Abs(inetMs.Value - prev), 1);
            }
            _recentInetLatencies.Enqueue(inetMs.Value);
            while (_recentInetLatencies.Count > 30) _recentInetLatencies.Dequeue();
        }

        string dnsHost = string.IsNullOrWhiteSpace(cfg.DnsTestHostname) ? "cloudflare.com" : cfg.DnsTestHostname.Trim();
        var (dnsOk, dnsMs) = await MeasureDnsAsync(dnsHost, timeoutMs, ct);

        int health = ComputeHealthScore(link.IsConnected, link.EstimatedRssiDbm, gwMs, inetMs, lossPct, dnsOk);
        string status = DetermineStatus(link.IsConnected, gwMs, inetMs, lossPct, dnsOk, health);

        var sample = new NetworkProbeSample
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            WifiConnected = link.IsConnected,
            Ssid = link.Ssid,
            Bssid = link.Bssid,
            Channel = link.Channel,
            SignalPct = link.SignalPct,
            RssiDbm = link.EstimatedRssiDbm,
            RxMbps = link.RxRateMbps,
            TxMbps = link.TxRateMbps,
            GatewayIp = gwIp,
            GatewayLatencyMs = gwMs.HasValue ? Math.Round(gwMs.Value, 1) : null,
            InternetLatencyMs = inetMs,
            DnsLatencyMs = dnsMs.HasValue ? Math.Round(dnsMs.Value, 1) : null,
            DnsOk = dnsOk,
            PacketLossPct = lossPct,
            JitterMs = jitterMs,
            HealthScore = health,
            StatusSummary = status
        };

        LatestSample = sample;
        TrackOutage(sample);
        SampleRecorded?.Invoke(sample);
        return sample;
    }

    public static int ComputeHealthScore(
        bool wifiConnected, int rssiDbm, double? gwMs, double? inetMs, double lossPct, bool dnsOk)
    {
        if (!wifiConnected) return 0;
        double score = 100.0;

        if (rssiDbm < -82) score -= 25;
        else if (rssiDbm < -75) score -= 14;
        else if (rssiDbm < -67) score -= 5;

        if (!gwMs.HasValue) score -= 35;
        else if (gwMs.Value > 50) score -= 18;
        else if (gwMs.Value > 20) score -= 8;

        if (!inetMs.HasValue) score -= 40;
        else if (inetMs.Value > 200) score -= 20;
        else if (inetMs.Value > 100) score -= 10;
        else if (inetMs.Value > 60) score -= 4;

        score -= lossPct * 0.4;
        if (!dnsOk) score -= 20;

        return (int)Math.Clamp(Math.Round(score), 0, 100);
    }

    private static string DetermineStatus(bool connected, double? gwMs, double? inetMs, double lossPct, bool dnsOk, int health)
    {
        if (!connected) return "Wi-Fi Disconnected";
        if (!gwMs.HasValue) return "Gateway Unreachable";
        if (!inetMs.HasValue || lossPct >= 100) return "Internet Outage";
        if (!dnsOk) return "DNS Failure";
        if (lossPct > 0) return $"Degraded ({lossPct:F0}% loss)";
        if (health >= 85) return "Healthy";
        if (health >= 65) return "Fair";
        return "Degraded";
    }

    private void TrackOutage(NetworkProbeSample s)
    {
        bool isDown = !s.WifiConnected || !s.GatewayLatencyMs.HasValue || !s.InternetLatencyMs.HasValue || !s.DnsOk;
        if (isDown)
        {
            string layer = !s.WifiConnected ? "Wi-Fi"
                : !s.GatewayLatencyMs.HasValue ? "Gateway"
                : !s.InternetLatencyMs.HasValue ? "Internet"
                : "DNS";

            if (ActiveOutage == null)
            {
                ActiveOutage = new NetworkOutageEvent
                {
                    StartedUtc = s.TimestampUtc,
                    Layer = layer,
                    Cause = s.StatusSummary,
                    FailedSamples = 1
                };
            }
            else
            {
                ActiveOutage.FailedSamples++;
                ActiveOutage.Layer = layer;
                ActiveOutage.Cause = s.StatusSummary;
            }
            OutageUpdated?.Invoke(ActiveOutage);
        }
        else if (ActiveOutage != null)
        {
            ActiveOutage.EndedUtc = s.TimestampUtc;
            var finished = ActiveOutage;
            ActiveOutage = null;
            OutageUpdated?.Invoke(finished);
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        // Delay slightly so UI finishes initial layout before first probe.
        try { await Task.Delay(800, ct); } catch { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var cfg = _configProvider();
                if (cfg.MonitoringEnabled)
                    await RunSingleProbeAsync(ct);

                int waitSec = Math.Clamp(cfg.ProbeIntervalSeconds, 3, 300);
                await Task.Delay(TimeSpan.FromSeconds(waitSec), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch { break; }
            }
        }
    }

    private static async Task<double?> PingOnceAsync(string host, int timeoutMs)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(host, timeoutMs);
            return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<(bool Ok, double? LatencyMs)> MeasureDnsAsync(string hostname, int timeoutMs, CancellationToken ct)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);
            var addrs = await Dns.GetHostAddressesAsync(hostname, timeoutCts.Token);
            sw.Stop();
            return addrs.Length > 0 ? (true, sw.Elapsed.TotalMilliseconds) : (false, null);
        }
        catch
        {
            return (false, null);
        }
    }

    private static async Task<WifiLinkSnapshot> ReadWifiLinkAsync(CancellationToken ct)
    {
        string gatewayIp = DetectDefaultGateway();
        try
        {
            var psi = new ProcessStartInfo("netsh")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("wlan");
            psi.ArgumentList.Add("show");
            psi.ArgumentList.Add("interfaces");

            using var proc = Process.Start(psi);
            if (proc == null) return new WifiLinkSnapshot { GatewayIp = gatewayIp };

            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tCts.CancelAfter(4000);
            try { await proc.WaitForExitAsync(tCts.Token); }
            catch { try { proc.Kill(true); } catch { } }
            string output = await outTask;
            _ = await errTask;

            string GetVal(string key)
            {
                var m = Regex.Match(output, $@"^\s*{Regex.Escape(key)}\s*:\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                return m.Success ? m.Groups[1].Value.Trim() : "";
            }

            string state = GetVal("State");
            bool connected = state.Equals("connected", StringComparison.OrdinalIgnoreCase);
            int sigPct = int.TryParse(GetVal("Signal").TrimEnd('%'), out var sp) ? Math.Clamp(sp, 0, 100) : 0;
            int estRssi = connected ? (sigPct / 2) - 100 : -100;
            int ch = int.TryParse(GetVal("Channel"), out var c) ? c : 0;
            double rx = double.TryParse(GetVal("Receive rate (Mbps)"), out var r) ? r : 0;
            double tx = double.TryParse(GetVal("Transmit rate (Mbps)"), out var t) ? t : 0;

            return new WifiLinkSnapshot
            {
                IsConnected = connected,
                AdapterName = string.IsNullOrWhiteSpace(GetVal("Description")) ? GetVal("Name") : GetVal("Description"),
                Ssid = connected ? GetVal("SSID") : "Disconnected",
                Bssid = connected ? (GetVal("AP BSSID") is { Length: > 0 } ap ? ap : GetVal("BSSID")).ToUpperInvariant() : "",
                RadioType = GetVal("Radio type"),
                Authentication = GetVal("Authentication"),
                Channel = ch,
                SignalPct = sigPct,
                EstimatedRssiDbm = estRssi,
                RxRateMbps = rx,
                TxRateMbps = tx,
                GatewayIp = gatewayIp
            };
        }
        catch
        {
            return new WifiLinkSnapshot { GatewayIp = gatewayIp };
        }
    }

    public static string DetectDefaultGateway()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var props = ni.GetIPProperties();
                var gw = props.GatewayAddresses
                    .FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork &&
                                         !g.Address.Equals(IPAddress.Any));
                if (gw != null) return gw.Address.ToString();
            }
        }
        catch { }
        return "";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
    }
}
