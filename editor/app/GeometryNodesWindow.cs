using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Geometry Nodes editor (Blender's node editor for a Geometry Nodes modifier). Drag a node's title to move it,
// drag from an output socket (right) to an input socket (left) to link, drag a linked input away to unlink,
// Shift+A / right click to add a node, X / Delete removes the selected node, middle drag pans. Every edit
// re-evaluates the modifier (the viewport updates live).
public sealed class GeometryNodesWindow : XoerisWindow
{
    readonly GeoGraph _g;
    readonly IReadOnlyList<GeoNodeDef> _all;
    readonly Action<string> _changed;
    readonly Canvas _canvas = new() { Width = 4000, Height = 3000, Background = new SolidColorBrush(Color.Parse("#12121A")) };
    readonly LinkLayer _links;
    readonly ScrollViewer _scroll;
    readonly TextBlock _status = new() { Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 11, Margin = new Thickness(8, 4) };
    readonly Dictionary<(int node, string port, bool output), Ellipse> _sockets = new();
    readonly Dictionary<int, Border> _nodeViews = new();
    int _selected = -1;
    DispatcherTimer? _debounce;

    // drag state
    (int node, string port)? _dragFrom;
    Point _dragPoint;
    int _moving = -1;
    Point _moveStart;
    (float x, float y) _moveOrigin;
    bool _panning;
    Point _panStart;
    Vector _panOffset;

    static readonly IBrush GeoBrush = new SolidColorBrush(Color.Parse("#00D6A3"));
    static readonly IBrush FloatBrush = new SolidColorBrush(Color.Parse("#A1A1A1"));
    static readonly IBrush VecBrush = new SolidColorBrush(Color.Parse("#6363C7"));
    static readonly IBrush ImageBrush = new SolidColorBrush(Color.Parse("#C7C729"));
    static IBrush PortBrush(GeoPort t) => t switch { GeoPort.Geometry => GeoBrush, GeoPort.Vector => VecBrush, GeoPort.Image or GeoPort.Color => ImageBrush, _ => FloatBrush };
    static readonly Dictionary<string, string> HeaderColors = new()
    {
        ["Input"] = "#3B2A48", ["Output"] = "#3B2A48", ["Utilities"] = "#2B3A48", ["Mesh Primitives"] = "#1E4A40", ["Geometry"] = "#1E4A40",
        ["Mesh"] = "#1E4A40", ["Point"] = "#1E4A40", ["Instances"] = "#1E4A40",
        ["Color"] = "#4A4A1E", ["Filter"] = "#3A2A4A", ["Distort"] = "#2A3A4A", ["Converter"] = "#2B3A48",
    };

    public GeometryNodesWindow(string? graphJson, string title, Action<string> changed, bool docked = false)
        : this(GeoGraph.FromJson(graphJson), GeoNodeLibrary.All, $"Geometry Nodes - {title}", changed, docked) { }

    // any node set: the compositor opens this with CompNodeLibrary
    readonly bool _docked;
    Control? _body;

    // docked = true: the editor lives in the main window's Node panel instead of a window (TakeBody hands over its content)
    public GeometryNodesWindow(GeoGraph graph, IReadOnlyList<GeoNodeDef> library, string windowTitle, Action<string> changed, bool docked = false)
    {
        _docked = docked;
        _g = graph;
        _all = library;
        _changed = changed;
        Title = windowTitle;
        Width = 1200; Height = 720;
        Background = new SolidColorBrush(Color.Parse("#0E0E14"));
        _links = new LinkLayer(this) { Width = _canvas.Width, Height = _canvas.Height, IsHitTestVisible = false };
        _canvas.Children.Add(_links);
        _scroll = new ScrollViewer { Content = _canvas, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };

        var bar = new WrapPanel { Margin = new Thickness(6) };
        foreach (var cat in _all.Where(d => d.Type is not ("input" or "output")).GroupBy(d => d.Category))
        {
            var menu = new MenuFlyout();
            foreach (var d in cat)
            {
                var mi = new MenuItem { Header = d.Title };
                var def = d;
                mi.Click += (_, _) => AddNode(def.Type, new Point(_scroll.Offset.X + 300, _scroll.Offset.Y + 200));
                menu.Items.Add(mi);
            }
            bar.Children.Add(new Button { Content = Glyph.Content(cat.Key + " ▾", 11), FontSize = 11, Padding = new Thickness(8, 3), Margin = new Thickness(0, 0, 4, 4), Flyout = menu });
        }
        var help = new TextBlock
        {
            Text = "Drag from an output socket to an input socket to link  ·  Shift+A / right click: add  ·  X: delete  ·  middle drag: pan",
            Foreground = new SolidColorBrush(Color.Parse("#666677")), FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0),
        };
        bar.Children.Add(help);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(bar); root.Children.Add(_status); root.Children.Add(_scroll);
        Content = root;
        _body = root;

        _canvas.PointerPressed += Canvas_PointerPressed;
        _canvas.PointerMoved += Canvas_PointerMoved;
        _canvas.PointerReleased += Canvas_PointerReleased;
        if (_docked) { _scroll.Focusable = true; _scroll.KeyDown += OnKey; }
        else KeyDown += OnKey;
        _canvas.LayoutUpdated += (_, _) => _links.InvalidateVisual();   // sockets move when nodes lay out
        if (_docked) { Rebuild(); _scroll.Offset = new Vector(0, 0); }
        else Opened += (_, _) => { Rebuild(); _scroll.Offset = new Vector(0, 0); };
        if (!_docked) ApplyChrome();
    }

    // the editor's content, detached from this (never shown) window
    internal Control TakeBody() { Content = null; return _body!; }
    void FocusSelf() { if (_docked) _scroll.Focus(); else Focus(); }

    // ── model changes ──
    void Changed(string what)
    {
        _status.Text = what;
        _debounce?.Stop();
        _debounce = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background, (_, _) => { _debounce?.Stop(); _changed(_g.ToJson()); });
        _debounce.Start();
    }

    void AddNode(string type, Point at)
    {
        var n = _g.Add(type, (float)at.X, (float)at.Y);
        _selected = n.Id;
        Rebuild();
        Changed($"Added {_g.Lib(type).Title}");
    }

    void DeleteSelected()
    {
        if (_g.Find(_selected) is not GeoNode n || n.Type is "input" or "output" or "render" or "composite") return;
        _g.Remove(n.Id);
        _selected = -1;
        Rebuild();
        Changed("Deleted node");
    }

    // ── views ──
    void Rebuild()
    {
        foreach (var v in _nodeViews.Values) _canvas.Children.Remove(v);
        _nodeViews.Clear();
        _sockets.Clear();
        foreach (var n in _g.Nodes) BuildNode(n);
        Dispatcher.UIThread.Post(() => _links.InvalidateVisual(), DispatcherPriority.Render);
    }

    void BuildNode(GeoNode n)
    {
        var def = _g.Lib(n.Type);
        var body = new StackPanel { Spacing = 3, Margin = new Thickness(0, 4, 0, 6) };
        var header = new Border
        {
            Background = new SolidColorBrush(Color.Parse(HeaderColors.GetValueOrDefault(def.Category, "#333344"))), Padding = new Thickness(8, 4),
            CornerRadius = new CornerRadius(5, 5, 0, 0), Cursor = new Cursor(StandardCursorType.SizeAll),
            Child = new TextBlock { Text = def.Title, Foreground = Brushes.White, FontSize = 11.5, FontWeight = FontWeight.SemiBold },
        };
        header.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_canvas).Properties.IsLeftButtonPressed) return;
            _selected = n.Id; _moving = n.Id; _moveStart = e.GetPosition(_canvas); _moveOrigin = (n.X, n.Y);
            foreach (var (id, v) in _nodeViews) v.BorderBrush = new SolidColorBrush(Color.Parse(id == n.Id ? "#FFC94A" : "#2A2A36"));
            e.Pointer.Capture(_canvas);
            e.Handled = true;
        };
        foreach (var o in def.Outputs) body.Children.Add(SocketRow(n, o, output: true));
        foreach (var i in def.Inputs) body.Children.Add(SocketRow(n, i, output: false));
        var view = new Border
        {
            Width = 190, Background = new SolidColorBrush(Color.Parse("#23232D")), CornerRadius = new CornerRadius(6),
            BorderBrush = new SolidColorBrush(Color.Parse(n.Id == _selected ? "#FFC94A" : "#2A2A36")), BorderThickness = new Thickness(1.5),
            Child = new StackPanel { Children = { header, body } },
        };
        Canvas.SetLeft(view, n.X); Canvas.SetTop(view, n.Y);
        _canvas.Children.Add(view);
        _nodeViews[n.Id] = view;
    }

    Control SocketRow(GeoNode n, GeoPortDef p, bool output)
    {
        var dot = new Ellipse
        {
            Width = 11, Height = 11, Fill = PortBrush(p.Type), Stroke = Brushes.Black, StrokeThickness = 1, Cursor = new Cursor(StandardCursorType.Cross),
            VerticalAlignment = VerticalAlignment.Center, Margin = output ? new Thickness(0, 0, -6, 0) : new Thickness(-6, 0, 0, 0),
        };
        _sockets[(n.Id, p.Name, output)] = dot;
        dot.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_canvas).Properties.IsLeftButtonPressed) return;
            if (output) _dragFrom = (n.Id, p.Name);
            else if (_g.LinkInto(n.Id, p.Name) is GeoLink l)
            {   // pull an existing link off this input and carry it
                _g.Links.Remove(l);
                _dragFrom = (l.FromNode, l.FromPort);
                Changed("Unlinked");
                Rebuild();
            }
            _dragPoint = e.GetPosition(_canvas);
            e.Pointer.Capture(_canvas);
            e.Handled = true;
        };
        var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 0), MinHeight = 20 };
        var label = new TextBlock { Text = p.Name, Foreground = new SolidColorBrush(Color.Parse("#D8D8E0")), FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center };
        if (output)
        {
            DockPanel.SetDock(dot, Dock.Right);
            label.HorizontalAlignment = HorizontalAlignment.Right;
            label.Margin = new Thickness(0, 0, 6, 0);
            row.Children.Add(dot); row.Children.Add(label);
            return row;
        }
        DockPanel.SetDock(dot, Dock.Left);
        row.Children.Add(dot);
        bool linked = _g.LinkInto(n.Id, p.Name) != null;
        if (p.Type == GeoPort.Geometry || linked || (p.Type == GeoPort.Image && p.Default == null))
        {
            label.Margin = new Thickness(6, 0, 0, 0);
            row.Children.Add(label);
            return row;
        }
        // constant editors
        var editor = new StackPanel { Margin = new Thickness(6, 1, 6, 1), Spacing = 1 };
        editor.Children.Add(new TextBlock { Text = p.Name, Foreground = new SolidColorBrush(Color.Parse("#9898A8")), FontSize = 9.5 });
        var val = n.ValueOf(p);
        if (p.Options != null)
        {
            var cb = new ComboBox { FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 22 };
            foreach (var o in p.Options) cb.Items.Add(o);
            cb.SelectedIndex = Math.Clamp((int)MathF.Round(val[0]), 0, p.Options.Length - 1);
            cb.SelectionChanged += (_, _) => { if (cb.SelectedIndex >= 0) { n.Values[p.Name] = new float[] { cb.SelectedIndex }; Changed($"{p.Name}: {p.Options[cb.SelectedIndex]}"); } };
            editor.Children.Add(cb);
        }
        else
        {
            var boxes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            int comps = p.Type is GeoPort.Vector or GeoPort.Color or GeoPort.Image ? 3 : 1;
            for (int c = 0; c < comps; c++)
            {
                int k = c;
                var tb = new TextBox
                {
                    Text = val[k].ToString("0.###", CultureInfo.InvariantCulture), FontSize = 10.5, MinHeight = 22, Padding = new Thickness(4, 1),
                    Width = comps == 3 ? 52 : 160,
                };
                void Commit()
                {
                    if (!float.TryParse(tb.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float v)) { tb.Text = n.ValueOf(p)[k].ToString("0.###", CultureInfo.InvariantCulture); return; }
                    v = Math.Clamp(v, p.Min, p.Max);
                    var arr = (float[])n.ValueOf(p).Clone();
                    if (Math.Abs(arr[k] - v) < 1e-9f) return;
                    arr[k] = v;
                    n.Values[p.Name] = arr;
                    tb.Text = v.ToString("0.###", CultureInfo.InvariantCulture);
                    Changed($"{p.Name} = {string.Join(", ", arr.Select(x => x.ToString("0.###", CultureInfo.InvariantCulture)))}");
                }
                tb.LostFocus += (_, _) => Commit();
                tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) Commit(); };
                // drag on the box's label area isn't available; mouse wheel nudges the value
                tb.PointerWheelChanged += (_, e) =>
                {
                    float step = p.Type == GeoPort.Float && p.Max - p.Min <= 10000 && p.Min >= 0 && p.Max >= 3 && p.Def[0] == MathF.Round(p.Def[0]) ? 1 : 0.1f;
                    if (float.TryParse(tb.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float v))
                    { tb.Text = (v + (e.Delta.Y > 0 ? step : -step)).ToString("0.###", CultureInfo.InvariantCulture); Commit(); e.Handled = true; }
                };
                boxes.Children.Add(tb);
            }
            editor.Children.Add(boxes);
        }
        row.Children.Add(editor);
        return row;
    }

    // ── pointer ──
    GeoNodeDef? DefAt((int node, string port) s) => _g.Find(s.node) is GeoNode n ? _g.Lib(n.Type) : null;

    void Canvas_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var pt = e.GetCurrentPoint(_canvas);
        if (pt.Properties.IsMiddleButtonPressed || (pt.Properties.IsLeftButtonPressed && e.Source == _canvas))
        {
            _panning = true; _panStart = e.GetPosition(_scroll); _panOffset = _scroll.Offset;
            if (e.Source == _canvas && pt.Properties.IsLeftButtonPressed) { _selected = -1; foreach (var v in _nodeViews.Values) v.BorderBrush = new SolidColorBrush(Color.Parse("#2A2A36")); }
            e.Pointer.Capture(_canvas);
        }
        else if (pt.Properties.IsRightButtonPressed) ShowAddMenu(pt.Position);
        FocusSelf();
    }

    void Canvas_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_panning)
        {
            var d = e.GetPosition(_scroll) - _panStart;
            _scroll.Offset = new Vector(Math.Max(0, _panOffset.X - d.X), Math.Max(0, _panOffset.Y - d.Y));
        }
        else if (_moving >= 0 && _g.Find(_moving) is GeoNode n && _nodeViews.TryGetValue(_moving, out var view))
        {
            var d = e.GetPosition(_canvas) - _moveStart;
            n.X = (float)Math.Max(0, _moveOrigin.x + d.X); n.Y = (float)Math.Max(0, _moveOrigin.y + d.Y);
            Canvas.SetLeft(view, n.X); Canvas.SetTop(view, n.Y);
            _links.InvalidateVisual();
        }
        else if (_dragFrom != null)
        {
            _dragPoint = e.GetPosition(_canvas);
            _links.InvalidateVisual();
        }
    }

    void Canvas_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragFrom is (int fromNode, string fromPort))
        {
            var p = e.GetPosition(_canvas);
            // nearest input socket within reach
            var hit = _sockets.Where(kv => !kv.Key.output && kv.Key.node != fromNode)
                              .Select(kv => (kv.Key, pos: Center(kv.Value)))
                              .Where(x => x.pos != null && Distance(x.pos.Value, p) < 18)
                              .OrderBy(x => Distance(x.pos!.Value, p)).FirstOrDefault();
            if (hit.pos != null)
            {
                if (_g.Connect(fromNode, fromPort, hit.Key.node, hit.Key.port)) { Changed("Linked"); Rebuild(); }
                else _status.Text = "Can't link those (geometry only connects to geometry, images only into image inputs, and loops aren't allowed)";
            }
            _dragFrom = null;
            _links.InvalidateVisual();
        }
        if (_moving >= 0) { _moving = -1; Changed("Moved node"); }
        _panning = false;
        e.Pointer.Capture(null);
    }

    static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    Point? Center(Ellipse el) => el.TranslatePoint(new Point(el.Bounds.Width / 2, el.Bounds.Height / 2), _canvas);

    void ShowAddMenu(Point at)
    {
        var menu = new ContextMenu();
        foreach (var cat in _all.Where(d => d.Type is not ("input" or "output")).GroupBy(d => d.Category))
        {
            var sub = new MenuItem { Header = cat.Key };
            foreach (var d in cat)
            {
                var mi = new MenuItem { Header = d.Title };
                var def = d;
                mi.Click += (_, _) => AddNode(def.Type, at);
                sub.Items.Add(mi);
            }
            menu.Items.Add(sub);
        }
        menu.Open(_canvas);
    }

    void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox) return;
        if (e.Key is Key.Delete or Key.X) { DeleteSelected(); e.Handled = true; }
        else if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Shift) { ShowAddMenu(new Point(_scroll.Offset.X + 300, _scroll.Offset.Y + 200)); e.Handled = true; }
    }

    // ── links ──
    sealed class LinkLayer : Control
    {
        readonly GeometryNodesWindow _w;
        public LinkLayer(GeometryNodesWindow w) { _w = w; }

        public override void Render(DrawingContext ctx)
        {
            foreach (var l in _w._g.Links)
            {
                if (!_w._sockets.TryGetValue((l.FromNode, l.FromPort, true), out var a) || !_w._sockets.TryGetValue((l.ToNode, l.ToPort, false), out var b)) continue;
                if (_w.Center(a) is not Point pa || _w.Center(b) is not Point pb) continue;
                var type = _w.DefAt((l.FromNode, l.FromPort))?.Outputs.FirstOrDefault(p => p.Name == l.FromPort)?.Type ?? GeoPort.Geometry;
                Curve(ctx, pa, pb, PortBrush(type));
            }
            if (_w._dragFrom is (int n, string port) && _w._sockets.TryGetValue((n, port, true), out var s) && _w.Center(s) is Point ps)
                Curve(ctx, ps, _w._dragPoint, Brushes.White);
        }

        static void Curve(DrawingContext ctx, Point a, Point b, IBrush brush)
        {
            double dx = Math.Max(40, Math.Abs(b.X - a.X) * 0.5);
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(a, false);
                g.CubicBezierTo(new Point(a.X + dx, a.Y), new Point(b.X - dx, b.Y), b);
                g.EndFigure(false);
            }
            ctx.DrawGeometry(null, new Pen(brush, 2.2), geo);
        }
    }
}
