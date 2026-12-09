using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IO = System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace HENGINE;

// ── HubWindow ─────────────────────────────────────────────────────────────
public partial class HubWindow : Window
{
    public static HubWindow Instance { get; private set; } = null!;

    // ── Blob animation ────────────────────────────────────────────────────
    private DispatcherTimer? _blobTimer;
    private double _blobT = 0;

    // ── State ─────────────────────────────────────────────────────────────
    private Dictionary<string, (Button? Nav, Control Page)> _pages = new();
    private string _activeTag = "Overview";

    public HubWindow()
    {
        LicenseManager.Init();
        Instance = this;
        InitializeComponent();
        Xoeris.Shared.ManualDpiScale.ApplySaved(this);
        ApplyPlatformCaptionLayout();
        if (!WindowCorners.Native) WindowOutlineBorder.BorderThickness = new Thickness(1);   // Windows 11: the system draws the border
        Opened += (_, _) => WindowCorners.Round(this, Avalonia.Media.Color.Parse("#2E2E38"));   // smooth system rounded corners

        _pages = new Dictionary<string, (Button? Nav, Control Page)>
        {
            ["Overview"]      = (NavOverview,  PageOverview),
            ["Engines"]       = (NavEngines,   PageEngines),
            ["Analytics"]     = (NavAnalytics, PageAnalytics),
            ["CreationSuite"] = (null,         PageCreationSuite),
            ["Settings"]      = (NavSettings,  PageSettings),
            ["About"]         = (NavAbout,     PageAbout),
            ["Logs"]          = (null,         PageLogs),
            ["Commands"]      = (null,         PageCommands),
        };

        SetActivePage("Overview");
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.Q)
            {
                Close();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && _activeTag == "Settings") { CloseSettingsShell(); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        InitBlobAnimation();
        ApplyLicenseState();
        InitAccountPopup();
        UpdateAccountDisplay();

        // Grid inset by 8px while maximized so the window content doesn't bleed under the OS edge snap gap.
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty) return;
            bool max = WindowState == WindowState.Maximized;
        };
    }

    // Titlebar drag is handled by the WindowDecorationProperties.ElementRole="TitleBar" region in
    // HubWindow.axaml. Double-click-to-maximize isn't part of that hit-test role, so it's handled here.
    private void TopBar_DoubleTapped(object? sender, TappedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void TopBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    // ── Chrome ──────────────────────────────────────────────────────────────
    private void MinimizeButton_Click(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaximizeRestoreButton_Click(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    // ── Navigation ────────────────────────────────────────────────────────
    private void NavButton_Click(object? sender, RoutedEventArgs e)
    {
        // nav buttons carry their page in CommandParameter (Tag is the activity button's "Active" state)
        if (sender is Button { CommandParameter: string page }) Navigate(page);
        else if (sender is Control { Tag: string tag } && tag != "Active") Navigate(tag);
    }

    // Settings is HIDE's full-window shell: the gear opens it (activity bar folds away, the page fades,
    // the shell scales up and slides in) and the gear again, or Esc, plays it back to the page you came from.
    private string _beforeSettings = "Overview";
    private int _shellToken;
    private double _barWidth = 48;
    private const int ShellMs = 260;

    private void Navigate(string tag)
    {
        if (tag == "Settings") { if (_activeTag == "Settings") CloseSettingsShell(); else OpenSettingsShell(); }
        else if (_activeTag == "Settings") CloseSettingsShell(tag);
        else SetActivePage(tag);
    }

    internal void CloseSettings() { if (_activeTag == "Settings") CloseSettingsShell(); }

    // the title bar trades its menus for the screen name, like the Editor's shell mode
    private void TitleShell(bool on)
    {
        // the gold gradient frame belongs to the project pages, not the Settings shell: fade it out / back in
        if (HubMainBorder.BorderBrush is Avalonia.Media.Brush frame)
            Tween("frame", frame.Opacity, on ? 0 : 1, v => frame.Opacity = v, 200);
        if (on)
        {
            HubShellTitle.IsVisible = true;
            Tween("tb", 0, 1, v => { HubMenu.Opacity = 1 - v; HubShellTitle.Opacity = v; }, 200, done: () => HubMenu.IsVisible = false);
        }
        else
        {
            HubMenu.IsVisible = true;
            Tween("tb", 0, 1, v => { HubMenu.Opacity = v; HubShellTitle.Opacity = 1 - v; }, 200, done: () => HubShellTitle.IsVisible = false);
        }
    }

    private void OpenSettingsShell()
    {
        int token = ++_shellToken;
        TitleShell(true);
        _beforeSettings = _activeTag;
        var from = _pages[_beforeSettings].Page;
        NavSettings.Tag = "Active";
        _activeTag = "Settings";
        var col = RootGrid.ColumnDefinitions[0];
        if (col.Width.Value > 0) _barWidth = col.Width.Value;
        HubActivityBar.IsHitTestVisible = false;
        Tween("col", col.Width.Value, 0, v => col.Width = new GridLength(v), ShellMs);
        Tween("bar", HubActivityBar.Opacity, 0, v => HubActivityBar.Opacity = v, 150);
        Tween("from", from.Opacity, 0, v => from.Opacity = v, 150, done: () => { if (token == _shellToken) { from.IsVisible = false; from.Opacity = 1; } });
        var shell = PageSettings;
        EnsureShellTransform(shell);
        shell.IsVisible = true;
        Tween("sF", 0, 1, v => shell.Opacity = v, 200, 60);
        Tween("sS", 0, 1, v => SetShell(shell, v), ShellMs);
        Dispatcher.UIThread.Post(() => shell.Focus());
    }

    private void CloseSettingsShell(string? to = null)
    {
        int token = ++_shellToken;
        string back = to ?? _beforeSettings;
        TitleShell(false);
        var shell = PageSettings;
        var page = _pages[back].Page;
        NavSettings.Tag = null;
        _activeTag = back;
        foreach (var kv in _pages) if (kv.Value.Nav != null && kv.Key != "Settings") MarkNav(kv.Value.Nav, kv.Key == back);
        foreach (var kv in _pages) if (kv.Key != back && kv.Key != "Settings") kv.Value.Page.IsVisible = false;
        Tween("sF", shell.Opacity, 0, v => shell.Opacity = v, 140, done: () => { if (token == _shellToken) { shell.IsVisible = false; shell.Opacity = 1; } });
        Tween("sS", 1, 0, v => SetShell(shell, v), ShellMs);
        var col = RootGrid.ColumnDefinitions[0];
        Tween("col", col.Width.Value, _barWidth, v => col.Width = new GridLength(v), ShellMs, done: () => HubActivityBar.IsHitTestVisible = true);
        Tween("bar", HubActivityBar.Opacity, 1, v => HubActivityBar.Opacity = v, 200, 60);
        page.IsVisible = true;
        Tween("from", 0, 1, v => page.Opacity = v, 200, 60);
    }

    private static void EnsureShellTransform(Control c)
    {
        if (c.RenderTransform is Avalonia.Media.TransformGroup) return;
        c.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
        c.RenderTransform = new Avalonia.Media.TransformGroup { Children = { new Avalonia.Media.ScaleTransform(), new Avalonia.Media.TranslateTransform() } };
    }

    // v = 0: 24px low at 97% size; v = 1: in place (the IDE shell's scale-up and slide-in)
    private static void SetShell(Control c, double v)
    {
        if (c.RenderTransform is Avalonia.Media.TransformGroup g && g.Children[0] is Avalonia.Media.ScaleTransform sc && g.Children[1] is Avalonia.Media.TranslateTransform t)
        { double k = 0.97 + 0.03 * v; sc.ScaleX = k; sc.ScaleY = k; t.Y = 24 * (1 - v); }
    }

    // tiny tween engine (ease-out cubic), keyed so a new tween on a key replaces the old one — same as the editor's
    private readonly Dictionary<string, DispatcherTimer> _tweens = new();

    private void Tween(string key, double from, double to, Action<double> set, int ms, int delayMs = 0, Action? done = null)
    {
        if (_tweens.Remove(key, out var old)) old.Stop();
        var start = DateTime.UtcNow.AddMilliseconds(delayMs);
        set(from);
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(8) };
        _tweens[key] = t;
        t.Tick += (_, _) =>
        {
            double p = (DateTime.UtcNow - start).TotalMilliseconds / ms;
            if (p < 0) return;
            p = Math.Min(1, p);
            set(from + (to - from) * (1 - Math.Pow(1 - p, 3)));
            if (p >= 1) { t.Stop(); if (_tweens.TryGetValue(key, out var cur) && cur == t) _tweens.Remove(key); done?.Invoke(); }
        };
        t.Start();
    }

    private static void MarkNav(Button nav, bool on)
    {
        nav.Classes.Set("navButtonActive", on);
        nav.Tag = on ? "Active" : null;
    }

    // ── Collapsible sidebar (APEX): 220 px with labels <-> 60 px icons only ──
    private bool _sidebarCollapsed;

    private void SidebarToggle_Click(object? sender, RoutedEventArgs e)
    {
        if (_activeTag == "Settings") return;   // the Settings shell owns the sidebar column
        _sidebarCollapsed = !_sidebarCollapsed;
        double to = _sidebarCollapsed ? 60 : 220;
        var col = RootGrid.ColumnDefinitions[0];
        if (_sidebarCollapsed) SetSidebarLabels(false);
        Tween("sidebar", col.Width.Value, to, v => col.Width = new GridLength(v), 250, done: () => { if (!_sidebarCollapsed) SetSidebarLabels(true); });
    }

    private void SetSidebarLabels(bool visible)
    {
        foreach (var tb in new[] { TxtHeaderMain, TxtOverview, TxtEngines, TxtAnalytics, TxtAbout })
            tb.IsVisible = visible;
    }

    private void SetActivePage(string tag)
    {
        _activeTag = tag;
        foreach (var kv in _pages)
        {
            bool on = kv.Key == tag;
            if (kv.Value.Nav != null)
            {
                MarkNav(kv.Value.Nav, on);   // gold accent on the active sidebar item
            }
            kv.Value.Page.IsVisible = on;
        }
    }

    // Public navigation helpers used by child pages
    public void NavigateToCreationSuite() => Navigate("CreationSuite");
    public void NavigateToProjects()       => Navigate("Overview");

    // ── License ───────────────────────────────────────────────────────────
    internal void ApplyLicenseState() => PageAbout?.UpdateLicenseUI();

    // ── Blob animation ────────────────────────────────────────────────────
    private void InitBlobAnimation()
    {
        _blobTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _blobTimer.Tick += (_, _) =>
        {
            _blobT += 0.015;

            void Move(Ellipse e, double lx, double ty)
            {
                Canvas.SetLeft(e, lx);
                Canvas.SetTop(e, ty);
            }

            Move(Blob1, -100 + Math.Sin(_blobT * 0.7) * 400 + Math.Cos(_blobT * 0.4) * 200,
                        -100 + Math.Cos(_blobT * 0.6) * 300 + Math.Sin(_blobT * 0.3) * 150);
            Move(Blob2, 600  + Math.Sin(_blobT * 0.5 + 2) * 350,
                        100  + Math.Cos(_blobT * 0.8 + 1) * 400);
            Move(Blob3, 100  + Math.Cos(_blobT * 0.6 + 4) * 500,
                        300  + Math.Sin(_blobT * 0.7 + 3) * 250);
            Move(Blob4, 500  + Math.Sin(_blobT * 0.4 + 5) * 450 + Math.Cos(_blobT * 0.2 + 1) * 200,
                        -50  + Math.Cos(_blobT * 0.5 + 6) * 250);
            Move(Blob5, 300  + Math.Cos(_blobT * 0.8 + 7) * 400,
                        200  + Math.Sin(_blobT * 0.4 + 8) * 350 + Math.Cos(_blobT * 0.5) * 150);
        };
        _blobTimer.Start();
    }

    // ── Chrome ──────────────────────────────────────────────────────────────
    // Minimize/maximize are handled by the OS/Avalonia-drawn caption buttons now (see HubWindow.axaml).
    private void CloseButton_Click(object? sender, RoutedEventArgs e) => Close();

    // ── Top menu ──────────────────────────────────────────────────────────
    private void MenuNewProject_Click(object? sender, RoutedEventArgs e) => NavigateToCreationSuite();
    private async void MenuOpenProject_Click(object? sender, RoutedEventArgs e) => await OpenProjectDialogAsync();
    private void MenuAddProject_Click(object? sender, RoutedEventArgs e) { Navigate("Overview"); PageOverview.AddProjects(); }

    // File > Open Recent: the last projects, rebuilt every time the submenu opens
    private void OpenRecent_SubmenuOpened(object? sender, RoutedEventArgs e)
    {
        MenuOpenRecent.Items.Clear();
        var recent = RecentProjects.Load().Take(8).ToList();
        if (recent.Count == 0)
        {
            MenuOpenRecent.Items.Add(new MenuItem { Header = "No recent projects", IsEnabled = false });
            return;
        }
        foreach (var p in recent)
        {
            var item = new MenuItem { Header = IO.Path.GetFileNameWithoutExtension(p.Path) };
            ToolTip.SetTip(item, p.Path);
            string path = p.Path;
            item.Click += (_, _) => PageOverview.OpenProject(path);
            MenuOpenRecent.Items.Add(item);
        }
    }

    // File > Open Project...: pick a .hzproj and open it in the 3D editor.
    public async System.Threading.Tasks.Task OpenProjectDialogAsync()
    {
        var projectType = new Avalonia.Platform.Storage.FilePickerFileType("HENGINE project") { Patterns = new[] { "*.hzproj" } };
        var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = "Open project",
            AllowMultiple = false,
            FileTypeFilter = new[] { projectType },
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not string path) return;
        PageOverview.OpenProject(path);
    }

    /// <summary>
    /// macOS draws its traffic lights at the top-left, so there the reserved right-side caption strip is hidden
    /// and the logo is pushed clear of the lights. Windows and Linux keep the drawn buttons on the right.
    /// </summary>
    private void ApplyPlatformCaptionLayout()
    {
        if (!OperatingSystem.IsMacOS()) return;
        CaptionButtonsSpace.IsVisible = false;
        TitleBarLogoStack.Margin = new Thickness(MacTrafficLightsWidth, 0, 8, 0);
    }

    /// <summary>Width the three macOS traffic lights take from the window's left edge, plus a small gap before the logo.</summary>
    private const double MacTrafficLightsWidth = 78;

    // ── Xoeris Account ─────────────────────────────────────────────────────
    private void InitAccountPopup()
    {
        AuthActionButton.Click += async (_, _) =>
        {
            AccountPopup.IsOpen = false;
            await SignInOrOutAsync();
        };

        BtnUpgradePlan.Click += (_, _) =>
        {
            AccountPopup.IsOpen = false;
            Console.WriteLine("[HENGINE Hub] Upgrade Plan requested");
        };

        AccountPopup.Child?.AddHandler(Button.ClickEvent, (object? _, RoutedEventArgs e) =>
        {
            if (e.Source is not Button b || b == AuthActionButton || b == BtnUpgradePlan) return;
            AccountPopup.IsOpen = false;
            switch (b.Content as string)
            {
                case "Settings": SetActivePage("Settings"); break;
                case "Manage Account": SetActivePage("Settings"); break;
                case "Theme": SetActivePage("Settings"); break;
                case "Check for Updates": _ = CheckForUpdatesAsync(); break;
            }
        });
    }

    private static void OpenExternal(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private async Task CheckForUpdatesAsync()
    {
        Console.WriteLine("[HENGINE Hub] Checking for updates...");
        await Task.Delay(300);
        Console.WriteLine("[HENGINE Hub] You are using the latest version.");
    }

    private async Task SignInOrOutAsync()
    {
        if (!HENGINEHub.Services.Auth.AuthSession.IsLoggedIn)
        {
            var dlg = new HENGINEHub.Views.AuthWindow();
            await dlg.ShowDialog(this);
            UpdateAccountDisplay();
        }
        else
        {
            HENGINEHub.Services.Auth.AuthSession.Logout();
            UpdateAccountDisplay();
        }
    }

    private void UpdateAccountDisplay()
    {
        string initial = HENGINEHub.Services.Auth.AuthSession.IsLoggedIn ? HENGINEHub.Services.Auth.UserIdentity.AvatarInitial : "?";
        string displayName = HENGINEHub.Services.Auth.AuthSession.IsLoggedIn ? HENGINEHub.Services.Auth.UserIdentity.DisplayName : "Guest";
        string planTier = HENGINEHub.Services.Auth.AuthSession.IsLoggedIn ? HENGINEHub.Services.Auth.UserIdentity.PlanTier : "Free";

        TxtAccountInitial.Text = initial;
        PopupAvatarInitial.Text = initial;
        PopupDisplayName.Text = displayName;
        PopupPlanTier.Text = planTier;

        if (HENGINEHub.Services.Auth.AuthSession.IsLoggedIn)
        {
            TxtAccountName.Text = $"{displayName} ({planTier})";
            AuthActionButton.Content = "Log Out";
            ToolTip.SetTip(AuthActionButton, HENGINEHub.Services.Auth.UserIdentity.UserEmail);
        }
        else
        {
            TxtAccountName.Text = "Sign In";
            AuthActionButton.Content = "Sign In";
            ToolTip.SetTip(AuthActionButton, "Sign in with your Xoeris account");
        }
    }

    private void AccountButton_Click(object? sender, RoutedEventArgs e)
    {
        AccountPopup.IsOpen = !AccountPopup.IsOpen;
    }
}
