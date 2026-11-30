using System.Windows;
using System.Windows.Media;

namespace ResMonitor.Controls;

/// <summary>Thin rounded fill bar (0..100) in the Fluent progress-bar style.</summary>
public sealed class Meter : FrameworkElement
{
    private static readonly Brush Track = Frozen(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double?), typeof(Meter),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(Meter),
        new FrameworkPropertyMetadata(Brushes.DeepSkyBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public double? Value
    {
        get => (double?)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public Brush? Fill
    {
        get => (Brush?)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        var r = h / 2;
        dc.DrawRoundedRectangle(Track, null, new Rect(0, 0, w, h), r, r);

        var pct = Math.Clamp(Value ?? 0, 0, 100);
        if (pct <= 0) return;

        var fillWidth = Math.Max(h, w * pct / 100);
        dc.DrawRoundedRectangle(Fill ?? Brushes.DeepSkyBlue, null, new Rect(0, 0, fillWidth, h), r, r);
    }

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
