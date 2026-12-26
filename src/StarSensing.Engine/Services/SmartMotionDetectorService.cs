using Google.Protobuf.WellKnownTypes;
using Grpc.Net.Client;
using StarSensing.Core.Interfaces;
using StarSensing.Core.Models;
using StarSensing.Core.Protos;

namespace StarSensing.Engine.Services;

/// <summary>
/// Primary motion/signal processor: calls Python gRPC for ML features, falls back to
/// local variance detection, persists features/events/zones to SQL Server.
/// </summary>
public sealed class SmartMotionDetectorService : IMotionDetector, ISignalProcessor, IDisposable
{
    private readonly ILogger<SmartMotionDetectorService> _logger;
    private readonly ISignalStore _store;
    private readonly EnvironmentStateCache _cache;
    private readonly MotionDetectorService _fallback;
    private readonly string _pythonAddress;
    private readonly int _processIntervalMs;
    private readonly SemaphoreSlim _processLock = new(1, 1);

    private GrpcChannel? _channel;
    private SignalProcessorService.SignalProcessorServiceClient? _python;
    private bool _pythonAvailable;
    private DateTimeOffset _lastPythonAttempt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastProcessAt = DateTimeOffset.MinValue;
    private readonly List<MotionEvent> _recentEvents = new();
    private readonly object _eventsLock = new();
    private double _motionConfidence;
    private long _duplicateBatchesSkipped;
    private long _pythonTimeouts;
    private long _totalProcessedBatches;
    private double _lastPythonRpcMs;
    private double _lastProcessMs;
    private double _lastSqlWriteMs;

    public double CurrentMotionConfidence => Volatile.Read(ref _motionConfidence);
    public IReadOnlyList<MotionEvent> RecentEvents { get { lock (_eventsLock) return _recentEvents.ToArray(); } }
    public long DuplicateBatchesSkipped => Interlocked.Read(ref _duplicateBatchesSkipped);
    public long PythonTimeouts => Interlocked.Read(ref _pythonTimeouts);
    public long TotalProcessedBatches => Interlocked.Read(ref _totalProcessedBatches);
    public double LastPythonRpcMs => _lastPythonRpcMs;
    public double LastProcessMs => _lastProcessMs;
    public double LastSqlWriteMs => _lastSqlWriteMs;

    public SmartMotionDetectorService(
        ILogger<SmartMotionDetectorService> logger,
        ISignalStore store,
        EnvironmentStateCache cache,
        MotionDetectorService fallback,
        IConfiguration config)
    {
        _logger = logger;
        _store = store;
        _cache = cache;
        _fallback = fallback;
        _pythonAddress = config.GetValue<string>("SensingConfig:PythonProcessorAddress")
            ?? "http://localhost:5051";
        _processIntervalMs = config.GetValue<int>("SensingConfig:PythonProcessIntervalMs", 200);
    }

    public EnvironmentState? GetCachedState(Guid batchId) => _cache.Get(batchId);

    public async Task<EnvironmentState> AnalyzeAsync(ScanBatch batch, CancellationToken ct = default)
    {
        var cached = _cache.Get(batch.BatchId);
        if (cached != null)
            return cached;

        return await ProcessAsync(batch, ct);
    }

