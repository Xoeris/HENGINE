using System;
using System.Collections.Generic;
using System.Globalization;
using StreamReader = System.IO.StreamReader;
using StreamWriter = System.IO.StreamWriter;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Node-graph editor for a ShaderGraph. Every edit recompiles the graph (ShaderGraphCompiler) and raises
// MaterialCompiled with the GLSL, which ThreeDEditorWindow forwards to the viewport ("ipc_set_material").
//
// Layout is deliberately fixed-size (header + one row per port) so port positions can be computed from
// the node's X/Y without waiting for Avalonia's layout pass - links redraw instantly while dragging.
public partial class ShaderGraphWindow : XoerisWindow
{
    const double NodeW = 200, HeaderH = 26, RowH = 26, PortR = 6;
    static readonly IBrush Vec3Brush = new SolidColorBrush(Color.Parse("#E8C547"));
    static readonly IBrush FloatBrush = new SolidColorBrush(Color.Parse("#A0A0B8"));
    static readonly IBrush ShaderBrush = new SolidColorBrush(Color.Parse("#63C763"));
    static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#FF6B6B"));
    static readonly IBrush OkBrush = new SolidColorBrush(Color.Parse("#6DBE47"));

    readonly ShaderGraph _graph;
    readonly Dictionary<int, Border> _nodeViews = new();

    // port hit-test tag
    sealed record PortRef(int Node, string Port, bool IsOutput, PortType Type);

    // interaction state
    GraphNode? _movingNode;
    Point _moveGrab;
    PortRef? _dragFrom;          // output port a new link is being dragged from
    Path? _dragPath;

    public event Action<string>? MaterialCompiled;

    // Undo: every graph change passes through Recompile(label), which snapshots the graph (JSON) into
    // _history; node drags record on release. Snapshots equal to the current one are ignored, so the
    // recompile that runs while applying an undo adds nothing.
    readonly EditorHistory _history = new();

    public ShaderGraph Graph => _graph;

    public ShaderGraphWindow() : this(ShaderGraph.CreateDefault()) { }

