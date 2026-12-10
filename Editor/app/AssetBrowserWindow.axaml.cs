using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Browses one folder at a time and opens each asset in its editor: .hzproj -> 3D editor,
// .hzpaint and images -> Paint, .hzmat.json -> material graph. Refreshes itself when the folder changes.
public partial class AssetBrowserWindow : XoerisWindow
{
    // remembered for the session so reopening the browser lands where you were
    static string? s_lastFolder;

    // How opened editors are shown; tests swap this out to keep windows hidden.
    public Action<Window> ShowWindow { get; set; } = w => w.Show();

    string _folder = "";
    List<AssetEntry> _all = new();
    readonly Dictionary<string, Border> _tileByPath = new();
    string? _selected;
    FileSystemWatcher? _watcher;
    readonly DispatcherTimer _refreshTimer;
    int _generation;  // bumps on every rebuild so late thumbnail loads for old tiles are dropped
    readonly Dictionary<(string, DateTime), Bitmap?> _thumbCache = new();

    public string Folder => _folder;
    public IReadOnlyList<AssetEntry> Visible { get; private set; } = Array.Empty<AssetEntry>();
    public string? SelectedPath => _selected;

    public AssetBrowserWindow() : this(s_lastFolder ?? DefaultFolder()) { }

    // the browser's content, for docking it in the editor (the 3D editor's ASSETS tab); its keys still work there
    internal Control TakeBody()
    {
        var body = (Control)Content!;
        Content = null;
        body.Focusable = true;
        body.KeyDown += OnKeyDown;
        return body;
    }

    public AssetBrowserWindow(string folder)
    {
        InitializeComponent();
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _refreshTimer.Tick += (_, _) => { _refreshTimer.Stop(); Reload(); };
        ComboKind.SelectionChanged += (_, _) => Rebuild();
        TxtSearch.TextChanged += (_, _) => Rebuild();
        KeyDown += OnKeyDown;
        Closed += (_, _) => { _watcher?.Dispose(); _refreshTimer.Stop(); };
        Navigate(folder);
        ApplyChrome();
    }

