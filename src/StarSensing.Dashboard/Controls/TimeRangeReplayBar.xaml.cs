using System.Windows;
using System.Windows.Controls;
using StarSensing.Dashboard.Services;

namespace StarSensing.Dashboard.Controls;

public partial class TimeRangeReplayBar : UserControl
{
    public TimeRangeReplayBar() => InitializeComponent();

    private TimeRangeService? GetTimeRange() =>
        DataContext?.GetType().GetProperty("TimeRange")?.GetValue(DataContext) as TimeRangeService;

    private HistoricalTimelineService? GetTimeline() =>
        DataContext?.GetType().GetProperty("Timeline")?.GetValue(DataContext) as HistoricalTimelineService;

    private void OnLiveClick(object sender, RoutedEventArgs e)
    {
        GetTimeRange()?.SetLiveCommand.Execute(null);
        var tl = GetTimeline();
        if (tl != null) _ = tl.ReloadAsync();
    }

    private void OnHistoryClick(object sender, RoutedEventArgs e)
    {
        GetTimeRange()?.SetHistoricalCommand.Execute(null);
        var tl = GetTimeline();
        if (tl != null) _ = tl.ReloadAsync();
    }

    private void OnRange5m(object sender, RoutedEventArgs e) => GetTimeRange()?.SetRange5mCommand.Execute(null);
    private void OnRange15m(object sender, RoutedEventArgs e) => GetTimeRange()?.SetRange15mCommand.Execute(null);
    private void OnRange30m(object sender, RoutedEventArgs e) => GetTimeRange()?.SetRange30mCommand.Execute(null);
    private void OnRange1h(object sender, RoutedEventArgs e) => GetTimeRange()?.SetRange1hCommand.Execute(null);
    private void OnRange24h(object sender, RoutedEventArgs e) => GetTimeRange()?.SetRange24hCommand.Execute(null);

    private void OnPlayClick(object sender, RoutedEventArgs e)
    {
        var tl = GetTimeline();
        if (tl != null) _ = tl.PlayCommand.ExecuteAsync(null);
    }

    private void OnPauseClick(object sender, RoutedEventArgs e) => GetTimeline()?.PauseCommand.Execute(null);
    private void OnStopClick(object sender, RoutedEventArgs e) => GetTimeline()?.StopCommand.Execute(null);

    private void OnReloadClick(object sender, RoutedEventArgs e)
    {
        var tl = GetTimeline();
        if (tl != null) _ = tl.ReloadAsync();
    }
}
