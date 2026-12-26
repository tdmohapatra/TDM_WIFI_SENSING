using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using StarSensing.Core.Interfaces;
using StarSensing.Core.Models;
using StarSensing.Core.Protos;
using StarSensing.Dashboard.Models;
using StarSensing.Dashboard.Services;
using StarSensing.Dashboard.Services.NetworkIntel;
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

    [Fact]
    public void ActivitySequenceTracker_EnforcesFreshness_Jump_ApCount_Window_Cap_AndExpiry()
    {
        var tracker = new ActivitySequenceTracker(
            minActivityIncreasePct: 10.0,
            minIndependentAps: 2,
            minWindowSeconds: 5.0,
            maxWindowSeconds: 30.0,
            maxVisibleTransitions: 5,
            trailExpirationSeconds: 60.0);
        var t0 = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

        // Prime baseline for Zone A..G (no arcs emitted on initial observation).
        for (int i = 0; i < 7; i++)
            Assert.Null(tracker.RecordObservation($"zone_{(char)('a' + i)}", $"Zone {(char)('A' + i)}", 0.2 + i * 0.1, 0.5, 5.0, 2, true, false, t0));

        // Cached (non-fresh) spike must be ignored.
        Assert.Null(tracker.RecordObservation("zone_a", "Zone A", 0.2, 0.5, 30.0, 3, false, false, t0.AddSeconds(2)));
        // Small jump (< 10 pct pts) must be ignored.
        Assert.Null(tracker.RecordObservation("zone_a", "Zone A", 0.2, 0.5, 12.0, 3, true, false, t0.AddSeconds(2)));
        // Single-AP jump (< 2 APs) must be ignored (use zone_g so zone_b stays at 5%).
        Assert.Null(tracker.RecordObservation("zone_g", "Zone G", 0.8, 0.5, 30.0, 1, true, false, t0.AddSeconds(8)));

        // Valid peak on Zone A at t+4s, then Zone B too soon at t+7s (3s < 5s) => no arc yet.
        Assert.Null(tracker.RecordObservation("zone_a", "Zone A", 0.2, 0.5, 30.0, 2, true, false, t0.AddSeconds(4)));
        Assert.Null(tracker.RecordObservation("zone_b", "Zone B", 0.3, 0.5, 25.0, 2, true, false, t0.AddSeconds(7)));

        // Valid sequence: Zone C jumps at t+14s (7s after Zone B, 10s after Zone A) => matches most recent peak Zone B.
        var arc1 = tracker.RecordObservation("zone_c", "Zone C", 0.4, 0.5, 30.0, 2, true, false, t0.AddSeconds(14));
        Assert.NotNull(arc1);
        Assert.Equal("POSSIBLE RF ACTIVITY TRANSITION", arc1!.Label);
        Assert.Equal("zone_b", arc1.FromZoneId);
        Assert.Equal("zone_c", arc1.ToZoneId);

        // Exceed max visible cap (5) by chaining 5 more valid peaks spaced 7s apart.
        for (int i = 3; i <= 6; i++)
            tracker.RecordObservation($"zone_{(char)('a' + i)}", $"Zone {(char)('A' + i)}", 0.2 + i * 0.1, 0.5, 30.0, 2, true, false, t0.AddSeconds(14 + (i - 2) * 7));
        tracker.RecordObservation("zone_a", "Zone A", 0.2, 0.5, 50.0, 2, true, false, t0.AddSeconds(50));
        tracker.RecordObservation("zone_b", "Zone B", 0.3, 0.5, 55.0, 2, true, false, t0.AddSeconds(58));
        Assert.InRange(tracker.ActiveArcs.Count, 1, 5);

        // Expire everything past 60s.
        tracker.Prune(t0.AddSeconds(130));
        Assert.Empty(tracker.ActiveArcs);
    }

    [Fact]
    public async Task AttenuationSuggestionEngine_GatesThresholdDuration_ConfirmUndo_AndDismiss()
    {
        var engine = new AttenuationSuggestionEngine(minAttenuationDb: 4.5, minDurationSeconds: 20.0);
        var t0 = DateTimeOffset.UtcNow;
        var inputs = new[]
        {
            new RfDisturbanceMsg { Id = "weak", Bssid = "AA:01", AttenuationDb = 4.0, DurationMs = 30000, SupportingApCount = 2, Score = 0.7 },
            new RfDisturbanceMsg { Id = "short", Bssid = "AA:02", AttenuationDb = 6.0, DurationMs = 15000, SupportingApCount = 2, Score = 0.7 },
            new RfDisturbanceMsg { Id = "valid", Bssid = "AA:03", AttenuationDb = 5.5, DurationMs = 25000, SupportingApCount = 2, Score = 0.8, X = 0.6, Y = 0.6 }
        };

        // Cached batch ignored.
        Assert.Empty(engine.Evaluate(inputs, isFresh: false, viewportSpanMeters: 100.0, hasCalibratedBearing: true, nowUtc: t0));
        // Fresh batch keeps only the candidate meeting >=4.5 dB and >=20s.
        var results = engine.Evaluate(inputs, isFresh: true, viewportSpanMeters: 100.0, hasCalibratedBearing: true, nowUtc: t0);
        var sug = Assert.Single(results);
        Assert.Equal("POSSIBLE ATTENUATION REGION", sug.Label);
        Assert.Equal("valid", sug.SuggestionId);
        Assert.Contains("multi-AP", sug.EvidenceQuality);

        // Dismiss removes and suppresses re-emission.
        Assert.True(engine.Dismiss("valid"));
        Assert.Empty(engine.Evaluate(inputs, isFresh: true, viewportSpanMeters: 100.0, hasCalibratedBearing: true, nowUtc: t0.AddSeconds(5)));

        // Digital Twin confirm uses Undo/Redo and does not claim verified material/shape.
        var tempDir = Path.Combine(Path.GetTempPath(), $"ss_att_{Guid.NewGuid():N}");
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
            int before = vm.ActiveFloor.Objects.Count;

            var cand = new AttenuationSuggestion { SuggestionId = "s1", DisturbanceId = "d1", AttenuationDb = 5.2, DurationSeconds = 30, SupportingApCount = 2, WorldX = 1.0, WorldY = 1.0 };
            vm.ConfirmSuggestionAsSuspectedObstacleCommand.Execute(cand);
            Assert.Equal(before + 1, vm.ActiveFloor.Objects.Count);
            Assert.Contains("unconfirmed", vm.ActiveFloor.Objects[^1].MaterialHint, StringComparison.OrdinalIgnoreCase);
            Assert.True(vm.CanUndo);
            vm.UndoCommand.Execute(null);
            Assert.Equal(before, vm.ActiveFloor.Objects.Count);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CsiReadinessContracts_DefaultDisabled_AndRejectCrossModality()
    {
        ICsiIngestionService svc = new DisabledCsiIngestionService();
        Assert.False(svc.IsEnabled);
        Assert.False(svc.IsHardwareAvailable);
        var health = svc.GetHealth();
        Assert.Equal(0, health.FramesReceived);
        Assert.Contains("experimental target", health.RateNote, StringComparison.OrdinalIgnoreCase);

        var rssiObs = new RfObservationEnvelope
        {
            ObservationType = RfObservationType.WindowsRssi,
            SensorId = "win-wlan0",
            IsFresh = true
        };
        var csiObs = new RfObservationEnvelope
        {
            ObservationType = RfObservationType.Esp32S3Csi,
            SensorId = "esp32-s3-01",
            IsFresh = true,
            CsiFrame = new CsiFrame
            {
                DeviceId = "esp32-s3-01",
                Subcarriers = [new CsiSubcarrierSample(0, 3.0f, 4.0f)]
            }
        };

        Assert.Equal(5.0, csiObs.CsiFrame.Subcarriers[0].Amplitude, 4);
        RfContractGuard.EnsureRssiCompatible(rssiObs);
        RfContractGuard.EnsureCsiCompatible(csiObs);
        Assert.Throws<InvalidOperationException>(() => RfContractGuard.EnsureRssiCompatible(csiObs));
        Assert.Throws<InvalidOperationException>(() => RfContractGuard.EnsureCsiCompatible(rssiObs));
    }

    [Fact]
    public void SensingThresholdsConfig_MatchesAuthoritativeYaml_AndNeverSilentlyEnablesMlOrCsi()
    {
        var cfg = SensingThresholdsConfig.Load();
        Assert.NotNull(cfg.SourcePath);
        Assert.Empty(cfg.Diagnostics);
        Assert.False(cfg.MotionUseMlModels);
        Assert.False(cfg.SpatialUseMlZoneModel);
        Assert.False(cfg.CsiEnabled);
        Assert.Equal(26, cfg.MaxZones);
        Assert.Equal(2, cfg.MinApsPerZone);
        Assert.Equal(3, cfg.ZoneCountHysteresisBatches);
        Assert.Equal(10.0, cfg.MinActivityIncreasePct);
        Assert.Equal(2, cfg.MinIndependentAps);
        Assert.Equal(5.0, cfg.MinWindowSec);
        Assert.Equal(30.0, cfg.MaxWindowSec);
        Assert.Equal(5, cfg.MaxVisibleTransitions);
        Assert.Equal(60.0, cfg.TrailExpirationSec);
        Assert.Equal(4.5, cfg.MinAttenuationDb);
        Assert.Equal(20.0, cfg.MinDurationSec);

        var bad = SensingThresholdsConfig.ParseYaml("""
            motion:
              use_ml_models: "true"
            csi:
              enabled: 'true'
            spatial:
              max_zones: 10.0
              min_aps_per_zone: -2
            activity_sequence:
              min_window_sec: 40
              max_window_sec: 10
            """);
        Assert.False(bad.MotionUseMlModels);
        Assert.False(bad.CsiEnabled);
        Assert.Equal(10, bad.MaxZones);
        Assert.Equal(1, bad.MinApsPerZone);
        Assert.True(bad.MaxWindowSec > bad.MinWindowSec);
        Assert.True(bad.Diagnostics.Count >= 4);

        var missing = SensingThresholdsConfig.Load(Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}.yaml"));
        Assert.False(missing.MotionUseMlModels);
        Assert.False(missing.CsiEnabled);
        Assert.NotEmpty(missing.Diagnostics);
    }

    [Fact]
    public void LiveSensingViewModel_StructuredModelHealth_ParsesWithoutWrappingTokens()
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

        using var vm = new LiveSensingViewModel(filter, env, meas, bearings, compass, memory, data, range, timeline);
        // On initial offline state, structured health fields reflect offline/fallback safely.
        Assert.Equal("Offline", vm.ModelHealthLstm);
        Assert.Equal("Offline", vm.ModelHealthCnn);
        Assert.Equal("C# Fallback", vm.ModelHealthSpatial);
        Assert.Equal("C# Fallback", vm.ModelHealthMotionMl);
        Assert.Equal("NO DATA", vm.MotionConfidenceText);
        Assert.Empty(vm.ActivityTransitions);
    }

    [Fact]
    public async Task EnvironmentMapService_RoundTripPreservesConfirmedSuspectedObstacle()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ss_sus_{Guid.NewGuid():N}");
        try
        {
            var svc = new EnvironmentMapService(tempDir);
            var map = EnvironmentMapService.CreateStarterEnvironment("Persist Test");
            map.GetActiveFloor().Objects.Add(new EnvironmentObject
            {
                Kind = EnvironmentObjectKind.Obstacle,
                Name = "Suspected Obstacle (5.2 dB)",
                X = 1.5,
                Y = -1.0,
                WidthMeters = 1.8,
                DepthMeters = 1.8,
                MaterialHint = "Unknown (unconfirmed)",
                Notes = "SUSPECTED OBSTACLE — UNCONFIRMED RF SHADOW",
                AssociatedDisturbanceId = "dist-42",
                UserDefined = true
            });
            await svc.SaveAsync(map);

            var reloaded = await svc.LoadAsync(map.EnvironmentId);
            Assert.NotNull(reloaded);
            var obs = Assert.Single(reloaded!.GetActiveFloor().Objects, o => o.AssociatedDisturbanceId == "dist-42");
            Assert.True(obs.UserDefined);
            Assert.Contains("unconfirmed", obs.MaterialHint, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("UNCONFIRMED RF SHADOW", obs.Notes);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void NetworkIntel_HealthScore_And_Diagnostics_WorkAccurately()
    {
        Assert.Equal(0, NetworkProbeService.ComputeHealthScore(false, -60, 5, 20, 0, true));
        Assert.Equal(100, NetworkProbeService.ComputeHealthScore(true, -50, 3, 25, 0, true));
        int degraded = NetworkProbeService.ComputeHealthScore(true, -80, 30, 180, 50, false);
        Assert.InRange(degraded, 0, 40);

        var cfg = new NetworkIntelConfig { DnsTestHostname = "example.com", InternetPingTarget = "1.1.1.1" };
        var sample = new NetworkProbeSample
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            WifiConnected = true,
            Ssid = "OfficeWiFi",
            Channel = 6,
            RssiDbm = -58,
            SignalPct = 84,
            GatewayIp = "192.168.1.1",
            GatewayLatencyMs = 4.0,
            InternetLatencyMs = 180.0,
            DnsLatencyMs = 20.0,
            DnsOk = true,
            PacketLossPct = 0,
            HealthScore = 82,
            StatusSummary = "Fair"
        };
        var ch = new[] { new ChannelScore("2.4 GHz", 6, 4, 2, -55, 72.0, "CONGESTED", true, false), new ChannelScore("2.4 GHz", 11, 0, 0, -100, 0.0, "EXCELLENT", false, true) };
        var diag = new NetworkDiagnosticsService();
        var steps = diag.RunTroubleshooting(sample, ch, cfg);
        Assert.Equal(6, steps.Count);
        Assert.Equal("PASS", steps[0].Status);
        Assert.Equal("FAIL", steps[5].Status);

        string summary = diag.BuildHeuristicDiagnosticSummary([sample], [], ch);
        Assert.Contains("ISP / UPSTREAM", summary);
        Assert.Contains("NOT a Cloud LLM", summary);

        string md = diag.BuildMarkdownReport("Daily Test", TimeSpan.FromHours(24), [sample], [], [], [], []);
        Assert.Contains("Avg Health Score", md);
    }

    [Fact]
    public void NetworkIntel_ChannelAnalysis_RecommendsLeastCrowded()
    {
        var now = DateTimeOffset.UtcNow;
        var nets = new List<SelectableNetwork>();
        for (int i = 0; i < 4; i++)
            nets.Add(new SelectableNetwork($"AA:11:00:00:00:{i:X2}", $"Crowded-{i}") { Channel = 6, LatestRssi = -50, LastSeen = now });
        nets.Add(new SelectableNetwork("BB:22:00:00:00:01", "Light-1") { Channel = 1, LatestRssi = -80, LastSeen = now });

        var svc = new ChannelAnalysisService();
        var res = svc.Analyze(nets, currentChannel: 6);
        var rec24 = Assert.Single(res, c => c.Band == "2.4 GHz" && c.IsRecommended);
        Assert.Equal(11, rec24.Channel);
        var cur = Assert.Single(res, c => c.IsCurrent);
        Assert.Equal(6, cur.Channel);
        Assert.True(cur.InterferenceScore > rec24.InterferenceScore);
    }

    [Fact]
    public void NetworkIntel_AlertService_Lifecycle_And_Cooldown()
    {
        var cfg = new NetworkIntelConfig();
        var svc = new NetworkAlertService();
        var t0 = DateTimeOffset.UtcNow;
        var bad = new NetworkProbeSample { TimestampUtc = t0, WifiConnected = true, GatewayIp = "192.168.1.1", GatewayLatencyMs = 80, InternetLatencyMs = 200, DnsOk = false, PacketLossPct = 50, RssiDbm = -82 };

        var r1 = svc.EvaluateSample(bad, cfg);
        Assert.True(r1.Count >= 4);
        Assert.Equal(r1.Count, svc.ActiveAlerts.Count);

        // Immediate repeat does not duplicate active alerts.
        Assert.Empty(svc.EvaluateSample(bad with { TimestampUtc = t0.AddSeconds(5) }, cfg));

        var first = svc.ActiveAlerts[0];
        svc.Acknowledge(first.AlertId);
        Assert.True(svc.History.First(a => a.AlertId == first.AlertId).Acknowledged);
        svc.Dismiss(first.AlertId);
        Assert.DoesNotContain(svc.ActiveAlerts, a => a.AlertId == first.AlertId);

        // Healthy sample resolves remaining active alerts.
        var ok = new NetworkProbeSample { TimestampUtc = t0.AddSeconds(20), WifiConnected = true, GatewayIp = "192.168.1.1", GatewayLatencyMs = 3, InternetLatencyMs = 20, DnsOk = true, PacketLossPct = 0, RssiDbm = -55 };
        svc.EvaluateSample(ok, cfg);
        Assert.Empty(svc.ActiveAlerts);
    }

    [Fact]
    public void NetworkIntel_Store_AtomicRoundTrip_And_ConfigClamping()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ss_ni_{Guid.NewGuid():N}");
        try
        {
            var store = new NetworkIntelStore(dir);
            store.SaveConfig(new NetworkIntelConfig { ProbeIntervalSeconds = 1, RetentionDays = 999, DeadZoneThresholdDbm = -10 });
            var cfg = store.LoadConfig();
            Assert.Equal(3, cfg.ProbeIntervalSeconds);
            Assert.Equal(90, cfg.RetentionDays);
            Assert.Equal(-45, cfg.DeadZoneThresholdDbm);

            var sample = new NetworkProbeSample { TimestampUtc = DateTimeOffset.UtcNow, WifiConnected = true, Ssid = "Lab", HealthScore = 95 };
            store.SaveSamples([sample]);
            Assert.Single(store.LoadSamples());

            string exportPath = Path.Combine(dir, "all.json");
            store.ExportAll(exportPath, cfg, [sample], [], [], []);
            Assert.True(File.Exists(exportPath));
            Assert.True(store.GetTotalDiskBytes() > 0);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
