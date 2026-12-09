using System;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace HENGINE;

/// <summary>
/// The colour picker of the Xoeris inspector, with every way of picking a colour Blender's picker has, plus more:
/// Wheel (hue around, saturation outward, value slider), Square (saturation / value square with a hue strip), and RGB, HSV and
/// HSL sliders. A hex field, and the old / new swatch, stay under every mode. The chosen mode is remembered.
/// Colours are 0..1 floats, the same values the material sockets hold.
/// </summary>
public sealed class XimeColorPicker : UserControl
{
    public enum PickMode { Wheel, Square, Rgb, Hsv, Hsl }
    private static PickMode s_lastMode = PickMode.Wheel;

    public event Action<float, float, float>? ColorChanged;

    private double _h, _s, _v;   // the master state is HSV, so hue survives grey / black
    private readonly Color _original;
    private readonly StackPanel _body = new() { Spacing = 6 };
    private readonly ContentControl _modeHost = new();
    private readonly Border _newSwatch = new() { CornerRadius = new CornerRadius(0, 6, 6, 0), Height = 26 };
    private readonly TextBox _hex = new() { FontSize = 12, Width = 92, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ToggleButton[] _tabs = new ToggleButton[5];
    private bool _updating;
    private ColorField? _field;
    private XimeProgressBar[] _bars = Array.Empty<XimeProgressBar>();
    private XimeProgressBar? _valueBar;

    public XimeColorPicker(float r, float g, float b)
    {
        _original = ToColor(r, g, b);
        (_h, _s, _v) = RgbToHsv(Math.Clamp(r, 0, 1), Math.Clamp(g, 0, 1), Math.Clamp(b, 0, 1));
        Width = 248;

        var tabs = new UniformGrid { Columns = 5, Margin = new Thickness(0, 0, 0, 2) };
        string[] names = { "Wheel", "Square", "RGB", "HSV", "HSL" };
        for (int i = 0; i < 5; i++)
        {
            int idx = i;
            var t = new ToggleButton { Content = names[i], FontSize = 10, Padding = new Thickness(2, 3), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
            t.Click += (_, _) => SetMode((PickMode)idx);
            _tabs[i] = t;
            tabs.Children.Add(t);
        }
        _body.Children.Add(tabs);
        _body.Children.Add(_modeHost);

        // old | new swatches and the hex code
        var swatches = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
        var oldSwatch = new Border { CornerRadius = new CornerRadius(6, 0, 0, 6), Height = 26, Background = new SolidColorBrush(_original), Cursor = new Cursor(StandardCursorType.Hand) };
        ToolTip.SetTip(oldSwatch, "Original colour (click to go back to it)");
        oldSwatch.PointerPressed += (_, _) => { (_h, _s, _v) = RgbToHsv(_original.R / 255.0, _original.G / 255.0, _original.B / 255.0); Changed(); };
        Grid.SetColumn(_newSwatch, 1);
        swatches.Children.Add(oldSwatch); swatches.Children.Add(_newSwatch);
        var bottom = new DockPanel { LastChildFill = true };
        var hexLabel = new TextBlock { Text = "Hex", FontSize = 11, Foreground = new SolidColorBrush(Color.Parse("#A4A4AD")), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        DockPanel.SetDock(hexLabel, Dock.Left);
        DockPanel.SetDock(_hex, Dock.Left);
        bottom.Children.Add(hexLabel); bottom.Children.Add(_hex);
        bottom.Children.Add(new Border { Margin = new Thickness(8, 0, 0, 0), Child = swatches });
        _hex.LostFocus += (_, _) => CommitHex();
        _hex.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { CommitHex(); e.Handled = true; }
            else if (e.Key == Key.Escape) { RefreshAll(); e.Handled = true; }
        };
        _body.Children.Add(bottom);
        Content = _body;
        SetMode(s_lastMode);
    }

    // ── wells: any colour in the editor opens this picker ──
    /// <summary>A swatch button that opens the picker. get = the current colour (0..1 rgb), set = called live while picking.</summary>
    public static Button Well(Func<float[]> get, Action<float, float, float> set, double width = double.NaN, double height = 26)
    {
        var swatch = new Border { CornerRadius = new CornerRadius(6), BorderBrush = new SolidColorBrush(Color.Parse("#3A3A48")), BorderThickness = new Thickness(1) };
        void Paint() { var c = get(); swatch.Background = new SolidColorBrush(ToColor(c[0], c[Math.Min(1, c.Length - 1)], c[Math.Min(2, c.Length - 1)])); }
        Paint();
        var btn = new Button
        {
            Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Width = width, Height = height,
            HorizontalAlignment = double.IsNaN(width) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, Content = swatch,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        AttachTo(btn, get, (r, g, b) => { set(r, g, b); Paint(); });
        return btn;
    }

    /// <summary>Gives an existing control a picker flyout (built fresh on every open, so "original" is the current colour).
    /// A button opens it on click; any other control (a swatch Border) on a left press.</summary>
    public static void AttachTo(Control target, Func<float[]> get, Action<float, float, float> set)
    {
        var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        flyout.Opening += (_, _) =>
        {
            var c = get();
            var picker = new XimeColorPicker(c[0], c[Math.Min(1, c.Length - 1)], c[Math.Min(2, c.Length - 1)]);
            picker.ColorChanged += set;
            flyout.Content = picker;
        };
        if (target is Button button) { button.Flyout = flyout; return; }
        FlyoutBase.SetAttachedFlyout(target, flyout);
        target.Cursor = new Cursor(StandardCursorType.Hand);
        target.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(target).Properties.IsLeftButtonPressed) return;
            FlyoutBase.ShowAttachedFlyout(target);
            e.Handled = true;
        };
    }

    // ── modes ──
    private void SetMode(PickMode m)
    {
        s_lastMode = m;
        for (int i = 0; i < 5; i++) _tabs[i].IsChecked = i == (int)m;
        _field = null; _valueBar = null; _bars = Array.Empty<XimeProgressBar>();
        var panel = new StackPanel { Spacing = 4 };
        switch (m)
        {
            case PickMode.Wheel:
                _field = new ColorField(this, square: false) { Width = 200, Height = 200, HorizontalAlignment = HorizontalAlignment.Center };
                panel.Children.Add(_field);
                _valueBar = Bar(0, 1, v => { _v = v; Changed(); });
                panel.Children.Add(Row("Value", _valueBar));
                break;
            case PickMode.Square:
                _field = new ColorField(this, square: true) { Width = 236, Height = 170, HorizontalAlignment = HorizontalAlignment.Center };
                panel.Children.Add(_field);
                var hue = new HueStrip(this) { Height = 16, Margin = new Thickness(0, 2, 0, 0) };
                panel.Children.Add(hue);
                break;
            case PickMode.Rgb:
                _bars = new[]
                {
                    Bar(0, 1, _ => FromRgbBars()), Bar(0, 1, _ => FromRgbBars()), Bar(0, 1, _ => FromRgbBars()),
                };
                panel.Children.Add(Row("R", _bars[0])); panel.Children.Add(Row("G", _bars[1])); panel.Children.Add(Row("B", _bars[2]));
                break;
            case PickMode.Hsv:
                _bars = new[]
                {
                    Bar(0, 360, v => { _h = v / 360.0; Changed(); }, "0"), Bar(0, 1, v => { _s = v; Changed(); }), Bar(0, 1, v => { _v = v; Changed(); }),
                };
                panel.Children.Add(Row("H", _bars[0])); panel.Children.Add(Row("S", _bars[1])); panel.Children.Add(Row("V", _bars[2]));
                break;
            case PickMode.Hsl:
                _bars = new[] { Bar(0, 360, _ => FromHslBars(), "0"), Bar(0, 1, _ => FromHslBars()), Bar(0, 1, _ => FromHslBars()) };
                panel.Children.Add(Row("H", _bars[0])); panel.Children.Add(Row("S", _bars[1])); panel.Children.Add(Row("L", _bars[2]));
                break;
        }
        _modeHost.Content = panel;
        RefreshAll();
    }

    private XimeProgressBar Bar(double min, double max, Action<double> changed, string format = "0.000")
    {
        var bar = new XimeProgressBar { Minimum = min, Maximum = max, ProgressStyle = XimeProgressStyle.Pill, IsSeekable = true, ValueFormat = format, Height = 26 };
        bar.ValueChanged += (_, _) => { if (!_updating) changed(bar.Value); };
        return bar;
    }

    private static Control Row(string label, Control c)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("34,*") };
        g.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = new SolidColorBrush(Color.Parse("#A4A4AD")), VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(c, 1);
        g.Children.Add(c);
        return g;
    }

    private void FromRgbBars() { (_h, _s, _v) = RgbToHsv(_bars[0].Value, _bars[1].Value, _bars[2].Value, _h); Changed(); }
    private void FromHslBars()
    {
        var (r, g, b) = HslToRgb(_bars[0].Value / 360.0, _bars[1].Value, _bars[2].Value);
        (_, _s, _v) = RgbToHsv(r, g, b, _h);
        _h = _bars[0].Value / 360.0;
        Changed(skipBars: true);
    }

    private void CommitHex()
    {
        string s = (_hex.Text ?? "").Trim().TrimStart('#');
        if (s.Length == 3) s = string.Concat(s[0], s[0], s[1], s[1], s[2], s[2]);
        if (s.Length == 6 && int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int x))
        {
            (_h, _s, _v) = RgbToHsv(((x >> 16) & 255) / 255.0, ((x >> 8) & 255) / 255.0, (x & 255) / 255.0, _h);
            Changed();
        }
        else RefreshAll();
    }

    // ── state ──
    internal double Hue { get => _h; set { _h = Math.Clamp(value, 0, 1); Changed(); } }
    internal double Sat => _s;
    internal double Val => _v;
    internal void SetSV(double s, double v) { _s = Math.Clamp(s, 0, 1); _v = Math.Clamp(v, 0, 1); Changed(); }
    internal void SetHS(double h, double s) { _h = h - Math.Floor(h); _s = Math.Clamp(s, 0, 1); Changed(); }

    private void Changed(bool skipBars = false)
    {
        var (r, g, b) = HsvToRgb(_h, _s, _v);
        RefreshAll(skipBars);
        ColorChanged?.Invoke((float)r, (float)g, (float)b);
    }

    private void RefreshAll(bool skipBars = false)
    {
        _updating = true;
        var (r, g, b) = HsvToRgb(_h, _s, _v);
        var c = ToColor((float)r, (float)g, (float)b);
        _newSwatch.Background = new SolidColorBrush(c);
        _hex.Text = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        if (_valueBar != null) _valueBar.Value = _v;
        if (!skipBars && _bars.Length == 3)
        {
            switch (s_lastMode)
            {
                case PickMode.Rgb: _bars[0].Value = r; _bars[1].Value = g; _bars[2].Value = b; break;
                case PickMode.Hsv: _bars[0].Value = _h * 360; _bars[1].Value = _s; _bars[2].Value = _v; break;
                case PickMode.Hsl:
                    var (hh, ss, ll) = RgbToHsl(r, g, b, _h);
                    _bars[0].Value = hh * 360; _bars[1].Value = ss; _bars[2].Value = ll; break;
            }
        }
        _field?.Refresh();
        _updating = false;
    }

    // ── colour maths ──
    private static Color ToColor(float r, float g, float b) =>
        Color.FromRgb((byte)Math.Round(Math.Clamp(r, 0, 1) * 255), (byte)Math.Round(Math.Clamp(g, 0, 1) * 255), (byte)Math.Round(Math.Clamp(b, 0, 1) * 255));

    internal static (double r, double g, double b) HsvToRgb(double h, double s, double v)
    {
        h = (h - Math.Floor(h)) * 6.0;
        int i = (int)Math.Floor(h) % 6;
        double f = h - Math.Floor(h), p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));
        return i switch { 0 => (v, t, p), 1 => (q, v, p), 2 => (p, v, t), 3 => (p, q, v), 4 => (t, p, v), _ => (v, p, q) };
    }

    // keepHue: the hue to keep when the colour has none (grey)
    internal static (double h, double s, double v) RgbToHsv(double r, double g, double b, double keepHue = 0)
    {
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        double h = keepHue;
        if (d > 1e-9)
        {
            if (max == r) h = ((g - b) / d) / 6.0;
            else if (max == g) h = ((b - r) / d + 2) / 6.0;
            else h = ((r - g) / d + 4) / 6.0;
            h -= Math.Floor(h);
        }
        return (h, max > 1e-9 ? d / max : 0, max);
    }

    private static (double h, double s, double l) RgbToHsl(double r, double g, double b, double keepHue)
    {
        var (h, _, _) = RgbToHsv(r, g, b, keepHue);
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), l = (max + min) / 2, d = max - min;
        double s = d < 1e-9 ? 0 : d / (1 - Math.Abs(2 * l - 1));
        return (h, Math.Clamp(s, 0, 1), l);
    }

    private static (double r, double g, double b) HslToRgb(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s;
        double v = l + c / 2, sv = v > 1e-9 ? c / v : 0;
        return HsvToRgb(h, sv, v);
    }

    // ── the wheel / square field ──
    private sealed class ColorField : Control
    {
        private readonly XimeColorPicker _p;
        private readonly bool _square;
        private WriteableBitmap? _bmp;
        private double _builtFor = -1;
        private bool _drag;

        public ColorField(XimeColorPicker p, bool square) { _p = p; _square = square; Cursor = new Cursor(StandardCursorType.Cross); }

        public void Refresh() => InvalidateVisual();

        // the wheel depends on value, the square on hue: rebuild the image only when that changes
        private void Build(int w, int h)
        {
            double key = _square ? _p._h : _p._v;
            if (_bmp != null && _bmp.PixelSize.Width == w && _bmp.PixelSize.Height == h && Math.Abs(key - _builtFor) < 1e-6) return;
            _builtFor = key;
            _bmp?.Dispose();
            _bmp = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            var px = new int[w * h];
            double cx = w / 2.0, cy = h / 2.0, R = Math.Min(w, h) / 2.0 - 1;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    double r, g, b, a = 1;
                    if (_square) (r, g, b) = HsvToRgb(_p._h, x / (double)(w - 1), 1 - y / (double)(h - 1));
                    else
                    {
                        double dx = x + 0.5 - cx, dy = y + 0.5 - cy, dist = Math.Sqrt(dx * dx + dy * dy);
                        a = Math.Clamp(R - dist + 0.5, 0, 1);   // anti-aliased rim
                        double hue = Math.Atan2(-dy, dx) / (2 * Math.PI);
                        (r, g, b) = HsvToRgb(hue, Math.Min(dist / R, 1), _p._v);
                    }
                    int A = (int)(a * 255);
                    px[y * w + x] = (A << 24) | ((int)(r * a * 255) << 16) | ((int)(g * a * 255) << 8) | (int)(b * a * 255);
                }
            using var fb = _bmp.Lock();
            for (int y = 0; y < h; y++) Marshal.Copy(px, y * w, fb.Address + y * fb.RowBytes, w);
        }

        public override void Render(DrawingContext dc)
        {
            int w = Math.Max(2, (int)Bounds.Width), h = Math.Max(2, (int)Bounds.Height);
            Build(w, h);
            if (_bmp != null) dc.DrawImage(_bmp, new Rect(0, 0, w, h));
            Point m;
            if (_square) m = new Point(_p._s * (w - 1), (1 - _p._v) * (h - 1));
            else
            {
                double R = Math.Min(w, h) / 2.0 - 1, ang = _p._h * 2 * Math.PI;
                m = new Point(w / 2.0 + Math.Cos(ang) * _p._s * R, h / 2.0 - Math.Sin(ang) * _p._s * R);
            }
            dc.DrawEllipse(null, new Pen(Brushes.Black, 3), m, 6, 6);
            dc.DrawEllipse(null, new Pen(Brushes.White, 1.5), m, 6, 6);
        }

        private void Pick(Point p)
        {
            double w = Bounds.Width, h = Bounds.Height;
            if (_square) _p.SetSV(p.X / Math.Max(w - 1, 1), 1 - p.Y / Math.Max(h - 1, 1));
            else
            {
                double R = Math.Min(w, h) / 2.0 - 1, dx = p.X - w / 2.0, dy = p.Y - h / 2.0;
                _p.SetHS(Math.Atan2(-dy, dx) / (2 * Math.PI), Math.Sqrt(dx * dx + dy * dy) / R);
            }
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _drag = true; e.Pointer.Capture(this); Pick(e.GetPosition(this)); e.Handled = true;
        }
        protected override void OnPointerMoved(PointerEventArgs e) { base.OnPointerMoved(e); if (_drag) Pick(e.GetPosition(this)); }
        protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); _drag = false; e.Pointer.Capture(null); }
    }

    // ── the hue strip under the square ──
    private sealed class HueStrip : Control
    {
        private readonly XimeColorPicker _p;
        private bool _drag;
        public HueStrip(XimeColorPicker p) { _p = p; Cursor = new Cursor(StandardCursorType.SizeWestEast); }

        public override void Render(DrawingContext dc)
        {
            var stops = new GradientStops();
            for (int i = 0; i <= 6; i++)
            {
                var (r, g, b) = HsvToRgb(i / 6.0, 1, 1);
                stops.Add(new GradientStop(ToColor((float)r, (float)g, (float)b), i / 6.0));
            }
            var brush = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative), GradientStops = stops };
            dc.DrawRectangle(brush, null, new Rect(Bounds.Size), 4, 4);
            double x = _p._h * Bounds.Width;
            dc.DrawRectangle(null, new Pen(Brushes.White, 2), new Rect(x - 3, 0, 6, Bounds.Height), 2, 2);
        }

        private void Pick(Point p) { _p.Hue = Math.Clamp(p.X / Math.Max(Bounds.Width, 1), 0, 0.9999); InvalidateVisual(); }
        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _drag = true; e.Pointer.Capture(this); Pick(e.GetPosition(this)); e.Handled = true;
        }
        protected override void OnPointerMoved(PointerEventArgs e) { base.OnPointerMoved(e); if (_drag) Pick(e.GetPosition(this)); }
        protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); _drag = false; e.Pointer.Capture(null); }
    }
}
