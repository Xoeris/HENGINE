using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace HENGINE;

// Blender-style timeline strip: frame ruler, the playhead, and the selected object's keyframes as
// diamonds. Click / drag on the ruler scrubs; click a diamond to select it (Shift adds), drag selected
// diamonds to move those keys (whole frames). Ctrl+wheel zooms, wheel scrolls.
public sealed class TimelineControl : Control
{
    public int Start { get; set; } = 1;
    public int End { get; set; } = 250;
    public float Frame { get; private set; } = 1;
    public IReadOnlyList<float> Keys { get; private set; } = Array.Empty<float>();
    public readonly HashSet<float> Selected = new();

    public event Action<float>? FrameChanged;             // scrubbing
    public event Action<List<float>, float>? KeysMoved;   // (frames, delta) on release

    double _viewStart = -5, _viewEnd = 255;
    bool _scrubbing, _draggingKeys;
    double _dragStartX;
    float _dragDelta;

    static readonly IBrush Bg = new SolidColorBrush(Color.Parse("#0B0B11"));
    static readonly IBrush OutRange = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0));
    static readonly IBrush Tick = new SolidColorBrush(Color.Parse("#2A2A36"));
    static readonly IBrush Label = new SolidColorBrush(Color.Parse("#77778A"));
    static readonly IBrush KeyFill = new SolidColorBrush(Color.Parse("#E8E8F0"));
    static readonly IBrush KeySel = new SolidColorBrush(Color.Parse("#FFB020"));
    static readonly IBrush Playhead = new SolidColorBrush(Color.Parse("#4A8CFF"));
    static readonly Typeface Face = new("Consolas");

    public TimelineControl() { ClipToBounds = true; Focusable = true; MinHeight = 38; Cursor = new Cursor(StandardCursorType.Arrow); }

    public void SetState(int start, int end, float frame, IEnumerable<float> keys, bool fitView)
    {
        Start = start; End = Math.Max(start, end); Frame = frame;
        Keys = keys.ToList();
        Selected.RemoveWhere(f => !Keys.Any(k => Math.Abs(k - f) < 0.5f));
        if (fitView) FitView();
        InvalidateVisual();
    }

    public void SetFrame(float f) { Frame = f; InvalidateVisual(); }

    public void FitView()
    {
        double pad = Math.Max(2, (End - Start) * 0.02);
        _viewStart = Start - pad; _viewEnd = End + pad;
        InvalidateVisual();
    }

    double X(double frame) => (frame - _viewStart) / Math.Max(_viewEnd - _viewStart, 1e-6) * Bounds.Width;
    double FrameAt(double x) => _viewStart + x / Math.Max(Bounds.Width, 1) * (_viewEnd - _viewStart);

    public override void Render(DrawingContext ctx)
    {
        var w = Bounds.Width; var h = Bounds.Height;
        ctx.FillRectangle(Bg, new Rect(0, 0, w, h));
        // outside the frame range
        double xs = X(Start), xe = X(End);
        if (xs > 0) ctx.FillRectangle(OutRange, new Rect(0, 0, Math.Min(xs, w), h));
        if (xe < w) ctx.FillRectangle(OutRange, new Rect(Math.Max(xe, 0), 0, w - Math.Max(xe, 0), h));

        // ticks: pick a step giving ~70px between labels
        double pxPerFrame = w / Math.Max(_viewEnd - _viewStart, 1e-6);
        int[] steps = { 1, 2, 5, 10, 20, 25, 50, 100, 200, 250, 500, 1000 };
        int step = steps.FirstOrDefault(s => s * pxPerFrame >= 60, 1000);
        int first = (int)Math.Floor(_viewStart / step) * step;
        var tickPen = new Pen(Tick, 1);
        for (int f = first; f <= _viewEnd; f += step)
        {
            double x = Math.Round(X(f)) + 0.5;
            ctx.DrawLine(tickPen, new Point(x, 14), new Point(x, h));
            var ft = new FormattedText(f.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 10, Label);
            ctx.DrawText(ft, new Point(x + 3, 1));
        }

        // minor ticks fill the gaps between labels (and the strip past the last label up to
        // the panel edge) so no region is ever empty dead space, at any zoom or frame range
        int minor = Math.Max(1, step / 5);
        if (minor < step)
        {
            int mFirst = (int)Math.Floor(_viewStart / minor) * minor;
            for (int f = mFirst; X(f) <= w + 1; f += minor)
            {
                if (f % step == 0) continue;
                double mx = Math.Round(X(f)) + 0.5;
                ctx.DrawLine(tickPen, new Point(mx, 14), new Point(mx, 22));
            }
        }

        // keyframes
        double ky = h * 0.62, r = 5;
        foreach (float k in Keys)
        {
            double x = X(k + (_draggingKeys && Selected.Contains(k) ? _dragDelta : 0));
            if (x < -r || x > w + r) continue;
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(new Point(x, ky - r), true);
                g.LineTo(new Point(x + r, ky)); g.LineTo(new Point(x, ky + r)); g.LineTo(new Point(x - r, ky));
                g.EndFigure(true);
            }
            ctx.DrawGeometry(Selected.Contains(k) ? KeySel : KeyFill, new Pen(Brushes.Black, 1), geo);
        }

        // playhead
        double px = X(Frame);
        ctx.DrawLine(new Pen(Playhead, 2), new Point(px, 0), new Point(px, h));
        var label = new FormattedText(Math.Round(Frame).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 10, Brushes.White);
        var box = new Rect(px - label.Width / 2 - 4, 0, label.Width + 8, 14);
        ctx.FillRectangle(Playhead, box, 3);
        ctx.DrawText(label, new Point(box.X + 4, 0));
    }

    float? KeyAt(Point p)
    {
        double ky = Bounds.Height * 0.62;
        if (Math.Abs(p.Y - ky) > 8) return null;
        float? best = null; double bd = 7;
        foreach (float k in Keys)
        {
            double d = Math.Abs(X(k) - p.X);
            if (d < bd) { bd = d; best = k; }
        }
        return best;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pt = e.GetCurrentPoint(this);
        if (!pt.Properties.IsLeftButtonPressed) return;
        Focus();
        var key = KeyAt(pt.Position);
        if (key is float k)
        {
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift) && !Selected.Contains(k)) Selected.Clear();
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && Selected.Contains(k)) Selected.Remove(k); else Selected.Add(k);
            _draggingKeys = Selected.Count > 0;
            _dragStartX = pt.Position.X;
            _dragDelta = 0;
        }
        else
        {
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift)) Selected.Clear();
            _scrubbing = true;
            Scrub(pt.Position.X);
        }
        e.Pointer.Capture(this);
        InvalidateVisual();
    }

    void Scrub(double x)
    {
        float f = (float)Math.Round(FrameAt(x));
        if (Math.Abs(f - Frame) < 0.01f) return;
        Frame = f;
        FrameChanged?.Invoke(f);
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        if (_scrubbing) Scrub(p.X);
        else if (_draggingKeys)
        {
            _dragDelta = (float)Math.Round((p.X - _dragStartX) / Math.Max(Bounds.Width, 1) * (_viewEnd - _viewStart));
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        e.Pointer.Capture(null);
        if (_draggingKeys && _dragDelta != 0)
        {
            var frames = Selected.ToList();
            float d = _dragDelta;
            Selected.Clear();
            foreach (var f in frames) Selected.Add(f + d);
            KeysMoved?.Invoke(frames, d);
        }
        _scrubbing = _draggingKeys = false;
        _dragDelta = 0;
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        double span = _viewEnd - _viewStart;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            double at = FrameAt(e.GetPosition(this).X), k = e.Delta.Y > 0 ? 0.85 : 1 / 0.85;
            _viewStart = at - (at - _viewStart) * k; _viewEnd = at + (_viewEnd - at) * k;
        }
        else
        {
            double d = -Math.Sign(e.Delta.Y) * span * 0.1;
            _viewStart += d; _viewEnd += d;
        }
        InvalidateVisual();
        e.Handled = true;
    }
}
