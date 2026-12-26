using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SkiaSharp;
using SkiaSharp.Views.Desktop;

namespace StarSensing.Dashboard.Views.NetworkIntel;

/// <summary>
/// Interactive visual guide explaining STAR_SENSING theory, equations, architecture pipeline,
/// and creator signature (TD MOHAPATRA).
/// </summary>
public partial class HowItWorksView : UserControl
{
    private readonly DispatcherTimer _animTimer;
    private float _phase;
    private double _testRssi = -65.0;
    private double _testExp = 2.7;
    private double _testBearing = 45.0;

    public HowItWorksView()
    {
        InitializeComponent();
        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _animTimer.Tick += (_, _) =>
        {
            if (!IsVisible) return;
            _phase = (_phase + 0.018f) % 1f;
            PipelineCanvas.InvalidateVisual();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { _animTimer.Start(); UpdateCalc(); }
            else _animTimer.Stop();
        };
        Loaded += (_, _) => UpdateCalc();
    }

    private void OnCalcChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateCalc();

    private void UpdateCalc()
    {
        if (RssiSlider == null || ExpSlider == null || BearingSlider == null || CalcResultText == null) return;
        _testRssi = RssiSlider.Value;
        _testExp = ExpSlider.Value;
        _testBearing = BearingSlider.Value;

        double dist = Math.Pow(10.0, (-40.0 - _testRssi) / (10.0 * _testExp));
        double rad = _testBearing * Math.PI / 180.0;
        double east = dist * Math.Sin(rad);
        double north = dist * Math.Cos(rad);

        RssiValText.Text = $"{_testRssi:F0} dBm";
        ExpValText.Text = $"{_testExp:F1}";
        BearingValText.Text = $"{_testBearing:F0}°";
        CalcResultText.Text = $"Est. Distance ≈ {dist:F1} m  ·  East = {east:+0.0;-0.0;0.0} m  ·  North = {north:+0.0;-0.0;0.0} m  (ESTIMATED)";
        PathLossCanvas?.InvalidateVisual();
    }

    private void OnPaintPipeline(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        float w = e.Info.Width, h = e.Info.Height;
        canvas.Clear(SKColor.Parse("#070B14"));

        using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f };
        using var fontTitle = new SKFont(SKTypeface.Default, 11.5f) { Embolden = true };
        using var fontSub = new SKFont(SKTypeface.Default, 9.5f);
        using var txt = new SKPaint { IsAntialias = true };

        var nodes = new (float X, float Y, string Title, string Sub, string Hex)[]
        {
            (0.09f * w, 0.34f * h, "WI-FI RADIO", "0.2–0.5 Hz fresh", "#00F0D0"),
            (0.29f * w, 0.34f * h, "ENGINE (:5050)", ".NET 10 + Dedup", "#4C7DFF"),
            (0.51f * w, 0.22f * h, "PYTHON ML (:5051)", "DSP + A–Z Zones", "#A855F7"),
            (0.51f * w, 0.56f * h, "C# FALLBACK", "Rule-based safe", "#EAB308"),
            (0.73f * w, 0.34f * h, "SQL SERVER", "StarSensing DB", "#22C55E"),
            (0.91f * w, 0.48f * h, "DASHBOARD", "30 FPS UI · 32 Views", "#00F0D0"),
            (0.29f * w, 0.78f * h, "NETWORK PROBE", "ICMP / DNS / netsh", "#F97316"),
            (0.73f * w, 0.78f * h, "JSON STORE", "Network Intel Data", "#38BDF8"),
        };

        var links = new (int A, int B, string Hex)[]
        {
            (0, 1, "#00F0D0"), (1, 2, "#A855F7"), (1, 3, "#EAB308"),
            (2, 4, "#22C55E"), (3, 4, "#EAB308"), (4, 5, "#00F0D0"),
            (1, 5, "#4C7DFF"), (6, 7, "#F97316"), (7, 5, "#38BDF8")
        };

        float bw = Math.Clamp(w * 0.145f, 118f, 168f);
        float bh = 50f;

        foreach (var (a, b, hex) in links)
        {
            var p0 = new SKPoint(nodes[a].X, nodes[a].Y);
            var p1 = new SKPoint(nodes[b].X, nodes[b].Y);
            var col = SKColor.Parse(hex);
            stroke.Color = col.WithAlpha(85);
            stroke.StrokeWidth = 1.6f;
            canvas.DrawLine(p0, p1, stroke);

            // Animated data pulse dot
            float t = (_phase + (a * 0.17f)) % 1f;
            var dot = new SKPoint(p0.X + (p1.X - p0.X) * t, p0.Y + (p1.Y - p0.Y) * t);
            fill.Color = col.WithAlpha(90);
            canvas.DrawCircle(dot, 6.5f, fill);
            fill.Color = col;
            canvas.DrawCircle(dot, 3.0f, fill);
        }

