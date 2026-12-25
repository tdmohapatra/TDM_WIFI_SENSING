using Microsoft.Data.SqlClient;
using StarSensing.Core.Protos;

namespace StarSensing.Dashboard.Services;

public sealed class StoredMotionEvent
{
    public Guid EventId { get; init; }
    public DateTimeOffset Timestamp { get; init; }
    public int EventType { get; init; }
    public double Confidence { get; init; }
    public string Description { get; init; } = "";
    public int AffectedApCount { get; init; }
    public double AverageVariance { get; init; }
}

public sealed class StoredZone
{
    public string ZoneId { get; init; } = "";
    public string Name { get; init; } = "";
    public double X { get; init; }
    public double Y { get; init; }
    public double Radius { get; init; }
    public double OccupancyConfidence { get; init; }
    public double MotionConfidence { get; init; }
    public string Color { get; init; } = "#00f5d4";
    public DateTimeOffset Timestamp { get; init; }
    public double Uncertainty { get; init; } = 1.0;
    public bool IsUncertain { get; init; } = true;
    public string StatusLabel { get; init; } = "LOCATION UNCERTAIN";
    public double Intensity { get; init; }
    public int SupportingApCount { get; init; }
}

public sealed class StoredDisturbance
{
    public string DisturbanceId { get; init; } = "";
    public string Bssid { get; init; } = "";
    public string Label { get; init; } = "INSUFFICIENT EVIDENCE";
    public double X { get; init; }
    public double Y { get; init; }
    public double Score { get; init; }
    public double AttenuationDb { get; init; }
    public int SupportingApCount { get; init; }
    public bool IsPersistent { get; init; }
    public long DurationMs { get; init; }
    public bool IsUncertain { get; init; } = true;
    public DateTimeOffset Timestamp { get; init; }
}

public sealed class SpatialApFeature
{
    public string Bssid { get; init; } = "";
    public double Variance { get; init; }
    public double Entropy { get; init; }
    public double MotionConfidence { get; init; }
}

public sealed class ReplayFrame
{
    public string BatchId { get; init; } = "";
    public DateTimeOffset Timestamp { get; init; }
    public double MotionConfidence { get; init; }
    public double AvgVariance { get; init; }
    public double AvgEntropy { get; init; }
    public int ActiveApCount { get; init; }
    public string Classification { get; init; } = "STATIC";
    public double LstmMotionConfidence { get; init; }
    public double CnnActivityScore { get; init; }
    public double StabilityIndex { get; init; }
    public double OccupancyConfidence { get; init; }
    public double EffectiveSampleRateHz { get; init; }
    public int FreshApCount { get; init; }
    public int DuplicateApCount { get; init; }
    public string ModelHealth { get; init; } = "";
    public string ModelVersion { get; init; } = "";
    public string LocationStatus { get; init; } = "LOCATION UNCERTAIN";
    public string Source { get; init; } = "Fallback";
    public IReadOnlyList<StoredZone> Zones { get; init; } = Array.Empty<StoredZone>();
    public IReadOnlyList<StoredDisturbance> Disturbances { get; init; } = Array.Empty<StoredDisturbance>();
    public IReadOnlyList<SpatialApFeature> ApFeatures { get; init; } = Array.Empty<SpatialApFeature>();
}

/// <summary>
/// Reads persisted ML data from SQL Server (WiFi_Features, Motion_Events, Zone_State,
/// Environment_Batches, Rf_Disturbances). Backward compatible with older table schemas.
/// </summary>
public sealed class SensingDataService
{
    private const string ConnectionString =
        "Server=localhost;Database=StarSensing;Trusted_Connection=True;TrustServerCertificate=True;Encrypt=False;";

    private static bool TryGetOrdinal(SqlDataReader r, string name, out int ordinal)
    {
        for (int i = 0; i < r.FieldCount; i++)
        {
            if (string.Equals(r.GetName(i), name, StringComparison.OrdinalIgnoreCase))
            {
                ordinal = i;
                return true;
            }
        }
        ordinal = -1;
        return false;
    }

