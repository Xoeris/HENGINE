using System;
using System.Runtime.InteropServices;

namespace HENGINE;

/// <summary>
/// The Editor is started by the HENGINE Hub only: the Hub passes a short-lived signed token in HENGINE_HUB_TOKEN (HubToken),
/// and the Editor runs only with a valid one. Double-clicking the Editor's exe shows a message and exits.
/// HENGINE_ALLOW_DIRECT=1 skips the check (for developing the editor itself).
/// </summary>
internal static class HubGate
{
    public static bool Allowed()
    {
        if (Environment.GetEnvironmentVariable("HENGINE_ALLOW_DIRECT") == "1") return true;
        return HubToken.Valid(Environment.GetEnvironmentVariable(HubToken.EnvName));
    }

    public static void Reject()
    {
        const string text = "HENGINE Editor can only be started from HENGINE Hub.\n\nOpen the Hub, then open a project or an engine version from there.";
        if (OperatingSystem.IsWindows()) MessageBoxW(IntPtr.Zero, text, "HENGINE Editor", 0x40 /* MB_ICONINFORMATION */);
        else Console.Error.WriteLine(text);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
