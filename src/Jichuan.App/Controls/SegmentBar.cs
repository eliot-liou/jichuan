using System.Windows;
using System.Windows.Media;

namespace Jichuan.App.Controls;

/// <summary>分片进度条：把进度画成一排小方块（IDM 风格的分段可视化）。</summary>
public sealed class SegmentBar : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(SegmentBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.Register(
        nameof(Segments), typeof(int), typeof(SegmentBar),
        new FrameworkPropertyMetadata(16, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillBrushProperty = DependencyProperty.Register(
        nameof(FillBrush), typeof(Brush), typeof(SegmentBar),
        new FrameworkPropertyMetadata(Brushes.DodgerBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(SegmentBar),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PartBrushProperty = DependencyProperty.Register(
        nameof(PartBrush), typeof(Brush), typeof(SegmentBar),
        new FrameworkPropertyMetadata(Brushes.LightSteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GapProperty = DependencyProperty.Register(
        nameof(Gap), typeof(double), typeof(SegmentBar),
        new FrameworkPropertyMetadata(2.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public int Segments
    {
        get => (int)GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public Brush FillBrush
    {
        get => (Brush)GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    /// <summary>进行中那一整段的颜色（对应 Electron .segbar i.part）。</summary>
    public Brush PartBrush
    {
        get => (Brush)GetValue(PartBrushProperty);
        set => SetValue(PartBrushProperty, value);
    }

    public double Gap
    {
        get => (double)GetValue(GapProperty);
        set => SetValue(GapProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        int n = Math.Max(1, Segments);
        double gap = Math.Max(0, Gap);
        double segW = (w - gap * (n - 1)) / n;
        if (segW <= 0) { n = 1; segW = w; }

        double progress = Math.Clamp(Value, 0, 1);
        var fill = FillBrush;
        var track = TrackBrush;
        var part = PartBrush;

        // 与 Electron 版 segbarHtml 一致：整段点亮；未满时「进行中」的下一整段用浅色
        int on = (int)Math.Floor(progress * n);
        bool hasPart = on < n && progress < 1.0;

        for (int i = 0; i < n; i++)
        {
            var rect = new Rect(i * (segW + gap), 0, segW, h);
            if (i < on)
                dc.DrawRectangle(fill, null, rect);
            else if (i == on && hasPart)
                dc.DrawRectangle(part, null, rect);
            else
                dc.DrawRectangle(track, null, rect);
        }
    }
}
