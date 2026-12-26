using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using StarSensing.Dashboard.Services.NetworkIntel;
using StarSensing.Dashboard.ViewModels;

namespace StarSensing.Dashboard.Views.NetworkIntel;

public partial class SecurityAlertsView : UserControl
{
    private NetworkIntelViewModel? _vm;

    public SecurityAlertsView()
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
        SecurityPanel.Visibility = s == NetworkIntelSection.WiFiSecurityMonitor ? Visibility.Visible : Visibility.Collapsed;
        ActiveAlertsPanel.Visibility = s == NetworkIntelSection.RealTimeAlerts ? Visibility.Visible : Visibility.Collapsed;
        AlertHistoryPanel.Visibility = s == NetworkIntelSection.AlertHistory ? Visibility.Visible : Visibility.Collapsed;
        TitleText.Text = s switch
        {
            NetworkIntelSection.RealTimeAlerts => "REAL-TIME ALERTS",
            NetworkIntelSection.AlertHistory => "ALERT HISTORY",
            _ => "WI-FI SECURITY MONITOR"
        };
    }

    private void OnExportAlertsClick(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var dlg = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = $"network_alerts_{DateTime.Now:yyyyMMdd_HHmm}.csv" };
        if (dlg.ShowDialog() == true)
            _vm.ExportAlertsCsv(dlg.FileName);
    }
}
