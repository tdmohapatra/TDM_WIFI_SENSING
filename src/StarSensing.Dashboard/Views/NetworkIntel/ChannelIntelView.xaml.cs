using System.Windows.Controls;
using ScottPlot;
using StarSensing.Dashboard.Services;
using StarSensing.Dashboard.Services.NetworkIntel;
using StarSensing.Dashboard.ViewModels;

namespace StarSensing.Dashboard.Views.NetworkIntel;

public partial class ChannelIntelView : UserControl
{
    private NetworkIntelViewModel? _vm;

    public ChannelIntelView()
    {
        InitializeComponent();
        ChartThemeHelper.ApplyDarkTheme(ChannelPlot.Plot);
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, _) => { if (IsVisible) Redraw(); };
    }

    private void OnDataContextChanged(object sender, System.Windows.DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null) { _vm.ChannelsUpdated -= Redraw; _vm.PropertyChanged -= OnProp; }
        _vm = e.NewValue as NetworkIntelViewModel;
        if (_vm != null) { _vm.ChannelsUpdated += Redraw; _vm.PropertyChanged += OnProp; Redraw(); }
    }

    private void OnProp(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NetworkIntelViewModel.ActiveSection) && IsVisible) Redraw();
    }

    private void Redraw()
    {
        if (_vm == null || !IsVisible) return;
        TitleText.Text = _vm.ActiveSection == NetworkIntelSection.ChannelAdvisor ? "CHANNEL ADVISOR" : "WI-FI INTERFERENCE";
        var chs = _vm.Channels.ToList();
        ChannelPlot.Plot.Clear();
        ChartThemeHelper.ApplyDarkTheme(ChannelPlot.Plot);
        if (chs.Count == 0) { ChannelPlot.Plot.Title("Waiting for shared AP scan data..."); ChannelPlot.Refresh(); return; }

        double[] xs = Enumerable.Range(0, chs.Count).Select(i => (double)i).ToArray();
        double[] ys = chs.Select(c => c.InterferenceScore).ToArray();
        var bars = ChannelPlot.Plot.Add.Bars(xs, ys);
        for (int i = 0; i < chs.Count; i++)
        {
            bars.Bars[i].FillColor = chs[i].IsRecommended ? ScottPlot.Color.FromHex("#22C55E")
                : chs[i].IsCurrent ? ChartThemeHelper.NeonCyan
                : chs[i].InterferenceScore >= 70 ? ScottPlot.Color.FromHex("#EF4444")
                : chs[i].InterferenceScore >= 45 ? ScottPlot.Color.FromHex("#F97316")
                : ScottPlot.Color.FromHex("#4C7DFF");
        }
        var ticks = chs.Select((c, i) => new Tick(i, $"{c.Channel}")).ToArray();
        ChannelPlot.Plot.Axes.Bottom.SetTicks(ticks.Select(t => t.Position).ToArray(), ticks.Select(t => t.Label).ToArray());
        ChannelPlot.Plot.Axes.SetLimitsY(0, 105);
        ChannelPlot.Plot.Title("Channel Interference Score (Green=Recommended · Cyan=Current · Orange/Red=Crowded)");
        ChannelPlot.Refresh();
    }
}
