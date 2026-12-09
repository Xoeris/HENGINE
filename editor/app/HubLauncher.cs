using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace HENGINE;

/// <summary>The Hub is its own program (HENGINE Hub, ../../hub): the engine only starts it.</summary>
public static class HubLauncher
{
    public static bool Show()
    {
        string? exe = Find();
        if (exe == null) { Console.WriteLine("[HENGINE] HENGINE Hub was not found (expected ../../hub)."); return false; }
        try { return Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! }) != null; }
        catch (Exception ex) { Console.WriteLine($"[HENGINE] Could not start the Hub: {ex.Message}"); return false; }
    }

    // Installed: <install>/hub/HENGINE Hub[.exe] next to <install>/editor/HEEditor<N>/ (this program).
    private static string? Find()
    {
        string ext = OperatingSystem.IsWindows() ? ".exe" : "";
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable("HENGINE_HUB_PATH") is { Length: > 0 } env) candidates.Add(env);
        string dir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? install = Path.GetDirectoryName(Path.GetDirectoryName(dir));   // editor/HEEditor<N> -> <install>
        if (install != null)
        {
            candidates.Add(Path.Combine(install, "hub", "HENGINE Hub" + ext));   // installed
            candidates.Add(Path.Combine(install, "HENGINE Hub" + ext));          // a Hub build: editor/ lives inside the Hub folder
        }
        // <repo>/editor/app/bin/<cfg>/net8.0/  ->  <repo>/hub/app/bin/<cfg>/net8.0/
        string tfm = Path.GetFileName(dir), cfg = Path.GetFileName(Path.GetDirectoryName(dir) ?? "");
        string? root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(dir)))));
        if (root != null && cfg.Length > 0)
            candidates.Add(Path.Combine(root, "hub", "app", "bin", cfg, tfm, "HENGINEHub" + ext));
        if (FromOutputs(dir, "HENGINE Hub", "HENGINE Hub" + ext) is { } built) candidates.Add(built);
        foreach (var c in candidates) if (File.Exists(c)) return c;
        return null;
    }

    // Built by XTU: both programs land in <workspace>/outputs/<app>/Release-v*/...; the newest build of the other one.
    private static string? FromOutputs(string startDir, string appFolder, string exeName)
    {
        for (var d = new DirectoryInfo(startDir); d != null; d = d.Parent)
        {
            if (!d.Name.Equals("outputs", StringComparison.OrdinalIgnoreCase)) continue;
            string app = Path.Combine(d.FullName, appFolder);
            return Directory.Exists(app)
                ? Directory.EnumerateFiles(app, exeName, SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
                : null;
        }
        return null;
    }
}