    public async Task<EnvironmentState> ProcessAsync(ScanBatch batch, CancellationToken ct = default)
    {
        // Skip duplicate-only cached enumerations — never run ML/SQL on stale repeats (including cold start).
        if (batch.FreshCount == 0)
        {
            Interlocked.Increment(ref _duplicateBatchesSkipped);
            var prev = _cache.Latest;
            return prev.Signals.Count > 0 ? CloneWithFreshness(prev, batch) : prev;
        }

        await _processLock.WaitAsync(ct);
        var procSw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // Re-check cache & throttle inside lock to prevent concurrent double-processing.
            var existingCached = _cache.Get(batch.BatchId);
            if (existingCached != null)
                return existingCached;

            if ((DateTimeOffset.UtcNow - _lastProcessAt).TotalMilliseconds < _processIntervalMs)
            {
                var prev = _cache.Latest;
                if (prev.Signals.Count > 0)
                    return CloneWithFreshness(prev, batch);
            }

            EnvironmentState state;
            ProcessingResult? pythonResult = null;

            if (await TryEnsurePythonClientAsync(ct))
            {
                try
                {
                    var msg = ToMeasurementBatch(batch);
                    var rpcSw = System.Diagnostics.Stopwatch.StartNew();
                    pythonResult = await _python!.ProcessBatchAsync(
                        msg,
                        deadline: DateTime.UtcNow.AddSeconds(3),
                        cancellationToken: ct);
                    _lastPythonRpcMs = rpcSw.Elapsed.TotalMilliseconds;
                    state = MapFromPython(pythonResult, batch);
                    if (!_pythonAvailable)
                    {
                        _logger.LogInformation("Connected to Python signal processor at {Address}", _pythonAddress);
                    }
                    _pythonAvailable = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Grpc.Core.RpcException ex) when (ex.StatusCode == Grpc.Core.StatusCode.DeadlineExceeded)
                {
                    Interlocked.Increment(ref _pythonTimeouts);
                    _pythonAvailable = false;
                    _logger.LogWarning("Python ProcessBatch timed out (>3s) — using local fallback.");
                    state = await _fallback.AnalyzeAsync(batch, ct);
                }
                catch (Exception ex)
                {
                    _pythonAvailable = false;
                    _logger.LogWarning(ex, "Python processor unavailable — using local fallback.");
                    state = await _fallback.AnalyzeAsync(batch, ct);
                }
            }
            else
            {
                state = await _fallback.AnalyzeAsync(batch, ct);
            }

            Volatile.Write(ref _motionConfidence, state.MotionConfidence);
            MergeEvents(state);
            _cache.Put(batch.BatchId, state);
            _lastProcessAt = DateTimeOffset.UtcNow;
            _lastProcessMs = procSw.Elapsed.TotalMilliseconds;

            var sqlSw = System.Diagnostics.Stopwatch.StartNew();
            await PersistAsync(batch, state, pythonResult != null, ct);
            _lastSqlWriteMs = sqlSw.Elapsed.TotalMilliseconds;

            long count = Interlocked.Increment(ref _totalProcessedBatches);
            if (count % 60 == 0)
            {
                _logger.LogInformation(
                    "Perf: processed={Count}, dupSkipped={Dup}, pyRpc={PyMs:F1}ms, proc={ProcMs:F1}ms, sql={SqlMs:F1}ms, timeouts={Timeouts}",
                    count, DuplicateBatchesSkipped, _lastPythonRpcMs, _lastProcessMs, _lastSqlWriteMs, PythonTimeouts);
            }
            return state;
        }
        finally
        {
            _processLock.Release();
        }
    }

    public async Task ResetBaselineAsync(CancellationToken ct = default)
    {
        await _processLock.WaitAsync(ct);
        try
        {
            await _fallback.ResetBaselineAsync(ct);
            lock (_eventsLock) _recentEvents.Clear();
            Volatile.Write(ref _motionConfidence, 0);
            _cache.Clear();
            _logger.LogInformation("Smart processor baseline reset.");
        }
        finally
        {
            _processLock.Release();
        }
    }

    private async Task<bool> TryEnsurePythonClientAsync(CancellationToken ct)
    {
        if (_pythonAvailable && _python != null)
            return true;

        // Retry Python connection every 10 s after failure.
        if ((DateTimeOffset.UtcNow - _lastPythonAttempt).TotalSeconds < 10)
            return false;

        _lastPythonAttempt = DateTimeOffset.UtcNow;

        if (!await IsPythonPortReachableAsync(ct))
        {
            _logger.LogDebug("Python service not listening at {Address}", _pythonAddress);
            return false;
        }

        try
        {
            if (_python == null)
            {
                _channel?.Dispose();
                _channel = GrpcChannel.ForAddress(_pythonAddress, new GrpcChannelOptions
                {
                    HttpHandler = new SocketsHttpHandler
                    {
                        EnableMultipleHttp2Connections = true,
                        PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan
                    }
                });
                _python = new SignalProcessorService.SignalProcessorServiceClient(_channel);
            }

            return true;
        }
        catch (Exception ex)
        {
            _pythonAvailable = false;
            _logger.LogWarning(ex, "Could not prepare Python client for {Address}", _pythonAddress);
            return false;
        }
    }

    private async Task<bool> IsPythonPortReachableAsync(CancellationToken ct)
    {
        try
        {
            var uri = new Uri(_pythonAddress);
            var port = uri.Port > 0 ? uri.Port : 5051;
            using var tcp = new System.Net.Sockets.TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(350);
            await tcp.ConnectAsync(uri.Host, port, timeoutCts.Token);
            return tcp.Connected;
        }
        catch
        {
            return false;
        }
    }

    private async Task PersistAsync(ScanBatch batch, EnvironmentState state, bool fromPython, CancellationToken ct)
    {
        try
        {
            long ts = batch.Timestamp.ToUnixTimeMilliseconds();
            var features = state.Signals.Select(s => new WiFiFeatureRecord
            {
                BatchId = batch.BatchId.ToString(),
                Bssid = s.Bssid,
                Ssid = s.Ssid,
                TimestampMs = ts,
                RawRssi = s.RawRssi,
                SmoothedRssi = s.SmoothedRssi,
                Variance = s.Variance,
                StdDev = s.StdDev,
                ChangeRate = s.ChangeRate,
                Entropy = s.Entropy,
                CrossCorrelation = s.CrossCorrelation,
                DominantFrequency = s.DominantFrequency,
                SpectralEnergy = s.SpectralEnergy,
                ZScore = s.ZScore,
                IsAnomaly = s.IsAnomaly,
                MotionConfidence = s.MotionConfidence,
                IsFresh = s.IsFresh,
                EffectiveSampleRateHz = s.EffectiveSampleRateHz,
                FrequencyAvailable = s.FrequencyAvailable,
                BaselineRssi = s.BaselineRssi,
                DisturbanceLabel = s.DisturbanceLabel,
                AttenuationScore = s.AttenuationScore
            }).ToList();

            if (features.Count > 0)
                await _store.StoreFeaturesAsync(features, ct);

            if (state.ActiveEvents.Count > 0)
                await _store.StoreMotionEventsAsync(batch.BatchId.ToString(), ts, state.ActiveEvents, ct);

            if (state.Zones.Count > 0)
                await _store.StoreZoneStatesAsync(batch.BatchId.ToString(), ts, state.Zones, ct);

            if (state.Disturbances.Count > 0)
                await _store.StoreDisturbancesAsync(batch.BatchId.ToString(), ts, state.Disturbances, ct);

            await _store.StoreEnvironmentBatchAsync(new EnvironmentBatchRecord
            {
                BatchId = batch.BatchId.ToString(),
                TimestampMs = ts,
                MotionConfidence = state.MotionConfidence,
                OccupancyConfidence = state.OccupancyConfidence,
                Classification = (int)state.Classification,
                StabilityIndex = state.StabilityIndex,
                LstmMotionConfidence = state.LstmMotionConfidence,
                CnnActivityScore = state.CnnActivityScore,
                ActiveApCount = state.ActiveApCount > 0 ? state.ActiveApCount : state.Signals.Count,
                Source = fromPython ? "Python" : "Fallback",
                EffectiveSampleRateHz = state.EffectiveSampleRateHz,
                FreshApCount = state.FreshApCount,
                DuplicateApCount = state.DuplicateApCount,
                FrequencyAvailable = state.FrequencyAnalysisAvailable,
                ModelHealth = state.ModelHealth,
                ModelVersion = state.ModelVersion,
                MotionActive = state.MotionActive,
                LocationStatus = state.LocationStatus
            }, ct);

            _logger.LogDebug(
                "Persisted batch {BatchId}: Features={FeatureCount}, Events={EventCount}, Zones={ZoneCount}, Source={Source}",
                batch.BatchId, features.Count, state.ActiveEvents.Count, state.Zones.Count,
                fromPython ? "Python" : "Fallback");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist processing results for batch {BatchId}", batch.BatchId);
        }
    }

    private void MergeEvents(EnvironmentState state)
    {
        lock (_eventsLock)
        {
            foreach (var evt in state.ActiveEvents)
                _recentEvents.Add(evt);
            while (_recentEvents.Count > 200)
                _recentEvents.RemoveAt(0);
        }
    }

    private static MeasurementBatch ToMeasurementBatch(ScanBatch batch)
    {
        var msg = new MeasurementBatch
        {
            BatchId = batch.BatchId.ToString(),
            Timestamp = Timestamp.FromDateTimeOffset(batch.Timestamp),
            ScanDurationMs = batch.ScanDurationMs
        };
        foreach (var m in batch.Measurements)
        {
            msg.Measurements.Add(new SignalMeasurementMsg
            {
                Bssid = m.Bssid,
                Ssid = m.Ssid,
                RssiDbm = m.RssiDbm,
                SignalQuality = m.SignalQuality,
                Channel = m.Channel,
                FrequencyKhz = m.FrequencyKHz,
                Timestamp = Timestamp.FromDateTimeOffset(m.Timestamp),
                IsDuplicate = m.IsDuplicate,
                ScanSequence = m.ScanSequence,
                SampleAgeMs = m.SampleAgeMs
            });
        }
        return msg;
    }

    private static EnvironmentState CloneWithFreshness(EnvironmentState prev, ScanBatch batch) => new()
    {
        Timestamp = batch.Timestamp,
        MotionConfidence = prev.MotionConfidence,
        OccupancyConfidence = prev.OccupancyConfidence,
        Classification = prev.Classification,
        ActiveApCount = prev.ActiveApCount,
        StabilityIndex = prev.StabilityIndex,
        LstmMotionConfidence = prev.LstmMotionConfidence,
        CnnActivityScore = prev.CnnActivityScore,
        EffectiveSampleRateHz = batch.EffectiveSampleRateHz > 0 ? batch.EffectiveSampleRateHz : prev.EffectiveSampleRateHz,
        FreshApCount = batch.FreshCount,
        DuplicateApCount = batch.DuplicateCount,
        FrequencyAnalysisAvailable = prev.FrequencyAnalysisAvailable,
        ModelHealth = prev.ModelHealth,
        ModelVersion = prev.ModelVersion,
        MotionActive = prev.MotionActive,
        LocationStatus = prev.LocationStatus,
        Source = prev.Source,
        Signals = prev.Signals,
        ActiveEvents = new List<MotionEvent>(),
        Zones = prev.Zones,
        Disturbances = prev.Disturbances
    };

    private static EnvironmentState MapFromPython(ProcessingResult r, ScanBatch batch)
    {
        var state = new EnvironmentState
        {
            Timestamp = r.Timestamp?.ToDateTimeOffset() ?? batch.Timestamp,
            MotionConfidence = r.MotionConfidence,
            OccupancyConfidence = r.OccupancyConfidence,
            Classification = (EnvironmentClassification)r.Classification,
            ActiveApCount = r.ActiveApCount,
            StabilityIndex = r.StabilityIndex,
            LstmMotionConfidence = r.LstmMotionConfidence,
            CnnActivityScore = r.CnnActivityScore,
            EffectiveSampleRateHz = r.EffectiveSampleRateHz > 0 ? r.EffectiveSampleRateHz : batch.EffectiveSampleRateHz,
            FreshApCount = r.FreshApCount > 0 ? r.FreshApCount : batch.FreshCount,
            DuplicateApCount = r.DuplicateApCount > 0 ? r.DuplicateApCount : batch.DuplicateCount,
            FrequencyAnalysisAvailable = r.FrequencyAnalysisAvailable,
            ModelHealth = r.ModelHealth ?? "",
            ModelVersion = r.ModelVersion ?? "",
            MotionActive = r.MotionActive,
            LocationStatus = string.IsNullOrWhiteSpace(r.LocationStatus) ? "LOCATION UNCERTAIN" : r.LocationStatus,
            Source = "Python"
        };

        foreach (var s in r.Signals)
        {
            state.Signals.Add(new ProcessedSignal
            {
                Bssid = s.Bssid,
                Ssid = s.Ssid,
                RawRssi = s.RawRssi,
                SmoothedRssi = s.SmoothedRssi,
                Variance = s.Variance,
                StdDev = s.StdDev,
                ChangeRate = s.ChangeRate,
                DominantFrequency = s.DominantFrequency,
                SpectralEnergy = s.SpectralEnergy,
                ZScore = s.ZScore,
                IsAnomaly = s.IsAnomaly,
                Entropy = s.Entropy,
                CrossCorrelation = s.CrossCorrelation,
                MotionConfidence = Math.Clamp(s.MotionConfidence, 0.0, 1.0),
                IsFresh = s.IsFresh,
                EffectiveSampleRateHz = s.EffectiveSampleRateHz,
                FrequencyAvailable = s.FrequencyAvailable,
                BaselineRssi = s.BaselineRssi,
                BaselineDelta = s.BaselineDelta,
                NoiseFloorVar = s.NoiseFloorVar,
                DisturbanceLabel = string.IsNullOrWhiteSpace(s.DisturbanceLabel) ? "STABLE" : s.DisturbanceLabel,
                AttenuationScore = s.AttenuationScore,
                FftMagnitudes = s.FftMagnitudes.ToArray(),
                FftFrequencies = s.FftFrequencies.ToArray(),
                Timestamp = state.Timestamp
            });
        }

        foreach (var e in r.Events)
        {
            state.ActiveEvents.Add(new MotionEvent
            {
                Id = Guid.NewGuid(),
                Timestamp = e.Timestamp?.ToDateTimeOffset() ?? state.Timestamp,
                EventType = MapEventType(e.EventType),
                Confidence = e.Confidence,
                Description = e.Description,
                AffectedApCount = e.AffectedApCount,
                AverageVariance = e.AverageVariance,
                PeakRssiChange = e.PeakRssiChange,
                DurationMs = e.DurationMs,
                AffectedBssids = e.AffectedBssids.ToList()
            });
        }

        foreach (var z in r.Zones)
        {
            state.Zones.Add(new SpatialZone
            {
                ZoneId = z.ZoneId,
                Name = z.Name,
                X = z.X,
                Y = z.Y,
                Radius = z.Radius,
                OccupancyConfidence = z.OccupancyConfidence,
                MotionConfidence = z.MotionConfidence,
                Color = z.Color,
                Uncertainty = z.Uncertainty,
                IsUncertain = z.IsUncertain,
                StatusLabel = string.IsNullOrWhiteSpace(z.StatusLabel) ? (z.IsUncertain ? "LOCATION UNCERTAIN" : "ACTIVE") : z.StatusLabel,
                Intensity = z.Intensity,
                SupportingApCount = z.SupportingApCount,
                LastActivity = state.Timestamp
            });
        }

        foreach (var d in r.Disturbances)
        {
            state.Disturbances.Add(new RfDisturbance
            {
                Id = d.Id,
                Bssid = d.Bssid,
                Label = string.IsNullOrWhiteSpace(d.Label) ? "INSUFFICIENT EVIDENCE" : d.Label,
                X = d.X,
                Y = d.Y,
                Score = d.Score,
                AttenuationDb = d.AttenuationDb,
                SupportingApCount = d.SupportingApCount,
                IsPersistent = d.IsPersistent,
                DurationMs = d.DurationMs,
                IsUncertain = d.IsUncertain
            });
        }

        return state;
    }

    private static MotionEventType MapEventType(MotionEventTypeMsg t) => t switch
    {
        MotionEventTypeMsg.SubtleMovement => MotionEventType.SubtleMovement,
        MotionEventTypeMsg.Movement => MotionEventType.Movement,
        MotionEventTypeMsg.RoomEntry => MotionEventType.RoomEntry,
        MotionEventTypeMsg.RoomExit => MotionEventType.RoomExit,
        MotionEventTypeMsg.EnvironmentalChange => MotionEventType.EnvironmentalChange,
        MotionEventTypeMsg.Occupancy => MotionEventType.Occupancy,
        MotionEventTypeMsg.Anomaly => MotionEventType.Anomaly,
        _ => MotionEventType.None
    };

    public void Dispose()
    {
        _channel?.Dispose();
        _processLock.Dispose();
    }
}
