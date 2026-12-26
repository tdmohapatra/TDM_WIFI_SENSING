using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using StarSensing.Dashboard.Models;
using StarSensing.Dashboard.Services;
using StarSensing.Dashboard.ViewModels;

namespace StarSensing.Dashboard.Views;

/// <summary>
/// SkiaSharp 3D viewport for the unified STAR_SENSING V3.5 Live Sensing Command Center.
/// Target render rate: ~30 FPS when visible (paused when inactive). Rendering FPS ≠ RF scan rate.
/// </summary>
public partial class LiveSensingView : UserControl
{
    private LiveSensingViewModel? _vm;
    private readonly DispatcherTimer _renderTimer;
    private readonly SKBitmap _surfaceBitmap;
    private SKImage? _surfaceImage;
    private bool _surfaceDirty = true;
    private bool _wasWide = true;
    private bool _disposed;

    // 3D orthographic camera state
    private double _viewportMeters = LiveSensingViewModel.DefaultViewportMeters;
    private float _yaw;
    private float _elev = 0.64f;
    private float _panPx;
    private float _panPy;
    private float _animPhase;

    // Interaction state
    private bool _orbiting;
    private bool _panning;
    private Point _dragStart;
    private Point _lastDrag;
    private Point _hoverPos;
    private bool _pointerInside;
    private string? _hoveredApBssid;
    private string? _hoveredZoneId;
    private readonly List<SKRect> _labelRects = new(32);
    private readonly List<(string Bssid, SKPoint Pt)> _apScreenPts = new(24);
    private readonly List<(string ZoneId, SKPoint BasePt, SKPoint TopPt)> _zoneScreenPts = new(26);

    // Cached native Skia drawing resources (zero per-frame allocations)
    private static readonly SKSamplingOptions _linearSampling = new(SKFilterMode.Linear, SKMipmapMode.None);
    private static readonly SKColor _bgObsidian = SKColor.Parse("#070B14");
    private static readonly SKColor _bgCenter = SKColor.Parse("#0C1628");
    private static readonly SKColor _cyan = SKColor.Parse("#00F0D0");
    private static readonly SKColor _blue = SKColor.Parse("#4C7DFF");
    private static readonly SKColor _green = SKColor.Parse("#22C55E");
    private static readonly SKColor _yellow = SKColor.Parse("#EAB308");
    private static readonly SKColor _orange = SKColor.Parse("#F97316");
    private static readonly SKColor _red = SKColor.Parse("#EF4444");
    private static readonly SKColor _purple = SKColor.Parse("#A855F7");
    private static readonly SKColor _textPrimary = SKColor.Parse("#F1F5F9");
    private static readonly SKColor _textSecondary = SKColor.Parse("#94A3B8");
    private static readonly SKColor _textMuted = SKColor.Parse("#64748B");
    private static readonly SKColor _gridStroke = SKColor.Parse("#223152");

    private readonly SKPaint _surfacePaint = new() { IsAntialias = true };
    private readonly SKPaint _strokePaint = new() { Style = SKPaintStyle.Stroke, IsAntialias = true };
    private readonly SKPaint _fillPaint = new() { Style = SKPaintStyle.Fill, IsAntialias = true };
    private readonly SKPaint _textPaint = new() { IsAntialias = true };
    private readonly SKPaint _bgPaint = new() { IsAntialias = false };
    private readonly SKPathEffect _dashEffect = SKPathEffect.CreateDash([5f, 4f], 0);
    private readonly SKPathEffect _rayDashEffect = SKPathEffect.CreateDash([4f, 6f], 0);
    private readonly SKPathEffect _seqDashEffect = SKPathEffect.CreateDash([8f, 6f], 0);
    private readonly SKFont _fontTitle = new(SKTypeface.Default, 11f) { Embolden = true };
    private readonly SKFont _fontLabel = new(SKTypeface.Default, 10f);
    private readonly SKFont _fontSmall = new(SKTypeface.Default, 9.5f);
    private readonly SKPath _reusablePath = new();
    private SKShader? _bgShader;
    private float _lastShaderW;
    private float _lastShaderH;

    public LiveSensingView()
    {
        InitializeComponent();
        _surfaceBitmap = new SKBitmap(
            LiveSensingViewModel.FloorSize,
            LiveSensingViewModel.FloorSize,
            SKColorType.Rgba8888,
            SKAlphaType.Premul);

        _renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _renderTimer.Tick += OnRenderTick;

        IsVisibleChanged += (_, _) => UpdateTimerState();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null)
        {
            _vm.SurfaceUpdated -= OnSurfaceUpdated;
            _vm.SceneUpdated -= OnSceneUpdated;
            _vm.CameraResetRequested -= OnCameraReset;
            _vm.CameraFitRequested -= OnCameraFit;
        }

        _vm = e.NewValue as LiveSensingViewModel;
        if (_vm == null) return;

