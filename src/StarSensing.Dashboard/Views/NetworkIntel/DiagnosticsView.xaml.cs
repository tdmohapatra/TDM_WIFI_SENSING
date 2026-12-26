using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using StarSensing.Dashboard.Services.NetworkIntel;
using StarSensing.Dashboard.ViewModels;

namespace StarSensing.Dashboard.Views.NetworkIntel;

public partial class DiagnosticsView : UserControl
{
    private NetworkIntelViewModel? _vm;

    public DiagnosticsView()
    {
        InitializeComponent();
        DataContextChanged += OnDc;
        IsVisibleChanged += (_, _) => UpdateSection();
    }

    private void OnDc(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null) _vm.PropertyChanged -= OnProp;
        _vm = e.NewValue as NetworkIntelViewModel;
        if (_vm != null) { _vm.PropertyChanged += OnProp; UpdateSection(); }
    }

    private void OnProp(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NetworkIntelViewModel.ActiveSection)) UpdateSection();
    }

    private void UpdateSection()
    {
        if (_vm == null) return;
        var s = _vm.ActiveSection;
        TroublePanel.Visibility = s == NetworkIntelSection.SmartTroubleshooting ? Visibility.Visible : Visibility.Collapsed;
        AiPanel.Visibility = s == NetworkIntelSection.AiDiagnostics ? Visibility.Visible : Visibility.Collapsed;
        OutagePanel.Visibility = s == NetworkIntelSection.OutagePatternAnalysis ? Visibility.Visible : Visibility.Collapsed;
        HistoryPanel.Visibility = s == NetworkIntelSection.NetworkHistory ? Visibility.Visible : Visibility.Collapsed;

        TitleText.Text = s switch
        {
            NetworkIntelSection.AiDiagnostics => "AI DIAGNOSTICS (HEURISTIC ENGINE)",
            NetworkIntelSection.OutagePatternAnalysis => "OUTAGE PATTERN ANALYSIS",
            NetworkIntelSection.NetworkHistory => "NETWORK HISTORY",
            _ => "SMART TROUBLESHOOTING"
        };
    }

    private void OnExportHistoryClick(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var dlg = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = $"network_history_{DateTime.Now:yyyyMMdd_HHmm}.csv" };
        if (dlg.ShowDialog() == true)
            _vm.ExportHistoryCsv(dlg.FileName);
    }
}
