using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Hierarchy right-click menu (Rename / Delete), F2 and double-click to rename, for every object including the
// built-in Camera, Directional Light and Sky Atmosphere (their names are saved in the project).
public partial class ThreeDEditorWindow
{
    private Dictionary<string, string> _builtinNames = new();

    private static string BuiltinDefaultName(string id) => id switch { "CameraNode" => "Camera", "LightNode" => "Directional Light", "RainNode" => "Rain", "SnowNode" => "Snow", "LightningNode" => "Lightning", "FogNode" => "Fog", "WindNode" => "Wind", "MoonNode" => "Moon", "GravityNode" => "Gravity", "TornadoNode" => "Tornado", "StormNode" => "Storm", "TimeNode" => "Time", _ => "Sky Atmosphere" };
    private string BuiltinName(string id) => _builtinNames.TryGetValue(id, out var n) && n.Length > 0 ? n : BuiltinDefaultName(id);

    private string? EntityName(string id) =>
        FindObject(id)?.Name ?? FindLight(id)?.Name ?? FindVfx(id)?.Name ?? (IsBuiltinNodeId(id) ? BuiltinName(id) : _extraCameras.FirstOrDefault(c => c.Id == id)?.Name);

    private void Hierarchy_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(HierarchyTree).Properties.IsRightButtonPressed) { _ctxScene = -1; ClickToRename(e); return; }
        HierarchyTree.ContextMenu = null;   // built again below, once the selection is settled
        var item = (e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(true);
        if (item == null) { e.Handled = true; return; }
        // a scene that is not open: right-click it for Rename / Delete without opening it
        if (item.Tag is string st && st.StartsWith(ScenePrefix, StringComparison.Ordinal))
        {
            _ctxScene = int.Parse(st[ScenePrefix.Length..]);
            _suppressSceneSwitch = true;
            Avalonia.Threading.DispatcherTimer.RunOnce(() => _suppressSceneSwitch = false, TimeSpan.FromMilliseconds(500));
            return;
        }
        _ctxScene = item == SceneRootNode ? _activeScene : -1;
        if (!HierarchyTree.SelectedItems.Contains(item)) { HierarchyTree.SelectedItems.Clear(); HierarchyTree.SelectedItems.Add(item); }
        HierarchyTree.ContextMenu = BuildHierarchyMenu();
    }

    // like File Explorer: a click on the row that is already the only selected one, followed by a pause (no second click), renames it
    private Avalonia.Threading.DispatcherTimer? _renameWait;
    private TreeViewItem? _renameWaitItem;

    private void ClickToRename(PointerPressedEventArgs e)
    {
        _renameWait?.Stop();
        var src = e.Source as Visual;
        var item = src?.FindAncestorOfType<TreeViewItem>(true);
        if (item == null || e.ClickCount > 1 || src!.FindAncestorOfType<Button>(true) != null || src.FindAncestorOfType<Border>(true) is { Tag: "rowcheck" }) { _renameWaitItem = null; return; }
        bool renamable = true;   // parents and folders (rows with children) rename like any other row
        bool again = renamable && item.IsSelected && HierarchyTree.SelectedItems.Count == 1 && item == _renameWaitItem;
        _renameWaitItem = renamable && item.IsSelected && HierarchyTree.SelectedItems.Count == 1 ? item : null;
        if (!again) { if (renamable) _renameWaitItem = item; return; }
        _renameWait = new Avalonia.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(650), Avalonia.Threading.DispatcherPriority.Input, (_, _) =>
        {
            _renameWait?.Stop();
            if (item.IsSelected && HierarchyTree.SelectedItems.Count == 1) _ = RenameSelectedAsync();
        });
        _renameWait.Start();
    }

    private void Hierarchy_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F2) { _ = RenameSelectedAsync(); e.Handled = true; }
    }

    private void Hierarchy_DoubleTapped(object? sender, TappedEventArgs e)
    {
        _renameWait?.Stop(); _renameWaitItem = null;
        var item = (e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(true);
        if (item != null && item != SceneRootNode && !(item.Tag is string st && st.StartsWith(ScenePrefix, StringComparison.Ordinal))) { _ = RenameSelectedAsync(); e.Handled = true; }
    }

    private void BtnAddScene_Click(object? sender, RoutedEventArgs e) => _ = AddScene();
    private void HierarchyRename_Click(object? sender, RoutedEventArgs e) => _ = RenameSelectedAsync();
    private int _ctxScene = -1;   // the scene node last right-clicked (open or not), -1 when it was an object
    private bool _suppressSceneSwitch;
    private bool SceneNodeSelected => HierarchyTree.SelectedItems.OfType<TreeViewItem>().Any(i => i == SceneRootNode);
    private int TargetScene => _ctxScene >= 0 && _ctxScene < _scenes.Count ? _ctxScene : SceneNodeSelected ? _activeScene : -1;

    private void HierarchyDelete_Click(object? sender, RoutedEventArgs e)
    {
        int scene = TargetScene; _ctxScene = -1;
        if (scene >= 0) _ = DeleteScene(scene);   // a scene node: delete that scene, open or not
        else BtnDeleteObject_Click(sender, e);
    }

    private async System.Threading.Tasks.Task RenameSelectedAsync()
    {
        int scene = TargetScene; _ctxScene = -1;
        if (scene >= 0)
        {
            var sceneItem = scene == _activeScene ? SceneRootNode : FindHierarchyItem(i => i.Tag is string st && st == ScenePrefix + scene);
            if (sceneItem != null) { BeginInlineRename(sceneItem, SceneName(scene), n => RenameScene(scene, n)); return; }
            string? sn = await XoerisDialog.InputAsync(this, "Name", "Rename Scene", SceneName(scene), "Rename");
            if (!string.IsNullOrWhiteSpace(sn)) RenameScene(scene, sn!);
            return;
        }
        if (SelectedEntityIds().Count == 0 && SelectedFolders().FirstOrDefault() is { } folder && HierarchyTree.SelectedItems.OfType<TreeViewItem>().FirstOrDefault(IsFolderRow) is { } folderRow)
        {
            BeginInlineRename(folderRow, folder.Name, n => RenameFolder(folder, n));
            return;
        }
        string id = GetSelectedEntityId();
        string? old = string.IsNullOrEmpty(id) ? null : EntityName(id);
        if (old == null) return;
        // renamed right in the row (like a file manager); the dialog is only a fallback when the row cannot be found
        if (HierarchyTree.SelectedItems.OfType<TreeViewItem>().FirstOrDefault(i => !IsFolderRow(i)) is { } row)
        {
            BeginInlineRename(row, old, n => ApplyRename(id, n));
            return;
        }
        string? input = await XoerisDialog.InputAsync(this, "Name", "Rename", old, "Rename");
        string n = (input ?? "").Trim();
        if (n.Length == 0 || n == old) return;
        ApplyRename(id, n);
    }

    private TreeViewItem? FindHierarchyItem(Func<TreeViewItem, bool> match)
    {
        TreeViewItem? Walk(System.Collections.IEnumerable items)
        {
            foreach (var i in items.OfType<TreeViewItem>())
            {
                if (match(i)) return i;
                if (Walk(i.Items) is { } hit) return hit;
            }
            return null;
        }
        return Walk(HierarchyTree.Items);
    }

    // Edits a row's name in place: its label turns into a text box (Enter / click away = rename, Esc = cancel)
    private void BeginInlineRename(TreeViewItem item, string current, Action<string> commit)
    {
        var grid = item.Header as Grid;
        var label = grid?.Children.OfType<TextBlock>().FirstOrDefault();
        object? oldHeader = item.Header;
        var box = new TextBox
        {
            Text = current, FontSize = label?.FontSize ?? 12, MinHeight = 0, Padding = new Thickness(4, 1), Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        bool done = false, armed = false;
        void Finish(bool ok)
        {
            if (done) return;
            done = true;
            string n = (box.Text ?? "").Trim();
            if (grid != null && label != null) { grid.Children.Remove(box); label.IsVisible = true; }
            else item.Header = oldHeader;
            HierarchyTree.Focus();
            if (ok && n.Length > 0 && n != current) commit(n);
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Finish(true); e.Handled = true; }
            else if (e.Key == Key.Escape) { Finish(false); e.Handled = true; }
        };
        box.LostFocus += (_, _) => { if (armed) Finish(true); };
        box.PointerPressed += (_, e) => e.Handled = true;   // clicks inside the box must not select, drag or re-trigger the row
        box.DoubleTapped += (_, e) => e.Handled = true;
        if (grid != null && label != null) { label.IsVisible = false; Grid.SetColumn(box, Grid.GetColumn(label)); grid.Children.Add(box); }
        else item.Header = box;
        Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            box.Focus();
            box.SelectAll();
            Avalonia.Threading.DispatcherTimer.RunOnce(() => armed = true, TimeSpan.FromMilliseconds(250));   // the closing context menu returns focus first
        }, TimeSpan.FromMilliseconds(30));
    }

    private void ApplyRename(string id, string n)
    {
        if (FindObject(id) is SceneObject o)
            o.Name = SceneObject.UniqueName(n, AllNames().Where(x => x != o.Name));
        else if (FindLight(id) is { } l)
            l.Name = SceneObject.UniqueName(n, AllNames().Where(x => x != l.Name));
        else if (FindVfx(id) is { } vx)
        { vx.Name = SceneObject.UniqueName(n, AllNames().Where(x => x != vx.Name)); SendVfx(vx); }   // scripts fire it by name
        else if (_extraCameras.FirstOrDefault(c => c.Id == id) is { } c)
            c.Name = SceneObject.UniqueName(n, AllNames().Where(x => x != c.Name));
        else if (IsBuiltinNodeId(id))
            _builtinNames[id] = n;
        else return;
        if (TxtMeshName != null && FindObject(id) is SceneObject mo) TxtMeshName.Text = mo.Name;
        RebuildHierarchy();
        MarkChanged("Rename");
        AppendLog($"[EDITOR] Renamed to {EntityName(id)}");
    }
}
