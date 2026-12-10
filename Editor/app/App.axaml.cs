using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using System.IO;
using System.Linq;

namespace HENGINE;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        HENGINE.Core.Loc.Init();
        SliderTyping.Install();   // every slider: double-click / click its value to type any number
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            LicenseManager.Init();
            if (Environment.GetEnvironmentVariable("HENGINE_DEBUG_3D") == "1")
                desktop.MainWindow = new ThreeDEditorWindow();
            else
                OpenFromCommandLine(Program.Args);   // each suite loads what it needs when it opens (EditorLoadingWindow)
        }

        base.OnFrameworkInitializationCompleted();
    }

    // Game projects open in the Game editor (scripting + every 3D tool), everything else in the 3D editor. The Hub says so with
    // "--suite game" for a new project and remembers the suite of every project in its list; a project from before the split that
    // already has script assets also opens as a Game project, so its scripts are not locked away.
    private static bool IsGameProject(string[] a, string path)
    {
        for (int i = 0; i + 1 < a.Length; i++)
            if (a[i] == "--suite") return a[i + 1].Equals("game", StringComparison.OrdinalIgnoreCase);
        try
        {
            string full = Path.GetFullPath(path);
            var entry = RecentProjects.Load().FirstOrDefault(p => string.Equals(p.Path, full, StringComparison.OrdinalIgnoreCase));
            if (entry != null && entry.Suite.Equals("Game", StringComparison.OrdinalIgnoreCase)) return true;
            if (File.Exists(full) && System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(full), "\"scriptAssets\"\\s*:\\s*\\{\\s*\""))
                return true;   // has script assets
        }
        catch { }
        return false;
    }

    // What the Hub asked for (see HubWindow / EngineLauncher in ../../Hub). With nothing usable, an empty scene.
    private static void OpenFromCommandLine(string[] a)
    {
        string? arg = a.Length > 1 ? a[1] : null;
        switch (a.Length > 0 ? a[0] : "--scene")
        {
            case "--open" when arg != null:
            {
                bool game = IsGameProject(a, arg);
                RecentProjects.Add(arg, game ? "Game" : "3D");
                EditorLoadingWindow.Open(arg, ed => ed.OpenProject(arg), game);
                break;
            }
            case "--new" when arg != null:
                EditorLoadingWindow.Open(arg, ed => ed.CreateNewProject(arg), IsGameProject(a, arg));   // saves the default scene there once the editor is up
                break;
            default:
                EditorLoadingWindow.Open();
                break;
        }
    }
}
