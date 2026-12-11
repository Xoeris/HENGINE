using Avalonia;
using System;

namespace HENGINE;

sealed class Program
{
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect()
            // WM_CLASS matches the Name of hengine.desktop, so docks and taskbars show Hub and Editor as one HENGINE
            .With(new X11PlatformOptions { WmClass = "HENGINE" });
        if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            builder = builder.UseWayland();
        return builder.WithInterFont().LogToTrace();
    }
}
