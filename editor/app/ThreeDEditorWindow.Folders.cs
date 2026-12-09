using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Hierarchy folders and parenting.
//  * A folder is only a way to keep the list tidy: it holds any objects (meshes, lights, cameras, VFX, the weather / physics /
//    world objects) and other folders, and is saved with the project.
//  * Parenting links a mesh object to another: the child is listed under its parent and follows it when the parent is moved,
//    rotated or scaled in the viewport (the viewport's own parent link, EditorProject.ObjectData.ParentId).
// Make them from the right-click menu (New Folder, Group into Folder, Move to Folder, Parent to Active Object, Clear Parent),
// or drag rows: onto a folder to put them in it, onto an object to make them its children, onto the scene to take them out.
public partial class ThreeDEditorWindow
{
    private const string FolderPrefix = "folder:";
    private List<EditorProject.FolderData> _folders = new();
    private Dictionary<string, string> _folderOf = new();   // entity id -> folder id
    private List<TreeViewItem>? _builtinRows;                // the built-in rows (Camera, Sun, Sky, weather ...) in their designed order

    private static bool IsFolderRow(TreeViewItem i) => i.Tag is string t && t.StartsWith(FolderPrefix, StringComparison.Ordinal);
    private static string FolderIdOf(TreeViewItem i) => ((string)i.Tag!)[FolderPrefix.Length..];

    // every row under the scene node, folders and children included
    private IEnumerable<TreeViewItem> AllRows(TreeViewItem? parent = null)
    {
        foreach (var i in (parent ?? SceneRootNode).Items.OfType<TreeViewItem>())
        {
            yield return i;
            foreach (var c in AllRows(i)) yield return c;
        }
    }

    private TreeViewItem? FindRow(string id) => BuiltinNodeFor(id) ?? AllRows().FirstOrDefault(i => i.Tag as string == id);

    // before the object rows are rebuilt: every row back at the scene's top level, the folder rows dropped
    private void FlattenHierarchy()
    {
        _builtinRows ??= SceneRootNode.Items.OfType<TreeViewItem>().Where(i => i.Tag == null).ToList();
        void Detach(TreeViewItem p)
        {
            foreach (var c in p.Items.OfType<TreeViewItem>().ToList())
            {
                Detach(c);
                p.Items.Remove(c);
            }
        }
        foreach (var c in SceneRootNode.Items.OfType<TreeViewItem>().ToList()) Detach(c);
        SceneRootNode.Items.Clear();
        foreach (var b in _builtinRows) SceneRootNode.Items.Add(b);
    }

    // after the rows are built: folders and parent / child nesting
    private void ApplyHierarchyStructure()
    {
        var rowOf = new Dictionary<string, TreeViewItem>();
        foreach (var it in SceneRootNode.Items.OfType<TreeViewItem>())
            if ((it.Tag as string ?? BuiltinNodeIdOf(it)) is { } id) rowOf[id] = it;

        // tidy the data: missing folders, missing entities, loops
        var folderIds = new HashSet<string>(_folders.Select(f => f.Id));
        foreach (var f in _folders)
        {
            if (f.Parent != null && !folderIds.Contains(f.Parent)) f.Parent = null;
            var seen = new HashSet<string> { f.Id };
            for (string? p = f.Parent; p != null; p = _folders.FirstOrDefault(x => x.Id == p)?.Parent)
                if (!seen.Add(p)) { f.Parent = null; break; }
        }
        foreach (var k in _folderOf.Keys.Where(k => !rowOf.ContainsKey(k) || !folderIds.Contains(_folderOf[k])).ToList()) _folderOf.Remove(k);

        // folder rows
        var folderRow = new Dictionary<string, TreeViewItem>();
        foreach (var f in _folders)
        {
            var fr = new TreeViewItem { Header = FolderHeader(f.Name), Tag = FolderPrefix + f.Id, IsExpanded = f.Expanded, Foreground = new SolidColorBrush(Color.Parse("#D8C78A")) };
            var data = f;
            fr.PropertyChanged += (_, e) => { if (e.Property == TreeViewItem.IsExpandedProperty) data.Expanded = fr.IsExpanded; };
            folderRow[f.Id] = fr;
        }
        int at = 0;
        foreach (var f in _folders)
        {
            if (f.Parent != null) folderRow[f.Parent].Items.Add(folderRow[f.Id]);
            else SceneRootNode.Items.Insert(at++, folderRow[f.Id]);
        }

        // parent -> child (mesh objects); a child stays with its parent wherever that is
        var parentOf = new Dictionary<string, string>();
        foreach (var o in _objects)
        {
            if (string.IsNullOrEmpty(o.ParentId) || !rowOf.ContainsKey(o.Id) || !rowOf.ContainsKey(o.ParentId) || FindObject(o.ParentId) == null) continue;
            var seen = new HashSet<string> { o.Id };
            bool loop = false;
            for (string? p = o.ParentId; p != null; p = FindObject(p)?.ParentId)
                if (!seen.Add(p)) { loop = true; break; }
            if (!loop) parentOf[o.Id] = o.ParentId;
        }
        void Place(string id, TreeViewItem target)
        {
            var row = rowOf[id];
            SceneRootNode.Items.Remove(row);
            target.Items.Add(row);
            target.IsExpanded = true;
        }
        foreach (var (id, p) in parentOf) Place(id, rowOf[p]);
        // folders for everything that has no parent of its own (a parent that is itself inside a folder moves with its children)
        foreach (var (id, fid) in _folderOf)
            if (!parentOf.ContainsKey(id) && folderRow.TryGetValue(fid, out var ft)) Place(id, ft);
    }

