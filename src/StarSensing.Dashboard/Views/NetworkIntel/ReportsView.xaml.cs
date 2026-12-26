using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using StarSensing.Dashboard.ViewModels;

namespace StarSensing.Dashboard.Views.NetworkIntel;

public partial class ReportsView : UserControl
{
    public ReportsView() => InitializeComponent();

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not NetworkIntelViewModel vm) return;
        var dlg = new SaveFileDialog { Filter = "Markdown (*.md)|*.md", FileName = $"star_sensing_report_{DateTime.Now:yyyyMMdd_HHmm}.md" };
        if (dlg.ShowDialog() == true)
            vm.SaveReportMarkdown(dlg.FileName);
    }
}
