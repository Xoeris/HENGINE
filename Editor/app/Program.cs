using Avalonia;
using System;

namespace HENGINE;

sealed class Program
{
    /// <summary>Command line of this run: --open &lt;hzproj&gt; | --new &lt;hzproj&gt; | --scene (no arguments = a new, empty scene).</summary>
    public static string[] Args { get; private set; } = Array.Empty<string>();

    [STAThread]
    public static void Main(string[] args)
    {
        Args = args;
        if (!HubGate.Allowed()) { HubGate.Reject(); return; }   // the Editor starts from the Hub only
        // [DllImport("X.dll")] finds libX.so / libX.dylib next to the app on Linux / macOS
        if (!OperatingSystem.IsWindows())
            System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(typeof(Program).Assembly, (name, _, _) =>
            {
                if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;
                string lib = "lib" + name[..^4] + (OperatingSystem.IsMacOS() ? ".dylib" : ".so");
                string path = System.IO.Path.Combine(AppContext.BaseDirectory, lib);
                return System.Runtime.InteropServices.NativeLibrary.TryLoad(path, out var h) ? h : IntPtr.Zero;
            });
        // The Editor only shows its loading splash and the 3D window. The Hub (the launcher) starts it with what to open (App.cs).
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect()
            // WM_CLASS matches the Name of hengine.desktop, so docks and taskbars show Hub and Editor as one HENGINE
            .With(new X11PlatformOptions { WmClass = "HENGINE" });
        // X11 (XWayland under a Wayland session) by default: Avalonia's Wayland backend paces animation frames at ~10 Hz,
        // so the viewport showed ~10 of the engine's 60+ frames/s; through XWayland it shows all of them (measured).
        // HENGINE_UI_BACKEND=wayland opts back in; with no X display at all, Wayland is the only choice.
        bool hasWayland = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        bool hasX11 = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"));
        bool wantWayland = Environment.GetEnvironmentVariable("HENGINE_UI_BACKEND") == "wayland";
        if (OperatingSystem.IsLinux() && hasWayland && (wantWayland || !hasX11))
            builder = builder.UseWayland();
        return builder.WithInterFont().LogToTrace();
    }
}
