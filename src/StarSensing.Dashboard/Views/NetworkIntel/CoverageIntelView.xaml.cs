using System.Windows;
using System.Windows.Controls;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using StarSensing.Dashboard.Services.NetworkIntel;
using StarSensing.Dashboard.ViewModels;

namespace StarSensing.Dashboard.Views.NetworkIntel;

public partial class CoverageIntelView : UserControl
{
    private NetworkIntelViewModel? _vm;

    public CoverageIntelView()
    {
        InitializeComponent();
        DataContextChanged += OnDc;
        IsVisibleChanged += (_, _) => { UpdateSection(); if (IsVisible) CoverageCanvas.InvalidateVisual(); };
    }

    private void OnDc(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null) { _vm.PropertyChanged -= OnProp; _vm.CoverageUpdated -= Redraw; }
        _vm = e.NewValue as NetworkIntelViewModel;
        if (_vm != null) { _vm.PropertyChanged += OnProp; _vm.CoverageUpdated += Redraw; UpdateSection(); }
    }

    private void OnProp(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NetworkIntelViewModel.ActiveSection)) UpdateSection();
    }

    private void Redraw() { if (IsVisible && CoverageMapPanel.Visibility == Visibility.Visible) CoverageCanvas.InvalidateVisual(); }

    private void UpdateSection()
    {
        if (_vm == null) return;
        var s = _vm.ActiveSection;
        DeadZonePanel.Visibility = s == NetworkIntelSection.DeadZoneAnalyzer ? Visibility.Visible : Visibility.Collapsed;
        CoverageMapPanel.Visibility = s == NetworkIntelSection.CoverageMap ? Visibility.Visible : Visibility.Collapsed;
        RfChangePanel.Visibility = s == NetworkIntelSection.RfChangeDetector ? Visibility.Visible : Visibility.Collapsed;
        TitleText.Text = s switch
        {
            NetworkIntelSection.CoverageMap => "WI-FI COVERAGE MAP (ESTIMATED SIGNAL TIERS)",
            NetworkIntelSection.RfChangeDetector => "RF CHANGE DETECTOR",
            _ => "WI-FI DEAD ZONE ANALYZER"
        };
    }

    private void OnPaintCoverage(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        float w = e.Info.Width, h = e.Info.Height;
        canvas.Clear(SKColor.Parse("#0A101E"));
        if (_vm == null) return;

        using var titleFont = new SKFont(SKTypeface.Default, 13f) { Embolden = true };
        using var lblFont = new SKFont(SKTypeface.Default, 11f);
        using var txtPaint = new SKPaint { Color = SKColor.Parse("#F1F5F9"), IsAntialias = true };
        using var fill = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };

        canvas.DrawText("Observed AP Signal-Tier Distribution & Logged Room Spots (Single-Adapter Estimate)", 18f, 28f, SKTextAlign.Left, titleFont, txtPaint);

        var items = new (string Label, int Count, string Color)[]
        {
            ("Strong (≥ -60 dBm)", _vm.StrongApCount, "#22C55E"),
            ("Fair (-60..-75 dBm)", _vm.FairApCount, "#EAB308"),
            ("Weak (< -75 dBm)", _vm.WeakApCount, "#EF4444"),
            ("2.4 GHz APs", _vm.Band24Count, "#00F0D0"),
            ("5 GHz APs", _vm.Band5Count, "#4C7DFF"),
            ("Dead Zone Spots", _vm.CoverageSpots.Count(x => x.IsDeadZone), "#A855F7")
        };

        int maxC = Math.Max(1, items.Max(x => x.Count));
        float barX = 190f, barMaxW = Math.Max(120f, w - 260f), y = 62f;
        foreach (var (lbl, cnt, hex) in items)
        {
            txtPaint.Color = SKColor.Parse("#94A3B8");
            canvas.DrawText(lbl, 20f, y + 16f, SKTextAlign.Left, lblFont, txtPaint);
            fill.Color = SKColor.Parse("#162038");
            canvas.DrawRoundRect(SKRect.Create(barX, y, barMaxW, 24f), 5f, 5f, fill);
            fill.Color = SKColor.Parse(hex);
            float bw = (cnt / (float)maxC) * barMaxW;
            if (bw > 2f) canvas.DrawRoundRect(SKRect.Create(barX, y, bw, 24f), 5f, 5f, fill);
            txtPaint.Color = SKColor.Parse("#F1F5F9");
            canvas.DrawText(cnt.ToString(), barX + barMaxW + 12f, y + 17f, SKTextAlign.Left, titleFont, txtPaint);
            y += 42f;
        }

        txtPaint.Color = SKColor.Parse("#64748B");
        canvas.DrawText("Use Environment Digital Twin for 2D/3D spatial room overlay. Measured room coverage requires logging spots in each room.",
            18f, h - 16f, SKTextAlign.Left, lblFont, txtPaint);
    }
}
