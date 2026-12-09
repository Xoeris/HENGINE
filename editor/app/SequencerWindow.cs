using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Video Sequence Editor window: preview on top, strips on channels below, the selected strip's properties on the
// right. Drag a strip to move it (time and channel), drag its ends to trim, click the ruler to move the playhead,
// Space plays, K splits the selected strip at the playhead, X / Delete removes it. Render writes PNG frames (and
// an MP4 when ffmpeg is on PATH).
public sealed class SequencerWindow : XoerisWindow
{
    readonly SequencerData _d;
    readonly Action _changed;
    readonly Image _preview = new() { Stretch = Stretch.Uniform };
    readonly TimelineView _timeline;
    readonly StackPanel _props = new() { Spacing = 4, Margin = new Thickness(8) };
    readonly TextBlock _status = new() { Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 11, Margin = new Thickness(8, 4) };
    readonly Dictionary<string, List<string>> _folders = new();
    readonly Dictionary<string, Bitmap?> _bitmaps = new();
    readonly LinkedList<string> _bitmapOrder = new();
    int _frame;
    int _selected = -1;
    DispatcherTimer? _play;
    Stopwatch _clock = new();
    int _playStart;
    bool _buildingProps;

    public SequencerWindow(SequencerData data, Action changed)
    {
        _d = data; _changed = changed;
        _frame = _d.FrameStart;
        Title = "Video Sequencer";
        Width = 1280; Height = 820;
        Background = new SolidColorBrush(Color.Parse("#0E0E14"));
        _timeline = new TimelineView(this) { Height = 260 };

        var bar = new WrapPanel { Margin = new Thickness(6) };
        void B(string t, string tip, Action a)
        {
            var b = new Button { Content = Glyph.Content(t, 11), FontSize = 11, Padding = new Thickness(8, 3), Margin = new Thickness(0, 0, 4, 4) };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => a();
            bar.Children.Add(b);
        }
        B("Add Image...", "A still image strip", () => _ = AddImage());
        B("Add Image Sequence...", "A folder of numbered images (e.g. Render Animation output)", () => _ = AddSequence());
        B("Add Color", "A solid colour strip (backgrounds, fades to black)", () => AddStrip(new SeqStrip { Kind = "color", Name = "Color" }));
        B("Add Text", "A title / caption strip", () => AddStrip(new SeqStrip { Kind = "text", Name = "Text", Channel = 3 }));
        B("Add Sound...", "An audio strip (mixed into the rendered MP4)", () => _ = AddSound());
        B("Split (K)", "Cut the selected strip at the playhead", SplitSelected);
        B("Delete (X)", "Remove the selected strip", DeleteSelected);
        B("▶ / ❚❚ (Space)", "Play / pause", TogglePlay);
        B("Render...", "Write every frame of the range as PNG (and MP4 with ffmpeg)", () => _ = RenderOut());

        var previewBox = new Border { Background = new SolidColorBrush(Color.Parse("#050508")), Margin = new Thickness(8), Child = _preview };
        var main = new Grid { RowDefinitions = new RowDefinitions("*,Auto,260") };
        Grid.SetRow(previewBox, 0);
        var split = new GridSplitter { Height = 4, Background = new SolidColorBrush(Color.Parse("#1A1A24")), ResizeDirection = GridResizeDirection.Rows };
        Grid.SetRow(split, 1);
        Grid.SetRow(_timeline, 2);
        main.Children.Add(previewBox); main.Children.Add(split); main.Children.Add(_timeline);

        var side = new ScrollViewer { Width = 300, Content = _props };
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top); DockPanel.SetDock(_status, Dock.Bottom); DockPanel.SetDock(side, Dock.Right);
        root.Children.Add(bar); root.Children.Add(_status); root.Children.Add(side); root.Children.Add(main);
        Content = root;

