using System.Windows.Controls;
using System.Windows.Threading;
using SkiaSharp;
using StarSensing.Core.Protos;
using StarSensing.Dashboard.Models;
using StarSensing.Dashboard.ViewModels;

namespace StarSensing.Dashboard.Views;

public partial class RadarView : UserControl
{
    private RadarViewModel? _viewModel;
    private readonly Dictionary<string, double> _varianceByBssid = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SKRect> _labelRects = new();
    private float _sweepAngle;
    private readonly DispatcherTimer _timer;
    private readonly SKFont _fontLabel = new(SKTypeface.Default, 10.5f);
    private readonly SKFont _fontBold = new(SKTypeface.Default, 11.5f) { Embolden = true };

    public RadarView()
    {
        InitializeComponent();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += (_, _) =>
        {
            if (!IsVisible) return;
            _sweepAngle = (_sweepAngle + 2f) % 360f;
            SkiaCanvas.InvalidateVisual();
        };

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) _timer.Start();
            else _timer.Stop();
        };

        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, System.Windows.DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel != null)
            _viewModel.OnStateReceived -= ViewModel_OnStateReceived;

        _viewModel = e.NewValue as RadarViewModel;
        if (_viewModel != null)
            _viewModel.OnStateReceived += ViewModel_OnStateReceived;
    }

    private void ViewModel_OnStateReceived(EnvironmentStateMsg state)
    {
        Dispatcher.Invoke(() =>
        {
            foreach (var s in state.Signals)
                _varianceByBssid[s.Bssid] = s.Variance;
        });
    }

    private void OnPaintSurface(object sender, SkiaSharp.Views.Desktop.SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        float width = e.Info.Width;
        float height = e.Info.Height;
        float cx = width / 2f;
        float cy = height / 2f;
        float radius = MathF.Min(cx, cy) - 38f;
        if (radius < 20f) return;

        canvas.Clear(SKColor.Parse("#070B14"));
        _labelRects.Clear();

        DrawGrid(canvas, cx, cy, radius);
        DrawSweep(canvas, cx, cy, radius);
        DrawBlips(canvas, cx, cy, radius);
    }

    private void DrawGrid(SKCanvas canvas, float cx, float cy, float radius)
    {
        using var ringPaint = new SKPaint
        {
            Color = SKColor.Parse("#223152"),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.2f,
            IsAntialias = true
        };
        using var labelPaint = new SKPaint { Color = SKColor.Parse("#64748B"), IsAntialias = true };
        using var cardPaint = new SKPaint { Color = SKColor.Parse("#00F0D0"), IsAntialias = true };

        for (int ring = 1; ring <= 4; ring++)
        {
            float r = radius * (ring / 4f);
            canvas.DrawCircle(cx, cy, r, ringPaint);
            int rssi = -20 - (ring - 1) * 20;
            // Place ring labels along the 45° NE diagonal so they never collide with N (0°) or E (90°).
            float diag = r * 0.707f;
            canvas.DrawText($"{rssi} dBm", cx + diag + 4, cy - diag - 3, SKTextAlign.Left, _fontLabel, labelPaint);
        }

        canvas.DrawLine(cx, cy - radius, cx, cy + radius, ringPaint);
        canvas.DrawLine(cx - radius, cy, cx + radius, cy, ringPaint);
        float d = radius * 0.707f;
        using var diagPaint = new SKPaint { Color = SKColor.Parse("#162038"), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
        canvas.DrawLine(cx - d, cy - d, cx + d, cy + d, diagPaint);
        canvas.DrawLine(cx + d, cy - d, cx - d, cy + d, diagPaint);

        // Compass cardinal markers (0° = N, 90° = E clockwise).
        canvas.DrawText("N (0°)", cx, cy - radius - 10, SKTextAlign.Center, _fontBold, cardPaint);
        canvas.DrawText("S (180°)", cx, cy + radius + 18, SKTextAlign.Center, _fontLabel, labelPaint);
        canvas.DrawText("E (90°)", cx + radius + 10, cy + 4, SKTextAlign.Left, _fontLabel, labelPaint);
        canvas.DrawText("W (270°)", cx - radius - 10, cy + 4, SKTextAlign.Right, _fontLabel, labelPaint);
    }

    private void DrawSweep(SKCanvas canvas, float cx, float cy, float radius)
    {
        // Sweep angle in compass convention: 0° = N (-90° screen), clockwise.
        float screenAngle = (_sweepAngle - 90f + 360f) % 360f;
        const float sweepWidth = 52f;
        float startStop = Math.Max(0f, (screenAngle - sweepWidth) / 360f);
        float endStop = Math.Clamp(screenAngle / 360f, 0f, 1f);

        using var shader = SKShader.CreateSweepGradient(
            new SKPoint(cx, cy),
            [
                SKColor.Parse("#00F0D0").WithAlpha(0),
                SKColor.Parse("#00F0D0").WithAlpha(0),
                SKColor.Parse("#00F0D0").WithAlpha(135),
                SKColor.Parse("#00F0D0").WithAlpha(0),
            ],
            [0f, startStop, endStop, 1f]
        );
        using var sweepPaint = new SKPaint { Shader = shader, Style = SKPaintStyle.Fill, IsAntialias = true };
        canvas.DrawCircle(cx, cy, radius, sweepPaint);

        float leadRad = screenAngle * MathF.PI / 180f;
        using var linePaint = new SKPaint { Color = SKColor.Parse("#00F0D0").WithAlpha(220), StrokeWidth = 2f, IsAntialias = true };
        canvas.DrawLine(cx, cy, cx + radius * MathF.Cos(leadRad), cy + radius * MathF.Sin(leadRad), linePaint);
    }

    private void DrawBlips(SKCanvas canvas, float cx, float cy, float radius)
    {
        if (_viewModel == null) return;
        bool showLabels = _viewModel.ShowLabels;
        string? selectedBssid = _viewModel.SelectedNetwork?.Bssid;

        using var labelPaint = new SKPaint { Color = SKColor.Parse("#F1F5F9"), IsAntialias = true };

        foreach (var net in _viewModel.StrongestTargets)
        {
            // Deterministic calibrated bearing (or FNV-1a fallback) — NEVER randomized GetHashCode().
            float blipDeg = (float)net.BearingDegrees;
            bool calibrated = net.BearingSource is "manual" or "compass" or "location";
            float screenRad = (blipDeg - 90f) * MathF.PI / 180f;

            float rssiClamped = Math.Clamp(net.LatestRssi, -100f, -20f);
            float dist = 1f - (rssiClamped + 100f) / 80f;
            float r = radius * dist;

            float px = cx + r * MathF.Cos(screenRad);
            float py = cy + r * MathF.Sin(screenRad);

            float diff = Math.Abs(blipDeg - _sweepAngle) % 360f;
            if (diff > 180f) diff = 360f - diff;
            float glow = diff < 60f ? 1f - diff / 60f : 0f;

            SKColor blipColor = rssiClamped > -50
                ? SKColor.Parse("#00F0D0")
                : rssiClamped > -70
                    ? SKColor.Parse("#F97316")
                    : SKColor.Parse("#EF4444");

            _varianceByBssid.TryGetValue(net.Bssid, out double variance);
            float dotR = 4.5f + (float)Math.Min(7.0, variance);

            bool isSelected = string.Equals(net.Bssid, selectedBssid, StringComparison.OrdinalIgnoreCase);
            using var blipPaint = new SKPaint { Color = blipColor.WithAlpha((byte)(100 + glow * 155)), IsAntialias = true };
            canvas.DrawCircle(px, py, dotR, blipPaint);

            if (calibrated || isSelected)
            {
                using var ringPaint = new SKPaint
                {
                    Color = isSelected ? SKColors.White : SKColor.Parse("#22C55E"),
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = isSelected ? 2f : 1.3f,
                    IsAntialias = true
                };
                canvas.DrawCircle(px, py, dotR + 3.5f, ringPaint);
            }

            if (showLabels || isSelected)
            {
                string name = string.IsNullOrWhiteSpace(net.Ssid) ? net.Bssid[..Math.Min(8, net.Bssid.Length)] : net.Ssid;
                if (name.Length > 18) name = name[..17] + "…";
                if (TryPlaceLabel(name, px + dotR + 5f, py + 4f, out var lp))
                {
                    labelPaint.Color = isSelected ? SKColor.Parse("#00F0D0") : SKColor.Parse("#F1F5F9").WithAlpha((byte)(145 + glow * 110));
                    canvas.DrawText(name, lp.X, lp.Y, SKTextAlign.Left, isSelected ? _fontBold : _fontLabel, labelPaint);
                }
            }
        }

        using var centerPaint = new SKPaint { Color = SKColor.Parse("#00F0D0"), IsAntialias = true };
        canvas.DrawCircle(cx, cy, 4.5f, centerPaint);
        using var youPaint = new SKPaint { Color = SKColor.Parse("#F1F5F9"), IsAntialias = true };
        canvas.DrawText("YOU", cx + 8f, cy - 8f, SKTextAlign.Left, _fontBold, youPaint);
    }

    private bool TryPlaceLabel(string txt, float x, float y, out SKPoint pos)
    {
        float w = _fontLabel.MeasureText(txt);
        float h = _fontLabel.Size + 4f;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            float oy = y + attempt * h;
            var rect = SKRect.Create(x - 2f, oy - h, w + 4f, h);
            bool hit = false;
            foreach (var r in _labelRects)
            {
                if (rect.Left < r.Right && rect.Right > r.Left && rect.Top < r.Bottom && rect.Bottom > r.Top)
                { hit = true; break; }
            }
            if (!hit) { _labelRects.Add(rect); pos = new SKPoint(x, oy); return true; }
        }
        pos = default;
        return false;
    }
}
