using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Data;
using ScottPlot;
using StarSensing.Core.Protos;
using StarSensing.Dashboard.Models;
using StarSensing.Dashboard.Services;
using StarSensing.Dashboard.ViewModels;

namespace StarSensing.Dashboard.Views;

public partial class SignalMonitorView : UserControl
{
    private const int MaxPointsPerAp = 80;
    private const int MaxPlottedAps = 8;

    private SignalMonitorViewModel? _viewModel;
    private ICollectionView? _liveView;
    private ICollectionView? _historyView;
    private readonly Dictionary<string, List<(double X, double Y)>> _series = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastChartRefresh = DateTimeOffset.MinValue;

    public SignalMonitorView()
    {
        InitializeComponent();
        SetupChart();
        DataContextChanged += OnDataContextChanged;
    }

    private void SetupChart()
    {
        RssiPlot.Plot.Axes.DateTimeTicksBottom();
        ChartThemeHelper.ApplyDarkTheme(RssiPlot.Plot);
        RssiPlot.Plot.Title("Live RSSI Trends (Top Selected Online APs, dBm)");
        RssiPlot.Plot.YLabel("RSSI (dBm)");
        var now = DateTime.Now;
        RssiPlot.Plot.Axes.SetLimitsX(now.AddSeconds(-60).ToOADate(), now.ToOADate());
        RssiPlot.Plot.Axes.SetLimitsY(-100, -20);
        RssiPlot.Refresh();
    }

    private void OnDataContextChanged(object sender, System.Windows.DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel != null)
        {
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            _viewModel.OnDataReceived -= ViewModel_OnDataReceived;
        }

        _viewModel = e.NewValue as SignalMonitorViewModel;

        if (_viewModel != null)
        {
            _viewModel.PropertyChanged += ViewModel_PropertyChanged;
            _viewModel.OnDataReceived += ViewModel_OnDataReceived;

            _liveView = new CollectionViewSource { Source = _viewModel.LiveNetworks }.View;
            _liveView.Filter = item => item is SelectableNetwork n && _viewModel.MatchesSearch(n);

            var historyCvs = new CollectionViewSource { Source = _viewModel.Networks };
            _historyView = historyCvs.View;
            _historyView.SortDescriptions.Add(
                new SortDescription(nameof(SelectableNetwork.LastSeen), ListSortDirection.Descending));
            _historyView.Filter = item => item is SelectableNetwork n && _viewModel.MatchesSearch(n);

            LiveListView.ItemsSource = _liveView;
            HistoryDataGrid.ItemsSource = _historyView;
            _ = _viewModel.LoadHistoryAsync();
        }
    }

    private void ViewModel_OnDataReceived(MeasurementBatch batch)
    {
        if (_viewModel == null) return;

        foreach (var m in batch.Measurements)
        {
            if (m.IsDuplicate && _series.ContainsKey(m.Bssid)) continue;
            var ts = m.Timestamp?.ToDateTimeOffset().LocalDateTime ?? DateTime.Now;
            if (!_series.TryGetValue(m.Bssid, out var pts))
            {
                pts = new List<(double, double)>(MaxPointsPerAp);
                _series[m.Bssid] = pts;
            }
            pts.Add((ts.ToOADate(), m.RssiDbm));
            if (pts.Count > MaxPointsPerAp)
                pts.RemoveAt(0);
        }

        if (!IsVisible || !_viewModel.IsChartVisible) return;
        if ((DateTimeOffset.UtcNow - _lastChartRefresh).TotalMilliseconds < 400)
            return;
        _lastChartRefresh = DateTimeOffset.UtcNow;

        RefreshRssiPlot();
    }

    private void RefreshRssiPlot()
    {
        if (_viewModel == null) return;

        var targets = _viewModel.LiveNetworks
            .Where(n => n.IsSelected && _series.ContainsKey(n.Bssid))
            .OrderByDescending(n => n.LatestRssi)
            .Take(MaxPlottedAps)
            .ToList();

        RssiPlot.Plot.Clear();
        foreach (var n in targets)
        {
            var pts = _series[n.Bssid];
            if (pts.Count < 2) continue;
            var xs = pts.Select(p => p.X).ToArray();
            var ys = pts.Select(p => p.Y).ToArray();
            var sig = RssiPlot.Plot.Add.Scatter(xs, ys);
            sig.LegendText = n.Ssid.Length > 18 ? n.Ssid[..17] + "…" : n.Ssid;
            sig.LineWidth = 1.8f;
            sig.MarkerSize = 2.5f;
            sig.Color = Color.FromHex(n.ChartColorHex);
        }

        RssiPlot.Plot.ShowLegend(Alignment.UpperRight);
        RssiPlot.Plot.Axes.DateTimeTicksBottom();
        RssiPlot.Plot.Axes.Bottom.TickLabelStyle.ForeColor = ChartThemeHelper.AxisFg;
        if (targets.Any(t => _series[t.Bssid].Count >= 2))
            RssiPlot.Plot.Axes.AutoScaleX();
        else
        {
            var now = DateTime.Now;
            RssiPlot.Plot.Axes.SetLimitsX(now.AddSeconds(-60).ToOADate(), now.ToOADate());
        }
        RssiPlot.Plot.Axes.SetLimitsY(-100, -20);
        RssiPlot.Refresh();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SignalMonitorViewModel.SearchText)
            or nameof(SignalMonitorViewModel.ShowActiveOnly))
        {
            _liveView?.Refresh();
            _historyView?.Refresh();
        }
    }

    private void OnRate50Clicked(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_viewModel != null) _viewModel.SampleIntervalMs = 50;
    }

    private void OnRate100Clicked(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_viewModel != null) _viewModel.SampleIntervalMs = 100;
    }
}
