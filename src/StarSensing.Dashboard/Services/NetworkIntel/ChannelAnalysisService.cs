using StarSensing.Dashboard.Models;

namespace StarSensing.Dashboard.Services.NetworkIntel;

/// <summary>
/// Real 2.4 GHz &amp; 5 GHz channel interference and recommendation engine.
/// Reuses the single shared NetworkFilterManager — zero duplicate Wi-Fi scanner.
/// </summary>
public sealed class ChannelAnalysisService
{
    private static readonly int[] Channels24 = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
    private static readonly int[] Channels24Advise = [1, 6, 11];
    private static readonly int[] Channels5 = [36, 40, 44, 48, 149, 153, 157, 161, 165];

    public IReadOnlyList<ChannelScore> Analyze(IReadOnlyList<SelectableNetwork> allNetworks, int currentChannel, int onlineCutoffSec = 25)
    {
        var now = DateTimeOffset.UtcNow;
        var online = allNetworks
            .Where(n => n.Channel > 0 && n.LastSeen is DateTimeOffset ls && (now - ls).TotalSeconds <= onlineCutoffSec)
            .ToList();

        var results = new List<ChannelScore>();

        var scores24 = new List<ChannelScore>();
        foreach (int ch in Channels24)
        {
            int exact = 0, overlap = 0, strongest = -100;
            double weightSum = 0;
            foreach (var n in online.Where(x => x.Channel >= 1 && x.Channel <= 14))
            {
                int diff = Math.Abs(n.Channel - ch);
                if (diff >= 5) continue;
                double sigWeight = Math.Clamp((n.LatestRssi + 100.0) / 60.0, 0.1, 1.0);
                if (diff == 0)
                {
                    exact++;
                    weightSum += sigWeight * 1.0;
                }
                else
                {
                    overlap++;
                    weightSum += sigWeight * Math.Max(0.15, (5 - diff) / 5.0 * 0.7);
                }
                if (n.LatestRssi > strongest) strongest = n.LatestRssi;
            }
            double score = Math.Round(Math.Clamp(weightSum * 18.0, 0, 100), 1);
            scores24.Add(new ChannelScore("2.4 GHz", ch, exact, overlap, strongest, score, Rate(score), ch == currentChannel, false));
        }
        int best24 = scores24.Where(s => Channels24Advise.Contains(s.Channel)).OrderBy(s => s.InterferenceScore).ThenBy(s => s.ApCount).First().Channel;
        results.AddRange(scores24.Select(s => s.Channel == best24 ? s with { IsRecommended = true } : s));

        var scores5 = new List<ChannelScore>();
        foreach (int ch in Channels5)
        {
            var onCh = online.Where(x => x.Channel == ch).ToList();
            int strongest = onCh.Count > 0 ? onCh.Max(x => x.LatestRssi) : -100;
            double weightSum = onCh.Sum(n => Math.Clamp((n.LatestRssi + 100.0) / 60.0, 0.1, 1.0));
            double score = Math.Round(Math.Clamp(weightSum * 18.0, 0, 100), 1);
            scores5.Add(new ChannelScore("5 GHz", ch, onCh.Count, 0, strongest, score, Rate(score), ch == currentChannel, false));
        }
        int best5 = scores5.OrderBy(s => s.InterferenceScore).ThenBy(s => s.ApCount).First().Channel;
        results.AddRange(scores5.Select(s => s.Channel == best5 ? s with { IsRecommended = true } : s));

        return results;
    }

    private static string Rate(double interferenceScore) => interferenceScore switch
    {
        < 20 => "EXCELLENT",
        < 45 => "GOOD",
        < 70 => "CROWDED",
        _ => "CONGESTED"
    };
}
