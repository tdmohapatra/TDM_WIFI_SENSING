using System.Diagnostics;
using System.Text.RegularExpressions;

namespace StarSensing.Dashboard.Services.NetworkIntel;

/// <summary>
/// Read-only Wi-Fi encryption &amp; rogue-AP heuristic audit using netsh.
/// Reports security posture indicators only — never claims confirmed attacks.
/// </summary>
public sealed class WifiSecurityAuditService
{
    public IReadOnlyList<SecurityFinding> LastFindings { get; private set; } = [];
    public DateTimeOffset? LastAuditUtc { get; private set; }

    public async Task<IReadOnlyList<SecurityFinding>> RunAuditAsync(CancellationToken ct = default)
    {
        var findings = new List<SecurityFinding>();
        var now = DateTimeOffset.UtcNow;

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
            psi.ArgumentList.Add("networks");
            psi.ArgumentList.Add("mode=bssid");

            using var proc = Process.Start(psi);
            if (proc == null) return LastFindings;

            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tCts.CancelAfter(6000);
            try { await proc.WaitForExitAsync(tCts.Token); }
            catch { try { proc.Kill(true); } catch { } }
            string output = await outTask;
            _ = await errTask;

            var parsed = ParseNetshNetworks(output);
            // Track encryption mismatch across same SSID (possible misconfiguration or evil-twin indicator).
            var encBySsid = parsed
                .Where(p => !string.IsNullOrWhiteSpace(p.Ssid))
                .GroupBy(p => p.Ssid, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Auth).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), StringComparer.OrdinalIgnoreCase);

            foreach (var ap in parsed)
            {
                string authUp = ap.Auth.ToUpperInvariant();
                if (authUp.Contains("OPEN"))
                {
                    findings.Add(new SecurityFinding(ap.Ssid, ap.Bssid, $"{ap.Auth} / {ap.Cipher}", "HIGH",
                        "Open (unencrypted) Wi-Fi network — traffic can be eavesdropped.", ap.SignalPct, ap.Channel, now));
                }
                else if (authUp.Contains("WEP") || ap.Cipher.Contains("WEP", StringComparison.OrdinalIgnoreCase))
                {
                    findings.Add(new SecurityFinding(ap.Ssid, ap.Bssid, $"{ap.Auth} / {ap.Cipher}", "HIGH",
                        "Deprecated WEP encryption — trivially breakable.", ap.SignalPct, ap.Channel, now));
                }
                else if (ap.Cipher.Contains("TKIP", StringComparison.OrdinalIgnoreCase) || (authUp.Contains("WPA") && !authUp.Contains("WPA2") && !authUp.Contains("WPA3")))
                {
                    findings.Add(new SecurityFinding(ap.Ssid, ap.Bssid, $"{ap.Auth} / {ap.Cipher}", "MEDIUM",
                        "Legacy WPA/TKIP encryption detected — upgrade AP to WPA2-AES or WPA3.", ap.SignalPct, ap.Channel, now));
                }
                else if (!string.IsNullOrWhiteSpace(ap.Ssid) && encBySsid.TryGetValue(ap.Ssid, out var auths) && auths.Count > 1)
                {
                    findings.Add(new SecurityFinding(ap.Ssid, ap.Bssid, $"{ap.Auth} / {ap.Cipher}", "LOW",
                        $"Mixed auth types across BSSIDs for SSID '{ap.Ssid}' ({string.Join(", ", auths)}) — verify AP consistency.", ap.SignalPct, ap.Channel, now));
                }
                else
                {
                    findings.Add(new SecurityFinding(ap.Ssid, ap.Bssid, $"{ap.Auth} / {ap.Cipher}", "OK",
                        "Modern encryption detected (WPA2/WPA3).", ap.SignalPct, ap.Channel, now));
                }
            }
        }
        catch (Exception ex)
        {
            findings.Add(new SecurityFinding("Audit Error", "", "", "LOW", $"Could not run netsh security scan: {ex.Message}", 0, 0, now));
        }

        LastFindings = findings
            .OrderByDescending(f => f.Severity switch { "HIGH" => 3, "MEDIUM" => 2, "LOW" => 1, _ => 0 })
            .ThenByDescending(f => f.SignalPct)
            .ToList();
        LastAuditUtc = now;
        return LastFindings;
    }

    private sealed record ParsedBssid(string Ssid, string Bssid, string Auth, string Cipher, int SignalPct, int Channel);

    private static List<ParsedBssid> ParseNetshNetworks(string output)
    {
        var list = new List<ParsedBssid>();
        string ssid = "", auth = "", cipher = "", bssid = "";
        int sig = 0, ch = 0;

        void Flush()
        {
            if (!string.IsNullOrWhiteSpace(bssid))
                list.Add(new ParsedBssid(string.IsNullOrWhiteSpace(ssid) ? "(hidden)" : ssid, bssid.ToUpperInvariant(), auth, cipher, sig, ch));
            bssid = ""; sig = 0; ch = 0;
        }

        foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var mSsid = Regex.Match(raw, @"^SSID\s+\d+\s*:\s*(.*)$");
            if (mSsid.Success) { Flush(); ssid = mSsid.Groups[1].Value.Trim(); auth = ""; cipher = ""; continue; }

            var mAuth = Regex.Match(raw, @"^\s*Authentication\s*:\s*(.+)$");
            if (mAuth.Success) { auth = mAuth.Groups[1].Value.Trim(); continue; }

            var mCip = Regex.Match(raw, @"^\s*Encryption\s*:\s*(.+)$");
            if (mCip.Success) { cipher = mCip.Groups[1].Value.Trim(); continue; }

            var mBssid = Regex.Match(raw, @"^\s*BSSID\s+\d+\s*:\s*([0-9a-fA-F:]{17})");
            if (mBssid.Success) { Flush(); bssid = mBssid.Groups[1].Value.Trim(); continue; }

            var mSig = Regex.Match(raw, @"^\s*Signal\s*:\s*(\d+)%");
            if (mSig.Success) { sig = int.Parse(mSig.Groups[1].Value); continue; }

            var mCh = Regex.Match(raw, @"^\s*Channel\s*:\s*(\d+)");
            if (mCh.Success) { ch = int.Parse(mCh.Groups[1].Value); }
        }
        Flush();
        return list;
    }
}
