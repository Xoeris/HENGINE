using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Media;

namespace HENGINE;

/// <summary>
/// Smooth rounded window corners for the borderless tool windows (every XoerisWindow, the loading screen). A transparent
/// window with a drawn rounded Border has jagged, dark-fringed corners, so on Windows 11 the corners are the system's own
/// (DWM: anti-aliased, with the border colour drawn along the curve, square when maximized). Elsewhere the drawn border stays.
/// The 3D editor window does not use this.
/// </summary>
internal static class WindowCorners
{
    /// <summary>Windows 11 or later: DWM rounds the window.</summary>
    public static bool Native => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    /// <summary>Applies the round corners and the 1 px border colour (call once the window has a handle, i.e. in Opened).</summary>
    public static void Round(Window w, Color border)
    {
        if (!Native) return;
        var h = w.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (h == IntPtr.Zero) return;
        int round = 2;                                              // DWMWCP_ROUND
        int colorRef = border.R | (border.G << 8) | (border.B << 16);   // COLORREF 0x00BBGGRR
        DwmSetWindowAttribute(h, 33, ref round, 4);                 // DWMWA_WINDOW_CORNER_PREFERENCE
        DwmSetWindowAttribute(h, 34, ref colorRef, 4);              // DWMWA_BORDER_COLOR
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
