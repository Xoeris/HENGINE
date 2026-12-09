using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// UV Editor (Blender's UV Editing workspace, simplified): the active object's UV layout over its material
// texture (or a checker). Click an island to select it, drag to move it; the toolbar runs the unwraps and
// island transforms. Every change goes through ThreeDEditorWindow.SetObjectUVs (undoable, re-sent to the
// viewport).
public sealed class UVEditorWindow : XoerisWindow
{
    readonly ThreeDEditorWindow _editor;
    readonly UVCanvas _canvas;
    readonly TextBlock _status;

    Control? _body;

    // docked = true: build the editor but keep it out of a window; the main window's Inspector slot takes its content (TakeBody)
    public UVEditorWindow(ThreeDEditorWindow editor, bool docked = false)
    {
        _editor = editor;
        Title = "UV Editor";
        Width = 760; Height = 700;
        Background = new SolidColorBrush(Color.Parse("#0E0E14"));
        _canvas = new UVCanvas(this);
        _status = new TextBlock { Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 11, Margin = new Thickness(8, 4), TextWrapping = TextWrapping.Wrap };

        // menus like the viewport toolbar (View / Lens / Add / Object): flat buttons that open a lens-styled flyout
        var barItems = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
        var bar = new Border   // same box as the viewport header: 26 high row, 6,3 padding
        {
            Background = new SolidColorBrush(Color.Parse("#0C0C12")), BorderBrush = new SolidColorBrush(Color.Parse("#1A1A26")),
            BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(6, 3), Child = new Grid { Height = 26, Children = { barItems } },
        };
        void Menu(string title, params (string text, string tip, Action run)[] items)
        {
            var flyout = new MenuFlyout { FlyoutPresenterClasses = { "lensStyle" } };
            flyout.Items.Add(new MenuItem { Classes = { "lensHeader" }, Header = title.ToUpperInvariant() });
            foreach (var (text, tip, run) in items)
            {
                var mi = new MenuItem { Header = text };
                ToolTip.SetTip(mi, tip);
                mi.Click += (_, _) => run();
                flyout.Items.Add(mi);
            }
            barItems.Children.Add(new Button { Classes = { "viewportPreset" }, Content = title, Flyout = flyout });
        }
        Menu("Unwrap",
            ("Smart UV Project", "Charts by face angle, packed into the square", () => _editor.ApplyUVOp("smart")),
            ("Cube", "Cube projection", () => _editor.ApplyUVOp("cube")),
            ("Cylinder", "Cylinder projection around Y", () => _editor.ApplyUVOp("cylinder")),
            ("Sphere", "Sphere projection", () => _editor.ApplyUVOp("sphere")),
            ("Top", "Project from the top (Y)", () => _editor.ApplyUVOp("planar_y")),
            ("Front", "Project from the front (Z)", () => _editor.ApplyUVOp("planar_z")),
            ("Reset", "Every face fills the whole square", () => _editor.ApplyUVOp("reset")));
        Menu("UV",
            ("Pack", "Pack islands into the square", () => _editor.ApplyUVOp("pack")),
            ("Rotate 90°", "Rotate the selected island (or all)", () => TransformSelection(0, 0, 1, 90)),
            ("Scale +", "Grow the selected island (or all)", () => TransformSelection(0, 0, 1.1f, 0)),
            ("Scale −", "Shrink the selected island (or all)", () => TransformSelection(0, 0, 1 / 1.1f, 0)));
        Menu("View", ("Fit View", "Frame the 0-1 square", () => _canvas.FitView()));

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(bar);
        root.Children.Add(_status);
        root.Children.Add(_canvas);
        Content = root;
        _body = root;
        Refresh();
        if (!docked) ApplyChrome();
    }

    internal Control TakeBody() { Content = null; return _body!; }

