using System.Diagnostics;
using System.Linq;

namespace HENGINE.Installer;

/// <summary>Everything that differs between Windows, Linux and macOS: locations, wording, shortcuts, permissions, launching.</summary>
internal static class PlatformInstall
{
    public static bool IsWindows => OperatingSystem.IsWindows();
    public static bool IsMac => OperatingSystem.IsMacOS();

    // The front door is the Hub: <install>/hub/HENGINE Hub. Editors live in <install>/editor/HEEditor<N> (built by XTU, which works the layout out from the project folders).
    public static string ExeName => Path.Combine("hub", IsWindows ? "HENGINE Hub.exe" : "HENGINE Hub");

    public static string UserDir =>
        IsWindows ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HENGINE")
        : IsMac ? Path.Combine(Home, "Applications", "HENGINE")
        : Path.Combine(Home, ".local", "share", "HENGINE");

    public static string AllUsersDir =>
        IsWindows ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "HENGINE")
        : IsMac ? "/Applications/HENGINE"
        : "/opt/HENGINE";

    public static string UserModeText =>
        IsWindows ? "Installs HENGINE in your local AppData folder. Does not require Administrator privileges."
        : IsMac ? "Installs HENGINE in ~/Applications. Does not require an administrator password."
        : "Installs HENGINE in ~/.local/share/HENGINE. Does not require root.";

    public static string AdminModeTitle => IsWindows ? "Install for all users (Requires Admin)" : "Install for all users (Requires root)";

    public static string AdminModeText =>
        IsWindows ? "Installs HENGINE in " + AllUsersDir + ". Requires Administrator privileges."
        : "Installs HENGINE in " + AllUsersDir + ". Requires root privileges (start the installer with sudo).";

    public static string AdminWarning =>
        IsWindows ? "Requires Administrator Privileges. ~300 MB disk space required."
        : "Requires root privileges - start the installer with sudo. ~300 MB disk space required.";

    public static string StartMenuLabel => IsWindows ? "Create Start Menu Shortcut" : IsMac ? "Add HENGINE to Launchpad (Applications)" : "Add HENGINE to the Applications Menu";

    public static bool IsElevated => Environment.IsPrivilegedProcess;

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Windows only: starts this installer again with the UAC prompt, straight at the location page.</summary>
    public static bool RelaunchElevated()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas", ArgumentList = { "--elevated" } });
            return true;
        }
        catch { return false; }   // the UAC prompt was declined
    }

    /// <summary>Zip files written on Windows carry no permission bits; entries that do have them keep them.</summary>
    public static void ApplyUnixMode(string entryPath, int externalAttributes)
    {
        if (IsWindows) return;
        try
        {
            int mode = (externalAttributes >> 16) & 0x1FF;
            if (mode != 0) File.SetUnixFileMode(entryPath, (UnixFileMode)mode);
        }
        catch { /* not fatal */ }
    }

    public static void MakeLauncherExecutable(string targetDir)
    {
        if (IsWindows) return;
        try
        {
            string exe = Path.Combine(targetDir, ExeName);
            if (File.Exists(exe)) File.SetUnixFileMode(exe, (UnixFileMode)0b111_101_101);
        }
        catch { }
    }

    /// <summary>Where HENGINE keeps its settings, chat history and imported models - the same folders the uninstaller removes when the user
    /// doesn't keep their data. Separate from the install folder, so a reinstall normally picks them up again.</summary>
    public static string[] UserDataDirs =>
        new[]
        {
            IsWindows ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HENGINE")
            : IsMac ? Path.Combine(Home, "Library", "Application Support", "HENGINE")
            : Path.Combine(Home, ".config", "HENGINE"),
        }.SelectMany(d => new[] { d, Path.Combine(Path.GetDirectoryName(d)!, "HENGINE") }).ToArray();   // + pre-space legacy name

    /// <summary>Clean install: deletes the existing user data so the app starts as if it had never been installed. Never touches
    /// the install folder itself, even if a custom location was picked inside (or above) a data folder.</summary>
    public static void RemoveUserData(string installDir)
    {
        string target = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var dir in UserDataDirs)
        {
            string full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var cmp = IsWindows || IsMac ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (target.StartsWith(full, cmp) || full.StartsWith(target, cmp)) continue;
            try { if (Directory.Exists(full)) Directory.Delete(full, recursive: true); } catch { }
        }
    }

    public static void CreateShortcuts(string targetDir, bool desktop, bool startMenu)
    {
        try
        {
            if (IsWindows) WindowsShortcuts(targetDir, desktop, startMenu);
            else if (IsMac) MacShortcuts(targetDir, desktop, startMenu);
            else LinuxShortcuts(targetDir, desktop, startMenu);
        }
        catch { /* shortcuts are a convenience; never fail the install over them */ }
    }

    // Windows: .lnk through WScript.Shell
    private static void WindowsShortcuts(string targetDir, bool desktop, bool startMenu)
    {
        Type? t = Type.GetTypeFromProgID("WScript.Shell");
        if (t == null) return;
        dynamic shell = Activator.CreateInstance(t)!;
        string exe = Path.Combine(targetDir, ExeName);

        void Make(string lnk)
        {
            dynamic s = shell.CreateShortcut(lnk);
            s.TargetPath = exe;
            s.WorkingDirectory = Path.GetDirectoryName(exe)!;
            s.Description = "HENGINE Hub";
            s.IconLocation = exe;
            s.Save();
        }

        if (desktop) Make(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "HENGINE.lnk"));
        if (startMenu)
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "HENGINE");
            Directory.CreateDirectory(dir);
            Make(Path.Combine(dir, "HENGINE.lnk"));
        }
    }

    // Linux: freedesktop .desktop entries
    private static void LinuxShortcuts(string targetDir, bool desktop, bool startMenu)
    {
        string exe = Path.Combine(targetDir, ExeName);
        string? icon = Directory.EnumerateFiles(targetDir, "*.png", SearchOption.TopDirectoryOnly).FirstOrDefault()
            ?? Directory.EnumerateFiles(targetDir, "*.svg", SearchOption.TopDirectoryOnly).FirstOrDefault();
        string entry =
            "[Desktop Entry]\nType=Application\nName=HENGINE\nComment=HENGINE Hub\nStartupWMClass=HENGINE Hub\n" +
            "Exec=\"" + exe + "\" %F\nPath=" + Path.GetDirectoryName(exe) + "\nTerminal=false\nCategories=Graphics;3DGraphics;Development;\n" +
            (icon != null ? "Icon=" + icon + "\n" : "");

        void Write(string dir)
        {
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "hengine.desktop");
            File.WriteAllText(file, entry);
            File.SetUnixFileMode(file, (UnixFileMode)0b111_101_101);   // rwxr-xr-x so desktops treat it as launchable
        }

        if (startMenu) Write(IsElevated ? "/usr/share/applications" : Path.Combine(Home, ".local", "share", "applications"));
        if (desktop)
        {
            string d = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrEmpty(d)) Write(d);
        }
    }

    // macOS: a small HENGINE.app wrapper (Launchpad / Applications) and a Desktop link
    private static void MacShortcuts(string targetDir, bool desktop, bool startMenu)
    {
        string app = Path.Combine(targetDir, "HENGINE.app");
        string macos = Path.Combine(app, "Contents", "MacOS");
        Directory.CreateDirectory(macos);
        string launcher = Path.Combine(macos, "HENGINE");
        File.WriteAllText(launcher, "#!/bin/sh\nexec \"" + Path.Combine(targetDir, ExeName) + "\" \"$@\"\n");
        File.SetUnixFileMode(launcher, (UnixFileMode)0b111_101_101);
        File.WriteAllText(Path.Combine(app, "Contents", "Info.plist"),
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\"><dict>\n" +
            "<key>CFBundleName</key><string>HENGINE</string>\n<key>CFBundleDisplayName</key><string>HENGINE</string>\n<key>CFBundleIdentifier</key><string>com.xoeris.hengine.engine</string>\n" +
            "<key>CFBundleExecutable</key><string>HENGINE</string>\n<key>CFBundlePackageType</key><string>APPL</string>\n<key>CFBundleVersion</key><string>1.0</string>\n</dict></plist>\n");

        void Link(string dir, string name)
        {
            Directory.CreateDirectory(dir);
            string link = Path.Combine(dir, name);
            if (File.Exists(link) || Directory.Exists(link)) File.Delete(link);
            File.CreateSymbolicLink(link, app);
        }

        if (startMenu) Link(IsElevated ? "/Applications" : Path.Combine(Home, "Applications"), "HENGINE.app");
        if (desktop) Link(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "HENGINE.app");
    }

    public static void Launch(string targetDir)
    {
        string exe = Path.Combine(targetDir, ExeName);
        if (!File.Exists(exe)) return;
        Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = IsWindows, WorkingDirectory = targetDir });
    }

    /// <summary>
    /// Windows only: registers HENGINE under "Apps &amp; features" / Control Panel's "Programs and Features", the same way every
    /// other installed Windows app does, so it's listed and its own Uninstall button runs uninstall.exe. Per-user installs
    /// write under HKCU (visible without admin); "all users" installs write the matching HKLM key.
    /// </summary>
    public static void RegisterInAddRemovePrograms(string targetDir, bool allUsers)
    {
        if (!IsWindows) return;
        try
        {
            string exe = Path.Combine(targetDir, ExeName);
            string uninstaller = Path.Combine(targetDir, "uninstall.exe");
            long sizeKb = 0;
            try { sizeKb = Directory.EnumerateFiles(targetDir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1024; } catch { }

            var hive = allUsers ? Microsoft.Win32.Registry.LocalMachine : Microsoft.Win32.Registry.CurrentUser;
            try { hive.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\HENGINE", throwOnMissingSubKey: false); } catch { }   // entry from before the rename
            using var root = hive.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\HENGINE");
            if (root == null) return;

            root.SetValue("DisplayName", "HENGINE");
            root.SetValue("DisplayVersion", "1.0.0");
            root.SetValue("Publisher", "HENGINE Toolkit");
            root.SetValue("InstallLocation", targetDir);
            root.SetValue("DisplayIcon", exe);
            root.SetValue("UninstallString", $"\"{uninstaller}\"");
            root.SetValue("QuietUninstallString", $"\"{uninstaller}\"");
            root.SetValue("NoModify", 1, Microsoft.Win32.RegistryValueKind.DWord);
            root.SetValue("NoRepair", 1, Microsoft.Win32.RegistryValueKind.DWord);
            if (sizeKb > 0) root.SetValue("EstimatedSize", (int)Math.Min(sizeKb, int.MaxValue), Microsoft.Win32.RegistryValueKind.DWord);
        }
        catch { /* the app still installs and runs fine without an Apps & features entry */ }
    }
}
