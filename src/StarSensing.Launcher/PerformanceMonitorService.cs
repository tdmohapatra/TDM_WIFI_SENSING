using System.Diagnostics;
using System.Text;

namespace StarSensing.Launcher;

public sealed record ProcessPerfRow(
    string ProcessName,
    int? Pid,
    string CpuPctText,
    string RamMbText,
    string ThreadsText,
    string HandlesText,
    string StatusText);

public sealed record PerfSample(DateTimeOffset Timestamp, string ProcessName, double CpuPct, double RamMb, int Threads, int Handles);

/// <summary>
/// Lightweight, bounded-history per-process CPU & Working Set monitor for STAR_SENSING.
/// Uses OS Process.TotalProcessorTime deltas — zero external dependencies or WMI overhead.
/// </summary>
public sealed class PerformanceMonitorService
{
    private const int MaxSamples = 240;
    private readonly Dictionary<int, (TimeSpan Cpu, DateTimeOffset At)> _prevCpu = new();
    private readonly List<PerfSample> _history = new(MaxSamples);
    private readonly object _lock = new();
    private readonly int _cores = Math.Max(1, Environment.ProcessorCount);

    public bool IsBenchmarking { get; private set; }
    public DateTimeOffset? BenchmarkStartedAt { get; private set; }
    public int SampleCount { get { lock (_lock) return _history.Count; } }

    public void StartBenchmark()
    {
        lock (_lock)
        {
            _history.Clear();
            _prevCpu.Clear();
            IsBenchmarking = true;
            BenchmarkStartedAt = DateTimeOffset.UtcNow;
        }
    }

    public void StopBenchmark()
    {
        IsBenchmarking = false;
    }

    public IReadOnlyList<ProcessPerfRow> SampleAll()
    {
        var now = DateTimeOffset.UtcNow;
        var targets = new (string Label, string ProcName)[]
        {
            ("Sensing Engine", "StarSensing.Engine"),
            ("Dashboard UI", "StarSensing.Dashboard"),
            ("Control Center", "StarSensing.Launcher"),
            ("Python ML", "python")
        };

        var rows = new List<ProcessPerfRow>();
        foreach (var (label, procName) in targets)
        {
            var procs = Process.GetProcessesByName(procName);
            if (procs.Length == 0)
            {
                rows.Add(new ProcessPerfRow(label, null, "—", "—", "—", "—", "STOPPED"));
                continue;
            }

            try
            {
                // Prefer the largest working-set instance so Python venv redirector shims (~4 MB)
                // never mask the real TensorFlow ML worker process (~380 MB).
                Process? p = null;
                long bestWs = -1;
                foreach (var candidate in procs)
                {
                    try
                    {
                        long ws = candidate.WorkingSet64;
                        if (ws > bestWs) { bestWs = ws; p = candidate; }
                    }
                    catch { }
                }
                if (p == null)
                {
                    rows.Add(new ProcessPerfRow(label, null, "N/A", "N/A", "N/A", "N/A", "NO ACCESS"));
                    continue;
                }
                double ramMb = bestWs / (1024.0 * 1024.0);
                double cpuPct = 0.0;
                var totalCpu = p.TotalProcessorTime;
                if (_prevCpu.TryGetValue(p.Id, out var prev))
                {
                    double wallMs = (now - prev.At).TotalMilliseconds;
                    if (wallMs > 100)
                        cpuPct = Math.Max(0, (totalCpu - prev.Cpu).TotalMilliseconds / (wallMs * _cores) * 100.0);
                }
                _prevCpu[p.Id] = (totalCpu, now);

                int threads = p.Threads.Count;
                int handles = p.HandleCount;
                rows.Add(new ProcessPerfRow(label, p.Id, $"{cpuPct:F1}%", $"{ramMb:F1} MB", threads.ToString(), handles.ToString(), "ACTIVE"));

                if (IsBenchmarking)
                {
                    lock (_lock)
                    {
                        _history.Add(new PerfSample(now, label, cpuPct, ramMb, threads, handles));
                        while (_history.Count > MaxSamples) _history.RemoveAt(0);
                    }
                }
            }
            catch
            {
                rows.Add(new ProcessPerfRow(label, null, "N/A", "N/A", "N/A", "N/A", "NO ACCESS"));
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
        return rows;
    }

    public string BuildReport()
    {
        List<PerfSample> snap;
        lock (_lock) snap = _history.ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"STAR_SENSING v3.8 Performance Benchmark Report ({DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine(new string('=', 72));
        sb.AppendLine($"Samples recorded: {snap.Count}  |  Started: {BenchmarkStartedAt?.LocalDateTime.ToString("HH:mm:ss") ?? "N/A"}");
        sb.AppendLine();

        foreach (var grp in snap.GroupBy(s => s.ProcessName))
        {
            var cpus = grp.Select(x => x.CpuPct).OrderBy(x => x).ToList();
            var rams = grp.Select(x => x.RamMb).OrderBy(x => x).ToList();
            double avgCpu = cpus.Average();
            double maxCpu = cpus.Max();
            double avgRam = rams.Average();
            double maxRam = rams.Max();
            sb.AppendLine($"{grp.Key,-18} CPU avg={avgCpu:F1}% peak={maxCpu:F1}%  |  RAM avg={avgRam:F1}MB peak={maxRam:F1}MB  |  n={grp.Count()}");
        }
        sb.AppendLine(new string('=', 72));
        sb.AppendLine("Note: Measurements reflect actual OS process counters; UI FPS ≠ RF scan Hz (~0.2-0.5 Hz).");
        return sb.ToString();
    }
}
