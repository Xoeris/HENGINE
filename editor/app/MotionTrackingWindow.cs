using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Movie Clip Editor (Blender's motion tracking workspace, simplified). Ctrl+click adds a track, click selects,
// drag moves the selected marker, Ctrl+T / Shift+Ctrl+T track forwards / backwards, Left / Right step
// frames, Delete removes the track. Results go to the scene through ThreeDEditorWindow (keyframes).
public sealed class MotionTrackingWindow : XoerisWindow
{
    readonly ThreeDEditorWindow _editor;
    readonly ClipCanvas _canvas;
    readonly TextBlock _status;
    readonly Slider _frameSlider;
    readonly TextBlock _frameLabel;
    readonly ListBox _trackList;
    readonly StackPanel _trackProps;
    int _frame;
    int _selected = -1;
    CancellationTokenSource? _trackCts;

    // decoded frames (LRU)
    readonly Dictionary<int, Bitmap> _bmps = new();
    readonly Dictionary<int, GrayImage> _grays = new();
    readonly LinkedList<int> _bmpOrder = new(), _grayOrder = new();

    TrackingData D => _editor.Tracking;
    int FrameCount => D.Frames.Count;

    public MotionTrackingWindow(ThreeDEditorWindow editor)
    {
        _editor = editor;
        Title = "Movie Clip Editor - Motion Tracking";
        Width = 1200; Height = 800;
        Background = new SolidColorBrush(Color.Parse("#0E0E14"));
        _canvas = new ClipCanvas(this);
        _status = new TextBlock { Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 11, Margin = new Thickness(8, 4), TextWrapping = TextWrapping.Wrap };
        _frameSlider = new Slider { Minimum = 0, Maximum = 0, Margin = new Thickness(8, 0) };
        _frameSlider.ValueChanged += (_, e) => { int f = (int)Math.Round(e.NewValue); if (f != _frame) SetFrame(f, fromSlider: true); };
        _frameLabel = new TextBlock { Foreground = new SolidColorBrush(Color.Parse("#FFC94A")), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Width = 120, Margin = new Thickness(8, 0) };

        var bar = new WrapPanel { Margin = new Thickness(6) };
        void B(string t, string tip, Action a)
        {
            var b = new Button { Content = Glyph.Content(t, 11), FontSize = 11, Padding = new Thickness(8, 3), Margin = new Thickness(0, 0, 4, 4) };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => a();
            bar.Children.Add(b);
        }
        B("Open Sequence...", "A folder of numbered images (PNG / JPG ...)", () => _ = OpenSequence());
        B("Open Video...", "Needs ffmpeg on PATH: frames are extracted to a temp folder", () => _ = OpenVideo());
        B("Detect Features", "Add tracks on strong corners of this frame", DetectFeatures);
        B("◀◀ Track", "Track the selected (or all) tracks backwards (Shift+Ctrl+T)", () => _ = TrackRun(-1));
        B("◀", "Track one frame backwards (Alt+Left)", () => _ = TrackRun(-1, 1));
        B("▶", "Track one frame forwards (Alt+Right)", () => _ = TrackRun(+1, 1));
        B("Track ▶▶", "Track the selected (or all) tracks forwards (Ctrl+T)", () => _ = TrackRun(+1));
        B("Stop", "Stop tracking", () => _trackCts?.Cancel());
        B("Clear After", "Delete the selected track's markers after this frame", () => ClearMarkers(after: true));
        B("Clear Before", "Delete the selected track's markers before this frame", () => ClearMarkers(after: false));
        B("Solve Camera", "Tripod solve: camera rotation from 3+ tracks, keyed on the Camera", () => _ = Solve());
        B("Link to Object", "Keyframe the selected scene object with the selected track's motion", () => _ = LinkToObject());
        B("Stabilize & Export...", "Write the clip with the selected track held still (PNG)", () => _ = ExportStabilized());

        _trackList = new ListBox { FontSize = 11, MaxHeight = 260 };
        _trackList.SelectionChanged += (_, _) => { if (!_rebuilding && _trackList.SelectedIndex >= 0) { _selected = _trackList.SelectedIndex; RefreshSide(); _canvas.InvalidateVisual(); } };
        _trackProps = new StackPanel { Spacing = 4 };
        var side = new StackPanel { Width = 250, Margin = new Thickness(6), Spacing = 6 };
        side.Children.Add(new TextBlock { Text = "TRACKS", Foreground = new SolidColorBrush(Color.Parse("#FFC94A")), FontSize = 10, FontWeight = FontWeight.Black });
        side.Children.Add(_trackList);
        side.Children.Add(_trackProps);

        var bottom = new DockPanel { Margin = new Thickness(0, 2) };
        DockPanel.SetDock(_frameLabel, Dock.Left);
        bottom.Children.Add(_frameLabel);
        bottom.Children.Add(_frameSlider);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        DockPanel.SetDock(bottom, Dock.Bottom);
        DockPanel.SetDock(side, Dock.Right);
        root.Children.Add(bar);
        root.Children.Add(_status);
        root.Children.Add(bottom);
        root.Children.Add(new ScrollViewer { Content = side });
        root.Children.Add(_canvas);
        Content = root;

        KeyDown += OnKey;
        Closed += (_, _) => { _trackCts?.Cancel(); foreach (var b in _bmps.Values) b.Dispose(); _bmps.Clear(); };
        LoadClip();
        ApplyChrome();
    }

    // ── clip ──
    void LoadClip()
    {
        foreach (var b in _bmps.Values) b.Dispose();
        _bmps.Clear(); _grays.Clear(); _bmpOrder.Clear(); _grayOrder.Clear();
        _frameSlider.Maximum = Math.Max(0, FrameCount - 1);
        _selected = D.Tracks.Count > 0 ? 0 : -1;
        SetFrame(0);
        _canvas.Fit();
        RefreshSide();
        Status(FrameCount == 0 ? "Open an image sequence (or a video with ffmpeg installed) to start tracking."
                               : $"{FrameCount} frames. Ctrl+click adds a track, drag moves a marker, Ctrl+T tracks forwards.");
    }

    async Task OpenSequence()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Image sequence folder" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not string dir) return;
        var frames = Tracker.SequenceIn(dir);
        if (frames.Count == 0) { Status("No images in that folder."); return; }
        SetClip(frames);
    }

    void SetClip(List<string> frames)
    {
        D.Frames = frames;
        D.Tracks.Clear();
        D.SceneStartFrame = _editor.SceneFrame;
        _editor.TrackingEdited();
        LoadClip();
    }

    async Task OpenVideo()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open video", FileTypeFilter = new[] { new FilePickerFileType("Video") { Patterns = new[] { "*.mp4", "*.mov", "*.mkv", "*.avi", "*.webm", "*.m4v" } } },
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not string path) return;
        string outDir = Path.Combine(Path.GetTempPath(), "HENGINE", "clips", Path.GetFileNameWithoutExtension(path) + "_" + Math.Abs(path.GetHashCode()).ToString("x"));
        Directory.CreateDirectory(outDir);
        Status("Extracting frames with ffmpeg...");
        try
        {
            var psi = new ProcessStartInfo("ffmpeg", $"-y -loglevel error -i \"{path}\" -qscale:v 2 \"{Path.Combine(outDir, "frame_%05d.jpg")}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            string err = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            if (p.ExitCode != 0) { Status("ffmpeg failed: " + err.Trim()); return; }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Status("ffmpeg wasn't found on PATH. Install it, or export the video as an image sequence and use Open Sequence.");
            return;
        }
        SetClip(Tracker.SequenceIn(outDir));
    }

    Bitmap? FrameBitmap(int f)
    {
        if (f < 0 || f >= FrameCount) return null;
        if (_bmps.TryGetValue(f, out var b)) return b;
        try { b = new Bitmap(D.Frames[f]); } catch { return null; }
        _bmps[f] = b; _bmpOrder.AddLast(f);
        while (_bmpOrder.Count > 24) { int old = _bmpOrder.First!.Value; _bmpOrder.RemoveFirst(); if (old != _frame) { _bmps[old].Dispose(); _bmps.Remove(old); } else _bmpOrder.AddLast(old); }
        return b;
    }

    GrayImage? FrameGray(int f)
    {
        if (f < 0 || f >= FrameCount) return null;
        lock (_grays)
            if (_grays.TryGetValue(f, out var g)) return g;
        GrayImage img;
        try
        {
            using var bmp = new Bitmap(D.Frames[f]);
            int w = bmp.PixelSize.Width, h = bmp.PixelSize.Height, stride = w * 4;
            var px = new byte[stride * h];
            var handle = GCHandle.Alloc(px, GCHandleType.Pinned);
            try { bmp.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), px.Length, stride); }
            finally { handle.Free(); }
            img = GrayImage.FromBgra(px, w, h, stride);
        }
        catch { return null; }
        lock (_grays)
        {
            _grays[f] = img; _grayOrder.AddLast(f);
            while (_grayOrder.Count > 12) { _grays.Remove(_grayOrder.First!.Value); _grayOrder.RemoveFirst(); }
        }
        return img;
    }

    public PixelSize ClipSize => FrameBitmap(_frame)?.PixelSize ?? new PixelSize(1920, 1080);

    void SetFrame(int f, bool fromSlider = false)
    {
        _frame = Math.Clamp(f, 0, Math.Max(0, FrameCount - 1));
        if (!fromSlider) _frameSlider.Value = _frame;
        _frameLabel.Text = FrameCount == 0 ? "no clip" : $"Frame {_frame + 1} / {FrameCount}  (scene {D.SceneStartFrame + _frame})";
        _canvas.InvalidateVisual();
    }

    // ── tracks ──
    bool _rebuilding;
    void RefreshSide()
    {
        _rebuilding = true;
        try
        {
            _trackList.Items.Clear();
            foreach (var t in D.Tracks) _trackList.Items.Add($"{t.Name}  ({t.Markers.Count})");
            _trackList.SelectedIndex = _selected < D.Tracks.Count ? _selected : -1;
        }
        finally { _rebuilding = false; }

        _trackProps.Children.Clear();
        _trackProps.Children.Add(Field("Scene start frame", D.SceneStartFrame, 1, v => { D.SceneStartFrame = (int)v; SetFrame(_frame); }));
        _trackProps.Children.Add(Field("Focal length (mm)", D.FocalMm, 0.1, v => D.FocalMm = (float)v));
        _trackProps.Children.Add(Field("Sensor width (mm)", D.SensorMm, 0.1, v => D.SensorMm = (float)v));
        if (_selected < 0 || _selected >= D.Tracks.Count) return;
        var tr = D.Tracks[_selected];
        _trackProps.Children.Add(new TextBlock { Text = "SELECTED TRACK", Foreground = new SolidColorBrush(Color.Parse("#FFC94A")), FontSize = 10, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 6, 0, 0) });
        var name = new TextBox { Text = tr.Name, FontSize = 11 };
        name.LostFocus += (_, _) => { tr.Name = name.Text ?? tr.Name; _editor.TrackingEdited(); RefreshSide(); };
        _trackProps.Children.Add(name);
        _trackProps.Children.Add(Field("Pattern size (px)", tr.Pattern * 2 + 1, 2, v => tr.Pattern = Math.Clamp((int)v / 2, 3, 60)));
        _trackProps.Children.Add(Field("Search size (px)", tr.Search * 2 + 1, 2, v => tr.Search = Math.Clamp((int)v / 2, 4, 200)));
        _trackProps.Children.Add(Field("Min correlation", tr.MinCorrelation, 0.05, v => tr.MinCorrelation = (float)Math.Clamp(v, 0, 1)));
        _trackProps.Children.Add(Field("Link: world width", _linkWidth, 0.5, v => _linkWidth = (float)v));
    }

    float _linkWidth = 8f;

    Control Field(string label, double value, double inc, Action<double> set)
    {
        var n = new NumericUpDown { Value = (decimal)value, Increment = (decimal)inc, FontSize = 11, FormatString = inc < 1 ? "0.00" : "0", Width = 110 };
        n.ValueChanged += (_, e) => { if (e.NewValue is decimal v) { set((double)v); _editor.TrackingEdited(); } };
        var d = new DockPanel();
        var l = new TextBlock { Text = label, Foreground = new SolidColorBrush(Color.Parse("#F0F0F5")), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(n, Dock.Right);
        d.Children.Add(n); d.Children.Add(l);
        return d;
    }

    internal void AddTrack(Vector2 p)
    {
        if (FrameCount == 0) return;
        var t = new Track { Name = $"Track.{D.Tracks.Count + 1:D3}" };
        t.Markers[_frame] = new[] { p.X, p.Y };
        D.Tracks.Add(t);
        _selected = D.Tracks.Count - 1;
        _editor.TrackingEdited();
        RefreshSide();
        _canvas.InvalidateVisual();
    }

    internal int PickTrack(Vector2 p, float radius)
    {
        int best = -1; float bd = radius;
        for (int i = 0; i < D.Tracks.Count; i++)
            if (D.Tracks[i].At(_frame) is Vector2 m && Vector2.Distance(m, p) is float d && d < bd) { bd = d; best = i; }
        return best;
    }

    internal void Select(int i) { _selected = i; RefreshSide(); _canvas.InvalidateVisual(); }
    internal void MoveSelected(Vector2 p)
    {
        if (_selected < 0) return;
        D.Tracks[_selected].Markers[_frame] = new[] { p.X, p.Y };
        _canvas.InvalidateVisual();
    }
    internal void MoveDone() => _editor.TrackingEdited();

    void DeleteSelected()
    {
        if (_selected < 0 || _selected >= D.Tracks.Count) return;
        D.Tracks.RemoveAt(_selected);
        _selected = Math.Min(_selected, D.Tracks.Count - 1);
        _editor.TrackingEdited();
        RefreshSide(); _canvas.InvalidateVisual();
    }

    void ClearMarkers(bool after)
    {
        if (_selected < 0) return;
        var t = D.Tracks[_selected];
        foreach (var f in t.Markers.Keys.Where(f => after ? f > _frame : f < _frame).ToList()) t.Markers.Remove(f);
        _editor.TrackingEdited();
        RefreshSide(); _canvas.InvalidateVisual();
    }

    void DetectFeatures()
    {
        if (FrameGray(_frame) is not GrayImage g) return;
        var pts = Tracker.DetectFeatures(g, 24, Math.Max(g.W, g.H) / 14f, 60);
        foreach (var p in pts)
        {
            if (D.Tracks.Any(t => t.At(_frame) is Vector2 m && Vector2.Distance(m, p) < 20)) continue;
            var t = new Track { Name = $"Track.{D.Tracks.Count + 1:D3}" };
            t.Markers[_frame] = new[] { p.X, p.Y };
            D.Tracks.Add(t);
        }
        _editor.TrackingEdited();
        RefreshSide(); _canvas.InvalidateVisual();
        Status($"Detected {pts.Count} features. Track them with Ctrl+T.");
    }

    // Tracks the selected track (or every track with a marker on this frame) frame by frame in `dir`.
    async Task TrackRun(int dir, int maxFrames = int.MaxValue)
    {
        if (_trackCts != null || FrameCount == 0) return;
        var tracks = (_selected >= 0 && _selected < D.Tracks.Count ? new[] { D.Tracks[_selected] } : D.Tracks.ToArray())
                     .Where(t => t.Has(_frame)).ToList();
        if (tracks.Count == 0) { Status("No marker on this frame to track from."); return; }
        _trackCts = new CancellationTokenSource();
        var ct = _trackCts.Token;
        int f = _frame, done = 0;
        var active = new HashSet<Track>(tracks);
        try
        {
            while (active.Count > 0 && !ct.IsCancellationRequested && done < maxFrames)
            {
                int nf = f + dir;
                if (nf < 0 || nf >= FrameCount) break;
                int from = f;
                // inputs read here, results written back here: the canvas reads the markers on this thread
                var jobs = active.Select(t => (t, p: t.At(from)!.Value, prev: t.At(from - dir))).ToList();
                var found = await Task.Run(() =>
                {
                    var a = FrameGray(from); var b = FrameGray(nf);
                    var r = new (Track t, Vector2? pos)[jobs.Count];
                    if (a == null || b == null) { for (int i = 0; i < r.Length; i++) r[i] = (jobs[i].t, null); return r; }
                    Parallel.For(0, jobs.Count, i =>
                    {
                        var (t, p, prev) = jobs[i];
                        var predicted = prev is Vector2 pp ? p + (p - pp) : p;   // constant velocity
                        var (np, score) = Tracker.Match(a, b, p, predicted, t.Pattern, t.Search);
                        bool inside = np.X > t.Pattern && np.Y > t.Pattern && np.X < b.W - t.Pattern && np.Y < b.H - t.Pattern;
                        r[i] = (t, score >= t.MinCorrelation && inside ? np : null);
                    });
                    return r;
                }, ct);
                foreach (var (t, pos) in found)
                    if (pos is Vector2 np) t.Markers[nf] = new[] { np.X, np.Y };
                    else active.Remove(t);
                f = nf; done++;
                SetFrame(f);
                Status($"Tracking... frame {f + 1}: {active.Count} of {tracks.Count} tracks still followed");
                await Task.Yield();
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _trackCts.Dispose(); _trackCts = null;
            _editor.TrackingEdited();
            RefreshSide();
            Status($"Tracked {done} frame{(done == 1 ? "" : "s")}. {tracks.Count - active.Count} track(s) lost (low correlation or left the frame).");
        }
    }

    async Task Solve()
    {
        if (FrameCount == 0) return;
        var size = ClipSize;
        var (orient, err, solved) = Tracker.SolveTripod(D, size.Width, size.Height);
        if (solved < 2) { Status("Solve needs at least 3 tracks shared by consecutive frames."); return; }
        int keys = await _editor.ApplyCameraSolve(orient);
        Status($"Solved {solved} frames, average error {err:0.00} px. {keys} rotation keys on the Camera (from scene frame {D.SceneStartFrame}).");
        _editor.Log($"[TRACKING] Tripod solve: {solved} frames, error {err:0.00} px");
    }

    async Task LinkToObject()
    {
        if (_selected < 0 || _selected >= D.Tracks.Count) { Status("Select a track first."); return; }
        int n = await _editor.LinkTrackToObject(D.Tracks[_selected], ClipSize.Width, _linkWidth);
        Status(n == 0 ? "Select a scene object (in the 3D editor) to link the track to." : $"Keyed {n} frames of motion on the selected object.");
    }

    async Task ExportStabilized()
    {
        if (_selected < 0 || _selected >= D.Tracks.Count) { Status("Select the track to hold still."); return; }
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folder for the stabilized frames" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not string dir) return;
        var t = D.Tracks[_selected];
        var anchor = t.At(_frame) ?? t.At(t.Markers.Keys.Min())!.Value;
        int written = 0;
        for (int f = 0; f < FrameCount; f++)
        {
            Status($"Exporting frame {f + 1} / {FrameCount}...");
            await Task.Yield();
            var shift = t.At(f) is Vector2 m ? anchor - m : Vector2.Zero;
            await Task.Run(() => WriteShifted(D.Frames[f], Path.Combine(dir, $"stabilized_{f + 1:D5}.png"), (int)MathF.Round(shift.X), (int)MathF.Round(shift.Y)));
            written++;
        }
        Status($"Wrote {written} stabilized frames to {dir}");
    }

    static void WriteShifted(string src, string dst, int dx, int dy)
    {
        using var bmp = new Bitmap(src);
        int w = bmp.PixelSize.Width, h = bmp.PixelSize.Height, stride = w * 4;
        var px = new byte[stride * h];
        var handle = GCHandle.Alloc(px, GCHandleType.Pinned);
        try { bmp.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), px.Length, stride); }
        finally { handle.Free(); }
        var outPx = new byte[px.Length];
        for (int y = 0; y < h; y++)
        {
            int sy = y - dy;
            if (sy < 0 || sy >= h) continue;
            for (int x = 0; x < w; x++)
            {
                int sx = x - dx;
                if (sx < 0 || sx >= w) continue;
                Buffer.BlockCopy(px, sy * stride + sx * 4, outPx, y * stride + x * 4, 4);
            }
        }
        using var wb = new WriteableBitmap(new PixelSize(w, h), new Avalonia.Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = wb.Lock())
            for (int y = 0; y < h; y++) Marshal.Copy(outPx, y * stride, fb.Address + y * fb.RowBytes, stride);
        wb.Save(dst);
    }

    void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox) return;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control), shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift), alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        switch (e.Key)
        {
            case Key.T when ctrl: _ = TrackRun(shift ? -1 : +1); break;
            case Key.Left when alt: _ = TrackRun(-1, 1); break;
            case Key.Right when alt: _ = TrackRun(+1, 1); break;
            case Key.Left: SetFrame(shift ? 0 : _frame - 1); break;
            case Key.Right: SetFrame(shift ? FrameCount - 1 : _frame + 1); break;
            case Key.Delete or Key.X: DeleteSelected(); break;
            case Key.Escape: _trackCts?.Cancel(); break;
            case Key.F: _canvas.Fit(); break;
            default: return;
        }
        e.Handled = true;
    }

    void Status(string s) => _status.Text = s;

    // ── canvas ──
    sealed class ClipCanvas : Control
    {
        readonly MotionTrackingWindow _o;
        double _zoom = 1, _panX, _panY;
        bool _dragging, _panning;
        Point _last;

        public ClipCanvas(MotionTrackingWindow o) { _o = o; ClipToBounds = true; Focusable = true; }

        Point ToScreen(Vector2 p) => new(_panX + p.X * _zoom, _panY + p.Y * _zoom);
        Vector2 ToImage(Point p) => new((float)((p.X - _panX) / _zoom), (float)((p.Y - _panY) / _zoom));

        public void Fit()
        {
            var s = _o.ClipSize;
            if (Bounds.Width <= 0) return;
            _zoom = Math.Min(Bounds.Width / s.Width, Bounds.Height / s.Height) * 0.95;
            _panX = (Bounds.Width - s.Width * _zoom) / 2; _panY = (Bounds.Height - s.Height * _zoom) / 2;
            InvalidateVisual();
        }

        protected override void OnSizeChanged(SizeChangedEventArgs e) { base.OnSizeChanged(e); Fit(); }

        public override void Render(DrawingContext ctx)
        {
            ctx.FillRectangle(new SolidColorBrush(Color.Parse("#101016")), new Rect(Bounds.Size));
            var bmp = _o.FrameBitmap(_o._frame);
            if (bmp == null)
            {
                var ft = new FormattedText("No clip - Open Sequence or Open Video", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 14, new SolidColorBrush(Color.Parse("#666677")));
                ctx.DrawText(ft, new Point(20, 20));
                return;
            }
            var s = bmp.PixelSize;
            ctx.DrawImage(bmp, new Rect(0, 0, s.Width, s.Height), new Rect(_panX, _panY, s.Width * _zoom, s.Height * _zoom));
            var tracks = _o.D.Tracks;
            for (int i = 0; i < tracks.Count; i++)
            {
                var t = tracks[i];
                bool sel = i == _o._selected;
                // path: 20 frames around the current one
                var pts = t.Markers.Where(kv => Math.Abs(kv.Key - _o._frame) <= 20).OrderBy(kv => kv.Key).Select(kv => ToScreen(new Vector2(kv.Value[0], kv.Value[1]))).ToList();
                var pathPen = new Pen(new SolidColorBrush(sel ? Color.Parse("#FFC94A") : Color.Parse("#A04060FF")), 1);
                for (int k = 1; k < pts.Count; k++) ctx.DrawLine(pathPen, pts[k - 1], pts[k]);
                if (t.At(_o._frame) is not Vector2 m) continue;
                var c = ToScreen(m);
                double ph = t.Pattern * _zoom, sh = t.Search * _zoom;
                var col = sel ? Color.Parse("#FFFFFF") : Color.Parse("#FFD24A");
                ctx.DrawRectangle(null, new Pen(new SolidColorBrush(col), sel ? 1.6 : 1), new Rect(c.X - ph, c.Y - ph, ph * 2, ph * 2));
                if (sel) ctx.DrawRectangle(null, new Pen(new SolidColorBrush(Color.Parse("#80FFFFFF")), 1, new DashStyle(new double[] { 3, 3 }, 0)), new Rect(c.X - sh, c.Y - sh, sh * 2, sh * 2));
                ctx.DrawLine(new Pen(new SolidColorBrush(col), 1), new Point(c.X - 3, c.Y), new Point(c.X + 3, c.Y));
                ctx.DrawLine(new Pen(new SolidColorBrush(col), 1), new Point(c.X, c.Y - 3), new Point(c.X, c.Y + 3));
                var label = new FormattedText(t.Name, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, new SolidColorBrush(col));
                ctx.DrawText(label, new Point(c.X + ph + 3, c.Y - ph - 2));
            }
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            Focus();
            var pt = e.GetCurrentPoint(this);
            _last = pt.Position;
            if (pt.Properties.IsMiddleButtonPressed || pt.Properties.IsRightButtonPressed) { _panning = true; e.Pointer.Capture(this); return; }
            var ip = ToImage(pt.Position);
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) { _o.AddTrack(ip); _dragging = true; e.Pointer.Capture(this); return; }
            int hit = _o.PickTrack(ip, (float)(14 / _zoom) + 8);
            _o.Select(hit);
            if (hit >= 0) { _dragging = true; e.Pointer.Capture(this); }
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var p = e.GetPosition(this);
            if (_panning) { _panX += p.X - _last.X; _panY += p.Y - _last.Y; InvalidateVisual(); }
            else if (_dragging) _o.MoveSelected(ToImage(p));
            _last = p;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_dragging) _o.MoveDone();
            _dragging = _panning = false;
            e.Pointer.Capture(null);
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            var p = e.GetPosition(this);
            double k = e.Delta.Y > 0 ? 1.15 : 1 / 1.15;
            _panX = p.X - (p.X - _panX) * k; _panY = p.Y - (p.Y - _panY) * k;
            _zoom *= k;
            InvalidateVisual();
        }
    }
}
