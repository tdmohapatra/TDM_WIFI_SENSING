using System.Globalization;

namespace StarSensing.Core.Models;

/// <summary>
/// Validated shared thresholds loaded from the single authoritative
/// <c>src/StarSensing.Python/config.yaml</c> (or portable <c>Python/config.yaml</c>).
/// Missing or malformed entries fall back safely and NEVER silently enable experimental ML or CSI.
/// </summary>
public sealed record SensingThresholdsConfig
{
    // Motion / CSI safety gates (MUST remain false unless literal boolean true in config.yaml)
    public bool MotionUseMlModels { get; init; } = false;
    public bool SpatialUseMlZoneModel { get; init; } = false;
    public bool CsiEnabled { get; init; } = false;

    // Spatial A-Z zone configuration
    public int MaxZones { get; init; } = 26;
    public int MinApsPerZone { get; init; } = 2;
    public int ZoneCountHysteresisBatches { get; init; } = 3;

    // Cross-zone RF Activity Sequence defaults
    public double MinActivityIncreasePct { get; init; } = 10.0;
    public int MinIndependentAps { get; init; } = 2;
    public double MinWindowSec { get; init; } = 5.0;
    public double MaxWindowSec { get; init; } = 30.0;
    public int MaxVisibleTransitions { get; init; } = 5;
    public double TrailExpirationSec { get; init; } = 60.0;

    // Environmental Attenuation Suggestion defaults
    public double MinAttenuationDb { get; init; } = 4.5;
    public double MinDurationSec { get; init; } = 20.0;

    public string? SourcePath { get; init; }
    public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();

    public static SensingThresholdsConfig Defaults { get; } = new();

    public static string? ResolveConfigPath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return File.Exists(explicitPath) ? explicitPath : null;

        var envPath = Environment.GetEnvironmentVariable("STAR_SENSING_CONFIG_PATH");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            return envPath;

        string baseDir = AppContext.BaseDirectory;
        string[] directCandidates =
        [
            Path.Combine(baseDir, "config.yaml"),
            Path.Combine(baseDir, "Python", "config.yaml"),
            Path.Combine(baseDir, "..", "Python", "config.yaml"),
        ];
        foreach (var c in directCandidates)
        {
            var full = Path.GetFullPath(c);
            if (File.Exists(full)) return full;
        }

        // Walk upward from AppContext.BaseDirectory to find repository root src/StarSensing.Python/config.yaml.
        var dir = new DirectoryInfo(baseDir);
        for (int depth = 0; depth < 8 && dir != null; depth++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "src", "StarSensing.Python", "config.yaml");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public static SensingThresholdsConfig Load(string? explicitPath = null)
    {
        string? path = ResolveConfigPath(explicitPath);
        if (path == null)
        {
            return Defaults with
            {
                Diagnostics = ["config.yaml not found; using safe defaults (ML=false, CSI=false)."]
            };
        }

        try
        {
            return ParseYaml(File.ReadAllText(path), path);
        }
        catch (Exception ex)
        {
            return Defaults with
            {
                SourcePath = path,
                Diagnostics = [$"Failed to read '{path}': {ex.Message}; using safe defaults (ML=false, CSI=false)."]
            };
        }
    }

    public static SensingThresholdsConfig ParseYaml(string yamlText, string? sourcePath = null)
    {
        var diagnostics = new List<string>();
        var sections = new Dictionary<string, Dictionary<string, (string Value, bool WasQuoted)>>(StringComparer.OrdinalIgnoreCase);
        string currentSection = "";

        foreach (var rawLine in (yamlText ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = StripInlineComment(rawLine);
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.Contains('\t'))
            {
                diagnostics.Add($"Tab indentation detected in line '{line.Trim()}'; skipping line safely.");
                continue;
            }

            int indent = line.Length - line.TrimStart(' ').Length;
            string trimmed = line.Trim();
            int colon = trimmed.IndexOf(':');
            if (colon <= 0) continue;

            string key = trimmed[..colon].Trim();
            string rawVal = trimmed[(colon + 1)..].Trim();
            bool wasQuoted = rawVal.Length >= 2 &&
                             ((rawVal[0] == '"' && rawVal[^1] == '"') || (rawVal[0] == '\'' && rawVal[^1] == '\''));
            string val = wasQuoted ? rawVal[1..^1] : rawVal;

            if (indent == 0 && string.IsNullOrEmpty(rawVal))
            {
                currentSection = key;
                if (!sections.ContainsKey(currentSection))
                    sections[currentSection] = new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);
            }
            else if (indent > 0 && !string.IsNullOrEmpty(currentSection))
            {
                sections[currentSection][key] = (val, wasQuoted);
            }
            else if (indent == 0)
            {
                currentSection = "";
            }
        }