    private static Control FolderHeader(string name)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 0, 4, 0) };
        g.Children.Add(new SvgIcon { Source = "avares://HENGINE/resources/svg/xoeris_group_folder.svg", Width = 13, Height = 13, Foreground = new SolidColorBrush(Color.Parse("#D8C78A")), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false });
        var t = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeight.SemiBold };
        Grid.SetColumn(t, 1);
        g.Children.Add(t);
        return g;
    }

    // ── selection ──
    private List<string> SelectedEntityIds() =>
        HierarchyTree.SelectedItems.OfType<TreeViewItem>().Where(i => i != SceneRootNode && !IsFolderRow(i) && !(i.Tag is string t && t.StartsWith(ScenePrefix, StringComparison.Ordinal)))
            .Select(i => i.Tag as string ?? BuiltinNodeIdOf(i)).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).ToList();

    private List<EditorProject.FolderData> SelectedFolders() =>
        HierarchyTree.SelectedItems.OfType<TreeViewItem>().Where(IsFolderRow).Select(i => _folders.FirstOrDefault(f => f.Id == FolderIdOf(i))).Where(f => f != null).Select(f => f!).ToList();

    // ── operations ──
    private EditorProject.FolderData NewFolderData(string? parent)
    {
        var f = new EditorProject.FolderData { Id = NewSceneId("Folder"), Name = SceneObject.UniqueName("Folder", _folders.Select(x => x.Name)), Parent = parent };
        _folders.Add(f);
        return f;
    }

    private void SendParent(string child, string? parent)
    {
        if (_isEngineLinked) _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_parent", child, parent = parent ?? "" }));
    }

    private void NewFolder(bool groupSelection) => _ = DiscreteEdit(() =>
    {
        var sel = groupSelection ? SelectedEntityIds() : new List<string>();
        string? inside = groupSelection ? null : SelectedFolders().FirstOrDefault()?.Id;   // a new folder made with a folder selected goes inside it
        var f = NewFolderData(inside);
        foreach (var id in sel) PutInFolder(id, f.Id);
        RebuildHierarchy();
        AppendLog($"[EDITOR] Added folder {f.Name}" + (sel.Count > 0 ? $" with {sel.Count} object{(sel.Count == 1 ? "" : "s")}" : ""));
        return "Add Folder";
    });

    private void PutInFolder(string id, string? folderId)
    {
        // leaving a parent: a child moved into a folder is no longer anyone's child
        if (FindObject(id) is { ParentId: not null } o) { o.ParentId = null; SendParent(id, null); }
        if (folderId == null) _folderOf.Remove(id); else _folderOf[id] = folderId;
    }

    private bool FolderInside(string folderId, string maybeAncestor)
    {
        for (string? p = folderId; p != null; p = _folders.FirstOrDefault(x => x.Id == p)?.Parent)
            if (p == maybeAncestor) return true;
        return false;
    }

    private void MoveToFolder(IEnumerable<string> ids, IEnumerable<string> folders, string? folderId) => _ = DiscreteEdit(() =>
    {
        int n = 0;
        foreach (var id in ids) { PutInFolder(id, folderId); n++; }
        foreach (var fid in folders)
        {
            var f = _folders.FirstOrDefault(x => x.Id == fid);
            if (f == null || (folderId != null && FolderInside(folderId, fid))) continue;   // never into itself
            f.Parent = folderId; n++;
        }
        RebuildHierarchy();
        return "Move to folder";
    });

    private void DeleteFolders(IEnumerable<EditorProject.FolderData> list) => _ = DiscreteEdit(() =>
    {
        foreach (var f in list.ToList())
        {
            foreach (var k in _folderOf.Where(kv => kv.Value == f.Id).Select(kv => kv.Key).ToList()) { if (f.Parent != null) _folderOf[k] = f.Parent; else _folderOf.Remove(k); }
            foreach (var c in _folders.Where(x => x.Parent == f.Id)) c.Parent = f.Parent;
            _folders.Remove(f);
        }
        RebuildHierarchy();
        return "Delete folder";
    });

    // Delete key: the folders go together with everything inside them (sub-folders, objects and their children)
    private void DeleteFoldersWithContents(IEnumerable<EditorProject.FolderData> list) => _ = DiscreteEdit(() =>
    {
        var fids = new HashSet<string>(list.Select(f => f.Id));
        for (bool grew = true; grew;)
        {
            grew = false;
            foreach (var f in _folders) if (f.Parent != null && fids.Contains(f.Parent) && fids.Add(f.Id)) grew = true;
        }
        var ids = new HashSet<string>(_folderOf.Where(kv => fids.Contains(kv.Value)).Select(kv => kv.Key));
        for (bool grew = true; grew;)
        {
            grew = false;
            foreach (var o in _objects) if (o.ParentId != null && ids.Contains(o.ParentId) && ids.Add(o.Id)) grew = true;
        }
        foreach (var id in SelectedEntityIds()) ids.Add(id);
        foreach (var id in ids) DeleteEntity(id);
        _folders.RemoveAll(f => fids.Contains(f.Id));
        foreach (var k in _folderOf.Where(kv => fids.Contains(kv.Value)).Select(kv => kv.Key).ToList()) _folderOf.Remove(k);
        RebuildHierarchy();
        AppendLog($"[EDITOR] Deleted {fids.Count} folder{(fids.Count == 1 ? "" : "s")} with {ids.Count} object{(ids.Count == 1 ? "" : "s")}");
        return "Delete folder and contents";
    });

    private bool IsDescendant(string maybeChild, string ancestor)
    {
        for (string? p = maybeChild; p != null; p = FindObject(p)?.ParentId)
            if (p == ancestor) return true;
        return false;
    }

    // the selected objects (apart from the target) become children of target
    private void ParentTo(IEnumerable<string> ids, string target) => _ = DiscreteEdit(() =>
    {
        if (FindObject(target) == null) { AppendLog("[EDITOR] Only mesh objects can be parents"); return "Parent"; }
        int n = 0;
        foreach (var id in ids)
        {
            if (id == target || FindObject(id) is not SceneObject child) continue;
            if (IsDescendant(target, id)) { AppendLog($"[EDITOR] {child.Name} is a parent of {FindObject(target)!.Name}: it cannot become its child"); continue; }
            child.ParentId = target; _folderOf.Remove(id); SendParent(id, target); n++;
        }
        RebuildHierarchy();
        if (n > 0) AppendLog($"[EDITOR] {n} object{(n == 1 ? "" : "s")} parented to {FindObject(target)!.Name}");
        return "Parent objects";
    });

    private void ClearParents(IEnumerable<string> ids) => _ = DiscreteEdit(() =>
    {
        foreach (var id in ids) if (FindObject(id) is { ParentId: not null } o) { o.ParentId = null; SendParent(id, null); }
        RebuildHierarchy();
        return "Clear parent";
    });

    // ── the right-click menu (built when the button goes down, before the menu opens) ──
    private ContextMenu BuildHierarchyMenu()
    {
        var menu = new ContextMenu();
        MenuItem Item(string text, Action act, string? gesture = null, bool enabled = true)
        {
            var m = new MenuItem { Header = text, IsEnabled = enabled };
            if (gesture != null) m.InputGesture = KeyGesture.Parse(gesture);
            m.Click += (_, _) => act();
            return m;
        }
        var ids = SelectedEntityIds();
        var folders = SelectedFolders();
        bool onlyFolder = ids.Count == 0 && folders.Count > 0;
        menu.Items.Add(Item("Rename", () => _ = RenameSelectedAsync(), "F2"));
        if (!onlyFolder) menu.Items.Add(Item("Duplicate", () => BtnDuplicateObject_Click(null, new RoutedEventArgs()), "Ctrl+D"));
        if (!onlyFolder) menu.Items.Add(Item("Delete", () => HierarchyDelete_Click(null, new RoutedEventArgs()), "Delete"));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("New Folder", () => NewFolder(false)));
        if (ids.Count > 0) menu.Items.Add(Item("Group into Folder", () => NewFolder(true)));
        if (ids.Count + folders.Count > 0)
        {
            var move = new MenuItem { Header = "Move to Folder" };
            move.Items.Add(Item("(Scene root)", () => MoveToFolder(ids, folders.Select(f => f.Id), null)));
            foreach (var f in _folders)
            {
                var fid = f.Id;
                if (folders.Any(x => FolderInside(fid, x.Id))) continue;   // not into itself or what is inside it
                move.Items.Add(Item(f.Name, () => MoveToFolder(ids, folders.Select(x => x.Id), fid)));
            }
            menu.Items.Add(move);
        }
        if (ids.Count > 0)
        {
            string active = GetSelectedEntityId();
            bool canParent = ids.Count >= 2 && FindObject(active) != null && ids.Contains(active);
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Parent to Active Object", () => ParentTo(ids, active), enabled: canParent));
            menu.Items.Add(Item("Clear Parent", () => ClearParents(ids), enabled: ids.Any(i => FindObject(i)?.ParentId != null)));
        }
        if (folders.Count > 0)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Item(folders.Count == 1 ? "Delete Folder (keep its contents)" : "Delete Folders (keep their contents)", () => DeleteFolders(folders), "Back"));
            menu.Items.Add(Item(folders.Count == 1 ? "Delete Folder and Contents" : "Delete Folders and Contents", () => DeleteFoldersWithContents(folders), "Delete"));
        }
        return menu;
    }

    private void RenameFolder(EditorProject.FolderData f, string n)
    {
        f.Name = SceneObject.UniqueName(n, _folders.Where(x => x != f).Select(x => x.Name));
        RebuildHierarchy();
        MarkChanged("Rename folder");
    }

    // ── drag and drop of rows ──
    private TreeViewItem? _dragRow;
    private Point _dragFrom;
    private List<string> _dragIds = new();
    private List<string> _dragFolders = new();
    private bool _dragging;
    private PointerPressedEventArgs? _dragPress;

    private void InstallHierarchyDrag()
    {
        HierarchyTree.AddHandler(PointerPressedEvent, (_, e) =>
        {
            _dragRow = null;
            if (!e.GetCurrentPoint(HierarchyTree).Properties.IsLeftButtonPressed) return;
            var row = (e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(true);
            if (row == null || row == SceneRootNode || (e.Source as Visual)?.FindAncestorOfType<Button>(true) != null) return;
            if (row.Tag is string t && t.StartsWith(ScenePrefix, StringComparison.Ordinal)) return;
            _dragRow = row; _dragFrom = e.GetPosition(HierarchyTree); _dragPress = e;
        }, RoutingStrategies.Tunnel, true);
        HierarchyTree.AddHandler(PointerReleasedEvent, (_, _) => _dragRow = null, RoutingStrategies.Tunnel, true);
        HierarchyTree.AddHandler(PointerMovedEvent, async (_, e) =>
        {
            if (_dragRow == null || _dragging || !e.GetCurrentPoint(HierarchyTree).Properties.IsLeftButtonPressed) return;
            var p = e.GetPosition(HierarchyTree);
            if (Math.Abs(p.X - _dragFrom.X) < 8 && Math.Abs(p.Y - _dragFrom.Y) < 8) return;
            var row = _dragRow; _dragRow = null;
            if (!row.IsSelected) { HierarchyTree.SelectedItems.Clear(); HierarchyTree.SelectedItems.Add(row); }
            _dragIds = SelectedEntityIds(); _dragFolders = SelectedFolders().Select(f => f.Id).ToList();
            if (_dragIds.Count + _dragFolders.Count == 0) return;
            _dragging = true;
            try
            {
                var data = new DataTransfer();
                data.Add(DataTransferItem.CreateText("hengine-hierarchy"));
                if (_dragPress != null) await DragDrop.DoDragDropAsync(_dragPress, data, DragDropEffects.Move);
            }
            catch (Exception ex) { AppendLog("[EDITOR] Drag failed: " + ex.Message); }
            finally { _dragging = false; }
        }, RoutingStrategies.Tunnel, true);
        DragDrop.SetAllowDrop(HierarchyTree, true);
        HierarchyTree.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = DropTargetAt(e.GetPosition(HierarchyTree)) != null ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        });
        HierarchyTree.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var target = DropTargetAt(e.GetPosition(HierarchyTree));
            e.Handled = true;
            if (target == null || _dragIds.Count + _dragFolders.Count == 0) return;
            if (target == SceneRootNode) MoveToFolder(_dragIds, _dragFolders, null);
            else if (IsFolderRow(target)) MoveToFolder(_dragIds, _dragFolders, FolderIdOf(target));
            else if (target.Tag as string is { } tid) ParentTo(_dragIds, tid);
        });
    }

    // where a drop may land: a folder, a mesh object (parenting), or the scene node (back to the top level)
    private TreeViewItem? DropTargetAt(Point p)
    {
        var row = (HierarchyTree.InputHitTest(p) as Visual)?.FindAncestorOfType<TreeViewItem>(true);
        if (row == null) return SceneRootNode;
        if (row == SceneRootNode || IsFolderRow(row)) return row;
        if (row.Tag is string id && FindObject(id) != null && !_dragIds.Contains(id)) return row;
        return null;
    }
}
