using System.Diagnostics;
using System.IO;
using System.Net.Sockets;

namespace StarSensing.Launcher;

public sealed record PythonModelInfo(string Name, string Format, string Status, string SizeText, string PathText);

public sealed record PythonCheckReport(
    string SystemPythonText,
    string VenvText,
    string PackagesText,
    string PortStatusText,
    bool HasVenv,
    bool HasTensorFlow,
    bool HasGrpc,
    IReadOnlyList<PythonModelInfo> Models);

/// <summary>
/// Inspects and manages the optional STAR_SENSING Python ML environment, dependencies, and models.
/// Never auto-installs without explicit user action and backs up existing models before training.
/// </summary>
public sealed class PythonSetupService
{
    private readonly ServicePaths _paths;

    public PythonSetupService(ServicePaths paths) => _paths = paths;

    public string PythonDir => _paths.PythonWorkDir ?? Path.Combine(_paths.RootDir, "src", "StarSensing.Python");
    public string VenvPython => Path.Combine(PythonDir, "venv", "Scripts", "python.exe");
    public string VenvPip => Path.Combine(PythonDir, "venv", "Scripts", "pip.exe");
    public string RequirementsPath => Path.Combine(PythonDir, "requirements.txt");
    public string ModelsDir => Path.Combine(PythonDir, "models");

    public async Task<PythonCheckReport> InspectAsync()
    {
        string sysPy = await RunQuickAsync("python", "--version");
        if (string.IsNullOrWhiteSpace(sysPy)) sysPy = "Not found on PATH";
        else
        {
            string arch = await RunQuickAsync("python", "-c \"import struct; print(struct.calcsize('P')*8, 'bit')\"");
            sysPy = $"{sysPy.Trim()} ({arch.Trim()})";
        }

        bool hasVenv = File.Exists(VenvPython);
        string venvText = hasVenv ? $"Ready ({VenvPython})" : "Missing — click CREATE VENV";

        bool hasTf = false, hasGrpc = false;
        string pkgText = "Create venv first";
        if (hasVenv)
        {
            string check = await RunQuickAsync(VenvPython,
                "-c \"mods=['numpy','scipy','sklearn','grpc','yaml','joblib','pyodbc','tensorflow']; res=[]; " +
                "\nfor m in mods:\n  try: __import__(m); res.append(m+'=OK')\n  except Exception: res.append(m+'=MISSING')\nprint(', '.join(res))\"");
            if (string.IsNullOrWhiteSpace(check))
            {
                pkgText = "Could not probe venv packages";
            }
            else
            {
                pkgText = check.Trim();
                hasTf = pkgText.Contains("tensorflow=OK", StringComparison.OrdinalIgnoreCase);
                hasGrpc = pkgText.Contains("grpc=OK", StringComparison.OrdinalIgnoreCase);
            }
        }

        bool portOpen = await IsPortOpenAsync(_paths.PythonPort);
        string portText = portOpen ? $"Port :{_paths.PythonPort} IN USE (ML server may be running)" : $"Port :{_paths.PythonPort} available";

        var models = new List<PythonModelInfo>
        {
            InspectModel("LSTM Motion", "lstm_motion.keras"),
            InspectModel("CNN Heatmap", "cnn_heatmap.keras"),
            InspectModel("Zone Predictor", "zone_model.keras")
        };

        return new PythonCheckReport(sysPy, venvText, pkgText, portText, hasVenv, hasTf, hasGrpc, models);
    }

    private PythonModelInfo InspectModel(string name, string fileName)
    {
        string path = Path.Combine(ModelsDir, fileName);
        if (!File.Exists(path))
            return new PythonModelInfo(name, ".keras", "MISSING", "—", path);
        var fi = new FileInfo(path);
        return new PythonModelInfo(name, ".keras", "PRESENT", $"{fi.Length / 1024.0:F0} KB", path);
    }

    public Task<int> CreateVenvAsync(Action<string> onOutput, CancellationToken ct) =>
        RunStreamingAsync("python", "-m venv venv", PythonDir, onOutput, ct);

