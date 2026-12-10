using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Multiple scenes. A project holds any number of scenes; the open one lives in the editor as usual, the others are kept as
// project snapshots in _scenes (EditorProject.Scenes) and swapped in with SwitchScene. Script assets and Project Settings
// are shared by every scene; objects, lights, cameras, the sky, animation, physics, script attachments and the rest belong
// to the scene. The Hierarchy lists every scene as a top-level node (the open one expanded), and the Scripts list groups
// scripts by the scene that uses them.
public partial class ThreeDEditorWindow
{
    private List<EditorProject.SceneSlot> _scenes = new() { new EditorProject.SceneSlot { Name = "Current Scene" } };
    private int _activeScene;
    private bool _switchingScene;

    private string SceneName(int i) => _scenes[i].Name;

    // a fresh scene: the default cube, camera, sun and sky where a new project puts them
    private static string NewSceneJson()
    {
        var p = new EditorProject();
        p.Objects.Add(new EditorProject.ObjectData { Id = SceneObject.DefaultCubeId, Name = "Cube", Primitive = "cube", Color = (float[])SceneObject.DefaultCubeColor.Clone() });
        p.Transforms[SceneObject.DefaultCubeId] = new float[] { 0, 0, 0, 0, 0, 0, 1, 1, 1 };
        p.Transforms["CameraNode"] = new float[] { 3.7f, 2.5f, 3.5f, -21.4f, 46.6f, 0, 1, 1, 1 };
        p.Transforms["LightNode"] = new float[] { 2f, 3f, -0.5f, 0, 0, 0, 1, 1, 1 };
        p.Transforms["SkyNode"] = new float[] { -2f, 3f, -0.5f, 0, 0, 0, 1, 1, 1 };
        p.Transforms["RainNode"] = new float[] { -2f, 3f, 0.7f, 0, 0, 0, 1, 1, 1 };
        p.Transforms["SnowNode"] = new float[] { -2f, 3f, 1.9f, 0, 0, 0, 1, 1, 1 };
        p.Transforms["LightningNode"] = new float[] { -2f, 3f, 3.1f, 0, 0, 0, 1, 1, 1 };
        p.Transforms["FogNode"] = new float[] { -2f, 3f, 4.3f, 0, 0, 0, 1, 1, 1 };
        p.Transforms["WindNode"] = new float[] { -2f, 3f, 5.5f, 0, 0, 0, 1, 1, 1 };
        p.Transforms["GravityNode"] = new float[] { -2f, 3f, 7f, 0, 0, 0, 1, 1, 1 };
        p.Transforms["TimeNode"] = new float[] { -2f, 3f, 9.4f, 0, 0, 0, 1, 1, 1 };
        p.Transforms["TornadoNode"] = new float[] { 30f, 0.5f, -30f, 0, 0, 0, 1, 1, 1 };
        p.Transforms["StormNode"] = new float[] { -2f, 3f, 8.2f, 0, 0, 0, 1, 1, 1 };
        p.Transforms["MoonNode"] = new float[] { -4f, 4f, 2f, 0, 0, 0, 1, 1, 1 };   // its direction from the origin is where the moon hangs
        return p.ToJson();
    }

    private List<EditorProject.SceneSlot> CloneScenes(int activeIndex) =>
        _scenes.Select((s, i) => new EditorProject.SceneSlot { Name = s.Name, Data = i == activeIndex ? null : s.Data }).ToList();

    // ── switching / adding / renaming / deleting ──
    private async Task SwitchScene(int target)
    {
        if (_switchingScene || target == _activeScene || target < 0 || target >= _scenes.Count) return;
        if (_isPlaying) { AppendLog("[EDITOR] Stop playing before switching scenes"); return; }
        _switchingScene = true;
        try
        {
            _checkpointTimer?.Stop();
            var cur = await GatherProject();
            cur.Scenes = null; cur.ActiveScene = 0; cur.SavedUtc = default;
            _scenes[_activeScene].Data = cur.ToJson();

            var p = EditorProject.FromJson(_scenes[target].Data ?? NewSceneJson());
            p.ScriptAssets = cur.ScriptAssets;     // shared by every scene
            p.Settings = cur.Settings;
            _scenes[target].Data = null;           // the open scene lives in the editor
            p.Scenes = CloneScenes(target);
            p.ActiveScene = target;

            _applyingHistory = true;
            try { await ApplyProject(p); }
            finally { _applyingHistory = false; }
            await ResetHistory();                  // undo does not cross scenes
            AppendLog($"[EDITOR] Scene: {SceneName(target)}");
        }
        finally { _switchingScene = false; }
    }

