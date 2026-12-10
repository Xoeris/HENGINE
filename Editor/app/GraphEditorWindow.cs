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

// Graph Editor (Blender's): the selected object's F-curves. Channels on the left (tick to show), curves
// on the right. Click a key to select it (Shift adds), drag keys (frame snaps to whole frames) or the
// selected key's Bezier handles (the handle becomes Free). The toolbar sets interpolation / handle type,
// deletes keys and frames the view (Home). Middle-drag pans, wheel zooms (Ctrl: values only).
public sealed class GraphEditorWindow : XoerisWindow
{
    readonly ThreeDEditorWindow _editor;
    readonly CurveCanvas _canvas;
    readonly StackPanel _channels;
    readonly TextBlock _status;
    Control? _body;

    // docked = true: build the editor but keep it out of a window; the editor's Animation panel takes its content (TakeBody)
    public GraphEditorWindow(ThreeDEditorWindow editor, bool docked = false)
    {
        _editor = editor;
        Title = "Graph Editor";
        Width = 1000; Height = 560;
        Background = new SolidColorBrush(Color.Parse("#0E0E14"));
        _canvas = new CurveCanvas(this);
        _channels = new StackPanel { Margin = new Thickness(6) };
        _status = new TextBlock { Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 11, Margin = new Thickness(8, 4) };

        var bar = new WrapPanel { Margin = new Thickness(6) };
        void Btn(string text, string tip, Action a)
        {
            var b = new Button { Content = text, FontSize = 11, Padding = new Thickness(8, 3), Margin = new Thickness(0, 0, 4, 4) };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => a();
            bar.Children.Add(b);
        }
        Btn("Constant", "Interpolation: hold the value until the next key (T)", () => SetInterp(Interp.Constant));
        Btn("Linear", "Interpolation: straight line to the next key", () => SetInterp(Interp.Linear));
        Btn("Bezier", "Interpolation: smooth curve", () => SetInterp(Interp.Bezier));
        bar.Children.Add(new Border { Width = 10 });
        Btn("Auto Clamped", "Handles: smooth, no overshoot (V)", () => SetHandle(HandleType.AutoClamped));
        Btn("Auto", "Handles: smooth", () => SetHandle(HandleType.Auto));
        Btn("Vector", "Handles: point at the neighbouring keys", () => SetHandle(HandleType.Vector));
        Btn("Free", "Handles: keep where you drag them", () => SetHandle(HandleType.Free));
        bar.Children.Add(new Border { Width = 10 });
        Btn("Delete Keys", "Delete the selected keyframes (X)", DeleteSelected);
        Btn("Frame All", "Fit all curves in view (Home)", () => _canvas.FrameAll());

        var left = new ScrollViewer { Width = 190, Content = _channels, Background = new SolidColorBrush(Color.Parse("#0A0A10")) };
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top); DockPanel.SetDock(_status, Dock.Bottom); DockPanel.SetDock(left, Dock.Left);
        root.Children.Add(bar); root.Children.Add(_status); root.Children.Add(left); root.Children.Add(_canvas);
        Content = root;
        _body = root;
        KeyDown += (_, e) => DockKey(e);
        if (docked) _canvas.KeyDown += (_, e) => DockKey(e);   // docked: the curve view has the focus, not a window
        Refresh();
        if (!docked) ApplyChrome();
    }

    // the editor's content, detached from this (never shown) window so it can live inside the main window
    internal Control TakeBody() { Content = null; return _body!; }

    internal void DockKey(KeyEventArgs e)
    {
        if (e.Key == Key.Home) { _canvas.FrameAll(); e.Handled = true; }
        else if (e.Key is Key.X or Key.Delete) { DeleteSelected(); e.Handled = true; }
    }

    internal ThreeDEditorWindow Editor => _editor;
    internal readonly HashSet<string> Hidden = new();

    public void Refresh()
    {
        var curves = _editor.SelectedCurves();
        _channels.Children.Clear();
        _channels.Children.Add(new TextBlock { Text = _editor.SelectedAnimName ?? "(nothing selected)", Foreground = Brushes.White, FontWeight = FontWeight.Bold, FontSize = 12, Margin = new Thickness(0, 0, 0, 6) });
        foreach (var c in curves)
        {
            string key = c.Path + c.Index;
            var cb = new CheckBox { IsChecked = !Hidden.Contains(key), FontSize = 11, Margin = new Thickness(0, 0, 0, 2),
                                    Content = new TextBlock { Text = $"{c.Title}  ({c.Keys.Count})", Foreground = CurveCanvas.ColorOf(c) } };
            cb.IsCheckedChanged += (_, _) => { if (cb.IsChecked == true) Hidden.Remove(key); else Hidden.Add(key); _canvas.InvalidateVisual(); };
            _channels.Children.Add(cb);
        }
        if (curves.Count == 0)
            _channels.Children.Add(new TextBlock { Text = "No animation. Press I in the viewport to key the selected object.", Foreground = new SolidColorBrush(Color.Parse("#888899")), TextWrapping = TextWrapping.Wrap, FontSize = 11 });
        _canvas.SetCurves(curves, _editor.CurrentFrame);
        _status.Text = "Click a key to select (Shift adds), drag to move; drag a selected key's handles to shape the curve. Middle-drag pans, wheel zooms (Ctrl: values only).";
    }

    void SetInterp(Interp i) => EditSelected(k => k.Interp = i, $"Interpolation: {i}");
    void SetHandle(HandleType h) => EditSelected(k => k.Handle = h, $"Handle type: {h}");

    void EditSelected(Action<Keyframe> a, string label)
    {
        var sel = _canvas.SelectedKeys().ToList();
        if (sel.Count == 0) return;
        foreach (var (c, k) in sel) a(k);
        foreach (var c in sel.Select(s => s.curve).Distinct()) c.RecalcHandles();
        _editor.AnimationEdited(label);
    }

    void DeleteSelected()
    {
        var sel = _canvas.SelectedKeys().ToList();
        if (sel.Count == 0) return;
        foreach (var (c, k) in sel) c.Keys.Remove(k);
        foreach (var c in sel.Select(s => s.curve).Distinct()) c.RecalcHandles();
        _editor.PruneEmptyCurves();
        _canvas.ClearSelection();
        _editor.AnimationEdited("Delete keyframes");
    }

    // ── curve view ──
    sealed class CurveCanvas : Control
    {
        readonly GraphEditorWindow _owner;
        List<FCurve> _curves = new();
        readonly HashSet<Keyframe> _sel = new();
        float _frame;
        double _f0 = 0, _f1 = 100, _v0 = -2, _v1 = 2;
        bool _fitted, _panning, _dragKeys;
        (FCurve c, Keyframe k, bool left)? _dragHandle;
        Point _last;

        public CurveCanvas(GraphEditorWindow owner) { _owner = owner; ClipToBounds = true; Focusable = true; }

        public static IBrush ColorOf(FCurve c) => new SolidColorBrush(c.Index switch
        {
            0 => Color.Parse(c.Path == "rotation" ? "#FF7A7A" : c.Path == "scale" ? "#FF9E6B" : "#F05050"),
            1 => Color.Parse(c.Path == "rotation" ? "#8CE08C" : c.Path == "scale" ? "#B5E07A" : "#60C860"),
            _ => Color.Parse(c.Path == "rotation" ? "#7AA8FF" : c.Path == "scale" ? "#9A8CFF" : "#5080F0"),
        });

        public void SetCurves(List<FCurve> curves, float frame)
        {
            _curves = curves;
            _frame = frame;
            _sel.RemoveWhere(k => !curves.Any(c => c.Keys.Contains(k)));
            if (!_fitted && Bounds.Width > 0) { _fitted = true; FrameAll(); }
            InvalidateVisual();
        }

        public void ClearSelection() => _sel.Clear();
        public IEnumerable<(FCurve curve, Keyframe key)> SelectedKeys() =>
            _curves.SelectMany(c => c.Keys.Where(_sel.Contains).Select(k => (c, k)));

        IEnumerable<FCurve> Visible => _curves.Where(c => !_owner.Hidden.Contains(c.Path + c.Index));

        public void FrameAll()
        {
            var keys = Visible.SelectMany(c => c.Keys).ToList();
            if (keys.Count == 0) { _f0 = 0; _f1 = 100; _v0 = -2; _v1 = 2; InvalidateVisual(); return; }
            double fa = keys.Min(k => k.Frame), fb = keys.Max(k => k.Frame);
            double va = keys.Min(k => Math.Min(k.Value, Math.Min(k.LY, k.RY))), vb = keys.Max(k => Math.Max(k.Value, Math.Max(k.LY, k.RY)));
            if (fb - fa < 10) { fa -= 5; fb += 5; }
            if (vb - va < 0.5) { va -= 0.5; vb += 0.5; }
            double pf = (fb - fa) * 0.08, pv = (vb - va) * 0.12;
            _f0 = fa - pf; _f1 = fb + pf; _v0 = va - pv; _v1 = vb + pv;
            InvalidateVisual();
        }

        protected override void OnSizeChanged(SizeChangedEventArgs e) { base.OnSizeChanged(e); if (!_fitted && Bounds.Width > 0) { _fitted = true; FrameAll(); } }

        Point P(double f, double v) => new((f - _f0) / (_f1 - _f0) * Bounds.Width, (1 - (v - _v0) / (_v1 - _v0)) * Bounds.Height);
        (double f, double v) FV(Point p) => (_f0 + p.X / Bounds.Width * (_f1 - _f0), _v0 + (1 - p.Y / Bounds.Height) * (_v1 - _v0));

        public override void Render(DrawingContext ctx)
        {
            double w = Bounds.Width, h = Bounds.Height;
            ctx.FillRectangle(new SolidColorBrush(Color.Parse("#14141C")), new Rect(0, 0, w, h));
            var grid = new Pen(new SolidColorBrush(Color.Parse("#22222C")), 1);
            var lbl = new SolidColorBrush(Color.Parse("#66667A"));
            var face = new Typeface("Consolas");
            double Step(double span, double px) { double raw = span / Math.Max(px / 70, 1); double p = Math.Pow(10, Math.Floor(Math.Log10(raw))); return raw / p < 2 ? p * 2 : raw / p < 5 ? p * 5 : p * 10; }
            double fs = Math.Max(1, Step(_f1 - _f0, w)), vs = Step(_v1 - _v0, h);
            for (double f = Math.Ceiling(_f0 / fs) * fs; f <= _f1; f += fs)
            {
                var x = P(f, 0).X;
                ctx.DrawLine(grid, new Point(x, 0), new Point(x, h));
                ctx.DrawText(new FormattedText(f.ToString("0", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 10, lbl), new Point(x + 2, 2));
            }
            for (double v = Math.Ceiling(_v0 / vs) * vs; v <= _v1; v += vs)
            {
                var y = P(0, v).Y;
                ctx.DrawLine(grid, new Point(0, y), new Point(w, y));
                ctx.DrawText(new FormattedText(v.ToString("0.###", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 10, lbl), new Point(2, y - 12));
            }
            foreach (var c in Visible)
            {
                if (c.Keys.Count == 0) continue;
                var pen = new Pen(ColorOf(c), 1.6);
                var geo = new StreamGeometry();
                using (var g = geo.Open())
                {
                    int n = Math.Max(2, (int)(w / 3));
                    for (int i = 0; i <= n; i++)
                    {
                        double f = _f0 + (_f1 - _f0) * i / n;
                        var pt = P(f, c.Evaluate((float)f));
                        if (i == 0) g.BeginFigure(pt, false); else g.LineTo(pt);
                    }
                    g.EndFigure(false);
                }
                ctx.DrawGeometry(null, pen, geo);
                foreach (var k in c.Keys)
                {
                    var kp = P(k.Frame, k.Value);
                    bool sel = _sel.Contains(k);
                    if (sel && k.Interp == Interp.Bezier)
                    {
                        var hp = new Pen(new SolidColorBrush(Color.Parse("#C8C8D8")), 1);
                        var l = P(k.LX, k.LY); var r = P(k.RX, k.RY);
                        ctx.DrawLine(hp, l, r);
                        ctx.DrawEllipse(Brushes.White, null, l, 3, 3);
                        ctx.DrawEllipse(Brushes.White, null, r, 3, 3);
                    }
                    ctx.DrawRectangle(sel ? new SolidColorBrush(Color.Parse("#FFB020")) : Brushes.White, new Pen(Brushes.Black, 1), new Rect(kp.X - 3.5, kp.Y - 3.5, 7, 7));
                }
            }
            var ph = P(_frame, 0).X;
            ctx.DrawLine(new Pen(new SolidColorBrush(Color.Parse("#4A8CFF")), 2), new Point(ph, 0), new Point(ph, h));
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            var pt = e.GetCurrentPoint(this);
            _last = pt.Position;
            Focus();
            if (pt.Properties.IsMiddleButtonPressed) { _panning = true; e.Pointer.Capture(this); return; }
            if (!pt.Properties.IsLeftButtonPressed) return;
            // handles of selected keys first
            foreach (var c in Visible)
                foreach (var k in c.Keys.Where(_sel.Contains).Where(k => k.Interp == Interp.Bezier))
                {
                    if (Dist(P(k.LX, k.LY), pt.Position) < 6) { _dragHandle = (c, k, true); e.Pointer.Capture(this); return; }
                    if (Dist(P(k.RX, k.RY), pt.Position) < 6) { _dragHandle = (c, k, false); e.Pointer.Capture(this); return; }
                }
            Keyframe? hit = null;
            foreach (var c in Visible)
                foreach (var k in c.Keys)
                    if (Dist(P(k.Frame, k.Value), pt.Position) < 7) hit = k;
            bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if (hit == null) { if (!shift) _sel.Clear(); InvalidateVisual(); return; }
            if (!shift && !_sel.Contains(hit)) _sel.Clear();
            if (shift && _sel.Contains(hit)) _sel.Remove(hit); else _sel.Add(hit);
            _dragKeys = _sel.Count > 0;
            e.Pointer.Capture(this);
            InvalidateVisual();
        }

        static double Dist(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        double _accF, _accV;
        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var p = e.GetPosition(this);
            var (f1, v1) = FV(p); var (fL, vL) = FV(_last);
            double df = f1 - fL, dv = v1 - vL;
            _last = p;
            if (_panning) { _f0 -= df; _f1 -= df; _v0 -= dv; _v1 -= dv; InvalidateVisual(); return; }
            if (_dragHandle is var (c, k, left))
            {
                k.Handle = HandleType.Free;
                if (left) { k.LX = (float)f1; k.LY = (float)v1; } else { k.RX = (float)f1; k.RY = (float)v1; }
                c.RecalcHandles();
                InvalidateVisual();
                return;
            }
            if (_dragKeys)
            {
                _accF += df; _accV += dv;
                float stepF = (float)Math.Truncate(_accF);
                _accF -= stepF;
                foreach (var (curve, key) in SelectedKeys().ToList())
                {
                    key.Frame += stepF; key.LX += stepF; key.RX += stepF;
                    key.Value += (float)_accV; key.LY += (float)_accV; key.RY += (float)_accV;
                }
                _accV = 0;
                foreach (var cc in SelectedKeys().Select(s => s.curve).Distinct()) cc.RecalcHandles();
                InvalidateVisual();
            }
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            e.Pointer.Capture(null);
            bool edited = _dragKeys || _dragHandle != null;
            string label = _dragHandle != null ? "Move handle" : "Move keyframes";
            _dragKeys = _panning = false;
            _dragHandle = null;
            _accF = _accV = 0;
            if (edited) _owner.Editor.AnimationEdited(label);
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            var (f, v) = FV(e.GetPosition(this));
            double k = e.Delta.Y > 0 ? 0.85 : 1 / 0.85;
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) { _f0 = f - (f - _f0) * k; _f1 = f + (_f1 - f) * k; }
            _v0 = v - (v - _v0) * k; _v1 = v + (_v1 - v) * k;
            InvalidateVisual();
            e.Handled = true;
        }
    }
}
