using System.Windows.Controls;
using ScottPlot;
using StarSensing.Dashboard.Services;
using StarSensing.Dashboard.Services.NetworkIntel;
using StarSensing.Dashboard.ViewModels;

namespace StarSensing.Dashboard.Views.NetworkIntel;

public partial class NetworkTelemetryView : UserControl
{
    private NetworkIntelViewModel? _vm;

    public NetworkTelemetryView()
    {
        InitializeComponent();
        ChartThemeHelper.ApplyDarkTheme(PrimaryPlot.Plot);
        ChartThemeHelper.ApplyDarkTheme(SecondaryPlot.Plot);
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, _) => { if (IsVisible) Redraw(); };
    }

    private void OnDataContextChanged(object sender, System.Windows.DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null)
        {
            _vm.TelemetryUpdated -= Redraw;
            _vm.PropertyChanged -= OnVmProp;
        }
        _vm = e.NewValue as NetworkIntelViewModel;
        if (_vm != null)
        {
            _vm.TelemetryUpdated += Redraw;
            _vm.PropertyChanged += OnVmProp;
            Redraw();
        }
    }

    private void OnVmProp(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NetworkIntelViewModel.ActiveSection) && IsVisible) Redraw();
    }

    private void Redraw()
    {
        if (_vm == null || !IsVisible) return;
        var list = _vm.Samples.TakeLast(180).ToList();
        var sec = _vm.ActiveSection;

        HeaderText.Text = sec switch
        {
            NetworkIntelSection.PerformanceMonitor => "PERFORMANCE MONITOR",
            NetworkIntelSection.NetworkAnalytics => "NETWORK ANALYTICS",
            _ => "INTERNET STABILITY"
        };
        SubText.Text = sec switch
        {
            NetworkIntelSection.PerformanceMonitor => "Gateway vs Internet vs DNS latency trends & link throughput",
            NetworkIntelSection.NetworkAnalytics => "Distribution histograms across measured health & latency samples",
            _ => "Rolling Network Health Score, packet loss & jitter stability timeline"
        };

        PrimaryPlot.Plot.Clear();
        SecondaryPlot.Plot.Clear();
        ChartThemeHelper.ApplyDarkTheme(PrimaryPlot.Plot);
        ChartThemeHelper.ApplyDarkTheme(SecondaryPlot.Plot);

        if (list.Count == 0)
        {
            PrimaryPlot.Plot.Title("Waiting for first probe sample...");
            SecondaryPlot.Plot.Title("No telemetry recorded yet");
            PrimaryPlot.Refresh();
            SecondaryPlot.Refresh();
            return;
        }

        if (sec == NetworkIntelSection.NetworkAnalytics)
        {
            var inetVals = list.Where(x => x.InternetLatencyMs.HasValue).Select(x => x.InternetLatencyMs!.Value).ToArray();
            var healthVals = list.Select(x => (double)x.HealthScore).ToArray();
            if (inetVals.Length > 0)
            {
                var h1 = ScottPlot.Statistics.Histogram.WithBinCount(Math.Min(12, Math.Max(4, inetVals.Length)), inetVals);
                var b1 = PrimaryPlot.Plot.Add.Bars(h1.Bins, h1.Counts);
                b1.Color = ChartThemeHelper.NeonCyan;
                PrimaryPlot.Plot.Title("Internet Latency Distribution (ms)");
            }
            var h2 = ScottPlot.Statistics.Histogram.WithBinCount(Math.Min(10, Math.Max(4, healthVals.Length)), healthVals);
            var b2 = SecondaryPlot.Plot.Add.Bars(h2.Bins, h2.Counts);
            b2.Color = ScottPlot.Color.FromHex("#4C7DFF");
            SecondaryPlot.Plot.Title("Health Score Distribution (0–100)");
        }
        else if (sec == NetworkIntelSection.PerformanceMonitor)
        {
            var xs = list.Select(x => x.TimestampUtc.LocalDateTime.ToOADate()).ToArray();
            var gw = list.Select(x => x.GatewayLatencyMs ?? 0).ToArray();
            var inet = list.Select(x => x.InternetLatencyMs ?? 0).ToArray();
            var dns = list.Select(x => x.DnsLatencyMs ?? 0).ToArray();
            var rx = list.Select(x => x.RxMbps).ToArray();
            var tx = list.Select(x => x.TxMbps).ToArray();

            var sGw = PrimaryPlot.Plot.Add.Scatter(xs, gw); sGw.Color = ChartThemeHelper.NeonCyan; sGw.LegendText = "Gateway ms"; sGw.LineWidth = 2;
            var sIn = PrimaryPlot.Plot.Add.Scatter(xs, inet); sIn.Color = ScottPlot.Color.FromHex("#4C7DFF"); sIn.LegendText = "Internet ms"; sIn.LineWidth = 2;
            var sDn = PrimaryPlot.Plot.Add.Scatter(xs, dns); sDn.Color = ScottPlot.Color.FromHex("#A855F7"); sDn.LegendText = "DNS ms"; sDn.LineWidth = 1.6f;
            PrimaryPlot.Plot.Axes.DateTimeTicksBottom();
            PrimaryPlot.Plot.ShowLegend(Alignment.UpperLeft);
            PrimaryPlot.Plot.Title("Latency Breakdown (ms)");

            var sRx = SecondaryPlot.Plot.Add.Scatter(xs, rx); sRx.Color = ScottPlot.Color.FromHex("#22C55E"); sRx.LegendText = "RX Mbps"; sRx.LineWidth = 2;
            var sTx = SecondaryPlot.Plot.Add.Scatter(xs, tx); sTx.Color = ScottPlot.Color.FromHex("#F97316"); sTx.LegendText = "TX Mbps"; sTx.LineWidth = 1.8f;
            SecondaryPlot.Plot.Axes.DateTimeTicksBottom();
            SecondaryPlot.Plot.ShowLegend(Alignment.UpperLeft);
            SecondaryPlot.Plot.Title("Wi-Fi Link Rate (Mbps)");
        }
        else
        {
            var xs = list.Select(x => x.TimestampUtc.LocalDateTime.ToOADate()).ToArray();
            var hs = list.Select(x => (double)x.HealthScore).ToArray();
            var loss = list.Select(x => x.PacketLossPct).ToArray();
            var jit = list.Select(x => x.JitterMs).ToArray();

            var sh = PrimaryPlot.Plot.Add.Scatter(xs, hs); sh.Color = ChartThemeHelper.NeonCyan; sh.LineWidth = 2.2f; sh.FillY = true; sh.FillYColor = ChartThemeHelper.NeonCyan.WithAlpha(35);
            PrimaryPlot.Plot.Axes.DateTimeTicksBottom();
            PrimaryPlot.Plot.Axes.SetLimitsY(0, 100);
            PrimaryPlot.Plot.Title("Network Health Score (0–100)");

            var sl = SecondaryPlot.Plot.Add.Scatter(xs, loss); sl.Color = ScottPlot.Color.FromHex("#EF4444"); sl.LegendText = "Loss %"; sl.LineWidth = 2;
            var sj = SecondaryPlot.Plot.Add.Scatter(xs, jit); sj.Color = ScottPlot.Color.FromHex("#EAB308"); sj.LegendText = "Jitter ms"; sj.LineWidth = 1.8f;
            SecondaryPlot.Plot.Axes.DateTimeTicksBottom();
            SecondaryPlot.Plot.ShowLegend(Alignment.UpperLeft);
            SecondaryPlot.Plot.Title("Packet Loss (%) & Jitter (ms)");
        }

        PrimaryPlot.Plot.Axes.AutoScale();
        SecondaryPlot.Plot.Axes.AutoScale();
        PrimaryPlot.Refresh();
        SecondaryPlot.Refresh();
    }
}