        KeyDown += OnKey;
        Closed += (_, _) => { _play?.Stop(); foreach (var b in _bitmaps.Values) b?.Dispose(); _bitmaps.Clear(); };
        Opened += (_, _) => { BuildProps(); ShowFrame(); };
        ApplyChrome();
    }

    // ── data helpers ──
    List<string> Folder(string path)
    {
        if (!_folders.TryGetValue(path, out var list)) { list = SequencerData.ListImages(path); _folders[path] = list; }
        return list;
    }

    Bitmap? LoadBitmap(string path)
    {
        if (_bitmaps.TryGetValue(path, out var b)) return b;
        try { b = new Bitmap(path); } catch { b = null; }
        _bitmaps[path] = b; _bitmapOrder.AddLast(path);
        while (_bitmapOrder.Count > 40) { var old = _bitmapOrder.First!.Value; _bitmapOrder.RemoveFirst(); _bitmaps[old]?.Dispose(); _bitmaps.Remove(old); }
        return b;
    }

    SeqStrip? Selected => _d.Clips.FirstOrDefault(c => c.Id == _selected);

    void Edited(string what, bool rebuildProps = false)
    {
        _status.Text = what;
        _changed();
        if (rebuildProps) BuildProps();
        _timeline.InvalidateVisual();
        ShowFrame();
    }

    void AddStrip(SeqStrip s)
    {
        s.Id = _d.NextId++;
        if (s.Start == 1) s.Start = _frame;
        // first free channel at that time
        while (_d.Clips.Any(c => c.Channel == s.Channel && c.Start <= s.End && s.Start <= c.End)) s.Channel++;
        _d.Clips.Add(s);
        _selected = s.Id;
        _d.FrameEnd = Math.Max(_d.FrameEnd, s.End);
        Edited($"Added {s.Name}", rebuildProps: true);
    }

    async Task AddImage()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Add image", AllowMultiple = true, FileTypeFilter = new[] { new FilePickerFileType("Images") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp" } } },
        });
        foreach (var f in files)
            if (f.TryGetLocalPath() is string p) AddStrip(new SeqStrip { Kind = "image", Name = Path.GetFileNameWithoutExtension(p), Path = p, Channel = 2 });
    }

    async Task AddSequence()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Image sequence folder" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not string dir) return;
        _folders.Remove(dir);
        int n = Folder(dir).Count;
        if (n == 0) { _status.Text = "No images in that folder"; return; }
        AddStrip(new SeqStrip { Kind = "sequence", Name = Path.GetFileName(dir), Path = dir, Length = n, Channel = 2 });
    }

    async Task AddSound()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Add sound", AllowMultiple = true,
            FileTypeFilter = new[] { new FilePickerFileType("Audio") { Patterns = SequencerData.AudioExtensions.Select(e => "*" + e).ToArray() } },
        });
        foreach (var f in files)
        {
            if (f.TryGetLocalPath() is not string p) continue;
            double sec = await ProbeDuration(p);
            int len = sec > 0 ? Math.Max(1, (int)Math.Round(sec * _d.Fps)) : 250;
            AddStrip(new SeqStrip { Kind = "sound", Name = Path.GetFileNameWithoutExtension(p), Path = p, Length = len, Channel = 8 });
        }
    }

    // audio length in seconds through ffprobe (0 when it isn't installed)
    static async Task<double> ProbeDuration(string file)
    {
        try
        {
            var psi = new ProcessStartInfo("ffprobe", $"-v error -show_entries format=duration -of default=nw=1:nk=1 \"{file}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi)!;
            string o = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            return double.TryParse(o.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
        }
        catch { return 0; }
    }

    void SplitSelected()
    {
        if (Selected is not SeqStrip s || _frame <= s.Start || _frame > s.End) { _status.Text = "Put the playhead inside the selected strip to split it"; return; }
        var b = s.Clone();
        b.Id = _d.NextId++;
        int cut = _frame - s.Start;
        b.Start = _frame; b.Length = s.Length - cut; b.Offset = s.Offset + cut; b.FadeIn = 0;
        s.Length = cut; s.FadeOut = 0;
        _d.Clips.Add(b);
        _selected = b.Id;
        Edited("Split strip", rebuildProps: true);
    }

    void DeleteSelected()
    {
        if (Selected is not SeqStrip s) return;
        _d.Clips.Remove(s);
        _selected = -1;
        Edited($"Deleted {s.Name}", rebuildProps: true);
    }

    // ── composition ──
    // Each strip is drawn alone into a transparent layer, then blended onto the result with its blend mode
    // (Alpha Over, Add, Multiply, Screen, ...), bottom channel first, like Blender's VSE.
    Bitmap Compose(int frame, int w, int h)
    {
        var acc = new float[w * h * 3];   // 0..1 RGB, starts black
        var layer = new byte[w * h * 4];
        float scale = h / (float)_d.Height;
        foreach (var s in _d.At(frame))
        {
            using (var rtb = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96)))
            {
                using (var ctx = rtb.CreateDrawingContext()) DrawStrip(ctx, s, frame, w, h, scale);
                var hnd = System.Runtime.InteropServices.GCHandle.Alloc(layer, System.Runtime.InteropServices.GCHandleType.Pinned);
                try { rtb.CopyPixels(new PixelRect(0, 0, w, h), hnd.AddrOfPinnedObject(), layer.Length, w * 4); }
                finally { hnd.Free(); }
            }
            float op = s.AlphaAt(frame);
            string mode = s.Blend;
            for (int i = 0, n = w * h; i < n; i++)
            {
                int a8 = layer[i * 4 + 3];
                if (a8 == 0) continue;
                float a = a8 / 255f, inv = 1f / a, k = a * op;
                for (int c = 0; c < 3; c++)
                {
                    float sc = Math.Min(layer[i * 4 + 2 - c] / 255f * inv, 1);   // BGRA premultiplied -> straight RGB
                    float bc = acc[i * 3 + c];
                    acc[i * 3 + c] = bc + (SeqStrip.BlendChannel(mode, bc, sc) - bc) * k;
                }
            }
        }
        var wb = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Opaque);
        using (var fb = wb.Lock())
        {
            var row = new byte[w * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    row[x * 4] = (byte)(Math.Clamp(acc[i * 3 + 2], 0, 1) * 255 + 0.5f);
                    row[x * 4 + 1] = (byte)(Math.Clamp(acc[i * 3 + 1], 0, 1) * 255 + 0.5f);
                    row[x * 4 + 2] = (byte)(Math.Clamp(acc[i * 3], 0, 1) * 255 + 0.5f);
                    row[x * 4 + 3] = 255;
                }
                System.Runtime.InteropServices.Marshal.Copy(row, 0, fb.Address + y * fb.RowBytes, w * 4);
            }
        }
        return wb;
    }

    void DrawStrip(DrawingContext ctx, SeqStrip s, int frame, int w, int h, float scale)
    {
        switch (s.Kind)
        {
            case "color":
                ctx.FillRectangle(new SolidColorBrush(Color.FromRgb((byte)(s.Color[0] * 255), (byte)(s.Color[1] * 255), (byte)(s.Color[2] * 255))), new Rect(0, 0, w, h));
                break;
            case "text":
            {
                var ft = new FormattedText(s.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold),
                                           Math.Max(4, s.FontSize * scale), new SolidColorBrush(Color.FromRgb((byte)(s.TextColor[0] * 255), (byte)(s.TextColor[1] * 255), (byte)(s.TextColor[2] * 255))));
                var at = new Point(s.TextX * w - ft.Width / 2, s.TextY * h - ft.Height / 2);
                if (s.TextShadow)
                {
                    var sh = new FormattedText(s.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold),
                                               Math.Max(4, s.FontSize * scale), new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)));
                    ctx.DrawText(sh, at + new Point(3 * scale + 1, 3 * scale + 1));
                }
                ctx.DrawText(ft, at);
                break;
            }
            default:
            {
                if (s.FileAt(frame, Folder) is not string file || LoadBitmap(file) is not Bitmap bmp) break;
                double iw = bmp.PixelSize.Width, ih = bmp.PixelSize.Height;
                Rect dst;
                if (s.Fit == "Stretch") dst = new Rect(0, 0, w, h);
                else
                {
                    double k = s.Fit == "Fill" ? Math.Max(w / iw, h / ih) : Math.Min(w / iw, h / ih);
                    dst = new Rect((w - iw * k) / 2, (h - ih * k) / 2, iw * k, ih * k);
                }
                ctx.DrawImage(bmp, new Rect(0, 0, iw, ih), dst);
                break;
            }
        }
    }

    void ShowFrame()
    {
        int h = 360, w = Math.Max(16, (int)Math.Round(h * _d.Width / (double)Math.Max(1, _d.Height)));
        var old = _preview.Source as IDisposable;
        _preview.Source = Compose(_frame, w, h);
        old?.Dispose();
        _timeline.InvalidateVisual();
    }

    public void SetFrame(int f)
    {
        _frame = Math.Clamp(f, Math.Min(_d.FrameStart, 1), Math.Max(_d.FrameEnd, _d.FrameStart));
        ShowFrame();
        _status.Text = $"Frame {_frame}  ({TimeSpan.FromSeconds((_frame - _d.FrameStart) / Math.Max(_d.Fps, 1)):mm\\:ss\\.ff})";
    }

    void TogglePlay()
    {
        if (_play != null) { _play.Stop(); _play = null; return; }
        _playStart = _frame >= _d.FrameEnd ? _d.FrameStart : _frame;
        _clock.Restart();
        _play = new DispatcherTimer(TimeSpan.FromMilliseconds(1000 / Math.Max(_d.Fps, 1)), DispatcherPriority.Render, (_, _) =>
        {
            int f = _playStart + (int)(_clock.Elapsed.TotalSeconds * _d.Fps);
            if (f > _d.FrameEnd) { _playStart = _d.FrameStart; _clock.Restart(); f = _d.FrameStart; }
            if (f != _frame) SetFrame(f);
        });
        _play.Start();
    }

    async Task RenderOut()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folder for the rendered frames" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not string dir) return;
        _play?.Stop(); _play = null;
        int total = _d.FrameEnd - _d.FrameStart + 1;
        for (int f = _d.FrameStart; f <= _d.FrameEnd; f++)
        {
            using (var rtb = Compose(f, _d.Width, _d.Height)) rtb.Save(Path.Combine(dir, $"seq_{f - _d.FrameStart + 1:D5}.png"));
            if ((f - _d.FrameStart) % 4 == 0) { _status.Text = $"Rendering frame {f - _d.FrameStart + 1} / {total}..."; await Task.Delay(1); }
        }
        _status.Text = $"Wrote {total} frames to {dir}";
        // MP4 through ffmpeg when it's installed
        try
        {
            string mp4 = Path.Combine(dir, "sequence.mp4");
            var inv = CultureInfo.InvariantCulture;
            var args = new System.Text.StringBuilder($"-y -loglevel error -framerate {_d.Fps.ToString(inv)} -i \"{Path.Combine(dir, "seq_%05d.png")}\"");
            var sounds = _d.Clips.Where(c => c.Kind == "sound" && File.Exists(c.Path) && c.End >= _d.FrameStart && c.Start <= _d.FrameEnd).ToList();
            if (sounds.Count > 0)
            {
                // each sound: trim by its offset / length, volume, fades, delay to its start; then mix
                var filter = new System.Text.StringBuilder();
                double fps = Math.Max(_d.Fps, 1);
                for (int i = 0; i < sounds.Count; i++)
                {
                    var c = sounds[i];
                    args.Append($" -i \"{c.Path}\"");
                    int first = Math.Max(c.Start, _d.FrameStart);
                    double from = (c.Offset + first - c.Start) / fps;
                    double dur = (Math.Min(c.End, _d.FrameEnd) - first + 1) / fps;
                    long delayMs = (long)Math.Round((first - _d.FrameStart) / fps * 1000);
                    filter.Append($"[{i + 1}:a]atrim=start={from.ToString(inv)}:duration={dur.ToString(inv)},asetpts=PTS-STARTPTS,volume={c.Volume.ToString(inv)}");
                    if (c.FadeIn > 0) filter.Append($",afade=t=in:st=0:d={(c.FadeIn / fps).ToString(inv)}");
                    if (c.FadeOut > 0) filter.Append($",afade=t=out:st={Math.Max(0, dur - c.FadeOut / fps).ToString(inv)}:d={(c.FadeOut / fps).ToString(inv)}");
                    filter.Append($",adelay={delayMs}|{delayMs}[a{i}];");
                }
                for (int i = 0; i < sounds.Count; i++) filter.Append($"[a{i}]");
                filter.Append($"amix=inputs={sounds.Count}:normalize=0[aout]");
                args.Append($" -filter_complex \"{filter}\" -map 0:v -map \"[aout]\" -c:a aac -b:a 192k");
            }
            args.Append($" -c:v libx264 -pix_fmt yuv420p -crf 18 \"{mp4}\"");
            var psi = new ProcessStartInfo("ffmpeg", args.ToString())
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            string err = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            _status.Text = p.ExitCode == 0 ? $"Wrote {total} frames and sequence.mp4 to {dir}" : $"Frames written; ffmpeg failed: {err.Trim()}";
        }
        catch (System.ComponentModel.Win32Exception) { _status.Text += "  (install ffmpeg for an MP4 as well)"; }
    }

    void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox) return;
        switch (e.Key)
        {
            case Key.Space: TogglePlay(); break;
            case Key.K: SplitSelected(); break;
            case Key.X or Key.Delete: DeleteSelected(); break;
            case Key.Left: SetFrame(_frame - 1); break;
            case Key.Right: SetFrame(_frame + 1); break;
            case Key.Home: SetFrame(_d.FrameStart); break;
            case Key.End: SetFrame(_d.FrameEnd); break;
            default: return;
        }
        e.Handled = true;
    }

    // ── properties ──
    Control NumRow(string label, double value, double min, double max, double inc, Action<double> set)
    {
        var n = new NumericUpDown { Value = (decimal)value, Minimum = (decimal)min, Maximum = (decimal)max, Increment = (decimal)inc, FontSize = 11, Width = 120, FormatString = inc < 1 ? "0.00" : "0" };
        n.ValueChanged += (_, e) => { if (!_buildingProps && e.NewValue is decimal v) set((double)v); };
        var d = new DockPanel();
        var l = new TextBlock { Text = label, Foreground = new SolidColorBrush(Color.Parse("#D0D0DA")), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(n, Dock.Right);
        d.Children.Add(n); d.Children.Add(l);
        return d;
    }

    static TextBlock Head(string t) => new() { Text = t, Foreground = new SolidColorBrush(Color.Parse("#FFC94A")), FontSize = 10, FontWeight = FontWeight.Black, Margin = new Thickness(0, 8, 0, 2) };

    void BuildProps()
    {
        _buildingProps = true;
        try
        {
            _props.Children.Clear();
            _props.Children.Add(Head("OUTPUT"));
            _props.Children.Add(NumRow("Width", _d.Width, 16, 8192, 16, v => { _d.Width = (int)v; Edited("Output size"); }));
            _props.Children.Add(NumRow("Height", _d.Height, 16, 8192, 16, v => { _d.Height = (int)v; Edited("Output size"); }));
            _props.Children.Add(NumRow("Frame Rate", _d.Fps, 1, 120, 1, v => { _d.Fps = (float)v; Edited("Frame rate"); }));
            _props.Children.Add(NumRow("Start", _d.FrameStart, 0, 100000, 1, v => { _d.FrameStart = (int)v; Edited("Range"); }));
            _props.Children.Add(NumRow("End", _d.FrameEnd, 1, 100000, 1, v => { _d.FrameEnd = Math.Max((int)v, _d.FrameStart); Edited("Range"); }));

            if (Selected is not SeqStrip s)
            {
                _props.Children.Add(new TextBlock { Text = "Select a strip to edit it.", Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 11, Margin = new Thickness(0, 10, 0, 0) });
                return;
            }
            _props.Children.Add(Head("STRIP - " + s.Kind.ToUpperInvariant()));
            var name = new TextBox { Text = s.Name, FontSize = 11 };
            name.LostFocus += (_, _) => { s.Name = name.Text ?? s.Name; Edited("Rename strip"); };
            _props.Children.Add(name);
            _props.Children.Add(NumRow("Channel", s.Channel, 1, 16, 1, v => { s.Channel = (int)v; Edited("Channel"); }));
            _props.Children.Add(NumRow("Start", s.Start, -10000, 100000, 1, v => { s.Start = (int)v; Edited("Move strip"); }));
            _props.Children.Add(NumRow("Length", s.Length, 1, 100000, 1, v => { s.Length = (int)v; Edited("Strip length"); }));
            if (s.Kind == "sound")
                _props.Children.Add(NumRow("Volume", s.Volume, 0, 4, 0.05, v => { s.Volume = (float)v; Edited("Volume"); }));
            else
            {
                _props.Children.Add(NumRow("Opacity", s.Opacity, 0, 1, 0.05, v => { s.Opacity = (float)v; Edited("Opacity"); }));
                var blend = new ComboBox { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (var m in SeqStrip.BlendModes) blend.Items.Add(m);
                blend.SelectedItem = s.Blend;
                blend.SelectionChanged += (_, _) => { if (!_buildingProps && blend.SelectedItem is string m) { s.Blend = m; Edited("Blend mode"); } };
                _props.Children.Add(blend);
            }
            _props.Children.Add(NumRow("Fade In", s.FadeIn, 0, 1000, 1, v => { s.FadeIn = (int)v; Edited("Fade in"); }));
            _props.Children.Add(NumRow("Fade Out", s.FadeOut, 0, 1000, 1, v => { s.FadeOut = (int)v; Edited("Fade out"); }));
            if (s.Kind is "sound")
            {
                _props.Children.Add(NumRow("Offset", s.Offset, 0, 1000000, 1, v => { s.Offset = (int)v; Edited("Offset"); }));
                _props.Children.Add(new TextBlock { Text = s.Path, Foreground = new SolidColorBrush(Color.Parse("#777788")), FontSize = 9.5, TextWrapping = TextWrapping.Wrap });
            }
            if (s.Kind is "image" or "sequence")
            {
                var fit = new ComboBox { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (var f in new[] { "Fit", "Fill", "Stretch" }) fit.Items.Add(f);
                fit.SelectedItem = s.Fit;
                fit.SelectionChanged += (_, _) => { if (!_buildingProps && fit.SelectedItem is string f) { s.Fit = f; Edited("Fit"); } };
                _props.Children.Add(fit);
                if (s.Kind == "sequence") _props.Children.Add(NumRow("Offset", s.Offset, 0, 100000, 1, v => { s.Offset = (int)v; Edited("Offset"); }));
                _props.Children.Add(new TextBlock { Text = s.Path, Foreground = new SolidColorBrush(Color.Parse("#777788")), FontSize = 9.5, TextWrapping = TextWrapping.Wrap });
            }
            if (s.Kind == "color")
                _props.Children.Add(ColorRow("Color", s.Color, "Strip colour"));
            if (s.Kind == "text")
            {
                var text = new TextBox { Text = s.Text, FontSize = 12, AcceptsReturn = true, MinHeight = 50, TextWrapping = TextWrapping.Wrap };
                text.LostFocus += (_, _) => { s.Text = text.Text ?? ""; Edited("Text"); };
                _props.Children.Add(text);
                _props.Children.Add(NumRow("Size", s.FontSize, 4, 400, 2, v => { s.FontSize = (float)v; Edited("Text size"); }));
                _props.Children.Add(NumRow("Position X", s.TextX, 0, 1, 0.01, v => { s.TextX = (float)v; Edited("Text position"); }));
                _props.Children.Add(NumRow("Position Y", s.TextY, 0, 1, 0.01, v => { s.TextY = (float)v; Edited("Text position"); }));
                _props.Children.Add(ColorRow("Color", s.TextColor, "Text colour"));
                var shadow = new CheckBox { Content = "Shadow", IsChecked = s.TextShadow, FontSize = 11, Foreground = Brushes.White };
                shadow.IsCheckedChanged += (_, _) => { if (!_buildingProps) { s.TextShadow = shadow.IsChecked == true; Edited("Text shadow"); } };
                _props.Children.Add(shadow);
            }
        }
        finally { _buildingProps = false; }
    }

    Control ColorRow(string label, float[] col, string undo)
    {
        var tb = new TextBox { Text = "#" + string.Concat(col.Select(v => ((int)Math.Round(Math.Clamp(v, 0, 1) * 255)).ToString("X2"))), FontSize = 11, Width = 120, FontFamily = new FontFamily("Consolas") };
        void Commit()
        {
            var t = (tb.Text ?? "").Trim().TrimStart('#');
            if (t.Length == 6 && uint.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
            { col[0] = (v >> 16 & 255) / 255f; col[1] = (v >> 8 & 255) / 255f; col[2] = (v & 255) / 255f; Edited(undo); }
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) Commit(); };
        var d = new DockPanel();
        var l = new TextBlock { Text = label, Foreground = new SolidColorBrush(Color.Parse("#D0D0DA")), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var well = global::HENGINE.XimeColorPicker.Well(() => col, (r, g, b) =>
        {
            col[0] = r; col[1] = g; col[2] = b;
            tb.Text = "#" + string.Concat(col.Take(3).Select(v => ((int)Math.Round(Math.Clamp(v, 0, 1) * 255)).ToString("X2")));
            Edited(undo);
        }, width: 40, height: 24);
        well.Margin = new Thickness(0, 0, 6, 0);
        DockPanel.SetDock(tb, Dock.Right);
        DockPanel.SetDock(well, Dock.Right);
        d.Children.Add(tb); d.Children.Add(well); d.Children.Add(l);
        return d;
    }

    // ── timeline ──
    sealed class TimelineView : Control
    {
        readonly SequencerWindow _w;
        const double Ruler = 22, RowH = 28;
        double _pxPerFrame = 4, _scroll;
        enum Drag { None, Playhead, Move, TrimL, TrimR }
        Drag _drag;
        Point _start;
        int _origStart, _origLen, _origChan, _origOffset;

        public TimelineView(SequencerWindow w) { _w = w; ClipToBounds = true; Focusable = true; }

        double X(double frame) => (frame - _w._d.FrameStart) * _pxPerFrame + 10 - _scroll;
        int FrameAt(double x) => (int)Math.Round((x - 10 + _scroll) / _pxPerFrame) + _w._d.FrameStart;
        int Channels => Math.Max(6, (_w._d.Clips.Count == 0 ? 0 : _w._d.Clips.Max(c => c.Channel)) + 1);
        double Y(int channel) => Ruler + (Channels - channel) * RowH;

        public override void Render(DrawingContext ctx)
        {
            var d = _w._d;
            ctx.FillRectangle(new SolidColorBrush(Color.Parse("#15151D")), new Rect(Bounds.Size));
            for (int c = 1; c <= Channels; c++)
                ctx.FillRectangle(new SolidColorBrush(Color.Parse(c % 2 == 0 ? "#181822" : "#1B1B26")), new Rect(0, Y(c), Bounds.Width, RowH));
            // range shading
            ctx.FillRectangle(new SolidColorBrush(Color.Parse("#40000000")), new Rect(0, Ruler, Math.Max(0, X(d.FrameStart)), Bounds.Height));
            ctx.FillRectangle(new SolidColorBrush(Color.Parse("#40000000")), new Rect(X(d.FrameEnd + 1), Ruler, Math.Max(0, Bounds.Width - X(d.FrameEnd + 1)), Bounds.Height));
            // ruler
            ctx.FillRectangle(new SolidColorBrush(Color.Parse("#0E0E14")), new Rect(0, 0, Bounds.Width, Ruler));
            int step = _pxPerFrame >= 8 ? 10 : _pxPerFrame >= 3 ? 25 : 50;
            for (int f = (FrameAt(0) / step) * step; X(f) < Bounds.Width; f += step)
            {
                ctx.DrawLine(new Pen(new SolidColorBrush(Color.Parse("#333344")), 1), new Point(X(f), Ruler - 6), new Point(X(f), Bounds.Height));
                ctx.DrawText(new FormattedText(f.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 9.5, new SolidColorBrush(Color.Parse("#888899"))), new Point(X(f) + 2, 3));
            }
            // strips
            foreach (var s in d.Clips)
            {
                var r = new Rect(X(s.Start), Y(s.Channel) + 2, Math.Max(4, s.Length * _pxPerFrame), RowH - 4);
                var col = s.Kind switch { "image" => "#7A5C2E", "sequence" => "#2E5C7A", "text" => "#5C2E7A", "sound" => "#2E7A4A", _ => "#4A4A52" };
                ctx.FillRectangle(new SolidColorBrush(Color.Parse(col)), r, 3);
                if (s.FadeIn > 0) ctx.DrawLine(new Pen(Brushes.White, 1), r.BottomLeft, new Point(r.Left + s.FadeIn * _pxPerFrame, r.Top));
                if (s.FadeOut > 0) ctx.DrawLine(new Pen(Brushes.White, 1), new Point(r.Right - s.FadeOut * _pxPerFrame, r.Top), r.BottomRight);
                if (s.Id == _w._selected) ctx.DrawRectangle(null, new Pen(new SolidColorBrush(Color.Parse("#FFC94A")), 2), r, 3, 3);
                using (ctx.PushClip(r))
                    ctx.DrawText(new FormattedText($"{s.Name}  | {s.Length}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10.5, Brushes.White), new Point(r.Left + 5, r.Top + 5));
            }
            // playhead
            double px = X(_w._frame);
            ctx.DrawLine(new Pen(new SolidColorBrush(Color.Parse("#4A9EFF")), 2), new Point(px, 0), new Point(px, Bounds.Height));
            ctx.FillRectangle(new SolidColorBrush(Color.Parse("#4A9EFF")), new Rect(px - 16, 2, 32, 16), 3);
            ctx.DrawText(new FormattedText(_w._frame.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, Brushes.White), new Point(px - 12, 3));
        }

        SeqStrip? Hit(Point p, out Drag mode)
        {
            mode = Drag.None;
            foreach (var s in _w._d.Clips.OrderByDescending(c => c.Channel))
            {
                var r = new Rect(X(s.Start), Y(s.Channel) + 2, Math.Max(4, s.Length * _pxPerFrame), RowH - 4);
                if (!r.Contains(p)) continue;
                mode = p.X - r.Left < 6 ? Drag.TrimL : r.Right - p.X < 6 ? Drag.TrimR : Drag.Move;
                return s;
            }
            return null;
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            Focus();
            var p = e.GetPosition(this);
            _start = p;
            if (p.Y < Ruler) { _drag = Drag.Playhead; _w.SetFrame(FrameAt(p.X)); }
            else if (Hit(p, out var mode) is SeqStrip s)
            {
                _w._selected = s.Id; _drag = mode;
                _origStart = s.Start; _origLen = s.Length; _origChan = s.Channel; _origOffset = s.Offset;
                _w.BuildProps();
            }
            else { _w._selected = -1; _w.BuildProps(); _drag = Drag.Playhead; _w.SetFrame(FrameAt(p.X)); }
            e.Pointer.Capture(this);
            InvalidateVisual();
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_drag == Drag.None) return;
            var p = e.GetPosition(this);
            int df = (int)Math.Round((p.X - _start.X) / _pxPerFrame);
            if (_drag == Drag.Playhead) { _w.SetFrame(FrameAt(p.X)); return; }
            if (_w.Selected is not SeqStrip s) return;
            switch (_drag)
            {
                case Drag.Move:
                    s.Start = _origStart + df;
                    s.Channel = Math.Max(1, _origChan + (int)Math.Round((_start.Y - p.Y) / RowH));
                    break;
                case Drag.TrimL:
                {
                    int d2 = Math.Min(df, _origLen - 1);
                    s.Start = _origStart + d2; s.Length = _origLen - d2;
                    if (s.Kind is "sequence" or "sound") s.Offset = Math.Max(0, _origOffset + d2);
                    break;
                }
                case Drag.TrimR: s.Length = Math.Max(1, _origLen + df); break;
            }
            InvalidateVisual();
            _w.ShowFrame();
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_drag is Drag.Move or Drag.TrimL or Drag.TrimR) _w.Edited("Edit strip", rebuildProps: true);
            _drag = Drag.None;
            e.Pointer.Capture(null);
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) _pxPerFrame = Math.Clamp(_pxPerFrame * (e.Delta.Y > 0 ? 1.2 : 1 / 1.2), 0.3, 40);
            else _scroll = Math.Max(0, _scroll - e.Delta.Y * 60);
            InvalidateVisual();
            e.Handled = true;
        }
    }
}