        bool StrictBool(string section, string key)
        {
            if (!TryGet(sections, section, key, out var entry)) return false;
            // Match Python YAML strict boolean semantics: quoted "true"/'true' is a string, NOT a boolean.
            if (entry.WasQuoted)
            {
                diagnostics.Add($"{section}.{key}='{entry.Value}' is quoted (string, not boolean); forcing false safely.");
                return false;
            }
            if (entry.Value.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
            if (entry.Value.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
            diagnostics.Add($"{section}.{key}='{entry.Value}' is not a boolean; forcing false safely.");
            return false;
        }

        double BoundedDouble(string section, string key, double def, double lo, double hi)
        {
            if (!TryGet(sections, section, key, out var entry)) return def;
            var s = entry.Value;
            if (entry.WasQuoted || !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v))
            {
                diagnostics.Add($"{section}.{key}='{s}' invalid number; using default {def}.");
                return def;
            }
            if (v < lo || v > hi)
            {
                double clamped = Math.Clamp(v, lo, hi);
                diagnostics.Add($"{section}.{key}={v} out of [{lo}, {hi}]; clamped to {clamped}.");
                return clamped;
            }
            return v;
        }

        int BoundedInt(string section, string key, int def, int lo, int hi)
        {
            if (!TryGet(sections, section, key, out var entry)) return def;
            var s = entry.Value;
            if (entry.WasQuoted)
            {
                diagnostics.Add($"{section}.{key}='{s}' invalid integer (quoted string); using default {def}.");
                return def;
            }
            int v;
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int exactInt))
            {
                v = exactInt;
            }
            else if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double asFloat) &&
                     double.IsFinite(asFloat) && Math.Abs(asFloat - Math.Truncate(asFloat)) < 1e-9 &&
                     asFloat >= int.MinValue && asFloat <= int.MaxValue)
            {
                // Match Python _bounded_int accepting whole-number floats such as 10.0.
                v = (int)Math.Truncate(asFloat);
            }
            else
            {
                diagnostics.Add($"{section}.{key}='{s}' invalid integer; using default {def}.");
                return def;
            }
            if (v < lo || v > hi)
            {
                int clamped = Math.Clamp(v, lo, hi);
                diagnostics.Add($"{section}.{key}={v} out of [{lo}, {hi}]; clamped to {clamped}.");
                return clamped;
            }
            return v;
        }

        double minWin = BoundedDouble("activity_sequence", "min_window_sec", 5.0, 0.5, 300.0);
        double maxWin = BoundedDouble("activity_sequence", "max_window_sec", 30.0, 1.0, 600.0);
        if (maxWin <= minWin)
        {
            diagnostics.Add($"activity_sequence.max_window_sec ({maxWin}) <= min_window_sec ({minWin}); adjusting max to {minWin + 5.0}.");
            maxWin = minWin + 5.0;
        }

        return new SensingThresholdsConfig
        {
            MotionUseMlModels = StrictBool("motion", "use_ml_models"),
            SpatialUseMlZoneModel = StrictBool("spatial", "use_ml_zone_model"),
            CsiEnabled = StrictBool("csi", "enabled"),
            MaxZones = BoundedInt("spatial", "max_zones", 26, 1, 26),
            MinApsPerZone = BoundedInt("spatial", "min_aps_per_zone", 2, 1, 20),
            ZoneCountHysteresisBatches = BoundedInt("spatial", "zone_count_hysteresis_batches", 3, 1, 30),
            MinActivityIncreasePct = BoundedDouble("activity_sequence", "min_activity_increase_pct", 10.0, 1.0, 95.0),
            MinIndependentAps = BoundedInt("activity_sequence", "min_independent_aps", 2, 1, 20),
            MinWindowSec = minWin,
            MaxWindowSec = maxWin,
            MaxVisibleTransitions = BoundedInt("activity_sequence", "max_visible_transitions", 5, 1, 20),
            TrailExpirationSec = BoundedDouble("activity_sequence", "trail_expiration_sec", 60.0, 5.0, 600.0),
            MinAttenuationDb = BoundedDouble("attenuation_suggestions", "min_attenuation_db", 4.5, 1.0, 40.0),
            MinDurationSec = BoundedDouble("attenuation_suggestions", "min_duration_sec", 20.0, 1.0, 3600.0),
            SourcePath = sourcePath,
            Diagnostics = diagnostics
        };
    }

    private static bool TryGet(
        Dictionary<string, Dictionary<string, (string Value, bool WasQuoted)>> sections,
        string section,
        string key,
        out (string Value, bool WasQuoted) value)
    {
        if (sections.TryGetValue(section, out var map) && map.TryGetValue(key, out var raw))
        {
            value = raw;
            return true;
        }
        value = default;
        return false;
    }

    private static string StripInlineComment(string line)
    {
        bool inSingle = false, inDouble = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '"' && !inSingle) inDouble = !inDouble;
            else if (c == '#' && !inSingle && !inDouble) return line[..i];
        }
        return line;
    }
}
