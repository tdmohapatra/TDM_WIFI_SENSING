using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ScottPlot.Plottables;
using SkiaSharp;
using StarSensing.Core.Protos;
using StarSensing.Dashboard.Models;
using StarSensing.Dashboard.Services;
using StarSensing.Dashboard.ViewModels;

namespace StarSensing.Dashboard.Views;

public partial class HeatmapView : UserControl
{
    private HeatmapViewModel? _viewModel;
    private readonly double[,] _channelGrid;
    private readonly double[,] _floorGrid;
    private readonly SKBitmap _heatBitmap;
    private SKImage? _heatImage;
    private static readonly SKSamplingOptions _heatSampling = new(SKFilterMode.Linear, SKMipmapMode.None);
    private bool _heatBitmapDirty = true;
    private Heatmap? _channelHeatmap;
    private const int Channels = 14;

    // 3D spatial camera
    private double _viewportMeters = HeatmapViewModel.DefaultViewportMeters;
    private float _yaw;
    private float _elev = 0.62f;
    private float _panPx;
    private float _panPy;
    private bool _orbiting;
    private bool _panning;
    private Point _lastDrag;
    private float _animPhase;
    private readonly List<SKRect> _labelRects = new();
    private float _probePhase;
    private bool _probeActive;
    private bool _spatialFullscreen;
    private string? _probeZoneId;
    private double _probeTargetDistM;
    private readonly DispatcherTimer _spatialTimer;

    // Cached reusable paints & effects (cuts per-frame Skia allocations)
    private readonly SKPaint _heatPaint = new() { IsAntialias = true };
    private readonly SKPathEffect _dashEffect = SKPathEffect.CreateDash([5f, 4f], 0);
    private readonly SKFont _hudFont = new(SKTypeface.Default, 10.5f);
    private readonly SKFont _labelFontBold = new(SKTypeface.Default, 10.5f) { Embolden = true };
    private readonly SKFont _labelFontSmall = new(SKTypeface.Default, 9.5f);

    private float UiScale => Math.Clamp((float)(HeatmapViewModel.DefaultViewportMeters / Math.Max(2.0, _viewportMeters)), 0.7f, 1.8f);

