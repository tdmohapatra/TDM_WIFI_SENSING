using ScottPlot;

namespace StarSensing.Dashboard.Services;

/// <summary>Applies the unified Option B dark command-center palette to ScottPlot controls.</summary>
public static class ChartThemeHelper
{
    public static readonly Color FigureBg = Color.FromHex("#070B14");
    public static readonly Color DataBg = Color.FromHex("#0E1525");
    public static readonly Color GridLine = Color.FromHex("#1D2B4A");
    public static readonly Color AxisFg = Color.FromHex("#94A3B8");
    public static readonly Color TitleFg = Color.FromHex("#F1F5F9");
    public static readonly Color NeonCyan = Color.FromHex("#00F0D0");

    public static void ApplyDarkTheme(Plot plot)
    {
        plot.FigureBackground.Color = FigureBg;
        plot.DataBackground.Color = DataBg;
        plot.Axes.Color(AxisFg);
        plot.Grid.MajorLineColor = GridLine;
        plot.Grid.MinorLineColor = Color.FromHex("#131E33");
        plot.Axes.Title.Label.ForeColor = TitleFg;
        plot.Axes.Title.Label.FontSize = 13;
        plot.Axes.Title.Label.Bold = true;
        plot.Axes.Left.Label.ForeColor = AxisFg;
        plot.Axes.Left.Label.FontSize = 11;
        plot.Axes.Bottom.Label.ForeColor = AxisFg;
        plot.Axes.Bottom.Label.FontSize = 11;
        plot.Axes.Left.TickLabelStyle.ForeColor = AxisFg;
        plot.Axes.Bottom.TickLabelStyle.ForeColor = AxisFg;
        plot.Legend.BackgroundColor = Color.FromHex("#162038");
        plot.Legend.FontColor = TitleFg;
        plot.Legend.OutlineColor = Color.FromHex("#223152");
    }
}
