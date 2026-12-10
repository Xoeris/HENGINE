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

    /// <summary>One bar per scene layer, drawn under the ruler (layer-row timeline). The selected row shows <see cref="Keys"/>.</summary>
    public sealed record LayerRow(string Id, string Name, Color Color, bool IsSelected);
    public IReadOnlyList<LayerRow> Rows { get; private set; } = Array.Empty<LayerRow>();
    public double Fps { get; set; } = 24;
    public const double RulerH = 26, RowH = 26;
    public event Action<string>? RowClicked;

    public void SetRows(IReadOnlyList<LayerRow> rows) { Rows = rows; ScrollTo(ScrollY); InvalidateVisual(); }

    /// <summary>Vertical scroll of the layer rows in pixels; the layer list follows it through <see cref="Scrolled"/>.</summary>
    public double ScrollY { get; private set; }
    public event Action<double>? Scrolled;
    double MaxScroll => Math.Max(0, RulerH + Rows.Count * RowH - Bounds.Height);

    public void ScrollTo(double y)
    {
        y = Math.Clamp(y, 0, MaxScroll);
        if (y == ScrollY) return;
        ScrollY = y;
        Scrolled?.Invoke(y);
        InvalidateVisual();
    }

    /// <summary>Scrolls just far enough to show row <paramref name="index"/>.</summary>
    public void ShowRow(int index)
    {
        if (index < 0 || Bounds.Height <= RulerH + RowH) return;
        double top = index * RowH, view = Bounds.Height - RulerH;
        if (top < ScrollY) ScrollTo(top);
        else if (top + RowH > ScrollY + view) ScrollTo(top + RowH - view);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e) { base.OnSizeChanged(e); ScrollTo(ScrollY); }
    public readonly HashSet<float> Selected = new();

    public event Action<float>? FrameChanged;             // scrubbing
    public event Action<List<float>, float>? KeysMoved;   // (frames, delta) on release

    double _viewStart = -5, _viewEnd = 255;
    bool _scrubbing, _draggingKeys;
    double _dragStartX;
    float _dragDelta;

    static readonly IBrush Bg = new SolidColorBrush(Color.Parse("#1E1E1E"));
    static readonly IBrush RulerBg = new SolidColorBrush(Color.Parse("#1A1A1A"));
    static readonly IBrush StripeA = new SolidColorBrush(Color.Parse("#1E1E1E"));
    static readonly IBrush StripeB = new SolidColorBrush(Color.Parse("#222222"));
    static readonly IBrush OutRange = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0));
    static readonly IBrush Tick = new SolidColorBrush(Color.Parse("#4A4A52"));
    static readonly IBrush Label = new SolidColorBrush(Color.Parse("#9A9AA2"));
    static readonly IBrush KeyFill = new SolidColorBrush(Color.Parse("#E8E8F0"));
    static readonly IBrush KeySel = new SolidColorBrush(Color.Parse("#FFB020"));
    static readonly IBrush Playhead = new SolidColorBrush(Color.Parse("#4A8CFF"));
    static readonly Typeface Face = new("Consolas");

    public TimelineControl() { ClipToBounds = true; Focusable = true; MinHeight = 60; Cursor = new Cursor(StandardCursorType.Arrow); }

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

    // the key row: the selected layer's bar, or (no layers) the band under the ruler
    double KeyY()
    {
        for (int i = 0; i < Rows.Count; i++)
            if (Rows[i].IsSelected)
            {
                double y = RulerH + i * RowH + RowH / 2 - ScrollY;
                return y > RulerH ? y : -1000;   // hidden while scrolled under the ruler
            }
        return Rows.Count == 0 ? Math.Max(RulerH + RowH / 2, Bounds.Height * 0.62) : -1000;
    }

    string TimeLabel(int f)
    {
        double fps = Math.Max(Fps, 1);
        int sec = (int)Math.Floor(f / fps);
        int fr = (int)Math.Round(f - sec * fps);
        return $"{sec:00}:{fr:00}f";
    }

    public override void Render(DrawingContext ctx)
    {
        var w = Bounds.Width; var h = Bounds.Height;
        ctx.FillRectangle(Bg, new Rect(0, 0, w, h));

        // layer rows: alternating stripes and one bar per layer spanning the frame range
        double xs = X(Start), xe = X(End);
        for (int i = 0; i < Rows.Count; i++)
        {
            double y = RulerH + i * RowH - ScrollY;
            if (y > h) break;
            if (y + RowH <= RulerH) continue;
            ctx.FillRectangle(i % 2 == 0 ? StripeB : StripeA, new Rect(0, y, w, RowH));
            var row = Rows[i];
            double bx = Math.Max(xs, 0), bw = Math.Min(xe, w) - bx;
            if (bw > 0)
            {
                var fill = new SolidColorBrush(row.Color, row.IsSelected ? 0.95 : 0.78);
                ctx.DrawRectangle(fill, row.IsSelected ? new Pen(Brushes.White, 1) : null, new Rect(bx, y + 4, bw, RowH - 8), 2, 2);
            }
        }

        // outside the frame range
        if (xs > 0) ctx.FillRectangle(OutRange, new Rect(0, 0, Math.Min(xs, w), h));
        if (xe < w) ctx.FillRectangle(OutRange, new Rect(Math.Max(xe, 0), 0, w - Math.Max(xe, 0), h));

        // ruler: labels as seconds:frames, ticks on a darker band
        ctx.FillRectangle(RulerBg, new Rect(0, 0, w, RulerH));
        ctx.DrawLine(new Pen(Tick, 1), new Point(0, RulerH - 0.5), new Point(w, RulerH - 0.5));
        double pxPerFrame = w / Math.Max(_viewEnd - _viewStart, 1e-6);
        int[] steps = { 1, 2, 5, 10, 12, 24, 25, 30, 48, 50, 60, 100, 120, 240, 250, 500, 1000 };
        int step = steps.FirstOrDefault(s => s * pxPerFrame >= 70, 1000);
        int first = (int)Math.Floor(_viewStart / step) * step;
        var tickPen = new Pen(Tick, 1);
        for (int f = first; f <= _viewEnd; f += step)
        {
            double x = Math.Round(X(f)) + 0.5;
            ctx.DrawLine(tickPen, new Point(x, RulerH - 9), new Point(x, RulerH));
            var ft = new FormattedText(TimeLabel(f), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 10, Label);
            ctx.DrawText(ft, new Point(x + 3, 3));
        }
        int minor = Math.Max(1, step / 5);
        if (minor < step)
        {
            int mFirst = (int)Math.Floor(_viewStart / minor) * minor;
            for (int f = mFirst; X(f) <= w + 1; f += minor)
            {
                if (f % step == 0) continue;
                double mx = Math.Round(X(f)) + 0.5;
                ctx.DrawLine(tickPen, new Point(mx, RulerH - 4), new Point(mx, RulerH));
            }
        }

        // keyframes of the selected layer, on its bar
        double ky = KeyY(), r = 5;
        if (ky > 0)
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

        // playhead: a thin line through every row with a round handle on the ruler
        double px = X(Frame);
        ctx.DrawLine(new Pen(Playhead, 1), new Point(px, 0), new Point(px, h));
        ctx.DrawEllipse(Playhead, null, new Point(px, 6), 7, 7);
    }

    float? KeyAt(Point p)
    {
        double ky = KeyY();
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
        else if (pt.Position.Y > RulerH && Rows.Count > 0 && (int)((pt.Position.Y - RulerH + ScrollY) / RowH) is int ri && ri < Rows.Count && !Rows[ri].IsSelected)
        {
            RowClicked?.Invoke(Rows[ri].Id);
            e.Handled = true;
            return;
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
        else if (MaxScroll > 0 && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            ScrollTo(ScrollY - e.Delta.Y * RowH);   // layers overflow: wheel scrolls them, Shift+wheel pans time
        }
        else
        {
            // some platforms turn Shift+wheel into a horizontal delta
            double d = -Math.Sign(e.Delta.Y != 0 ? e.Delta.Y : e.Delta.X) * span * 0.1;
            _viewStart += d; _viewEnd += d;
        }
        InvalidateVisual();
        e.Handled = true;
    }
}
