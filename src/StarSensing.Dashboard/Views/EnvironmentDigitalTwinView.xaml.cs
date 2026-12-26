using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using StarSensing.Dashboard.Models;
using StarSensing.Dashboard.Services;
using StarSensing.Dashboard.ViewModels;

namespace StarSensing.Dashboard.Views;

/// <summary>
/// Interactive 2D Floor Plan and 3D Environment Digital Twin canvas built with SkiaSharp.
/// Clearly distinguishes USER-DEFINED GEOMETRY, ESTIMATED COVERAGE, and probabilistic RF observations.
/// </summary>
public partial class EnvironmentDigitalTwinView : UserControl
{
    private EnvironmentDigitalTwinViewModel? _vm;
    private readonly DispatcherTimer _renderTimer;
    private readonly SKBitmap _covBitmap;
    private SKImage? _covImage;
    private bool _covDirty = true;
    private bool _sceneDirty = true;
    private bool _wasWide = true;
    private bool _disposed;

    // Camera state
    private float _yaw = -0.35f;
    private float _elev = 0.68f;
    private float _panPx;
    private float _panPy;
    private double _pixelsPerMeter = 36.0;

    // Interaction state
    private bool _draggingCamera;
    private bool _panning;
    private bool _drawingWall;
    private bool _draggingObj;
    private (double X, double Y) _wallStart;
    private (double X, double Y) _wallPreviewEnd;
    private Point _lastDrag;
    private Point _dragStart;
    private readonly List<(string Bssid, SKPoint Pt)> _apPts = new(24);

    // Cached Skia native resources
    private static readonly SKSamplingOptions _linearSampling = new(SKFilterMode.Linear, SKMipmapMode.None);
    private readonly SKPaint _fill = new() { Style = SKPaintStyle.Fill, IsAntialias = true };
    private readonly SKPaint _stroke = new() { Style = SKPaintStyle.Stroke, IsAntialias = true };
    private readonly SKPaint _text = new() { IsAntialias = true };
    private readonly SKPaint _covPaint = new() { IsAntialias = true };
    private readonly SKPathEffect _dash = SKPathEffect.CreateDash([5f, 4f], 0);
    private readonly SKFont _fontBold = new(SKTypeface.Default, 10.5f) { Embolden = true };
    private readonly SKFont _fontSmall = new(SKTypeface.Default, 9.5f);
    private readonly SKPath _path = new();

    public EnvironmentDigitalTwinView()
    {
        InitializeComponent();
        _covBitmap = new SKBitmap(
            EnvironmentDigitalTwinViewModel.CoverageGridSize,
            EnvironmentDigitalTwinViewModel.CoverageGridSize,
            SKColorType.Rgba8888,
            SKAlphaType.Premul);

        _renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _renderTimer.Tick += (_, _) =>
        {
            if (!IsVisible || _disposed || !_sceneDirty) return;
            _sceneDirty = false;
            TwinCanvas.InvalidateVisual();
        };

        IsVisibleChanged += (_, _) => UpdateTimer();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null)
        {
            _vm.SceneDirty -= InvalidateSafe;
            _vm.CoverageDirty -= OnCoverageDirty;
            _vm.CameraResetRequested -= OnCameraReset;
            _vm.CameraFitRequested -= OnCameraFit;
        }
        _vm = e.NewValue as EnvironmentDigitalTwinViewModel;
        if (_vm == null) return;

