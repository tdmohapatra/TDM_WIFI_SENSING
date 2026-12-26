using System.Windows.Controls;
using ScottPlot;
using SkiaSharp;
using StarSensing.Core.Protos;
using StarSensing.Dashboard.Services;
using StarSensing.Dashboard.ViewModels;

namespace StarSensing.Dashboard.Views;

public partial class MotionView : UserControl
{
    private MotionViewModel? _viewModel;
    private double _confidence;

    public MotionView()
    {
        InitializeComponent();
        SetupTimeline();
        DataContextChanged += OnDataContextChanged;
    }

    private void SetupTimeline()
    {
        TimelinePlot.Plot.Axes.DateTimeTicksBottom();
        ChartThemeHelper.ApplyDarkTheme(TimelinePlot.Plot);
        TimelinePlot.Plot.Title("RF Disturbance Timeline (%)");
        TimelinePlot.Plot.YLabel("%");
        var now = DateTime.Now;
        TimelinePlot.Plot.Axes.SetLimitsX(now.AddSeconds(-60).ToOADate(), now.ToOADate());
        TimelinePlot.Plot.Axes.SetLimitsY(0, 100);
        TimelinePlot.Refresh();
    }

    private void OnDataContextChanged(object sender, System.Windows.DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel != null)
        {
            _viewModel.OnStateReceived -= ViewModel_OnStateReceived;
            _viewModel.OnReplayConfidence -= ViewModel_OnReplayConfidence;
            _viewModel.OnTimelineSeriesReady -= ViewModel_OnTimelineSeriesReady;
        }