    public HeatmapView()
    {
        InitializeComponent();
        _channelGrid = new double[Channels, HeatmapViewModel.TimeSteps];
        _floorGrid = new double[HeatmapViewModel.FloorSize, HeatmapViewModel.FloorSize];
        _heatBitmap = new SKBitmap(HeatmapViewModel.FloorSize, HeatmapViewModel.FloorSize, SKColorType.Rgba8888, SKAlphaType.Premul);

        for (int r = 0; r < Channels; r++)
            for (int c = 0; c < HeatmapViewModel.TimeSteps; c++)
                _channelGrid[r, c] = -100;

        ChartThemeHelper.ApplyDarkTheme(ChannelPlot.Plot);
        _channelHeatmap = ChannelPlot.Plot.Add.Heatmap(_channelGrid);
        _channelHeatmap.Colormap = new ScottPlot.Colormaps.Turbo();
        _channelHeatmap.ManualRange = new ScottPlot.Range(-100, -20);
        _channelHeatmap.FlipRows = true;
        var cb = ChannelPlot.Plot.Add.ColorBar(_channelHeatmap);
        cb.Label = "RSSI (dBm)";
        cb.LabelStyle.ForeColor = ChartThemeHelper.AxisFg;
        cb.Axis.TickLabelStyle.ForeColor = ChartThemeHelper.AxisFg;
        ChannelPlot.Plot.Title("2.4 GHz Channel Waterfall (RSSI dBm)");
        ChannelPlot.Plot.XLabel("Fresh Scan Index →");
        ChannelPlot.Plot.YLabel("Wi-Fi Channel");
        ChannelPlot.Plot.Axes.Left.SetTicks(
            Enumerable.Range(0, Channels).Select(i => (double)i).ToArray(),
            Enumerable.Range(1, Channels).Select(i => $"Ch {i}").ToArray());
        ChannelPlot.Refresh();

        _spatialTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _spatialTimer.Tick += (_, _) =>
        {
            if (!IsVisible || _viewModel?.SpatialMode != true) return;
            _animPhase = (_animPhase + 0.033f) % 1f;
            _viewModel.TickMotionTrails(0.033f);
            if (_probeActive)
            {
                _probePhase += 0.036f;
                if (_probePhase >= 1f)
                {
                    _probeActive = false;
                    _viewModel.ProbeStatus = _probeTargetDistM < 1.0
                        ? $"Echo @ {_probeTargetDistM * 100:F0} cm — zone locked"
                        : $"Echo @ {_probeTargetDistM:F2} m — zone locked";
                }
            }
            SpatialCanvas.InvalidateVisual();
        };

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _viewModel?.SpatialMode == true) _spatialTimer.Start();
            else _spatialTimer.Stop();
        };
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel != null)
        {
            _viewModel.OnDataReceived -= ViewModel_OnDataReceived;
            _viewModel.OnSpatialFrameReady -= ViewModel_OnSpatialFrame;
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            _viewModel.BlockZonesUpdated -= ViewModel_BlockZonesUpdated;
            _viewModel.ProbeFired -= ViewModel_ProbeFired;
            _viewModel.SpatialMemoryUpdated -= ViewModel_SpatialMemoryUpdated;
        }

        _viewModel = e.NewValue as HeatmapViewModel;
        if (_viewModel == null) return;

        _viewModel.OnDataReceived += ViewModel_OnDataReceived;
        _viewModel.OnSpatialFrameReady += ViewModel_OnSpatialFrame;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.BlockZonesUpdated += ViewModel_BlockZonesUpdated;
        _viewModel.ProbeFired += ViewModel_ProbeFired;
        _viewModel.SpatialMemoryUpdated += ViewModel_SpatialMemoryUpdated;
        _viewportMeters = _viewModel.ViewportMeters;
        _ = _viewModel.LoadHistoryAsync(InjectChannelRow);
        ApplyModeVisibility();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HeatmapViewModel.SpatialMode) or nameof(HeatmapViewModel.SelectedZoneId)
            or nameof(HeatmapViewModel.ViewportMeters) or nameof(HeatmapViewModel.ShowAps)
            or nameof(HeatmapViewModel.ShowZones) or nameof(HeatmapViewModel.ShowTrails)
            or nameof(HeatmapViewModel.ShowDisturbances) or nameof(HeatmapViewModel.ConfidenceThreshold))
        {
            if (e.PropertyName == nameof(HeatmapViewModel.ViewportMeters) && _viewModel != null)
                _viewportMeters = _viewModel.ViewportMeters;
            Dispatcher.Invoke(() =>
            {
                ApplyModeVisibility();
                if (IsVisible && _viewModel?.SpatialMode == true)
                    SpatialCanvas.InvalidateVisual();
            });
        }
    }

    private void ViewModel_ProbeFired() => Dispatcher.Invoke(() =>
    {
        if (_viewModel == null) return;
        _probeZoneId = _viewModel.ProbingZoneId;
        _probeTargetDistM = _viewModel.ProbeDistanceMeters;
        _probePhase = 0f;
        _probeActive = true;
        SpatialCanvas.InvalidateVisual();
    });

    private void ViewModel_SpatialMemoryUpdated() => Dispatcher.Invoke(() => { if (IsVisible) SpatialCanvas.InvalidateVisual(); });
    private void ViewModel_BlockZonesUpdated() => Dispatcher.Invoke(() => { if (IsVisible) SpatialCanvas.InvalidateVisual(); });

    private void ApplyModeVisibility()
    {
        bool spatial = _viewModel?.SpatialMode ?? false;
        ChannelPlot.Visibility = spatial ? Visibility.Collapsed : Visibility.Visible;
        SpatialPanel.Visibility = spatial ? Visibility.Visible : Visibility.Collapsed;
        bool showDetail = spatial && !_spatialFullscreen;
        ApListPanel.Visibility = showDetail ? Visibility.Visible : Visibility.Collapsed;
        DetailColumn.Width = showDetail ? new GridLength(280) : new GridLength(0);
        if (spatial && IsVisible) _spatialTimer.Start();
        else _spatialTimer.Stop();
    }

    private void OnToggleFullscreen(object sender, RoutedEventArgs e)
    {
        _spatialFullscreen = !_spatialFullscreen;
        FullscreenButton.Content = _spatialFullscreen ? "⛶ Exit Fullscreen" : "⛶ Fullscreen";
        ApplyModeVisibility();
        SpatialCanvas.InvalidateVisual();
    }

    private void OnChannelMode(object sender, RoutedEventArgs e)
    {
        if (_viewModel != null) _viewModel.SpatialMode = false;
    }

    private void OnSpatialMode(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        _viewModel.SpatialMode = true;
        _viewModel.SetSpatialFastStreamCommand.Execute(null);
    }

    private void OnZoomIn(object sender, RoutedEventArgs e) => SetViewport(_viewportMeters * 0.78);
    private void OnZoomOut(object sender, RoutedEventArgs e) => SetViewport(_viewportMeters * 1.28);

    private void OnZoomReset(object sender, RoutedEventArgs e)
    {
        _yaw = 0;
        _elev = 0.62f;
        _panPx = 0;
        _panPy = 0;
        SetViewport(HeatmapViewModel.DefaultViewportMeters);
    }

    private void SetViewport(double meters)
    {
        _viewportMeters = Math.Clamp(meters, HeatmapViewModel.MinViewportMeters, HeatmapViewModel.MaxViewportMeters);
        if (_viewModel != null)
            _viewModel.ViewportMeters = _viewportMeters;
        SpatialCanvas.InvalidateVisual();
    }

    private void OnSpatialMouseWheel(object sender, MouseWheelEventArgs e)
    {
        SetViewport(_viewportMeters * (e.Delta > 0 ? 0.88 : 1.14));
        e.Handled = true;
    }

    private void OnSpatialMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Check double-click reset BEFORE starting orbit drag so it is always reachable.
        if (e.ChangedButton == MouseButton.Left && e.ClickCount >= 2)
        {
            OnZoomReset(sender, e);
            e.Handled = true;
            return;
        }

        _lastDrag = e.GetPosition(SpatialCanvas);
        if (e.RightButton == MouseButtonState.Pressed || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            _panning = true;
            SpatialCanvas.CaptureMouse();
        }
        else if (e.LeftButton == MouseButtonState.Pressed)
        {
            _orbiting = true;
            SpatialCanvas.CaptureMouse();
        }
    }

    private void OnSpatialMouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(SpatialCanvas);
        if (_orbiting)
        {
            _yaw += (float)(p.X - _lastDrag.X) * 0.01f;
            _elev = Math.Clamp(_elev + (float)(p.Y - _lastDrag.Y) * 0.01f, 0.14f, 1.52f);
            _lastDrag = p;
            SpatialCanvas.InvalidateVisual();
        }
        else if (_panning)
        {
            _panPx += (float)(p.X - _lastDrag.X);
            _panPy += (float)(p.Y - _lastDrag.Y);
            _lastDrag = p;
            SpatialCanvas.InvalidateVisual();
        }
    }

    private void OnSpatialMouseUp(object sender, MouseButtonEventArgs e)
    {
        _orbiting = false;
        _panning = false;
        SpatialCanvas.ReleaseMouseCapture();
    }

    private void InjectChannelRow(int channel, double rssi)
    {
        if (channel < 1 || channel > 14) return;
        ShiftAndSet(_channelGrid, channel - 1, rssi);
        if (_viewModel?.SpatialMode == false && IsVisible)
        {
            _channelHeatmap?.Update();
            ChannelPlot.Refresh();
        }
    }

    private void ViewModel_OnDataReceived(MeasurementBatch batch)
    {
        // Only update & refresh ScottPlot when Channel mode is actually visible.
        if (_viewModel?.SpatialMode == true || !IsVisible) return;

        Dispatcher.Invoke(() =>
        {
            for (int r = 0; r < Channels; r++)
                for (int c = 0; c < HeatmapViewModel.TimeSteps - 1; c++)
                    _channelGrid[r, c] = _channelGrid[r, c + 1];
            for (int r = 0; r < Channels; r++)
                _channelGrid[r, HeatmapViewModel.TimeSteps - 1] = -100;

            foreach (var m in batch.Measurements)
            {
                if (m.Channel is >= 1 and <= 14)
                {
                    int row = m.Channel - 1;
                    if (m.RssiDbm > _channelGrid[row, HeatmapViewModel.TimeSteps - 1])
                        _channelGrid[row, HeatmapViewModel.TimeSteps - 1] = m.RssiDbm;
                }
            }
            _channelHeatmap?.Update();
            ChannelPlot.Refresh();
        });
    }

    private void ViewModel_OnSpatialFrame(double[,] frame)
    {
        Dispatcher.Invoke(() =>
        {
            int n = Math.Min(HeatmapViewModel.FloorSize, frame.GetLength(0));
            bool live = _viewModel?.TimeRange.IsLiveMode ?? true;
            for (int r = 0; r < n; r++)
            for (int c = 0; c < n; c++)
                _floorGrid[r, c] = live
                    ? _floorGrid[r, c] * 0.7 + frame[r, c] * 0.3
                    : frame[r, c];
            _heatBitmapDirty = true;
            if (IsVisible) SpatialCanvas.InvalidateVisual();
        });
    }

    private void RebuildHeatBitmap()
    {
        int n = HeatmapViewModel.FloorSize;
        double maxVal = 0.05;
        for (int r = 0; r < n; r++)
        for (int c = 0; c < n; c++)
            if (_floorGrid[r, c] > maxVal) maxVal = _floorGrid[r, c];

        for (int r = 0; r < n; r++)
        {
            // Flip Y so row 0 (south) maps to bottom of bitmap when drawn onto +north plane.
            int by = n - 1 - r;
            for (int c = 0; c < n; c++)
            {
                double v = _floorGrid[r, c];
                if (v < 0.03)
                {
                    _heatBitmap.SetPixel(c, by, SKColors.Transparent);
                    continue;
                }
                float t = (float)Math.Clamp(v / Math.Max(0.25, maxVal), 0, 1);
                byte alpha = (byte)Math.Clamp(t * 175f, 0, 175);
                _heatBitmap.SetPixel(c, by, ActivityColor(t).WithAlpha(alpha));
            }
        }
        _heatBitmap.NotifyPixelsChanged();
        _heatImage?.Dispose();
        _heatImage = SKImage.FromBitmap(_heatBitmap);
        _heatBitmapDirty = false;
    }

    private static void ShiftAndSet(double[,] grid, int row, double value)
    {
        int cols = grid.GetLength(1);
        for (int c = 0; c < cols - 1; c++)
            grid[row, c] = grid[row, c + 1];
        grid[row, cols - 1] = value;
    }

    private void OnPaintSpatial(object sender, SkiaSharp.Views.Desktop.SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        float w = e.Info.Width;
        float h = e.Info.Height;
        canvas.Clear(SKColor.Parse("#070B14"));
        _labelRects.Clear();

        float cx = w / 2f;
        float cy = h / 2f;
        float scale = Math.Min(w, h) * 0.44f;
        float ppm = scale / (float)_viewportMeters;
        float ui = UiScale;

        var (you, _) = Project3DWorld(0, 0, 0, cx, cy, ppm);
        // Reserve YOU marker + bottom legend strip so zone/hotspot labels never collide with them.
        _labelRects.Add(SKRect.Create(you.X - 24f, you.Y - 14f, 48f, 42f));
        _labelRects.Add(SKRect.Create(0, h - 52f, w, 52f));

        DrawGround3D(canvas, cx, cy, ppm, ui);
        DrawScanPulse3D(canvas, cx, cy, ppm, ui);
        DrawSmoothHeatSurface(canvas, cx, cy, ppm);

        if (_viewModel?.ShowDisturbances ?? true)
            DrawDisturbances3D(canvas, cx, cy, ppm, ui);

        if (_viewModel?.ShowTrails ?? true)
            DrawMotionTrails3D(canvas, cx, cy, ppm, ui);

        DrawCommonHotspots3D(canvas, cx, cy, ppm, ui);

        if (_viewModel?.ShowZones ?? true)
            DrawBlockZones3D(canvas, cx, cy, ppm, ui);

        if (_viewModel?.ShowAps ?? true)
            DrawSignalProbes(canvas, cx, cy, ppm, ui, you);

        DrawYou3D(canvas, you, ui);
        DrawCompass3D(canvas, cx, cy, ppm, ui);
        DrawLegend3D(canvas, w, h);
    }

    private (SKPoint Pt, float Depth) Project3DWorld(float worldX, float worldZ, float heightM, float cx, float cy, float ppm)
    {
        float cyaw = MathF.Cos(_yaw), syaw = MathF.Sin(_yaw);
        float xr = worldX * cyaw - worldZ * syaw;
        float zr = worldX * syaw + worldZ * cyaw;
        float se = MathF.Sin(_elev), ce = MathF.Cos(_elev);
        float sx = cx + _panPx + xr * ppm;
        float sy = cy + _panPy - (zr * se + heightM * ce) * ppm;
        float depth = zr * ce - heightM * se;
        return (new SKPoint(sx, sy), depth);
    }

    /// <summary>
    /// Converts normalized [0,1] coordinates back to TRUE physical meters using the FIXED
    /// calibration span (MaxViewportMeters = 50 m) so a 10.3 m zone sits on the 10.3 m ring!
    /// </summary>
    private static (float east, float north) NormToWorld(double nx, double ny)
    {
        float span = (float)(HeatmapViewModel.MaxViewportMeters * 2.0);
        return ((float)((nx - 0.5) * span), (float)((ny - 0.5) * span));
    }

    private bool TryPlaceLabel(SKFont font, string txt, float anchorX, float anchorY, SKTextAlign align, out SKPoint pos)
    {
        float width = font.MeasureText(txt);
        float lineH = font.Size + 5f;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            float oy = anchorY + attempt * lineH;
            float left = align switch
            {
                SKTextAlign.Center => anchorX - width / 2f,
                SKTextAlign.Right => anchorX - width,
                _ => anchorX
            };
            var rect = SKRect.Create(left - 3f, oy - lineH, width + 6f, lineH);
            bool overlap = false;
            foreach (var r in _labelRects)
            {
                if (rect.Left < r.Right && rect.Right > r.Left && rect.Top < r.Bottom && rect.Bottom > r.Top)
                { overlap = true; break; }
            }
            if (!overlap) { _labelRects.Add(rect); pos = new SKPoint(anchorX, oy); return true; }
        }
        pos = default;
        return false;
    }

    /// <summary>Single-draw-call affine projection of the 128×128 smooth offscreen heat bitmap onto the tilted 3D floor.</summary>
    private void DrawSmoothHeatSurface(SKCanvas canvas, float cx, float cy, float ppm)
    {
        if (_heatBitmapDirty || _heatImage == null) RebuildHeatBitmap();

        float maxM = (float)HeatmapViewModel.MaxViewportMeters;
        float n = HeatmapViewModel.FloorSize;

        canvas.Save();
        // Exact affine basis mapping bitmap (0,0)=NW(-maxM,+maxM), (n,0)=NE(+maxM,+maxM), (0,n)=SW(-maxM,-maxM).
        var pNW = Project3DWorld(-maxM, +maxM, 0, cx, cy, ppm).Pt;
        var pNE = Project3DWorld(+maxM, +maxM, 0, cx, cy, ppm).Pt;
        var pSW = Project3DWorld(-maxM, -maxM, 0, cx, cy, ppm).Pt;
        var exact = new SKMatrix(
            (pNE.X - pNW.X) / n, (pSW.X - pNW.X) / n, pNW.X,
            (pNE.Y - pNW.Y) / n, (pSW.Y - pNW.Y) / n, pNW.Y,
            0, 0, 1);

        canvas.Concat(in exact);
        canvas.DrawImage(_heatImage, 0, 0, _heatSampling, _heatPaint);
        canvas.Restore();
    }

    private void DrawGround3D(SKCanvas canvas, float cx, float cy, float ppm, float ui)
    {
        using var ringPaint = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true };
        using var label = new SKPaint { Color = SKColor.Parse("#64748B"), IsAntialias = true };
        using var spokePaint = new SKPaint { Color = SKColor.Parse("#223152").WithAlpha(110), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };

        var (center, _) = Project3DWorld(0, 0, 0, cx, cy, ppm);
        double maxD = _viewportMeters * 1.05;
        double step = NiceDistanceStep(_viewportMeters);

        for (double d = step; d <= maxD; d += step)
        {
            float depthT = (float)Math.Clamp(d / maxD, 0, 1);
            ringPaint.Color = SKColor.Parse("#4C7DFF").WithAlpha((byte)(120 - depthT * 80));
            ringPaint.StrokeWidth = 1.4f - depthT * 0.5f;
            using var path = new SKPath();
            for (int i = 0; i <= 64; i++)
            {
                float a = i * MathF.PI * 2f / 64f;
                var (p, _) = Project3DWorld((float)(d * Math.Sin(a)), (float)(d * Math.Cos(a)), 0, cx, cy, ppm);
                if (i == 0) path.MoveTo(p); else path.LineTo(p);
            }
            canvas.DrawPath(path, ringPaint);
            var (lbl, _) = Project3DWorld(0, (float)d, 0, cx, cy, ppm);
            string txt = d < 1.0 ? $"{d * 100:F0}cm" : $"{d:0.##}m";
            canvas.DrawText(txt, lbl.X + 4, lbl.Y - 2, _labelFontSmall, label);
        }

        for (int k = 0; k < 8; k++)
        {
            var (edge, _) = Project3D(k * 45f, (float)_viewportMeters, 0, cx, cy, ppm);
            canvas.DrawLine(center, edge, spokePaint);
        }
    }

    private void DrawScanPulse3D(SKCanvas canvas, float cx, float cy, float ppm, float ui)
    {
        for (int i = 0; i < 2; i++)
        {
            float phase = (_animPhase * 0.5f + i * 0.5f) % 1f;
            float radius = phase * (float)_viewportMeters * 0.95f;
            if (radius < 0.05f) continue;

            using var wave = new SKPaint
            {
                Color = SKColor.Parse("#00F0D0").WithAlpha((byte)((1f - phase) * 55f)),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.4f,
                IsAntialias = true
            };
            using var path = new SKPath();
            for (int k = 0; k <= 64; k++)
            {
                float a = k * MathF.PI * 2f / 64f;
                var (p, _) = Project3DWorld(radius * MathF.Sin(a), radius * MathF.Cos(a), 0, cx, cy, ppm);
                if (k == 0) path.MoveTo(p); else path.LineTo(p);
            }
            path.Close();
            canvas.DrawPath(path, wave);
        }
    }

    private static void DrawConfidenceBars(SKCanvas canvas, float x, float y, double motionPct, double occPct)
    {
        const float barW = 48f, barH = 3f, gap = 4.5f;
        using var track = new SKPaint { Color = SKColor.Parse("#162038"), IsAntialias = true };
        using var motionFill = new SKPaint { Color = SKColor.Parse("#F97316"), IsAntialias = true };
        using var occFill = new SKPaint { Color = SKColor.Parse("#00F0D0"), IsAntialias = true };
        canvas.DrawRect(SKRect.Create(x, y, barW, barH), track);
        canvas.DrawRect(SKRect.Create(x, y, barW * (float)Math.Clamp(motionPct / 100.0, 0, 1), barH), motionFill);
        canvas.DrawRect(SKRect.Create(x, y + gap, barW, barH), track);
        canvas.DrawRect(SKRect.Create(x, y + gap, barW * (float)Math.Clamp(occPct / 100.0, 0, 1), barH), occFill);
    }

    private (SKPoint Pt, float Depth) Project3D(float bearingDeg, float radiusM, float heightM, float cx, float cy, float ppm)
    {
        var (east, north) = BearingStoreService.PolarToMeters(bearingDeg, radiusM);
        return Project3DWorld((float)east, (float)north, heightM, cx, cy, ppm);
    }

    private static double NiceDistanceStep(double viewportM)
    {
        if (viewportM <= 1) return 0.25;
        if (viewportM <= 4) return 1.0;
        if (viewportM <= 10) return 2.0;
        if (viewportM <= 25) return 5.0;
        return 10.0;
    }

    private void DrawMotionTrails3D(SKCanvas canvas, float cx, float cy, float ppm, float ui)
    {
        if (_viewModel == null) return;
        float maxAge = (float)Math.Max(5.0, _viewModel.TrailDurationSeconds);

        foreach (var group in _viewModel.MotionTrails.GroupBy(t => t.ZoneId))
        {
            var ordered = group.OrderBy(t => t.Sequence).ToList();
            SKPoint? prev = null;
            foreach (var trail in ordered)
            {
                float fade = Math.Clamp(1f - trail.Age / maxAge, 0, 1);
                if (fade <= 0.01f) continue;

                var (east, north) = NormToWorld(trail.NormalizedX, trail.NormalizedY);
                float h = (0.02f + trail.Strength * 0.14f) * (float)_viewportMeters;
                var (head, _) = Project3DWorld(east, north, h, cx, cy, ppm);

                SKColor lineColor = trail.IsObstacle
                    ? SKColor.Parse("#A855F7")
                    : trail.IsUncertain ? SKColor.Parse("#EAB308") : SKColor.Parse("#F97316");

                if (prev is SKPoint pPrev && (!trail.IsUncertain || trail.IsObstacle))
                {
                    using var link = new SKPaint
                    {
                        Color = lineColor.WithAlpha((byte)(fade * trail.Strength * 145)),
                        StrokeWidth = 2f,
                        IsAntialias = true,
                        StrokeCap = SKStrokeCap.Round,
                        PathEffect = trail.IsInferred ? _dashEffect : null
                    };
                    canvas.DrawLine(pPrev, head, link);
                }

                using var dot = new SKPaint { Color = lineColor.WithAlpha((byte)(fade * 210)), IsAntialias = true };
                canvas.DrawCircle(head, 2.2f + trail.Strength * 2.5f, dot);
                prev = head;
            }
        }
    }

    private void DrawDisturbances3D(SKCanvas canvas, float cx, float cy, float ppm, float ui)
    {
        if (_viewModel == null || _viewModel.ActiveDisturbances.Count == 0) return;
        using var text = new SKPaint { Color = SKColor.Parse("#E9D5FF"), IsAntialias = true };

        foreach (var d in _viewModel.ActiveDisturbances)
        {
            var (east, north) = NormToWorld(d.X, d.Y);
            var (basePt, _) = Project3DWorld(east, north, 0, cx, cy, ppm);
            var (topPt, _) = Project3DWorld(east, north, (float)(0.04 + d.Score * 0.12) * (float)_viewportMeters, cx, cy, ppm);
            SKColor purple = SKColor.Parse("#A855F7");

            using var ring = new SKPaint
            {
                Color = purple.WithAlpha((byte)Math.Clamp(95 + d.Score * 140, 95, 225)),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2f,
                IsAntialias = true,
                PathEffect = _dashEffect
            };
            canvas.DrawCircle(basePt, 12f + (float)d.Score * 18f, ring);
            using var stem = new SKPaint { Color = purple.WithAlpha(150), StrokeWidth = 1.5f, IsAntialias = true, PathEffect = _dashEffect };
            canvas.DrawLine(basePt, topPt, stem);

            string lbl = $"{d.Label} ({d.AttenuationDb:F1} dB)";
            if (TryPlaceLabel(_labelFontSmall, lbl, topPt.X + 8, topPt.Y, SKTextAlign.Left, out var lp))
                canvas.DrawText(lbl, lp.X, lp.Y, SKTextAlign.Left, _labelFontSmall, text);
        }
    }

    private void DrawCommonHotspots3D(SKCanvas canvas, float cx, float cy, float ppm, float ui)
    {
        if (_viewModel == null) return;
        using var text = new SKPaint { Color = SKColor.Parse("#CBD5E1"), IsAntialias = true };

        foreach (var spot in _viewModel.CommonHotspots.OrderByDescending(s => s.Score).Take(6))
        {
            var (east, north) = NormToWorld(spot.NormalizedX, spot.NormalizedY);
            var (basePt, _) = Project3DWorld(east, north, 0, cx, cy, ppm);
            bool motion = spot.Kind == SpatialHotspotKind.Motion;
            SKColor col = motion ? SKColor.Parse("#4C7DFF") : SKColor.Parse("#A855F7");

            using var ring = new SKPaint
            {
                Color = col.WithAlpha(140),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.4f,
                IsAntialias = true,
                PathEffect = _dashEffect
            };
            float r = 7f + (float)spot.Score * 10f;
            canvas.DrawCircle(basePt, r, ring);

            string label = $"{spot.DistanceLabel} · {spot.HitCount}×";
            if (TryPlaceLabel(_labelFontSmall, label, basePt.X + r + 5, basePt.Y + 3, SKTextAlign.Left, out var lp))
                canvas.DrawText(label, lp.X, lp.Y, SKTextAlign.Left, _labelFontSmall, text);
        }
    }

    private void DrawBlockZones3D(SKCanvas canvas, float cx, float cy, float ppm, float ui)
    {
        if (_viewModel == null) return;
        string? selected = _viewModel.SelectedZoneId;
        using var zoneText = new SKPaint { Color = SKColor.Parse("#F1F5F9"), IsAntialias = true };
        double minPct = _viewModel.ConfidenceThreshold * 100.0;

        foreach (var zone in _viewModel.BlockZones.OrderBy(z => z.MotionPct))
        {
            if (zone.MotionPct < minPct && zone.OccupancyPct < minPct) continue;
            var (east, north) = NormToWorld(zone.NormalizedX, zone.NormalizedY);
            float motion = (float)Math.Clamp(zone.MotionPct / 100.0, 0, 1);
            float occ = (float)Math.Clamp(zone.OccupancyPct / 100.0, 0, 1);
            float footprint = MathF.Max(0.4f, (float)(zone.RadiusNorm * HeatmapViewModel.MaxViewportMeters * 0.25));
            float colH = (0.06f + motion * 0.35f) * (float)_viewportMeters;
            bool isSel = string.Equals(zone.ZoneId, selected, StringComparison.OrdinalIgnoreCase);

            DrawColumn3D(canvas, east, north, footprint, colH, motion, isSel, zone.IsUncertain, cx, cy, ppm);

            var (top, _) = Project3DWorld(east, north, colH + 0.05f * (float)_viewportMeters, cx, cy, ppm);
            string tag = zone.IsUncertain ? " [UNCERTAIN]" : "";
            string label = $"{zone.Name}{tag} · {zone.DistanceLabel} · {zone.BearingDeg:F0}°";
            if (TryPlaceLabel(_labelFontBold, label, top.X + 10, top.Y, SKTextAlign.Left, out var lp))
            {
                using var leader = new SKPaint { Color = SKColor.Parse("#64748B").WithAlpha(120), StrokeWidth = 1f, IsAntialias = true };
                canvas.DrawLine(top, new SKPoint(lp.X - 3, lp.Y - 3), leader);
                canvas.DrawText(label, lp.X, lp.Y, SKTextAlign.Left, _labelFontBold, zoneText);
                DrawConfidenceBars(canvas, lp.X, lp.Y + 4f, zone.MotionPct, zone.OccupancyPct);
                _labelRects.Add(SKRect.Create(lp.X - 2f, lp.Y + 2f, 54f, 12f));
            }
        }
    }

    private void DrawColumn3D(SKCanvas canvas, float east, float north, float radius, float heightM,
        float motion, bool selected, bool isUncertain, float cx, float cy, float ppm)
    {
        var (basePt, _) = Project3DWorld(east, north, 0, cx, cy, ppm);
        var (topPt, _) = Project3DWorld(east, north, heightM, cx, cy, ppm);
        SKColor col = isUncertain ? SKColor.Parse("#EAB308") : ActivityColor(motion);

        // Translucent base halo (ellipse-projected ground ring).
        using var halo = new SKPaint { Color = col.WithAlpha(110), Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, IsAntialias = true, PathEffect = isUncertain ? _dashEffect : null };
        using var discPath = new SKPath();
        for (int i = 0; i <= 32; i++)
        {
            float a = i * MathF.PI * 2f / 32f;
            var (p, _) = Project3DWorld(east + radius * MathF.Sin(a), north + radius * MathF.Cos(a), 0, cx, cy, ppm);
            if (i == 0) discPath.MoveTo(p); else discPath.LineTo(p);
        }
        discPath.Close();
        canvas.DrawPath(discPath, halo);

        using var shaft = new SKPaint
        {
            Color = col.WithAlpha((byte)Math.Clamp(115 + motion * 130, 115, 245)),
            StrokeWidth = 8f + motion * 10f + (selected ? 3f : 0f),
            IsAntialias = true,
            StrokeCap = SKStrokeCap.Round
        };
        canvas.DrawLine(basePt, topPt, shaft);

        using var cap = new SKPaint { Color = SKColors.White.WithAlpha(220), IsAntialias = true };
        canvas.DrawCircle(topPt, selected ? 5f : 3.5f, cap);
    }

    private void DrawSignalProbes(SKCanvas canvas, float cx, float cy, float ppm, float ui, SKPoint you)
    {
        if (_viewModel == null || !_probeActive || string.IsNullOrEmpty(_probeZoneId)) return;
        var probeZone = _viewModel.BlockZones.FirstOrDefault(z =>
            string.Equals(z.ZoneId, _probeZoneId, StringComparison.OrdinalIgnoreCase));
        if (probeZone == null) return;

        var (pex, pn) = NormToWorld(probeZone.NormalizedX, probeZone.NormalizedY);
        var (end, _) = Project3DWorld(pex, pn, 0.04f * (float)_viewportMeters, cx, cy, ppm);
        float t = Math.Clamp(_probePhase, 0, 1);
        var probePt = new SKPoint(you.X + (end.X - you.X) * t, you.Y + (end.Y - you.Y) * t);

        using var beamDash = SKPathEffect.CreateDash([8f, 6f], _animPhase * 40f);
        using var beam = new SKPaint
        {
            Color = SKColor.Parse("#00F0D0").WithAlpha(200),
            StrokeWidth = 2.5f,
            IsAntialias = true,
            PathEffect = beamDash
        };
        canvas.DrawLine(you, end, beam);
        using var dot = new SKPaint { Color = SKColor.Parse("#00F0D0"), IsAntialias = true };
        canvas.DrawCircle(probePt, 5f, dot);
    }

    private void DrawYou3D(SKCanvas canvas, SKPoint you, float ui)
    {
        using var glow = new SKPaint { Color = SKColor.Parse("#00F0D0").WithAlpha(65), IsAntialias = true };
        using var core = new SKPaint { Color = SKColor.Parse("#00F0D0"), IsAntialias = true };
        using var ring = new SKPaint { Color = SKColors.White.WithAlpha(210), Style = SKPaintStyle.Stroke, StrokeWidth = 2f, IsAntialias = true };
        using var text = new SKPaint { Color = SKColor.Parse("#F1F5F9"), IsAntialias = true };

        canvas.DrawCircle(you, 16f + 4f * MathF.Sin(_animPhase * MathF.PI * 2f), glow);
        canvas.DrawCircle(you, 6.5f, core);
        canvas.DrawCircle(you, 11f, ring);
        canvas.DrawText("YOU", you.X, you.Y + 23f, SKTextAlign.Center, _labelFontBold, text);
    }

    private void DrawCompass3D(SKCanvas canvas, float cx, float cy, float ppm, float ui)
    {
        using var paint = new SKPaint { Color = SKColor.Parse("#00F0D0"), IsAntialias = true };
        var (n, _) = Project3D(0, (float)_viewportMeters * 1.06f, 0, cx, cy, ppm);
        canvas.DrawText("N", n.X, n.Y - 6, SKTextAlign.Center, _labelFontBold, paint);
    }

    private void DrawLegend3D(SKCanvas canvas, float w, float h)
    {
        using var text = new SKPaint { Color = SKColor.Parse("#94A3B8"), IsAntialias = true };
        using var accent = new SKPaint { Color = SKColor.Parse("#F97316"), IsAntialias = true };
        using var bg = new SKPaint { Color = SKColor.Parse("#070B14").WithAlpha(245), IsAntialias = true };
        using var divider = new SKPaint { Color = SKColor.Parse("#1A2642"), StrokeWidth = 1f };
        string range = _viewportMeters < 1.0 ? $"{_viewportMeters * 100:F0} cm" : $"{_viewportMeters:F1} m";

        canvas.DrawRect(SKRect.Create(0, h - 48f, w, 48f), bg);
        canvas.DrawLine(0, h - 48f, w, h - 48f, divider);
        canvas.DrawText(
            $"Spatial 3D (true meter scale · ±{range} · 30 FPS render) · Drag=orbit · Shift/Right=pan · Wheel=zoom · Double-click=reset",
            12, h - 29f, SKTextAlign.Left, _hudFont, text);
        canvas.DrawText(
            $"Green=stable · Cyan=sensing · Yellow=uncertain · Orange/Red=activity · Purple=RF disturbance  |  {_viewModel?.ModelHealthText}",
            12, h - 11f, SKTextAlign.Left, _hudFont, accent);
    }

    private static SKColor ActivityColor(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        if (t < 0.25f) return Lerp(SKColor.Parse("#22C55E"), SKColor.Parse("#00F0D0"), t / 0.25f);
        if (t < 0.55f) return Lerp(SKColor.Parse("#EAB308"), SKColor.Parse("#F97316"), (t - 0.25f) / 0.30f);
        return Lerp(SKColor.Parse("#F97316"), SKColor.Parse("#EF4444"), (t - 0.55f) / 0.45f);
    }

    private static SKColor Lerp(SKColor a, SKColor b, float t) => new(
        (byte)(a.Red + (b.Red - a.Red) * t),
        (byte)(a.Green + (b.Green - a.Green) * t),
        (byte)(a.Blue + (b.Blue - a.Blue) * t), 255);
}
