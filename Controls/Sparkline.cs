using System.Windows;
using System.Windows.Media;

namespace ResMonitor.Controls;

/// <summary>
/// Minimal sparkline: right-aligned history, soft area fill and a highlighted last point.
/// </summary>
public sealed class Sparkline : FrameworkElement
{
    private const int MaxPoints = 48;

    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(object), typeof(Sparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(Brushes.DeepSkyBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public object? Values
    {
        get => GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public Brush? Stroke
    {
        get => (Brush?)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var raw = Values as double[];
        if (raw is null || raw.Length < 2) return;

        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 4 || h <= 4) return;

        // Right-aligned history: pad the missing past with the oldest value so the
        // line stays flat instead of drawing a stray tick near the right edge.
        var values = new double[MaxPoints];
        var padCount = MaxPoints - raw.Length;
        for (var i = 0; i < padCount; i++)
            values[i] = raw[0];
        Array.Copy(raw, 0, values, padCount, raw.Length);

        var max = 0d;
        foreach (var v in values)
            if (v > max) max = v;
        if (max <= 0) max = 1;
        max *= 1.18;

        var pad = 3d;
        var step = w / (MaxPoints - 1);
        var startX = 0d;
        var points = new Point[values.Length];

        for (var i = 0; i < values.Length; i++)
        {
            var normalized = Math.Clamp(values[i] / max, 0, 1);
            points[i] = new Point(startX + i * step, h - pad - normalized * (h - pad * 2));
        }

        var color = Stroke is SolidColorBrush solid ? solid.Color : Colors.DeepSkyBlue;
        var areaColor = Color.FromArgb(0x4C, color.R, color.G, color.B);
        var clearColor = Color.FromArgb(0x00, color.R, color.G, color.B);

        var area = new StreamGeometry();
        using (var ctx = area.Open())
        {
            ctx.BeginFigure(new Point(points[0].X, h), true, true);
            ctx.LineTo(points[0], false, false);
            foreach (var p in points.Skip(1))
                ctx.LineTo(p, false, false);
            ctx.LineTo(new Point(points[^1].X, h), false, false);
        }

        area.Freeze();

        var fill = new LinearGradientBrush(areaColor, clearColor, new Point(0, 0), new Point(0, 1));
        fill.Freeze();
        dc.DrawGeometry(fill, null, area);

        var line = new StreamGeometry();
        using (var ctx = line.Open())
        {
            ctx.BeginFigure(points[0], false, false);
            foreach (var p in points.Skip(1))
                ctx.LineTo(p, true, false);
        }

        line.Freeze();

        var pen = new Pen(Stroke ?? Brushes.DeepSkyBlue, 1.5)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();

        dc.DrawGeometry(null, pen, line);
        dc.DrawEllipse(Stroke, null, points[^1], 2.1, 2.1);
    }
}
