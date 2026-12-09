using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HENGINE.Core;

namespace HENGINE;

// HIDE connector: press and hold the GAME switch to open GAME Mode with the scripts in HIDE.
// Every script is written as <object>.py into a folder the IDE opens (it takes folders / files on its command line);
// saving a file in the IDE sends it straight back into the scene (FileSystemWatcher -> _scriptAssets -> engine).
public partial class ThreeDEditorWindow
{
    private const string IdeChoiceKey = "GameMode.IdeChoice";   // "" ask | "ide" | "builtin"  (Don't ask me again)
    private const string IdePathKey = "GameMode.IdePath";       // a HIDE.exe picked by hand
    private const int HoldMs = 550;

    private DispatcherTimer? _holdTimer;
    private bool _holdFired;
    private bool _externalEditor;                                // GAME Mode with the code in HIDE
    private FileSystemWatcher? _ideWatcher;
    private string? _ideFolder;
    private readonly Dictionary<string, string> _ideFileToId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _ideOwnWrites = new(StringComparer.OrdinalIgnoreCase);

    private void WireGameHold() => WireModeSwitch();   // Shift+Click / chevron / 2 s hold: the mode menu (ThreeDEditorWindow.Modes.cs)

    private async Task GameHoldAsync()
    {
        string choice = EngineSettings.GetString(IdeChoiceKey, "");
        if (choice == "")
        {
            var box = new CheckBox { Content = "Don't ask me again", Margin = new Avalonia.Thickness(0, 14, 0, 0), FontSize = 12 };
            var body = new StackPanel
            {
                Width = 380,
                Children =
                {
                    XoerisDialog.Message("Open GAME Mode with the scripts in HIDE?\n\nEvery object's script opens as a .py file there. Saving a file in the IDE applies it to the scene right away."),
                    box,
                },
            };
            string? r = await XoerisDialog.ShowCustomAsync(this, "GAME Mode", body, XoerisKind.Question, null,
                new XoerisButton("Open in HIDE", "ide", XoerisButtonStyle.Primary, IsDefault: true),
                new XoerisButton("Built-in editor", "builtin", XoerisButtonStyle.Inactive),
                new XoerisButton("Cancel", "cancel", XoerisButtonStyle.Inactive, IsCancel: true));
            if (r is not ("ide" or "builtin")) return;
            choice = r;
            if (box.IsChecked == true) EngineSettings.Set(IdeChoiceKey, choice);
        }
        if (choice == "ide") await OpenGameModeInIdeAsync();
        else { _externalEditor = false; SetGameMode(true); }
    }

