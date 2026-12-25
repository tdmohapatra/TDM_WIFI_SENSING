using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using StarSensing.Core.Models;
using StarSensing.Dashboard.Models;
using StarSensing.Dashboard.Services;
using StarSensing.Engine.Services;
using Xunit;

namespace StarSensing.Tests;

public sealed class SensingTests
{
    [Fact]
    public void FreshnessTracker_IdentifiesCachedDuplicates_AndComputesRealRate()
    {
        var tracker = new FreshnessTracker();
        var t0 = DateTimeOffset.UtcNow;

        var (dup1, seq1, _) = tracker.Observe("AA:BB:CC:00:00:01", -60, 70, 6, 2437000, t0);
        Assert.False(dup1);
        Assert.Equal(0, seq1);

        // Same scan cycle + identical reading 50 ms later => duplicate cached sample.
        var (dup2, _, age2) = tracker.Observe("AA:BB:CC:00:00:01", -60, 70, 6, 2437000, t0.AddMilliseconds(50));
        Assert.True(dup2);
        Assert.True(age2 >= 50);

        // New OS scan cycle 2 s later => fresh sample, effective rate ~0.5 Hz.
        tracker.AdvanceScanSequence();
        var (dup3, seq3, _) = tracker.Observe("AA:BB:CC:00:00:01", -60, 70, 6, 2437000, t0.AddSeconds(2));
        Assert.False(dup3);
        Assert.Equal(1, seq3);
        Assert.InRange(tracker.EffectiveSampleRateHz, 0.45, 0.55);
    }

    [Fact]
    public async Task SignalAggregator_FansOutToMultipleSubscribers()
    {
        var agg = new SignalAggregator(NullLogger<SignalAggregator>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var received1 = new List<Guid>();
        var received2 = new List<Guid>();

        var t1 = Task.Run(async () =>
        {
            await foreach (var b in agg.SubscribeAsync(cts.Token))
            {
                received1.Add(b.BatchId);
                if (received1.Count == 2) break;
            }
        });
        var t2 = Task.Run(async () =>
        {
            await foreach (var b in agg.SubscribeAsync(cts.Token))
            {
                received2.Add(b.BatchId);
                if (received2.Count == 2) break;
            }
        });

        while (agg.SubscriberCount < 2)
            await Task.Delay(10);

        var b1 = new ScanBatch();
        var b2 = new ScanBatch();
        await agg.PublishBatchAsync(b1);
        await agg.PublishBatchAsync(b2);
        await Task.WhenAll(t1, t2);

        Assert.Equal(new[] { b1.BatchId, b2.BatchId }, received1);
        Assert.Equal(new[] { b1.BatchId, b2.BatchId }, received2);
    }

    [Fact]
    public void EnvironmentStateCache_EvictsFifoOrder()
    {
        var cache = new EnvironmentStateCache();
        var ids = Enumerable.Range(0, 205).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids)
            cache.Put(id, new EnvironmentState { MotionConfidence = 0.5 });

        Assert.Null(cache.Get(ids[0]));
        Assert.Null(cache.Get(ids[4]));
        Assert.NotNull(cache.Get(ids[5]));
        Assert.NotNull(cache.Get(ids[^1]));
    }

    [Fact]
    public async Task MotionDetectorService_IgnoresDuplicates_AndUsesHysteresis()
    {
        var config = new ConfigurationBuilder().Build();
        var detector = new MotionDetectorService(NullLogger<MotionDetectorService>.Instance, config);
        var t0 = DateTimeOffset.UtcNow;

        // Prime 4 fresh varying batches across 3 APs.
        int[][] series =
        [
            [-55, -55, -55],
            [-64, -63, -65],
            [-54, -56, -53],
            [-66, -64, -67],
            [-53, -55, -54],
            [-67, -65, -66],
            [-54, -56, -53]
        ];

        EnvironmentState? last = null;
        for (int i = 0; i < series.Length; i++)
        {
            var batch = new ScanBatch { Timestamp = t0.AddSeconds(i * 2) };
            for (int ap = 0; ap < 3; ap++)
            {
                batch.Measurements.Add(new SignalMeasurement
                {
                    Bssid = $"AA:00:00:00:00:0{ap}",
                    Ssid = $"AP{ap}",
                    RssiDbm = series[i][ap],
                    Timestamp = batch.Timestamp,
                    IsDuplicate = false
                });
            }
            last = await detector.AnalyzeAsync(batch);
        }

        Assert.NotNull(last);
        Assert.True(last.MotionConfidence > 0.45);
        Assert.True(detector.IsMotionActive);

        // Sending duplicate-only batch must NOT change state or generate spurious events.
        var dupBatch = new ScanBatch { Timestamp = t0.AddSeconds(20) };
        dupBatch.Measurements.Add(new SignalMeasurement
        {
            Bssid = "AA:00:00:00:00:00",
            RssiDbm = -54,
            Timestamp = dupBatch.Timestamp,
            IsDuplicate = true
        });
        var dupState = await detector.AnalyzeAsync(dupBatch);
        Assert.Equal(0, dupState.FreshApCount);
        Assert.Empty(dupState.ActiveEvents);
    }

    [Fact]
    public void BearingStoreService_FollowsCompassConvention()
    {
        var (eastN, northN) = BearingStoreService.PolarToMeters(0.0, 10.0);
        Assert.Equal(0.0, eastN, 3);
        Assert.Equal(10.0, northN, 3);

        var (eastE, northE) = BearingStoreService.PolarToMeters(90.0, 10.0);
        Assert.Equal(10.0, eastE, 3);
        Assert.Equal(0.0, northE, 3);
    }

    [Fact]
    public async Task SpatialMemoryStore_LoadsLegacyJson_AndLabelsPersistentAttenuation()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"ss_mem_{Guid.NewGuid():N}.json");
        try
        {
            var legacyMotion = new double[SpatialMemoryStore.GridSize * SpatialMemoryStore.GridSize];
            var legacyObstacle = new double[SpatialMemoryStore.GridSize * SpatialMemoryStore.GridSize];
            int idx = 64 * SpatialMemoryStore.GridSize + 64;
            legacyObstacle[idx] = 0.85;

            var legacyJson = JsonSerializer.Serialize(new
            {
                Motion = legacyMotion,
                Obstacle = legacyObstacle,
                SavedAt = DateTimeOffset.UtcNow
            });
            await File.WriteAllTextAsync(tempFile, legacyJson);

            var store = new SpatialMemoryStore();
            await store.LoadAsync(tempFile);
            var spots = store.ExtractHotspots(50.0);

            Assert.Contains(spots, s => s.Kind == SpatialHotspotKind.Obstacle &&
                (s.Label == "RF DISTURBANCE" || s.Label == "POSSIBLE OBSTACLE CHANGE" || s.Label == "PERSISTENT ATTENUATION"));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}
