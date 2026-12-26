using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using StarSensing.Dashboard.Services.NetworkIntel;
using StarSensing.Dashboard.ViewModels;

namespace StarSensing.Dashboard.Views.NetworkIntel;

public partial class IntelSettingsView : UserControl
{
    private NetworkIntelViewModel? _vm;

    public IntelSettingsView()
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
        MonitoringPanel.Visibility = s == NetworkIntelSection.MonitoringSettings ? Visibility.Visible : Visibility.Collapsed;
        AlertCfgPanel.Visibility = s == NetworkIntelSection.AlertConfiguration ? Visibility.Visible : Visibility.Collapsed;
        DataMgmtPanel.Visibility = s == NetworkIntelSection.DataManagement ? Visibility.Visible : Visibility.Collapsed;
        TitleText.Text = s switch
        {
            NetworkIntelSection.AlertConfiguration => "ALERT CONFIGURATION",
            NetworkIntelSection.DataManagement => "DATA MANAGEMENT",
            _ => "MONITORING SETTINGS"
        };
    }

    private void OnExportAllJsonClick(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var dlg = new SaveFileDialog { Filter = "JSON (*.json)|*.json", FileName = $"star_sensing_netintel_{DateTime.Now:yyyyMMdd_HHmm}.json" };
        if (dlg.ShowDialog() == true)
            _vm.ExportAllJson(dlg.FileName);
    }
}
