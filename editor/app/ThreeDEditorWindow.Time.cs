using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// The Time object (Add > Physics > Time): the whole scene's clock. It scales, pauses, reverses and (with its Speed Graph) varies the
// speed of everything that moves by itself: the timeline's playback, GAME physics and scripts, and the viewport's rain, waves,
// tornado and VFX. The native side (viewport_storm.inc / g_clock) holds the clock; this file feeds it and draws its graph.
public partial class ThreeDEditorWindow
{
    // the scene's speed at `real` seconds after the clock started (the same curve the viewport uses): 1 = real time, 0 paused, < 0 rewinding
    private float TimeSpeedAt(double real)
    {
        var w = _weather;
        if (!WeatherOn("TimeNode")) return 1f;
        if (w.TimePaused) return 0f;
        double t = real;
        if (w.TimeLoop && w.TimeDuration > 0.01f) t %= w.TimeDuration;
        return w.TimeScale * SpeedGraphEditor.Evaluate(w.TimePoints, (float)t) * (w.TimeReverse ? -1f : 1f);
    }

    private void SendTime()
    {
        if (!_isEngineLinked) return;
        var w = _weather;
        _controller.SendMessage(JsonSerializer.Serialize(new
        {
            type = "ipc_set_time",
            data = new
            {
                on = WeatherOn("TimeNode"), scale = w.TimeScale, paused = w.TimePaused, reverse = w.TimeReverse, loop = w.TimeLoop, duration = w.TimeDuration,
                points = w.TimePoints.Select(p => new[] { p[0], p[1] }).ToArray(),
            },
        }));
    }

    // the timeline's position drives the viewport's clock (waves, rain, the tornado's travel follow the frame shown)
    private void SendSceneTime(float frame)
    {
        if (!_isEngineLinked) return;
        double t = (frame - _anim.FrameStart) / Math.Max(_anim.Fps, 1f);
        _controller.SendMessage("{\"type\": \"ipc_scene_time\", \"t\": " + t.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + "}");
    }

    // every speed graph on screen (the Inspector's and the bottom panel's tab) shares the Time object's points; they redraw together
    private readonly List<SpeedGraphEditor> _timeGraphs = new();

    private void OpenSpeedGraphTab()
    {
        var w = _weather;
        _timeGraphs.RemoveAll(g => !g.IsVisible && g.Parent == null);
        var big = new SpeedGraphEditor { Points = w.TimePoints, Duration = w.TimeDuration, MinHeight = 90 };
        big.Changed += () => { SendWeather(); MarkChanged("Speed graph"); foreach (var g in _timeGraphs) g.InvalidateVisual(); };
        _timeGraphs.Add(big);
        BottomSpeedPage.Child = big;
        BtnTabSpeed.IsVisible = true;
        _consoleTab = false; _speedTab = true; _hostTab = false;
        ApplyBottomTabs();
        if (_bottomHidden) BottomHide_Click(null, new Avalonia.Interactivity.RoutedEventArgs());
        if (BottomRow.Height.IsAbsolute && BottomRow.Height.Value < 260) BottomRow.Height = new GridLength(260);
    }

