using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HENGINE.Core;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

/// <summary>
/// HENGINE Preferences, in HIDE's Settings design (Views/SettingsView.cs): identity + search +
/// grouped category list on the left, a page per category on the right (title, subtitle, one card of rows).
/// Changing a page slides the new one in. Shown full-window by ThreeDEditorWindow.Preferences.cs (Edit > Preferences).
/// Every row is a real setting (EngineSettings); nothing here is decorative.
/// </summary>
public sealed class PreferencesView : UserControl
{
    private static IBrush B(string c) => new SolidColorBrush(Color.Parse(c));
    private static readonly IBrush Bg = B("#181818");
    private static readonly IBrush Card = B("#1C1C22");
    private static readonly IBrush CardLine = B("#282832");
    private static readonly IBrush RowLine = B("#23232C");
    private static readonly IBrush Dim = B("#7E7E8C");
    private static readonly IBrush Field = B("#24242E");
    private static readonly IBrush FieldLine = B("#353545");
    private static readonly IBrush White = B("#FFFFFF");

    private sealed record Category(string Name, string Title, string? Subtitle, string Icon, Func<PreferencesView, List<Control>> Rows, string[] Keywords);

    private sealed class NavEntry
    {
        public required Category Cat; public required Border Box; public required Path Icon; public required TextBlock Label; public bool Selected;
    }

    // Stroke icons, 24x24.
    private const string IcInterface = "M3,5 H21 V16 H3 Z M8,20 H16 M12,16 V20";
    private const string IcViewport = "M12,3 L20,7.5 V16.5 L12,21 L4,16.5 V7.5 Z M4,7.5 L12,12 L20,7.5 M12,12 V21";
    private const string IcAetheris = "M12,2 L14.2,9.8 L22,12 L14.2,14.2 L12,22 L9.8,14.2 L2,12 L9.8,9.8 Z";
    private const string IcSystem = "M7,7 H17 V17 H7 Z M10,3 V7 M14,3 V7 M10,17 V21 M14,17 V21 M3,10 H7 M3,14 H7 M17,10 H21 M17,14 H21";
    private const string IcInput = "M3,7 H21 V17 H3 Z M6,10 H7 M10,10 H11 M14,10 H15 M18,10 H19 M7,14 H17";
    private const string IcNav = "M12,3 A9,9 0 1 0 12,21 A9,9 0 1 0 12,3 M12,7 L14.5,12.5 L12,11.5 L9.5,12.5 Z";
    private const string IcPaths = "M3,6 H10 L12,8 H21 V19 H3 Z";
    private const string IcAbout = "M12,3 A9,9 0 1 1 11.99,3 Z M12,11 V17 M12,7.5 V8";

    private static readonly Category[][] Groups =
    {
        new[]
        {
            new Category("Interface", "Interface", "Startup, the Hub and the editor console.", IcInterface, v => v.InterfaceRows(), new[] { "splash", "banner", "console", "scroll" }),
            new Category("Viewport", "Viewport", "How the 3D view starts and renders.", IcViewport, v => v.ViewportRows(), new[] { "shading", "solid", "rendered", "scale", "resolution", "snap", "grid", "hdri", "world", "environment" }),
        },
        new[]
        {
            new Category("Aetheris", "Aetheris Render Devices", "The devices Aetheris, HENGINE's path tracer, renders with (Rendered view and F12).", IcAetheris, v => IsVolcane ? v.VolcaneRows() : v.AetherisRows(), new[] { "cuda", "optix", "hip", "oneapi", "gpu", "cpu", "render", "device", "volcane", "lod", "nanite" }),
            new Category("System", "System", "Display graphics and script behaviour.", IcSystem, v => v.SystemRows(), new[] { "opengl", "backend", "display", "engine", "scripts", "hot reload" }),
            new Category("Input", "Input", "Keyboard, mouse and tablet behaviour.", IcInput, v => v.InputRows(), new[] { "input", "keyboard", "numpad", "emulate", "views", "camera", "front", "top", "mouse", "tablet", "touchpad", "drag", "threshold", "scroll", "numeric" }),
            new Category("Navigation", "Navigation", "Orbit, zoom and walk navigation.", IcNav, v => v.NavigationRows(), new[] { "navigation", "orbit", "pan", "zoom", "walk", "fly", "trackball", "turntable", "sensitivity", "gravity", "smooth" }),
        },
        new[]
        {
            new Category("Paths", "File Paths", "Saving, auto save, and where HENGINE keeps and suggests files.", IcPaths, v => v.PathRows(), new[] { "save", "auto", "autosave", "minutes", "backup", "project", "folder", "location", "settings" }),
        },
        new[]
        {
            new Category("About", "About HENGINE", null, IcAbout, v => v.AboutRows(), new[] { "version", "update", "changelog" }),
        },
    };

    private readonly List<NavEntry> _entries = new();
    private readonly List<Control> _separators = new();
    private readonly ContentControl _page = new();
    private readonly ScrollViewer _pane;
    private NavEntry? _current;

    // Project mode: the same viewer shows Project Settings, stored in the project (EditorProject.Settings)
    private readonly EditorProject.ProjectSettingsData? _proj;
    private readonly Action<string>? _projChanged;
    private readonly Category[][] _groups;

    // The Hub only has what it can act on: interface, file paths, about (no viewport / render devices / input).
    private static readonly Category[][] HubGroups = Groups.Select(g => g.Where(c => c.Name is "Interface" or "Paths" or "About").ToArray()).Where(g => g.Length > 0).ToArray();

    private static readonly Category[][] ProjectGroups =
    {
        new[]
        {
            new Category("Project", "Project", "This project's name, file and notes.", IcAbout, v => v.ProjectInfoRows(), new[] { "name", "file", "description", "notes" }),
        },
        new[]
        {
            new Category("Render", "Render", "The render engine and Rendered view for this project. \"Preferences\" follows your global choice.", IcAetheris, v => v.ProjectRenderRows(), new[] { "engine", "aetheris", "volcane", "resolution", "rendered" }),
            new Category("World", "World", "The world light for this project: its own HDRI, the physical sky, or whatever Preferences uses.", IcViewport, v => v.ProjectWorldRows(), new[] { "hdri", "sky", "world", "environment" }),
        },
    };

