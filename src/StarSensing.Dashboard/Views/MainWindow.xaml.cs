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
            if (DataContext is ViewModels.MainViewModel vm &&
                sender is RadioButton rb &&
                int.TryParse(rb.Tag?.ToString(), out var idx))
            {
                vm.SelectedTabIndex = idx;
            }
        }
    }
}