    public void Refresh()
    {
        var cage = _editor.ActiveCage;
        _canvas.SetMesh(cage?.Clone(), _editor.ActiveTexturePath);
        _status.Text = cage == null
            ? "Select a mesh object (sculpted objects: run an unwrap first to make the sculpt the base mesh)."
            : cage.UVs == null
                ? $"{_editor.ActiveObjectName}: no UV map yet - run an unwrap. (The viewport box-projects meanwhile.)"
                : $"{_editor.ActiveObjectName}: {_canvas.IslandCount} islands, {cage.FaceCount} faces.  Click an island to select, drag to move, wheel to zoom, middle-drag to pan.";
    }

    internal void TransformSelection(float dx, float dy, float scale, float rot)
    {
        var sel = _canvas.SelectedFaces;
        _editor.SetObjectUVs(p =>
        {
            if (p.UVs == null) return false;
            var faces = sel.Count > 0 ? sel : Enumerable.Range(0, p.FaceSizes.Length).ToList();
            UVTools.TransformFaces(p, faces, dx, dy, scale, rot);
            return true;
        }, sel.Count > 0 ? "Transform UV island" : "Transform UVs");
    }

    // ── canvas ──
    sealed class UVCanvas : Control
    {
        readonly UVEditorWindow _owner;
        PolyData? _mesh;
        List<List<int>> _islands = new();
        int _selected = -1;
        Bitmap? _texture;
        string? _texturePath;
        double _zoom = 1, _panX, _panY;   // screen = pan + uv * zoom * size (v up)
        bool _fitted;
        Point _last;
        bool _dragging, _panning;
        Vector _dragTotal;

        public UVCanvas(UVEditorWindow owner) { _owner = owner; ClipToBounds = true; Focusable = true; }

        public int IslandCount => _islands.Count;
        public List<int> SelectedFaces => _selected >= 0 && _selected < _islands.Count ? _islands[_selected] : new List<int>();

        public void SetMesh(PolyData? mesh, string? texture)
        {
            _mesh = mesh;
            _islands = mesh?.UVs != null ? UVTools.Islands(mesh) : new List<List<int>>();
            if (_selected >= _islands.Count) _selected = -1;
            if (texture != _texturePath)
            {
                _texture?.Dispose(); _texture = null; _texturePath = texture;
                if (!string.IsNullOrEmpty(texture))
                    try { _texture = new Bitmap(texture); } catch { _texture = null; }
            }
            InvalidateVisual();
        }

        double Size => Math.Min(Bounds.Width, Bounds.Height) * 0.8;
        Point ToScreen(float u, float v) => new(_panX + u * Size * _zoom, _panY + (1 - v) * Size * _zoom);
        (float u, float v) ToUV(Point p) => ((float)((p.X - _panX) / (Size * _zoom)), (float)(1 - (p.Y - _panY) / (Size * _zoom)));

        public void FitView()
        {
            _zoom = 1;
            _panX = (Bounds.Width - Size) / 2; _panY = (Bounds.Height - Size) / 2;
            InvalidateVisual();
        }

        protected override void OnSizeChanged(SizeChangedEventArgs e)
        {
            base.OnSizeChanged(e);
            if (!_fitted && Bounds.Width > 0) { _fitted = true; FitView(); }
        }

        public override void Render(DrawingContext ctx)
        {
            ctx.FillRectangle(new SolidColorBrush(Color.Parse("#16161E")), new Rect(Bounds.Size));
            var a = ToScreen(0, 1); var b = ToScreen(1, 0);
            var square = new Rect(a, b);
            if (_texture != null) ctx.DrawImage(_texture, square);
            else
            {
                // checker
                const int n = 8;
                var c1 = new SolidColorBrush(Color.Parse("#2A2A36")); var c2 = new SolidColorBrush(Color.Parse("#20202A"));
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < n; j++)
                    {
                        var p0 = ToScreen(i / (float)n, (j + 1) / (float)n); var p1 = ToScreen((i + 1) / (float)n, j / (float)n);
                        ctx.FillRectangle((i + j) % 2 == 0 ? c1 : c2, new Rect(p0, p1));
                    }
            }
            ctx.DrawRectangle(null, new Pen(new SolidColorBrush(Color.Parse("#555566")), 1), square);
            if (_mesh?.UVs == null) return;

