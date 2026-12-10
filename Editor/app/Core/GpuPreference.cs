using System;
using System.Diagnostics;

namespace HENGINE.Core;

/// <summary>
/// On laptops with two GPUs, Windows gives OpenGL programs the power-saving one (Intel / AMD integrated) unless the
/// program is marked "High performance" (Settings > System > Display > Graphics). The engine's viewport and Aetheris
/// GPU Compute live in the engine process, so when GPU Compute is selected the editor marks HENGINECore.exe as
/// High performance before starting it - the same per-user registry value the Windows Graphics page writes
/// (HKCU\Software\Microsoft\DirectX\UserGpuPreferences, "GpuPreference=2;"). Switching back to None removes only a
/// value the editor set itself, never one the user chose. Takes effect when the engine process starts.
/// </summary>
public static class GpuPreference
{
    private const string Key = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private const string PinnedSetting = "gpu.pinnedPython";   // the program the editor pinned, so it can undo only that (the key is from when it was python.exe)

    /// Call before starting the engine process (the full path of HENGINECore.exe).
    public static void Apply(string engineExe)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            string? exe = System.IO.File.Exists(engineExe) ? System.IO.Path.GetFullPath(engineExe) : null;
            bool want = RenderDevices.Backend == "gpu";
            string pinned = EngineSettings.GetString(PinnedSetting, "");
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key);
            if (k == null) return;

            // undo an earlier pin that no longer applies (GPU Compute off, or a different program now, e.g. the old python.exe)
            if (pinned.Length > 0 && (!want || !string.Equals(pinned, exe, StringComparison.OrdinalIgnoreCase)))
            {
                if (k.GetValue(pinned) as string == "GpuPreference=2;") k.DeleteValue(pinned, false);
                EngineSettings.Set(PinnedSetting, "");
            }
            if (!want || exe == null) return;
            var current = k.GetValue(exe) as string;
            if (current != null && current.Contains("GpuPreference=")) return;   // the user already chose for this program: respect it
            k.SetValue(exe, "GpuPreference=2;");
            EngineSettings.Set(PinnedSetting, exe);
        }
        catch { /* a preference, never a reason not to start the engine */ }
    }

}
