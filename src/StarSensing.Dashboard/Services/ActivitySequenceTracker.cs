namespace StarSensing.Dashboard.Services;

/// <summary>
/// A temporally ordered, fading RF activity transition candidate between two zones.
/// Explicitly represents a possible RF activity sequence — never a confirmed human path.
/// </summary>
public sealed class ActivityTransitionArc
{
    public const string DefaultLabel = "POSSIBLE RF ACTIVITY TRANSITION";

    public string Id { get; init; } = "";
    public string FromZoneId { get; init; } = "";
    public string FromZoneName { get; init; } = "";
    public double FromX { get; init; }
    public double FromY { get; init; }
    public string ToZoneId { get; init; } = "";
    public string ToZoneName { get; init; } = "";
    public double ToX { get; init; }
    public double ToY { get; init; }
    public DateTimeOffset TimestampUtc { get; init; }
    public double DeltaPct { get; init; }
    public int SupportingAps { get; init; }
    public bool IsUncertain { get; init; }
    public string Label { get; init; } = DefaultLabel;
    public double AgeSeconds { get; set; }
}

/// <summary>
/// Detects time-ordered cross-zone RF disturbance increases using calibration defaults.
/// Gates on fresh RF observations, minimum disturbance jump, independent AP corroboration,
/// transition time window, max visible count, and trail expiration.
/// </summary>
public sealed class ActivitySequenceTracker
{
    public double MinActivityIncreasePct { get; }
    public int MinIndependentAps { get; }
    public double MinWindowSeconds { get; }
    public double MaxWindowSeconds { get; }
    public int MaxVisibleTransitions { get; }
    public double TrailExpirationSeconds { get; }

    private sealed record ZonePeak(
        string ZoneId,
        string ZoneName,
        double X,
        double Y,
        DateTimeOffset TimestampUtc,
        double DeltaPct,
        int SupportingAps,
        bool IsUncertain);

    private readonly Dictionary<string, double> _lastZonePct = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ZonePeak> _recentPeaks = new();
    private readonly List<ActivityTransitionArc> _activeArcs = new();
    private long _seq;

    public IReadOnlyList<ActivityTransitionArc> ActiveArcs => _activeArcs;

    public ActivitySequenceTracker(
        double minActivityIncreasePct = 10.0,
        int minIndependentAps = 2,
        double minWindowSeconds = 5.0,
        double maxWindowSeconds = 30.0,
        int maxVisibleTransitions = 5,
        double trailExpirationSeconds = 60.0)
    {
        MinActivityIncreasePct = Math.Max(1.0, minActivityIncreasePct);
        MinIndependentAps = Math.Max(1, minIndependentAps);
        MinWindowSeconds = Math.Max(0.5, minWindowSeconds);
        MaxWindowSeconds = Math.Max(MinWindowSeconds + 0.5, maxWindowSeconds);
        MaxVisibleTransitions = Math.Clamp(maxVisibleTransitions, 1, 20);
        TrailExpirationSeconds = Math.Max(5.0, trailExpirationSeconds);
    }

    /// <summary>
    /// Feeds one zone observation. Returns a newly detected transition arc if corroborated, else null.
    /// Non-fresh batches are ignored without altering peak tracking.
    /// </summary>
    public ActivityTransitionArc? RecordObservation(
        string zoneId,
        string zoneName,
        double normalizedX,
        double normalizedY,
        double motionPct,
        int supportingApCount,
        bool isFresh,
        bool isUncertain,
        DateTimeOffset timestampUtc)
    {
        if (string.IsNullOrWhiteSpace(zoneId)) return null;
        if (!isFresh) return null;

        bool hadPrevious = _lastZonePct.TryGetValue(zoneId, out double prevPct);
        _lastZonePct[zoneId] = motionPct;
        if (!hadPrevious) return null;

        double delta = motionPct - prevPct;
        if (delta < MinActivityIncreasePct || supportingApCount < MinIndependentAps)
            return null;

        PruneInternal(timestampUtc);

        var peak = new ZonePeak(zoneId, zoneName, normalizedX, normalizedY, timestampUtc, delta, supportingApCount, isUncertain);

        // Find the most recent peak from a different zone inside [MinWindowSeconds, MaxWindowSeconds].
        ZonePeak? matchedFrom = null;
        for (int i = _recentPeaks.Count - 1; i >= 0; i--)
        {
            var cand = _recentPeaks[i];
            if (string.Equals(cand.ZoneId, zoneId, StringComparison.OrdinalIgnoreCase)) continue;
            double dt = (timestampUtc - cand.TimestampUtc).TotalSeconds;
            if (dt < MinWindowSeconds) continue;
            if (dt > MaxWindowSeconds) break;
            if (cand.SupportingAps < MinIndependentAps) continue;
            matchedFrom = cand;
            break;
        }

        _recentPeaks.Add(peak);
        if (_recentPeaks.Count > 64)
            _recentPeaks.RemoveRange(0, _recentPeaks.Count - 64);

        if (matchedFrom == null) return null;

        // Avoid duplicate identical (from -> to) arc within MinWindowSeconds.
        bool dup = _activeArcs.Any(a =>
            string.Equals(a.FromZoneId, matchedFrom.ZoneId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(a.ToZoneId, zoneId, StringComparison.OrdinalIgnoreCase) &&
            (timestampUtc - a.TimestampUtc).TotalSeconds < MinWindowSeconds);
        if (dup) return null;

        var arc = new ActivityTransitionArc
        {
            Id = $"seq-{++_seq}",
            FromZoneId = matchedFrom.ZoneId,
            FromZoneName = matchedFrom.ZoneName,
            FromX = matchedFrom.X,
            FromY = matchedFrom.Y,
            ToZoneId = zoneId,
            ToZoneName = zoneName,
            ToX = normalizedX,
            ToY = normalizedY,
            TimestampUtc = timestampUtc,
            DeltaPct = delta,
            SupportingAps = Math.Min(matchedFrom.SupportingAps, supportingApCount),
            IsUncertain = matchedFrom.IsUncertain || isUncertain,
            Label = ActivityTransitionArc.DefaultLabel,
            AgeSeconds = 0
        };

        _activeArcs.Add(arc);
        while (_activeArcs.Count > MaxVisibleTransitions)
            _activeArcs.RemoveAt(0);

        return arc;
    }

    public void Prune(DateTimeOffset nowUtc) => PruneInternal(nowUtc);

    public void Clear()
    {
        _lastZonePct.Clear();
        _recentPeaks.Clear();
        _activeArcs.Clear();
    }

    private void PruneInternal(DateTimeOffset nowUtc)
    {
        double peakMaxAge = Math.Max(MaxWindowSeconds + 5.0, 40.0);
        for (int i = _recentPeaks.Count - 1; i >= 0; i--)
        {
            if ((nowUtc - _recentPeaks[i].TimestampUtc).TotalSeconds > peakMaxAge)
                _recentPeaks.RemoveAt(i);
        }

        for (int i = _activeArcs.Count - 1; i >= 0; i--)
        {
            double age = Math.Max(0, (nowUtc - _activeArcs[i].TimestampUtc).TotalSeconds);
            _activeArcs[i].AgeSeconds = age;
            if (age > TrailExpirationSeconds)
                _activeArcs.RemoveAt(i);
        }
    }
}
