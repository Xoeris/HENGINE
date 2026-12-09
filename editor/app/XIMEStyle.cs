using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace HENGINE;

/// <summary>
/// The Inspector's field "well": a rounded dark box (#2A2A2D, 8px corners, 30px tall) that holds a field, as in the design
/// reference. The Transform rows use it around an axis letter, a number box and a unit; <see cref="ValueWell"/> builds on it.
/// </summary>
public class XimeWell : Border
{
    public XimeWell()
    {
        Background = new SolidColorBrush(Color.Parse("#2A2A2D"));
        CornerRadius = new CornerRadius(8);
        Height = 30;
        Padding = new Thickness(10, 0);
    }
}

/// <summary>
/// The Inspector's number field (the "Size / Space" wells of the design reference): a rounded dark well with the value
/// centred and an optional unit on the right. Type a number, or drag across the well to scrub it; a faint accent fill
/// shows where the value sits between Minimum and Maximum.
/// </summary>
public sealed class ValueWell : XimeWell
{
    private readonly TextBox _box;
    private readonly Border _fill;
    private readonly TextBlock _unit;
    private int _clicks;
    private bool _drag, _moved, _syncing, _editing;   // _editing: a plain click put the caret in the number
    private Point _down;
    private double _downValue;

    public double Minimum { get; set; } = 0;
    public double Maximum { get; set; } = 1;
    public double Step { get; set; }
    public string Format { get; set; } = "0.##";
    public string Unit { get => _unit.Text ?? ""; set { _unit.Text = value; _unit.IsVisible = value.Length > 0; } }
    public bool ShowFill { get => _fill.IsVisible; set => _fill.IsVisible = value; }

    private double _value;
    private double? _default;
    public double Value
    {
        get => _value;
        set { _value = value; _default ??= value; Sync(); }
    }

    /// <summary>What Reset (right click) puts back: the setting's own default when the creator knows it, else the value the field first showed.</summary>
    public double DefaultValue { get => _default ?? _value; set => _default = value; }

    public event Action<double>? ValueChanged;

    public ValueWell()
    {
        Padding = new Thickness(0);
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.SizeWestEast);
        Focusable = true;   // Enter / Escape move focus here, out of the number

        _fill = new Border { Background = new SolidColorBrush(Color.Parse("#26FFC94A")), HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };
        _box = new TextBox
        {
            Classes = { "bare" }, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0), MinHeight = 0, Height = 30,
            FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#E6E6EA")), TextAlignment = TextAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center, Cursor = new Cursor(StandardCursorType.Ibeam),
        };
        _unit = new TextBlock { FontSize = 10, Foreground = new SolidColorBrush(Color.Parse("#8C8C96")), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 10, 0), IsHitTestVisible = false, IsVisible = false };
        var grid = new Grid();
        grid.Children.Add(_fill); grid.Children.Add(_box); grid.Children.Add(_unit);
        Child = grid;

        // right click: Cut / Copy / Paste, and Reset below them
        MenuFlyout BuildMenu()
        {
            var cut = new MenuItem { Header = "Cut" }; cut.Click += (_, _) => _box.Cut();
            var copy = new MenuItem { Header = "Copy" }; copy.Click += (_, _) => _box.Copy();
            var paste = new MenuItem { Header = "Paste" }; paste.Click += (_, _) => _box.Paste();
            var reset = new MenuItem { Header = "Reset" }; reset.Click += (_, _) => { _editing = false; Set(DefaultValue); Sync(); };
            var fly = new MenuFlyout();
            fly.Items.Add(cut); fly.Items.Add(copy); fly.Items.Add(paste); fly.Items.Add(new Separator()); fly.Items.Add(reset);
            return fly;
        }
        _box.ContextFlyout = BuildMenu();
        ContextFlyout = BuildMenu();

        _box.LostFocus += (_, _) => { _editing = false; Commit(); };
        _box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); _editing = false; Focus(); e.Handled = true; } };
        // Escape leaves the number without applying what was typed (tunnel: before the text box sees the key)
        _box.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            _editing = false; Sync(); Focus();
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // scrub: press on the well outside the text caret area and drag horizontally
        AddHandler(PointerPressedEvent, OnDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnMove, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnUp, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Sync();
    }

    private void OnDown(object? s, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || _editing) return;   // typing: the text box gets the click
        _drag = true; _moved = false; _down = e.GetPosition(this); _downValue = _value;
        _clicks = e.ClickCount;
        e.Handled = true;   // keep the press from focusing the text box, or every later drag would be read as typing
    }

    private void OnMove(object? s, PointerEventArgs e)
    {
        if (!_drag) return;
        var p = e.GetPosition(this);
        if (!_moved && Math.Abs(p.X - _down.X) < 4) return;
        if (!_moved) { _moved = true; e.Pointer.Capture(this); }
        double range = Maximum - Minimum;
        double v = _downValue + (p.X - _down.X) / Math.Max(Bounds.Width, 1) * range * (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0.1 : 1);
        Set(v);
        e.Handled = true;
    }

    private void OnUp(object? s, PointerReleasedEventArgs e)
    {
        if (!_drag) return;
        _drag = false;
        if (_moved) { e.Pointer.Capture(null); e.Handled = true; }
        else if (e.InitialPressMouseButton == MouseButton.Left && _clicks >= 2) { _editing = true; _box.Focus(); _box.SelectAll(); }   // only a double click types a number
    }

    private void Set(double v)
    {
        v = Math.Clamp(v, Minimum, Maximum);
        if (Step > 0) v = Math.Round(v / Step) * Step;
        if (Math.Abs(v - _value) < 1e-12) return;
        _value = v; Sync();
        ValueChanged?.Invoke(v);
    }

    private void Commit()
    {
        if (_syncing) return;
        if (double.TryParse((_box.Text ?? "").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) Set(v);
        Sync();
    }

    private void Sync()
    {
        _syncing = true;
        _box.Text = _value.ToString(Format, CultureInfo.InvariantCulture);
        double span = Maximum - Minimum;
        double f = span > 0 ? Math.Clamp((_value - Minimum) / span, 0, 1) : 0;
        _fill.Width = Math.Max(0, Bounds.Width * f);
        _fill.Height = double.NaN;
        _syncing = false;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e) { base.OnSizeChanged(e); Sync(); }
}