    private void BuildTimeUi(Panel rows, EditorProject.WeatherSettings w, Action<string> edited)
    {
        _timeGraphs.RemoveAll(g => g.Parent != BottomSpeedPage);   // the Inspector's graphs are rebuilt with the panel; the bottom tab's stays
        TxtWeatherSub.Text = "The scene's clock: speed, pause, rewind (Physics group)";
        rows.Children.Add(SliderRow("Speed", 0, 4, w.TimeScale, v => { w.TimeScale = (float)v; edited("Time speed"); }, def: Def(w, "TimeScale")));
        var paused = new CheckBox { Content = "Paused (freeze everything)", IsChecked = w.TimePaused, FontSize = 10, Foreground = Brushes.WhiteSmoke };
        paused.IsCheckedChanged += (_, _) => { if (_buildingWeatherUi) return; w.TimePaused = paused.IsChecked == true; edited("Time paused"); };
        rows.Children.Add(paused);
        var rev = new CheckBox { Content = "Rewind (run backwards)", IsChecked = w.TimeReverse, FontSize = 10, Foreground = Brushes.WhiteSmoke };
        rev.IsCheckedChanged += (_, _) => { if (_buildingWeatherUi) return; w.TimeReverse = rev.IsChecked == true; edited("Time rewind"); };
        rows.Children.Add(rev);
        rows.Children.Add(new TextBlock { Text = "SPEED GRAPH", FontSize = 10, FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(Color.Parse("#FFC94A")), Margin = new Thickness(0, 8, 0, 2) });
        rows.Children.Add(Btn("Open in Bottom Panel", "Show the speed graph as a tab next to Timeline and Console", OpenSpeedGraphTab));
        SpeedGraphEditor? graph = null;
        // the graph follows the slider in place: rebuilding the panel on every step replaced the slider mid-drag, so it could not be dragged continuously
        rows.Children.Add(SliderRow("Graph Length (s)", 1, 120, w.TimeDuration, v => { w.TimeDuration = (float)v; foreach (var g in _timeGraphs) { g.Duration = w.TimeDuration; g.InvalidateVisual(); } edited("Time graph length"); }, def: Def(w, "TimeDuration")));
        graph = new SpeedGraphEditor { Points = w.TimePoints, Duration = w.TimeDuration, Height = 150, Margin = new Thickness(0, 2, 0, 4) };
        graph.Changed += () => { edited("Speed graph"); foreach (var g in _timeGraphs) g.InvalidateVisual(); };
        _timeGraphs.Add(graph);
        rows.Children.Add(graph);
        var loop = new CheckBox { Content = "Loop the graph", IsChecked = w.TimeLoop, FontSize = 10, Foreground = Brushes.WhiteSmoke };
        loop.IsCheckedChanged += (_, _) => { if (_buildingWeatherUi) return; w.TimeLoop = loop.IsChecked == true; edited("Time graph loop"); };
        rows.Children.Add(loop);
        var presets = new WrapPanel();
        void Preset(string name, params (float t, float s)[] pts)
        {
            presets.Children.Add(Btn(name, "Replace the graph with this shape", () =>
            {
                float d = w.TimeDuration;
                w.TimePoints.Clear();
                foreach (var (t, s) in pts) w.TimePoints.Add(new[] { t * d, s });
                edited("Speed graph preset");
                RebuildWeatherUi("TimeNode");
            }));
        }
        Preset("Flat", (0, 1), (1, 1));
        Preset("Slow Motion", (0, 1), (0.15f, 0.2f), (0.85f, 0.2f), (1, 1));
        Preset("Bullet Time", (0, 1), (0.3f, 1), (0.4f, 0.05f), (0.6f, 0.05f), (0.7f, 1), (1, 1));
        Preset("Pulse", (0, 1), (0.25f, 2.5f), (0.5f, 0.1f), (0.75f, 2.5f), (1, 1));
        Preset("Freeze Frame", (0, 1), (0.4f, 1), (0.45f, 0), (0.6f, 0), (0.65f, 1), (1, 1));
        rows.Children.Add(presets);
        rows.Children.Add(Hint("The scene's clock. Speed 0.2 is slow motion, 2 is fast forward; Paused stops everything that moves by itself; Rewind runs it backwards " +
                               "(GAME physics replays what the bodies did, up to about a minute). Click the graph to add a point, drag to move it, right-click to remove it: " +
                               "the speed follows the curve over the graph's length, then loops. It slows the timeline's playback, GAME physics and scripts, and the viewport's rain, waves, tornado and VFX. " +
                               "Speed 1 on the dotted line is normal."));
    }
}

// The Time object's speed curve: time (left to right) against speed (bottom to top, the dotted line is 1x).
public sealed class SpeedGraphEditor : Control
{
    public List<float[]> Points { get; set; } = new();     // (seconds, speed)
    public float Duration { get; set; } = 10f;
    public float MaxSpeed { get; set; } = 4f;
    public event Action? Changed;
    private int _drag = -1;

    // the same easing as the viewport's ClockGraphSpeed: smooth between the points
    public static float Evaluate(List<float[]> pts, float t)
    {
        if (pts.Count == 0) return 1f;
        var p = pts.OrderBy(x => x[0]).ToList();
        if (t <= p[0][0]) return p[0][1];
        for (int i = 1; i < p.Count; i++)
            if (t <= p[i][0])
            {
                float a = p[i - 1][0], b = p[i][0];
                float k = b > a ? (t - a) / (b - a) : 1f;
                k = k * k * (3f - 2f * k);
                return p[i - 1][1] + (p[i][1] - p[i - 1][1]) * k;
            }
        return p[^1][1];
    }

