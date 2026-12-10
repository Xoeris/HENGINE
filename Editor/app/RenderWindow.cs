using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HENGINE.Engine.App.Ui.Bridge;
using HENGINE.Core;

namespace HENGINE;

// Render Image (F12): runs the engine's path tracer at a chosen resolution / sample count and shows the
// result, which can be saved as PNG. Progress arrives as "render_progress", the image as "render_done".
public sealed class RenderWindow : XoerisWindow
{
    readonly Action<int, int, int, int> _start;
    readonly Action _cancel;
    readonly Func<int, int, int, int, string, Action<string>, System.Threading.Tasks.Task>? _renderAnim;
    readonly Action? _cancelAnim;
    bool _animRunning;
    readonly ComboBox _res, _samples, _bounces;
    readonly Button _render, _stop, _save;
    readonly ProgressBar _progress;
    readonly TextBlock _status;
    readonly Image _image;
    WriteableBitmap? _bitmap;
    bool _running;
    // compositor (Bridge/Compositor.cs): the raw render is kept, the shown / saved image is composited
    readonly CompositorSettings? _comp;
    readonly Action? _compChanged;
    readonly StackPanel _compPanel = new() { Spacing = 6 };
    byte[]? _raw;
    int _rawW, _rawH;
    DispatcherTimer? _compTimer;
    bool _buildingComp;
    readonly ComboBox _timeLimit;
    float[]? _linear;   // scene-referred copy of the last F12 image, for OpenEXR
    static readonly double[] TimeLimits = { 0, 10, 30, 60, 120, 300, 600 };

