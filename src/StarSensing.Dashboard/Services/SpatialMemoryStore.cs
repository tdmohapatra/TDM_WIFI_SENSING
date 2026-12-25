using System.IO;
using System.Text.Json;
using StarSensing.Dashboard.Models;

namespace StarSensing.Dashboard.Services;

/// <summary>
/// Long-term spatial memory for recurring activity hotspots and conservative RF disturbance /
/// persistent attenuation regions. Preserves backward compatibility with legacy spatial-memory.json.
/// </summary>
public sealed class SpatialMemoryStore
{
    public const int GridSize = 128;
    private const int CurrentSchemaVersion = 2;

    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StarSensing", "spatial-memory.json");

    public double[,] MotionMemory { get; } = new double[GridSize, GridSize];
    public double[,] ObstacleMemory { get; } = new double[GridSize, GridSize];
    public double[,] PersistentMemory { get; } = new double[GridSize, GridSize];
    public int[,] DisturbanceHits { get; } = new int[GridSize, GridSize];

    private int _saveCounter;

    public void Decay(double factor = 0.9975)
    {
        for (int r = 0; r < GridSize; r++)
        for (int c = 0; c < GridSize; c++)
        {
            MotionMemory[r, c] *= factor;
            ObstacleMemory[r, c] *= factor;
            PersistentMemory[r, c] *= Math.Min(0.9995, factor + 0.0015);
        }
    }

    public void AccumulateMotion(double nx, double ny, double strength, int radiusCells = 3)
    {
        PaintKernel(MotionMemory, nx, ny, strength, radiusCells);
    }

    public void AccumulateObstacle(double nx, double ny, double strength, int radiusCells = 2, bool isPersistent = false)
    {
        PaintKernel(ObstacleMemory, nx, ny, strength, radiusCells);
        if (isPersistent)
            PaintKernel(PersistentMemory, nx, ny, strength, radiusCells);

        int cx = Math.Clamp((int)Math.Round(nx * (GridSize - 1)), 0, GridSize - 1);
        int cy = Math.Clamp((int)Math.Round(ny * (GridSize - 1)), 0, GridSize - 1);
        DisturbanceHits[cy, cx] = Math.Min(100_000, DisturbanceHits[cy, cx] + 1);
    }

    private static void PaintKernel(double[,] grid, double nx, double ny, double strength, int radiusCells)
    {
        int cx = (int)Math.Round(nx * (GridSize - 1));
        int cy = (int)Math.Round(ny * (GridSize - 1));
        for (int dr = -radiusCells; dr <= radiusCells; dr++)
        for (int dc = -radiusCells; dc <= radiusCells; dc++)
        {
            int nr = cy + dr, nc = cx + dc;
            if (nr < 0 || nr >= GridSize || nc < 0 || nc >= GridSize) continue;
            double dist = Math.Sqrt(dr * dr + dc * dc);
            if (dist > radiusCells) continue;
            double falloff = 1.0 - dist / Math.Max(1, radiusCells);
            grid[nr, nc] = Math.Min(1.0, grid[nr, nc] + strength * falloff * 0.08);
        }
    }

    /// <summary>
    /// Extracts recurring activity and conservative RF disturbance hotspots using the FIXED calibration span.
    /// </summary>
    public List<SpatialHotspot> ExtractHotspots(double mapRadiusMeters, int maxPerKind = 8)
    {
        var motion = ScanPeaks(MotionMemory, SpatialHotspotKind.Motion, mapRadiusMeters, maxPerKind);
        var obstacle = ScanPeaks(ObstacleMemory, SpatialHotspotKind.Obstacle, mapRadiusMeters, maxPerKind);
        return motion.Concat(obstacle).OrderByDescending(h => h.Score).ToList();
    }

    private List<SpatialHotspot> ScanPeaks(double[,] grid, SpatialHotspotKind kind, double mapRadiusMeters, int max)
    {
        var candidates = new List<(int row, int col, double val)>();
        for (int r = 2; r < GridSize - 2; r++)
        {
            for (int c = 2; c < GridSize - 2; c++)
            {
                double v = grid[r, c];
                if (v < 0.06) continue;
                bool isPeak = true;
                for (int dr = -2; dr <= 2 && isPeak; dr++)
                for (int dc = -2; dc <= 2 && isPeak; dc++)
                {
                    if (dr == 0 && dc == 0) continue;
                    if (grid[r + dr, c + dc] > v) isPeak = false;
                }
                if (isPeak) candidates.Add((r, c, v));
            }
        }

        var merged = new List<SpatialHotspot>();
        foreach (var (row, col, val) in candidates.OrderByDescending(x => x.val))
        {
            double nx = col / (double)(GridSize - 1);
            double ny = row / (double)(GridSize - 1);
            if (merged.Any(h => Dist2(h.NormalizedX, h.NormalizedY, nx, ny) < 0.0025))
                continue;

            var (dist, bearing) = ToPolar(nx, ny, mapRadiusMeters);
            int hitCount = Math.Max(DisturbanceHits[row, col], (int)Math.Round(val * 120));
            bool isPersistent = kind == SpatialHotspotKind.Obstacle && PersistentMemory[row, col] >= 0.15;
            string label = kind == SpatialHotspotKind.Motion
                ? "Recurring activity"
                : isPersistent
                    ? "PERSISTENT ATTENUATION"
                    : hitCount >= 12 ? "POSSIBLE OBSTACLE CHANGE" : "RF DISTURBANCE";

            merged.Add(new SpatialHotspot
            {
                Kind = kind,
                Label = label,
                NormalizedX = nx,
                NormalizedY = ny,
                Score = val,
                HitCount = Math.Max(1, hitCount),
                DistanceMeters = dist,
                BearingDeg = bearing,
                IsPersistent = isPersistent
            });
            if (merged.Count(h => h.Kind == kind) >= max) break;
        }

        return merged.Where(h => h.Kind == kind).ToList();
    }

