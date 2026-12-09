using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace HENGINE;

/// <summary>Installed HENGINE editors, listed like Unity Hub's Installs. Starting one opens it with a new empty scene.</summary>
public partial class EnginesPage : UserControl
{
    public EnginesPage()
    {
        InitializeComponent();
        Refresh();
        AttachedToVisualTree += (_, _) => Refresh();   // picks up an engine installed while the Hub was open
    }

    private void TxtSearch_TextChanged(object? sender, TextChangedEventArgs e) => Refresh();

    // The Hub has no engine download service yet: engines come from the HENGINE installer and appear here by themselves.
    private async void BtnInstall_Click(object? sender, RoutedEventArgs e) =>
        await XoerisDialog.AlertAsync(HubWindow.Instance,
            "Engine downloads are not connected yet.\n\nRun the HENGINE installer to install a version: it appears in this list automatically.",
            "Install Engine", XoerisKind.Info);

    private IBrush Res(string key, string fallback) => this.FindResource(key) as IBrush ?? new SolidColorBrush(Color.Parse(fallback));

    private void Refresh()
    {
        var all = EngineLauncher.Installed();
        string filter = (TxtSearch?.Text ?? "").Trim();
        var list = filter.Length == 0 ? all : all.Where(en => en.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || en.Folder.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        for (int i = EngineContainer.Children.Count - 1; i >= 0; i--)
            if (EngineContainer.Children[i] != TxtNoEngines) EngineContainer.Children.RemoveAt(i);
        TxtNoEngines.IsVisible = list.Count == 0;
        TxtNoEngines.Text = list.Count == 0 && all.Count > 0 ? $"No engine matches \"{filter}\"." : "No engine is installed. Use Install Engine to add one.";
        int newest = all.Where(en => !en.IsDevelopment).Select(en => en.Version).DefaultIfEmpty(-1).Max();
        foreach (var en in list) EngineContainer.Children.Add(Row(en, newest));
        ListCount.Text = all.Count == 0 ? "" : filter.Length == 0 ? $"{all.Count} installed" : $"{list.Count} of {all.Count}";
    }

    private Control Row(EngineLauncher.EngineInfo en, int newest)
    {
        var dim = new SolidColorBrush(Color.Parse("#5A5A68"));
        var secondary = Res("TextSecondaryBrush", "#888899");
        var accent = Res("AccentYellowBrush", "#FFC94A");

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("44,*,130,110,90,44") };
        var play = new SvgIcon { Source = "avares://HENGINEHub/resources/svg/xoeris_play.svg", Width = 13, Height = 13, Foreground = dim,
                                 HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(play);
        var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        name.Children.Add(new TextBlock { Text = en.Name, Foreground = Res("TextPrimaryBrush", "#F0F0F5"), FontSize = 14, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        name.Children.Add(new TextBlock { Text = en.Folder, Foreground = dim, FontSize = 11, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(name, 1); grid.Children.Add(name);

        DateTime when = File.GetLastWriteTimeUtc(en.Exe);
        var inst = new TextBlock { Text = Ago(when), Foreground = secondary, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(inst, 2); grid.Children.Add(inst);

        string channel = en.IsDevelopment ? "DEV BUILD" : en.Version == newest ? "LATEST" : "INSTALLED";
        var badge = new Border { Background = new SolidColorBrush(Color.Parse("#2A2A35")), CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 3), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
                                 Child = new TextBlock { Text = channel, Foreground = en.Version == newest && !en.IsDevelopment ? Res("AccentGreenBrush", "#6DBE47") : accent, FontSize = 11, FontWeight = FontWeight.Bold } };
        Grid.SetColumn(badge, 3); grid.Children.Add(badge);

        var size = new TextBlock { Text = FolderSize(en.Folder), Foreground = secondary, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(size, 4); grid.Children.Add(size);

        var more = new Button { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6),
                                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                                Content = new SvgIcon { Source = "avares://HENGINEHub/resources/svg/xoeris_more_options.svg", Foreground = new SolidColorBrush(Color.Parse("#6A6A78")), Width = 16, Height = 16 } };
        var menu = new ContextMenu();
        var open = new MenuItem { Header = "Open Engine" }; open.Click += (_, _) => Launch(en);
        var reveal = new MenuItem { Header = "Show in Folder" };
        reveal.Click += (_, _) => { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(en.Folder) { UseShellExecute = true }); } catch { } };
        menu.Items.Add(open); menu.Items.Add(reveal);
        more.ContextMenu = menu;
        more.Click += (_, e) => { menu.Open(more); e.Handled = true; };
        Grid.SetColumn(more, 5); grid.Children.Add(more);

        var row = new Border { BorderBrush = new SolidColorBrush(Color.Parse("#2E2E38")), BorderThickness = new Thickness(0, 0, 0, 1),
                               Padding = new Thickness(0, 12), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand),
                               CornerRadius = new CornerRadius(8), Child = grid };
        row.PointerEntered += (_, _) => { row.Background = new SolidColorBrush(Color.Parse("#2C2C34")); play.Foreground = accent; };
        row.PointerExited += (_, _) => { row.Background = Brushes.Transparent; play.Foreground = dim; };
        row.Tapped += (_, e) =>
        {
            if (e.Source is Visual v && (v == more || more.IsVisualAncestorOf(v))) return;   // the ••• menu, not the row
            Launch(en);
        };
        return row;
    }

    private static void Launch(EngineLauncher.EngineInfo en) => EngineLauncher.StartEngine(en, "--scene");

    private static string Ago(DateTime utc)
    {
        var d = DateTime.UtcNow - utc;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalDays < 1) return (int)d.TotalHours == 1 ? "an hour ago" : $"{(int)d.TotalHours} hours ago";
        if (d.TotalDays < 7) return (int)d.TotalDays == 1 ? "yesterday" : $"{(int)d.TotalDays} days ago";
        return utc.ToLocalTime().ToString("d MMM yyyy");
    }

    private static string FolderSize(string dir)
    {
        long bytes = 0;
        try { foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) bytes += new FileInfo(f).Length; }
        catch { }
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.##} {u[i]}";
    }
}
