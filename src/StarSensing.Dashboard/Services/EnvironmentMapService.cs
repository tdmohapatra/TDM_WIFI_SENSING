using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using StarSensing.Dashboard.Models;

namespace StarSensing.Dashboard.Services;

/// <summary>
/// Safe, versioned, atomic JSON persistence for user-defined Environment Digital Twin maps.
/// Stores named environments under %LOCALAPPDATA%\StarSensing\environments\.
/// </summary>
public sealed class EnvironmentMapService
{
    private static readonly Regex SafeIdRegex = new(@"[^a-zA-Z0-9_\-]", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _rootDir;
    private readonly string _backupDir;

    public EnvironmentMapService(string? overrideDirectory = null)
    {
        _rootDir = overrideDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StarSensing", "environments");
        _backupDir = Path.Combine(_rootDir, "backups");
    }

    public string StorageDirectory => _rootDir;

    public IReadOnlyList<EnvironmentMapSummary> ListEnvironments()
    {
        var list = new List<EnvironmentMapSummary>();
        if (!Directory.Exists(_rootDir)) return list;

        foreach (var file in Directory.GetFiles(_rootDir, "*.json"))
        {
            try
            {
                var map = JsonSerializer.Deserialize<EnvironmentMap>(File.ReadAllText(file), JsonOpts);
                if (map == null || string.IsNullOrWhiteSpace(map.EnvironmentId)) continue;
                var floor = map.GetActiveFloor();
                list.Add(new EnvironmentMapSummary(map.EnvironmentId, map.Name, map.UpdatedAt, floor.WidthMeters, floor.LengthMeters));
            }
            catch { /* Ignore corrupted unrelated JSON files */ }
        }
        return list.OrderByDescending(x => x.UpdatedAt).ToList();
    }

    public async Task<EnvironmentMap> LoadOrCreateDefaultAsync()
    {
        var existing = ListEnvironments();
        if (existing.Count > 0)
        {
            var loaded = await LoadAsync(existing[0].EnvironmentId);
            if (loaded != null) return loaded;
        }

        var starter = CreateStarterEnvironment("Default Workspace");
        await SaveAsync(starter);
        return starter;
    }

    public async Task<EnvironmentMap?> LoadAsync(string environmentId)
    {
        string path = GetSafePath(environmentId);
        if (!File.Exists(path)) return null;

        var raw = await File.ReadAllTextAsync(path);
        var map = JsonSerializer.Deserialize<EnvironmentMap>(raw, JsonOpts);
        if (map == null) return null;

        if (map.SchemaVersion < EnvironmentMap.CurrentSchemaVersion)
        {
            await BackupFileAsync(path, map.EnvironmentId);
            map.SchemaVersion = EnvironmentMap.CurrentSchemaVersion;
        }

        ValidateAndClamp(map);
        return map;
    }

    public async Task SaveAsync(EnvironmentMap map)
    {
        Directory.CreateDirectory(_rootDir);
        map.EnvironmentId = SanitizeId(map.EnvironmentId);
        ValidateAndClamp(map);
        map.UpdatedAt = DateTimeOffset.UtcNow;

        string target = GetSafePath(map.EnvironmentId);
        string temp = target + ".tmp";

        var json = JsonSerializer.Serialize(map, JsonOpts);
        await File.WriteAllTextAsync(temp, json);

        if (File.Exists(target))
            File.Replace(temp, target, destinationBackupFileName: null);
        else
            File.Move(temp, target);
    }

    public async Task<EnvironmentMap> DuplicateAsync(EnvironmentMap source, string? newName = null)
    {
        var copy = JsonSerializer.Deserialize<EnvironmentMap>(JsonSerializer.Serialize(source, JsonOpts), JsonOpts)
                   ?? CreateStarterEnvironment(newName ?? $"{source.Name} (Copy)");
        copy.EnvironmentId = Guid.NewGuid().ToString("N")[..12];
        copy.Name = string.IsNullOrWhiteSpace(newName) ? $"{source.Name} (Copy)" : newName.Trim();
        copy.CreatedAt = DateTimeOffset.UtcNow;
        copy.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync(copy);
        return copy;
    }

    public Task DeleteAsync(string environmentId)
    {
        string path = GetSafePath(environmentId);
        if (File.Exists(path))
            File.Delete(path);
        return Task.CompletedTask;
    }

    public async Task ExportAsync(EnvironmentMap map, string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("Export file path cannot be empty.", nameof(filePath));
        ValidateAndClamp(map);
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string temp = filePath + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(map, JsonOpts));
        File.Move(temp, filePath, overwrite: true);
    }

    public async Task<EnvironmentMap> ImportAsync(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Import file not found.", filePath);
        var json = await File.ReadAllTextAsync(filePath);
        var imported = JsonSerializer.Deserialize<EnvironmentMap>(json, JsonOpts)
                       ?? throw new InvalidDataException("Invalid Environment Digital Twin JSON file.");

        // Always assign a fresh ID on import so existing environments are never destructively overwritten.
        imported.EnvironmentId = Guid.NewGuid().ToString("N")[..12];
        imported.Name = string.IsNullOrWhiteSpace(imported.Name) ? "Imported Environment" : imported.Name.Trim();
        imported.SchemaVersion = EnvironmentMap.CurrentSchemaVersion;
        ValidateAndClamp(imported);
        await SaveAsync(imported);
        return imported;
    }

