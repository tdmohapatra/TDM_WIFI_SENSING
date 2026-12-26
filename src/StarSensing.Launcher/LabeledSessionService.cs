using Microsoft.Data.SqlClient;

namespace StarSensing.Launcher;

public sealed record LabeledSessionRow(
    Guid SessionId,
    string Label,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string DurationText,
    string Notes)
{
    public string StartedText => StartedAt.LocalDateTime.ToString("MM-dd HH:mm:ss");
    public string EndedText => EndedAt.HasValue ? EndedAt.Value.LocalDateTime.ToString("HH:mm:ss") : "RECORDING";
}

/// <summary>
/// Reads and records ground-truth labeled sessions directly in the existing dbo.Labeled_Sessions table
/// so train_models.py --mode real trains on real human labels rather than heuristic/synthetic pseudo-labels.
/// </summary>
public sealed class LabeledSessionService
{
    public static readonly string[] ValidLabels =
    [
        "empty_room",
        "person_walking",
        "person_stationary",
        "multiple_people_moving",
        "door_open_close",
        "furniture_movement",
        "wifi_interference"
    ];

    public async Task<Guid> StartSessionAsync(string connectionString, string label, string notes, CancellationToken ct = default)
    {
        if (!ValidLabels.Contains(label, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"Unsupported label '{label}'.", nameof(label));

        var id = Guid.NewGuid();
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await EnsureTableAsync(conn, ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO dbo.Labeled_Sessions (SessionId, Label, StartedAtMs, EndedAtMs, Notes)
            VALUES (@id, @label, @start, NULL, @notes);";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@label", label.Trim().ToLowerInvariant());
        cmd.Parameters.AddWithValue("@start", nowMs);
        cmd.Parameters.AddWithValue("@notes", string.IsNullOrWhiteSpace(notes) ? DBNull.Value : notes.Trim());
        await cmd.ExecuteNonQueryAsync(ct);
        return id;
    }

    public async Task EndSessionAsync(string connectionString, Guid sessionId, CancellationToken ct = default)
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE dbo.Labeled_Sessions SET EndedAtMs = @end WHERE SessionId = @id;";
        cmd.Parameters.AddWithValue("@end", nowMs);
        cmd.Parameters.AddWithValue("@id", sessionId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteSessionAsync(string connectionString, Guid sessionId, CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM dbo.Labeled_Sessions WHERE SessionId = @id;";
        cmd.Parameters.AddWithValue("@id", sessionId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<(IReadOnlyList<LabeledSessionRow> Sessions, string Summary)> GetSessionsAsync(string connectionString, CancellationToken ct = default)
    {
        var list = new List<LabeledSessionRow>();
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await EnsureTableAsync(conn, ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT TOP (200) SessionId, Label, StartedAtMs, EndedAtMs, Notes
            FROM dbo.Labeled_Sessions
            ORDER BY StartedAtMs DESC;";
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var id = r.GetGuid(0);
            string lbl = r.GetString(1);
            var start = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(2));
            DateTimeOffset? end = r.IsDBNull(3) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3));
            string notes = r.IsDBNull(4) ? "" : r.GetString(4);
            string dur = end.HasValue ? $"{Math.Max(0, (end.Value - start).TotalSeconds):F0}s" : "active";
            list.Add(new LabeledSessionRow(id, lbl, start, end, dur, notes));
        }

        var done = list.Where(s => s.EndedAt.HasValue).ToList();
        var pos = done.Count(s => s.Label is "person_walking" or "multiple_people_moving" or "door_open_close" or "furniture_movement");
        var neg = done.Count - pos;
        double totalSec = done.Sum(s => Math.Max(0, (s.EndedAt!.Value - s.StartedAt).TotalSeconds));
        string summary = done.Count == 0
            ? "0 completed labeled sessions. Record at least 1 motion + 1 non-motion session to enable real training."
            : $"{done.Count} completed ({pos} motion / {neg} static/noise · {totalSec / 60.0:F1} min total). Split by whole session on train.";
        return (list, summary);
    }

    private static async Task EnsureTableAsync(SqlConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            IF OBJECT_ID(N'dbo.Labeled_Sessions', N'U') IS NULL
            CREATE TABLE dbo.Labeled_Sessions (
                SessionId   UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
                Label       NVARCHAR(64)     NOT NULL,
                StartedAtMs BIGINT           NOT NULL,
                EndedAtMs   BIGINT           NULL,
                Notes       NVARCHAR(512)    NULL
            );";
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
