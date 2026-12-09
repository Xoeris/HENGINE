using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Nonlinear Animation editor (Blender's NLA): each animated object gets a row of strips; a strip plays a stored
// action. Push Down turns the selected object's keyframes into a stored action + strip; Add Strip reuses any
// stored action. Drag a strip to move it in time, select it to edit repeat / scale / blending on the right.
public sealed class NlaWindow : XoerisWindow
{
    readonly AnimationData _anim;
    readonly Func<string, string> _nameOf;
    readonly Func<string> _selectedId;
    readonly Action<string> _changed;
    readonly StackPanel _props = new() { Spacing = 4, Margin = new Thickness(8) };
    readonly TextBlock _status = new() { Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 11, Margin = new Thickness(8, 4) };
    readonly StripView _view;
    readonly ComboBox _library = new() { PlaceholderText = "Add Strip...", FontSize = 11, MinWidth = 160, Margin = new Thickness(0, 0, 4, 4) };
    (string id, NlaStrip strip)? _sel;
    bool _building;

    public NlaWindow(AnimationData anim, Func<string, string> nameOf, Func<string> selectedId, Action<string> changed)
    {
        _anim = anim; _nameOf = nameOf; _selectedId = selectedId; _changed = changed;
        Title = "Nonlinear Animation";
        Width = 1100; Height = 480;
        Background = new SolidColorBrush(Color.Parse("#0E0E14"));
        _view = new StripView(this);

        var bar = new WrapPanel { Margin = new Thickness(6) };
        var push = new Button { Content = "Push Down", FontSize = 11, Padding = new Thickness(8, 3), Margin = new Thickness(0, 0, 4, 4) };
        ToolTip.SetTip(push, "Store the selected object's keyframes as an action and put it on a strip");
        push.Click += (_, _) => PushDown();
        bar.Children.Add(push);
        _library.SelectionChanged += (_, _) => { if (!_building && _library.SelectedItem is string a) AddStrip(a); };
        bar.Children.Add(_library);
        bar.Children.Add(new TextBlock
        {
            Text = "Drag strips to move  ·  click to select  ·  X / Delete removes the selected strip",
            Foreground = new SolidColorBrush(Color.Parse("#666677")), FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0),
        });

        var side = new ScrollViewer { Width = 280, Content = _props };
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top); DockPanel.SetDock(_status, Dock.Bottom); DockPanel.SetDock(side, Dock.Right);
        root.Children.Add(bar); root.Children.Add(_status); root.Children.Add(side);
        root.Children.Add(new ScrollViewer { Content = _view });
        Content = root;
        KeyDown += (_, e) =>
        {
            if (e.Source is TextBox) return;
            if (e.Key is Key.X or Key.Delete && _sel is { } s)
            {
                _anim.Nla[s.id].Remove(s.strip);
                if (_anim.Nla[s.id].Count == 0) _anim.Nla.Remove(s.id);
                _sel = null;
                Edited("Delete strip", true);
                e.Handled = true;
            }
        };
        Opened += (_, _) => Refresh();
        ApplyChrome();
    }

    void Refresh()
    {
        _building = true;
        try
        {
            _library.Items.Clear();
            foreach (var a in _anim.ActionLibrary.Keys.OrderBy(x => x)) _library.Items.Add(a);
            _library.SelectedItem = null;
            BuildProps();
        }
        finally { _building = false; }
        _view.Height = Math.Max(120, 40 + Rows().Count * 34);
        _view.InvalidateVisual();
    }

    void Edited(string label, bool rebuild = false)
    {
        _status.Text = label;
        _changed(label);
        if (rebuild) Refresh(); else _view.InvalidateVisual();
    }

    List<string> Rows()
    {
        var ids = _anim.Nla.Keys.ToList();
        string sel = _selectedId();
        if (!string.IsNullOrEmpty(sel) && !ids.Contains(sel) && _anim.Actions.ContainsKey(sel)) ids.Add(sel);
        return ids.OrderBy(_nameOf).ToList();
    }

    void PushDown()
    {
        string id = _selectedId();
        if (string.IsNullOrEmpty(id)) { _status.Text = "Select an object first"; return; }
        var s = _anim.PushDown(id, _nameOf(id) + "Action");
        if (s == null) { _status.Text = "The selected object has no keyframes to push down"; return; }
        _sel = (id, s);
        Edited($"Pushed down {s.Action}", true);
    }

    void AddStrip(string action)
    {
        string id = _selectedId();
        if (string.IsNullOrEmpty(id)) { _status.Text = "Select an object to add the strip to"; Refresh(); return; }
        if (!_anim.Nla.TryGetValue(id, out var list)) _anim.Nla[id] = list = new List<NlaStrip>();
        float start = list.Count > 0 ? list.Max(_anim.StripEnd) + 1 : _anim.Frame;
        var s = new NlaStrip { Action = action, Start = start, Track = list.Count == 0 ? 0 : list.Max(x => x.Track) };
        list.Add(s);
        _sel = (id, s);
        Edited($"Added strip {action}", true);
    }

    // ── properties ──
    Control Num(string label, double value, double min, double max, double inc, Action<float> set)
    {
        var n = new NumericUpDown { Value = (decimal)value, Minimum = (decimal)min, Maximum = (decimal)max, Increment = (decimal)inc, FontSize = 11, Width = 120, FormatString = inc < 1 ? "0.00" : "0" };
        n.ValueChanged += (_, e) => { if (!_building && e.NewValue is decimal v) { set((float)v); Edited(label); } };
        var d = new DockPanel();
        var l = new TextBlock { Text = label, Foreground = new SolidColorBrush(Color.Parse("#D0D0DA")), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(n, Dock.Right);
        d.Children.Add(n); d.Children.Add(l);
        return d;
    }

    void BuildProps()
    {
        _props.Children.Clear();
        _props.Children.Add(new TextBlock { Text = "STRIP", Foreground = new SolidColorBrush(Color.Parse("#FFC94A")), FontSize = 10, FontWeight = FontWeight.Black });
        if (_sel is not { } sel)
        {
            _props.Children.Add(new TextBlock { Text = "Select a strip. Push Down the selected object's keyframes to make one.", Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 10.5, TextWrapping = TextWrapping.Wrap });
            return;
        }
        var s = sel.strip;
        _props.Children.Add(new TextBlock { Text = $"{_nameOf(sel.id)}  ·  {s.Action}", Foreground = Brushes.White, FontSize = 11, TextWrapping = TextWrapping.Wrap });
        var act = new ComboBox { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var a in _anim.ActionLibrary.Keys.OrderBy(x => x)) act.Items.Add(a);
        act.SelectedItem = s.Action;
        act.SelectionChanged += (_, _) => { if (!_building && act.SelectedItem is string a) { s.Action = a; Edited("Strip action", true); } };
        _props.Children.Add(act);
        _props.Children.Add(Num("Start", s.Start, -10000, 100000, 1, v => s.Start = v));
        _props.Children.Add(Num("Repeat", s.Repeat, 0.1, 100, 0.5, v => s.Repeat = v));
        _props.Children.Add(Num("Scale", s.Scale, 0.05, 20, 0.1, v => s.Scale = v));
        _props.Children.Add(Num("Influence", s.Influence, 0, 1, 0.05, v => s.Influence = v));
        _props.Children.Add(Num("Blend In", s.BlendIn, 0, 1000, 1, v => s.BlendIn = v));
        _props.Children.Add(Num("Blend Out", s.BlendOut, 0, 1000, 1, v => s.BlendOut = v));
        _props.Children.Add(Num("Track", s.Track, 0, 32, 1, v => s.Track = (int)v));
        var blend = new ComboBox { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch };
        blend.Items.Add("Replace"); blend.Items.Add("Add");
        blend.SelectedItem = s.Blend;
        blend.SelectionChanged += (_, _) => { if (!_building && blend.SelectedItem is string b) { s.Blend = b; Edited("Strip blending"); } };
        _props.Children.Add(blend);
        var mute = new CheckBox { Content = "Mute", IsChecked = s.Mute, FontSize = 11, Foreground = Brushes.White };
        mute.IsCheckedChanged += (_, _) => { if (!_building) { s.Mute = mute.IsChecked == true; Edited("Mute strip"); } };
        _props.Children.Add(mute);
        var (a0, a1) = _anim.ActionRange(s.Action);
        _props.Children.Add(new TextBlock
        {
            Text = $"Action frames {a0:0}-{a1:0}; strip ends at {_anim.StripEnd(s):0.#}. Strips play under the object's own keyframes (Push Down to hand it all to the NLA).",
            Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 10, TextWrapping = TextWrapping.Wrap,
        });
    }

    // ── strip view ──
    sealed class StripView : Control
    {
        readonly NlaWindow _w;
        const double Head = 150, RowH = 34, Top = 26;
        (string id, NlaStrip s)? _drag;
        double _dragX;
        float _origStart;

        public StripView(NlaWindow w) { _w = w; Height = 200; ClipToBounds = true; }

        (float a, float b) Range()
        {
            float a = _w._anim.FrameStart, b = _w._anim.FrameEnd;
            foreach (var l in _w._anim.Nla.Values) foreach (var s in l) { a = Math.Min(a, s.Start); b = Math.Max(b, _w._anim.StripEnd(s)); }
            return (a - 5, b + 5);
        }
        double X(float f) { var (a, b) = Range(); return Head + (f - a) / Math.Max(b - a, 1) * Math.Max(Bounds.Width - Head - 10, 50); }
        float F(double x) { var (a, b) = Range(); return (float)(a + (x - Head) / Math.Max(Bounds.Width - Head - 10, 50) * (b - a)); }

        public override void Render(DrawingContext ctx)
        {
            ctx.FillRectangle(new SolidColorBrush(Color.Parse("#15151E")), new Rect(Bounds.Size));
            var (fa, fb) = Range();
            var txt = new SolidColorBrush(Color.Parse("#9A9AAA"));
            float step = (fb - fa) > 400 ? 50 : (fb - fa) > 150 ? 20 : 10;
            for (float f = MathF.Ceiling(fa / step) * step; f <= fb; f += step)
            {
                double x = X(f);
                ctx.DrawLine(new Pen(new SolidColorBrush(Color.Parse("#23232E")), 1), new Point(x, Top), new Point(x, Bounds.Height));
                ctx.DrawText(new FormattedText(f.ToString("0", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, txt), new Point(x + 2, 6));
            }
            double cx = X(_w._anim.Frame);
            ctx.DrawLine(new Pen(new SolidColorBrush(Color.Parse("#4A9EFF")), 2), new Point(cx, 0), new Point(cx, Bounds.Height));
            var rows = _w.Rows();
            for (int r = 0; r < rows.Count; r++)
            {
                string id = rows[r];
                double y = Top + r * RowH;
                ctx.FillRectangle(new SolidColorBrush(Color.Parse(r % 2 == 0 ? "#191922" : "#1C1C26")), new Rect(0, y, Bounds.Width, RowH));
                ctx.DrawText(new FormattedText(_w._nameOf(id), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 11, Brushes.White), new Point(8, y + 9));
                if (_w._anim.Actions.TryGetValue(id, out var act) && act.Any(c => c.Keys.Count > 0))
                {
                    var keys = act.SelectMany(c => c.Keys).Select(k => k.Frame).ToList();
                    double x0 = X(keys.Min()), x1 = Math.Max(X(keys.Max()), x0 + 6);
                    ctx.DrawRectangle(new SolidColorBrush(Color.FromArgb(70, 255, 200, 80)), new Pen(new SolidColorBrush(Color.Parse("#FFC94A")), 1, DashStyle.Dash), new Rect(x0, y + 4, x1 - x0, RowH - 8), 3, 3);
                }
                if (!_w._anim.Nla.TryGetValue(id, out var strips)) continue;
                foreach (var s in strips)
                {
                    double x0 = X(s.Start), x1 = Math.Max(X(_w._anim.StripEnd(s)), x0 + 8);
                    bool sel = _w._sel is { } q && q.strip == s;
                    var fill = s.Mute ? "#3A3A44" : s.Blend == "Add" ? "#3A6A8A" : "#6A5A2A";
                    ctx.DrawRectangle(new SolidColorBrush(Color.Parse(fill)), new Pen(new SolidColorBrush(Color.Parse(sel ? "#FFFFFF" : "#000000")), sel ? 2 : 1), new Rect(x0, y + 4, x1 - x0, RowH - 8), 3, 3);
                    ctx.DrawText(new FormattedText(s.Action + (s.Repeat != 1 ? $" x{s.Repeat:0.##}" : ""), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, Brushes.White), new Point(x0 + 5, y + 10));
                }
            }
        }

        (string id, NlaStrip s)? Hit(Point p)
        {
            var rows = _w.Rows();
            int r = (int)((p.Y - Top) / RowH);
            if (r < 0 || r >= rows.Count || !_w._anim.Nla.TryGetValue(rows[r], out var strips)) return null;
            foreach (var s in strips.AsEnumerable().Reverse())
                if (p.X >= X(s.Start) && p.X <= Math.Max(X(_w._anim.StripEnd(s)), X(s.Start) + 8)) return (rows[r], s);
            return null;
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            var p = e.GetPosition(this);
            if (p.Y < Top)
            {
                _w._anim.Frame = (float)Math.Round(F(p.X));
                _w._changed("Frame");
                InvalidateVisual();
                return;
            }
            _w._sel = Hit(p);
            if (_w._sel is { } h) { _drag = h; _dragX = p.X; _origStart = h.strip.Start; e.Pointer.Capture(this); }
            _w._building = true;
            try { _w.BuildProps(); } finally { _w._building = false; }
            InvalidateVisual();
            _w.Focus();
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            if (_drag is not { } d) return;
            var p = e.GetPosition(this);
            d.s.Start = (float)Math.Round(_origStart + (F(p.X) - F(_dragX)));
            InvalidateVisual();
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            if (_drag is { } d && Math.Abs(d.s.Start - _origStart) > 0.01f)
            {
                _w._building = true;
                try { _w.BuildProps(); } finally { _w._building = false; }
                _w.Edited("Move strip");
            }
            _drag = null;
            e.Pointer.Capture(null);
        }
    }
}
