using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using StarSensing.Core.Models;
using StarSensing.Dashboard.Models;
using StarSensing.Dashboard.Services;
using StarSensing.Dashboard.ViewModels;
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

    [Fact]
    public void LiveSensingViewModel_HonestDefaults_CapsTop20Online_AndSwitchesModes()
    {
        var bearings = new BearingStoreService();
        var filter = new NetworkFilterManager(bearings);
        var env = new EnvironmentStreamService(filter);
        var meas = new MeasurementStreamService(filter);
        var compass = new CompassService();
        var memory = new SpatialMemoryStore();
        var data = new SensingDataService();
        var range = new TimeRangeService();
        var timeline = new HistoricalTimelineService(data, range);

        // Seed 28 online APs (strongest -32 dBm down to -86 dBm) and 4 offline APs.
        for (int i = 0; i < 28; i++)
            filter.UpdateNetwork($"AA:BB:CC:00:00:{i:X2}", $"AP-{i}", -32 - i * 2, 6, "2.4 GHz", 70, 2437000, isFresh: true);
        for (int i = 0; i < 4; i++)
        {
            filter.UpdateNetwork($"FF:EE:DD:00:00:{i:X2}", $"OLD-{i}", -25, 1, "2.4 GHz", 90, 2412000, isFresh: true);
            var oldNet = filter.GetNetwork($"FF:EE:DD:00:00:{i:X2}")!;
            oldNet.LastSeen = DateTimeOffset.UtcNow.AddSeconds(-60);
        }

        using var vm = new LiveSensingViewModel(filter, env, meas, bearings, compass, memory, data, range, timeline);

        Assert.Equal("NO DATA", vm.MotionConfidenceText);
        Assert.Equal("NO DATA", vm.DataAgeText);
        Assert.Equal("N/A", vm.EffectiveRateText);
        Assert.Equal("N/A", vm.LstmScoreText);
        Assert.Equal("LOCATION UNCERTAIN", vm.LocationStatus);
        Assert.False(timeline.HasFrames);

        Assert.Equal(20, vm.VisibleAps.Count);
        Assert.DoesNotContain(vm.VisibleAps, a => a.Ssid.StartsWith("OLD-"));
        Assert.Equal(-32, vm.VisibleAps[0].RssiDbm);

        vm.SetModeCommand.Execute("RfStrength");
        Assert.True(vm.IsModeRfStrength);
        vm.SetModeCommand.Execute("Disturbances");
        Assert.True(vm.IsModeDisturbances);
        vm.SetModeCommand.Execute("Zones");
        Assert.True(vm.IsModeZones);
        vm.SetModeCommand.Execute("Motion");
        Assert.True(vm.IsModeMotion);
        vm.SetModeCommand.Execute("Combined");
        Assert.True(vm.IsModeCombined);

        vm.SelectAp("AA:BB:CC:00:00:00");
        Assert.True(vm.HasSelection);
        Assert.Contains("AP-0", vm.SelectionTitle);
        vm.ClearSelectionCommand.Execute(null);
        Assert.False(vm.HasSelection);
    }

    [Fact]
    public void DashboardConfig_ReadsEnvironmentOverrides()
    {
        var prevCs = Environment.GetEnvironmentVariable("SQL_CONNECTION_STRING");
        var prevUrl = Environment.GetEnvironmentVariable("DASHBOARD_GRPC_URL");
        try
        {
            Environment.SetEnvironmentVariable("SQL_CONNECTION_STRING", @"Server=localhost\SQLEXPRESS;Database=StarSensing;");
            Environment.SetEnvironmentVariable("DASHBOARD_GRPC_URL", "http://10.0.0.5:5050");

            Assert.Equal(@"Server=localhost\SQLEXPRESS;Database=StarSensing;", DashboardConfig.ConnectionString);
            Assert.Equal("http://10.0.0.5:5050", DashboardConfig.EngineGrpcUrl);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SQL_CONNECTION_STRING", prevCs);
            Environment.SetEnvironmentVariable("DASHBOARD_GRPC_URL", prevUrl);
        }
    }

    [Fact]
    public async Task EnvironmentMapService_AtomicSaveLoadDuplicateImport_AndValidation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ss_env_{Guid.NewGuid():N}");
        var exportFile = Path.Combine(tempDir, "exported.json");
        try
        {
            var svc = new EnvironmentMapService(tempDir);
            var map = EnvironmentMapService.CreateStarterEnvironment("Office Lab", 14.0, 10.0);
            map.GetActiveFloor().Walls.Add(new EnvironmentWall { Name = "Partition", X1 = -2, Y1 = 0, X2 = 2, Y2 = 0, ThicknessMeters = 9.0 }); // clamped to 2.0
            await svc.SaveAsync(map);

            var loaded = await svc.LoadAsync(map.EnvironmentId);
            Assert.NotNull(loaded);
            Assert.Equal("Office Lab", loaded.Name);
            Assert.True(loaded.GetActiveFloor().Walls.All(w => w.UserDefined && w.ThicknessMeters <= 2.0));

            var copy = await svc.DuplicateAsync(loaded, "Office Lab Copy");
            Assert.NotEqual(loaded.EnvironmentId, copy.EnvironmentId);

            await svc.ExportAsync(loaded, exportFile);
            var imported = await svc.ImportAsync(exportFile);
            Assert.NotEqual(loaded.EnvironmentId, imported.EnvironmentId);
            Assert.True(svc.ListEnvironments().Count >= 3);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task EnvironmentDigitalTwinViewModel_UndoRedo_AndHonestDefaults()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ss_dt_{Guid.NewGuid():N}");
        try
        {
            var bearings = new BearingStoreService();
            var filter = new NetworkFilterManager(bearings);
            var env = new EnvironmentStreamService(filter);
            var meas = new MeasurementStreamService(filter);
            var compass = new CompassService();
            var memory = new SpatialMemoryStore();
            var data = new SensingDataService();
            var range = new TimeRangeService();
            var timeline = new HistoricalTimelineService(data, range);

            using var vm = new EnvironmentDigitalTwinViewModel(filter, env, meas, bearings, compass, memory, data, range, timeline, new EnvironmentMapService(tempDir));
            await vm.InitializeAsync();
            int initWalls = vm.ActiveFloor.Walls.Count;
            int initObjs = vm.ActiveFloor.Objects.Count;

            Assert.Equal("LOCATION UNCERTAIN", vm.LocationStatus);
            Assert.Equal("INSUFFICIENT EVIDENCE", vm.DisturbanceLabel);

            vm.AddWall(0, 0, 4, 0);
            Assert.Equal(initWalls + 1, vm.ActiveFloor.Walls.Count);
            Assert.True(vm.CanUndo);

            vm.AddObject(EnvironmentObjectKind.Furniture, 1, 1);
            Assert.Equal(initObjs + 1, vm.ActiveFloor.Objects.Count);

            vm.UndoCommand.Execute(null);
            Assert.Equal(initObjs, vm.ActiveFloor.Objects.Count);
            Assert.True(vm.CanRedo);

            vm.RedoCommand.Execute(null);
            Assert.Equal(initObjs + 1, vm.ActiveFloor.Objects.Count);

            vm.SelectObject(vm.ActiveFloor.Objects[^1]);
            vm.DeleteSelectedCommand.Execute(null);
            Assert.Equal(initObjs, vm.ActiveFloor.Objects.Count);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void MathAndBounds_EdgeCasesRemainNumericallyStable()
    {
        // Path-loss distance monotonicity & extreme RSSI values
        var strong = new SelectableNetwork("AA:00:00:00:00:01", "Strong") { LatestRssi = -30 };
        var weak = new SelectableNetwork("AA:00:00:00:00:02", "Weak") { LatestRssi = -90 };
        Assert.True(double.IsFinite(strong.DistanceMeters) && strong.DistanceMeters > 0);
        Assert.True(double.IsFinite(weak.DistanceMeters) && weak.DistanceMeters > strong.DistanceMeters);

        // Deterministic bearing stays in [0, 360)
        double b1 = SelectableNetwork.EstimateBearingFromBssid("aa:bb:cc:11:22:33");
        double b2 = SelectableNetwork.EstimateBearingFromBssid("AA:BB:CC:11:22:33");
        Assert.Equal(b1, b2);
        Assert.InRange(b1, 0.0, 359.999);

        // Coordinate normalization stays clamped for extreme inputs & 0° North
        var (nxN, nyN) = BearingStoreService.MetersPolarToNormalized(0.0, 10.0, 50.0);
        Assert.Equal(0.5, nxN, 4);
        Assert.True(nyN > 0.5 && nyN <= 1.0);
        var (nxExt, nyExt) = BearingStoreService.MetersPolarToNormalized(90.0, 9999.0, 50.0);
        Assert.InRange(nxExt, 0.0, 1.0);
        Assert.InRange(nyExt, 0.0, 1.0);
    }
}