    private static (double DistM, double BearingDeg) ToPolar(double nx, double ny, double mapRadiusMeters)
    {
        double east = (nx - 0.5) * 2.0 * mapRadiusMeters;
        double north = (ny - 0.5) * 2.0 * mapRadiusMeters;
        double dist = Math.Sqrt(east * east + north * north);
        double bearing = BearingStoreService.NormalizeDeg(Math.Atan2(east, north) * 180.0 / Math.PI);
        return (dist, bearing);
    }

    private static double Dist2(double x1, double y1, double x2, double y2)
    {
        double dx = x1 - x2, dy = y1 - y2;
        return dx * dx + dy * dy;
    }

    public void RequestSave()
    {
        if (++_saveCounter % 40 != 0) return;
        _ = SaveAsync();
    }

    public Task LoadAsync(string? overridePath = null)
    {
        return LoadCoreAsync(overridePath ?? StorePath);
    }

    private async Task LoadCoreAsync(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            await using var fs = File.OpenRead(path);
            var doc = await JsonSerializer.DeserializeAsync<SpatialMemoryDto>(fs);
            if (doc == null) return;
            CopyFlat(doc.Motion, MotionMemory);
            CopyFlat(doc.Obstacle, ObstacleMemory);
            CopyFlat(doc.Persistent, PersistentMemory);
            CopyFlatInt(doc.DisturbanceHits, DisturbanceHits);
        }
        catch { }
    }

    public Task SaveAsync(string? overridePath = null)
    {
        return SaveCoreAsync(overridePath ?? StorePath);
    }

    private async Task SaveCoreAsync(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var dto = new SpatialMemoryDto
            {
                SchemaVersion = CurrentSchemaVersion,
                Motion = Flatten(MotionMemory),
                Obstacle = Flatten(ObstacleMemory),
                Persistent = Flatten(PersistentMemory),
                DisturbanceHits = FlattenInt(DisturbanceHits),
                SavedAt = DateTimeOffset.UtcNow
            };
            await using var fs = File.Create(path);
            await JsonSerializer.SerializeAsync(fs, dto, new JsonSerializerOptions { WriteIndented = false });
        }
        catch { }
    }

    public async Task ClearAsync()
    {
        Array.Clear(MotionMemory, 0, MotionMemory.Length);
        Array.Clear(ObstacleMemory, 0, ObstacleMemory.Length);
        Array.Clear(PersistentMemory, 0, PersistentMemory.Length);
        Array.Clear(DisturbanceHits, 0, DisturbanceHits.Length);
        try { if (File.Exists(StorePath)) File.Delete(StorePath); } catch { }
        await Task.CompletedTask;
    }

    private static double[] Flatten(double[,] grid)
    {
        var flat = new double[GridSize * GridSize];
        for (int r = 0; r < GridSize; r++)
        for (int c = 0; c < GridSize; c++)
            flat[r * GridSize + c] = grid[r, c];
        return flat;
    }

    private static int[] FlattenInt(int[,] grid)
    {
        var flat = new int[GridSize * GridSize];
        for (int r = 0; r < GridSize; r++)
        for (int c = 0; c < GridSize; c++)
            flat[r * GridSize + c] = grid[r, c];
        return flat;
    }

    private static void CopyFlat(double[]? flat, double[,] grid)
    {
        if (flat == null || flat.Length != GridSize * GridSize) return;
        for (int r = 0; r < GridSize; r++)
        for (int c = 0; c < GridSize; c++)
            grid[r, c] = flat[r * GridSize + c];
    }

    private static void CopyFlatInt(int[]? flat, int[,] grid)
    {
        if (flat == null || flat.Length != GridSize * GridSize) return;
        for (int r = 0; r < GridSize; r++)
        for (int c = 0; c < GridSize; c++)
            grid[r, c] = flat[r * GridSize + c];
    }

    private sealed class SpatialMemoryDto
    {
        public int SchemaVersion { get; set; } = 1;
        public double[]? Motion { get; set; }
        public double[]? Obstacle { get; set; }
        public double[]? Persistent { get; set; }
        public int[]? DisturbanceHits { get; set; }
        public DateTimeOffset SavedAt { get; set; }
    }
}
