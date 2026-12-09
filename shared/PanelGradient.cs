using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace HENGINE;

/// <summary>
/// WPF draws a (0,0)-&gt;(1,1) gradient in unit space and then stretches it, so on a non-square
/// box the colour bands are skewed (t = x/2W + y/2H). Avalonia measures the gradient in real
/// space, which looks different. This reproduces the WPF geometry - same technique used for
/// HIDE's window outline glow (see HIDE/PanelGradient.cs).
/// </summary>
public static class PanelGradient
{
    public static readonly AttachedProperty<bool> EnabledProperty =
        AvaloniaProperty.RegisterAttached<Border, bool>("Enabled", typeof(PanelGradient));

    public static bool GetEnabled(Border b) => b.GetValue(EnabledProperty);
    public static void SetEnabled(Border b, bool v) => b.SetValue(EnabledProperty, v);

    /// <summary>
    /// Stretches the corner glow over larger boxes. The gradient position of a point is
    /// t = x/2W + y/2H, so the far corner of ANY box sits at t = 1.0 (background dark) and
    /// edges longer than ~300px visibly dissolve midway ("cropped" borders). Dividing t by
    /// Span keeps the whole perimeter in the visible gold-to-bronze range: 1.0 = the window
    /// outline's original corner glow, 2.5 = full-frame gold for editor panels.
    /// </summary>
    public static readonly AttachedProperty<double> SpanProperty =
        AvaloniaProperty.RegisterAttached<Border, double>("Span", typeof(PanelGradient), 1.0);

    public static double GetSpan(Border b) => b.GetValue(SpanProperty);
    public static void SetSpan(Border b, double v) => b.SetValue(SpanProperty, v);

    static PanelGradient()
    {
        EnabledProperty.Changed.AddClassHandler<Border>((b, e) =>
        {
            if (e.NewValue is true)
            {
                b.SizeChanged += (_, _) => Apply(b);
                Apply(b);
            }
        });
        SpanProperty.Changed.AddClassHandler<Border>((b, _) => { if (GetEnabled(b)) Apply(b); });
    }

    private static void Apply(Border b)
    {
        double w = b.Bounds.Width, h = b.Bounds.Height;
        if (w <= 0 || h <= 0) return;

        double span = GetSpan(b);
        if (span <= 0) span = 1.0;
        double a = 1.0 / (2 * w), c = 1.0 / (2 * h);
        double n = a * a + c * c;
        var end = new Point(a / n * span, c / n * span);

        // A resize calls this every frame: reuse the brush and only move its end point.
        if (b.BorderBrush is LinearGradientBrush existing && existing.GradientStops.Count == 5)
        {
            if (existing.EndPoint.Point != end) existing.EndPoint = new RelativePoint(end, RelativeUnit.Absolute);
            return;
        }

        b.BorderBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Absolute),
            EndPoint = new RelativePoint(end, RelativeUnit.Absolute),
            GradientStops =
            {
                new GradientStop(Color.Parse("#FFC94A"), 0.0),
                new GradientStop(Color.Parse("#FFB020"), 0.08),
                new GradientStop(Color.Parse("#3A3A4A"), 0.45),
                new GradientStop(Color.Parse("#1E1E2A"), 0.8),
                new GradientStop(Color.Parse("#1E1E2A"), 1.0),
            }
        };
    }
}