    private readonly string _projectName = "";

    // No arguments: Preferences. With a project: that project's Project Settings (changed = the editor marks it edited).
    public PreferencesView(EditorProject.ProjectSettingsData? project = null, string projectName = "", Action<string>? changed = null, bool hubOnly = false)
    {
        _proj = project; _projChanged = changed; _projectName = projectName;
        _groups = project != null ? ProjectGroups : hubOnly ? HubGroups : Groups;
        Background = Bg;

        // ── left: identity, search, categories ──
        var nav = new StackPanel { Margin = new Thickness(0, 2, 0, 12) };
        var badge = new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(8), Background = B("#2A2A38"), BorderBrush = B("#3A3A4C"), BorderThickness = new Thickness(1),
            Child = new TextBlock { Text = LicenseManager.IsPro ? "P" : "?", FontSize = 16, FontWeight = FontWeight.Bold, Foreground = B("#FFC94A"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var who = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        who.Children.Add(new TextBlock { Text = project != null ? projectName : "HENGINE", FontWeight = FontWeight.SemiBold, FontSize = 13, Foreground = White, TextTrimming = TextTrimming.CharacterEllipsis });
        who.Children.Add(new TextBlock { Text = project != null ? "Project Settings" : LicenseManager.IsPro ? "Pro" : "Free", FontSize = 11, Foreground = Dim, Margin = new Thickness(0, 2, 0, 0) });
        var identity = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(16, 16, 16, 8) };
        identity.Children.Add(badge);
        Grid.SetColumn(who, 1); identity.Children.Add(who);

        var search = new TextBox
        {
            Watermark = "Ctrl+F to search", Height = 30, MinHeight = 0, Padding = new Thickness(10, 0), FontSize = 12, Foreground = B("#DDDDDD"), CaretBrush = B("#FFC94A"),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), VerticalContentAlignment = VerticalAlignment.Center,
        };
        search.TextChanged += (_, _) => FilterNav(search.Text ?? "");
        var searchBox = new Border { Margin = new Thickness(12, 8), Background = B("#1D1D23"), CornerRadius = new CornerRadius(6), BorderBrush = B("#282832"), BorderThickness = new Thickness(1), Child = search };
        KeyDown += (_, e) => { if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control) { search.Focus(); e.Handled = true; } };

        for (int g = 0; g < _groups.Length; g++)
        {
            if (g > 0)
            {
                var sep = new Border { Height = 1, Background = B("#222228"), Margin = new Thickness(14, 6) };
                _separators.Add(sep); nav.Children.Add(sep);
            }
            foreach (var cat in _groups[g]) nav.Children.Add(NavItem(cat).Box);
        }

        var left = new DockPanel { Width = 240 };
        DockPanel.SetDock(identity, Dock.Top); left.Children.Add(identity);
        DockPanel.SetDock(searchBox, Dock.Top); left.Children.Add(searchBox);
        left.Children.Add(new ScrollViewer { Content = nav, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });

        // ── right: the page ──
        _page.RenderTransform = new TranslateTransform();
        _pane = new ScrollViewer { Background = Bg, Padding = new Thickness(40, 32, 48, 40), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _page };

        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        root.Children.Add(new Border { Background = Bg, Child = left });   // IDE: the sidebar shares the page colour, no divider
        Grid.SetColumn(_pane, 1); root.Children.Add(_pane);
        Content = root;