            var uv = _mesh.UVs;
            var faces = UVTools.Faces(_mesh).ToList();
            var edgePen = new Pen(new SolidColorBrush(Color.FromArgb(200, 230, 230, 240)), 1);
            var selPen = new Pen(new SolidColorBrush(Color.Parse("#FFB020")), 1.5);
            var selFill = new SolidColorBrush(Color.FromArgb(50, 255, 176, 32));
            var selected = new HashSet<int>(SelectedFaces);
            foreach (var (fi, st, n) in faces)
            {
                if (n < 3) continue;
                var geo = new StreamGeometry();
                using (var g = geo.Open())
                {
                    g.BeginFigure(ToScreen(uv[st * 2], uv[st * 2 + 1]), selected.Contains(fi));
                    for (int k = 1; k < n; k++) g.LineTo(ToScreen(uv[(st + k) * 2], uv[(st + k) * 2 + 1]));
                    g.EndFigure(true);
                }
                bool sel = selected.Contains(fi);
                ctx.DrawGeometry(sel ? selFill : null, sel ? selPen : edgePen, geo);
            }
        }

        int IslandAt(Point p)
        {
            if (_mesh?.UVs == null) return -1;
            var (u, v) = ToUV(p);
            var uv = _mesh.UVs;
            var faces = UVTools.Faces(_mesh).ToList();
            for (int i = 0; i < _islands.Count; i++)
                foreach (int f in _islands[i])
                {
                    var (_, st, n) = faces[f];
                    if (n < 3) continue;
                    bool inside = false;
                    for (int k = 0, j = n - 1; k < n; j = k++)
                    {
                        float xi = uv[(st + k) * 2], yi = uv[(st + k) * 2 + 1], xj = uv[(st + j) * 2], yj = uv[(st + j) * 2 + 1];
                        if ((yi > v) != (yj > v) && u < (xj - xi) * (v - yi) / (yj - yi + 1e-12f) + xi) inside = !inside;
                    }
                    if (inside) return i;
                }
            return -1;
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            var pt = e.GetCurrentPoint(this);
            _last = pt.Position;
            if (pt.Properties.IsMiddleButtonPressed || (pt.Properties.IsLeftButtonPressed && e.KeyModifiers.HasFlag(KeyModifiers.Alt)))
            {
                _panning = true;
            }
            else if (pt.Properties.IsLeftButtonPressed)
            {
                _selected = IslandAt(pt.Position);
                _dragging = _selected >= 0;
                _dragTotal = default;
                InvalidateVisual();
            }
            e.Pointer.Capture(this);
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var p = e.GetPosition(this);
            var d = p - _last;
            _last = p;
            if (_panning) { _panX += d.X; _panY += d.Y; InvalidateVisual(); }
            else if (_dragging && _mesh?.UVs != null)
            {
                // live preview on the local copy; committed on release
                float du = (float)(d.X / (Size * _zoom)), dv = (float)(-d.Y / (Size * _zoom));
                UVTools.TransformFaces(_mesh, _islands[_selected], du, dv);
                _dragTotal += new Vector(du, dv);
                InvalidateVisual();
            }
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            e.Pointer.Capture(null);
            if (_dragging && (Math.Abs(_dragTotal.X) > 1e-5 || Math.Abs(_dragTotal.Y) > 1e-5))
                _owner.TransformSelection((float)_dragTotal.X, (float)_dragTotal.Y, 1, 0);
            _dragging = _panning = false;
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && _selected >= 0)
            {
                _owner.TransformSelection(0, 0, e.Delta.Y > 0 ? 1.05f : 1 / 1.05f, 0);
                return;
            }
            var p = e.GetPosition(this);
            double k = e.Delta.Y > 0 ? 1.15 : 1 / 1.15;
            _panX = p.X - (p.X - _panX) * k;
            _panY = p.Y - (p.Y - _panY) * k;
            _zoom *= k;
            InvalidateVisual();
        }
    }
}