    private Rect Plot => new(Bounds.Width * 0.0 + 28, 6, Math.Max(10, Bounds.Width - 36), Math.Max(10, Bounds.Height - 22));
    private Point ToPx(float t, float s) { var r = Plot; return new Point(r.X + r.Width * Math.Clamp(t / Math.Max(Duration, 0.01f), 0, 1), r.Bottom - r.Height * Math.Clamp(s / MaxSpeed, 0, 1)); }
    private (float t, float s) FromPx(Point p)
    {
        var r = Plot;
        float t = (float)Math.Clamp((p.X - r.X) / r.Width, 0, 1) * Duration;
        float s = (float)Math.Clamp((r.Bottom - p.Y) / r.Height, 0, 1) * MaxSpeed;
        return ((float)Math.Round(t, 2), (float)Math.Round(s / 0.05f) * 0.05f);
    }

    public override void Render(DrawingContext ctx)
    {
        var r = Plot;
        ctx.DrawRectangle(new SolidColorBrush(Color.Parse("#16161C")), new Pen(new SolidColorBrush(Color.Parse("#34343E")), 1), new Rect(0, 0, Bounds.Width, Bounds.Height), 4);
        var grid = new Pen(new SolidColorBrush(Color.Parse("#26262E")), 1);
        var label = new SolidColorBrush(Color.Parse("#8A8A96"));
        for (int s = 0; s <= (int)MaxSpeed; s++)
        {
            var y = ToPx(0, s).Y;
            ctx.DrawLine(s == 1 ? new Pen(new SolidColorBrush(Color.Parse("#5A5A66")), 1, DashStyle.Dash) : grid, new Point(r.X, y), new Point(r.Right, y));
            var ft = new FormattedText(s + "x", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 9, label);
            ctx.DrawText(ft, new Point(2, y - 6));
        }
        for (int i = 0; i <= 5; i++)
        {
            float t = Duration * i / 5f; var x = ToPx(t, 0).X;
            ctx.DrawLine(grid, new Point(x, r.Y), new Point(x, r.Bottom));
            var ft = new FormattedText(t.ToString("0.#") + "s", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 9, label);
            ctx.DrawText(ft, new Point(x - 8, r.Bottom + 3));
        }
        var line = new StreamGeometry();
        using (var g = line.Open())
        {
            const int n = 160;
            for (int i = 0; i <= n; i++)
            {
                float t = Duration * i / n;
                var p = ToPx(t, Evaluate(Points, t));
                if (i == 0) g.BeginFigure(p, false); else g.LineTo(p);
            }
            g.EndFigure(false);
        }
        ctx.DrawGeometry(null, new Pen(new SolidColorBrush(Color.Parse("#FFC94A")), 2), line);
        foreach (var p in Points)
            ctx.DrawEllipse(new SolidColorBrush(Color.Parse("#1A1A20")), new Pen(new SolidColorBrush(Color.Parse("#FFC94A")), 2), ToPx(p[0], p[1]), 4.5, 4.5);
    }

    private int HitPoint(Point px)
    {
        for (int i = 0; i < Points.Count; i++)
        {
            var q = ToPx(Points[i][0], Points[i][1]);
            if ((q - px).X * (q - px).X + (q - px).Y * (q - px).Y <= 81) return i;
        }
        return -1;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pt = e.GetCurrentPoint(this);
        var px = pt.Position;
        int hit = HitPoint(px);
        if (pt.Properties.IsRightButtonPressed)
        {
            if (hit >= 0 && Points.Count > 2) { Points.RemoveAt(hit); InvalidateVisual(); Changed?.Invoke(); }
            e.Handled = true;
            return;
        }
        if (!pt.Properties.IsLeftButtonPressed) return;
        if (hit < 0)
        {
            var (t, s) = FromPx(px);
            Points.Add(new[] { t, s });
            Points.Sort((a, b) => a[0].CompareTo(b[0]));
            hit = Points.FindIndex(p => p[0] == t && p[1] == s);
            Changed?.Invoke();
        }
        _drag = hit;
        e.Pointer.Capture(this);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag < 0 || _drag >= Points.Count) return;
        var (t, s) = FromPx(e.GetPosition(this));
        var p = Points[_drag];
        // a point stays between its neighbours in time
        float lo = _drag > 0 ? Points[_drag - 1][0] : 0f, hi = _drag < Points.Count - 1 ? Points[_drag + 1][0] : Duration;
        p[0] = Math.Clamp(t, lo, hi); p[1] = s;
        InvalidateVisual();
        Changed?.Invoke();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _drag = -1;
        e.Pointer.Capture(null);
    }
}
