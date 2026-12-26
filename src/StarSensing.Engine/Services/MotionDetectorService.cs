using StarSensing.Core.Interfaces;
using StarSensing.Core.Models;

namespace StarSensing.Engine.Services;

/// <summary>
/// Freshness-aware rule-based motion detector (local fallback when Python ML is unavailable).
/// Uses adaptive quiet-period RSSI baselines, noise-floor variance estimation,
/// multi-AP corroboration, EMA confidence smoothing, and hysteresis start/end events.
/// </summary>
public class MotionDetectorService : IMotionDetector, IDisposable
{
    private readonly ILogger<MotionDetectorService> _logger;
    private readonly SemaphoreSlim _analysisLock = new(1, 1);
    private readonly double _subtleMovementVariance;
    private readonly double _movementVariance;
    private readonly double _highActivityVariance;
    private readonly double _enterThreshold = 0.45;
    private readonly double _exitThreshold = 0.25;
    private const int MinOnBatches = 2;
    private const int MinOffBatches = 3;
    private const int WindowSize = 10;
    private const int MaxTrackedBssids = 256;
    private const double MinNoiseFloorVar = 0.25;

    private double _motionConfidence;
    private double _smoothedConfidence;
    private bool _motionActive;
    private int _onStreak;
    private int _offStreak;
    private DateTimeOffset? _eventStartedAt;
    private readonly List<MotionEvent> _recentEvents = new();
    private readonly Dictionary<string, ApState> _apStates = new(StringComparer.OrdinalIgnoreCase);

    private sealed class ApState
    {
        public Queue<(long TsMs, int Rssi)> Window { get; } = new();
        public double BaselineRssi;
        public double NoiseFloorVar = MinNoiseFloorVar;
        public int LastRssi;
        public bool Initialized;
        public DateTimeOffset LastSeen;
    }

    public double CurrentMotionConfidence => Volatile.Read(ref _motionConfidence);
    public bool IsMotionActive => Volatile.Read(ref _motionActive);
    public IReadOnlyList<MotionEvent> RecentEvents
    {
        get
        {
            _analysisLock.Wait();
            try { return _recentEvents.ToArray(); }
            finally { _analysisLock.Release(); }
        }
    }

    public void Dispose() => _analysisLock.Dispose();

    public MotionDetectorService(ILogger<MotionDetectorService> logger, IConfiguration config)
    {
        _logger = logger;
        _subtleMovementVariance = config.GetValue<double>("SensingConfig:MotionThresholds:SubtleMovementVariance", 1.5);
        _movementVariance = config.GetValue<double>("SensingConfig:MotionThresholds:MovementVariance", 3.0);
        _highActivityVariance = config.GetValue<double>("SensingConfig:MotionThresholds:HighActivityVariance", 6.0);
    }