        foreach (var n in nodes)
        {
            var rect = SKRect.Create(n.X - bw * 0.5f, n.Y - bh * 0.5f, bw, bh);
            fill.Color = SKColor.Parse("#0E1525");
            canvas.DrawRoundRect(rect, 7f, 7f, fill);
            stroke.Color = SKColor.Parse(n.Hex);
            stroke.StrokeWidth = 1.5f;
            canvas.DrawRoundRect(rect, 7f, 7f, stroke);

            txt.Color = SKColor.Parse("#F1F5F9");
            canvas.DrawText(n.Title, n.X, n.Y - 3f, SKTextAlign.Center, fontTitle, txt);
            txt.Color = SKColor.Parse("#94A3B8");
            canvas.DrawText(n.Sub, n.X, n.Y + 13f, SKTextAlign.Center, fontSub, txt);
        }
    }

    private void OnPaintPathLoss(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        float w = e.Info.Width, h = e.Info.Height;
        canvas.Clear(SKColor.Parse("#070B14"));

        float padL = 44f, padR = 18f, padT = 28f, padB = 34f;
        float pw = Math.Max(40f, w - padL - padR);
        float ph = Math.Max(40f, h - padT - padB);
        float maxDist = 50f;

        using var grid = new SKPaint { Color = SKColor.Parse("#1A2642"), StrokeWidth = 1f, IsAntialias = true };
        using var curve = new SKPaint { Color = SKColor.Parse("#00F0D0"), StrokeWidth = 2.4f, Style = SKPaintStyle.Stroke, IsAntialias = true };
        using var fill = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, 9.5f);
        using var titleFont = new SKFont(SKTypeface.Default, 11f) { Embolden = true };
        using var txt = new SKPaint { Color = SKColor.Parse("#94A3B8"), IsAntialias = true };

        txt.Color = SKColor.Parse("#F1F5F9");
        canvas.DrawText($"Path-Loss Curve (n = {_testExp:F1}, P₀ = −40 dBm)", padL, 18f, SKTextAlign.Left, titleFont, txt);

        for (int i = 0; i <= 4; i++)
        {
            float gy = padT + ph * (i / 4f);
            canvas.DrawLine(padL, gy, padL + pw, gy, grid);
            float dVal = maxDist * (1f - i / 4f);
            txt.Color = SKColor.Parse("#64748B");
            canvas.DrawText($"{dVal:F0}m", padL - 6f, gy + 3f, SKTextAlign.Right, font, txt);
        }

        using var path = new SKPath();
        for (int i = 0; i <= 65; i++)
        {
            double rssi = -30.0 - i;
            double d = Math.Min(maxDist, Math.Pow(10.0, (-40.0 - rssi) / (10.0 * _testExp)));
            float x = padL + (float)(i / 65.0) * pw;
            float y = padT + ph - (float)(d / maxDist) * ph;
            if (i == 0) path.MoveTo(x, y); else path.LineTo(x, y);
        }
        canvas.DrawPath(path, curve);

        // Plot live slider point
        double curDist = Math.Min(maxDist, Math.Pow(10.0, (-40.0 - _testRssi) / (10.0 * _testExp)));
        float px = padL + (float)((-30.0 - _testRssi) / 65.0) * pw;
        float py = padT + ph - (float)(curDist / maxDist) * ph;
        fill.Color = SKColor.Parse("#F97316").WithAlpha(80);
        canvas.DrawCircle(px, py, 11f, fill);
        fill.Color = SKColor.Parse("#F97316");
        canvas.DrawCircle(px, py, 4.5f, fill);

        txt.Color = SKColor.Parse("#64748B");
        canvas.DrawText("−30 dBm (Near)", padL, h - 12f, SKTextAlign.Left, font, txt);
        canvas.DrawText("−95 dBm (Far)", padL + pw, h - 12f, SKTextAlign.Right, font, txt);
    }

    private void OnPaintSignature(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        float w = e.Info.Width, h = e.Info.Height;
        canvas.Clear(SKColor.Parse("#070B14"));

        // Subtle baseline rule
        using var line = new SKPaint { Color = SKColor.Parse("#1F354D"), StrokeWidth = 1f, IsAntialias = true };
        canvas.DrawLine(20f, h - 18f, w - 20f, h - 18f, line);

        // Crisp calligraphic cyan signature flourish for "TD Mohapatra"
        using var sigGlow = new SKPaint
        {
            Color = SKColor.Parse("#00F0D0").WithAlpha(55),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 6f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true
        };
        using var sigPen = new SKPaint
        {
            Color = SKColor.Parse("#00F0D0"),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2.2f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true
        };

        using var p = new SKPath();
        // Stylized "T"
        p.MoveTo(26f, 24f); p.CubicTo(48f, 18f, 68f, 16f, 84f, 20f);
        p.MoveTo(56f, 20f); p.CubicTo(52f, 36f, 48f, 50f, 44f, 62f);
        // Stylized "D"
        p.MoveTo(78f, 56f); p.CubicTo(84f, 40f, 88f, 24f, 88f, 22f);
        p.CubicTo(106f, 20f, 114f, 44f, 82f, 58f);
        // Flowing "Mohapatra" ribbon + flourish underline
        p.MoveTo(118f, 56f);
        p.CubicTo(126f, 24f, 134f, 54f, 140f, 42f);
        p.CubicTo(146f, 30f, 152f, 56f, 162f, 46f);
        p.CubicTo(170f, 38f, 178f, 56f, 186f, 42f);
        p.CubicTo(192f, 28f, 198f, 58f, 208f, 44f);
        p.CubicTo(216f, 34f, 226f, 56f, 236f, 44f);
        p.CubicTo(244f, 36f, 256f, 56f, 270f, 46f);
        p.CubicTo(280f, 40f, 290f, 42f, 296f, 38f);
        // Underline sweep
        p.MoveTo(44f, 66f);
        p.CubicTo(110f, 60f, 210f, 62f, 292f, 58f);

        canvas.DrawPath(p, sigGlow);
        canvas.DrawPath(p, sigPen);

        using var captionFont = new SKFont(SKTypeface.Default, 8.5f);
        using var captionPaint = new SKPaint { Color = SKColor.Parse("#64748B"), IsAntialias = true };
        canvas.DrawText("DIGITALLY SIGNED · TD MOHAPATRA", w - 18f, h - 6f, SKTextAlign.Right, captionFont, captionPaint);
    }
}
