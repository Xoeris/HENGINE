using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace HENGINE;

/// <summary>
/// Every suite opens the way Unity / Unreal open a project: the splash's design with the real loading stages, while the
/// suite's window is built off-screen (it must exist: the 3D editor's engine docks its viewport into it). When the suite
/// is ready the window moves on-screen and comes to the front, and this fades out; the start-up splash is only a
/// short brand screen now. A timeout reveals the suite anyway.
///   3D editor: engine process, viewport docking, scene upload, project, first frame (ThreeDEditorWindow.LoadProgress).
///   Other suites (Paint, Asset Browser): window built, first layout and render.
/// </summary>
public partial class EditorLoadingWindow : Window
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private DispatcherTimer? _progressTimer;
    private double _target;
    private bool _closing;
    private Window? _suite;

    public EditorLoadingWindow()
    {
        InitializeComponent();
        if (WindowCorners.Native)   // Windows 11: opaque window, the system rounds it smoothly (a transparent one has jagged corners)
        {
            TransparencyLevelHint = new[] { WindowTransparencyLevel.None };
            Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#0A0A0F"));
            MainBorder.CornerRadius = new CornerRadius(0);
            MainBorder.BorderThickness = new Thickness(0);
            MainBorder.ClipToBounds = false;
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        WindowCorners.Round(this, Avalonia.Media.Color.Parse("#2E2E38"));
    }

    /// <summary>The 3D editor behind the loading screen; `afterShow` runs once it exists (open / create a project).
    /// The editor is created after the loading screen has painted, so its (large) construction is covered too.</summary>
    public static void Open(string? projectPath = null, Func<ThreeDEditorWindow, Task>? afterShow = null, bool game = false) =>
        Start(projectPath != null ? Path.GetFileNameWithoutExtension(projectPath) : "New scene", "Building the editor", loading =>
        {
            ThreeDEditorWindow editor = game ? new GameWindow() : new ThreeDEditorWindow();   // the Game suite's editor has the scripting tools
            loading.Attach(editor);
            editor.LoadProgress += loading.Report;
            editor.LoadCompleted += loading.Finish;
            editor.Show();
            if (afterShow != null) _ = afterShow(editor);
            DispatcherTimer.RunOnce(loading.Finish, TimeSpan.FromSeconds(30));   // never stuck on the loading screen
        });

    /// <summary>An already-built 3D editor (callers that need the window back, e.g. the Asset Browser).</summary>
    public static ThreeDEditorWindow Open(ThreeDEditorWindow editor, string? projectPath, Func<ThreeDEditorWindow, Task>? afterShow)
    {
        var loading = new EditorLoadingWindow();
        loading.ProjectText.Text = projectPath != null ? Path.GetFileNameWithoutExtension(projectPath) : "New scene";
        loading.Show();
        loading.Attach(editor);
        editor.LoadProgress += loading.Report;
        editor.LoadCompleted += loading.Finish;
        editor.Show();
        if (afterShow != null) _ = afterShow(editor);
        DispatcherTimer.RunOnce(loading.Finish, TimeSpan.FromSeconds(30));
        return editor;
    }

    /// <summary>Any other suite behind the loading screen, revealed after its first layout and frame.</summary>
    public static void OpenSuite<T>(Func<T> create, string suiteName) where T : Window =>
        Start(suiteName, "Building the interface", loading =>
        {
            var suite = create();
            loading.Attach(suite);
            loading.Report($"Loading {suiteName}...", "Laying out panels", 55);
            suite.Opened += (_, _) =>
            {
                loading.Report($"Loading {suiteName}...", "First frame", 85);
                // two frames after opening: the first layout and render are done
                suite.RequestAnimationFrame(_ => suite.RequestAnimationFrame(_ => loading.Finish()));
            };
            suite.Show();
            DispatcherTimer.RunOnce(loading.Finish, TimeSpan.FromSeconds(15));
        });

    // the loading screen first; the suite is built once it has painted
    private static void Start(string title, string detail, Action<EditorLoadingWindow> build)
    {
        var loading = new EditorLoadingWindow();
        loading.ProjectText.Text = title;
        loading.Report("Loading...", detail, 8);
        loading.Opened += (_, _) => loading.RequestAnimationFrame(_ => Dispatcher.UIThread.Post(() => build(loading), DispatcherPriority.Background));
        loading.Show();
    }

    // The suite is shown for real (the 3D editor's engine docks into its window and renders) but invisible until it is
    // ready. Windows: DWM cloaking - the window exists, lays out and renders, but DWM doesn't compose it, so nothing of it
    // (frame, empty viewport, first layouts) is seen and it's not in the taskbar / Alt+Tab; uncloaked when ready.
    // Parking it off-screen wasn't reliable (Windows / Avalonia pull windows back onto a screen). Other OSes: off-screen.
    private bool _cloaked;

    private void Attach(Window suite)
    {
        _suite = suite;
        suite.Closed += (_, _) => Finish();
        suite.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (OperatingSystem.IsWindows() && suite.TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero)
        {
            int on = 1;
            _cloaked = DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref on, sizeof(int)) == 0;
        }
        if (!_cloaked)
        {
            suite.WindowStartupLocation = WindowStartupLocation.Manual;
            suite.ShowInTaskbar = false;
            suite.Position = new PixelPoint(-32000, -32000);
        }
    }

    private const int DWMWA_CLOAK = 13;
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void Report(string stage, string detail, double percent)
    {
        if (_closing) return;
        StatusText.Text = stage;
        DetailText.Text = detail;
        Progress(Math.Max(_target, percent));
    }

    // eases the bar to `target`, like the splash (the segments fill one by one)
    private void Progress(double target)
    {
        _target = target;
        _progressTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) =>
        {
            double v = ProgressBar.Value;
            v += Math.Max(0.4, (_target - v) * 0.15);
            if (v >= _target) { v = _target; _progressTimer?.Stop(); }
            ProgressBar.Value = v;
        });
        _progressTimer.Start();
    }

    // the suite onto the screen the loading window is on, centred (maximised when it doesn't fit)
    private void RevealSuite()
    {
        if (_suite is not { } w || !w.IsVisible) return;
        if (_cloaked)
        {
            if (w.TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero) { int off = 0; DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref off, sizeof(int)); }
            _cloaked = false;
            w.Activate();
            return;
        }
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen == null) { w.Position = new PixelPoint(100, 100); }
        else
        {
            var area = screen.WorkingArea;
            double scale = screen.Scaling;
            int pw = (int)(w.Width * scale), ph = (int)(w.Height * scale);
            if (double.IsNaN(w.Width) || pw >= area.Width || ph >= area.Height)
            {
                w.Position = new PixelPoint(area.X, area.Y);
                w.WindowState = WindowState.Maximized;
            }
            else w.Position = new PixelPoint(area.X + (area.Width - pw) / 2, area.Y + (area.Height - ph) / 2);
        }
        w.ShowInTaskbar = true;
        w.Activate();
    }

    private async void Finish()
    {
        if (_closing) return;
        _closing = true;
        StatusText.Text = "Ready";
        DetailText.Text = $"Opened in {_clock.Elapsed.TotalSeconds:0.0} s";
        _target = 100;
        _progressTimer?.Start();
        await Task.Delay(220);
        RevealSuite();
        Topmost = true;   // over the suite while it fades
        for (int i = 10; i >= 0; i--) { Opacity = i / 10.0; await Task.Delay(16); }
        _progressTimer?.Stop();
        Close();
    }
}