    public async Task<EnvironmentState> AnalyzeAsync(ScanBatch batch, CancellationToken ct = default)
    {
        await _analysisLock.WaitAsync(ct);
        try
        {
            var now = batch.Timestamp;
            var state = new EnvironmentState
            {
                Timestamp = now,
                FreshApCount = batch.FreshCount,
                DuplicateApCount = batch.DuplicateCount,
                EffectiveSampleRateHz = batch.EffectiveSampleRateHz,
                FrequencyAnalysisAvailable = false,
                ModelHealth = "fallback=rule-based",
                ModelVersion = "v2.0-fallback",
                LocationStatus = "LOCATION UNCERTAIN",
                Source = "Fallback"
            };

            var freshMeasurements = batch.Measurements.Where(m => !m.IsDuplicate).ToList();
            if (freshMeasurements.Count == 0)
            {
                state.MotionConfidence = _smoothedConfidence;
                state.MotionActive = _motionActive;
                state.Classification = Classify(_smoothedConfidence);
                state.ActiveApCount = _apStates.Count;
                return state;
            }

            int activeAps = 0;
            int elevatedAps = 0;
            double totalVariance = 0;
            double peakStdDev = 0;
            double maxDelta = 0;

            foreach (var m in freshMeasurements)
            {
                if (!_apStates.TryGetValue(m.Bssid, out var ap))
                {
                    if (_apStates.Count >= MaxTrackedBssids)
                    {
                        var oldest = _apStates.MinBy(kv => kv.Value.LastSeen).Key;
                        if (!string.IsNullOrEmpty(oldest)) _apStates.Remove(oldest);
                    }
                    ap = new ApState { BaselineRssi = m.RssiDbm, LastRssi = m.RssiDbm, Initialized = true, LastSeen = now };
                    _apStates[m.Bssid] = ap;
                }

                double stepDelta = Math.Abs(m.RssiDbm - ap.LastRssi);
                maxDelta = Math.Max(maxDelta, stepDelta);
                ap.LastRssi = m.RssiDbm;
                ap.LastSeen = now;

                ap.Window.Enqueue((m.TimestampMs, m.RssiDbm));
                if (ap.Window.Count > WindowSize) ap.Window.Dequeue();

                if (ap.Window.Count < 4)
                    continue;

                var samples = ap.Window.ToArray();
                double avg = samples.Average(s => s.Rssi);
                double variance = samples.Average(s => Math.Pow(s.Rssi - avg, 2));
                double stdDev = Math.Sqrt(variance);
                double elapsedSec = Math.Max(0.1, (samples[^1].TsMs - samples[0].TsMs) / 1000.0);
                double changeRate = (samples[^1].Rssi - samples[0].Rssi) / elapsedSec;
                double sampleRate = samples.Length >= 2 ? (samples.Length - 1) / elapsedSec : 0;

                // Adapt quiet-period baseline & noise floor slowly only when motion is not active.
                if (!_motionActive && variance <= _subtleMovementVariance)
                {
                    ap.BaselineRssi = 0.9 * ap.BaselineRssi + 0.1 * avg;
                    double estFloor = Math.Max(MinNoiseFloorVar, variance);
                    ap.NoiseFloorVar = 0.9 * ap.NoiseFloorVar + 0.1 * estFloor;
                }

                double snrVar = variance / Math.Max(MinNoiseFloorVar, ap.NoiseFloorVar);
                double baselineDelta = avg - ap.BaselineRssi;
                double apConf = ComputeApConfidence(variance, snrVar, stepDelta);
                if (variance > _subtleMovementVariance || stepDelta >= 6.0)
                    elevatedAps++;

                double attenDb = Math.Max(0, -baselineDelta);
                string distLabel = attenDb >= 8.0 ? "RF DISTURBANCE" : "STABLE";

                state.Signals.Add(new ProcessedSignal
                {
                    Bssid = m.Bssid,
                    Ssid = m.Ssid,
                    RawRssi = m.RssiDbm,
                    SmoothedRssi = avg,
                    Variance = variance,
                    StdDev = stdDev,
                    ChangeRate = changeRate,
                    MotionConfidence = apConf,
                    IsFresh = true,
                    EffectiveSampleRateHz = sampleRate,
                    FrequencyAvailable = false,
                    BaselineRssi = ap.BaselineRssi,
                    BaselineDelta = baselineDelta,
                    NoiseFloorVar = ap.NoiseFloorVar,
                    DisturbanceLabel = distLabel,
                    AttenuationScore = Math.Clamp(attenDb / 15.0, 0, 1),
                    Timestamp = now
                });

                totalVariance += variance;
                peakStdDev = Math.Max(peakStdDev, stdDev);
                activeAps++;
            }

            if (activeAps > 0)
            {
                double avgVariance = totalVariance / activeAps;
                double rawConfidence = ComputeBatchConfidence(avgVariance, elevatedAps, activeAps, maxDelta);

                // EMA smoothing prevents single-sample jitter.
                _smoothedConfidence = 0.6 * rawConfidence + 0.4 * _smoothedConfidence;
                _motionConfidence = _smoothedConfidence;

                state.MotionConfidence = _smoothedConfidence;
                state.ActiveApCount = activeAps;
                state.Classification = Classify(_smoothedConfidence);
                state.StabilityIndex = Math.Clamp(1.0 - (avgVariance / (_highActivityVariance * 1.5)), 0.0, 1.0);
                state.OccupancyConfidence = Math.Clamp(_smoothedConfidence * 0.85, 0.0, 1.0);

                // Hysteresis start/end event detection.
                if (!_motionActive)
                {
                    if (_smoothedConfidence >= _enterThreshold)
                    {
                        _onStreak++;
                        _offStreak = 0;
                        if (_onStreak >= MinOnBatches)
                        {
                            _motionActive = true;
                            _eventStartedAt = now;
                            EmitEvent(state, avgVariance, peakStdDev, activeAps, 0, "Motion started");
                        }
                    }
                    else
                    {
                        _onStreak = 0;
                    }
                }
                else
                {
                    if (_smoothedConfidence <= _exitThreshold)
                    {
                        _offStreak++;
                        _onStreak = 0;
                        if (_offStreak >= MinOffBatches)
                        {
                            int durMs = _eventStartedAt.HasValue
                                ? (int)Math.Max(0, (now - _eventStartedAt.Value).TotalMilliseconds)
                                : 0;
                            _motionActive = false;
                            _eventStartedAt = null;
                            EmitEvent(state, avgVariance, peakStdDev, activeAps, durMs, "Motion ended");
                        }
                    }
                    else
                    {
                        _offStreak = 0;
                    }
                }

                state.MotionActive = _motionActive;
            }

            return state;
        }
        finally
        {
            _analysisLock.Release();
        }
    }