        Choose(_entries[0], animate: false);
    }

    // ── navigation ──
    private NavEntry NavItem(Category cat)
    {
        var icon = new Path { Data = Geometry.Parse(cat.Icon), Stroke = B("#7E7E8C"), StrokeThickness = 1.7, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
                              Width = 15, Height = 15, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock { Text = cat.Name == "Aetheris" ? EngineName : cat.Title, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = B("#9E9EA8") };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        grid.Children.Add(icon);
        Grid.SetColumn(label, 1); grid.Children.Add(label);
        var box = new Border { Background = Brushes.Transparent, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 7), Margin = new Thickness(8, 1), Cursor = new Cursor(StandardCursorType.Hand), Child = grid };
        var entry = new NavEntry { Cat = cat, Box = box, Icon = icon, Label = label };
        box.PointerEntered += (_, _) => Paint(entry, true);
        box.PointerExited += (_, _) => Paint(entry, false);
        box.PointerPressed += (_, _) => Choose(entry, animate: true);
        _entries.Add(entry);
        if (cat.Name == "Aetheris")
        {
            // the render-engine section follows Viewport > Render engine (Aetheris / Volcane)
            Action<string?> onEngine = key =>
            {
                if (key is not null && key != EngineSettings.RenderEngine) return;
                Dispatcher.UIThread.Post(() => { label.Text = EngineName; if (_current == entry) _page.Content = BuildPage(cat); });
            };
            EngineSettings.Changed += onEngine;
            DetachedFromVisualTree += (_, _) => EngineSettings.Changed -= onEngine;
        }
        return entry;
    }

    private static void Paint(NavEntry e, bool hover)
    {
        if (e.Selected)
        {
            e.Box.Background = B("#25252D"); e.Label.Foreground = White; e.Label.FontWeight = FontWeight.SemiBold; e.Icon.Stroke = White;
            return;
        }
        e.Box.Background = hover ? B("#1F1F24") : Brushes.Transparent;
        e.Label.Foreground = hover ? B("#E0E0E8") : B("#9E9EA8"); e.Label.FontWeight = FontWeight.Normal;
        e.Icon.Stroke = hover ? B("#B0B0C0") : B("#7E7E8C");
    }

    private void Choose(NavEntry entry, bool animate)
    {
        if (_current == entry) return;
        int dir = _current == null ? 1 : Math.Sign(_entries.IndexOf(entry) - _entries.IndexOf(_current));
        if (_current != null) { _current.Selected = false; Paint(_current, false); }
        _current = entry; entry.Selected = true; Paint(entry, false);
        _page.Content = BuildPage(entry.Cat);   // rebuilt each time so values are always current
        _pane.Offset = default;
        if (animate) SlideIn(dir == 0 ? 1 : dir);
    }

    // The page slides up (or down, going back up the list) and fades in: the IDE shell's motion, per page.
    private void SlideIn(int dir)
    {
        var tt = (TranslateTransform)_page.RenderTransform!;
        var start = DateTime.UtcNow;
        const double ms = 220;
        _page.Opacity = 0; tt.Y = 18 * dir;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(8) };
        timer.Tick += (_, _) =>
        {
            double t = Math.Min(1, (DateTime.UtcNow - start).TotalMilliseconds / ms);
            double e = 1 - Math.Pow(1 - t, 3);   // ease-out cubic
            _page.Opacity = e; tt.Y = 18 * dir * (1 - e);
            if (t >= 1) timer.Stop();
        };
        timer.Start();
    }

    private void FilterNav(string q)
    {
        q = q.Trim();
        foreach (var e in _entries)
            e.Box.IsVisible = q.Length == 0 || e.Cat.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                              || e.Cat.Keywords.Any(k => k.Contains(q, StringComparison.OrdinalIgnoreCase) || q.Contains(k, StringComparison.OrdinalIgnoreCase));
        foreach (var s in _separators) s.IsVisible = q.Length == 0;
        var first = _entries.FirstOrDefault(e => e.Box.IsVisible);
        if (first != null && _current != null && !_current.Box.IsVisible) Choose(first, animate: true);
    }

    public void Select(string name)
    {
        var e = _entries.FirstOrDefault(x => x.Cat.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (e != null) Choose(e, animate: true);
    }

    // ── page + rows ──
    private Control BuildPage(Category cat)
    {
        var stack = new StackPanel { MaxWidth = 900, HorizontalAlignment = HorizontalAlignment.Left };
        string title = cat.Title; string? subtitle = cat.Subtitle;
        if (cat.Name == "Aetheris" && IsVolcane)
        {
            title = "Volcane Render Devices";
            subtitle = "The devices Volcane, HENGINE's cluster-LOD path tracer, renders with (Rendered view and F12), and its level-of-detail settings.";
        }
        stack.Children.Add(new TextBlock { Text = title, FontSize = 22, FontWeight = FontWeight.Bold, Foreground = White, Margin = new Thickness(0, 0, 0, subtitle != null ? 6 : 22) });
        if (subtitle != null) stack.Children.Add(new TextBlock { Text = subtitle, Foreground = Dim, FontSize = 12, Margin = new Thickness(0, 0, 0, 22), TextWrapping = TextWrapping.Wrap });
        var card = new StackPanel();
        var rows = cat.Rows(this);
        for (int i = 0; i < rows.Count; i++)
        {
            if (i > 0) card.Children.Add(new Border { Height = 1, Background = RowLine });
            card.Children.Add(rows[i]);
        }
        stack.Children.Add(new Border { Background = Card, BorderBrush = CardLine, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = card });
        return stack;
    }

    private static Control Row(string label, string? help, Control? control)
    {
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 20, 0) };
        text.Children.Add(new TextBlock { Text = label, FontSize = 13, Foreground = B("#CCCCCC"), TextWrapping = TextWrapping.Wrap });
        if (help != null) text.Children.Add(new TextBlock { Text = help, Foreground = Dim, FontSize = 11.5, TextWrapping = TextWrapping.Wrap });
        var g = new Grid { Margin = new Thickness(18, 12), ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        g.Children.Add(text);
        if (control != null) { control.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(control, 1); g.Children.Add(control); }
        return g;
    }

    private static Control BoolRow(string label, string? help, string key, bool fallback)
    {
        var t = new ToggleSwitch { IsChecked = EngineSettings.GetBool(key, fallback), OnContent = null, OffContent = null, MinWidth = 0 };
        t.IsCheckedChanged += (_, _) => EngineSettings.Set(key, t.IsChecked == true);
        return Row(label, help, t);
    }

    private static Control ChoiceRow(string label, string? help, string key, string fallback, (string Id, string Label, bool Enabled)[] options,
                                     Func<string, System.Threading.Tasks.Task<bool>>? confirm = null)
    {
        var c = new ComboBox { Width = 220, Background = Field, BorderBrush = FieldLine };
        foreach (var o in options) c.Items.Add(new ComboBoxItem { Content = o.Label, Tag = o.Id, IsEnabled = o.Enabled });
        string cur = EngineSettings.GetString(key, fallback);
        c.SelectedItem = c.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == cur) ?? c.Items[0];
        object? last = c.SelectedItem;
        bool reverting = false;
        c.SelectionChanged += async (_, _) =>
        {
            if (reverting || c.SelectedItem is not ComboBoxItem { Tag: string id }) return;
            if (confirm != null && !await confirm(id)) { reverting = true; c.SelectedItem = last; reverting = false; return; }   // declined: back to the old choice
            last = c.SelectedItem;
            EngineSettings.Set(key, id);
        };
        return Row(label, help, c);
    }

    // Radiance .hdr picked here lights Aetheris / Volcane instead of the physical sky and sun
    private Control HdriRow()
    {
        var box = new TextBox { Text = EngineSettings.GetString(EngineSettings.WorldHdri, ""), Watermark = "Physical sky", Width = 220,
                                Background = Field, BorderBrush = FieldLine, MinHeight = 0, Padding = new Thickness(8, 5), IsReadOnly = true };
        var browse = new Button { Content = "Browse", Padding = new Thickness(12, 5), Margin = new Thickness(8, 0, 0, 0) };
        var clear = new Button { Content = "Clear", Padding = new Thickness(12, 5), Margin = new Thickness(6, 0, 0, 0) };
        browse.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not { } top) return;
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "World HDRI", AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType("Radiance HDR") { Patterns = new[] { "*.hdr" } } },
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is string p) { box.Text = p; EngineSettings.Set(EngineSettings.WorldHdri, p); }
        };
        clear.Click += (_, _) => { box.Text = ""; EngineSettings.Set(EngineSettings.WorldHdri, ""); };
        return Row("World HDRI", "An equirectangular Radiance .hdr lights the Rendered view and F12 instead of the sky and sun.",
                   new StackPanel { Orientation = Orientation.Horizontal, Children = { box, browse, clear } });
    }

    private static Control NumberRow(string label, string? help, string key, double fallback, double min, double max, double step, string? format = null)
    {
        var n = new NumericUpDown { Minimum = (decimal)min, Maximum = (decimal)max, Increment = (decimal)step, Width = 130,
                                    Value = (decimal)Math.Clamp(EngineSettings.GetDouble(key, fallback), min, max),
                                    FormatString = format ?? (step < 1 ? "0.00" : "0"), Background = Field, BorderBrush = FieldLine };
        n.ValueChanged += (_, _) => { if (n.Value is decimal v) EngineSettings.Set(key, (double)v); };
        return Row(label, help, n);
    }

    private static CheckBox BoundCheck(string content, string key, bool fallback)
    {
        var c = new CheckBox { Content = content, IsChecked = EngineSettings.GetBool(key, fallback), Foreground = B("#CCCCCC"), FontSize = 13 };
        c.IsCheckedChanged += (_, _) => EngineSettings.Set(key, c.IsChecked == true);
        return c;
    }

    // Blender-style collapsible section inside the page card: a header row plus its own
    // divider-separated rows. Returns one control, so the page puts dividers between sections.
    private static Control Section(string title, List<Control> rows, bool expanded)
    {
        var chev = Glyph.Icon(expanded ? "chevron_down" : "chevron_right", 11, B("#FFC94A"));
        chev.Margin = new Thickness(0, 0, 5, 0);
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(18, 12) };
        head.Children.Add(chev);
        head.Children.Add(new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeight.SemiBold,
                                          Foreground = White, VerticalAlignment = VerticalAlignment.Center });
        var body = new StackPanel { IsVisible = expanded };
        for (int i = 0; i < rows.Count; i++)
        {
            if (i > 0) body.Children.Add(new Border { Height = 1, Background = RowLine, Margin = new Thickness(18, 0) });
            body.Children.Add(rows[i]);
        }
        var hit = new Border { Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), Child = head };
        hit.PointerPressed += (_, _) => { body.IsVisible = !body.IsVisible; chev.Source = Glyph.Icon(body.IsVisible ? "chevron_down" : "chevron_right").Source; };
        var wrap = new StackPanel();
        wrap.Children.Add(hit);
        wrap.Children.Add(body);
        return wrap;
    }

    // Blender-style segmented switch (Orbit Method, View Navigation): one shared EngineSettings string key.
    private static Control SegmentRow(string label, string? help, string key, string fallback, (string Id, string Label)[] options)
    {
        var grid = new UniformGrid { Rows = 1, Width = 300 };
        var bar = new Border { CornerRadius = new CornerRadius(6), ClipToBounds = true, BorderBrush = FieldLine, BorderThickness = new Thickness(1), Child = grid };
        void Refresh()
        {
            grid.Children.Clear();
            for (int i = 0; i < options.Length; i++)
            {
                var (id, text) = options[i];
                bool on = EngineSettings.GetString(key, fallback) == id;
                var b = new Border
                {
                    Background = on ? B("#4A7FD4") : B("#24242E"), Padding = new Thickness(0, 7),
                    Cursor = on ? Cursor.Default : new Cursor(StandardCursorType.Hand),
                    BorderBrush = B("#15151A"), BorderThickness = new Thickness(i == 0 ? 0 : 1, 0, 0, 0),
                    Child = new TextBlock { Text = text, HorizontalAlignment = HorizontalAlignment.Center, FontSize = 12.5,
                                            FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal,
                                            Foreground = on ? White : B("#DDDDDD") },
                };
                if (!on)
                {
                    b.PointerEntered += (_, _) => b.Background = B("#2D3139");
                    b.PointerExited += (_, _) => b.Background = B("#24242E");
                    b.PointerPressed += (_, _) => { EngineSettings.Set(key, id); Refresh(); };
                }
                grid.Children.Add(b);
            }
        }
        Refresh();
        return Row(label, help, bar);
    }

    // Blender-style slider with a live value readout, bound to one EngineSettings double key.
    private static Control SliderRow(string label, string? help, string key, double fallback, double min, double max, double step, string format)
    {
        int dec = step >= 1 ? 0 : step >= 0.1 ? 1 : step >= 0.01 ? 2 : 3;
        var s = new Slider { Minimum = min, Maximum = max, Width = 220, TickFrequency = step, IsSnapToTickEnabled = true,
                             Value = Math.Clamp(EngineSettings.GetDouble(key, fallback), min, max) };
        var t = new TextBlock { Width = 64, Foreground = B("#DDDDDD"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                                TextAlignment = TextAlignment.Right, Text = s.Value.ToString(format) };
        s.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            t.Text = s.Value.ToString(format);
            EngineSettings.Set(key, Math.Round(s.Value, dec));
        };
        return Row(label, help, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { s, t } });
    }

    private static Control Note(string text) =>
        new TextBlock { Text = text, Foreground = Dim, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(18, 12) };

    // ── categories ──

    // Interface language (saved by Loc, shared by the Hub and the editor).
    private static Control LanguageRow()
    {
        var c = new ComboBox { Width = 220, Background = Field, BorderBrush = FieldLine };
        foreach (var l in Loc.Languages) c.Items.Add(new ComboBoxItem { Content = l.Name, Tag = l.Code });
        c.SelectedItem = c.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == Loc.Current) ?? c.Items[0];
        c.SelectionChanged += (_, _) => { if (c.SelectedItem is ComboBoxItem { Tag: string code } && code != Loc.Current) Loc.Set(code); };
        return Row(Loc.T("language.title"), Loc.T("language.desc"), c);
    }

    private List<Control> InterfaceRows() => new()
    {
        Row("Blur style", "Material of menus, popups and dialogs.", Xoeris.Shared.GlassBlur.Picker()),
        LanguageRow(),
        BoolRow("Console auto-scroll", "Keep the console scrolled to the newest line.", EngineSettings.LogAutoScroll, true),
        new Xoeris.Shared.DpiSettingsSection(),
    };

    private List<Control> ViewportRows()
    {
        var scale = new Slider { Minimum = 10, Maximum = 100, Width = 220, TickFrequency = 5, IsSnapToTickEnabled = true,
                                 Value = Math.Round(EngineSettings.GetDouble(EngineSettings.AetherisViewportScale, 0.75) * 100) };
        var pct = new TextBlock { Width = 44, Foreground = B("#DDDDDD"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right, Text = $"{scale.Value:0}%" };
        scale.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            pct.Text = $"{scale.Value:0}%";
            EngineSettings.Set(EngineSettings.AetherisViewportScale, Math.Round(scale.Value) / 100.0);
        };
        var scaleBox = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { scale, pct } };
        return new()
        {
            ChoiceRow("Render engine", "The path tracer used for Rendered view and F12 offline renders.", EngineSettings.RenderEngine, "aetheris",
                      new[] { ("aetheris", "Aetheris", true), ("volcane", "Volcane", true) }),
            ChoiceRow("New project shading", "The viewport mode a new project opens in. Saved projects keep their own.", EngineSettings.NewProjectShading, "shaded",
                      new[] { ("solid", "Solid", true), ("shaded", "Shaded", true), ("material", "Material", true), ("rendered", "Rendered", true) },
                      ConfirmRenderedDefault),
            Row("Rendered view resolution", "Aetheris / Volcane traces the Rendered view at this share of the viewport size. Lower is faster and less noisy.", scaleBox),
            HdriRow(),
            NumberRow("World HDRI strength", "Brightness of the HDRI light.", EngineSettings.WorldHdriStrength, 1.0, 0, 20, 0.1),
            NumberRow("World HDRI rotation", "Turns the HDRI around the up axis (degrees).", EngineSettings.WorldHdriRotation, 0, -180, 180, 5),
            BoolRow("Always snap transforms", "Move / rotate / scale in steps. Holding Ctrl while dragging flips this, like Blender.", EngineSettings.SnapAlways, false),
            NumberRow("Snap: move step", "Grid step in metres.", EngineSettings.SnapMove, 1.0, 0.01, 100, 0.05),
            NumberRow("Snap: rotate step", "Degrees per step.", EngineSettings.SnapRotate, 15, 1, 90, 1),
            NumberRow("Snap: scale step", "Scale factor per step.", EngineSettings.SnapScale, 0.1, 0.01, 1, 0.01),
            BoolRow("Warn before saving or exiting in Rendered", "Rendered keeps the GPU / CPU busy from the moment a project opens.", EngineSettings.WarnRenderedSave, true),
        };
    }

    private static bool IsVolcane => EngineSettings.GetString(EngineSettings.RenderEngine, "aetheris") == "volcane";
    private static string EngineName => IsVolcane ? "Volcane" : "Aetheris";

    // Volcane: the same device card as Aetheris (one shared device choice), plus its cluster-LOD settings.
    private List<Control> VolcaneRows()
    {
        var rows = AetherisRows();
        var bias = new Slider { Minimum = 0.1, Maximum = 4, Width = 220, TickFrequency = 0.1, IsSnapToTickEnabled = true,
                                Value = EngineSettings.GetDouble(EngineSettings.VolcaneLodBias, 0.5) };
        var biasText = new TextBlock { Width = 44, Foreground = B("#DDDDDD"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right, Text = $"{bias.Value:0.0}" };
        bias.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            biasText.Text = $"{bias.Value:0.0}";
            EngineSettings.Set(EngineSettings.VolcaneLodBias, Math.Round(bias.Value, 1));
        };

        rows.Add(Row("Level of detail bias", "How coarse a cluster level Volcane may use for distant geometry. Higher is faster; lower keeps more detail.",
                     new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { bias, biasText } }));
        rows.Add(BoolRow("Show LOD levels", "Colour the Rendered view by the cluster level each pixel used (green = finest, red = coarsest).", EngineSettings.VolcaneDebugLod, false));
        return rows;
    }

    // Blender's "Cycles Render Devices": a backend bar, then the devices that backend renders with.
    private List<Control> AetherisRows()
    {
        var host = new StackPanel { Margin = new Thickness(18, 14), Spacing = 10 };
        var barGrid = new UniformGrid { Rows = 1 };
        var bar = new Border { CornerRadius = new CornerRadius(6), ClipToBounds = true, BorderBrush = FieldLine, BorderThickness = new Thickness(1), Child = barGrid };
        var list = new StackPanel { Spacing = 6 };
        var listBox = new Border { Background = B("#15151A"), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10), Child = list };
        var note = new TextBlock { Foreground = Dim, FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
        var active = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };

        Control DeviceLine(string name, bool on)
        {
            var dot = new Ellipse { Width = 8, Height = 8, Fill = on ? B("#2EE56B") : B("#4A4A55"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 10, 0) };
            var t = new TextBlock { Text = name, FontSize = 12.5, Foreground = on ? B("#EEEEEE") : B("#8A8A96"), VerticalAlignment = VerticalAlignment.Center };
            return new StackPanel { Orientation = Orientation.Horizontal, Children = { dot, t } };
        }

        void ShowActive()
        {
            string info = RenderDevices.ActiveInfo;
            active.IsVisible = info.Length > 0;
            bool fellBack = info.StartsWith("CPU (", StringComparison.Ordinal);
            // on the integrated GPU while a dedicated one exists: the High performance mark applies from the next engine start
            var dedicated = RenderDevices.All.FirstOrDefault(d => d.Vendor is RenderDevices.Vendor.Nvidia or RenderDevices.Vendor.Amd);
            bool onIntegrated = !fellBack && RenderDevices.Backend == "gpu" && dedicated != null
                                && info.Contains("Intel", StringComparison.OrdinalIgnoreCase) && dedicated.Vendor != RenderDevices.Vendor.Intel;
            active.Foreground = fellBack || onIntegrated ? B("#FF9F5A") : B("#CFCFD8");
            active.Text = "Rendering on: " + info + (onIntegrated ? $"  ·  Close and reopen the editor to render on {dedicated!.Name}." : "");
        }

        void Refresh()
        {
            string cur = RenderDevices.Backend;
            if (!RenderDevices.Implemented(cur)) cur = "none";
            barGrid.Children.Clear();
            foreach (var (id, text) in RenderDevices.Backends)
            {
                bool usable = RenderDevices.Implemented(id) && (id == "none" || RenderDevices.HasGpuFor(id));
                bool on = id == cur;
                var b = new Border
                {
                    Background = on ? B("#FFC94A") : B("#24242E"), Padding = new Thickness(0, 7), Cursor = usable ? new Cursor(StandardCursorType.Hand) : Cursor.Default,
                    BorderBrush = B("#15151A"), BorderThickness = new Thickness(id == "none" ? 0 : 1, 0, 0, 0), Opacity = usable ? 1 : 0.45,
                    Child = new TextBlock { Text = text, HorizontalAlignment = HorizontalAlignment.Center, FontSize = 12.5, FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal, Foreground = on ? B("#141418") : B("#DDDDDD") },
                };
                ToolTip.SetTip(b, !RenderDevices.Implemented(id)
                    ? $"{EngineName} has no native {text} kernel yet. GPU Compute runs {EngineName} on {(RenderDevices.HasGpuFor(id) ? "this" : "any")} GPU."
                    : !usable ? "No GPU found in this computer" : null);
                if (usable && !on)
                {
                    b.PointerEntered += (_, _) => b.Background = B("#2D3139");
                    b.PointerExited += (_, _) => b.Background = B("#24242E");
                    b.PointerPressed += (_, _) => { RenderDevices.Backend = id; RenderDevices.ActiveInfo = ""; Refresh(); };
                }
                barGrid.Children.Add(b);
            }

            list.Children.Clear();
            var cpu = RenderDevices.All.LastOrDefault(d => d.Vendor == RenderDevices.Vendor.Cpu)?.Name ?? "CPU";
            var gpus = RenderDevices.For("gpu").Select(d => d.Name).ToList();
            if (cur == "none")
            {
                list.Children.Add(DeviceLine(cpu, true));
                foreach (var g in gpus) list.Children.Add(DeviceLine(g, false));
                note.Text = $"None: {EngineName} traces on the CPU with every core but one, so the editor stays responsive.";
            }
            else
            {
                foreach (var g in gpus) list.Children.Add(DeviceLine(g, true));
                list.Children.Add(DeviceLine(cpu, false));
                note.Text = $"GPU Compute: {EngineName} runs as an OpenGL 4.3 compute shader on the graphics card driving the viewport; the image matches "
                          + "the CPU's. On laptops with two GPUs, HENGINE marks its engine (HENGINECore.exe) as High performance in Windows "
                          + "(Settings > System > Display > Graphics) so the dedicated GPU renders; that applies from the next time the editor opens. "
                          + $"If the GPU can't start, {EngineName} falls back to the CPU and says why.";
            }
            ShowActive();
        }

        Action onActive = () => Dispatcher.UIThread.Post(ShowActive);
        RenderDevices.ActiveChanged += onActive;
        host.DetachedFromVisualTree += (_, _) => RenderDevices.ActiveChanged -= onActive;   // the page is rebuilt on every visit
        Refresh();
        host.Children.Add(bar);
        host.Children.Add(listBox);
        host.Children.Add(active);
        host.Children.Add(note);
        return new() { host };
    }

    // ── Project Settings rows ──
    private void ProjChanged(string label) => _projChanged?.Invoke(label);

    private Control ProjChoice(string label, string? help, string current, (string Id, string Label)[] options, Action<string> set)
    {
        var c = new ComboBox { Width = 220, Background = Field, BorderBrush = FieldLine };
        foreach (var o in options) c.Items.Add(new ComboBoxItem { Content = o.Label, Tag = o.Id });
        c.SelectedItem = c.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == current) ?? c.Items[0];
        c.SelectionChanged += (_, _) => { if (c.SelectedItem is ComboBoxItem { Tag: string id }) { set(id); ProjChanged(label); } };
        return Row(label, help, c);
    }

    private Control ProjNumber(string label, string? help, double value, double min, double max, double step, Action<double> set)
    {
        var n = new NumericUpDown { Minimum = (decimal)min, Maximum = (decimal)max, Increment = (decimal)step, Width = 130,
                                    Value = (decimal)Math.Clamp(value, min, max), FormatString = step < 1 ? "0.00" : "0", Background = Field, BorderBrush = FieldLine };
        n.ValueChanged += (_, _) => { if (n.Value is decimal v) { set((double)v); ProjChanged(label); } };
        return Row(label, help, n);
    }

    private List<Control> ProjectInfoRows()
    {
        var p = _proj!;
        var desc = new TextBox { Text = p.Description, Width = 300, Height = 70, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                                 Background = Field, BorderBrush = FieldLine, Padding = new Thickness(8, 5) };
        desc.LostFocus += (_, _) => { if ((desc.Text ?? "") != p.Description) { p.Description = desc.Text ?? ""; ProjChanged("Project description"); } };
        return new()
        {
            Row("Name", "The project file's name. Save As renames it.", new TextBlock { Text = _projectName, Foreground = B("#DDDDDD"), FontSize = 12.5 }),
            Row("Description", "Notes kept inside the project file.", desc),
            Note("Project Settings are saved with the project and override Preferences only for this project. Preferences (title bar icon) stay the defaults for every project."),
        };
    }

    private List<Control> ProjectRenderRows()
    {
        var p = _proj!;
        string pref = EngineSettings.GetString(EngineSettings.RenderEngine, "aetheris") == "volcane" ? "Volcane" : "Aetheris";
        double prefScale = Math.Round(EngineSettings.GetDouble(EngineSettings.AetherisViewportScale, 0.75) * 100);
        return new()
        {
            ProjChoice("Render engine", "The path tracer for this project's Rendered view and F12.", p.RenderEngine,
                       new[] { ("", $"Preferences ({pref})"), ("aetheris", "Aetheris"), ("volcane", "Volcane") }, v => p.RenderEngine = v),
            ProjChoice("Rendered view resolution", "Share of the viewport the Rendered view traces at, for this project.",
                       p.RenderScale is double rs ? ((int)Math.Round(rs * 100)).ToString() : "",
                       new[] { ("", $"Preferences ({prefScale:0}%)"), ("25", "25%"), ("50", "50%"), ("75", "75%"), ("100", "100%") },
                       v => p.RenderScale = v.Length == 0 ? null : int.Parse(v) / 100.0),
        };
    }

    private List<Control> ProjectWorldRows()
    {
        var p = _proj!;
        var box = new TextBox { Text = p.Hdri is "" or "sky" ? "" : p.Hdri, Watermark = "No HDRI file", Width = 220, IsReadOnly = true,
                                Background = Field, BorderBrush = FieldLine, MinHeight = 0, Padding = new Thickness(8, 5) };
        var browse = new Button { Content = "Browse", Padding = new Thickness(12, 5), Margin = new Thickness(8, 0, 0, 0) };
        browse.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not { } top) return;
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Project HDRI", AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType("Radiance HDR") { Patterns = new[] { "*.hdr" } } },
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is string path) { box.Text = path; p.Hdri = path; ProjChanged("Project HDRI"); }
        };
        return new()
        {
            ProjChoice("World", "What lights this project.", p.Hdri is "" ? "" : p.Hdri == "sky" ? "sky" : "hdri",
                       new[] { ("", "Preferences (World HDRI setting)"), ("sky", "Physical sky + sun"), ("hdri", "This project's HDRI") },
                       v => p.Hdri = v == "" ? "" : v == "sky" ? "sky" : (box.Text is { Length: > 0 } t ? t : "sky")),
            Row("HDRI file", "Radiance .hdr used when World is \"This project's HDRI\".", new StackPanel { Orientation = Orientation.Horizontal, Children = { box, browse } }),
            ProjNumber("HDRI strength", null, p.HdriStrength, 0, 20, 0.1, v => p.HdriStrength = v),
            ProjNumber("HDRI rotation", "Degrees around the up axis.", p.HdriRotation, -180, 180, 5, v => p.HdriRotation = v),
            ProjNumber("Fog density", "Volumetric fog scattering multiplier (0 = off).", p.FogDensity, 0, 10, 0.01, v => p.FogDensity = (float)v),
        };
    }

    // Rendered as the default for new projects: every new project would start path tracing straight away.
    private async System.Threading.Tasks.Task<bool> ConfirmRenderedDefault(string id)
    {
        if (id != "rendered") return true;
        return await XoerisDialog.ConfirmAsync(TopLevel.GetTopLevel(this) as Window,
            "Every new project will open in Rendered mode, so Aetheris starts path tracing the moment the project loads. "
            + "That keeps your GPU (or CPU) busy the whole time the viewport is open: the editor may feel slower, and the device may heat up, "
            + "get loud and drain its battery faster, especially on laptops.\n\nShaded is recommended as the default; you can switch any project to Rendered when you need it.",
            "Open new projects in Rendered?", okText: "Use Rendered", cancelText: "Keep Current", kind: XoerisKind.Warning);
    }

    private List<Control> SystemRows()
    {
        return new()
        {
            ChoiceRow("Display graphics backend", "The graphics API the viewport draws with.", EngineSettings.DisplayBackend, "opengl",
                      new[] { ("opengl", "OpenGL", true), ("vulkan", "Vulkan (not available yet)", false) }),
            BoolRow("Script hot reload", "While the game plays, edited scripts reload live: the running objects switch to the new code and keep the variables the script changed. Off = scripts are read-only during play and apply on the next Play.", EngineSettings.ScriptHotReload, true),
        };
    }

    private List<Control> InputRows() => new()
    {
        Section("Keyboard", new()
        {
            BoolRow("Emulate Numpad", "Top-row keys 0, 1, 3, 7 act as Numpad 0, 1, 3, 7 for the view shortcuts (Camera, Front / Back, Right / Left, Top / Bottom). Like Blender's Preferences > Input > Emulate Numpad.", EngineSettings.EmulateNumpad, false),
            BoolRow("Default to Advanced Numeric Input", "Numeric fields accept arithmetic and unit suffixes.", EngineSettings.AdvancedNumeric, false),
        }, true),
        Section("Mouse", new()
        {
            BoolRow("Emulate 3 Button Mouse", "Hold Alt and drag with the left button to orbit, like a middle mouse button.", EngineSettings.Emulate3ButtonMouse, false),
            BoolRow("Continuous Grab", "Dragging past the window edge wraps the cursor so a drag never runs out of room.", EngineSettings.ContinuousGrab, false),
            BoolRow("Release Confirms", "Releasing the mouse button confirms a grab instead of needing another click.", EngineSettings.ReleaseConfirms, false),
            NumberRow("Double Click Speed", "Fastest two clicks that still count as a double click, in milliseconds.", EngineSettings.DoubleClickSpeed, 350, 50, 2000, 10),
            NumberRow("Mouse Drag Threshold", "How far the mouse moves before a drag starts.", EngineSettings.MouseDragThreshold, 3, 0, 100, 1, "0' px'"),
            NumberRow("Tablet Drag Threshold", "How far the pen moves before a drag starts.", EngineSettings.TabletDragThreshold, 10, 0, 100, 1, "0' px'"),
            NumberRow("Drag Threshold", "Drag distance for gizmo and list operations.", EngineSettings.DragThreshold, 30, 0, 100, 1, "0' px'"),
            NumberRow("Motion Threshold", "Smallest pointer motion reported to tools.", EngineSettings.MotionThreshold, 2, 0, 50, 1, "0' px'"),
        }, true),
        Section("Tablet", new()
        {
            ChoiceRow("Tablet API", "Which pen API the viewport listens to.", EngineSettings.TabletApi, "automatic",
                      new[] { ("automatic", "Automatic", true), ("windows-ink", "Windows Ink", true), ("wintab", "Wintab", true) }),
            SliderRow("Max Threshold", "Pressure curve ceiling.", EngineSettings.TabletMaxThreshold, 1.0, 0, 1, 0.01, "0.000"),
            SliderRow("Softness", "Pressure curve softness.", EngineSettings.TabletSoftness, 0.0, 0, 1, 0.01, "0.00"),
        }, true),
        Section("Touchpad", new() { Note("No touchpad options in this build.") }, false),
        Section("NDOF", new() { Note("No NDOF device options in this build.") }, false),
    };

    private List<Control> NavigationRows() => new()
    {
        Section("Orbit & Pan", new()
        {
            SegmentRow("Orbit Method", "How the view orbits: locked horizon (Turntable) or free roll (Trackball).", EngineSettings.OrbitMethod, "turntable",
                       new[] { ("turntable", "Turntable"), ("trackball", "Trackball") }),
            SliderRow("Orbit Sensitivity", "How fast the view orbits while dragging.", EngineSettings.OrbitSensitivity, 0.4, 0.1, 10, 0.1, "0.0°"),
            BoolRow("Orbit Around Selection", "Orbit pivots on the selected object instead of the view centre.", EngineSettings.OrbitAroundSelection, true),
            Row("Auto", "Kept while orbiting.", new StackPanel { Orientation = Orientation.Vertical, Spacing = 8,
                Children = { BoundCheck("Perspective", EngineSettings.AutoPerspective, true), BoundCheck("Depth", EngineSettings.AutoDepth, true) } }),
            NumberRow("Smooth View", "Orbit animation time in milliseconds.", EngineSettings.SmoothView, 200, 0, 1000, 10),
            NumberRow("Rotation Angle", "Snap step for keypad orbit, in degrees.", EngineSettings.RotationAngle, 15, 0, 90, 0.5, "0.000"),
        }, true),
        Section("Zoom", new()
        {
            ChoiceRow("Zoom Method", "How the wheel zooms the view.", EngineSettings.ZoomMethod, "dolly",
                      new[] { ("dolly", "Dolly", true), ("continue", "Continue", true), ("scale", "Scale", true) }),
            ChoiceRow("Zoom Axis", "Which mouse motion zooms, for Continue.", EngineSettings.ZoomAxis, "vertical",
                      new[] { ("vertical", "Vertical", true), ("horizontal", "Horizontal", true) }),
            BoolRow("Zoom to Mouse Position", "Zoom towards the pointer instead of the view centre.", EngineSettings.ZoomToMouse, true),
            Row("Invert Zoom Direction", "Flip the zoom direction per device.", new StackPanel { Orientation = Orientation.Vertical, Spacing = 8,
                Children = { BoundCheck("Mouse", EngineSettings.InvertZoomMouse, false), BoundCheck("Wheel", EngineSettings.InvertZoomWheel, false) } }),
        }, true),
        Section("Fly & Walk", new()
        {
            SegmentRow("View Navigation", "Walk stays on the ground with gravity; Fly moves freely.", EngineSettings.ViewNavigation, "walk",
                       new[] { ("walk", "Walk"), ("fly", "Fly") }),
            Section("Walk", new() { Note("No walk options in this build.") }, false),
            Section("Gravity", new() { Note("No gravity options in this build.") }, false),
        }, true),
    };

    private List<Control> SaveRows() => new()
    {
        Row("Auto Save", "Saves the open project on a timer while it has unsaved changes. Untitled projects are not auto saved.", BoundCheck("Enabled", EngineSettings.AutoSave, true)),
        NumberRow("Save After (Minutes)", "How long after the first unsaved change the project is saved.", EngineSettings.AutoSaveMinutes, 5, 1, 240, 1, "0' min'"),
    };

    private List<Control> PathRows()
    {
        var box = new TextBox { Text = RecentProjects.DefaultLocation, Width = 300, Background = Field, BorderBrush = FieldLine, MinHeight = 0, Padding = new Thickness(8, 5) };
        box.LostFocus += (_, _) => { if (!string.IsNullOrWhiteSpace(box.Text)) EngineSettings.Set(EngineSettings.ProjectsLocation, box.Text.Trim()); };
        var browse = new Button { Content = "Browse", Padding = new Thickness(12, 5), Margin = new Thickness(8, 0, 0, 0) };
        browse.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not { } top) return;
            var dirs = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Default project location" });
            if (dirs.Count > 0 && dirs[0].TryGetLocalPath() is string p) { box.Text = p; EngineSettings.Set(EngineSettings.ProjectsLocation, p); }
        };
        var open = new Button { Content = "Open", Padding = new Thickness(12, 5) };
        open.Click += (_, _) =>
        {
            EngineSettings.EnsureFile();
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(EngineSettings.FilePath) { UseShellExecute = true }); } catch { }
        };
        var rows = SaveRows();
        rows.AddRange(new Control[]
        {
            Row("Default project location", "New Project suggests folders here.", new StackPanel { Orientation = Orientation.Horizontal, Children = { box, browse } }),
            Row("Settings file", EngineSettings.FilePath, open),
        });
        return rows;
    }

    private List<Control> AboutRows()
    {
        string ver = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "";
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(18, 16) };
        head.Children.Add(new SvgIcon { Source = $"avares://{typeof(SvgIcon).Assembly.GetName().Name}/resources/svg/xoeris_hengine.svg", Height = 18, VerticalAlignment = VerticalAlignment.Center });
        var v = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        v.Children.Add(new TextBlock { Text = "Version: " + ver, FontWeight = FontWeight.Bold, FontSize = 13.5, Foreground = White });
        v.Children.Add(new TextBlock { Text = "Render engine: Aetheris " + AetherisVersion + (LicenseManager.IsPro ? " · Pro" : " · Free"), FontSize = 11.5, Foreground = Dim, Margin = new Thickness(0, 3, 0, 0) });
        head.Children.Add(v);
        return new() { head, LinkRow("What's new", "https://hengine.dev/changelog") };
    }

    private const string AetherisVersion = "1.0.0";   // intern/aetheris/aetheris.h AETHERIS_VERSION

    private static Control LinkRow(string text, string url)
    {
        var label = new TextBlock { Text = text, FontSize = 13, Foreground = B("#CCCCCC"), VerticalAlignment = VerticalAlignment.Center };
        var glyph = new Path { Data = Geometry.Parse("M5,17.59L15.59,7H9V5H19V15H17V8.41L6.41,19L5,17.59Z"), Fill = B("#656575"), Width = 11, Height = 11, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        g.Children.Add(label);
        Grid.SetColumn(glyph, 1); g.Children.Add(glyph);
        var box = new Border { Background = Brushes.Transparent, Padding = new Thickness(18, 14), Cursor = new Cursor(StandardCursorType.Hand), Child = g };
        box.PointerEntered += (_, _) => { box.Background = B("#22222A"); label.Foreground = White; glyph.Fill = B("#B0B0C0"); };
        box.PointerExited += (_, _) => { box.Background = Brushes.Transparent; label.Foreground = B("#CCCCCC"); glyph.Fill = B("#656575"); };
        box.PointerPressed += (_, _) => { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { } };
        return box;
    }
}