    private async Task AddScene()
    {
        string name = SceneObject.UniqueName("Scene", _scenes.Select(s => s.Name));
        _scenes.Add(new EditorProject.SceneSlot { Name = name, Data = NewSceneJson() });
        await SwitchScene(_scenes.Count - 1);
    }

    private void RenameScene(int i, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name == _scenes[i].Name) return;
        _scenes[i].Name = SceneObject.UniqueName(name, _scenes.Where((_, k) => k != i).Select(s => s.Name));
        RebuildHierarchy();
        RebuildScriptPanel();
        MarkChanged("Rename scene");
    }

    private async Task DeleteScene(int i)
    {
        if (_scenes.Count <= 1) { AppendLog("[EDITOR] A project needs at least one scene"); return; }
        bool ok = await XoerisDialog.ConfirmAsync(this, $"Delete the scene \"{_scenes[i].Name}\" and everything in it? Script assets are kept.", "Delete Scene", "Delete");
        if (!ok) return;
        string gone = _scenes[i].Name;
        if (i == _activeScene) await SwitchScene(i == 0 ? 1 : i - 1);   // leave it first (the list keeps its order)
        _scenes.RemoveAt(i);
        if (_activeScene > i) _activeScene--;
        RebuildHierarchy();
        RebuildScriptPanel();
        MarkChanged("Delete scene");
        AppendLog($"[EDITOR] Deleted scene {gone}");
    }

    // ── Hierarchy: every scene is a top-level node ──
    private const string ScenePrefix = "scene:";

    private void RebuildSceneRoots()
    {
        foreach (var old in HierarchyTree.Items.OfType<TreeViewItem>().Where(t => t.Tag is string s && s.StartsWith(ScenePrefix, StringComparison.Ordinal)).ToList())
            HierarchyTree.Items.Remove(old);
        bool many = _scenes.Count > 1;
        SceneRootNode.Header = SceneName(_activeScene) + (many ? "  (current)" : "");
        for (int i = 0; i < _scenes.Count; i++)
        {
            if (i == _activeScene) continue;
            var node = new TreeViewItem { Header = SceneName(i), Tag = ScenePrefix + i, Foreground = Brush.Parse("#888899"), IsExpanded = false };
            ToolTip.SetTip(node, "Click to open this scene");
            if (i < _activeScene) HierarchyTree.Items.Insert(i, node);   // scenes before the open one sit above it, in order
            else HierarchyTree.Items.Add(node);
        }
    }

    // a click on another scene's node opens it
    private bool HandleSceneNodeSelection()
    {
        var scene = HierarchyTree.SelectedItems.OfType<TreeViewItem>().FirstOrDefault(t => t.Tag is string s && s.StartsWith(ScenePrefix, StringComparison.Ordinal));
        if (scene == null) return false;
        if (_suppressSceneSwitch) return true;   // a right-click on a scene: it opens the menu, not the scene
        int idx = int.Parse(((string)scene.Tag!)[ScenePrefix.Length..]);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = SwitchScene(idx));
        return true;
    }

    // ── Scripts list: grouped by scene ──
    private IEnumerable<(string scene, bool current, List<string> scripts)> ScriptsByScene()
    {
        for (int i = 0; i < _scenes.Count; i++)
        {
            Dictionary<string, List<string>> attach;
            if (i == _activeScene) attach = _scriptAttach;
            else
            {
                try { attach = _scenes[i].Data == null ? new() : EditorProject.FromJson(_scenes[i].Data!).ScriptAttachments; }
                catch { attach = new(); }
            }
            var names = attach.Values.SelectMany(v => v).Where(n => _scriptAssets.ContainsKey(n)).Distinct(StringComparer.OrdinalIgnoreCase)
                              .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            yield return (SceneName(i), i == _activeScene, names);
        }
    }

    // the Scripts list is a tree like the Hierarchy: a node per scene (the chevron folds it) with its scripts below
    private readonly HashSet<string> _scriptGroupsFolded = new();
    private const string ScriptHeaderTag = "hdr:";

    private TreeViewItem ScriptGroupNode(string title, bool current)
    {
        var node = new TreeViewItem
        {
            Header = current && _scenes.Count > 1 ? title + "  (current)" : title,
            Tag = ScriptHeaderTag + title, IsExpanded = !_scriptGroupsFolded.Contains(title),
            Foreground = Brush.Parse(current || title != "Unused" ? "#F0F0F5" : "#888899"),
        };
        node.Expanded += (_, _) => { if (!_rebuildingScriptPanel) _scriptGroupsFolded.Remove(title); };
        node.Collapsed += (_, _) => { if (!_rebuildingScriptPanel) _scriptGroupsFolded.Add(title); };
        return node;
    }
}
