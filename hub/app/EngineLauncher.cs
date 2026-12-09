using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace HENGINE;

/// <summary>
/// HENGINE Hub and HENGINE Editor are separate programs: the Hub never builds an editor window, it starts the
/// editor process with what to open and the editor shows its own loading screen.
///   --open &lt;file.hzproj&gt;   open a project in the 3D editor
///   --new  &lt;file.hzproj&gt;   create the project there (the editor saves its default scene) and open it
///   --scene                a new, empty scene
/// </summary>
public static class EngineLauncher
{
    /// <summary>One installed HENGINE Editor version.</summary>
    public sealed record EngineInfo(string Name, int Version, string Exe, string Folder, bool IsDevelopment);

    /// <summary>Every editor the Hub can start: <c>editor/HEEditor&lt;N&gt;</c> (installed, newest first), then a development build.</summary>
    public static List<EngineInfo> Installed()
    {
        string ext = OperatingSystem.IsWindows() ? ".exe" : "";
        var list = new List<EngineInfo>();
        string hubDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? install = Path.GetDirectoryName(hubDir);
        foreach (var editors in new[] { Path.Combine(hubDir, "editor"), install == null ? "" : Path.Combine(install, "editor") })
            if (editors.Length > 0 && Directory.Exists(editors))
                foreach (var dir in Directory.GetDirectories(editors, "HEEditor*").OrderByDescending(d => EditorVersion(Path.GetFileName(d))))
                {
                    string exe = Path.Combine(dir, "HENGINE Editor" + ext);
                    if (File.Exists(exe) && !list.Any(e => string.Equals(e.Exe, exe, StringComparison.OrdinalIgnoreCase)))
                        list.Add(new EngineInfo("HENGINE " + EditorVersion(Path.GetFileName(dir)), EditorVersion(Path.GetFileName(dir)), exe, dir, false));
                }
        // development builds: HENGINE_EDITOR_PATH or the editor project's own output
        string tfm = Path.GetFileName(hubDir), cfg = Path.GetFileName(Path.GetDirectoryName(hubDir) ?? "");
        string? root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(hubDir)))));
        var dev = new List<string>();
        if (Environment.GetEnvironmentVariable("HENGINE_EDITOR_PATH") is { Length: > 0 } env) dev.Add(env);
        if (root != null && cfg.Length > 0) dev.Add(Path.Combine(root, "editor", "app", "bin", cfg, tfm, "HENGINE" + ext));
        if (FromOutputs(hubDir, "HENGINE", "HENGINE Editor" + ext) is { } built) dev.Add(built);
        foreach (var exe in dev)
            if (File.Exists(exe) && !list.Any(e => string.Equals(e.Exe, exe, StringComparison.OrdinalIgnoreCase)))
                list.Add(new EngineInfo("HENGINE (development build)", 0, exe, Path.GetDirectoryName(exe)!, true));
        return list;
    }

    /// <summary>Starts one specific engine (from <see cref="Installed"/>) with these arguments.</summary>
    public static bool StartEngine(EngineInfo engine, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(engine.Exe) { UseShellExecute = false, WorkingDirectory = engine.Folder };
            psi.Environment[HubToken.EnvName] = HubToken.Create();   // the Editor only runs when started by the Hub
            HENGINE.Core.GpuEnvironment.Apply(psi);   // the Editor (UI + its engine process) on the discrete GPU
            foreach (var a in args) psi.ArgumentList.Add(a);
            return Process.Start(psi) != null;
        }
        catch (Exception ex) { Console.WriteLine($"[HENGINE Hub] Could not start {engine.Name}: {ex.Message}"); return false; }
    }

    /// <summary>Starts the engine with these arguments. Returns false when the engine can't be found or won't start.</summary>
    public static bool Start(params string[] args)
    {
        string? exe = Find();
        if (exe == null) { Console.WriteLine("[HENGINE Hub] no HENGINE Editor is installed (expected editor/HEEditor<N> next to hub)."); return false; }
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
            psi.Environment[HubToken.EnvName] = HubToken.Create();   // the Editor only runs when started by the Hub
            HENGINE.Core.GpuEnvironment.Apply(psi);   // the Editor (UI + its engine process) on the discrete GPU
            foreach (var a in args) psi.ArgumentList.Add(a);
            return Process.Start(psi) != null;
        }
        catch (Exception ex) { Console.WriteLine($"[HENGINE Hub] Could not start the engine: {ex.Message}"); return false; }
    }

    // Installed layout:  <install>/hub/ (this program)  and  <install>/editor/HEEditor<N>/HENGINE Editor[.exe]
    // (a Hub build keeps the Editor inside its own folder instead: <hub folder>/editor/HEEditor<N>)
    // (each editor version in its own folder, like Unity 2022 / Unity 6); the highest version is started.
    // Development: HENGINE_EDITOR_PATH, or the editor project's own build output.
    private static string? Find()
    {
        string ext = OperatingSystem.IsWindows() ? ".exe" : "";
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable("HENGINE_EDITOR_PATH") is { Length: > 0 } env) candidates.Add(env);

        string hubDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? install = Path.GetDirectoryName(hubDir);
        // <hub folder>/editor (a Hub build: the Editor is published inside its folder) or <install>/editor (installed)
        foreach (var editors in new[] { Path.Combine(hubDir, "editor"), install == null ? "" : Path.Combine(install, "editor") })
            if (editors.Length > 0 && Directory.Exists(editors))
                foreach (var dir in Directory.GetDirectories(editors, "HEEditor*")
                             .OrderByDescending(d => EditorVersion(Path.GetFileName(d))).ThenByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(Path.Combine(dir, "HENGINE Editor" + ext));

        // <repo>/hub/app/bin/<cfg>/net8.0/  ->  <repo>/editor/app/bin/<cfg>/net8.0/
        string tfm = Path.GetFileName(hubDir), cfg = Path.GetFileName(Path.GetDirectoryName(hubDir) ?? "");
        string? root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(hubDir)))));
        if (root != null && cfg.Length > 0)
            candidates.Add(Path.Combine(root, "editor", "app", "bin", cfg, tfm, "HENGINE" + ext));
        if (FromOutputs(hubDir, "HENGINE", "HENGINE Editor" + ext) is { } built) candidates.Add(built);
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

    // "HEEditor12" -> 12 (so HEEditor10 sorts after HEEditor2)
    private static int EditorVersion(string name) =>
        int.TryParse(new string(name.Skip("HEEditor".Length).TakeWhile(char.IsDigit).ToArray()), out int v) ? v : 0;
}
