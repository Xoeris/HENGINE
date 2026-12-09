using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HENGINE;

/// <summary>
/// Every slider in the app takes typed values (Blender's number fields): double-click the slider, or click the value
/// readout next to it, and type. The typed value isn't held to the slider's built-in range: when it's outside, the
/// range grows to include it, so a slider's Minimum / Maximum are only its dragging range, not a limit.
/// Enter applies, Esc cancels; simple arithmetic works ("2*3.5", "10/4", "-0.5+1").
/// Installed once for the whole app (App.OnFrameworkInitializationCompleted) through class handlers, so sliders built
/// in XAML and in code both get it without changes.
/// </summary>
public static class SliderTyping
{
    private static bool _installed;
    private static Slider? _pressSlider;
    private static double _pressValue;
    private static DateTime _pressAt;

    public static void Install()
    {
        if (_installed) return;
        _installed = true;

        // slider: remember the value before the first click moves it, so a double-click edits the value it had
        InputElement.PointerPressedEvent.AddClassHandler<Slider>((s, e) =>
        {
            if (!e.GetCurrentPoint(s).Properties.IsLeftButtonPressed) return;
            if (e.ClickCount >= 2)
            {
                if (ReferenceEquals(_pressSlider, s) && (DateTime.UtcNow - _pressAt).TotalMilliseconds < 700) s.Value = _pressValue;
                e.Handled = true;
                Dispatcher.UIThread.Post(() => Edit(s, s));
                return;
            }
            _pressSlider = s; _pressValue = s.Value; _pressAt = DateTime.UtcNow;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        InputElement.PointerPressedEvent.AddClassHandler<XimeProgressBar>((s, e) =>
        {
            if (!s.IsSeekable || !e.GetCurrentPoint(s).Properties.IsLeftButtonPressed) return;
            if (e.ClickCount >= 2)
            {
                e.Handled = true;
                Dispatcher.UIThread.Post(() => EditXime(s, s));
                return;
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        // the value readout beside a slider (a TextBlock holding a number, sharing the slider's parent)
        InputElement.PointerPressedEvent.AddClassHandler<TextBlock>((t, e) =>
        {
            if (!e.GetCurrentPoint(t).Properties.IsLeftButtonPressed || SliderFor(t) is not { } s) return;
            e.Handled = true;
            Edit(s, t);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        InputElement.PointerEnteredEvent.AddClassHandler<TextBlock>((t, _) =>
        {
            if (t.Cursor == null && SliderFor(t) != null)
            {
                t.Cursor = new Cursor(StandardCursorType.Ibeam);
                ToolTip.SetTip(t, "Click to type a value");
            }
        });
    }

    private static readonly Regex Number = new(@"^\s*[-+]?\d*[.,]?\d+", RegexOptions.Compiled);

    private static Slider? SliderFor(TextBlock t)
    {
        if (string.IsNullOrWhiteSpace(t.Text) || !Number.IsMatch(t.Text)) return null;
        if (t.GetVisualParent() is not Panel p) return null;
        var sliders = p.Children.OfType<Slider>().ToList();
        if (sliders.Count == 1) return sliders[0];
        // a readout inside a small panel next to the slider (e.g. StackPanel { TextBlock label, Slider, TextBlock value })
        if (sliders.Count == 0 && p.GetVisualParent() is Panel gp)
        {
            var near = gp.Children.OfType<Slider>().ToList();
            if (near.Count == 1) return near[0];
        }
        return null;
    }

    private static void Edit(Slider slider, Control anchor)
    {
        if (!slider.IsEnabled) return;
        bool whole = slider.IsSnapToTickEnabled && slider.TickFrequency >= 1 || slider.SmallChange >= 1 && slider.Maximum - slider.Minimum > 20 && Math.Abs(slider.Value % 1) < 1e-9;
        var box = new TextBox
        {
            Text = slider.Value.ToString(whole ? "0" : "0.####", CultureInfo.InvariantCulture),
            Width = Math.Max(90, anchor.Bounds.Width), FontSize = 12, MinHeight = 0, Padding = new Thickness(6, 3),
            Background = new SolidColorBrush(Color.Parse("#121218")), BorderBrush = new SolidColorBrush(Color.Parse("#FFC94A")),
            Foreground = new SolidColorBrush(Color.Parse("#F0F0F5")), CaretBrush = new SolidColorBrush(Color.Parse("#FFC94A")),
        };
        var hint = new TextBlock
        {
            Text = $"Range {Fmt(slider.Minimum)} – {Fmt(slider.Maximum)} (typing can go past it)",
            FontSize = 10, Foreground = new SolidColorBrush(Color.Parse("#888888")), Margin = new Thickness(0, 4, 0, 0),
        };
        var flyout = new Flyout
        {
            Placement = PlacementMode.Bottom,
            Content = new StackPanel { Children = { box, hint } },
        };
        bool done = false;
        void Apply()
        {
            if (done) return;
            done = true;
            if (TryEval(box.Text, out double v) && double.IsFinite(v))
            {
                if (v < slider.Minimum) slider.Minimum = v;   // the range follows the typed value
                if (v > slider.Maximum) slider.Maximum = v;
                slider.Value = v;
            }
            flyout.Hide();
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Return) { Apply(); e.Handled = true; }
            else if (e.Key == Key.Escape) { done = true; flyout.Hide(); e.Handled = true; }
        };
        flyout.Closed += (_, _) => { if (!done) Apply(); };   // clicking away keeps what was typed, like Blender
        flyout.ShowAt(anchor);
        Dispatcher.UIThread.Post(() => { box.Focus(); box.SelectAll(); }, DispatcherPriority.Input);
    }

    private static void EditXime(XimeProgressBar bar, Control anchor)
    {
        if (!bar.IsEnabled) return;
        bool whole = bar.Step >= 1 || (bar.Maximum - bar.Minimum > 20 && Math.Abs(bar.Value % 1) < 1e-9);
        var box = new TextBox
        {
            Text = bar.Value.ToString(whole ? "0" : "0.####", CultureInfo.InvariantCulture),
            Width = Math.Max(90, anchor.Bounds.Width), FontSize = 12, MinHeight = 0, Padding = new Thickness(6, 3),
            Background = new SolidColorBrush(Color.Parse("#121218")), BorderBrush = new SolidColorBrush(Color.Parse("#FFC94A")),
            Foreground = new SolidColorBrush(Color.Parse("#F0F0F5")), CaretBrush = new SolidColorBrush(Color.Parse("#FFC94A")),
        };
        var hint = new TextBlock
        {
            Text = $"Range {Fmt(bar.Minimum)} – {Fmt(bar.Maximum)} (typing can go past it)",
            FontSize = 10, Foreground = new SolidColorBrush(Color.Parse("#888888")), Margin = new Thickness(0, 4, 0, 0),
        };
        var flyout = new Flyout
        {
            Placement = PlacementMode.Bottom,
            Content = new StackPanel { Children = { box, hint } },
        };
        bool done = false;
        void Apply()
        {
            if (done) return;
            done = true;
            if (TryEval(box.Text, out double v) && double.IsFinite(v))
            {
                if (v < bar.Minimum) bar.Minimum = v;
                if (v > bar.Maximum) bar.Maximum = v;
                bar.Value = v;
            }
            flyout.Hide();
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Return) { Apply(); e.Handled = true; }
            else if (e.Key == Key.Escape) { done = true; flyout.Hide(); e.Handled = true; }
        };
        flyout.Closed += (_, _) => { if (!done) Apply(); };
        flyout.ShowAt(anchor);
        Dispatcher.UIThread.Post(() => { box.Focus(); box.SelectAll(); }, DispatcherPriority.Input);
    }

    private static string Fmt(double v) => v.ToString(Math.Abs(v) >= 100 ? "0" : "0.##", CultureInfo.InvariantCulture);

    // a number, or + - * / ( ) arithmetic; comma decimals accepted
    public static bool TryEval(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = Regex.Replace(text, @"[^\d.,+\-*/() eE]", "").Replace(',', '.');
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return true;
        try
        {
            int i = 0;
            value = Expr(s.Replace(" ", ""), ref i);
            return i >= s.Replace(" ", "").Length;
        }
        catch { return false; }
    }

    private static double Expr(string s, ref int i)
    {
        double v = Term(s, ref i);
        while (i < s.Length && (s[i] == '+' || s[i] == '-')) { char op = s[i++]; double r = Term(s, ref i); v = op == '+' ? v + r : v - r; }
        return v;
    }

    private static double Term(string s, ref int i)
    {
        double v = Factor(s, ref i);
        while (i < s.Length && (s[i] == '*' || s[i] == '/')) { char op = s[i++]; double r = Factor(s, ref i); v = op == '*' ? v * r : v / r; }
        return v;
    }

    private static double Factor(string s, ref int i)
    {
        if (i < s.Length && (s[i] == '-' || s[i] == '+')) { char sign = s[i++]; double f = Factor(s, ref i); return sign == '-' ? -f : f; }
        if (i < s.Length && s[i] == '(') { i++; double v = Expr(s, ref i); if (i < s.Length && s[i] == ')') i++; return v; }
        int start = i;
        while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.' || (s[i] is 'e' or 'E' && i > start))) i++;
        return double.Parse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
    }
}
