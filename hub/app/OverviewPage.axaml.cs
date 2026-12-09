using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Line = Avalonia.Controls.Shapes.Line;
using Rectangle = Avalonia.Controls.Shapes.Rectangle;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HENGINE;

public partial class OverviewPage : UserControl
{
    // folder sizes are walked once per project and kept (re-walked when the file changes)
    private readonly Dictionary<string, (DateTime Stamp, long Bytes)> _sizes = new(StringComparer.OrdinalIgnoreCase);

    public OverviewPage()
    {
        InitializeComponent();
        ApplyBannerSetting();
        RecentProjects.Changed += () => Dispatcher.UIThread.Post(RefreshProjects);
        RefreshProjects();
    }

    private void ApplyBannerSetting() =>
        Banner.IsBannerVisible = !string.IsNullOrWhiteSpace(Banner.Title);

    private void BtnNewProject_Click(object? sender, RoutedEventArgs e) =>
        HubWindow.Instance.NavigateToCreationSuite();

    private void TxtSearch_TextChanged(object? sender, TextChangedEventArgs e) => RefreshProjects();

    // ADD an existing project: pick .hzproj files (multi-select). If the file dialog is
    // cancelled, fall back to picking a folder and scan it for projects (the folder itself
    // plus one level down, covering both "<name>.hzproj next to Assets/" layouts).
    /// <summary>The Add flow (File > Add Existing Project...).</summary>
    internal void AddProjects() => BtnAdd_Click(this, new RoutedEventArgs());

