using System.Windows;
using System.Windows.Controls;
using StarSensing.Dashboard.ViewModels;

namespace StarSensing.Dashboard.Views;

public partial class NetworkOpsView : UserControl
{
    private NetworkOpsViewModel? _vm;
    private bool _syncing;

    public NetworkOpsView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (_vm != null) _vm.PasswordLoadedToForm -= OnPasswordLoaded;
            _vm = e.NewValue as NetworkOpsViewModel;
            if (_vm != null) _vm.PasswordLoadedToForm += OnPasswordLoaded;
        };
    }

    private void OnPasswordLoaded(string pwd)
    {
        Dispatcher.Invoke(() =>
        {
            _syncing = true;
            try { PasswordBox.Password = pwd ?? ""; }
            finally { _syncing = false; }
        });
    }

    private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        if (DataContext is NetworkOpsViewModel vm && sender is PasswordBox box)
            vm.Password = box.Password;
    }
}