        _viewModel = e.NewValue as MotionViewModel;
        if (_viewModel != null)
        {
            _viewModel.OnStateReceived += ViewModel_OnStateReceived;
            _viewModel.OnReplayConfidence += ViewModel_OnReplayConfidence;
            _viewModel.OnTimelineSeriesReady += ViewModel_OnTimelineSeriesReady;
        }
    }

    private void ViewModel_OnStateReceived(EnvironmentStateMsg state)
    {
        _confidence = (_viewModel?.MotionConfidence ?? state.MotionConfidence) * 100.0;
        if (IsVisible) GaugeCanvas.InvalidateVisual();
    }

    private void ViewModel_OnReplayConfidence(double confidence)
    {
        _confidence = confidence * 100.0;
        if (IsVisible) GaugeCanvas.InvalidateVisual();
    }

    private void ViewModel_OnTimelineSeriesReady(IReadOnlyList<(DateTimeOffset Time, double Confidence)> series)
    {
        if (!IsVisible || series.Count == 0) return;

        Dispatcher.Invoke(() =>
        {
            TimelinePlot.Plot.Clear();
            var xs = series.Select(p => p.Time.LocalDateTime.ToOADate()).ToArray();
            var ys = series.Select(p => p.Confidence * 100.0).ToArray();
            var line = TimelinePlot.Plot.Add.Scatter(xs, ys);
            line.Color = ChartThemeHelper.NeonCyan;
            line.LineWidth = 2.2f;
            line.MarkerSize = 3f;
            line.FillY = true;
            line.FillYColor = ChartThemeHelper.NeonCyan.WithAlpha(35);
            TimelinePlot.Plot.Axes.DateTimeTicksBottom();
            TimelinePlot.Plot.Axes.Bottom.TickLabelStyle.ForeColor = ChartThemeHelper.AxisFg;
            TimelinePlot.Plot.Axes.AutoScaleX();
            TimelinePlot.Plot.Axes.SetLimitsY(0, 100);
            TimelinePlot.Plot.Title(_viewModel?.IsReplayMode == true
                ? "RF Disturbance (SQL Replay)"
                : "RF Disturbance (Live Stream)");
            TimelinePlot.Refresh();
        });
    }

    private void OnPaintGauge(object sender, SkiaSharp.Views.Desktop.SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        float w = e.Info.Width;
        float h = e.Info.Height;
        canvas.Clear(SKColor.Parse("#0E1525"));

        float cx = w / 2f;
        float cy = h / 2f * 1.06f;
        float r = MathF.Min(w, h) * 0.39f;

        DrawGaugeBackground(canvas, cx, cy, r);
        DrawGaugeArc(canvas, cx, cy, r);
        DrawGaugeCenter(canvas, cx, cy, r);
    }

    private static void DrawGaugeBackground(SKCanvas canvas, float cx, float cy, float r)
    {
        const float startDeg = 145f, spanDeg = 250f;
        using var bgPaint = new SKPaint
        {
            Color = SKColor.Parse("#162038"),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 18f,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true
        };
        canvas.DrawArc(new SKRect(cx - r, cy - r, cx + r, cy + r), startDeg, spanDeg, false, bgPaint);

        using var tickPaint = new SKPaint { Color = SKColor.Parse("#223152"), StrokeWidth = 2f, IsAntialias = true };
        using var tickFont = new SKFont(SKTypeface.Default, 11f);
        using var tickLabel = new SKPaint { Color = SKColor.Parse("#64748B"), IsAntialias = true };

        for (int pct = 0; pct <= 100; pct += 5)
        {
            float angle = (startDeg + pct / 100f * spanDeg) * MathF.PI / 180f;
            if (pct % 10 == 0)
                canvas.DrawLine(cx + (r - 22f) * MathF.Cos(angle), cy + (r - 22f) * MathF.Sin(angle),
                                cx + (r - 10f) * MathF.Cos(angle), cy + (r - 10f) * MathF.Sin(angle), tickPaint);
            if (pct % 25 == 0)
                canvas.DrawText($"{pct}", cx + (r - 36f) * MathF.Cos(angle), cy + (r - 36f) * MathF.Sin(angle) + 4f,
                    SKTextAlign.Center, tickFont, tickLabel);
        }
    }

    private void DrawGaugeArc(SKCanvas canvas, float cx, float cy, float r)
    {
        const float startDeg = 145f, spanDeg = 250f;
        float pct = (float)Math.Clamp(_confidence, 0, 100);
        SKColor arcColor = pct < 25 ? SKColor.Parse("#22C55E")
            : pct < 50 ? SKColor.Parse("#EAB308")
            : pct < 75 ? SKColor.Parse("#F97316")
            : SKColor.Parse("#EF4444");

        using var arcPaint = new SKPaint
        {
            Color = arcColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 18f,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true
        };
        if (pct > 0.5f)
            canvas.DrawArc(new SKRect(cx - r, cy - r, cx + r, cy + r), startDeg, pct / 100f * spanDeg, false, arcPaint);

        float lead = (startDeg + pct / 100f * spanDeg) * MathF.PI / 180f;
        using var dotPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        canvas.DrawCircle(cx + r * MathF.Cos(lead), cy + r * MathF.Sin(lead), 5f, dotPaint);
    }

    private void DrawGaugeCenter(SKCanvas canvas, float cx, float cy, float r)
    {
        float pct = (float)Math.Clamp(_confidence, 0, 100);
        SKColor valueColor = pct < 25 ? SKColor.Parse("#22C55E")
            : pct < 50 ? SKColor.Parse("#EAB308")
            : pct < 75 ? SKColor.Parse("#F97316")
            : SKColor.Parse("#EF4444");

        using var bigFont = new SKFont(SKTypeface.Default, r * 0.42f) { Embolden = true };
        using var bigPaint = new SKPaint { Color = valueColor, IsAntialias = true };
        canvas.DrawText($"{pct:F0}%", cx, cy, SKTextAlign.Center, bigFont, bigPaint);

        using var subFont = new SKFont(SKTypeface.Default, Math.Max(11f, r * 0.14f));
        using var subPaint = new SKPaint { Color = SKColor.Parse("#94A3B8"), IsAntialias = true };
        canvas.DrawText("RF DISTURBANCE", cx, cy + r * 0.24f, SKTextAlign.Center, subFont, subPaint);
    }
}