    public ShaderGraphWindow(ShaderGraph graph)
    {
        _graph = graph;
        InitializeComponent();

        BuildAddMenu();

        GraphCanvas.PointerMoved += Canvas_PointerMoved;
        GraphCanvas.PointerReleased += Canvas_PointerReleased;
        AddHandler(KeyDownEvent, Window_KeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        RebuildAll();
        _history.Reset(_graph.ToJson());  // opening the window is not an edit
        UpdateHistoryUi();
        ApplyChrome();
    }

    void Record(string label)
    {
        if (_history.Record(_graph.ToJson(), label)) UpdateHistoryUi();
    }

    public void Undo() => Step(redo: false);
    public void Redo() => Step(redo: true);

    void Step(bool redo)
    {
        if (_dragFrom != null || _movingNode != null) return;  // mid-drag: finish it first
        string? label = redo ? _history.RedoLabel : _history.UndoLabel;
        string? state = redo ? _history.Redo() : _history.Undo();
        if (state == null) return;
        var g = ShaderGraph.FromJson(state);
        _graph.Nodes = g.Nodes; _graph.Links = g.Links; _graph.NextId = g.NextId;
        RebuildAll();  // recompiles and re-sends the material to the viewport
        SetStatus($"{(redo ? "Redo" : "Undo")}: {label}", null);
        UpdateHistoryUi();
    }

    void UpdateHistoryUi()
    {
        MenuGraphUndo.IsEnabled = _history.CanUndo;
        MenuGraphRedo.IsEnabled = _history.CanRedo;
        MenuGraphUndo.Header = _history.CanUndo ? $"Undo {_history.UndoLabel}" : "Undo";
        MenuGraphRedo.Header = _history.CanRedo ? $"Redo {_history.RedoLabel}" : "Redo";
    }

    // Add menu: the node library grouped like Blender's Add menu (the header's "Add")
    static readonly (string Title, string[] Types)[] NodeGroups =
    {
        ("Input", new[] { "image", "video", "uv", "position", "normal", "color", "value", "fresnel" }),
        ("Texture", new[] { "noise", "checker", "voronoi", "wave", "gradient" }),
        ("Color", new[] { "mix", "multiply", "add", "invert", "ramp", "hsv", "brightcontrast" }),
        ("Vector", new[] { "mapping", "normal_map", "bump", "separate", "combine" }),
        ("Math", new[] { "maprange", "math_add", "math_sub", "math_mul", "math_pow", "clamp" }),
        ("Shader", new[] { "aureon" }),
    };

    void BuildAddMenu()
    {
        var defs = ShaderNodeLibrary.All.Where(d => d.Type != "output" && !d.Hidden).ToList();
        var AddNodeMenu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        AddNodeMenu.FlyoutPresenterClasses.Add("lensStyle");
        BtnAddNode.Flyout = AddNodeMenu;
        AddNodeMenu.Items.Add(new MenuItem { Header = "ADD NODE", Classes = { "lensHeader" } });
        MenuItem Item(NodeDef d)
        {
            var m = new MenuItem { Header = d.Title };
            m.Click += (_, _) => AddNodeAtViewCentre(d.Type);
            return m;
        }
        var used = new HashSet<string>();
        foreach (var (title, types) in NodeGroups)
        {
            var group = new MenuItem { Header = title };
            foreach (var t in types)
                if (defs.FirstOrDefault(d => d.Type == t) is { } d) { group.Items.Add(Item(d)); used.Add(t); }
            if (group.Items.Count > 0) AddNodeMenu.Items.Add(group);
        }
        var rest = defs.Where(d => !used.Contains(d.Type)).ToList();   // anything the groups above don't know yet
        if (rest.Count > 0)
        {
            var other = new MenuItem { Header = "Other" };
            foreach (var d in rest) other.Items.Add(Item(d));
            AddNodeMenu.Items.Add(other);
        }
    }

    void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.Source is TextBox) return;  // value boxes keep their own undo
        if ((e.Key == Key.Z && e.KeyModifiers.HasFlag(KeyModifiers.Shift)) || e.Key == Key.Y) { Redo(); e.Handled = true; }
        else if (e.Key == Key.Z) { Undo(); e.Handled = true; }
    }

    void BtnGraphUndo_Click(object? sender, RoutedEventArgs e) => Undo();
    void BtnGraphRedo_Click(object? sender, RoutedEventArgs e) => Redo();

    // ── building visuals ───────────────────────────────────────────────────────────────────────────
    void RebuildAll(string label = "Edit graph")
    {
        foreach (var v in _nodeViews.Values) GraphCanvas.Children.Remove(v);
        _nodeViews.Clear();
        foreach (var n in _graph.Nodes) _nodeViews[n.Id] = BuildNode(n);
        RedrawLinks();
        Recompile(label);
    }

    Border BuildNode(GraphNode n)
    {
        var def = n.Def;
        var body = new StackPanel();

        // header (drag handle + delete)
        var title = new TextBlock { Text = def.Title.ToUpperInvariant(), FontSize = 10, FontWeight = FontWeight.Black,
                                    Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0) };
        var header = new DockPanel { Height = HeaderH, Background = new SolidColorBrush(Color.Parse(n.Type == "output" ? "#3A2A10" : "#1E1E2A")), Cursor = new Cursor(StandardCursorType.SizeAll) };
        if (n.Type != "output")
        {
            var del = new Button { Content = "×", FontSize = 12, Padding = new Thickness(6, 0), Background = Brushes.Transparent,
                                   Foreground = new SolidColorBrush(Color.Parse("#9090A0")), VerticalAlignment = VerticalAlignment.Center };
            del.Click += (_, _) => { _graph.RemoveNode(n.Id); RebuildAll($"Delete {n.Def.Title}"); };
            DockPanel.SetDock(del, Dock.Right);
            header.Children.Add(del);
        }
        header.Children.Add(title);
        header.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(GraphCanvas).Properties.IsLeftButtonPressed) return;
            _movingNode = n;
            var p = e.GetPosition(GraphCanvas);
            _moveGrab = new Point(p.X - n.X, p.Y - n.Y);
            e.Pointer.Capture(GraphCanvas);
            e.Handled = true;
        };
        body.Children.Add(header);

        // outputs first, then inputs (fixed row order - PortCentre relies on it)
        foreach (var o in def.Outputs)
        {
            var row = new Panel { Height = RowH };
            row.Children.Add(new TextBlock { Text = o.Name, FontSize = 11, Foreground = new SolidColorBrush(Color.Parse("#D0D0DA")),
                                             HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
            row.Children.Add(PortDot(new PortRef(n.Id, o.Name, true, o.Type), HorizontalAlignment.Right));
            body.Children.Add(row);
        }
        foreach (var i in def.Inputs)
        {
            var row = new DockPanel { Height = RowH, LastChildFill = true };
            var dot = PortDot(new PortRef(n.Id, i.Name, false, i.Type), HorizontalAlignment.Left);
            DockPanel.SetDock(dot, Dock.Left);
            row.Children.Add(dot);
            var label = new TextBlock { Text = i.Name, FontSize = 11, Foreground = new SolidColorBrush(Color.Parse("#D0D0DA")),
                                        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0), Width = 64, TextTrimming = TextTrimming.CharacterEllipsis };
            DockPanel.SetDock(label, Dock.Left);
            row.Children.Add(label);
            bool linked = _graph.LinkInto(n.Id, i.Name) != null;
            if (i.Editable && !linked) row.Children.Add(ValueEditor(n, i));
            else row.Children.Add(new TextBlock { Text = linked ? "" : "(" + i.DefaultExpr + ")", FontSize = 10,
                                                  Foreground = new SolidColorBrush(Color.Parse("#6A6A78")), VerticalAlignment = VerticalAlignment.Center });
            body.Children.Add(row);
        }
        // Image Texture: the file, below the ports (row order above stays fixed for PortCentre)
        if (ShaderNodeLibrary.IsTextureNode(n.Type))
        {
            bool video = n.Type == "video";
            n.Strings.TryGetValue("Image", out var path);
            var row = new DockPanel { Height = RowH, LastChildFill = true, Margin = new Thickness(8, 0, 6, 4) };
            var browse = new Button { Content = "Browse...", FontSize = 10, Padding = new Thickness(6, 1), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(browse, Dock.Right);
            browse.Click += async (_, _) =>
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = video ? "Video texture" : "Image texture", AllowMultiple = false,
                    FileTypeFilter = new[] { video
                        ? new FilePickerFileType("Videos") { Patterns = new[] { "*.mp4", "*.mov", "*.mkv", "*.avi", "*.webm", "*.m4v", "*.wmv", "*.gif" } }
                        : new FilePickerFileType("Images") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp", "*.tga" } } },
                });
                var f = files.FirstOrDefault()?.TryGetLocalPath();
                if (f == null) return;
                n.Strings["Image"] = f;
                RebuildNodeView(n.Id);
                Recompile("Set image");
            };
            row.Children.Add(browse);
            row.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(path) ? (video ? "(no video - white)" : "(no image - white)") : System.IO.Path.GetFileName(path), FontSize = 10,
                Foreground = new SolidColorBrush(Color.Parse(string.IsNullOrEmpty(path) ? "#6A6A78" : "#D0D0DA")),
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            });
            ToolTip.SetTip(row, path ?? "");
            body.Children.Add(row);
        }

        var border = new Border
        {
            Width = NodeW, Child = body, Background = new SolidColorBrush(Color.Parse("#15151E")),
            BorderBrush = new SolidColorBrush(Color.Parse("#2A2A38")), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            BoxShadow = BoxShadows.Parse("0 4 12 0 #80000000"),
        };
        Canvas.SetLeft(border, n.X);
        Canvas.SetTop(border, n.Y);
        GraphCanvas.Children.Add(border);
        return border;
    }

    Control PortDot(PortRef port, HorizontalAlignment side)
    {
        var dot = new Ellipse
        {
            Width = PortR * 2, Height = PortR * 2, Fill = port.Type == PortType.Vec3 ? Vec3Brush : port.Type == PortType.Shader ? ShaderBrush : FloatBrush,
            Stroke = new SolidColorBrush(Color.Parse("#0B0B10")), StrokeThickness = 1.5,
            HorizontalAlignment = side, VerticalAlignment = VerticalAlignment.Center,
            // straddle the node's edge
            Margin = side == HorizontalAlignment.Left ? new Thickness(-PortR - 1, 0, 0, 0) : new Thickness(0, 0, -PortR - 1, 0),
            Tag = port, Cursor = new Cursor(StandardCursorType.Hand),
        };
        dot.PointerPressed += Port_PointerPressed;
        return dot;
    }

    Control ValueEditor(GraphNode n, PortDef input)
    {
        var v = n.ValueOf(input);
        var box = new TextBox { Text = Format(v), FontSize = 10, MinHeight = 0, Height = 22, Padding = new Thickness(5, 0), VerticalContentAlignment = VerticalAlignment.Center,
                                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        var panel = new DockPanel { LastChildFill = true };
        Border? swatch = null;
        if (input.Type == PortType.Vec3)
        {
            swatch = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 4, 0),
                                  VerticalAlignment = VerticalAlignment.Center, Background = Swatch(v) };
            DockPanel.SetDock(swatch, Dock.Left);
            panel.Children.Add(swatch);
        }
        panel.Children.Add(box);
        // a colour input: its swatch opens the picker (vectors such as Scale / Location stay text only)
        if (swatch != null && (n.Type == "color" || input.Name.Contains("Color") || input.Name is "Base" or "Emission" or "A" or "B" && n.Type == "mix"))
        {
            swatch.Width = 18; swatch.Height = 16;
            global::HENGINE.XimeColorPicker.AttachTo(swatch, () => n.ValueOf(input), (r, g, b) =>
            {
                var c = new[] { r, g, b };
                n.Values[input.Name] = c;
                box.Text = Format(c);
                swatch.Background = Swatch(c);
                Recompile($"Set {n.Def.Title} {input.Name}");
            });
        }

        void Commit()
        {
            var parsed = Parse(box.Text, input.Type == PortType.Vec3 ? 3 : 1);
            if (parsed == null)
            {
                box.BorderBrush = ErrorBrush;
                SetStatus($"{n.Def.Title}.{input.Name}: enter {(input.Type == PortType.Vec3 ? "three numbers, e.g. 0.8, 0.4, 0.2" : "a number, e.g. 0.5")}", ErrorBrush);
                return;
            }
            box.ClearValue(TextBox.BorderBrushProperty);
            if (parsed.SequenceEqual(n.ValueOf(input))) return;
            n.Values[input.Name] = parsed;
            box.Text = Format(parsed);
            if (swatch != null) swatch.Background = Swatch(parsed);
            Recompile($"Set {n.Def.Title} {input.Name}");
        }
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
        return panel;
    }

    static string Format(float[] v) => string.Join(", ", v.Select(x => x.ToString("0.###", CultureInfo.InvariantCulture)));

    static float[]? Parse(string? text, int count)
    {
        var parts = (text ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (count == 3 && parts.Length == 1) parts = new[] { parts[0], parts[0], parts[0] };  // "0.5" -> grey
        if (parts.Length != count) return null;
        var r = new float[count];
        for (int k = 0; k < count; k++)
            if (!float.TryParse(parts[k], NumberStyles.Float, CultureInfo.InvariantCulture, out r[k]) || !float.IsFinite(r[k])) return null;
        return r;
    }

    static IBrush Swatch(float[] v)
    {
        byte C(float x) => (byte)Math.Clamp((int)Math.Round(x * 255), 0, 255);
        return new SolidColorBrush(Color.FromRgb(C(v[0]), C(v[1]), C(v[2])));
    }

    // ── geometry ───────────────────────────────────────────────────────────────────────────────────
    Point PortCentre(GraphNode n, string port, bool isOutput)
    {
        var def = n.Def;
        int row = isOutput ? Array.FindIndex(def.Outputs, p => p.Name == port)
                           : def.Outputs.Length + Array.FindIndex(def.Inputs, p => p.Name == port);
        double y = n.Y + 1 + HeaderH + row * RowH + RowH / 2;
        double x = isOutput ? n.X + NodeW : n.X;
        return new Point(x, y);
    }

    static Geometry Curve(Point a, Point b)
    {
        double dx = Math.Max(40, Math.Abs(b.X - a.X) * 0.5);
        var fig = new PathFigure { StartPoint = a, IsClosed = false, IsFilled = false };
        fig.Segments!.Add(new BezierSegment { Point1 = new Point(a.X + dx, a.Y), Point2 = new Point(b.X - dx, b.Y), Point3 = b });
        var g = new PathGeometry();
        g.Figures!.Add(fig);
        return g;
    }

    void RedrawLinks()
    {
        LinkLayer.Children.Clear();
        foreach (var l in _graph.Links)
        {
            var from = _graph.Find(l.FromNode); var to = _graph.Find(l.ToNode);
            if (from == null || to == null) continue;
            var type = from.Def.Outputs.FirstOrDefault(p => p.Name == l.FromPort)?.Type ?? PortType.Vec3;
            LinkLayer.Children.Add(new Path
            {
                Data = Curve(PortCentre(from, l.FromPort, true), PortCentre(to, l.ToPort, false)),
                Stroke = type == PortType.Vec3 ? Vec3Brush : type == PortType.Shader ? ShaderBrush : FloatBrush, StrokeThickness = 2, Opacity = 0.85,
            });
        }
        if (_dragPath != null) LinkLayer.Children.Add(_dragPath);
    }

    // ── interaction ────────────────────────────────────────────────────────────────────────────────
    void Port_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { Tag: PortRef port } || !e.GetCurrentPoint(GraphCanvas).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        if (port.IsOutput)
        {
            _dragFrom = port;
        }
        else
        {
            // grabbing a connected input picks its link up (drop elsewhere to reconnect, or on empty canvas to delete)
            var link = _graph.LinkInto(port.Node, port.Port);
            if (link == null) return;
            var src = _graph.Find(link.FromNode)!;
            _dragFrom = new PortRef(link.FromNode, link.FromPort, true, src.Def.Outputs.First(p => p.Name == link.FromPort).Type);
            _graph.Disconnect(port.Node, port.Port);
            RebuildNodeView(port.Node);
            Recompile();  // not recorded yet: the drop decides whether this was a move or a delete
        }
        _dragPath = new Path { Stroke = Brushes.White, StrokeThickness = 2, StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 4, 3 } };
        UpdateDragPath(e.GetPosition(GraphCanvas));
        e.Pointer.Capture(GraphCanvas);
    }

    void UpdateDragPath(Point p)
    {
        if (_dragFrom == null || _dragPath == null) return;
        var n = _graph.Find(_dragFrom.Node);
        if (n == null) return;
        _dragPath.Data = Curve(PortCentre(n, _dragFrom.Port, true), p);
        RedrawLinks();
    }

    void Canvas_PointerMoved(object? sender, PointerEventArgs e)
    {
        var p = e.GetPosition(GraphCanvas);
        if (_movingNode != null)
        {
            _movingNode.X = (float)Math.Max(0, p.X - _moveGrab.X);
            _movingNode.Y = (float)Math.Max(0, p.Y - _moveGrab.Y);
            if (_nodeViews.TryGetValue(_movingNode.Id, out var v)) { Canvas.SetLeft(v, _movingNode.X); Canvas.SetTop(v, _movingNode.Y); }
            RedrawLinks();
        }
        else if (_dragFrom != null)
        {
            UpdateDragPath(p);
        }
    }

    void Canvas_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        e.Pointer.Capture(null);
        if (_movingNode != null) { _movingNode = null; Record("Move node"); return; }
        if (_dragFrom == null) return;
        var from = _dragFrom;
        _dragFrom = null;
        _dragPath = null;

        var target = FindPortAt(e.GetPosition(GraphCanvas));
        bool connected = false;
        if (target != null && !target.IsOutput)
        {
            if (_graph.TryConnect(from.Node, from.Port, target.Node, target.Port, out var why))
            {
                connected = true;
                RebuildNodeView(target.Node);  // its value editor disappears once linked
                Recompile();
            }
            else SetStatus($"Can't connect: {why}", ErrorBrush);
        }
        RedrawLinks();
        // one step per link drag: made or moved a link, or dropped a picked-up link on empty canvas
        Record(connected ? "Connect" : "Disconnect");
    }

    // nearest input/output dot within a few pixels of p (pure geometry, no visual hit-testing needed)
    PortRef? FindPortAt(Point p)
    {
        PortRef? best = null;
        double bestD = (PortR + 6) * (PortR + 6);
        foreach (var n in _graph.Nodes)
        {
            foreach (var o in n.Def.Outputs) Try(new PortRef(n.Id, o.Name, true, o.Type), PortCentre(n, o.Name, true));
            foreach (var i in n.Def.Inputs) Try(new PortRef(n.Id, i.Name, false, i.Type), PortCentre(n, i.Name, false));
        }
        return best;

        void Try(PortRef r, Point c)
        {
            double d = (c.X - p.X) * (c.X - p.X) + (c.Y - p.Y) * (c.Y - p.Y);
            if (d < bestD) { bestD = d; best = r; }
        }
    }

    void RebuildNodeView(int id)
    {
        if (_nodeViews.TryGetValue(id, out var old)) GraphCanvas.Children.Remove(old);
        if (_graph.Find(id) is GraphNode n) _nodeViews[id] = BuildNode(n);
        RedrawLinks();
    }

    void AddNodeAtViewCentre(string type)
    {
        // stagger new nodes so repeated adds don't stack exactly
        int k = _graph.Nodes.Count % 6;
        var n = _graph.AddNode(type, 60 + k * 24, 260 + k * 24);
        _nodeViews[n.Id] = BuildNode(n);
        Recompile($"Add {n.Def.Title}");
    }

    // ── compile / status ───────────────────────────────────────────────────────────────────────────
    void Recompile(string? label = null)
    {
        if (label != null && _dragFrom == null) Record(label);
        var r = ShaderGraphCompiler.Compile(_graph);
        if (!r.Ok)
        {
            SetStatus("Graph error: " + r.Error, ErrorBrush);
            return;
        }
        TxtGlsl.Text = r.Glsl;
        TxtHsl.Text = r.Hsl;
        SetStatus($"Compiled {_graph.Nodes.Count} nodes / {_graph.Links.Count} links (HSL 1.1) - sending to the viewport...", null);
        MaterialCompiled?.Invoke(r.Glsl);
    }

    // Called by ThreeDEditorWindow when the engine reports the GPU compile result.
    public void ReportEngineStatus(bool ok, string error)
    {
        if (ok) SetStatus($"Applied to CubeNode ({_graph.Nodes.Count} nodes / {_graph.Links.Count} links)", OkBrush);
        else SetStatus("Viewport rejected the shader: " + error.Replace('\n', ' '), ErrorBrush);
    }

    void SetStatus(string text, IBrush? brush)
    {
        TxtStatus.Text = text;
        if (brush != null) TxtStatus.Foreground = brush; else TxtStatus.ClearValue(TextBlock.ForegroundProperty);
    }

    // ── toolbar ────────────────────────────────────────────────────────────────────────────────────
    void MenuShowHsl_Click(object? sender, RoutedEventArgs e) => HslPanel.IsVisible = MenuShowHsl.IsChecked;
    void MenuShowGlsl_Click(object? sender, RoutedEventArgs e) => GlslPanel.IsVisible = MenuShowGlsl.IsChecked;

    void BtnReset_Click(object? sender, RoutedEventArgs e)
    {
        var fresh = ShaderGraph.CreateDefault();
        _graph.Nodes = fresh.Nodes; _graph.Links = fresh.Links; _graph.NextId = fresh.NextId;
        RebuildAll("Reset graph");
    }

    static readonly FilePickerFileType MaterialFileType = new("HENGINE material graph") { Patterns = new[] { "*.hzmat.json", "*.json" } };

    async void BtnSave_Click(object? sender, RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save material graph", SuggestedFileName = "material.hzmat.json", FileTypeChoices = new[] { MaterialFileType },
        });
        if (file == null) return;
        try
        {
            await using var s = await file.OpenWriteAsync();
            await using var w = new StreamWriter(s);
            await w.WriteAsync(_graph.ToJson());
            SetStatus($"Saved {file.Name}", OkBrush);
        }
        catch (Exception ex) { SetStatus("Save failed: " + ex.Message, ErrorBrush); }
    }

    // Loads a saved graph into this window (the asset browser opens materials this way).
    public void LoadFile(string path)
    {
        try
        {
            var loaded = ShaderGraph.FromJson(System.IO.File.ReadAllText(path));
            _graph.Nodes = loaded.Nodes; _graph.Links = loaded.Links; _graph.NextId = loaded.NextId;
            RebuildAll("Load graph");
            Title = $"Material graph - {System.IO.Path.GetFileName(path)}";
        }
        catch (Exception ex) { SetStatus("Load failed: " + ex.Message, ErrorBrush); }
    }

    async void BtnLoad_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Load material graph", AllowMultiple = false, FileTypeFilter = new[] { MaterialFileType },
        });
        if (files.Count == 0) return;
        try
        {
            await using var s = await files[0].OpenReadAsync();
            using var r = new StreamReader(s);
            var loaded = ShaderGraph.FromJson(await r.ReadToEndAsync());
            _graph.Nodes = loaded.Nodes; _graph.Links = loaded.Links; _graph.NextId = loaded.NextId;
            RebuildAll("Load graph");
        }
        catch (Exception ex) { SetStatus("Load failed: " + ex.Message, ErrorBrush); }
    }
}