    public Task<int> InstallDependenciesAsync(Action<string> onOutput, CancellationToken ct)
    {
        if (!File.Exists(VenvPip))
        {
            onOutput("ERROR: venv pip.exe not found. Create venv first.");
            return Task.FromResult(-1);
        }
        if (!File.Exists(RequirementsPath))
        {
            onOutput($"ERROR: requirements.txt not found at {RequirementsPath}");
            return Task.FromResult(-1);
        }
        return RunStreamingAsync(VenvPip, $"install -r \"{RequirementsPath}\"", PythonDir, onOutput, ct);
    }

    public async Task<string> VerifyModelsAsync(CancellationToken ct)
    {
        if (!File.Exists(VenvPython)) return "Python venv missing.";
        string code = "import sys; sys.path.insert(0,'.'); from lstm_predictor import LstmMotionPredictor; " +
                      "from cnn_heatmap import CnnHeatmapAnalyzer; from spatial_inference import SpatialInferencer; " +
                      "l=LstmMotionPredictor('models'); c=CnnHeatmapAnalyzer('models'); s=SpatialInferencer('models'); " +
                      "print(f'LSTM={l.health_status()} | CNN={c.health_status()} | ZONE={s.health_status()}')";
        string output = await RunQuickAsync(VenvPython, $"-c \"{code}\"", PythonDir);
        return string.IsNullOrWhiteSpace(output) ? "Verification produced no output (check logs)." : output.Trim();
    }

    public async Task<int> TrainModelsAsync(int epochs, Action<string> onOutput, CancellationToken ct, string? sqlConnectionString = null)
    {
        if (!File.Exists(VenvPython))
        {
            onOutput("ERROR: venv python.exe not found.");
            return -1;
        }
        BackupExistingModels(onOutput);
        Dictionary<string, string>? env = string.IsNullOrWhiteSpace(sqlConnectionString)
            ? null
            : new Dictionary<string, string> { ["STAR_SENSING_CS"] = sqlConnectionString };
        int code = await RunStreamingAsync(VenvPython, $"train_models.py --mode real --epochs {epochs} --models-dir \"{ModelsDir}\"", PythonDir, onOutput, ct, env);
        string reportPath = Path.Combine(ModelsDir, "last_training_report.json");
        if (code == 0 && File.Exists(reportPath))
            onOutput($"Training evaluation report saved → {reportPath}");
        return code;
    }

    private void BackupExistingModels(Action<string> onOutput)
    {
        try
        {
            if (!Directory.Exists(ModelsDir)) return;
            var kerasFiles = Directory.GetFiles(ModelsDir, "*.keras");
            if (kerasFiles.Length == 0) return;

            string backupDir = Path.Combine(ModelsDir, "backups", DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss"));
            Directory.CreateDirectory(backupDir);
            foreach (var f in kerasFiles)
                File.Copy(f, Path.Combine(backupDir, Path.GetFileName(f)), overwrite: true);
            onOutput($"Backed up {kerasFiles.Length} existing .keras model(s) → {backupDir}");
        }
        catch (Exception ex)
        {
            onOutput($"Backup warning: {ex.Message}");
        }
    }

    private static async Task<bool> IsPortOpenAsync(int port)
    {
        try
        {
            using var c = new TcpClient();
            using var cts = new CancellationTokenSource(250);
            await c.ConnectAsync("127.0.0.1", port, cts.Token);
            return c.Connected;
        }
        catch { return false; }
    }

    private static async Task<string> RunQuickAsync(string exe, string args, string? workDir = null)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                WorkingDirectory = workDir ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException) { try { p.Kill(entireProcessTree: true); p.WaitForExit(1000); } catch { } return ""; }
            string outStr = await outTask;
            _ = await errTask;
            return outStr;
        }
        catch { return ""; }
    }

    private static async Task<int> RunStreamingAsync(
        string exe, string args, string workDir, Action<string> onOutput, CancellationToken ct,
        IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (extraEnv != null)
        {
            foreach (var kv in extraEnv)
                psi.Environment[kv.Key] = kv.Value;
        }
        using var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) onOutput(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) onOutput(e.Data); };

        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        try
        {
            await p.WaitForExitAsync(ct);
            return p.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            onOutput("Operation cancelled.");
            return -2;
        }
    }
}
