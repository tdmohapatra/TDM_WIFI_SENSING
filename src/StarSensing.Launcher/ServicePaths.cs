using System.IO;

namespace StarSensing.Launcher;

/// <summary>
/// Auto-detects whether the launcher is running inside the dev repository or a portable bundle,
/// loads optional .env variables, and resolves service executables and ports.
/// </summary>
public sealed class ServicePaths
{
    public string RootDir { get; }
    public bool IsPortableMode { get; }
    public string ModeLabel => IsPortableMode ? "Portable Bundle" : "Dev Repo";

    public Dictionary<string, string> EnvVars { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int EnginePort { get; } = 5050;
    public int PythonPort { get; } = 5051;
    public int SqlPort { get; } = 1433;
    public string SqlServiceName
    {
        get => EnvVars.TryGetValue("SQL_SERVICE_NAME", out var ssn) && !string.IsNullOrWhiteSpace(ssn)
            ? ssn.Trim()
            : "MSSQLSERVER";
        set => EnvVars["SQL_SERVICE_NAME"] = string.IsNullOrWhiteSpace(value) ? "MSSQLSERVER" : value.Trim();
    }

    public string? EngineExe { get; }
    public string? EngineWorkDir { get; }

    public string? DashboardExe { get; }
    public string? DashboardWorkDir { get; }

    public string? PythonExe { get; private set; }
    public string? PythonWorkDir { get; private set; }
    public string? PythonScript { get; private set; }

    public void RefreshPythonPaths()
    {
        string pyDir = IsPortableMode ? Path.Combine(RootDir, "Python") : Path.Combine(RootDir, "src", "StarSensing.Python");
        PythonWorkDir = Directory.Exists(pyDir) ? pyDir : null;
        PythonExe = IsPortableMode
            ? FirstExisting(Path.Combine(pyDir, "venv", "Scripts", "python.exe"), Path.Combine(RootDir, "venv", "Scripts", "python.exe"))
            : FirstExisting(Path.Combine(pyDir, "venv", "Scripts", "python.exe"));
        PythonScript = PythonWorkDir != null ? FirstExisting(Path.Combine(PythonWorkDir, "server.py")) : null;
    }

    public ServicePaths()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var repoRoot = FindRepoRoot(baseDir);

        if (repoRoot != null)
        {
            RootDir = repoRoot;
            IsPortableMode = false;
        }
        else
        {
            RootDir = baseDir;
            IsPortableMode = true;
        }

        LoadDotEnv(Path.Combine(RootDir, ".env"));

        if (EnvVars.TryGetValue("ENGINE_GRPC_PORT", out var ep) && int.TryParse(ep, out var epVal))
            EnginePort = epVal;
        if (EnvVars.TryGetValue("PYTHON_PORT", out var pp) && int.TryParse(pp, out var ppVal))
            PythonPort = ppVal;

        string config = EnvVars.TryGetValue("DOTNET_CONFIGURATION", out var cfg) && !string.IsNullOrWhiteSpace(cfg)
            ? cfg.Trim()
            : "Release";

        if (IsPortableMode)
        {
            EngineExe = FirstExisting(
                Path.Combine(RootDir, "Engine", "StarSensing.Engine.exe"),
                Path.Combine(RootDir, "StarSensing.Engine.exe"));
            EngineWorkDir = EngineExe != null ? Path.GetDirectoryName(EngineExe) : null;

            DashboardExe = FirstExisting(
                Path.Combine(RootDir, "Dashboard", "StarSensing.Dashboard.exe"),
                Path.Combine(RootDir, "StarSensing.Dashboard.exe"));
            DashboardWorkDir = DashboardExe != null ? Path.GetDirectoryName(DashboardExe) : null;

            string pyDir = Path.Combine(RootDir, "Python");
            PythonWorkDir = Directory.Exists(pyDir) ? pyDir : null;
            PythonExe = FirstExisting(
                Path.Combine(pyDir, "venv", "Scripts", "python.exe"),
                Path.Combine(RootDir, "venv", "Scripts", "python.exe"));
            PythonScript = PythonWorkDir != null ? FirstExisting(Path.Combine(PythonWorkDir, "server.py")) : null;
        }
        else
        {
            string altConfig = config.Equals("Release", StringComparison.OrdinalIgnoreCase) ? "Debug" : "Release";

            EngineExe = FirstExisting(
                Path.Combine(RootDir, "src", "StarSensing.Engine", "bin", config, "net10.0", "StarSensing.Engine.exe"),
                Path.Combine(RootDir, "src", "StarSensing.Engine", "bin", altConfig, "net10.0", "StarSensing.Engine.exe"));
            EngineWorkDir = EngineExe != null ? Path.GetDirectoryName(EngineExe) : null;

            DashboardExe = FirstExisting(
                Path.Combine(RootDir, "src", "StarSensing.Dashboard", "bin", config, "net10.0-windows10.0.19041.0", "StarSensing.Dashboard.exe"),
                Path.Combine(RootDir, "src", "StarSensing.Dashboard", "bin", altConfig, "net10.0-windows10.0.19041.0", "StarSensing.Dashboard.exe"));
            DashboardWorkDir = DashboardExe != null ? Path.GetDirectoryName(DashboardExe) : null;

            string pyDir = Path.Combine(RootDir, "src", "StarSensing.Python");
            PythonWorkDir = Directory.Exists(pyDir) ? pyDir : null;
            PythonExe = FirstExisting(Path.Combine(pyDir, "venv", "Scripts", "python.exe"));
            PythonScript = PythonWorkDir != null ? FirstExisting(Path.Combine(PythonWorkDir, "server.py")) : null;
        }
    }

    private static string? FindRepoRoot(string startDir)
    {
        var dir = new DirectoryInfo(startDir);
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "StarSensing.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private void LoadDotEnv(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line[..eq].Trim();
                string val = line[(eq + 1)..].Trim().Trim('"', '\'');
                if (!string.IsNullOrEmpty(key))
                    EnvVars[key] = val;
            }
        }
        catch { /* Ignore unreadable .env */ }
    }

    private static string? FirstExisting(params string[] paths)
    {
        foreach (var p in paths)
        {
            if (File.Exists(p)) return p;
        }
        return null;
    }
}