    static string DefaultFolder()
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var hz = System.IO.Path.Combine(docs, "HENGINE");
        return Directory.Exists(hz) ? hz : docs;
    }

    // ── navigation ─────────────────────────────────────────────────────────────────────────────────
    // Unity style: when docked in an editor the browser is locked to the open project's folder - it can't go above it,
    // and the path shows relative to it. null = free browsing (the standalone window).
    string? _root;
    internal void SetRoot(string? root)
    {
        _root = root != null ? System.IO.Path.GetFullPath(root).TrimEnd('\\', '/') : null;
        BtnChoose.IsVisible = _root == null;
        if (_root != null) Navigate(_root);
    }

    bool InsideRoot(string folder) =>
        _root == null || string.Equals(folder.TrimEnd('\\', '/'), _root, StringComparison.OrdinalIgnoreCase)
                      || folder.StartsWith(_root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public void Navigate(string folder)
    {
        folder = System.IO.Path.GetFullPath(folder);
        if (!InsideRoot(folder)) folder = _root!;
        if (!Directory.Exists(folder)) { SetStatus($"Folder not found: {folder}"); return; }
        _folder = folder;
        if (_root == null) s_lastFolder = folder;
        _selected = null;
        TxtPath.Text = _root == null ? folder
            : System.IO.Path.Combine(System.IO.Path.GetFileName(_root), System.IO.Path.GetRelativePath(_root, folder)).TrimEnd('.', '\\');
        BtnUp.IsEnabled = Directory.GetParent(folder) is DirectoryInfo up && InsideRoot(up.FullName);
        Watch(folder);
        Reload();
        Scroller.Offset = default;
    }

    void Watch(string folder)
    {
        _watcher?.Dispose();
        _watcher = null;
        try
        {
            _watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
            // events arrive on a pool thread and in bursts (a save is create+write+rename): coalesce them
            FileSystemEventHandler h = (_, _) => Dispatcher.UIThread.Post(() => { _refreshTimer.Stop(); _refreshTimer.Start(); });
            _watcher.Created += h; _watcher.Deleted += h; _watcher.Changed += h;
            _watcher.Renamed += (s, e) => h(s, e);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception) { _watcher = null; }  // e.g. network folders without change notification: F5 still works
    }

    // Re-reads the folder (keeps the selection if the file is still there).
    public void Reload()
    {
        try { _all = AssetCatalog.Scan(_folder); }
        catch (Exception ex) { _all = new(); SetStatus($"Can't read {_folder}: {ex.Message}"); }
        if (_selected != null && !_all.Any(e => e.Path == _selected)) _selected = null;
        Rebuild();
    }

    AssetKind? KindFilter => ComboKind.SelectedIndex switch
    {
        1 => AssetKind.Project, 2 => AssetKind.Painting, 3 => AssetKind.Material, 4 => AssetKind.Image, _ => null,
    };

    void Rebuild()
    {
        _generation++;
        Tiles.Children.Clear();
        _tileByPath.Clear();
        Visible = AssetCatalog.Filter(_all, KindFilter, TxtSearch.Text).ToList();
        foreach (var e in Visible) Tiles.Children.Add(MakeTile(e));
        TxtEmpty.IsVisible = Visible.Count == 0;
        UpdateSelection();
    }

    // ── tiles ──────────────────────────────────────────────────────────────────────────────────────
    static (string Icon, string Label, Color Accent) KindStyle(AssetKind k) => k switch
    {
        AssetKind.Folder => ("xoeris_folder", "FOLDER", Color.Parse("#A0A0B0")),
        AssetKind.Project => ("xoeris_hengine", "3D PROJECT", Color.Parse("#3B82F6")),
        AssetKind.Painting => ("xoeris_layers", "PAINTING", Color.Parse("#F59E0B")),
        AssetKind.Material => ("xoeris_color_grade", "MATERIAL", Color.Parse("#A855F7")),
        _ => ("xoeris_file", "IMAGE", Color.Parse("#22C55E")),
    };

    Border MakeTile(AssetEntry e)
    {
        var (icon, label, accent) = KindStyle(e.Kind);
        var preview = new Border
        {
            Height = 110, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Color.Parse("#0C0C12")), ClipToBounds = true,
            Child = new SvgIcon
            {
                Source = $"avares://HENGINE/resources/svg/{icon}.svg", Width = e.Kind == AssetKind.Project ? 110 : 36, Height = 36,  // the engine mark is a wide wordmark
                Foreground = new SolidColorBrush(accent), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var tile = new Border
        {
            Classes = { "tile" },
            Tag = e,
            Child = new StackPanel
            {
                Spacing = 3,
                Children =
                {
                    preview,
                    new TextBlock { Text = label, Foreground = new SolidColorBrush(accent), FontWeight = FontWeight.Black, FontSize = 9, Margin = new Thickness(0, 5, 0, 0) },
                    new TextBlock { Text = e.Name, Foreground = new SolidColorBrush(Color.Parse("#F0F0F5")), FontSize = 12, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = e.Detail, Foreground = new SolidColorBrush(Color.Parse("#808090")), FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis },
                },
            },
        };
        ToolTip.SetTip(tile, $"{e.Path}\n{e.Modified:g}");
        tile.PointerPressed += (_, _) => Select(e.Path);
        tile.DoubleTapped += (_, _) => Open(e);
        _tileByPath[e.Path] = tile;
        if (e.Kind is AssetKind.Painting or AssetKind.Image) _ = LoadThumbnailAsync(e, preview, _generation);
        return tile;
    }

    async Task LoadThumbnailAsync(AssetEntry e, Border target, int generation)
    {
        var key = (e.Path, e.Modified);
        if (!_thumbCache.TryGetValue(key, out var bmp))
        {
            // decoding happens off the UI thread; a big PNG folder would otherwise stall scrolling
            bmp = await Task.Run(() => LoadThumbnail(e));
            _thumbCache[key] = bmp;
        }
        if (bmp == null || generation != _generation) return;
        target.Child = new Image { Source = bmp, Stretch = Stretch.Uniform };
    }

    public static Bitmap? LoadThumbnail(AssetEntry e)
    {
        if (e.Kind == AssetKind.Painting) return PaintDocument.ReadThumbnail(e.Path);
        try
        {
            using var s = File.OpenRead(e.Path);
            return Bitmap.DecodeToWidth(s, 320, BitmapInterpolationMode.MediumQuality);
        }
        catch (Exception) { return null; }
    }

    // ── selection / opening ────────────────────────────────────────────────────────────────────────
    public void Select(string? path)
    {
        _selected = path;
        UpdateSelection();
    }

    void UpdateSelection()
    {
        foreach (var (p, t) in _tileByPath) t.Classes.Set("selected", p == _selected);
        var e = Visible.FirstOrDefault(v => v.Path == _selected);
        BtnOpen.IsEnabled = e != null;
        SetStatus(e != null ? $"{e.Name} · {e.Detail} · modified {e.Modified:g}"
                            : $"{Visible.Count(v => v.Kind != AssetKind.Folder)} assets, {Visible.Count(v => v.Kind == AssetKind.Folder)} folders");
    }

    // set by the 3D editor that docks this browser: projects open in that editor instead of a new window
    internal Action<string>? OpenProjectHere;

    // Opens the asset in its editor and returns that window (null for folders, which navigate instead).
    public Window? Open(AssetEntry e)
    {
        switch (e.Kind)
        {
            case AssetKind.Folder:
                Navigate(e.Path);
                return null;
            case AssetKind.Project:
            {
                string path = e.Path;
                if (OpenProjectHere != null) { OpenProjectHere(path); return null; }   // docked in an editor: load it there
                return EditorLoadingWindow.Open(new ThreeDEditorWindow(), path, ed => ed.OpenProject(path));   // Unity / Unreal style loading screen
            }
            case AssetKind.Painting:
            {
                var w = new PaintWindow(64, 64);
                w.OpenDocument(e.Path);
                ShowWindow(w);
                return w;
            }
            case AssetKind.Image:
            {
                var w = new PaintWindow(64, 64);
                w.ImportImage(e.Path);
                ShowWindow(w);
                return w;
            }
            default:
            {
                var w = new ShaderGraphWindow();
                w.LoadFile(e.Path);
                ShowWindow(w);
                return w;
            }
        }
    }

    void OpenSelected()
    {
        if (Visible.FirstOrDefault(v => v.Path == _selected) is AssetEntry e) Open(e);
    }

    void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox) return;  // typing a search must not navigate
        switch (e.Key)
        {
            case Key.Enter: OpenSelected(); e.Handled = true; break;
            case Key.Back: GoUp(); e.Handled = true; break;
            case Key.F5: Reload(); e.Handled = true; break;
            case Key.Left or Key.Right or Key.Up or Key.Down: MoveSelection(e.Key); e.Handled = true; break;
        }
    }

    void MoveSelection(Key k)
    {
        if (Visible.Count == 0) return;
        int i = Visible.ToList().FindIndex(v => v.Path == _selected);
        // tiles are laid out in rows: up/down jump a row's worth
        int perRow = Math.Max(1, (int)(Tiles.Bounds.Width / 180));
        int step = k switch { Key.Left => -1, Key.Right => 1, Key.Up => -perRow, _ => perRow };
        i = i < 0 ? 0 : Math.Clamp(i + step, 0, Visible.Count - 1);
        Select(Visible[i].Path);
        _tileByPath[Visible[i].Path].BringIntoView();
    }

    void GoUp()
    {
        if (Directory.GetParent(_folder) is DirectoryInfo p && InsideRoot(p.FullName)) { var from = _folder; Navigate(p.FullName); Select(from); }
    }

    void BtnUp_Click(object? sender, RoutedEventArgs e) => GoUp();
    void BtnRefresh_Click(object? sender, RoutedEventArgs e) => Reload();
    void BtnOpen_Click(object? sender, RoutedEventArgs e) => OpenSelected();

    async void BtnChoose_Click(object? sender, RoutedEventArgs e)
    {
        var start = await StorageProvider.TryGetFolderFromPathAsync(_folder);
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose asset folder", SuggestedStartLocation = start });
        if (picked.Count > 0 && picked[0].TryGetLocalPath() is string path) Navigate(path);
    }

    void SetStatus(string s) => TxtStatus.Text = s;
}