    public static EnvironmentMap CreateStarterEnvironment(string name, double widthM = 12.0, double lengthM = 10.0)
    {
        double hw = widthM * 0.5, hl = lengthM * 0.5;
        var floor = new EnvironmentFloor
        {
            FloorId = "floor-1",
            Name = "Ground Floor",
            WidthMeters = widthM,
            LengthMeters = lengthM,
            CeilingHeightMeters = 2.8,
            Walls =
            [
                new EnvironmentWall { Name = "North Wall", X1 = -hw, Y1 = hl, X2 = hw, Y2 = hl, ThicknessMeters = 0.2, MaterialHint = "Concrete", AttenuationDbHint = 6.0 },
                new EnvironmentWall { Name = "East Wall", X1 = hw, Y1 = hl, X2 = hw, Y2 = -hl, ThicknessMeters = 0.2, MaterialHint = "Concrete", AttenuationDbHint = 6.0 },
                new EnvironmentWall { Name = "South Wall", X1 = hw, Y1 = -hl, X2 = -hw, Y2 = -hl, ThicknessMeters = 0.2, MaterialHint = "Concrete", AttenuationDbHint = 6.0 },
                new EnvironmentWall { Name = "West Wall", X1 = -hw, Y1 = -hl, X2 = -hw, Y2 = hl, ThicknessMeters = 0.2, MaterialHint = "Concrete", AttenuationDbHint = 6.0 }
            ],
            Objects =
            [
                new EnvironmentObject { Kind = EnvironmentObjectKind.Room, Name = "Main Room", X = 0, Y = 0, WidthMeters = widthM, DepthMeters = lengthM, HeightMeters = 0.02, ColorHex = "#111A2E", MaterialHint = "Floor" },
                new EnvironmentObject { Kind = EnvironmentObjectKind.Door, Name = "Entry Door", X = 0, Y = -hl, WidthMeters = 0.9, DepthMeters = 0.12, HeightMeters = 2.1, ColorHex = "#0EA5E9", MaterialHint = "Wood" },
                new EnvironmentObject { Kind = EnvironmentObjectKind.Window, Name = "North Window", X = -2.0, Y = hl, WidthMeters = 1.8, DepthMeters = 0.12, HeightMeters = 1.2, ColorHex = "#38BDF8", MaterialHint = "Glass" }
            ]
        };

        return new EnvironmentMap
        {
            Name = string.IsNullOrWhiteSpace(name) ? "Default Room" : name.Trim(),
            Floors = [floor],
            ActiveFloorId = floor.FloorId
        };
    }

    private async Task BackupFileAsync(string path, string id)
    {
        try
        {
            Directory.CreateDirectory(_backupDir);
            string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss");
            string dest = Path.Combine(_backupDir, $"{SanitizeId(id)}_{stamp}.json");
            await using var src = File.OpenRead(path);
            await using var dst = File.Create(dest);
            await src.CopyToAsync(dst);
        }
        catch { }
    }

    private string GetSafePath(string environmentId)
    {
        string safe = SanitizeId(environmentId);
        string full = Path.GetFullPath(Path.Combine(_rootDir, safe + ".json"));
        string root = Path.GetFullPath(_rootDir);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid environment ID path.");
        return full;
    }

    private static string SanitizeId(string? id)
    {
        string cleaned = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N")[..12] : SafeIdRegex.Replace(id, "");
        return string.IsNullOrWhiteSpace(cleaned) ? Guid.NewGuid().ToString("N")[..12] : cleaned;
    }

    public static void ValidateAndClamp(EnvironmentMap map)
    {
        if (string.IsNullOrWhiteSpace(map.Name)) map.Name = "Unnamed Environment";
        if (map.Name.Length > 80) map.Name = map.Name[..80];
        if (map.Floors.Count == 0) map.Floors.Add(new EnvironmentFloor());

        foreach (var f in map.Floors)
        {
            f.WidthMeters = ClampFinite(f.WidthMeters, 2.0, 200.0, 12.0);
            f.LengthMeters = ClampFinite(f.LengthMeters, 2.0, 200.0, 10.0);
            f.CeilingHeightMeters = ClampFinite(f.CeilingHeightMeters, 2.0, 20.0, 2.8);

            foreach (var w in f.Walls)
            {
                w.X1 = ClampFinite(w.X1, -100, 100, 0);
                w.Y1 = ClampFinite(w.Y1, -100, 100, 0);
                w.X2 = ClampFinite(w.X2, -100, 100, 1);
                w.Y2 = ClampFinite(w.Y2, -100, 100, 0);
                w.ThicknessMeters = ClampFinite(w.ThicknessMeters, 0.05, 2.0, 0.15);
                w.HeightMeters = ClampFinite(w.HeightMeters, 0.3, 15.0, 2.6);
                w.UserDefined = true;
            }

            foreach (var o in f.Objects)
            {
                o.X = ClampFinite(o.X, -100, 100, 0);
                o.Y = ClampFinite(o.Y, -100, 100, 0);
                o.WidthMeters = ClampFinite(o.WidthMeters, 0.2, 200.0, 1.0);
                o.DepthMeters = ClampFinite(o.DepthMeters, 0.05, 200.0, 0.6);
                o.HeightMeters = ClampFinite(o.HeightMeters, 0.02, 15.0, 0.8);
                o.RotationDeg = BearingStoreService.NormalizeDeg(double.IsFinite(o.RotationDeg) ? o.RotationDeg : 0);
                o.UserDefined = true;
            }
        }
        map.Display.GridStepMeters = ClampFinite(map.Display.GridStepMeters, 0.25, 5.0, 1.0);
    }

    private static double ClampFinite(double v, double min, double max, double fallback) =>
        double.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;
}