    public async Task<IReadOnlyList<StoredMotionEvent>> GetRecentMotionEventsAsync(int limit = 50)
    {
        var list = new List<StoredMotionEvent>();
        try
        {
            await using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                SELECT TOP ({limit}) EventId, TimestampMs, EventType, Confidence, Description,
                       AffectedApCount, AverageVariance
                FROM dbo.Motion_Events ORDER BY TimestampMs DESC;";
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                list.Add(new StoredMotionEvent
                {
                    EventId = r.GetGuid(0),
                    Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)),
                    EventType = r.GetInt32(2),
                    Confidence = r.GetDouble(3),
                    Description = r.GetString(4),
                    AffectedApCount = r.GetInt32(5),
                    AverageVariance = r.GetDouble(6)
                });
            }
        }
        catch { }
        return list;
    }

    public async Task<IReadOnlyList<StoredZone>> GetLatestZonesAsync(int limit = 20)
    {
        var list = new List<StoredZone>();
        try
        {
            await using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                WITH Latest AS (SELECT MAX(TimestampMs) AS Ts FROM dbo.Zone_State)
                SELECT TOP ({limit}) * FROM dbo.Zone_State
                WHERE TimestampMs = (SELECT Ts FROM Latest)
                ORDER BY ZoneId;";
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                list.Add(ReadZone(r));
        }
        catch { }
        return list;
    }

    public Task<IReadOnlyList<ReplayFrame>> GetReplayTimelineAsync(int minutesBack = 30, int maxFrames = 500)
    {
        long fromMs = DateTimeOffset.UtcNow.AddMinutes(-minutesBack).ToUnixTimeMilliseconds();
        long toMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return GetReplayTimelineAsync(fromMs, toMs, maxFrames);
    }

    public async Task<IReadOnlyList<ReplayFrame>> GetReplayTimelineAsync(long fromMs, long toMs, int maxFrames = 500)
    {
        var frames = new List<ReplayFrame>();
        try
        {
            await using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();

            var batchMeta = new Dictionary<string, (long Ts, double Motion, double Occ, int Class, double Stab, double Lstm, double Cnn, int ApCount, string Source, double EffRate, int Fresh, int Dup, string Health, string Version, string LocStatus)>(StringComparer.OrdinalIgnoreCase);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $@"
                    SELECT TOP ({maxFrames}) * FROM dbo.Environment_Batches
                    WHERE TimestampMs >= @from AND TimestampMs <= @to
                    ORDER BY TimestampMs ASC;";
                cmd.Parameters.AddWithValue("@from", fromMs);
                cmd.Parameters.AddWithValue("@to", toMs);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    string batchId = r.GetString(r.GetOrdinal("BatchId"));
                    double effRate = TryGetOrdinal(r, "EffectiveSampleRateHz", out var oRate) && !r.IsDBNull(oRate) ? r.GetDouble(oRate) : 0;
                    int fresh = TryGetOrdinal(r, "FreshApCount", out var oFresh) && !r.IsDBNull(oFresh) ? r.GetInt32(oFresh) : 0;
                    int dup = TryGetOrdinal(r, "DuplicateApCount", out var oDup) && !r.IsDBNull(oDup) ? r.GetInt32(oDup) : 0;
                    string health = TryGetOrdinal(r, "ModelHealth", out var oH) && !r.IsDBNull(oH) ? r.GetString(oH) : "";
                    string version = TryGetOrdinal(r, "ModelVersion", out var oV) && !r.IsDBNull(oV) ? r.GetString(oV) : "";
                    string locStatus = TryGetOrdinal(r, "LocationStatus", out var oLs) && !r.IsDBNull(oLs) ? r.GetString(oLs) : "LOCATION UNCERTAIN";
                    string source = TryGetOrdinal(r, "Source", out var oSrc) && !r.IsDBNull(oSrc) ? r.GetString(oSrc) : "Fallback";

                    batchMeta[batchId] = (
                        r.GetInt64(r.GetOrdinal("TimestampMs")),
                        r.GetDouble(r.GetOrdinal("MotionConfidence")),
                        r.GetDouble(r.GetOrdinal("OccupancyConfidence")),
                        r.GetInt32(r.GetOrdinal("Classification")),
                        r.GetDouble(r.GetOrdinal("StabilityIndex")),
                        r.GetDouble(r.GetOrdinal("LstmMotionConfidence")),
                        r.GetDouble(r.GetOrdinal("CnnActivityScore")),
                        r.GetInt32(r.GetOrdinal("ActiveApCount")),
                        source, effRate, fresh, dup, health, version, locStatus);
                }
            }

            var apByBatch = new Dictionary<string, List<SpatialApFeature>>(StringComparer.OrdinalIgnoreCase);
            var batchStats = new Dictionary<string, (long Ts, double AvgVar, double MaxMotion, double AvgEnt, int Count)>(StringComparer.OrdinalIgnoreCase);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT BatchId, TimestampMs, Bssid, Variance, MotionConfidence, Entropy
                    FROM dbo.WiFi_Features
                    WHERE TimestampMs >= @from AND TimestampMs <= @to
                    ORDER BY TimestampMs ASC;";
                cmd.Parameters.AddWithValue("@from", fromMs);
                cmd.Parameters.AddWithValue("@to", toMs);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    string batch = r.GetString(0);
                    long ts = r.GetInt64(1);
                    string bssid = r.GetString(2);
                    double variance = r.GetDouble(3);
                    double motion = r.GetDouble(4);
                    double ent = r.GetDouble(5);

                    if (!apByBatch.TryGetValue(batch, out var apList))
                    {
                        apList = new List<SpatialApFeature>();
                        apByBatch[batch] = apList;
                    }
                    apList.Add(new SpatialApFeature
                    {
                        Bssid = bssid,
                        Variance = variance,
                        Entropy = ent,
                        MotionConfidence = motion
                    });

                    if (!batchStats.TryGetValue(batch, out var agg))
                        batchStats[batch] = (ts, variance, motion, ent, 1);
                    else
                    {
                        int n = agg.Count + 1;
                        batchStats[batch] = (
                            Math.Min(agg.Ts, ts),
                            (agg.AvgVar * agg.Count + variance) / n,
                            Math.Max(agg.MaxMotion, motion),
                            (agg.AvgEnt * agg.Count + ent) / n,
                            n);
                    }
                }
            }

            var zonesByBatch = new Dictionary<string, List<StoredZone>>(StringComparer.OrdinalIgnoreCase);
            var zoneSnapshots = new List<StoredZone>();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT * FROM dbo.Zone_State
                    WHERE TimestampMs >= @from AND TimestampMs <= @to
                    ORDER BY TimestampMs ASC;";
                cmd.Parameters.AddWithValue("@from", fromMs);
                cmd.Parameters.AddWithValue("@to", toMs);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    string? batchId = TryGetOrdinal(r, "BatchId", out var oBid) && !r.IsDBNull(oBid)
                        ? r.GetString(oBid)
                        : null;
                    var zone = ReadZone(r);
                    zoneSnapshots.Add(zone);
                    if (!string.IsNullOrEmpty(batchId))
                    {
                        if (!zonesByBatch.TryGetValue(batchId, out var zlist))
                        {
                            zlist = new List<StoredZone>();
                            zonesByBatch[batchId] = zlist;
                        }
                        zlist.Add(zone);
                    }
                }
            }

            var distByBatch = new Dictionary<string, List<StoredDisturbance>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    IF OBJECT_ID(N'dbo.Rf_Disturbances', N'U') IS NOT NULL
                        SELECT BatchId, TimestampMs, DisturbanceId, Bssid, Label, X, Y, Score,
                               AttenuationDb, SupportingApCount, IsPersistent, DurationMs, IsUncertain
                        FROM dbo.Rf_Disturbances
                        WHERE TimestampMs >= @from AND TimestampMs <= @to
                        ORDER BY TimestampMs ASC;";
                cmd.Parameters.AddWithValue("@from", fromMs);
                cmd.Parameters.AddWithValue("@to", toMs);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    string bid = r.GetString(0);
                    if (!distByBatch.TryGetValue(bid, out var dlist))
                    {
                        dlist = new List<StoredDisturbance>();
                        distByBatch[bid] = dlist;
                    }
                    dlist.Add(new StoredDisturbance
                    {
                        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)),
                        DisturbanceId = r.GetString(2),
                        Bssid = r.GetString(3),
                        Label = r.GetString(4),
                        X = r.GetDouble(5),
                        Y = r.GetDouble(6),
                        Score = r.GetDouble(7),
                        AttenuationDb = r.GetDouble(8),
                        SupportingApCount = r.GetInt32(9),
                        IsPersistent = r.GetBoolean(10),
                        DurationMs = r.GetInt64(11),
                        IsUncertain = r.GetBoolean(12)
                    });
                }
            }
            catch { /* Table may not exist yet on older databases. */ }

            IEnumerable<string> batchIds = batchMeta.Count > 0
                ? batchMeta.Keys.OrderBy(k => batchMeta[k].Ts)
                : batchStats.Keys.OrderBy(k => batchStats[k].Ts);

            foreach (var batchId in batchIds.Take(maxFrames))
            {
                batchStats.TryGetValue(batchId, out var agg);
                var hasMeta = batchMeta.TryGetValue(batchId, out var meta);

                long ts = hasMeta && meta.Ts != 0 ? meta.Ts : agg.Ts;
                double motion = hasMeta
                    ? meta.Motion
                    : (agg.MaxMotion > 0 ? agg.MaxMotion : Math.Min(1.0, agg.AvgVar / 6.0));

                var zones = zonesByBatch.TryGetValue(batchId, out var zb)
                    ? zb
                    : zoneSnapshots.Where(z => Math.Abs(z.Timestamp.ToUnixTimeMilliseconds() - ts) < 2500).ToList();

                apByBatch.TryGetValue(batchId, out var apFeatures);
                distByBatch.TryGetValue(batchId, out var dists);

                frames.Add(new ReplayFrame
                {
                    BatchId = batchId,
                    Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(ts),
                    MotionConfidence = motion,
                    AvgVariance = agg.AvgVar,
                    AvgEntropy = agg.AvgEnt,
                    ActiveApCount = hasMeta && meta.ApCount > 0 ? meta.ApCount : agg.Count,
                    Classification = hasMeta ? ClassifyFromInt(meta.Class) : Classify(motion),
                    LstmMotionConfidence = hasMeta ? meta.Lstm : 0,
                    CnnActivityScore = hasMeta ? meta.Cnn : 0,
                    StabilityIndex = hasMeta ? meta.Stab : 0,
                    OccupancyConfidence = hasMeta ? meta.Occ : 0,
                    EffectiveSampleRateHz = hasMeta ? meta.EffRate : 0,
                    FreshApCount = hasMeta ? meta.Fresh : 0,
                    DuplicateApCount = hasMeta ? meta.Dup : 0,
                    ModelHealth = hasMeta ? meta.Health : "",
                    ModelVersion = hasMeta ? meta.Version : "",
                    LocationStatus = hasMeta ? meta.LocStatus : "LOCATION UNCERTAIN",
                    Source = hasMeta ? meta.Source : "Fallback",
                    Zones = zones,
                    Disturbances = (IReadOnlyList<StoredDisturbance>)(dists ?? new List<StoredDisturbance>()),
                    ApFeatures = (IReadOnlyList<SpatialApFeature>)(apFeatures ?? new List<SpatialApFeature>())
                });
            }
        }
        catch { }

        return frames;
    }

    public async Task<IReadOnlyList<(long TimestampMs, int Channel, double Rssi)>> GetChannelHistoryAsync(
        long fromMs, long toMs, int maxPoints = 5000)
    {
        var list = new List<(long, int, double)>();
        try
        {
            await using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                SELECT TOP ({maxPoints}) TimestampMs, Channel, RssiDbm
                FROM dbo.Measurements
                WHERE TimestampMs >= @from AND TimestampMs <= @to AND Channel BETWEEN 1 AND 14
                ORDER BY TimestampMs ASC;";
            cmd.Parameters.AddWithValue("@from", fromMs);
            cmd.Parameters.AddWithValue("@to", toMs);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                list.Add((r.GetInt64(0), r.GetInt32(1), r.GetDouble(2)));
        }
        catch { }
        return list;
    }

    private static string Classify(double motion) => ClassifyFromInt(ClassifyToInt(motion));

    private static int ClassifyToInt(double motion) => motion switch
    {
        >= 0.8 => 3,
        >= 0.5 => 2,
        >= 0.2 => 1,
        > 0.05 => 4,
        _ => 0
    };

    private static string ClassifyFromInt(int classification) => classification switch
    {
        3 => "HIGH ACTIVITY",
        2 => "MODERATE ACTIVITY",
        1 => "LOW ACTIVITY",
        4 => "TRANSITION",
        _ => "STATIC"
    };

    private static StoredZone ReadZone(SqlDataReader r) => new()
    {
        ZoneId = r.GetString(r.GetOrdinal("ZoneId")),
        Name = r.GetString(r.GetOrdinal("Name")),
        X = r.GetDouble(r.GetOrdinal("X")),
        Y = r.GetDouble(r.GetOrdinal("Y")),
        Radius = r.GetDouble(r.GetOrdinal("Radius")),
        OccupancyConfidence = r.GetDouble(r.GetOrdinal("OccupancyConfidence")),
        MotionConfidence = r.GetDouble(r.GetOrdinal("MotionConfidence")),
        Color = r.GetString(r.GetOrdinal("Color")),
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(r.GetOrdinal("TimestampMs"))),
        Uncertainty = TryGetOrdinal(r, "Uncertainty", out var oU) && !r.IsDBNull(oU) ? r.GetDouble(oU) : 1.0,
        IsUncertain = TryGetOrdinal(r, "IsUncertain", out var oIu) && !r.IsDBNull(oIu) ? r.GetBoolean(oIu) : false,
        StatusLabel = TryGetOrdinal(r, "StatusLabel", out var oSl) && !r.IsDBNull(oSl) ? r.GetString(oSl) : "ACTIVE",
        Intensity = TryGetOrdinal(r, "Intensity", out var oIn) && !r.IsDBNull(oIn) ? r.GetDouble(oIn) : 0,
        SupportingApCount = TryGetOrdinal(r, "SupportingApCount", out var oAp) && !r.IsDBNull(oAp) ? r.GetInt32(oAp) : 0
    };

    public static MotionEventMsg ToProto(StoredMotionEvent e) => new()
    {
        EventId = e.EventId.ToString(),
        Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(e.Timestamp),
        EventType = (MotionEventTypeMsg)Math.Clamp(e.EventType, 0, 7),
        Confidence = e.Confidence,
        Description = e.Description,
        AffectedApCount = e.AffectedApCount,
        AverageVariance = e.AverageVariance
    };

    public static SpatialZoneMsg ToProto(StoredZone z) => new()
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
        StatusLabel = z.StatusLabel,
        Intensity = z.Intensity,
        SupportingApCount = z.SupportingApCount
    };
}
