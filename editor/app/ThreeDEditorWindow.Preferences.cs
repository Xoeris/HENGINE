using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using HENGINE.Core;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Preferences (Edit > Preferences, Ctrl+,): HIDE's full-window Settings shell (IDEWindow.Settings.cs).
// Opening it folds the side bars and panels to nothing while the editor fades, the shell scales up and slides in
// over the space they leave, and the title bar sheds its menus for a centred "Preferences". Esc or "Back to Editor"
// plays it in reverse. The 3D view and the script editor are native windows that can't fade, so they hide for the duration.
public partial class ThreeDEditorWindow
{
    private PreferencesView? _prefsView;
    private bool _prefsClosing;
    private double[]? _prefsSnap;
    private double _prefsMinRight;
    private double _prefsMinLeft;
    private int _prefsToken;
    private const int ShellMs = 260;

    private bool IsPrefsOpen => PrefsShellHost.IsVisible && !_prefsClosing;

    // MainLayout columns (EffectCraft layout): tools | left panel | splitter | viewport | splitter | Inspector | activity bar
    private const int LeftPanelCol = 1;
    private const int InspectorCol = 5;

    // columns of MainLayout that fold away: everything except the viewport (3), which keeps its star width
    private ColumnDefinition[] PrefsCols => new[] { 0, 1, 2, 4, 5, 6 }.Select(i => MainLayout.ColumnDefinitions[i]).ToArray();