        _vm.SurfaceUpdated += OnSurfaceUpdated;
        _vm.SceneUpdated += OnSceneUpdated;
        _vm.CameraResetRequested += OnCameraReset;
        _vm.CameraFitRequested += OnCameraFit;
        _viewportMeters = _vm.ViewportMeters;
        _surfaceDirty = true;
        UpdateTimerState();
    }

    private void UpdateTimerState()
    {
        if (_disposed) { _renderTimer.Stop(); return; }
        if (IsVisible && _vm != null)
        {
            if (!_renderTimer.IsEnabled) _renderTimer.Start();
            LiveCanvas.InvalidateVisual();
        }
        else
        {
            _renderTimer.Stop();
        }
    }

    private void OnRenderTick(object? sender, EventArgs e)
    {
        if (!IsVisible || _vm == null || _disposed) return;
        _animPhase = (_animPhase + 0.033f) % 1f;
        _vm.TickTrails(0.033f);
        LiveCanvas.InvalidateVisual();
    }

    private void OnSurfaceUpdated() => _surfaceDirty = true;
    private void OnSceneUpdated() { if (IsVisible && !_disposed) LiveCanvas.InvalidateVisual(); }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_vm == null || e.NewSize.Width <= 0) return;
        // Auto-collapse right intelligence panel when crossing below compact breakpoint (1366x768).
        bool isWide = e.NewSize.Width >= 1190;
        if (isWide != _wasWide)
        {
            _wasWide = isWide;
            _vm.IsIntelPanelExpanded = isWide;
        }
    }

    private void OnZoomIn(object sender, RoutedEventArgs e) => SetViewport(_viewportMeters * 0.78);
    private void OnZoomOut(object sender, RoutedEventArgs e) => SetViewport(_viewportMeters * 1.28);

    private void OnCameraReset()
    {
        _yaw = 0f;
        _elev = 0.64f;
        _panPx = 0f;
        _panPy = 0f;
        SetViewport(LiveSensingViewModel.DefaultViewportMeters);
    }

    private void OnCameraFit()
    {
        if (_vm == null) { OnCameraReset(); return; }
        double maxDist = 8.0;
        foreach (var ap in _vm.VisibleAps)
            if (ap.DistanceMeters > maxDist) maxDist = ap.DistanceMeters;
        foreach (var z in _vm.ActiveZones)
            if (z.DistanceMeters > maxDist) maxDist = z.DistanceMeters;
        _yaw = 0f;
        _elev = 0.66f;
        _panPx = 0f;
        _panPy = 0f;
        SetViewport(Math.Clamp(maxDist * 1.15, 6.0, LiveSensingViewModel.MaxViewportMeters));
    }

    private void SetViewport(double meters)
    {
        _viewportMeters = Math.Clamp(meters, LiveSensingViewModel.MinViewportMeters, LiveSensingViewModel.MaxViewportMeters);
        if (_vm != null) _vm.ViewportMeters = _viewportMeters;
        LiveCanvas.InvalidateVisual();
    }

    // ── Mouse Interaction (Orbit / Pan / Zoom / Click Select / Hover Tooltip) ──
    private void OnCanvasMouseWheel(object sender, MouseWheelEventArgs e)
    {
        SetViewport(_viewportMeters * (e.Delta > 0 ? 0.88 : 1.14));
        e.Handled = true;
    }

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Check double-click reset/fit BEFORE starting drag so it is always reachable.
        if (e.ChangedButton == MouseButton.Left && e.ClickCount >= 2)
        {
            OnCameraFit();
            e.Handled = true;
            return;
        }

        _dragStart = e.GetPosition(LiveCanvas);
        _lastDrag = _dragStart;
        if (e.RightButton == MouseButtonState.Pressed || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            _panning = true;
            LiveCanvas.CaptureMouse();
        }
        else if (e.LeftButton == MouseButtonState.Pressed)
        {
            _orbiting = true;
            LiveCanvas.CaptureMouse();
        }
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(LiveCanvas);
        _hoverPos = p;
        _pointerInside = true;

        if (_orbiting)
        {
            _yaw += (float)(p.X - _lastDrag.X) * 0.01f;
            _elev = Math.Clamp(_elev + (float)(p.Y - _lastDrag.Y) * 0.01f, 0.14f, 1.52f);
            _lastDrag = p;
            LiveCanvas.InvalidateVisual();
            return;
        }
        if (_panning)
        {
            _panPx += (float)(p.X - _lastDrag.X);
            _panPy += (float)(p.Y - _lastDrag.Y);
            _lastDrag = p;
            LiveCanvas.InvalidateVisual();
            return;
        }

        UpdateHoverTarget((float)p.X, (float)p.Y);
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        var p = e.GetPosition(LiveCanvas);
        double dx = p.X - _dragStart.X, dy = p.Y - _dragStart.Y;
        double moved = Math.Sqrt(dx * dx + dy * dy);
        bool wasClick = _orbiting && moved < 5.0 && e.ChangedButton == MouseButton.Left;

        _orbiting = false;
        _panning = false;
        LiveCanvas.ReleaseMouseCapture();

        if (wasClick && _vm != null)
        {
            UpdateHoverTarget((float)p.X, (float)p.Y);
            if (!string.IsNullOrEmpty(_hoveredZoneId))
                _vm.SelectZone(_hoveredZoneId);
            else if (!string.IsNullOrEmpty(_hoveredApBssid))
                _vm.SelectAp(_hoveredApBssid);
            else
                _vm.ClearSelectionCommand.Execute(null);
            LiveCanvas.InvalidateVisual();
        }
    }

    private void OnCanvasMouseLeave(object sender, MouseEventArgs e)
    {
        _pointerInside = false;
        _hoveredApBssid = null;
        _hoveredZoneId = null;
    }

    private void UpdateHoverTarget(float mx, float my)
    {
        _hoveredZoneId = null;
        _hoveredApBssid = null;

        float bestDist = 20f;
        foreach (var (zoneId, basePt, topPt) in _zoneScreenPts)
        {
            float dTop = Dist(mx, my, topPt.X, topPt.Y);
            float dBase = Dist(mx, my, basePt.X, basePt.Y);
            float d = Math.Min(dTop, dBase);
            if (d < bestDist)
            {
                bestDist = d;
                _hoveredZoneId = zoneId;
            }
        }
        if (_hoveredZoneId != null) return;

        bestDist = 16f;
        foreach (var (bssid, pt) in _apScreenPts)
        {
            float d = Dist(mx, my, pt.X, pt.Y);
            if (d < bestDist)
            {
                bestDist = d;
                _hoveredApBssid = bssid;
            }
        }
    }

    // ── Surface Bitmap Rebuild (Only when new data/mode arrives) ──
    private void RebuildSurfaceBitmap()
    {
        if (_vm == null) return;
        int n = LiveSensingViewModel.FloorSize;
        var grid = _vm.SurfaceGrid;
        var mode = _vm.ActiveMode;

        double maxVal = 0.08;
        for (int r = 0; r < n; r++)
        for (int c = 0; c < n; c++)
            if (grid[r, c] > maxVal) maxVal = grid[r, c];

        for (int r = 0; r < n; r++)
        {
            int by = n - 1 - r;
            for (int c = 0; c < n; c++)
            {
                double v = grid[r, c];
                if (v < 0.03)
                {
                    _surfaceBitmap.SetPixel(c, by, SKColors.Transparent);
                    continue;
                }
                float t = (float)Math.Clamp(v / Math.Max(0.28, maxVal), 0, 1);
                byte alpha = (byte)Math.Clamp(t * 170f, 0, 170);
                SKColor col = mode switch
                {
                    LiveVisualizationMode.RfStrength => RfColor(t),
                    LiveVisualizationMode.Disturbances => _purple,
                    _ => ActivityColor(t)
                };
                _surfaceBitmap.SetPixel(c, by, col.WithAlpha(alpha));
            }
        }
        _surfaceBitmap.NotifyPixelsChanged();
        _surfaceImage?.Dispose();
        _surfaceImage = SKImage.FromBitmap(_surfaceBitmap);
        _surfaceDirty = false;
    }

    // ── Main 3D Render Entrypoint ──
    private void OnPaintLiveScene(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        float w = e.Info.Width;
        float h = e.Info.Height;
        if (w <= 2 || h <= 2) return;

        DrawBackdrop(canvas, w, h);
        _labelRects.Clear();
        _apScreenPts.Clear();
        _zoneScreenPts.Clear();

        if (_vm == null) return;

        float cx = w * 0.5f;
        float cy = h * 0.5f;
        float scale = Math.Min(w, h) * 0.43f;
        float ppm = scale / (float)_viewportMeters;
        var mode = _vm.ActiveMode;

        var (you, _) = Project3DWorld(0, 0, 0, cx, cy, ppm);
        // Reserve YOU marker, top chips, and bottom legend strip to avoid collisions.
        _labelRects.Add(SKRect.Create(you.X - 26f, you.Y - 14f, 52f, 42f));
        _labelRects.Add(SKRect.Create(0, h - 46f, w, 46f));
        _labelRects.Add(SKRect.Create(0, 0, 320f, 52f));
        _labelRects.Add(SKRect.Create(w - 260f, 0, 260f, 52f));

        DrawGroundGrid(canvas, cx, cy, ppm);
        DrawSensingPulse(canvas, cx, cy, ppm);
        DrawSurfaceLayer(canvas, cx, cy, ppm);

        bool showDist = _vm.ShowDisturbances && mode is LiveVisualizationMode.Combined or LiveVisualizationMode.Disturbances;
        bool showTrails = _vm.ShowTrails && mode is LiveVisualizationMode.Combined or LiveVisualizationMode.Motion;
        bool showSeq = _vm.ShowActivitySequence && mode is LiveVisualizationMode.Combined or LiveVisualizationMode.Motion or LiveVisualizationMode.Zones;
        bool showZones = _vm.ShowZones && mode is LiveVisualizationMode.Combined or LiveVisualizationMode.Motion or LiveVisualizationMode.Zones;
        bool showAps = _vm.ShowAps && mode is LiveVisualizationMode.Combined or LiveVisualizationMode.RfStrength or LiveVisualizationMode.Zones;

        if (showDist) DrawDisturbances(canvas, cx, cy, ppm);
        if (showTrails) DrawTrails(canvas, cx, cy, ppm);
        if (showSeq) DrawActivitySequences(canvas, cx, cy, ppm);
        if (showZones) DrawZones(canvas, cx, cy, ppm);
        if (showAps) DrawApMarkers(canvas, cx, cy, ppm, you, mode == LiveVisualizationMode.RfStrength);

        DrawYouMarker(canvas, you);
        DrawCompass(canvas, cx, cy, ppm);
        DrawHudFooter(canvas, w, h);

        if (_pointerInside) DrawHoverTooltip(canvas, w, h);
    }

    private void DrawBackdrop(SKCanvas canvas, float w, float h)
    {
        if (_bgShader == null || MathF.Abs(w - _lastShaderW) > 1f || MathF.Abs(h - _lastShaderH) > 1f)
        {
            _bgShader?.Dispose();
            _bgShader = SKShader.CreateRadialGradient(
                new SKPoint(w * 0.5f, h * 0.48f),
                Math.Max(w, h) * 0.65f,
                [_bgCenter, _bgObsidian],
                SKShaderTileMode.Clamp);
            _bgPaint.Shader = _bgShader;
            _lastShaderW = w;
            _lastShaderH = h;
        }
        canvas.DrawRect(0, 0, w, h, _bgPaint);
    }

    private void DrawGroundGrid(SKCanvas canvas, float cx, float cy, float ppm)
    {
        var (center, _) = Project3DWorld(0, 0, 0, cx, cy, ppm);
        double maxD = _viewportMeters * 1.04;
        double step = NiceStep(_viewportMeters);

        _strokePaint.PathEffect = null;
        for (double d = step; d <= maxD; d += step)
        {
            float t = (float)Math.Clamp(d / maxD, 0, 1);
            _strokePaint.Color = _blue.WithAlpha((byte)(118 - t * 76));
            _strokePaint.StrokeWidth = 1.35f - t * 0.5f;

            _reusablePath.Reset();
            for (int i = 0; i <= 64; i++)
            {
                float a = i * MathF.PI * 2f / 64f;
                var (p, _) = Project3DWorld((float)(d * Math.Sin(a)), (float)(d * Math.Cos(a)), 0, cx, cy, ppm);
                if (i == 0) _reusablePath.MoveTo(p); else _reusablePath.LineTo(p);
            }
            canvas.DrawPath(_reusablePath, _strokePaint);

            var (lbl, _) = Project3DWorld(0, (float)d, 0, cx, cy, ppm);
            string txt = d < 1.0 ? $"{d * 100:F0} cm" : $"{d:0.##} m";
            _textPaint.Color = _textMuted;
            canvas.DrawText(txt, lbl.X + 4f, lbl.Y - 2f, SKTextAlign.Left, _fontSmall, _textPaint);
        }

        _strokePaint.Color = _gridStroke.WithAlpha(115);
        _strokePaint.StrokeWidth = 1f;
        for (int k = 0; k < 8; k++)
        {
            var (edge, _) = Project3D(k * 45f, (float)_viewportMeters, 0, cx, cy, ppm);
            canvas.DrawLine(center, edge, _strokePaint);
        }
    }

    private void DrawSensingPulse(SKCanvas canvas, float cx, float cy, float ppm)
    {
        _strokePaint.PathEffect = null;
        for (int i = 0; i < 2; i++)
        {
            float phase = (_animPhase * 0.45f + i * 0.5f) % 1f;
            float r = phase * (float)_viewportMeters * 0.94f;
            if (r < 0.08f) continue;

            _strokePaint.Color = _cyan.WithAlpha((byte)((1f - phase) * 52f));
            _strokePaint.StrokeWidth = 1.4f;
            _reusablePath.Reset();
            for (int k = 0; k <= 64; k++)
            {
                float a = k * MathF.PI * 2f / 64f;
                var (p, _) = Project3DWorld(r * MathF.Sin(a), r * MathF.Cos(a), 0, cx, cy, ppm);
                if (k == 0) _reusablePath.MoveTo(p); else _reusablePath.LineTo(p);
            }
            _reusablePath.Close();
            canvas.DrawPath(_reusablePath, _strokePaint);
        }
    }

    private void DrawSurfaceLayer(SKCanvas canvas, float cx, float cy, float ppm)
    {
        if (_surfaceDirty || _surfaceImage == null) RebuildSurfaceBitmap();
        if (_surfaceImage == null) return;

        float maxM = (float)LiveSensingViewModel.MaxViewportMeters;
        float n = LiveSensingViewModel.FloorSize;
        var pNW = Project3DWorld(-maxM, +maxM, 0, cx, cy, ppm).Pt;
        var pNE = Project3DWorld(+maxM, +maxM, 0, cx, cy, ppm).Pt;
        var pSW = Project3DWorld(-maxM, -maxM, 0, cx, cy, ppm).Pt;

        var basis = new SKMatrix(
            (pNE.X - pNW.X) / n, (pSW.X - pNW.X) / n, pNW.X,
            (pNE.Y - pNW.Y) / n, (pSW.Y - pNW.Y) / n, pNW.Y,
            0, 0, 1);

        canvas.Save();
        canvas.Concat(in basis);
        canvas.DrawImage(_surfaceImage, 0, 0, _linearSampling, _surfacePaint);
        canvas.Restore();
    }

    private void DrawDisturbances(SKCanvas canvas, float cx, float cy, float ppm)
    {
        if (_vm == null) return;

        // Memory hotspots (conservative persistent attenuation)
        foreach (var h in _vm.PersistentHotspots)
        {
            if (h.Kind != SpatialHotspotKind.Obstacle) continue;
            var (e, n) = NormToWorld(h.NormalizedX, h.NormalizedY);
            var (pt, _) = Project3DWorld(e, n, 0, cx, cy, ppm);
            float r = 10f + (float)h.Score * 16f;
            _strokePaint.Color = _purple.WithAlpha(h.IsPersistent ? (byte)170 : (byte)110);
            _strokePaint.StrokeWidth = h.IsPersistent ? 2f : 1.4f;
            _strokePaint.PathEffect = _dashEffect;
            canvas.DrawCircle(pt, r, _strokePaint);

            _fillPaint.Color = _purple.WithAlpha(28);
            canvas.DrawCircle(pt, r, _fillPaint);
        }

        // Live disturbance observations
        foreach (var d in _vm.ActiveDisturbances)
        {
            var (e, n) = NormToWorld(d.X, d.Y);
            var (basePt, _) = Project3DWorld(e, n, 0, cx, cy, ppm);
            var (topPt, _) = Project3DWorld(e, n, (0.06f + (float)d.Score * 0.14f) * (float)_viewportMeters, cx, cy, ppm);

            float r = 13f + (float)d.Score * 18f;
            _strokePaint.Color = _purple.WithAlpha((byte)Math.Clamp(110 + d.Score * 130, 110, 235));
            _strokePaint.StrokeWidth = 2f;
            _strokePaint.PathEffect = _dashEffect;
            canvas.DrawCircle(basePt, r, _strokePaint);
            canvas.DrawLine(basePt, topPt, _strokePaint);

            _fillPaint.Color = _purple.WithAlpha(36);
            canvas.DrawCircle(basePt, r, _fillPaint);

            string lbl = $"{d.Label} ({d.AttenuationDb:F1} dB)";
            if (TryPlaceLabel(_fontSmall, lbl, topPt.X + 7f, topPt.Y, SKTextAlign.Left, out var lp))
            {
                _textPaint.Color = SKColor.Parse("#E9D5FF");
                canvas.DrawText(lbl, lp.X, lp.Y, SKTextAlign.Left, _fontSmall, _textPaint);
            }
        }
        _strokePaint.PathEffect = null;
    }

    private void DrawTrails(SKCanvas canvas, float cx, float cy, float ppm)
    {
        if (_vm == null || _vm.MotionTrails.Count == 0) return;
        float maxAge = (float)Math.Max(5.0, _vm.TrailDurationSeconds);

        foreach (var grp in _vm.MotionTrails.GroupBy(t => t.ZoneId))
        {
            SKPoint? prev = null;
            foreach (var sample in grp.OrderBy(t => t.Sequence))
            {
                float fade = Math.Clamp(1f - sample.Age / maxAge, 0, 1);
                if (fade <= 0.02f) continue;

                var (e, n) = NormToWorld(sample.NormalizedX, sample.NormalizedY);
                float h = (0.02f + sample.Strength * 0.12f) * (float)_viewportMeters;
                var (pt, _) = Project3DWorld(e, n, h, cx, cy, ppm);
                var col = sample.IsUncertain ? _yellow : _orange;

                // Only connect confident transitions with dashed inferred link — never fake continuous paths.
                if (prev is SKPoint p0 && !sample.IsUncertain)
                {
                    _strokePaint.Color = col.WithAlpha((byte)(fade * sample.Strength * 135));
                    _strokePaint.StrokeWidth = 1.8f;
                    _strokePaint.PathEffect = _dashEffect;
                    canvas.DrawLine(p0, pt, _strokePaint);
                }

                _fillPaint.Color = col.WithAlpha((byte)(fade * 200));
                canvas.DrawCircle(pt, 2.2f + sample.Strength * 2.4f, _fillPaint);
                prev = pt;
            }
        }
        _strokePaint.PathEffect = null;
    }

    private void DrawActivitySequences(SKCanvas canvas, float cx, float cy, float ppm)
    {
        if (_vm == null || _vm.ActivityTransitions.Count == 0) return;
        float maxAge = (float)Math.Max(5.0, _vm.ActivitySequenceExpirationSec);
        float arcLift = 0.24f * (float)_viewportMeters;

        foreach (var arc in _vm.ActivityTransitions)
        {
            float fade = Math.Clamp(1f - (float)arc.AgeSeconds / maxAge, 0f, 1f);
            if (fade <= 0.03f) continue;

            var (e0, n0) = NormToWorld(arc.FromX, arc.FromY);
            var (e1, n1) = NormToWorld(arc.ToX, arc.ToY);
            var (p0, _) = Project3DWorld(e0, n0, 0.08f * (float)_viewportMeters, cx, cy, ppm);
            var (p1, _) = Project3DWorld(e1, n1, 0.08f * (float)_viewportMeters, cx, cy, ppm);
            var (ctrl, _) = Project3DWorld((e0 + e1) * 0.5f, (n0 + n1) * 0.5f, arcLift, cx, cy, ppm);

            var col = arc.IsUncertain ? _yellow : _cyan;
            byte alpha = (byte)Math.Clamp(fade * 195f, 18f, 195f);

            _reusablePath.Reset();
            _reusablePath.MoveTo(p0);
            _reusablePath.QuadTo(ctrl, p1);
            _strokePaint.Color = col.WithAlpha(alpha);
            _strokePaint.StrokeWidth = 2.0f;
            _strokePaint.PathEffect = _seqDashEffect;
            canvas.DrawPath(_reusablePath, _strokePaint);

            // Directional arrowhead aligned with final Bezier tangent (ctrl -> p1).
            float tx = p1.X - ctrl.X, ty = p1.Y - ctrl.Y;
            float tLen = MathF.Sqrt(tx * tx + ty * ty);
            if (tLen > 4f)
            {
                tx /= tLen; ty /= tLen;
                const float ah = 8f, aw = 4.5f;
                var aL = new SKPoint(p1.X - tx * ah - ty * aw, p1.Y - ty * ah + tx * aw);
                var aR = new SKPoint(p1.X - tx * ah + ty * aw, p1.Y - ty * ah - tx * aw);
                _reusablePath.Reset();
                _reusablePath.MoveTo(p1); _reusablePath.LineTo(aL); _reusablePath.LineTo(aR); _reusablePath.Close();
                _fillPaint.Color = col.WithAlpha(alpha);
                canvas.DrawPath(_reusablePath, _fillPaint);
            }

            // Midpoint label explicitly framed as tentative RF transition, never a confirmed human path.
            float mx = 0.25f * p0.X + 0.5f * ctrl.X + 0.25f * p1.X;
            float my = 0.25f * p0.Y + 0.5f * ctrl.Y + 0.25f * p1.Y;
            string lbl = $"{arc.Label} ({arc.FromZoneName}→{arc.ToZoneName})";
            if (TryPlaceLabel(_fontSmall, lbl, mx, my - 6f, SKTextAlign.Center, out var lp))
            {
                _textPaint.Color = col.WithAlpha(alpha);
                canvas.DrawText(lbl, lp.X, lp.Y, SKTextAlign.Center, _fontSmall, _textPaint);
            }
        }
        _strokePaint.PathEffect = null;
    }

    private void DrawZones(SKCanvas canvas, float cx, float cy, float ppm)
    {
        if (_vm == null) return;
        double minPct = _vm.ConfidenceThreshold * 100.0;
        string? selZone = _vm.SelectedZoneId;

        foreach (var z in _vm.ActiveZones.OrderBy(x => x.MotionPct))
        {
            if (z.MotionPct < minPct && z.OccupancyPct < minPct) continue;

            var (e, n) = NormToWorld(z.NormalizedX, z.NormalizedY);
            float motion = (float)Math.Clamp(z.MotionPct / 100.0, 0, 1);
            float radius = MathF.Max(0.45f, (float)(z.RadiusNorm * LiveSensingViewModel.MaxViewportMeters * 0.25));
            float colH = (0.06f + motion * 0.30f) * (float)_viewportMeters;

            var (basePt, _) = Project3DWorld(e, n, 0, cx, cy, ppm);
            var (topPt, _) = Project3DWorld(e, n, colH, cx, cy, ppm);
            _zoneScreenPts.Add((z.ZoneId, basePt, topPt));

            bool isSelected = string.Equals(z.ZoneId, selZone, StringComparison.OrdinalIgnoreCase);
            SKColor col = z.IsUncertain ? _yellow : ActivityColor(motion);

            // Ground uncertainty halo (dashed when LOCATION UNCERTAIN)
            _strokePaint.Color = col.WithAlpha(isSelected ? (byte)230 : (byte)130);
            _strokePaint.StrokeWidth = isSelected ? 2.2f : 1.5f;
            _strokePaint.PathEffect = z.IsUncertain ? _dashEffect : null;
            _reusablePath.Reset();
            for (int i = 0; i <= 32; i++)
            {
                float a = i * MathF.PI * 2f / 32f;
                var (p, _) = Project3DWorld(e + radius * MathF.Sin(a), n + radius * MathF.Cos(a), 0, cx, cy, ppm);
                if (i == 0) _reusablePath.MoveTo(p); else _reusablePath.LineTo(p);
            }
            _reusablePath.Close();
            _fillPaint.Color = col.WithAlpha((byte)(22 + motion * 38));
            canvas.DrawPath(_reusablePath, _fillPaint);
            canvas.DrawPath(_reusablePath, _strokePaint);

            // Translucent probabilistic column
            _strokePaint.PathEffect = null;
            _strokePaint.Color = col.WithAlpha((byte)Math.Clamp(95 + motion * 130, 95, 225));
            _strokePaint.StrokeWidth = 7f + motion * 9f + (isSelected ? 4f : 0f);
            _strokePaint.StrokeCap = SKStrokeCap.Round;
            canvas.DrawLine(basePt, topPt, _strokePaint);

            _fillPaint.Color = SKColors.White.WithAlpha(isSelected ? (byte)250 : (byte)210);
            canvas.DrawCircle(topPt, isSelected ? 5f : 3.5f, _fillPaint);

            string tag = z.IsUncertain ? " [UNCERTAIN]" : "";
            string lbl = $"{z.Name}{tag} · ~{z.DistanceLabel} · {z.MotionPct:F0}%";
            if (TryPlaceLabel(_fontTitle, lbl, topPt.X + 10f, topPt.Y, SKTextAlign.Left, out var lp))
            {
                _strokePaint.Color = _textMuted.WithAlpha(115);
                _strokePaint.StrokeWidth = 1f;
                canvas.DrawLine(topPt, new SKPoint(lp.X - 3f, lp.Y - 3f), _strokePaint);
                _textPaint.Color = isSelected ? _cyan : _textPrimary;
                canvas.DrawText(lbl, lp.X, lp.Y, SKTextAlign.Left, _fontTitle, _textPaint);

                // Compact confidence bars
                float barW = 48f;
                _fillPaint.Color = SKColor.Parse("#162038");
                canvas.DrawRect(lp.X, lp.Y + 4f, barW, 3f, _fillPaint);
                _fillPaint.Color = _orange;
                canvas.DrawRect(lp.X, lp.Y + 4f, barW * motion, 3f, _fillPaint);
                _labelRects.Add(SKRect.Create(lp.X - 2f, lp.Y + 2f, barW + 4f, 8f));
            }
        }
        _strokePaint.StrokeCap = SKStrokeCap.Butt;
    }

    private void DrawApMarkers(SKCanvas canvas, float cx, float cy, float ppm, SKPoint you, bool emphasizeRays)
    {
        if (_vm == null) return;
        string? selAp = _vm.SelectedApBssid;

        // Sort back-to-front by screen Y for clean painter's order
        var markers = _vm.VisibleAps;
        foreach (var ap in markers)
        {
            float stemH = Math.Clamp((ap.RssiDbm + 100f) / 80f, 0.08f, 1.0f) * 0.14f * (float)_viewportMeters;
            var (basePt, _) = Project3DWorld((float)ap.EastM, (float)ap.NorthM, 0, cx, cy, ppm);
            var (topPt, _) = Project3DWorld((float)ap.EastM, (float)ap.NorthM, stemH, cx, cy, ppm);
            _apScreenPts.Add((ap.Bssid, topPt));

            bool isSelected = string.Equals(ap.Bssid, selAp, StringComparison.OrdinalIgnoreCase);
            bool isCalibrated = ap.BearingSource is "manual" or "compass";
            SKColor dotColor = isSelected ? _cyan
                : ap.IsAnomaly ? _red
                : isCalibrated ? _green
                : ap.BearingSource == "location" ? _blue
                : SKColor.Parse("#60A5FA");

            // Subtle ray to YOU (calibrated = solid muted green; estimated = dashed faint)
            if (emphasizeRays || isSelected || isCalibrated)
            {
                _strokePaint.Color = dotColor.WithAlpha(isSelected ? (byte)165 : emphasizeRays ? (byte)75 : (byte)55);
                _strokePaint.StrokeWidth = isSelected ? 1.8f : 1f;
                _strokePaint.PathEffect = isCalibrated || isSelected ? null : _rayDashEffect;
                canvas.DrawLine(you, basePt, _strokePaint);
            }

            // Vertical stem
            _strokePaint.PathEffect = null;
            _strokePaint.Color = dotColor.WithAlpha(isSelected ? (byte)220 : (byte)120);
            _strokePaint.StrokeWidth = isSelected ? 2.2f : 1.2f;
            canvas.DrawLine(basePt, topPt, _strokePaint);

            // Beacon glow + dot
            if (isSelected || isCalibrated || ap.IsAnomaly)
            {
                _fillPaint.Color = dotColor.WithAlpha(isSelected ? (byte)75 : (byte)42);
                canvas.DrawCircle(topPt, isSelected ? 12f : 8f, _fillPaint);
            }
            _fillPaint.Color = dotColor;
            canvas.DrawCircle(topPt, isSelected ? 5.2f : 3.6f, _fillPaint);

            if (isSelected)
            {
                _strokePaint.Color = _cyan;
                _strokePaint.StrokeWidth = 1.6f;
                canvas.DrawCircle(topPt, 8.5f + 2f * MathF.Sin(_animPhase * MathF.PI * 2f), _strokePaint);
            }

            // Collision-avoided label for selected, calibrated, or top strongest APs
            bool showLbl = isSelected || isCalibrated || emphasizeRays || ap.RssiDbm >= -62;
            if (showLbl)
            {
                string shortSsid = ap.Ssid.Length > 16 ? ap.Ssid[..15] + "…" : ap.Ssid;
                string lbl = $"{shortSsid} {ap.RssiDbm}";
                if (TryPlaceLabel(_fontSmall, lbl, topPt.X + 7f, topPt.Y + 3f, SKTextAlign.Left, out var lp))
                {
                    _textPaint.Color = isSelected ? _cyan : _textSecondary;
                    canvas.DrawText(lbl, lp.X, lp.Y, SKTextAlign.Left, _fontSmall, _textPaint);
                }
            }
        }
        _strokePaint.PathEffect = null;
    }

    private void DrawYouMarker(SKCanvas canvas, SKPoint you)
    {
        _fillPaint.Color = _cyan.WithAlpha(58);
        canvas.DrawCircle(you, 16f + 4f * MathF.Sin(_animPhase * MathF.PI * 2f), _fillPaint);
        _fillPaint.Color = _cyan;
        canvas.DrawCircle(you, 6.2f, _fillPaint);
        _strokePaint.Color = SKColors.White.WithAlpha(220);
        _strokePaint.StrokeWidth = 1.8f;
        _strokePaint.PathEffect = null;
        canvas.DrawCircle(you, 10.5f, _strokePaint);

        _textPaint.Color = _textPrimary;
        canvas.DrawText("YOU", you.X, you.Y + 23f, SKTextAlign.Center, _fontTitle, _textPaint);
    }

    private void DrawCompass(SKCanvas canvas, float cx, float cy, float ppm)
    {
        float r = (float)_viewportMeters * 1.07f;
        var (n, _) = Project3D(0, r, 0, cx, cy, ppm);
        var (e, _) = Project3D(90, r, 0, cx, cy, ppm);
        var (s, _) = Project3D(180, r, 0, cx, cy, ppm);
        var (wPt, _) = Project3D(270, r, 0, cx, cy, ppm);

        _textPaint.Color = _cyan;
        canvas.DrawText("N (0°)", n.X, n.Y - 12f, SKTextAlign.Center, _fontTitle, _textPaint);
        _textPaint.Color = _textMuted;
        canvas.DrawText("E", e.X + 8f, e.Y + 4f, SKTextAlign.Left, _fontLabel, _textPaint);
        canvas.DrawText("S", s.X, s.Y + 14f, SKTextAlign.Center, _fontLabel, _textPaint);
        canvas.DrawText("W", wPt.X - 8f, wPt.Y + 4f, SKTextAlign.Right, _fontLabel, _textPaint);
    }

    private void DrawHudFooter(SKCanvas canvas, float w, float h)
    {
        _fillPaint.Color = _bgObsidian.WithAlpha(242);
        canvas.DrawRect(0, h - 42f, w, 42f, _fillPaint);
        _strokePaint.Color = SKColor.Parse("#1A2642");
        _strokePaint.StrokeWidth = 1f;
        _strokePaint.PathEffect = null;
        canvas.DrawLine(0, h - 42f, w, h - 42f, _strokePaint);

        _textPaint.Color = _textSecondary;
        canvas.DrawText(
            "Left-drag=Orbit  ·  Right/Shift-drag=Pan  ·  Wheel=Zoom  ·  Double-click=Fit  ·  Click AP/Zone=Inspect  ·  ~30 FPS UI render ≠ RF Hz",
            12f, h - 25f, SKTextAlign.Left, _fontSmall, _textPaint);

        _textPaint.Color = _textMuted;
        canvas.DrawText(
            "Cyan=Active/Calibrated  ·  Green=Stable/Manual  ·  Yellow=Uncertain  ·  Orange/Red=Activity  ·  Purple=RF Disturbance  ·  No exact human coordinates",
            12f, h - 9f, SKTextAlign.Left, _fontSmall, _textPaint);
    }

    private void DrawHoverTooltip(SKCanvas canvas, float w, float h)
    {
        if (_vm == null) return;
        string? line1 = null, line2 = null;
        SKColor accent = _cyan;

        if (!string.IsNullOrEmpty(_hoveredZoneId))
        {
            var z = _vm.ActiveZones.FirstOrDefault(x => string.Equals(x.ZoneId, _hoveredZoneId, StringComparison.OrdinalIgnoreCase));
            if (z != null)
            {
                accent = z.IsUncertain ? _yellow : _orange;
                line1 = $"{z.Name} · {z.StatusLabel}";
                line2 = $"Motion {z.MotionPct:F0}% · Occ {z.OccupancyPct:F0}% · {z.SupportingApCount} AP(s) · ~{z.DistanceLabel}";
            }
        }
        else if (!string.IsNullOrEmpty(_hoveredApBssid))
        {
            var ap = _vm.VisibleAps.FirstOrDefault(x => string.Equals(x.Bssid, _hoveredApBssid, StringComparison.OrdinalIgnoreCase));
            if (ap != null)
            {
                accent = ap.BearingSource is "manual" or "compass" ? _green : _blue;
                line1 = $"{ap.Ssid}  ({ap.RssiDbm} dBm · {ap.BearingSourceLabel})";
                line2 = $"Est. ~{ap.DistanceMeters:F1} m @ {ap.BearingDeg:F0}° · Var {ap.Variance:F2} · {(ap.IsFresh ? "Fresh" : "Cached")}";
            }
        }

        if (line1 == null || line2 == null) return;

        float boxW = Math.Max(_fontTitle.MeasureText(line1), _fontSmall.MeasureText(line2)) + 20f;
        float boxH = 40f;
        float bx = Math.Min((float)_hoverPos.X + 14f, w - boxW - 10f);
        float by = Math.Max(56f, Math.Min((float)_hoverPos.Y - 46f, h - boxH - 48f));
        var rect = SKRect.Create(bx, by, boxW, boxH);

        _fillPaint.Color = SKColor.Parse("#F00E1525");
        canvas.DrawRoundRect(rect, 6f, 6f, _fillPaint);
        _strokePaint.Color = accent;
        _strokePaint.StrokeWidth = 1f;
        _strokePaint.PathEffect = null;
        canvas.DrawRoundRect(rect, 6f, 6f, _strokePaint);

        _textPaint.Color = _textPrimary;
        canvas.DrawText(line1, bx + 10f, by + 16f, SKTextAlign.Left, _fontTitle, _textPaint);
        _textPaint.Color = _textSecondary;
        canvas.DrawText(line2, bx + 10f, by + 31f, SKTextAlign.Left, _fontSmall, _textPaint);
    }

    // ── Geometry Helpers ──
    private (SKPoint Pt, float Depth) Project3DWorld(float worldX, float worldZ, float heightM, float cx, float cy, float ppm)
    {
        float cyaw = MathF.Cos(_yaw), syaw = MathF.Sin(_yaw);
        float xr = worldX * cyaw - worldZ * syaw;
        float zr = worldX * syaw + worldZ * cyaw;
        float se = MathF.Sin(_elev), ce = MathF.Cos(_elev);
        float sx = cx + _panPx + xr * ppm;
        float sy = cy + _panPy - (zr * se + heightM * ce) * ppm;
        return (new SKPoint(sx, sy), zr * ce - heightM * se);
    }

    private (SKPoint Pt, float Depth) Project3D(float bearingDeg, float radiusM, float heightM, float cx, float cy, float ppm)
    {
        var (east, north) = BearingStoreService.PolarToMeters(bearingDeg, radiusM);
        return Project3DWorld((float)east, (float)north, heightM, cx, cy, ppm);
    }

    private static (float east, float north) NormToWorld(double nx, double ny)
    {
        float span = (float)(LiveSensingViewModel.MaxViewportMeters * 2.0);
        return ((float)((nx - 0.5) * span), (float)((ny - 0.5) * span));
    }

    private bool TryPlaceLabel(SKFont font, string txt, float anchorX, float anchorY, SKTextAlign align, out SKPoint pos)
    {
        float width = font.MeasureText(txt);
        float lineH = font.Size + 4f;
        for (int i = 0; i < 6; i++)
        {
            float oy = anchorY + i * lineH;
            float left = align == SKTextAlign.Center ? anchorX - width / 2f : anchorX;
            var rect = SKRect.Create(left - 2f, oy - lineH, width + 4f, lineH);
            bool hit = false;
            foreach (var r in _labelRects)
            {
                if (rect.Left < r.Right && rect.Right > r.Left && rect.Top < r.Bottom && rect.Bottom > r.Top)
                { hit = true; break; }
            }
            if (!hit) { _labelRects.Add(rect); pos = new SKPoint(anchorX, oy); return true; }
        }
        pos = default;
        return false;
    }

    private static double NiceStep(double v) => v <= 2 ? 0.5 : v <= 6 ? 1.5 : v <= 12 ? 3.0 : v <= 25 ? 5.0 : 10.0;
    private static float Dist(float x1, float y1, float x2, float y2) => MathF.Sqrt((x1 - x2) * (x1 - x2) + (y1 - y2) * (y1 - y2));

    private static SKColor ActivityColor(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        if (t < 0.25f) return Lerp(_green, _cyan, t / 0.25f);
        if (t < 0.55f) return Lerp(_yellow, _orange, (t - 0.25f) / 0.30f);
        return Lerp(_orange, _red, (t - 0.55f) / 0.45f);
    }

    private static SKColor RfColor(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        if (t < 0.5f) return Lerp(SKColor.Parse("#1E3A8A"), _blue, t / 0.5f);
        return Lerp(_blue, _cyan, (t - 0.5f) / 0.5f);
    }

    private static SKColor Lerp(SKColor a, SKColor b, float t) => new(
        (byte)(a.Red + (b.Red - a.Red) * t),
        (byte)(a.Green + (b.Green - a.Green) * t),
        (byte)(a.Blue + (b.Blue - a.Blue) * t), 255);

    /// <summary>Explicitly disposes cached native SkiaSharp resources on window close.</summary>
    public void Cleanup()
    {
        if (_disposed) return;
        _disposed = true;
        _renderTimer.Stop();
        if (_vm != null)
        {
            _vm.SurfaceUpdated -= OnSurfaceUpdated;
            _vm.SceneUpdated -= OnSceneUpdated;
            _vm.CameraResetRequested -= OnCameraReset;
            _vm.CameraFitRequested -= OnCameraFit;
        }
        _surfaceImage?.Dispose();
        _surfaceBitmap.Dispose();
        _bgShader?.Dispose();
        _surfacePaint.Dispose();
        _strokePaint.Dispose();
        _fillPaint.Dispose();
        _textPaint.Dispose();
        _bgPaint.Dispose();
        _dashEffect.Dispose();
        _rayDashEffect.Dispose();
        _seqDashEffect.Dispose();
        _fontTitle.Dispose();
        _fontLabel.Dispose();
        _fontSmall.Dispose();
        _reusablePath.Dispose();
    }
}
