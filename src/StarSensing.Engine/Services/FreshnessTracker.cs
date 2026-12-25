namespace StarSensing.Engine.Services;

/// <summary>
/// Tracks fresh vs. cached-duplicate Wi-Fi measurements and computes the actual
/// effective fresh sampling frequency from real OS scan timestamps.
/// </summary>
public sealed class FreshnessTracker
{
    private const int MaxTrackedBssids = 512;
    private const int RateWindowSize = 30;

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<DateTimeOffset> _freshBatchTimes = new();
    private long _scanSequence;
    private long _lastRecordedFreshScanSeq = -1;

    private sealed class Entry
    {
        public int RssiDbm;
        public int SignalQuality;
        public int Channel;
        public int FrequencyKHz;
        public long LastScanSequence;
        public DateTimeOffset LastFreshAt;
    }

    public long CurrentScanSequence
    {
        get { lock (_lock) return _scanSequence; }
    }

    /// <summary>Call only after an actual OS-level Wi-Fi scan completes.</summary>
    public long AdvanceScanSequence()
    {
        lock (_lock)
        {
            _scanSequence++;
            return _scanSequence;
        }
    }

    /// <summary>
    /// Classifies a single BSS observation as fresh or cached-duplicate and returns
    /// (isDuplicate, scanSequence, sampleAgeMs).
    /// </summary>
    public (bool IsDuplicate, long ScanSequence, long SampleAgeMs) Observe(
        string bssid,
        int rssiDbm,
        int signalQuality,
        int channel,
        int frequencyKHz,
        DateTimeOffset now)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(bssid, out var entry))
            {
                if (_entries.Count >= MaxTrackedBssids)
                {
                    var oldestKey = _entries.MinBy(kv => kv.Value.LastFreshAt).Key;
                    if (!string.IsNullOrEmpty(oldestKey))
                        _entries.Remove(oldestKey);
                }

                _entries[bssid] = new Entry
                {
                    RssiDbm = rssiDbm,
                    SignalQuality = signalQuality,
                    Channel = channel,
                    FrequencyKHz = frequencyKHz,
                    LastScanSequence = _scanSequence,
                    LastFreshAt = now
                };
                RecordFreshBatchTime(now);
                return (false, _scanSequence, 0);
            }

            bool valuesChanged =
                entry.RssiDbm != rssiDbm ||
                entry.SignalQuality != signalQuality ||
                entry.Channel != channel ||
                entry.FrequencyKHz != frequencyKHz;

            bool newScanOccurred = _scanSequence > entry.LastScanSequence;

            if (!newScanOccurred && !valuesChanged)
            {
                long ageMs = (long)Math.Max(0, (now - entry.LastFreshAt).TotalMilliseconds);
                return (true, entry.LastScanSequence, ageMs);
            }

            entry.RssiDbm = rssiDbm;
            entry.SignalQuality = signalQuality;
            entry.Channel = channel;
            entry.FrequencyKHz = frequencyKHz;
            entry.LastScanSequence = _scanSequence;
            entry.LastFreshAt = now;
            RecordFreshBatchTime(now);
            return (false, _scanSequence, 0);
        }
    }

    private void RecordFreshBatchTime(DateTimeOffset now)
    {
        // Only record one timestamp per fresh scan cycle so multi-AP batches don't inflate Hz.
        if (_scanSequence == _lastRecordedFreshScanSeq && _freshBatchTimes.Count > 0)
            return;

        _lastRecordedFreshScanSeq = _scanSequence;
        _freshBatchTimes.Enqueue(now);
        while (_freshBatchTimes.Count > RateWindowSize)
            _freshBatchTimes.Dequeue();
    }

    /// <summary>Effective fresh scan rate in Hz measured from real timestamps.</summary>
    public double EffectiveSampleRateHz
    {
        get
        {
            lock (_lock)
            {
                if (_freshBatchTimes.Count < 2)
                    return 0.0;

                var first = _freshBatchTimes.Peek();
                DateTimeOffset last = first;
                foreach (var t in _freshBatchTimes)
                    last = t;

                double elapsedSec = (last - first).TotalSeconds;
                if (elapsedSec <= 0.05)
                    return 0.0;

                return (_freshBatchTimes.Count - 1) / elapsedSec;
            }
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _entries.Clear();
            _freshBatchTimes.Clear();
            _scanSequence = 0;
            _lastRecordedFreshScanSeq = -1;
        }
    }
}