    private void InitPreferences()
    {
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.OemComma, KeyModifiers.Control), Command = new PrefsCommand(() => { if (IsPrefsOpen) ClosePreferences(); else OpenPreferences(); }) });
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && IsPrefsOpen) { ClosePreferences(); e.Handled = true; }
        }, RoutingStrategies.Tunnel);

        // settings the editor applies live
        EngineSettings.Changed += key =>
        {
            if (key is null || key == EngineSettings.AetherisViewportScale) Dispatcher.UIThread.Post(SendRenderScale);
            if (key is null || key == EngineSettings.AetherisBackend) Dispatcher.UIThread.Post(SendRenderDevice);
            if (key is null || key == EngineSettings.RenderEngine) Dispatcher.UIThread.Post(SendRenderEngine);
            if (key is null || key.StartsWith("viewport.snap", StringComparison.Ordinal)) Dispatcher.UIThread.Post(SendSnap);
            if (key is null || key.StartsWith("world.hdri", StringComparison.Ordinal)) Dispatcher.UIThread.Post(SendHdri);
            if (key is null || key == EngineSettings.EmulateNumpad) Dispatcher.UIThread.Post(SendInputSettings);
            if (key is null || key == EngineSettings.OrbitAroundSelection) Dispatcher.UIThread.Post(SendOrbitSetting);
            if (key is null || key == EngineSettings.VolcaneLodBias || key == EngineSettings.VolcaneDebugLod) Dispatcher.UIThread.Post(SendVolcaneLod);
        };
    }

    private void SendOrbitSetting()
    {
        if (!_isEngineLinked) return;
        bool on = EngineSettings.GetBool(EngineSettings.OrbitAroundSelection, true);
        _controller.SendMessage("{\"type\": \"ipc_orbit_around_selection\", \"enabled\": " + (on ? "true" : "false") + "}");
    }

    private void SendRenderScale()
    {
        if (!_isEngineLinked) return;
        float s = (float)(_projectSettings.RenderScale ?? EngineSettings.GetDouble(EngineSettings.AetherisViewportScale, 0.75));
        _controller.SendMessage("{\"type\": \"ipc_set_render_scale\", \"scale\": " + s.ToString(CultureInfo.InvariantCulture) + "}");
    }

    // Aetheris / Volcane device: GPU Compute renders on the GPU (OpenGL compute), anything else on the CPU.
    private void SendRenderDevice()
    {
        if (!_isEngineLinked) return;
        bool gpu = RenderDevices.Backend == "gpu";
        _controller.SendMessage("{\"type\": \"ipc_set_render_device\", \"gpu\": " + (gpu ? "true" : "false") + "}");
    }

    private void SendRenderEngine()
    {
        if (!_isEngineLinked) return;
        string engine = _projectSettings.RenderEngine is "aetheris" or "volcane" ? _projectSettings.RenderEngine
                                                                                : EngineSettings.GetString(EngineSettings.RenderEngine, "aetheris");
        _controller.SendMessage("{\"type\": \"ipc_set_render_engine\", \"engine\": \"" + engine + "\"}");
        SendVolcaneLod();
        SendSnap();
        SendHdri();
        SendFog();
        SendInputSettings();
    }

    private void SendFog()
    {
        if (!_isEngineLinked) return;
        _controller.SendMessage(System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "ipc_set_fog", density = _projectSettings.FogDensity, color = _projectSettings.FogColor,
        }));
    }

    private void SendHdri()
    {
        if (!_isEngineLinked) return;
        var ps = _projectSettings;
        bool own = ps.Hdri.Length > 0;   // the project picks its own world ("sky" = physical sky)
        string path = own ? (ps.Hdri == "sky" ? "" : ps.Hdri) : EngineSettings.GetString(EngineSettings.WorldHdri, "");
        if (path.Length > 0 && !System.IO.File.Exists(path)) path = "";
        _controller.SendMessage(System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "ipc_set_hdri", path,
            strength = own ? ps.HdriStrength : EngineSettings.GetDouble(EngineSettings.WorldHdriStrength, 1.0),
            rotation = own ? ps.HdriRotation : EngineSettings.GetDouble(EngineSettings.WorldHdriRotation, 0.0),
        }));
    }

    private void MenuViewportSettings_Click(object? sender, RoutedEventArgs e) => OpenPreferences("Viewport");

    private void MenuShowGrid_Click(object? sender, RoutedEventArgs e)
    {
        bool on = MenuShowGrid.IsChecked;
        if (_isEngineLinked) _controller.SendMessage("{\"type\": \"ipc_set_grid\", \"enabled\": " + (on ? "true" : "false") + "}");
        MarkChanged("Show Grid");
    }

    private void SendSnap()
    {
        if (!_isEngineLinked) return;
        string F(string k, double d) => EngineSettings.GetDouble(k, d).ToString(CultureInfo.InvariantCulture);
        _controller.SendMessage("{\"type\": \"ipc_set_snap\", \"on\": " + (EngineSettings.GetBool(EngineSettings.SnapAlways, false) ? "true" : "false")
            + ", \"move\": " + F(EngineSettings.SnapMove, 1.0) + ", \"rot\": " + F(EngineSettings.SnapRotate, 15.0) + ", \"scale\": " + F(EngineSettings.SnapScale, 0.1) + "}");
    }

    private void SendVolcaneLod()
    {
        if (!_isEngineLinked) return;
        float bias = (float)EngineSettings.GetDouble(EngineSettings.VolcaneLodBias, 0.5);
        bool debug = EngineSettings.GetBool(EngineSettings.VolcaneDebugLod, false);
        _controller.SendMessage("{\"type\": \"ipc_set_volcane_lod\", \"bias\": " + bias.ToString(CultureInfo.InvariantCulture) + ", \"debug\": " + (debug ? "true" : "false") + "}");
    }

    // ── Project Settings: the same viewer (PreferencesView in project mode), saved in the project file ──
    private EditorProject.ProjectSettingsData _projectSettings = new();
    private PreferencesView? _projSettingsView;
    private bool _prefsShowsProject;

    private void ApplyProjectSettings()
    {
        SendRenderEngine();
        SendRenderScale();
        SendHdri();
        SendFog();
    }

    private void ProjectSettings_Click(object? sender, RoutedEventArgs e)
    {
        if (IsPrefsOpen && _prefsShowsProject) ClosePreferences(); else OpenProjectSettings();
    }

    public void OpenProjectSettings(string? category = null)
    {
        _projSettingsView ??= new PreferencesView(_projectSettings, ProjectName(), label => { MarkChanged(label); ApplyProjectSettings(); });
        ShowShell(_projSettingsView, "Project Settings", project: true);
        if (category != null) _projSettingsView.Select(category);
    }

    private string ProjectName() =>
        _projectPath != null ? System.IO.Path.GetFileNameWithoutExtension(_projectPath) : "Untitled project";

    private void Preferences_Click(object? sender, RoutedEventArgs e) => OpenPreferences();
    private void TitleSettings_Click(object? sender, RoutedEventArgs e) { if (IsPrefsOpen && !_prefsShowsProject) ClosePreferences(); else OpenPreferences(); }   // toggles, like the IDE
    private void PrefsBack_Click(object? sender, RoutedEventArgs e) => ClosePreferences();

    public void OpenPreferences(string? category = null)
    {
        _prefsView ??= new PreferencesView();
        ShowShell(_prefsView, "Preferences", project: false);
        if (category != null) _prefsView.Select(category);
    }

    // One full-window shell for both Preferences and Project Settings: swaps the viewer, then opens (if closed).
    private void ShowShell(PreferencesView view, string title, bool project)
    {
        if (PrefsShellView.Child != view) PrefsShellView.Child = view;
        ShellTitle.Text = title;
        _prefsShowsProject = project;
        TitleSettingsBtn.Tag = project ? null : "Active";
        if (IsPrefsOpen) return;
        bool wasClosing = _prefsClosing;
        _prefsClosing = false;

        EngineViewport.IsVisible = false;   // native windows hide rather than fade (they'd show through the shell)
        FoldEditor(true);
        TitleShell(true);
        PrefsShellHost.IsVisible = true;
        double from = wasClosing ? PrefsShellHost.Opacity : 0;
        Animate("pF", from, 1, v => PrefsShellHost.Opacity = v, null, 200, wasClosing ? 0 : 60);
        Animate("pS", wasClosing ? from : 0, 1, v => { SetShell(24 * (1 - v), 0.97 + 0.03 * v); }, null, ShellMs);
        Dispatcher.UIThread.Post(() => view.Focus());
    }

    public void ClosePreferences()
    {
        if (!PrefsShellHost.IsVisible || _prefsClosing) return;
        _prefsClosing = true;
        TitleSettingsBtn.Tag = null;
        Animate("pF", PrefsShellHost.Opacity, 0, v => PrefsShellHost.Opacity = v, () => { PrefsShellHost.IsVisible = false; _prefsClosing = false; }, 140);
        Animate("pS", 1, 0, v => SetShell(24 * (1 - v), 0.97 + 0.03 * v), null, ShellMs);
        FoldEditor(false);
        TitleShell(false);
    }

    private void SetShell(double y, double k)
    {
        if (PrefsShellHost.RenderTransform is TransformGroup g && g.Children[0] is ScaleTransform sc && g.Children[1] is TranslateTransform t)
        { sc.ScaleX = k; sc.ScaleY = k; t.Y = y; }
    }

    // The title bar trades its menus for the screen name, like the IDE's shell mode.
    private void TitleShell(bool on)
    {
        CancelAnimations("tb");
        if (on)
        {
            ShellTitle.IsVisible = true;
            Animate("tb", 0, 1, v => { TitleMenu.Opacity = 1 - v; ShellTitle.Opacity = v; }, () => TitleMenu.IsVisible = false, 200);
        }
        else
        {
            TitleMenu.IsVisible = true;
            Animate("tb", 0, 1, v => { TitleMenu.Opacity = v; ShellTitle.Opacity = 1 - v; }, () => ShellTitle.IsVisible = false, 200);
        }
    }

    // Side bars, splitter and the right panel shrink to zero width (and back) while the editor fades.
    private void FoldEditor(bool fold)
    {
        int token = ++_prefsToken;
        CancelAnimations("s:");
        var cols = PrefsCols;
        if (fold)
        {
            if (_prefsSnap == null)
            {
                _prefsSnap = cols.Select(c => c.Width.IsAbsolute ? c.Width.Value : c.ActualWidth).ToArray();
                _prefsMinRight = MainLayout.ColumnDefinitions[InspectorCol].MinWidth;
                _prefsMinLeft = MainLayout.ColumnDefinitions[LeftPanelCol].MinWidth;
            }
            MainLayout.ColumnDefinitions[InspectorCol].MinWidth = 0;   // their limits would stop the fold partway
            MainLayout.ColumnDefinitions[LeftPanelCol].MinWidth = 0;
            MainLayout.IsHitTestVisible = false;
            for (int i = 0; i < cols.Length; i++)
            {
                var col = cols[i];
                Animate("s:c" + i, col.Width.Value, 0, v => col.Width = new GridLength(v), null, ShellMs);
            }
            Animate("s:main", MainLayout.Opacity, 0, v => MainLayout.Opacity = v, null, 150);
            return;
        }
        if (_prefsSnap == null) { MainLayout.Opacity = 1; MainLayout.IsHitTestVisible = true; ShowNativeViews(); return; }
        var snap = _prefsSnap;
        for (int i = 0; i < cols.Length; i++)
        {
            var col = cols[i];
            Animate("s:c" + i, col.Width.Value, snap[i], v => col.Width = new GridLength(v), null, ShellMs);
        }
        Animate("s:main", MainLayout.Opacity, 1, v => MainLayout.Opacity = v, null, 200, 60);
        DispatcherTimer.RunOnce(() =>
        {
            if (token != _prefsToken) return;   // opened again meanwhile
            CancelAnimations("s:");
            for (int i = 0; i < cols.Length; i++) cols[i].Width = new GridLength(snap[i]);
            MainLayout.ColumnDefinitions[InspectorCol].MinWidth = _prefsMinRight;
            MainLayout.ColumnDefinitions[LeftPanelCol].MinWidth = _prefsMinLeft;
            MainLayout.Opacity = 1; MainLayout.IsHitTestVisible = true;
            _prefsSnap = null;
            ShowNativeViews();     // the native views come back once the layout has settled
            QueueResize();
        }, TimeSpan.FromMilliseconds(ShellMs + 20));
    }

    private void QueueResize() { _isPendingResize = true; _resizeDebounceTimer.Stop(); _resizeDebounceTimer.Start(); }

    // Native views hidden while the shell is open.
    private void ShowNativeViews()
    {
        EngineViewport.IsVisible = true;
    }

    // ── tiny tween engine (ease-out cubic), keyed so a new tween on a key replaces the old one ──
    private readonly Dictionary<string, DispatcherTimer> _tweens = new();

    private void Animate(string key, double from, double to, Action<double> set, Action? done, int ms, int delayMs = 0)
    {
        if (_tweens.Remove(key, out var old)) old.Stop();
        var start = DateTime.UtcNow.AddMilliseconds(delayMs);
        set(from);
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(8) };
        _tweens[key] = t;
        t.Tick += (_, _) =>
        {
            double p = (DateTime.UtcNow - start).TotalMilliseconds / ms;
            if (p < 0) return;
            p = Math.Min(1, p);
            double e = 1 - Math.Pow(1 - p, 3);
            set(from + (to - from) * e);
            if (p >= 1) { t.Stop(); if (_tweens.TryGetValue(key, out var cur) && cur == t) _tweens.Remove(key); done?.Invoke(); }
        };
        t.Start();
    }

    private void CancelAnimations(string prefix)
    {
        foreach (var k in _tweens.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            _tweens[k].Stop();
            _tweens.Remove(k);
        }
    }

    private sealed class PrefsCommand : System.Windows.Input.ICommand
    {
        private readonly Action _a;
        public PrefsCommand(Action a) => _a = a;
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? p) => true;
        public void Execute(object? p) => _a();
    }
}