        _vm.SceneDirty += InvalidateSafe;
        _vm.CoverageDirty += OnCoverageDirty;
        _vm.CameraResetRequested += OnCameraReset;
        _vm.CameraFitRequested += OnCameraFit;
        _covDirty = true;
        UpdateTimer();
    }

    private void UpdateTimer()
    {
        if (_disposed) { _renderTimer.Stop(); return; }
        if (IsVisible && _vm != null) { _renderTimer.Start(); TwinCanvas.InvalidateVisual(); }
        else _renderTimer.Stop();
    }

    private void InvalidateSafe() { _sceneDirty = true; }
    private void OnCoverageDirty() { _covDirty = true; _sceneDirty = true; }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_vm == null || e.NewSize.Width <= 0) return;
        bool isWide = e.NewSize.Width >= 1220;
        if (isWide != _wasWide) { _wasWide = isWide; _vm.IsInspectorExpanded = isWide; }
    }

    private void OnZoomIn(object sender, RoutedEventArgs e) { _pixelsPerMeter = Math.Clamp(_pixelsPerMeter * 1.18, 6, 160); InvalidateSafe(); }
    private void OnZoomOut(object sender, RoutedEventArgs e) { _pixelsPerMeter = Math.Clamp(_pixelsPerMeter * 0.84, 6, 160); InvalidateSafe(); }
    private void OnCameraReset() { _yaw = -0.35f; _elev = 0.68f; _panPx = 0; _panPy = 0; OnCameraFit(); }

    private void OnCameraFit()
    {
        if (_vm == null) return;
        var f = _vm.ActiveFloor;
        double span = Math.Max(f.WidthMeters, f.LengthMeters) + 4.0;
        double minDim = Math.Max(200, Math.Min(TwinCanvas.ActualWidth, TwinCanvas.ActualHeight));
        _pixelsPerMeter = Math.Clamp((minDim * 0.78) / span, 8, 120);
        _panPx = 0;
        _panPy = 0;
        InvalidateSafe();
    }

    private async void OnImportClick(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var dlg = new OpenFileDialog { Filter = "STAR_SENSING Environment (*.json)|*.json|All files (*.*)|*.*" };
        if (dlg.ShowDialog() == true)
        {
            try { await _vm.ImportFromFileAsync(dlg.FileName); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Import failed", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
    }

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var dlg = new SaveFileDialog { Filter = "STAR_SENSING Environment (*.json)|*.json", FileName = $"{_vm.EnvironmentName}.json" };
        if (dlg.ShowDialog() == true)
        {
            try { await _vm.ExportToFileAsync(dlg.FileName); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
    }

    // ── Coordinate Conversions ──
    private SKPoint WorldToScreen(double wx, double wy, double wz, float cx, float cy)
    {
        float ppm = (float)_pixelsPerMeter;
        if (_vm?.Is3DMode != true)
            return new SKPoint(cx + _panPx + (float)wx * ppm, cy + _panPy - (float)wy * ppm);

        float cyaw = MathF.Cos(_yaw), syaw = MathF.Sin(_yaw);
        float xr = (float)wx * cyaw - (float)wy * syaw;
        float yr = (float)wx * syaw + (float)wy * cyaw;
        float se = MathF.Sin(_elev), ce = MathF.Cos(_elev);
        return new SKPoint(cx + _panPx + xr * ppm, cy + _panPy - (yr * se + (float)wz * ce) * ppm);
    }

    private (double X, double Y) ScreenToWorldFloor(Point screenPos)
    {
        double w = TwinCanvas.ActualWidth, h = TwinCanvas.ActualHeight;
        double cx = w * 0.5, cy = h * 0.5;
        double ppm = Math.Max(1, _pixelsPerMeter);
        double sx = (screenPos.X - cx - _panPx) / ppm;
        double sy = -(screenPos.Y - cy - _panPy) / ppm;

        if (_vm?.Is3DMode != true) return (sx, sy);

        double se = Math.Max(0.15, Math.Sin(_elev));
        double yr = sy / se;
        double cyaw = Math.Cos(_yaw), syaw = Math.Sin(_yaw);
        return (sx * cyaw + yr * syaw, -sx * syaw + yr * cyaw);
    }

    // ── Mouse Events ──
    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        _pixelsPerMeter = Math.Clamp(_pixelsPerMeter * (e.Delta > 0 ? 1.12 : 0.89), 6, 160);
        InvalidateSafe();
        e.Handled = true;
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null) return;
        var pos = e.GetPosition(TwinCanvas);
        _dragStart = pos;
        _lastDrag = pos;

        if (e.ChangedButton == MouseButton.Left && e.ClickCount >= 2 && !_vm.IsEditMode)
        {
            OnCameraFit();
            e.Handled = true;
            return;
        }

        if (e.RightButton == MouseButtonState.Pressed || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            _panning = true;
            TwinCanvas.CaptureMouse();
            return;
        }

        if (_vm.IsEditMode && e.LeftButton == MouseButtonState.Pressed)
        {
            var world = ScreenToWorldFloor(pos);
            if (_vm.ActiveTool == TwinEditTool.Wall)
            {
                _drawingWall = true;
                _wallStart = (_vm.Snap(world.X), _vm.Snap(world.Y));
                _wallPreviewEnd = _wallStart;
                TwinCanvas.CaptureMouse();
                return;
            }
            if (_vm.ActiveTool is TwinEditTool.Room or TwinEditTool.Door or TwinEditTool.Window or TwinEditTool.Furniture or TwinEditTool.Obstacle)
            {
                var kind = _vm.ActiveTool switch
                {
                    TwinEditTool.Room => EnvironmentObjectKind.Room,
                    TwinEditTool.Door => EnvironmentObjectKind.Door,
                    TwinEditTool.Window => EnvironmentObjectKind.Window,
                    TwinEditTool.Obstacle => EnvironmentObjectKind.Obstacle,
                    _ => EnvironmentObjectKind.Furniture
                };
                _vm.AddObject(kind, world.X, world.Y);
                return;
            }

            if (TrySelectGeometryAt(world.X, world.Y))
            {
                if (_vm.SelectedObject != null)
                {
                    _vm.PushUndoSnapshot();
                    _draggingObj = true;
                    TwinCanvas.CaptureMouse();
                }
                return;
            }
        }

        if (e.LeftButton == MouseButtonState.Pressed)
        {
            _draggingCamera = true;
            TwinCanvas.CaptureMouse();
        }
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_vm == null) return;
        var pos = e.GetPosition(TwinCanvas);

        if (_drawingWall)
        {
            var w = ScreenToWorldFloor(pos);
            _wallPreviewEnd = (_vm.Snap(w.X), _vm.Snap(w.Y));
            InvalidateSafe();
            return;
        }
        if (_draggingObj && _vm.SelectedObject != null)
        {
            var w = ScreenToWorldFloor(pos);
            _vm.SelectedObject.X = _vm.Snap(w.X);
            _vm.SelectedObject.Y = _vm.Snap(w.Y);
            InvalidateSafe();
            return;
        }
        if (_panning || (_draggingCamera && !_vm.Is3DMode))
        {
            _panPx += (float)(pos.X - _lastDrag.X);
            _panPy += (float)(pos.Y - _lastDrag.Y);
            _lastDrag = pos;
            InvalidateSafe();
            return;
        }
        if (_draggingCamera && _vm.Is3DMode)
        {
            _yaw += (float)(pos.X - _lastDrag.X) * 0.01f;
            _elev = Math.Clamp(_elev + (float)(pos.Y - _lastDrag.Y) * 0.01f, 0.16f, 1.50f);
            _lastDrag = pos;
            InvalidateSafe();
        }
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null) return;
        var pos = e.GetPosition(TwinCanvas);
        double dx = pos.X - _dragStart.X, dy = pos.Y - _dragStart.Y;
        bool isClick = Math.Sqrt(dx * dx + dy * dy) < 5.0 && e.ChangedButton == MouseButton.Left;

        if (_drawingWall)
        {
            _drawingWall = false;
            TwinCanvas.ReleaseMouseCapture();
            double len = Math.Sqrt(Math.Pow(_wallPreviewEnd.X - _wallStart.X, 2) + Math.Pow(_wallPreviewEnd.Y - _wallStart.Y, 2));
            if (len >= 0.2)
                _vm.AddWall(_wallStart.X, _wallStart.Y, _wallPreviewEnd.X, _wallPreviewEnd.Y);
            return;
        }

        _draggingObj = false;
        _draggingCamera = false;
        _panning = false;
        TwinCanvas.ReleaseMouseCapture();

        if (isClick && !_vm.IsEditMode)
        {
            foreach (var (bssid, pt) in _apPts)
            {
                if (Math.Sqrt((pos.X - pt.X) * (pos.X - pt.X) + (pos.Y - pt.Y) * (pos.Y - pt.Y)) < 16)
                {
                    _vm.SelectAp(bssid);
                    return;
                }
            }
            var w = ScreenToWorldFloor(pos);
            TrySelectGeometryAt(w.X, w.Y);
        }
    }

    private bool TrySelectGeometryAt(double wx, double wy)
    {
        if (_vm == null) return false;
        var f = _vm.ActiveFloor;
        foreach (var o in f.Objects.AsEnumerable().Reverse())
        {
            if (o.Kind == EnvironmentObjectKind.Room) continue;
            if (Math.Abs(wx - o.X) <= o.WidthMeters * 0.55 && Math.Abs(wy - o.Y) <= o.DepthMeters * 0.55)
            {
                _vm.SelectObject(o);
                return true;
            }
        }
        foreach (var w in f.Walls)
        {
            double dist = PointToSegmentDist(wx, wy, w.X1, w.Y1, w.X2, w.Y2);
            if (dist <= Math.Max(0.25, w.ThicknessMeters))
            {
                _vm.SelectWall(w);
                return true;
            }
        }
        return false;
    }

    // ── Rendering ──
    private void RebuildCoverageBitmap()
    {
        if (_vm == null) return;
        int n = EnvironmentDigitalTwinViewModel.CoverageGridSize;
        var grid = _vm.CoverageGrid;
        for (int r = 0; r < n; r++)
        {
            int by = n - 1 - r;
            for (int c = 0; c < n; c++)
            {
                float t = (float)Math.Clamp(grid[r, c], 0, 1);
                if (t < 0.04f) { _covBitmap.SetPixel(c, by, SKColors.Transparent); continue; }
                var col = t < 0.5f ? Lerp(SKColor.Parse("#1E3A8A"), SKColor.Parse("#4C7DFF"), t / 0.5f)
                                   : Lerp(SKColor.Parse("#4C7DFF"), SKColor.Parse("#00F0D0"), (t - 0.5f) / 0.5f);
                _covBitmap.SetPixel(c, by, col.WithAlpha((byte)(t * 115f)));
            }
        }
        _covBitmap.NotifyPixelsChanged();
        _covImage?.Dispose();
        _covImage = SKImage.FromBitmap(_covBitmap);
        _covDirty = false;
    }

    private void OnPaintTwin(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        float w = e.Info.Width, h = e.Info.Height;
        canvas.Clear(SKColor.Parse("#070B14"));
        _apPts.Clear();
        if (_vm == null) return;

        float cx = w * 0.5f, cy = h * 0.5f;
        var floor = _vm.ActiveFloor;
        double hw = floor.WidthMeters * 0.5, hl = floor.LengthMeters * 0.5;

        // Floor plate
        DrawQuad(canvas,
            WorldToScreen(-hw, hl, 0, cx, cy), WorldToScreen(hw, hl, 0, cx, cy),
            WorldToScreen(hw, -hl, 0, cx, cy), WorldToScreen(-hw, -hl, 0, cx, cy),
            SKColor.Parse("#0C1324"), SKColor.Parse("#223152"));

        if (_vm.ShowCoverage) DrawCoverage(canvas, hw, hl, cx, cy);
        if (_vm.ShowGrid) DrawGrid(canvas, hw, hl, cx, cy);
        if (_vm.ShowObjects) DrawObjects(canvas, floor, cx, cy);
        if (_vm.ShowWalls) DrawWalls(canvas, floor, cx, cy);
        if (_drawingWall) DrawWallPreview(canvas, cx, cy);
        if (_vm.ShowHistory) DrawHistoryHotspots(canvas, cx, cy);
        if (_vm.ShowDisturbances) DrawDisturbances(canvas, cx, cy);
        if (_vm.ShowMotion) DrawMotionZones(canvas, cx, cy);
        if (_vm.ShowAps) DrawAps(canvas, cx, cy);

        // Origin / laptop ("YOU")
        var you = WorldToScreen(0, 0, 0, cx, cy);
        _fill.Color = SKColor.Parse("#00F0D0");
        canvas.DrawCircle(you, 5f, _fill);
        _stroke.Color = SKColors.White; _stroke.StrokeWidth = 1.5f; _stroke.PathEffect = null;
        canvas.DrawCircle(you, 8.5f, _stroke);
        _text.Color = SKColor.Parse("#F1F5F9");
        canvas.DrawText("YOU", you.X, you.Y + 20f, SKTextAlign.Center, _fontBold, _text);

        // Compass N (0° = North)
        var north = WorldToScreen(0, hl + 1.0, 0, cx, cy);
        _text.Color = SKColor.Parse("#00F0D0");
        canvas.DrawText("N (0°)", north.X, north.Y - 4f, SKTextAlign.Center, _fontBold, _text);

        DrawFooter(canvas, w, h);
    }

    private void DrawCoverage(SKCanvas canvas, double hw, double hl, float cx, float cy)
    {
        if (_covDirty || _covImage == null) RebuildCoverageBitmap();
        if (_covImage == null) return;
        float n = EnvironmentDigitalTwinViewModel.CoverageGridSize;
        var pNW = WorldToScreen(-hw, hl, 0.01, cx, cy);
        var pNE = WorldToScreen(hw, hl, 0.01, cx, cy);
        var pSW = WorldToScreen(-hw, -hl, 0.01, cx, cy);
        var basis = new SKMatrix((pNE.X - pNW.X) / n, (pSW.X - pNW.X) / n, pNW.X, (pNE.Y - pNW.Y) / n, (pSW.Y - pNW.Y) / n, pNW.Y, 0, 0, 1);
        canvas.Save();
        canvas.Concat(in basis);
        canvas.DrawImage(_covImage, 0, 0, _linearSampling, _covPaint);
        canvas.Restore();
    }

    private void DrawGrid(SKCanvas canvas, double hw, double hl, float cx, float cy)
    {
        double step = Math.Max(0.5, _vm!.CurrentMap.Display.GridStepMeters);
        _stroke.Color = SKColor.Parse("#1A2642"); _stroke.StrokeWidth = 1f; _stroke.PathEffect = null;
        for (double x = -Math.Floor(hw); x <= hw; x += step)
            canvas.DrawLine(WorldToScreen(x, -hl, 0, cx, cy), WorldToScreen(x, hl, 0, cx, cy), _stroke);
        for (double y = -Math.Floor(hl); y <= hl; y += step)
            canvas.DrawLine(WorldToScreen(-hw, y, 0, cx, cy), WorldToScreen(hw, y, 0, cx, cy), _stroke);
    }

    private void DrawWalls(SKCanvas canvas, EnvironmentFloor floor, float cx, float cy)
    {
        bool is3d = _vm!.Is3DMode;
        foreach (var w in floor.Walls)
        {
            bool sel = _vm.SelectedWall == w;
            SKColor baseCol = sel ? SKColor.Parse("#00F0D0") : w.AssociatedDisturbanceId != null ? SKColor.Parse("#A855F7") : SKColor.Parse("#475569");
            if (!is3d)
            {
                _stroke.Color = baseCol; _stroke.StrokeWidth = Math.Max(3f, (float)(w.ThicknessMeters * _pixelsPerMeter));
                _stroke.StrokeCap = SKStrokeCap.Round; _stroke.PathEffect = null;
                canvas.DrawLine(WorldToScreen(w.X1, w.Y1, 0, cx, cy), WorldToScreen(w.X2, w.Y2, 0, cx, cy), _stroke);
                _stroke.StrokeCap = SKStrokeCap.Butt;
            }
            else
            {
                DrawQuad(canvas,
                    WorldToScreen(w.X1, w.Y1, 0, cx, cy), WorldToScreen(w.X2, w.Y2, 0, cx, cy),
                    WorldToScreen(w.X2, w.Y2, w.HeightMeters, cx, cy), WorldToScreen(w.X1, w.Y1, w.HeightMeters, cx, cy),
                    baseCol.WithAlpha(sel ? (byte)205 : (byte)135), sel ? SKColor.Parse("#00F0D0") : SKColor.Parse("#94A3B8"));
            }
        }
    }

    private void DrawWallPreview(SKCanvas canvas, float cx, float cy)
    {
        _stroke.Color = SKColor.Parse("#00F0D0"); _stroke.StrokeWidth = 3f; _stroke.PathEffect = _dash;
        canvas.DrawLine(WorldToScreen(_wallStart.X, _wallStart.Y, 0, cx, cy), WorldToScreen(_wallPreviewEnd.X, _wallPreviewEnd.Y, 0, cx, cy), _stroke);
        _stroke.PathEffect = null;
    }

    private void DrawObjects(SKCanvas canvas, EnvironmentFloor floor, float cx, float cy)
    {
        bool is3d = _vm!.Is3DMode;
        foreach (var o in floor.Objects)
        {
            bool sel = _vm.SelectedObject == o;
            double hw = o.WidthMeters * 0.5, hd = o.DepthMeters * 0.5;
            double rad = o.RotationDeg * Math.PI / 180.0;
            double cr = Math.Cos(rad), sr = Math.Sin(rad);
            (double X, double Y) Rot(double lx, double ly) => (o.X + lx * cr - ly * sr, o.Y + lx * sr + ly * cr);

            var c0 = Rot(-hw, hd); var c1 = Rot(hw, hd); var c2 = Rot(hw, -hd); var c3 = Rot(-hw, -hd);
            SKColor fillCol = sel ? SKColor.Parse("#0C3D3D")
                : o.AssociatedDisturbanceId != null ? SKColor.Parse("#581C87")
                : SKColor.TryParse(o.ColorHex, out var parsed) ? parsed : SKColor.Parse("#334155");
            SKColor edgeCol = sel ? SKColor.Parse("#00F0D0") : SKColor.Parse("#64748B");

            DrawQuad(canvas, WorldToScreen(c0.X, c0.Y, 0, cx, cy), WorldToScreen(c1.X, c1.Y, 0, cx, cy),
                WorldToScreen(c2.X, c2.Y, 0, cx, cy), WorldToScreen(c3.X, c3.Y, 0, cx, cy),
                fillCol.WithAlpha(o.Kind == EnvironmentObjectKind.Room ? (byte)70 : (byte)150), edgeCol);

            if (is3d && o.HeightMeters > 0.05)
            {
                var t0 = WorldToScreen(c0.X, c0.Y, o.HeightMeters, cx, cy);
                var t1 = WorldToScreen(c1.X, c1.Y, o.HeightMeters, cx, cy);
                var t2 = WorldToScreen(c2.X, c2.Y, o.HeightMeters, cx, cy);
                var t3 = WorldToScreen(c3.X, c3.Y, o.HeightMeters, cx, cy);
                DrawQuad(canvas, t0, t1, t2, t3, fillCol.WithAlpha(185), edgeCol);
                _stroke.Color = edgeCol.WithAlpha(140); _stroke.StrokeWidth = 1f; _stroke.PathEffect = null;
                canvas.DrawLine(WorldToScreen(c0.X, c0.Y, 0, cx, cy), t0, _stroke);
                canvas.DrawLine(WorldToScreen(c1.X, c1.Y, 0, cx, cy), t1, _stroke);
                canvas.DrawLine(WorldToScreen(c2.X, c2.Y, 0, cx, cy), t2, _stroke);
                canvas.DrawLine(WorldToScreen(c3.X, c3.Y, 0, cx, cy), t3, _stroke);
            }

            if (o.Kind != EnvironmentObjectKind.Room)
            {
                var lbl = WorldToScreen(o.X, o.Y, is3d ? o.HeightMeters + 0.15 : 0, cx, cy);
                float yOff = is3d ? 0f : (o.Y >= 0 ? -12f : 16f);
                _text.Color = sel ? SKColor.Parse("#00F0D0") : SKColor.Parse("#CBD5E1");
                canvas.DrawText(o.Name, lbl.X, lbl.Y + yOff, SKTextAlign.Center, _fontSmall, _text);
            }
        }
    }

    private void DrawHistoryHotspots(SKCanvas canvas, float cx, float cy)
    {
        foreach (var h in _vm!.PersistentHotspots.Where(x => x.Kind == SpatialHotspotKind.Obstacle))
        {
            double span = LiveSensingViewModel.MaxViewportMeters * 2.0;
            var pt = WorldToScreen((h.NormalizedX - 0.5) * span, (h.NormalizedY - 0.5) * span, 0.02, cx, cy);
            _stroke.Color = SKColor.Parse("#A855F7").WithAlpha(105); _stroke.StrokeWidth = 1.4f; _stroke.PathEffect = _dash;
            canvas.DrawCircle(pt, 12f + (float)h.Score * 14f, _stroke);
        }
        _stroke.PathEffect = null;
    }

    private void DrawDisturbances(SKCanvas canvas, float cx, float cy)
    {
        foreach (var d in _vm!.ActiveDisturbances)
        {
            double span = LiveSensingViewModel.MaxViewportMeters * 2.0;
            var pt = WorldToScreen((d.X - 0.5) * span, (d.Y - 0.5) * span, 0.1, cx, cy);
            _fill.Color = SKColor.Parse("#A855F7").WithAlpha(45);
            canvas.DrawCircle(pt, 16f + (float)d.Score * 18f, _fill);
            _stroke.Color = SKColor.Parse("#A855F7"); _stroke.StrokeWidth = 2f; _stroke.PathEffect = _dash;
            canvas.DrawCircle(pt, 16f + (float)d.Score * 18f, _stroke);
            _text.Color = SKColor.Parse("#E9D5FF");
            canvas.DrawText(d.Label, pt.X, pt.Y - 22f, SKTextAlign.Center, _fontSmall, _text);
        }

        // Translucent POSSIBLE ATTENUATION REGION suggestions (never rendered as confirmed walls).
        foreach (var s in _vm.AttenuationSuggestions)
        {
            float rPx = Math.Max(18f, (float)(s.RadiusMeters * _pixelsPerMeter));
            var basePt = WorldToScreen(s.WorldX, s.WorldY, 0.04, cx, cy);
            var col = s.Status == AttenuationSuggestionStatus.ConfirmedSuspected
                ? SKColor.Parse("#C084FC")
                : SKColor.Parse("#A855F7");
            byte fillAlpha = s.Status == AttenuationSuggestionStatus.ConfirmedSuspected ? (byte)55 : (byte)32;

            _fill.Color = col.WithAlpha(fillAlpha);
            _stroke.Color = col.WithAlpha(210);
            _stroke.StrokeWidth = 2.0f;
            _stroke.PathEffect = _dash;

            if (_vm.Is3DMode)
            {
                _path.Reset();
                for (int i = 0; i <= 28; i++)
                {
                    double a = i * Math.PI * 2.0 / 28.0;
                    var p = WorldToScreen(s.WorldX + s.RadiusMeters * Math.Cos(a), s.WorldY + s.RadiusMeters * Math.Sin(a), 0.06, cx, cy);
                    if (i == 0) _path.MoveTo(p); else _path.LineTo(p);
                }
                _path.Close();
                canvas.DrawPath(_path, _fill);
                canvas.DrawPath(_path, _stroke);
                var topPt = WorldToScreen(s.WorldX, s.WorldY, 1.0, cx, cy);
                canvas.DrawLine(basePt, topPt, _stroke);
                _text.Color = SKColor.Parse("#F3E8FF");
                canvas.DrawText($"{s.Label} (-{s.AttenuationDb:F1} dB)", topPt.X, topPt.Y - 6f, SKTextAlign.Center, _fontSmall, _text);
            }
            else
            {
                canvas.DrawCircle(basePt, rPx, _fill);
                canvas.DrawCircle(basePt, rPx, _stroke);
                _text.Color = SKColor.Parse("#F3E8FF");
                canvas.DrawText($"{s.Label} (-{s.AttenuationDb:F1} dB)", basePt.X, basePt.Y - rPx - 5f, SKTextAlign.Center, _fontSmall, _text);
            }
        }
        _stroke.PathEffect = null;
    }

    private void DrawMotionZones(SKCanvas canvas, float cx, float cy)
    {
        foreach (var z in _vm!.ActiveZones)
        {
            double span = LiveSensingViewModel.MaxViewportMeters * 2.0;
            double wx = (z.NormalizedX - 0.5) * span, wy = (z.NormalizedY - 0.5) * span;
            var basePt = WorldToScreen(wx, wy, 0, cx, cy);
            var col = z.IsUncertain ? SKColor.Parse("#EAB308") : SKColor.Parse("#F97316");

            float zr = 14f + (float)(z.MotionPct * 0.25);
            _fill.Color = col.WithAlpha(42);
            canvas.DrawCircle(basePt, zr, _fill);
            _stroke.Color = col; _stroke.StrokeWidth = 1.6f; _stroke.PathEffect = z.IsUncertain ? _dash : null;
            canvas.DrawCircle(basePt, zr, _stroke);
            _stroke.PathEffect = null;

            string lbl = z.IsUncertain ? $"{z.Name} [UNCERTAIN]" : $"{z.Name} · {z.MotionPct:F0}%";
            _text.Color = col;
            canvas.DrawText(lbl, basePt.X, basePt.Y - zr - 6f, SKTextAlign.Center, _fontBold, _text);
        }
    }

    private void DrawAps(SKCanvas canvas, float cx, float cy)
    {
        foreach (var ap in _vm!.VisibleAps)
        {
            var pt = WorldToScreen(ap.EastM, ap.NorthM, _vm.Is3DMode ? 1.5 : 0, cx, cy);
            _apPts.Add((ap.Bssid, pt));
            bool sel = string.Equals(ap.Bssid, _vm.SelectedApBssid, StringComparison.OrdinalIgnoreCase);
            bool cal = ap.BearingSource is "manual" or "compass";
            SKColor col = sel ? SKColor.Parse("#00F0D0") : cal ? SKColor.Parse("#22C55E") : SKColor.Parse("#4C7DFF");

            if (_vm.Is3DMode)
            {
                _stroke.Color = col.WithAlpha(110); _stroke.StrokeWidth = 1f; _stroke.PathEffect = null;
                canvas.DrawLine(WorldToScreen(ap.EastM, ap.NorthM, 0, cx, cy), pt, _stroke);
            }
            _fill.Color = col; canvas.DrawCircle(pt, sel ? 6f : 4.2f, _fill);
            if (sel || cal || ap.RssiDbm >= -62)
            {
                string shortSsid = ap.Ssid.Length > 14 ? ap.Ssid[..13] + "…" : ap.Ssid;
                _text.Color = sel ? SKColor.Parse("#00F0D0") : SKColor.Parse("#CBD5E1");
                canvas.DrawText($"{shortSsid} {ap.RssiDbm}", pt.X + 7f, pt.Y + 3f, SKTextAlign.Left, _fontSmall, _text);
            }
        }
    }

    private void DrawQuad(SKCanvas canvas, SKPoint p0, SKPoint p1, SKPoint p2, SKPoint p3, SKColor fill, SKColor stroke)
    {
        _path.Reset();
        _path.MoveTo(p0); _path.LineTo(p1); _path.LineTo(p2); _path.LineTo(p3); _path.Close();
        _fill.Color = fill; canvas.DrawPath(_path, _fill);
        _stroke.Color = stroke; _stroke.StrokeWidth = 1.2f; _stroke.PathEffect = null; canvas.DrawPath(_path, _stroke);
    }

    private void DrawFooter(SKCanvas canvas, float w, float h)
    {
        _fill.Color = SKColor.Parse("#F0070B14");
        canvas.DrawRect(0, h - 24f, w, 24f, _fill);
        _text.Color = SKColor.Parse("#64748B");
        canvas.DrawText("Walls/furniture are USER-DEFINED GEOMETRY · Coverage is ESTIMATED · Motion is probabilistic (no exact human coordinates) · ~30 FPS UI",
            10f, h - 8f, SKTextAlign.Left, _fontSmall, _text);
    }

    private static double PointToSegmentDist(double px, double py, double x1, double y1, double x2, double y2)
    {
        double dx = x2 - x1, dy = y2 - y1;
        double len2 = dx * dx + dy * dy;
        if (len2 < 1e-6) return Math.Sqrt((px - x1) * (px - x1) + (py - y1) * (py - y1));
        double t = Math.Clamp(((px - x1) * dx + (py - y1) * dy) / len2, 0, 1);
        double projX = x1 + t * dx, projY = y1 + t * dy;
        return Math.Sqrt((px - projX) * (px - projX) + (py - projY) * (py - projY));
    }

    private static SKColor Lerp(SKColor a, SKColor b, float t) => new(
        (byte)(a.Red + (b.Red - a.Red) * t),
        (byte)(a.Green + (b.Green - a.Green) * t),
        (byte)(a.Blue + (b.Blue - a.Blue) * t), 255);

    public void Cleanup()
    {
        if (_disposed) return;
        _disposed = true;
        _renderTimer.Stop();
        if (_vm != null)
        {
            _vm.SceneDirty -= InvalidateSafe;
            _vm.CoverageDirty -= OnCoverageDirty;
            _vm.CameraResetRequested -= OnCameraReset;
            _vm.CameraFitRequested -= OnCameraFit;
        }
        _covImage?.Dispose();
        _covBitmap.Dispose();
        _fill.Dispose();
        _stroke.Dispose();
        _text.Dispose();
        _covPaint.Dispose();
        _dash.Dispose();
        _fontBold.Dispose();
        _fontSmall.Dispose();
        _path.Dispose();
    }
}
