using System.Windows;
using System.Windows.Media;

namespace Jichuan.App.Controls;

/// <summary>速度曲线：把最近一段速度采样画成折线（含网格与基线）。</summary>
public sealed class SpeedChart : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IEnumerable<double>), typeof(SpeedChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(SpeedChart),
        new FrameworkPropertyMetadata(Brushes.DodgerBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush), typeof(Brush), typeof(SpeedChart),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public IEnumerable<double>? Values
    {
        get => (IEnumerable<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public Brush GridBrush
    {
        get => (Brush)GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        var pen = new Pen(GridBrush, 1) { DashStyle = DashStyles.Dash };
        for (int i = 1; i <= 3; i++)
        {
            double y = h * i / 4.0;
            dc.DrawLine(pen, new Point(0, y), new Point(w, y));
        }

        var values = Values?.ToArray() ?? Array.Empty<double>();
        if (values.Length < 2)
        {
            var empty = new Pen(GridBrush, 1);
            dc.DrawLine(empty, new Point(0, h - 1), new Point(w, h - 1));
            return;
        }

        double max = values.Max();
        if (max <= 0) max = 1;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            double step = w / (values.Length - 1);
            for (int i = 0; i < values.Length; i++)
            {
                var p = new Point(i * step, h - (values[i] / max) * (h - 6));
                if (i == 0) ctx.BeginFigure(p, false, false);
                else ctx.LineTo(p, true, false);
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, new Pen(Stroke, 2)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        }, geo);
    }
}