    private double ComputeApConfidence(double variance, double snrVar, double stepDelta)
    {
        double fromVar;
        if (variance > _highActivityVariance) fromVar = 1.0;
        else if (variance > _movementVariance) fromVar = 0.7;
        else if (variance > _subtleMovementVariance) fromVar = 0.35;
        else fromVar = Math.Clamp(variance / Math.Max(0.1, _subtleMovementVariance) * 0.25, 0, 0.25);

        double fromSnr = Math.Clamp((snrVar - 1.5) / 10.0, 0, 0.8);
        double fromJump = stepDelta >= 8.0 ? 0.65 : stepDelta >= 5.0 ? 0.35 : 0.0;
        return Math.Clamp(Math.Max(fromVar, Math.Max(fromSnr, fromJump)), 0.0, 1.0);
    }

    private double ComputeBatchConfidence(double avgVariance, int elevatedAps, int activeAps, double maxDelta)
    {
        double baseConf;
        if (avgVariance > _highActivityVariance) baseConf = 1.0;
        else if (avgVariance > _movementVariance) baseConf = 0.7;
        else if (avgVariance > _subtleMovementVariance) baseConf = 0.35;
        else baseConf = Math.Clamp(avgVariance / Math.Max(0.1, _subtleMovementVariance) * 0.2, 0, 0.2);

        // False-positive suppression: with >= 3 APs visible, dampen lone single-AP glitches.
        if (activeAps >= 3 && elevatedAps <= 1 && maxDelta < 10.0)
            baseConf *= 0.45;

        return Math.Clamp(baseConf, 0.0, 1.0);
    }

    private void EmitEvent(EnvironmentState state, double avgVariance, double peakStdDev, int activeAps, int durationMs, string prefix)
    {
        var eventType = avgVariance > _highActivityVariance
            ? MotionEventType.EnvironmentalChange
            : avgVariance > _movementVariance
                ? MotionEventType.Movement
                : MotionEventType.SubtleMovement;

        var affectedBssids = state.Signals
            .OrderByDescending(s => s.Variance)
            .Take(5)
            .Select(s => s.Bssid)
            .ToList();

        var evt = new MotionEvent
        {
            EventType = eventType,
            Confidence = _smoothedConfidence,
            Description = $"{prefix}: {eventType} across {activeAps} APs",
            AffectedApCount = activeAps,
            AffectedBssids = affectedBssids,
            AverageVariance = avgVariance,
            PeakRssiChange = peakStdDev,
            DurationMs = durationMs,
            Timestamp = state.Timestamp
        };

        _recentEvents.Add(evt);
        while (_recentEvents.Count > 50) _recentEvents.RemoveAt(0);
        state.ActiveEvents.Add(evt);

        _logger.LogInformation(
            "{Prefix}. Confidence={Confidence:P0}, ActiveAps={ActiveAps}, AvgVar={AvgVar:F2}, DurMs={DurMs}",
            prefix, _smoothedConfidence, activeAps, avgVariance, durationMs);
    }

    private static EnvironmentClassification Classify(double conf) => conf switch
    {
        >= 0.8 => EnvironmentClassification.HighActivity,
        >= 0.5 => EnvironmentClassification.ModerateActivity,
        >= 0.2 => EnvironmentClassification.LowActivity,
        > 0.05 => EnvironmentClassification.Transition,
        _ => EnvironmentClassification.Static
    };

    public async Task ResetBaselineAsync(CancellationToken ct = default)
    {
        await _analysisLock.WaitAsync(ct);
        try
        {
            _apStates.Clear();
            _recentEvents.Clear();
            _motionConfidence = 0;
            _smoothedConfidence = 0;
            _motionActive = false;
            _onStreak = 0;
            _offStreak = 0;
            _eventStartedAt = null;
            _logger.LogInformation("Motion detection baseline reset.");
        }
        finally
        {
            _analysisLock.Release();
        }
    }
}