    public RenderWindow(Action<int, int, int, int> start, Action cancel, double viewportAspect,
                        Func<int, int, int, int, string, Action<string>, System.Threading.Tasks.Task>? renderAnimation = null, Action? cancelAnimation = null, (int w, int h)? camera = null,
                        CompositorSettings? compositor = null, Action? compositorChanged = null)
    {
        _start = start; _cancel = cancel; _renderAnim = renderAnimation; _cancelAnim = cancelAnimation;
        _comp = compositor; _compChanged = compositorChanged;
        Title = "Render - " + (EngineSettings.GetString(EngineSettings.RenderEngine, "aetheris") == "volcane" ? "Volcane" : "Aetheris");
        Width = 1000; Height = 720;
        Background = new SolidColorBrush(Color.Parse("#0E0E14"));

        _res = new ComboBox { FontSize = 11, Width = 170 };
        int vw = 1280, vh = Math.Max(16, (int)Math.Round(1280 / Math.Max(viewportAspect, 0.1)));
        // F12 renders through the scene camera, so its output resolution comes first
        string first = camera is (int cw, int ch) ? $"{cw} x {ch} (camera)" : $"{vw} x {vh} (viewport)";
        foreach (var r in new[] { first, "1920 x 1080", "1280 x 720", "1024 x 1024", "800 x 600", "640 x 360" }) _res.Items.Add(r);
        _res.SelectedIndex = 0;
        _samples = new ComboBox { FontSize = 11, Width = 90 };
        foreach (var s in new[] { "16", "32", "64", "128", "256", "512", "1024" }) _samples.Items.Add(s);
        _samples.SelectedIndex = 3;
        _bounces = new ComboBox { FontSize = 11, Width = 70 };
        foreach (var b in new[] { "2", "4", "6", "8", "12" }) _bounces.Items.Add(b);
        _bounces.SelectedIndex = 2;
        // F12 stops at whichever comes first: the sample count or this time limit (Blender's "Time Limit")
        _timeLimit = new ComboBox { FontSize = 11, Width = 80 };
        foreach (var t in new[] { "Off", "10 s", "30 s", "1 min", "2 min", "5 min", "10 min" }) _timeLimit.Items.Add(t);
        double savedLimit = EngineSettings.GetDouble(EngineSettings.RenderTimeLimit, 0);
        _timeLimit.SelectedIndex = Math.Max(0, Array.IndexOf(TimeLimits, savedLimit));
        _timeLimit.SelectionChanged += (_, _) => EngineSettings.Set(EngineSettings.RenderTimeLimit, TimeLimits[Math.Max(0, _timeLimit.SelectedIndex)]);

        _render = new Button { Content = "Render", FontSize = 11, Padding = new Thickness(12, 3) };
        _stop = new Button { Content = "Stop", FontSize = 11, Padding = new Thickness(10, 3), IsEnabled = false };
        _save = new Button { Content = "Save Image...", FontSize = 11, Padding = new Thickness(10, 3), IsEnabled = false };
        _render.Click += (_, _) => StartRender();
        _stop.Click += (_, _) => { if (_animRunning) _cancelAnim?.Invoke(); _cancel(); };
        var animBtn = new Button { Content = "Render Animation...", FontSize = 11, Padding = new Thickness(10, 3), IsEnabled = _renderAnim != null };
        ToolTip.SetTip(animBtn, "Every frame of the timeline's range, saved as frame_0001.png ... in a folder you pick");
        animBtn.Click += async (_, _) => await StartAnimation();
        _save.Click += async (_, _) => await Save();

        TextBlock L(string t) => new() { Text = t, Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 4, 0) };
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8), Spacing = 4 };
        bar.Children.Add(L("Resolution")); bar.Children.Add(_res);
        bar.Children.Add(L("Samples")); bar.Children.Add(_samples);
        bar.Children.Add(L("Bounces")); bar.Children.Add(_bounces);
        bar.Children.Add(L("Time limit")); bar.Children.Add(_timeLimit);
        bar.Children.Add(new Border { Width = 12 });
        bar.Children.Add(_render); bar.Children.Add(animBtn); bar.Children.Add(_stop); bar.Children.Add(_save);

        _progress = new ProgressBar { Height = 4, Minimum = 0, Maximum = 1, Margin = new Thickness(8, 0) };
        _status = new TextBlock { Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 11, Margin = new Thickness(8, 4) };
        _image = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapInterpolationMode(_image, Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality);

        var top = new StackPanel { Children = { bar, _progress, _status } };
        var root = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        if (_comp != null)
        {
            var side = new ScrollViewer { Width = 290, Content = new Border { Padding = new Thickness(8), Child = _compPanel } };
            DockPanel.SetDock(side, Dock.Right);
            root.Children.Add(side);
            BuildCompositorUi();
        }
        root.Children.Add(new Border { Background = new SolidColorBrush(Color.Parse("#08080C")), Margin = new Thickness(8), Child = _image });
        Content = root;
        _status.Text = "Aetheris: sun + physical sky lighting, GGX materials, soft shadows. Press Render (F12 in the editor).";
        ApplyChrome();
    }

    (int w, int h) Resolution()
    {
        var parts = (_res.SelectedItem as string ?? "1280 x 720").Split(' ');
        return (int.Parse(parts[0]), int.Parse(parts[2]));
    }

    public void StartRender()
    {
        var (w, h) = Resolution();
        int samples = int.Parse(_samples.SelectedItem as string ?? "128");
        int bounces = int.Parse(_bounces.SelectedItem as string ?? "6");
        _running = true;
        _render.IsEnabled = false; _stop.IsEnabled = true;
        _progress.Value = 0;
        _status.Text = $"Rendering {w} x {h}, {samples} samples...";
        _start(w, h, samples, bounces);
    }

    public async System.Threading.Tasks.Task StartAnimation()
    {
        if (_renderAnim == null || _animRunning) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folder for the animation frames" });
        var folder = folders.FirstOrDefault()?.TryGetLocalPath();
        if (folder == null) return;
        var (w, h) = Resolution();
        int samples = int.Parse(_samples.SelectedItem as string ?? "128");
        int bounces = int.Parse(_bounces.SelectedItem as string ?? "6");
        _animRunning = true; _running = true;
        _render.IsEnabled = false; _stop.IsEnabled = true;
        try { await _renderAnim(w, h, samples, bounces, folder, s => _status.Text = s); }
        finally { _animRunning = false; _running = false; _render.IsEnabled = true; _stop.IsEnabled = false; }
    }

    public void OnProgress(int samples, int total, double seconds)
    {
        if (!_running) return;
        _progress.Value = total > 0 ? Math.Clamp(samples / (double)total, 0, 1) : 0;
        double eta = samples > 0 ? seconds / samples * (total - samples) : 0;
        _status.Text = $"Sample {samples} / {total}   {seconds:F1} s" + (samples > 0 && samples < total ? $"   (~{eta:F0} s left)" : "");
    }

    public void OnDone(bool ok, string? path, int w, int h, int samples, double seconds, string? error, string? linearPath = null)
    {
        _linear = null;
        if (ok && !string.IsNullOrEmpty(linearPath) && File.Exists(linearPath))
        {
            try
            {
                var lb = File.ReadAllBytes(linearPath);
                if (lb.Length >= 8 + (long)w * h * 12)
                {
                    _linear = new float[w * h * 3];
                    Buffer.BlockCopy(lb, 8, _linear, 0, _linear.Length * 4);
                }
            }
            catch { _linear = null; }
            try { File.Delete(linearPath); } catch { }
        }
        _running = false;
        _render.IsEnabled = true; _stop.IsEnabled = false;
        if (!ok || path == null) { _status.Text = "Render stopped: " + (error ?? "no image"); return; }
        try
        {
            var raw = File.ReadAllBytes(path);
            _raw = raw.AsSpan(8, w * h * 4).ToArray();
            _rawW = w; _rawH = h;
            ShowImage(_comp != null ? Compositor.Apply(_raw, w, h, _comp) : _raw, w, h);
            _save.IsEnabled = true;
            _progress.Value = 1;
            _status.Text = $"Done: {w} x {h}, {samples} samples in {seconds:F1} s";
            try { File.Delete(path); } catch { }
        }
        catch (Exception ex) { _status.Text = "Could not read the render: " + ex.Message; }
    }

    void ShowImage(byte[] rgba, int w, int h)
    {
        var bmp = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Opaque);
        using (var fb = bmp.Lock())
            for (int y = 0; y < h; y++)
                Marshal.Copy(rgba, y * w * 4, fb.Address + y * fb.RowBytes, w * 4);
        var old = _bitmap;
        _bitmap = bmp;
        _image.Source = bmp;
        old?.Dispose();
    }

    // re-composite the last render after a compositor change (debounced, off the UI thread)
    void Recomposite()
    {
        _compChanged?.Invoke();
        if (_raw == null || _comp == null) return;
        _compTimer?.Stop();
        _compTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background, async (_, _) =>
        {
            _compTimer?.Stop();
            var raw = _raw; int w = _rawW, h = _rawH; var settings = _comp.Clone();
            var t0 = DateTime.Now;
            var img = await System.Threading.Tasks.Task.Run(() => Compositor.Apply(raw, w, h, settings));
            if (raw != _raw) return;
            ShowImage(img, w, h);
            _status.Text = $"Composited in {(DateTime.Now - t0).TotalMilliseconds:0} ms";
        });
        _compTimer.Start();
    }

    GeometryNodesWindow? _nodesWindow;

    void BuildCompositorUi()
    {
        if (_comp == null) return;
        _buildingComp = true;
        try
        {
            _compPanel.Children.Clear();
            _compPanel.Children.Add(new TextBlock { Text = "COMPOSITOR", Foreground = new SolidColorBrush(Color.Parse("#FFC94A")), FontSize = 10, FontWeight = FontWeight.Black });
            var use = new CheckBox { Content = "Use Compositing", IsChecked = _comp.Enabled, FontSize = 11, Foreground = Brushes.White };
            use.IsCheckedChanged += (_, _) => { if (_buildingComp) return; _comp.Enabled = use.IsChecked == true; Recomposite(); };
            _compPanel.Children.Add(use);
            var nodes = new CheckBox { Content = "Use Nodes", IsChecked = _comp.UseNodes, FontSize = 11, Foreground = Brushes.White };
            ToolTip.SetTip(nodes, "Composite with a node tree (Render Layers -> ... -> Composite) instead of the effect list");
            nodes.IsCheckedChanged += (_, _) =>
            {
                if (_buildingComp) return;
                _comp.UseNodes = nodes.IsChecked == true;
                _comp.Graph ??= CompNodeLibrary.CreateDefault().ToJson();
                BuildCompositorUi(); Recomposite();
            };
            _compPanel.Children.Add(nodes);
            if (_comp.UseNodes)
            {
                var edit = new Button { Content = "Edit Node Tree...", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch };
                edit.Click += (_, _) =>
                {
                    if (_nodesWindow != null) { _nodesWindow.Activate(); return; }
                    var g = CompNodeLibrary.Load(_comp.Graph);
                    _nodesWindow = new GeometryNodesWindow(g, CompNodeLibrary.All, "Compositor Nodes", json => { _comp.Graph = json; Recomposite(); });
                    _nodesWindow.Closed += (_, _) => _nodesWindow = null;
                    _nodesWindow.Show(this);
                };
                _compPanel.Children.Add(edit);
                _compPanel.Children.Add(new TextBlock { Text = "The node tree applies to this render and to every frame of Render Animation. Add nodes with Shift+A or right click.", Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 10, TextWrapping = TextWrapping.Wrap });
                return;
            }
            var add = new ComboBox { PlaceholderText = "Add effect...", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var d in CompDefs.All) add.Items.Add(d.Title);
            add.SelectionChanged += (_, _) =>
            {
                if (_buildingComp || add.SelectedIndex < 0) return;
                _comp.Effects.Add(new CompEffect { Type = CompDefs.All[add.SelectedIndex].Type });
                BuildCompositorUi(); Recomposite();
            };
            _compPanel.Children.Add(add);
            if (_comp.Effects.Count == 0)
                _compPanel.Children.Add(new TextBlock { Text = "Effects apply to the render and to every frame of Render Animation, top to bottom.", Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 10, TextWrapping = TextWrapping.Wrap });
            for (int i = 0; i < _comp.Effects.Count; i++) _compPanel.Children.Add(EffectCard(i));
        }
        finally { _buildingComp = false; }
    }

    Control EffectCard(int index)
    {
        var e = _comp!.Effects[index];
        var def = CompDefs.Find(e.Type);
        var body = new StackPanel { Spacing = 3 };
        var head = new DockPanel();
        var on = new CheckBox { IsChecked = e.Enabled, Content = def?.Title ?? e.Type, FontSize = 11, FontWeight = FontWeight.Bold, Foreground = Brushes.White };
        on.IsCheckedChanged += (_, _) => { if (_buildingComp) return; e.Enabled = on.IsChecked == true; Recomposite(); };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        Button B(string t, Action a) { var b = new Button { Content = Glyph.Content(t, 9.5), FontSize = 9.5, Padding = new Thickness(5, 0), MinHeight = 0 }; b.Click += (_, _) => { a(); BuildCompositorUi(); Recomposite(); }; return b; }
        if (index > 0) btns.Children.Add(B("▲", () => { _comp.Effects.RemoveAt(index); _comp.Effects.Insert(index - 1, e); }));
        if (index < _comp.Effects.Count - 1) btns.Children.Add(B("▼", () => { _comp.Effects.RemoveAt(index); _comp.Effects.Insert(index + 1, e); }));
        btns.Children.Add(B("✕", () => _comp.Effects.RemoveAt(index)));
        DockPanel.SetDock(btns, Dock.Right);
        head.Children.Add(btns); head.Children.Add(on);
        body.Children.Add(head);
        foreach (var p in def?.Params ?? Array.Empty<CompParam>())
        {
            var label = new TextBlock { Text = p.Label, Foreground = new SolidColorBrush(Color.Parse("#B8B8C8")), FontSize = 10.5, Width = 84, VerticalAlignment = VerticalAlignment.Center };
            var row = new DockPanel();
            DockPanel.SetDock(label, Dock.Left);
            row.Children.Add(label);
            if (p.Options != null)
            {
                var cb = new ComboBox { FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (var o in p.Options) cb.Items.Add(o);
                cb.SelectedIndex = (int)MathF.Round(e.Get(p.Key));
                cb.SelectionChanged += (_, _) => { if (_buildingComp || cb.SelectedIndex < 0) return; e.P[p.Key] = cb.SelectedIndex; Recomposite(); };
                row.Children.Add(cb);
            }
            else
            {
                var val = new TextBlock { Text = e.Get(p.Key).ToString("0.###"), Width = 40, FontSize = 10.5, Foreground = new SolidColorBrush(Color.Parse("#FFC94A")), VerticalAlignment = VerticalAlignment.Center };
                var sl = new Slider { Minimum = p.Min, Maximum = p.Max, Value = e.Get(p.Key), VerticalAlignment = VerticalAlignment.Center };
                sl.ValueChanged += (_, ev) => { if (_buildingComp) return; e.P[p.Key] = (float)ev.NewValue; val.Text = ev.NewValue.ToString("0.###"); Recomposite(); };
                DockPanel.SetDock(val, Dock.Right);
                row.Children.Add(val); row.Children.Add(sl);
            }
            body.Children.Add(row);
        }
        return new Border { Background = new SolidColorBrush(Color.Parse("#16161E")), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 6), Child = body };
    }

    async System.Threading.Tasks.Task Save()
    {
        if (_bitmap == null) return;
        var types = new System.Collections.Generic.List<FilePickerFileType> { new("PNG image") { Patterns = new[] { "*.png" } } };
        if (_linear != null) types.Add(new FilePickerFileType("OpenEXR (linear, before tonemapping)") { Patterns = new[] { "*.exr" } });
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save render", SuggestedFileName = "render.png", DefaultExtension = "png", FileTypeChoices = types,
        });
        var path = file?.TryGetLocalPath();
        if (path == null) return;
        try
        {
            if (path.EndsWith(".exr", StringComparison.OrdinalIgnoreCase) && _linear != null) ExrWriter.WriteRgb(path, _linear, _rawW, _rawH);
            else _bitmap.Save(path);
            _status.Text = "Saved " + path;
        }
        catch (Exception ex) { _status.Text = "Could not save: " + ex.Message; }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_running) _cancel();
        base.OnClosed(e);
    }
}