    private async Task OpenGameModeInIdeAsync()
    {
        string? exe = FindHENGINEIde();
        if (exe == null)
        {
            var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = "Where is HIDE?", AllowMultiple = false,
                FileTypeFilter = new[] { new Avalonia.Platform.Storage.FilePickerFileType("HIDE") { Patterns = new[] { OperatingSystem.IsWindows() ? "*.exe" : "*" } } },
            });
            if (files.Count == 0 || files[0].TryGetLocalPath() is not string picked) return;
            exe = picked;
            EngineSettings.Set(IdePathKey, exe);
        }

        StoreScriptAssetText();
        string folder = ExportScriptsForIde();
        string? current = _ideFileToId.FirstOrDefault(kv => kv.Value == _scriptAssetSel).Key;
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) ?? "" };
            psi.ArgumentList.Add(folder);
            if (current != null) psi.ArgumentList.Add(Path.Combine(folder, current));
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            await XoerisDialog.AlertAsync(this, "Couldn't start HIDE:\n" + ex.Message, "GAME Mode", XoerisKind.Error);
            return;
        }
        _externalEditor = true;
        SetGameMode(true);
        AppendLog($"[EDITOR] GAME Mode: scripts open in HIDE ({folder}); saving a file there applies it");
    }

    // <project>_scripts next to the project file, else %LOCALAPPDATA%\HENGINE\GameScripts\Untitled
    private string ExportScriptsForIde()
    {
        string folder = _projectPath != null
            ? Path.Combine(Path.GetDirectoryName(_projectPath) ?? "", Path.GetFileNameWithoutExtension(_projectPath) + "_scripts")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HENGINE", "GameScripts", "Untitled");
        Directory.CreateDirectory(folder);
        _ideFileToId.Clear();
        foreach (var (id, src) in _scriptAssets)
        {
            string name = id;
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            string file = name + ".py";
            for (int n = 2; _ideFileToId.ContainsKey(file); n++) file = $"{name}_{n}.py";
            _ideFileToId[file] = id;
            WriteIdeFile(Path.Combine(folder, file), src);
        }
        WatchIdeFolder(folder);
        return folder;
    }

    private void WriteIdeFile(string path, string text)
    {
        try
        {
            if (File.Exists(path) && File.ReadAllText(path) == text) return;
            File.WriteAllText(path, text);
            _ideOwnWrites[path] = File.GetLastWriteTimeUtc(path);
        }
        catch { }
    }

    private void WatchIdeFolder(string folder)
    {
        if (_ideWatcher != null && _ideFolder == folder) return;
        _ideWatcher?.Dispose();
        _ideFolder = folder;
        _ideWatcher = new FileSystemWatcher(folder, "*.py") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName, EnableRaisingEvents = true };
        FileSystemEventHandler changed = (_, e) => Dispatcher.UIThread.Post(() => _ = IdeFileChangedAsync(e.FullPath));
        _ideWatcher.Changed += changed;
        _ideWatcher.Created += changed;
        _ideWatcher.Renamed += (_, e) => Dispatcher.UIThread.Post(() => _ = IdeFileChangedAsync(e.FullPath));   // editors that save via rename
    }

    private async Task IdeFileChangedAsync(string path)
    {
        if (!_ideFileToId.TryGetValue(Path.GetFileName(path), out var id)) return;
        string text = "";
        for (int attempt = 0; attempt < 5; attempt++)   // the IDE may still hold the file for a moment
        {
            try
            {
                if (_ideOwnWrites.TryGetValue(path, out var own) && File.GetLastWriteTimeUtc(path) == own) return;   // our own export
                text = File.ReadAllText(path);
                break;
            }
            catch (IOException) { await Task.Delay(80); }
        }
        if (_scriptAssets.TryGetValue(id, out var old) && old == text) return;
        _scriptAssets[id] = text;
        DockExternalUpdate(id, text);
        SendScripts();
        AppendLog($"[EDITOR] HIDE: {Path.GetFileName(path)} applied");
    }

    private void ResetIdeChoice_Click(object? sender, RoutedEventArgs e)
    {
        EngineSettings.Set(IdeChoiceKey, "");
        AppendLog("[EDITOR] Holding the GAME switch will ask about HIDE again");
    }

    private void StopIdeConnector()
    {
        _externalEditor = false;
        _ideWatcher?.Dispose();
        _ideWatcher = null;
        _ideFolder = null;
    }

    // installed (Add/Remove Programs entry), a hand-picked path, or the newest dev build under outputs\HIDE
    private static string? FindHENGINEIde()
    {
        string exeName = OperatingSystem.IsWindows() ? "HIDE.exe" : "HIDE";
        string picked = EngineSettings.GetString(IdePathKey, "");
        if (picked.Length > 0 && File.Exists(picked)) return picked;
        if (OperatingSystem.IsWindows())
        {
            foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
            {
                try
                {
                    using var k = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\HIDE");
                    if (k?.GetValue("InstallLocation") is string dir && File.Exists(Path.Combine(dir, exeName))) return Path.Combine(dir, exeName);
                }
                catch { }
            }
        }
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var outputs = Path.Combine(d.FullName, "outputs", "HIDE");
            if (!Directory.Exists(outputs)) continue;
            try
            {
                return Directory.EnumerateFiles(outputs, exeName, SearchOption.AllDirectories)
                    .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            }
            catch { return null; }
        }
        return null;
    }
}
