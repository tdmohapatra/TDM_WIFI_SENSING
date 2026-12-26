using System.Windows;
using System.Windows.Controls;
using StarSensing.Dashboard.Services;

namespace StarSensing.Dashboard.Views
{
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();

            // Global click sound for every button in the app.
            AddHandler(Button.ClickEvent, new RoutedEventHandler(OnAnyButtonClick), true);
            Closed += (_, _) =>
            {
                LiveSensingViewControl.Cleanup();
                DigitalTwinViewControl.Cleanup();
                (DataContext as IDisposable)?.Dispose();
            };
        }

        private void OnAnyButtonClick(object sender, RoutedEventArgs e) => SoundService.Click();

        private void OnNavRadioChecked(object sender, RoutedEventArgs e)
        {
            if (DataContext is not ViewModels.MainViewModel vm || sender is not RadioButton rb)
                return;

            var tag = rb.Tag?.ToString() ?? "";
            var parts = tag.Split('|');
            if (parts.Length >= 1 && int.TryParse(parts[0], out var idx))
            {
                Services.NetworkIntel.NetworkIntelSection? section = null;
                if (parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]) &&
                    Enum.TryParse<Services.NetworkIntel.NetworkIntelSection>(parts[1], ignoreCase: true, out var parsed))
                {
                    section = parsed;
                }
                string? label = parts.Length >= 3 ? parts[2] : null;
                vm.NavigateTo(idx, section, label);
            }
        }
    }
}