    private async void BtnAdd_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        var projectType = new FilePickerFileType("HENGINE project") { Patterns = new[] { "*.hzproj" } };
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open project",
            AllowMultiple = true,
            FileTypeFilter = new[] { projectType },
        });
        bool added = false;
        foreach (var f in files)
            if (f.TryGetLocalPath() is string p && File.Exists(p))
            {
                RecentProjects.Add(p, "3D");
                added = true;
            }
        if (added) return;

        var dirs = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Add an existing project folder",
            AllowMultiple = true,
        });
        foreach (var d in dirs)
        {
            if (d.TryGetLocalPath() is not string dir || !Directory.Exists(dir)) continue;
            var found = Directory.EnumerateFiles(dir, "*.hzproj", SearchOption.TopDirectoryOnly)
                .Concat(Directory.EnumerateDirectories(dir)
                    .SelectMany(sub => { try { return Directory.EnumerateFiles(sub, "*.hzproj", SearchOption.TopDirectoryOnly); } catch { return Enumerable.Empty<string>(); } }))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (found.Count == 0)
            {
                await XoerisDialog.AlertAsync(HubWindow.Instance,
                    $"No .hzproj found in:\n{dir}\n\nPick a .hzproj file or a folder that contains one.",
                    "Add project", XoerisKind.Info);
                continue;
            }
            foreach (var p in found) RecentProjects.Add(p, "3D");
        }
    }

    private IBrush Res(string key, string fallback) => this.FindResource(key) as IBrush ?? new SolidColorBrush(Color.Parse(fallback));

    // The project list (search-filtered) and every card of the dashboard (always from the whole list).
    private void RefreshProjects()
    {
        var all = RecentProjects.Load();
        string filter = (TxtSearch?.Text ?? "").Trim();
        var list = filter.Length == 0 ? all : all.Where(p =>
            Path.GetFileNameWithoutExtension(p.Path).Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            p.Path.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            p.Suite.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        for (int i = ProjectContainer.Children.Count - 1; i >= 0; i--)
            if (ProjectContainer.Children[i] != TxtNoProjects) ProjectContainer.Children.RemoveAt(i);
        TxtNoProjects.IsVisible = list.Count == 0;
        TxtNoProjects.Text = list.Count == 0 && all.Count > 0
            ? $"No projects match \"{filter}\"."
            : "No projects yet. Create one with New Project, or Add an existing folder.";
        foreach (var p in list) ProjectContainer.Children.Add(Row(p));
        ListCount.Text = all.Count == 0 ? "" : filter.Length == 0 ? $"{all.Count} total" : $"{list.Count} of {all.Count}";

        RefreshStats(all);
    }

    private void RefreshStats(List<RecentProjects.Entry> all)
    {
        var green = Res("AccentGreenBrush", "#6DBE47");
        var yellow = Res("AccentYellowBrush", "#FFC94A");
        var now = DateTime.UtcNow;
        var infos = all.Select(p => (P: p, Mod: new FileInfo(p.Path).LastWriteTimeUtc, Bytes: SizeOf(p.Path))).ToList();

        // Projects: count + the files saved on each of the last 8 days
        StatCount.Text = all.Count.ToString();
        int active = infos.Count(i => (now - i.Mod).TotalDays < 7);
        StatCountDelta.Text = "+" + active;
        Bars(StatCountBars, Enumerable.Range(0, 8).Select(d => (double)infos.Count(i => DayIndex(i.Mod, now) == 7 - d)).Reverse().ToArray(), 116, 44, green);

        // Last opened
        if (all.Count > 0)
        {
            var last = all[0];
            StatLast.Text = Path.GetFileNameWithoutExtension(last.Path);
            StatLastAgo.Text = "Modified " + Ago(new FileInfo(last.Path).LastWriteTimeUtc);
            StatLastSuite.Text = last.Suite.ToUpperInvariant();
        }
        else { StatLast.Text = "None yet"; StatLastAgo.Text = "Create or add a project"; StatLastSuite.Text = "—"; }

        // Disk usage: total + the biggest projects as bars
        long total = infos.Sum(i => i.Bytes);
        StatSize.Text = FormatBytes(total);
        var biggest = infos.OrderByDescending(i => i.Bytes).FirstOrDefault();
        StatSizeNote.Text = biggest.P == null ? "—" : Path.GetFileNameWithoutExtension(biggest.P.Path) + " · " + FormatBytes(biggest.Bytes);
        Bars(StatSizeBars, infos.OrderByDescending(i => i.Bytes).Take(8).Select(i => (double)i.Bytes).ToArray(), 116, 44, green);

        // Creation suites: a bar per suite (count + share)
        SuitesPanel.Children.Clear();
        SuitesEmpty.IsVisible = all.Count == 0;
        SuitesPanel.IsVisible = all.Count > 0;
        foreach (var g in all.GroupBy(p => p.Suite.ToUpperInvariant()).OrderByDescending(g => g.Count()))
        {
            double share = (double)g.Count() / all.Count;
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            head.Children.Add(new TextBlock { Text = g.Key, Foreground = Res("TextPrimaryBrush", "#F0F0F5"), FontSize = 13, FontWeight = FontWeight.SemiBold });
            var cnt = new TextBlock { Text = $"{g.Count()}  ·  {share:P0}", Foreground = Res("TextSecondaryBrush", "#888899"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(cnt, Dock.Right);
            head.Children.Insert(0, cnt);
            var track = new Border { Height = 8, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Color.Parse("#1B1B1F")), Margin = new Thickness(0, 0, 0, 16) };
            var fill = new Border { CornerRadius = new CornerRadius(4), Background = yellow, HorizontalAlignment = HorizontalAlignment.Left };
            track.Child = fill;
            track.SizeChanged += (_, e) => fill.Width = Math.Max(8, e.NewSize.Width * share);
            SuitesPanel.Children.Add(head);
            SuitesPanel.Children.Add(track);
        }

        // Activity: projects saved per day over the last 14 days
        var perDay = new double[14];
        foreach (var i in infos) { int d = DayIndex(i.Mod, now, 14); if (d >= 0) perDay[d]++; }
        ActivityChart.Children.Clear();
        ActivityEmpty.IsVisible = perDay.All(v => v == 0);
        ActivityDays.Children.Clear();
        for (int d = 0; d < 14; d++)
        {
            var day = now.ToLocalTime().Date.AddDays(d - 13);
            var t = new TextBlock { Text = d == 13 ? "Today" : day.ToString("d/M"), Foreground = Res("TextMutedBrush", "#4A4A5A"), FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center };
            Grid.SetColumn(t, d);
            ActivityDays.Children.Add(t);
        }
        ActivityChart.SizeChanged -= OnActivitySize;
        ActivityChart.SizeChanged += OnActivitySize;
        _activityData = perDay;
        DrawActivity();
    }

    private double[] _activityData = new double[14];
    private void OnActivitySize(object? s, SizeChangedEventArgs e) => DrawActivity();
    private void DrawActivity()
    {
        ActivityChart.Children.Clear();
        double w = ActivityChart.Bounds.Width, h = ActivityChart.Bounds.Height;
        if (w < 20 || h < 20) return;
        double max = Math.Max(1, _activityData.Max());
        double slot = w / 14, bar = Math.Min(26, slot * 0.5);
        for (int g = 0; g <= 4; g++)   // grid lines like APEX's chart
            ActivityChart.Children.Add(new Line { StartPoint = new Point(0, h * g / 4), EndPoint = new Point(w, h * g / 4), Stroke = new SolidColorBrush(Color.Parse("#2E2E38")), StrokeThickness = 1 });
        var green = Res("AccentGreenBrush", "#6DBE47");
        for (int d = 0; d < 14; d++)
        {
            double bh = _activityData[d] <= 0 ? 3 : Math.Max(6, (h - 6) * _activityData[d] / max);
            var r = new Rectangle { Width = bar, Height = bh, RadiusX = 3, RadiusY = 3, Fill = _activityData[d] <= 0 ? new SolidColorBrush(Color.Parse("#34343C")) : green };
            Canvas.SetLeft(r, slot * d + (slot - bar) / 2);
            Canvas.SetTop(r, h - bh);
            ActivityChart.Children.Add(r);
        }
    }

    // 0..n-1 where n-1 = today (local days); -1 when older than n days
    private static int DayIndex(DateTime utc, DateTime nowUtc, int n = 8)
    {
        int ago = (int)(nowUtc.ToLocalTime().Date - utc.ToLocalTime().Date).TotalDays;
        return ago < 0 || ago >= n ? -1 : n - 1 - ago;
    }

    // small rounded bars (APEX's Flash Operations card): heights relative to the largest value
    private static void Bars(Canvas c, double[] values, double w, double h, IBrush fill)
    {
        c.Children.Clear();
        if (values.Length == 0 || values.All(v => v <= 0)) values = new double[values.Length == 0 ? 8 : values.Length];
        double max = Math.Max(1, values.Max());
        double slot = w / values.Length, bar = Math.Min(11, slot - 3);
        for (int i = 0; i < values.Length; i++)
        {
            double bh = values[i] <= 0 ? 3 : Math.Max(5, h * values[i] / max);
            var r = new Rectangle { Width = bar, Height = bh, RadiusX = 2.5, RadiusY = 2.5, Fill = values[i] <= 0 ? new SolidColorBrush(Color.Parse("#34343C")) : fill };
            Canvas.SetLeft(r, i * slot);
            Canvas.SetTop(r, h - bh);
            c.Children.Add(r);
        }
    }

    private Control Row(RecentProjects.Entry p)
    {
        var dim = new SolidColorBrush(Color.Parse("#5A5A68"));
        var secondary = Res("TextSecondaryBrush", "#888899");
        var accent = Res("AccentYellowBrush", "#FFC94A");
        var info = new FileInfo(p.Path);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("44,*,130,110,90,44") };
        var play = new SvgIcon { Source = "avares://HENGINEHub/resources/svg/xoeris_play.svg", Width = 13, Height = 13, Foreground = dim,
                                 HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(play);
        var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        name.Children.Add(new TextBlock { Text = Path.GetFileNameWithoutExtension(p.Path), Foreground = Res("TextPrimaryBrush", "#F0F0F5"), FontSize = 14, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        name.Children.Add(new TextBlock { Text = Path.GetDirectoryName(p.Path), Foreground = dim, FontSize = 11, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(name, 1); grid.Children.Add(name);
        var mod = new TextBlock { Text = Ago(info.LastWriteTimeUtc), Foreground = secondary, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(mod, 2); grid.Children.Add(mod);
        var suite = new Border { Background = new SolidColorBrush(Color.Parse("#2A2A35")), CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 3), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
                                 Child = new TextBlock { Text = p.Suite.ToUpperInvariant(), Foreground = accent, FontSize = 11, FontWeight = FontWeight.Bold } };
        Grid.SetColumn(suite, 3); grid.Children.Add(suite);
        var size = new TextBlock { Text = FormatBytes(SizeOf(p.Path)), Foreground = secondary, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(size, 4); grid.Children.Add(size);

        var remove = new Button { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6),
                                  HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                                  Content = new SvgIcon { Source = "avares://HENGINEHub/resources/svg/xoeris_more_options.svg", Foreground = new SolidColorBrush(Color.Parse("#6A6A78")), Width = 16, Height = 16 } };
        var menu = new ContextMenu();
        var open = new MenuItem { Header = "Open" }; open.Click += (_, _) => OpenProject(p.Path);
        var reveal = new MenuItem { Header = "Show in Folder" };
        reveal.Click += (_, _) => { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.GetDirectoryName(p.Path)!) { UseShellExecute = true }); } catch { } };
        var forget = new MenuItem { Header = "Remove from List" }; forget.Click += (_, _) => RecentProjects.Remove(p.Path);
        menu.Items.Add(open); menu.Items.Add(reveal); menu.Items.Add(forget);
        remove.ContextMenu = menu;
        remove.Click += (_, e) => { menu.Open(remove); e.Handled = true; };
        Grid.SetColumn(remove, 5); grid.Children.Add(remove);

        var row = new Border { BorderBrush = new SolidColorBrush(Color.Parse("#2E2E38")), BorderThickness = new Thickness(0, 0, 0, 1),
                               Padding = new Thickness(0, 12), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand),
                               CornerRadius = new CornerRadius(8), Child = grid };
        row.PointerEntered += (_, _) => { row.Background = new SolidColorBrush(Color.Parse("#2C2C34")); play.Foreground = accent; };
        row.PointerExited += (_, _) => { row.Background = Brushes.Transparent; play.Foreground = dim; };
        row.Tapped += (_, e) =>
        {
            if (e.Source is Visual v && (v == remove || remove.IsVisualAncestorOf(v))) return;   // the ••• menu, not the row
            OpenProject(p.Path);
        };
        return row;
    }

    /// <summary>Opens a project in the editor (File > Open Project / Open Recent); the Hub closes when the editor starts.</summary>
    internal void OpenProject(string path)
    {
        if (!File.Exists(path)) { RecentProjects.Remove(path); return; }
        if (EngineLauncher.Start("--open", path)) HubWindow.Instance.Close();
    }

    private static string Ago(DateTime utc)
    {
        var d = DateTime.UtcNow - utc;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalDays < 1) return (int)d.TotalHours == 1 ? "an hour ago" : $"{(int)d.TotalHours} hours ago";
        if (d.TotalDays < 7) return (int)d.TotalDays == 1 ? "yesterday" : $"{(int)d.TotalDays} days ago";
        return utc.ToLocalTime().ToString("d MMM yyyy");
    }

    // the project folder's size, walked once and kept until the project file changes
    private long SizeOf(string projectPath)
    {
        DateTime stamp = new FileInfo(projectPath).LastWriteTimeUtc;
        if (_sizes.TryGetValue(projectPath, out var c) && c.Stamp == stamp) return c.Bytes;
        long bytes = 0;
        try { foreach (var f in Directory.EnumerateFiles(Path.GetDirectoryName(projectPath)!, "*", SearchOption.AllDirectories)) bytes += new FileInfo(f).Length; }
        catch { }
        _sizes[projectPath] = (stamp, bytes);
        return bytes;
    }

    private static string FormatBytes(long bytes)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.##} {u[i]}";
    }
}
