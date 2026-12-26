using System.IO;
using System.Text.Json;

namespace StarSensing.Dashboard.Services.NetworkIntel;

/// <summary>
/// Atomic, bounded JSON persistence for Network Intelligence data under
/// %LOCALAPPDATA%\StarSensing\network_intel\. Completely decoupled from SQL Server.
/// </summary>
public sealed class NetworkIntelStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _rootDir;
    private readonly object _ioLock = new();

    public string StorageDirectory => _rootDir;
    private string ConfigPath => Path.Combine(_rootDir, "config.json");
    private string SamplesPath => Path.Combine(_rootDir, "samples.json");
    private string AlertsPath => Path.Combine(_rootDir, "alerts.json");
    private string OutagesPath => Path.Combine(_rootDir, "outages.json");
    private string SpotsPath => Path.Combine(_rootDir, "coverage_spots.json");

    public NetworkIntelStore(string? overrideDirectory = null)
    {
        _rootDir = overrideDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StarSensing", "network_intel");
    }

    public NetworkIntelConfig LoadConfig()
    {
        var cfg = LoadJson<NetworkIntelConfig>(ConfigPath) ?? new NetworkIntelConfig();
        if (cfg.Rules == null || cfg.Rules.Count == 0)
            cfg.Rules = NetworkIntelConfig.CreateDefaultRules();
        cfg.ProbeIntervalSeconds = Math.Clamp(cfg.ProbeIntervalSeconds, 3, 300);
        cfg.ProbeTimeoutMs = Math.Clamp(cfg.ProbeTimeoutMs, 500, 10000);
        cfg.SecurityAuditIntervalSeconds = Math.Clamp(cfg.SecurityAuditIntervalSeconds, 30, 3600);
        cfg.DeadZoneThresholdDbm = Math.Clamp(cfg.DeadZoneThresholdDbm, -95, -45);
        cfg.RetentionDays = Math.Clamp(cfg.RetentionDays, 1, 90);
        cfg.MaxSamples = Math.Clamp(cfg.MaxSamples, 100, 50000);
        return cfg;
    }

    public void SaveConfig(NetworkIntelConfig cfg) => SaveAtomic(ConfigPath, cfg);

    public List<NetworkProbeSample> LoadSamples() => LoadJson<List<NetworkProbeSample>>(SamplesPath) ?? [];
    public void SaveSamples(IEnumerable<NetworkProbeSample> items, int maxSamples = 10080)
        => SaveAtomic(SamplesPath, items.TakeLast(maxSamples).ToList());

    public List<NetworkAlert> LoadAlerts() => LoadJson<List<NetworkAlert>>(AlertsPath) ?? [];
    public void SaveAlerts(IEnumerable<NetworkAlert> items, int maxAlerts = 1000)
        => SaveAtomic(AlertsPath, items.TakeLast(maxAlerts).ToList());

    public List<NetworkOutageEvent> LoadOutages() => LoadJson<List<NetworkOutageEvent>>(OutagesPath) ?? [];
    public void SaveOutages(IEnumerable<NetworkOutageEvent> items, int maxOutages = 500)
        => SaveAtomic(OutagesPath, items.TakeLast(maxOutages).ToList());

    public List<CoverageSpot> LoadSpots() => LoadJson<List<CoverageSpot>>(SpotsPath) ?? [];
    public void SaveSpots(IEnumerable<CoverageSpot> items, int maxSpots = 500)
        => SaveAtomic(SpotsPath, items.TakeLast(maxSpots).ToList());

    public long GetTotalDiskBytes()
    {
        if (!Directory.Exists(_rootDir)) return 0;
        long total = 0;
        foreach (var file in Directory.GetFiles(_rootDir, "*.json"))
        {
            try { total += new FileInfo(file).Length; } catch { }
        }
        return total;
    }

    public void ExportAll(string targetFilePath, NetworkIntelConfig cfg, IEnumerable<NetworkProbeSample> samples,
        IEnumerable<NetworkAlert> alerts, IEnumerable<NetworkOutageEvent> outages, IEnumerable<CoverageSpot> spots)
    {
        var bundle = new
        {
            ExportedUtc = DateTimeOffset.UtcNow,
            Product = "STAR_SENSING v4.1.0 Network Intelligence",
            Config = cfg,
            Samples = samples.ToList(),
            Alerts = alerts.ToList(),
            Outages = outages.ToList(),
            CoverageSpots = spots.ToList()
        };
        SaveAtomic(targetFilePath, bundle);
    }

    private T? LoadJson<T>(string path)
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(path)) return default;
                return JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOpts);
            }
            catch
            {
                return default;
            }
        }
    }

    private void SaveAtomic<T>(string path, T data)
    {
        lock (_ioLock)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data, JsonOpts));
            if (File.Exists(path))
                File.Replace(tmp, path, destinationBackupFileName: null);
            else
                File.Move(tmp, path);
        }
    }
}
