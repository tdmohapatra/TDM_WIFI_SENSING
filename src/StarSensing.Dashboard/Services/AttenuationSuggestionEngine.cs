using StarSensing.Core.Protos;

namespace StarSensing.Dashboard.Services;

public enum AttenuationSuggestionStatus
{
    Suggested = 0,
    ConfirmedSuspected = 1,
    Dismissed = 2
}

/// <summary>
/// Evidence-based environmental attenuation candidate derived from persistent fresh RF observations.
/// Never represents verified physical geometry, material, or exact obstacle location.
/// </summary>
public sealed class AttenuationSuggestion
{
    public const string DefaultLabel = "POSSIBLE ATTENUATION REGION";

    public string SuggestionId { get; init; } = "";
    public string DisturbanceId { get; init; } = "";
    public string Label { get; init; } = DefaultLabel;
    public double WorldX { get; init; }
    public double WorldY { get; init; }
    public double RadiusMeters { get; init; } = 1.25;
    public double AttenuationDb { get; init; }
    public double DurationSeconds { get; init; }
    public int SupportingApCount { get; init; }
    public string SupportingApsText { get; init; } = "";
    public string EvidenceQuality { get; init; } = "LOW";
    public string LocationUncertainty { get; init; } = "HIGH — SINGLE-AP / UNCALIBRATED";
    public double ConfidenceScore { get; init; }
    public bool IsUncertain { get; init; } = true;
    public AttenuationSuggestionStatus Status { get; set; } = AttenuationSuggestionStatus.Suggested;
    public DateTimeOffset LastUpdatedUtc { get; init; }

    public string SummaryLine => $"{Label} · -{AttenuationDb:F1} dB · {DurationSeconds:F0}s · {SupportingApCount} AP(s) · {EvidenceQuality}";

    public string FormatEvidenceReport() =>
        $"{Label}\n" +
        $"Attenuation: -{AttenuationDb:F1} dB  ·  Duration: {DurationSeconds:F0}s\n" +
        $"Supporting APs ({SupportingApCount}): {(string.IsNullOrWhiteSpace(SupportingApsText) ? "Unspecified" : SupportingApsText)}\n" +
        $"Evidence quality: {EvidenceQuality}\n" +
        $"Location uncertainty: {LocationUncertainty}\n" +
        $"Note: RF attenuation does NOT prove wall/obstacle shape, material, or exact coordinates.";
}

/// <summary>
/// Evaluates live RF disturbances against attenuation threshold/duration defaults and manages
/// suggestion deduplication, confirmation, and dismissal without creating automatic walls.
/// </summary>
public sealed class AttenuationSuggestionEngine
{
    public double MinAttenuationDb { get; }
    public double MinDurationSeconds { get; }
    private const int MaxDismissedIds = 256;

    private readonly Dictionary<string, AttenuationSuggestion> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _dismissedIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _dismissedOrder = new();

    public AttenuationSuggestionEngine(double minAttenuationDb = 4.5, double minDurationSeconds = 20.0)
    {
        MinAttenuationDb = Math.Max(1.0, minAttenuationDb);
        MinDurationSeconds = Math.Max(1.0, minDurationSeconds);
    }

    public IReadOnlyList<AttenuationSuggestion> Evaluate(
        IEnumerable<RfDisturbanceMsg> disturbances,
        bool isFresh,
        double viewportSpanMeters,
        bool hasCalibratedBearing,
        DateTimeOffset nowUtc,
        Func<string, string?>? apLabelLookup = null)
    {
        if (!isFresh)
            return GetVisibleSuggestions();

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in disturbances)
        {
            double durSec = d.DurationMs / 1000.0;
            if (d.AttenuationDb < MinAttenuationDb || durSec < MinDurationSeconds)
                continue;

            string key = string.IsNullOrWhiteSpace(d.Id)
                ? $"{d.Bssid}:{Math.Round(d.X, 2)}:{Math.Round(d.Y, 2)}"
                : d.Id;

            if (_dismissedIds.Contains(key))
                continue;

            seenIds.Add(key);
            string apInfo = string.IsNullOrWhiteSpace(d.Bssid)
                ? $"{Math.Max(1, d.SupportingApCount)} AP(s)"
                : apLabelLookup?.Invoke(d.Bssid) ?? d.Bssid;

            string quality;
            string uncertainty;
            if (d.SupportingApCount >= 2 && hasCalibratedBearing && !d.IsUncertain)
            {
                quality = "HIGH (multi-AP + calibrated)";
                uncertainty = "MODERATE — directional sector only";
            }
            else if (d.SupportingApCount >= 2)
            {
                quality = "MEDIUM (multi-AP)";
                uncertainty = "HIGH — uncalibrated/approximate sector";
            }
            else
            {
                quality = "LOW (single-AP)";
                uncertainty = "VERY HIGH — single AP link cannot triangulate";
            }

            double wx = (d.X - 0.5) * viewportSpanMeters;
            double wy = (d.Y - 0.5) * viewportSpanMeters;
            double radius = Math.Clamp(0.85 + d.Score * 1.15, 0.85, 2.5);

            var existingStatus = _byId.TryGetValue(key, out var prev)
                ? prev.Status
                : AttenuationSuggestionStatus.Suggested;

            _byId[key] = new AttenuationSuggestion
            {
                SuggestionId = key,
                DisturbanceId = d.Id,
                Label = AttenuationSuggestion.DefaultLabel,
                WorldX = wx,
                WorldY = wy,
                RadiusMeters = radius,
                AttenuationDb = d.AttenuationDb,
                DurationSeconds = durSec,
                SupportingApCount = Math.Max(1, d.SupportingApCount),
                SupportingApsText = apInfo,
                EvidenceQuality = quality,
                LocationUncertainty = uncertainty,
                ConfidenceScore = Math.Clamp(d.Score, 0.0, 1.0),
                IsUncertain = d.IsUncertain || d.SupportingApCount < 2 || !hasCalibratedBearing,
                Status = existingStatus,
                LastUpdatedUtc = nowUtc
            };
        }

        // Expire stale unconfirmed suggestions that disappeared for > 2 minutes.
        foreach (var kv in _byId.ToList())
        {
            if (kv.Value.Status == AttenuationSuggestionStatus.Suggested &&
                !seenIds.Contains(kv.Key) &&
                (nowUtc - kv.Value.LastUpdatedUtc).TotalSeconds > 120.0)
            {
                _byId.Remove(kv.Key);
            }
        }

        return GetVisibleSuggestions();
    }

    public bool Dismiss(string suggestionId)
    {
        if (string.IsNullOrWhiteSpace(suggestionId)) return false;
        if (_dismissedIds.Add(suggestionId))
        {
            _dismissedOrder.Enqueue(suggestionId);
            while (_dismissedOrder.Count > MaxDismissedIds)
                _dismissedIds.Remove(_dismissedOrder.Dequeue());
        }
        return _byId.Remove(suggestionId);
    }

    public AttenuationSuggestion? MarkConfirmed(string suggestionId)
    {
        if (!_byId.TryGetValue(suggestionId, out var sug)) return null;
        sug.Status = AttenuationSuggestionStatus.ConfirmedSuspected;
        return sug;
    }

    public IReadOnlyList<AttenuationSuggestion> GetVisibleSuggestions() =>
        _byId.Values
            .Where(s => s.Status != AttenuationSuggestionStatus.Dismissed)
            .OrderByDescending(s => s.ConfidenceScore)
            .Take(8)
            .ToList();
}
