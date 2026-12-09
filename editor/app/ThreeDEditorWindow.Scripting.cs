using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using HENGINE.Core;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Editor scripting (ScriptEditorWindow + EditorConsole.cs in the engine's C# runtime): the scene goes to the engine as
// a snapshot, the script's changes come back as ops, and they're applied to a copy of the project that is
// then loaded like an undo step - so a whole script run is one Ctrl+Z.
public partial class ThreeDEditorWindow
{
    public sealed record ScriptRunResult(bool Ok, string Output, string? Error, int? Line, int Applied);

    private TaskCompletionSource<JsonElement>? _scriptRun;
    private ScriptEditorWindow? _scriptWindow;

    // Unity-style separated scripts: standalone assets (name -> source) plus per-entity
    // attach lists. Assets are edited in the docked SCRIPT ASSETS pane (old inline-editor
    // position, beside the viewport); the SCRIPTS side panel and Inspector section attach
    // them to objects.
    private readonly Dictionary<string, string> _scriptAssets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _scriptAttach = new(StringComparer.OrdinalIgnoreCase);
    private string _scriptAssetSel = "Movement";

    // Legacy name kept for old call sites: the docked editor holds the only editable text now.
    private void StoreScriptText() => StoreScriptAssetText();

    public string SelectedScript => _scriptAssetSel;
    public bool HasScriptAsset(string name) => _scriptAssets.ContainsKey(name);
    public List<string> GetScriptAssets() =>
        _scriptAssets.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
    public string GetScriptText(string name) =>
        _scriptAssets.TryGetValue(name, out var src) ? src : "";
    public void SetScriptText(string name, string text)
    {
        if (!_scriptAssets.ContainsKey(name)) return;
        _scriptAssets[name] = text ?? "";
    }

    // Sends the current scripts to the engine (stores the docked editor's text first).
    public void ApplyScriptAssets() => SendScripts();

    // Opens an asset in the docked SCRIPT ASSETS pane (Unity: double-click a script asset).
    // Shows the pane (GAME Mode) when it is hidden so the editor is always reachable.
    public void OpenScriptAsset(string name)
    {
        if (!_scriptAssets.ContainsKey(name)) return;
        _scriptAssetSel = name;
        _scriptTarget = name;
        RebuildScriptPanel();
        RebuildDockedScriptEditor();
        if (GameScriptPane != null && !GameScriptPane.IsVisible && !_externalEditor)
            SetGameMode(true);
    }

    // Refreshes the docked editor (text + caret). Asset picking lives in the SCRIPTS
    // side panel, so the dock holds no list.
    private bool _dockedScriptWired;

    private void RebuildDockedScriptEditor()
    {
        if (DockedScriptCode != null && !_dockedScriptWired)
        {
            _dockedScriptWired = true;
            DockedScriptCode.CodeFontSize = EngineSettings.GetDouble("ScriptEditor.ZoomPx", CodeEditor.DefaultFontSize);
            DockedScriptCode.FontSizeChanged += px => EngineSettings.Set("ScriptEditor.ZoomPx", px);
            DockedScriptCode.WordWrap = EngineSettings.GetBool("ScriptEditor.WordWrap", true);
            DockedScriptCode.WordWrapChanged += (_, _) =>
            {
                EngineSettings.Set("ScriptEditor.WordWrap", DockedScriptCode.WordWrap);
                if (MenuWordWrap != null) MenuWordWrap.IsChecked = DockedScriptCode.WordWrap;
            };
            if (MenuWordWrap != null) MenuWordWrap.IsChecked = DockedScriptCode.WordWrap;
            DockedScriptCode.CaretMoved += (_, _) => UpdateDockedScriptCaret();
            DockedScriptCode.TextChanged += (_, _) => { UpdateDockedScriptCaret(); QueueHotReload(); };
            DockedScriptCode.ApplyRequested += (_, _) => BtnDockApplyScript_Click(null, new Avalonia.Interactivity.RoutedEventArgs());
        }
        if (DockedScriptCode != null && _scriptAssets.TryGetValue(_scriptAssetSel, out var src) && DockedScriptCode.Text != src)
            DockedScriptCode.Text = src;
        UpdateDockedScriptCaret();
    }

    private void UpdateDockedScriptCaret()
    {
        if (DockedScriptCaret == null || DockedScriptCode == null) return;
        var (ln, col) = DockedScriptCode.CaretPosition;
        DockedScriptCaret.Text = $"Ln {ln}, Col {col}";
    }

    public void DockReportStatus(string message, bool ok)
    {
        if (DockedScriptStatus == null) return;
        DockedScriptStatus.Text = message;
        DockedScriptStatus.Foreground = new SolidColorBrush(Color.Parse(ok ? "#7FD08A" : "#FF7070"));
    }

    // Script hot reload: with the setting on, scripts stay editable while playing and every edit is applied about half a
    // second after the last keystroke - the running objects switch to the new code (no stop / play).
    private static bool HotReloadOn => EngineSettings.GetBool(EngineSettings.ScriptHotReload, true);
    private Avalonia.Threading.DispatcherTimer? _hotReloadTimer;

    private void QueueHotReload()
    {
        if (!_isPlaying || !HotReloadOn || DockedScriptCode == null || DockedScriptCode.IsReadOnly) return;
        _hotReloadTimer ??= new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _hotReloadTimer.Stop();
        _hotReloadTimer.Tick -= HotReloadTick;
        _hotReloadTimer.Tick += HotReloadTick;
        _hotReloadTimer.Start();
    }

    private void HotReloadTick(object? sender, EventArgs e)
    {
        _hotReloadTimer?.Stop();
        if (!_isPlaying) return;
        ApplyScriptAssets();   // the engine swaps the live code when the asset text changed
        DockReportStatus("Hot reloaded " + _scriptAssetSel, true);
    }

    public void DockSetPlaying(bool playing)
    {
        if (DockedScriptCode != null) DockedScriptCode.IsReadOnly = playing && !HotReloadOn;
    }

    public void DockExternalUpdate(string id, string text)
    {
        if (id == _scriptAssetSel && DockedScriptCode != null && DockedScriptCode.Text != text)
            DockedScriptCode.Text = text;
        RebuildDockedScriptEditor();
    }

    private void BtnDockNewScript_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => NewScriptChoose(sender as Control);

    private void MenuWordWrap_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DockedScriptCode != null && MenuWordWrap != null)
            DockedScriptCode.WordWrap = MenuWordWrap.IsChecked == true;
    }

    private void BtnDockDeleteScript_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => DeleteScriptAsset(_scriptAssetSel);

    private void BtnDockApplyScript_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ApplyScriptAssets();
        if (_scriptAssetSel.Length > 0) DockReportStatus("Applied " + _scriptAssetSel, true);
    }

    private void BtnDockRevertScript_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DockedScriptCode != null) DockedScriptCode.Text = GetScriptText(_scriptAssetSel);
    }

    private static string CSharpScriptTemplate(string name) =>
        "// Runs while playing: OnStart() once, OnUpdate(dt) every tick. Entity = this object.\n" +
        $"public class {CSharpClassName(name)} : Script\n" +
        "{\n" +
        "    public override void OnStart()\n" +
        "    {\n" +
        "    }\n" +
        "\n" +
        "    public override void OnUpdate(float dt)\n" +
        "    {\n" +
        "    }\n" +
        "}\n";

    private static string JavaScriptTemplate(string name) =>
        "// Runs while playing: onStart() once, onUpdate(dt) every tick. entity = this object. (`import hengine.*` is added for you)\n" +
        $"public class {CSharpClassName(name)} extends Script {{\n" +
        "    @Override public void onStart() {\n" +
        "    }\n" +
        "\n" +
        "    @Override public void onUpdate(float dt) {\n" +
        "    }\n" +
        "}\n";

    private static string CppScriptTemplate(string name) =>
        "// Runs while playing: OnStart() once, OnUpdate(dt) every tick. entity = this object. (C++17, MSVC)\n" +
        $"class {CSharpClassName(name)} : public Script {{\n" +
        "public:\n" +
        "    void OnStart() override {\n" +
        "    }\n" +
        "\n" +
        "    void OnUpdate(float dt) override {\n" +
        "    }\n" +
        "};\n";

    private const string CSharpDefaultScript =
        "// Runs while playing: OnStart() once, OnUpdate(dt) every tick. Entity = this object.\n" +
        "public class Movement : Script\n" +
        "{\n" +
        "    float speed = 3f;\n" +
        "\n" +
        "    public override void OnUpdate(float dt)\n" +
        "    {\n" +
        "        // spin, and drive with WASD; SPACE hops\n" +
        "        Rotate(0, 45 * dt, 0);\n" +
        "        if (Input.Key(Key.W)) Move(0, 0, -speed * dt);\n" +
        "        if (Input.Key(Key.S)) Move(0, 0, speed * dt);\n" +
        "        if (Input.Key(Key.A)) Move(-speed * dt, 0, 0);\n" +
        "        if (Input.Key(Key.D)) Move(speed * dt, 0, 0);\n" +
        "        if (Input.Pressed(Key.Space)) Move(0, 0.5f, 0);\n" +
        "    }\n" +
        "}\n";

    // the asset name as a C# class name (the runtime prefers the class named like the asset)
    private static string CSharpClassName(string name)
    {
        var s = new string(name.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
        return s.Length == 0 || char.IsDigit(s[0]) ? "My" + s : s is "Script" or "Entity" or "Scene" or "Input" or "Time" or "Vec2" or "Vec3" or "Key" ? "My" + s : s;   // not a name the API uses
    }

    // which runtime a script is for: Java for "extends Script", C++ for ": public Script" / #include, otherwise C#. A script
    // still written in Python (def ...) is sent as "python": the engine reports that Python scripts are no longer supported.
    private static string ScriptLanguage(string source)
    {
        if (System.Text.RegularExpressions.Regex.IsMatch(source, @"\bextends\s+(hengine\.)?Script\b")) return "java";
        if (System.Text.RegularExpressions.Regex.IsMatch(source, @":\s*public\s+(hz::)?Script\b|(?m)^\s*#\s*include\b")) return "cpp";
        if (System.Text.RegularExpressions.Regex.IsMatch(source, @"class\s+\w+\s*:\s*Script\b")) return "csharp";
        if (System.Text.RegularExpressions.Regex.IsMatch(source, @"(?m)^\s*def\s+\w+\s*\(")) return "python";
        return "csharp";
    }

    // the language icon shown left of a script's name (C#, C++ or Java; none for a script still in Python)
    private Control? ScriptLangIcon(string asset, double size = 14)
    {
        string lang = ScriptLanguage(_scriptAssets.TryGetValue(asset, out var src) ? src ?? "" : "");
        var (file, color, title) = lang switch
        {
            "csharp" => ("xoeris_lang_csharp", "#B58AF2", "C#"),
            "cpp" => ("xoeris_lang_cpp", "#62AEF2", "C++"),
            "java" => ("xoeris_lang_java", "#F29A62", "Java"),
            _ => ("", "", ""),
        };
        if (file.Length == 0) return null;
        var icon = new SvgIcon
        {
            Source = $"avares://{typeof(SvgIcon).Assembly.GetName().Name}/resources/svg/{file}.svg",
            Width = size, Height = size, Foreground = new SolidColorBrush(Color.Parse(color)),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        ToolTip.SetTip(icon, title + " script");
        return icon;
    }

    // "+ New script" asks which language (a small menu under the button): C#, C++ or Java.
    private void NewScriptChoose(Control? anchor)
    {
        if (anchor == null) { _ = NewScriptAsset(); return; }
        var menu = new ContextMenu();
        foreach (var (header, language) in new[] { ("C# script", "csharp"), ("C++ script", "cpp"), ("Java script", "java") })
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => _ = NewScriptAsset(language);
            menu.Items.Add(item);
        }
        menu.Open(anchor);
    }

    // Creates a standalone script asset and opens it. Attaches it to the selection, if any. language: csharp | cpp | java (default C#).
    public string NewScriptAsset(string? language = null)
    {
        string name = HENGINE.Engine.App.Ui.Bridge.EditorProject.UniqueAssetName("NewScript", _scriptAssets.Keys);
        language ??= "csharp";
        _scriptAssets[name] = language switch { "cpp" => CppScriptTemplate(name), "java" => JavaScriptTemplate(name), _ => CSharpScriptTemplate(name) };
        _scriptAssetSel = name;
        _scriptTarget = name;
        string id = GetSelectedEntityId();
        if (!string.IsNullOrEmpty(id))
        {
            if (!_scriptAttach.TryGetValue(id, out var list)) _scriptAttach[id] = list = new List<string>();
            if (!list.Contains(name, StringComparer.OrdinalIgnoreCase)) list.Add(name);
        }
        ScriptsChanged("New Script");
        OpenScriptAsset(name);
        return name;
    }

    public void DeleteScriptAsset(string name)
    {
        if (!_scriptAssets.ContainsKey(name)) return;
        _scriptAssets.Remove(name);
        foreach (var k in _scriptAttach.Keys.ToList())
        {
            var list = _scriptAttach[k];
            list.RemoveAll(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            if (list.Count == 0) _scriptAttach.Remove(k);
        }
        if (string.Equals(_scriptAssetSel, name, StringComparison.OrdinalIgnoreCase))
            _scriptAssetSel = _scriptAssets.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).FirstOrDefault() ?? "";
        _scriptTarget = _scriptAssetSel;
        ScriptsChanged("Delete Script");
        AppendLog("[GAME] Deleted script " + name);
    }

    public void AttachScriptToSelected(string asset)
    {
        string id = GetSelectedEntityId();
        if (string.IsNullOrEmpty(id) || !_scriptAssets.ContainsKey(asset)) return;
        if (!_scriptAttach.TryGetValue(id, out var list)) _scriptAttach[id] = list = new List<string>();
        if (list.Contains(asset, StringComparer.OrdinalIgnoreCase)) return;
        list.Add(asset);
        ScriptsChanged("Attach Script");
    }

    public void DetachScriptFromSelected(string asset)
    {
        string id = GetSelectedEntityId();
        if (string.IsNullOrEmpty(id)) return;
        if (!_scriptAttach.TryGetValue(id, out var list)) return;
        list.RemoveAll(n => string.Equals(n, asset, StringComparison.OrdinalIgnoreCase));
        if (list.Count == 0) _scriptAttach.Remove(id);
        ScriptsChanged("Detach Script");
    }

    private void ScriptsChanged(string label)
    {
        MarkChanged(label);
        RebuildScriptAttachUi();
        RebuildDockedScriptEditor();
        SendScripts();
    }

    // ── Side panel view: HIERARCHY <-> SCRIPTS (activity bar icons, like the Inspector tabs) ──
    private string _sideView = "hierarchy";
    private bool _rebuildingScriptPanel;

    private void SideView_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Avalonia.Controls.Button { CommandParameter: string tag })
            SetSidePanelView(tag);
    }

    // "scene" = the activity bar's Hierarchy / Assets icon: back to whichever of the two tabs was last open
    private string _sceneTab = "hierarchy";

    private void SetSidePanelView(string tag)
    {
        if (tag == "scene") tag = _sceneTab;
        _sideView = tag is "scripts" or "assets" ? tag : "hierarchy";
        bool scripts = _sideView == "scripts", assets = _sideView == "assets";
        if (!scripts) _sceneTab = _sideView;
        if (HierarchyView != null) HierarchyView.IsVisible = _sideView == "hierarchy";
        if (AssetsView != null) AssetsView.IsVisible = assets;
        if (ScriptsView != null) ScriptsView.IsVisible = scripts;
        if (NavScene != null) NavScene.Tag = scripts ? null : "Active";
        if (NavCode != null) NavCode.Tag = scripts ? "Active" : null;
        // the activity icon shows which of the two tabs it opens: layers = Hierarchy, folder = Assets
        if (NavSceneIcon != null) NavSceneIcon.Source = $"avares://HENGINE/resources/svg/xoeris_{(_sceneTab == "assets" ? "folder" : "layers")}.svg";
        var on = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#FFC94A"));
        var off = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#888888"));
        foreach (var t in new[] { TxtTabHierarchy, TxtTabHierarchy2 }) if (t != null) t.Foreground = _sceneTab == "hierarchy" ? on : off;
        foreach (var t in new[] { TxtTabAssets, TxtTabAssets2 }) if (t != null) t.Foreground = _sceneTab == "assets" ? on : off;
        if (scripts) RebuildScriptPanel();
        if (assets) EnsureAssetBrowser();
    }

    // the docked browser only shows the open project's folder (Unity style); an untitled project has none yet, so it shows
    // the default HENGINE folder until the project is saved
    private void UpdateAssetRoot()
    {
        if (_assetBrowser == null) return;
        string? dir = _projectPath != null ? System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_projectPath)) : null;
        // Unity style: the browser's root is the project's Assets folder (made if an older project has none) - nothing above it
        string? assets = dir != null ? System.IO.Path.Combine(dir, "Assets") : null;
        if (assets != null)
        {
            try { System.IO.Directory.CreateDirectory(assets); } catch { assets = dir; }
        }
        _assetBrowser.SetRoot(assets ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "HENGINE"));
    }

    // Unsaved changes? Save / Don't Save / Cancel, like every editor. false = the user cancelled (or the save failed).
    private async System.Threading.Tasks.Task<bool> ConfirmUnsavedChanges(string action)
    {
        if (!_autoSaveDirty) return true;
        string name = _projectPath != null ? System.IO.Path.GetFileNameWithoutExtension(_projectPath) : "Untitled project";
        string? id = await XoerisDialog.ShowAsync(this, "Unsaved Changes",
            $"\"{name}\" has unsaved changes. Save them before {action}?", XoerisKind.Warning,
            new XoerisButton("Cancel", "cancel", XoerisButtonStyle.Inactive, IsCancel: true),
            new XoerisButton("Don't Save", "discard", XoerisButtonStyle.Danger),
            new XoerisButton("Save", "save", XoerisButtonStyle.Primary, IsDefault: true));
        if (id == "discard") return true;
        if (id != "save") return false;
        string? path = _projectPath;
        if (path == null)
        {
            var file = await StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
            {
                Title = "Save project", SuggestedFileName = "scene.hzproj", DefaultExtension = ".hzproj",
                FileTypeChoices = new[] { ProjectFileType }
            });
            path = file != null ? Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(file) : null;
            if (path == null) return false;
        }
        await SaveProjectTo(path);
        return !_autoSaveDirty;
    }

    private async System.Threading.Tasks.Task OpenProjectAskingToSave(string path)
    {
        if (_projectPath != null && string.Equals(System.IO.Path.GetFullPath(path), System.IO.Path.GetFullPath(_projectPath), StringComparison.OrdinalIgnoreCase)
            && !_autoSaveDirty) return;   // already open
        if (!await ConfirmUnsavedChanges("opening " + System.IO.Path.GetFileNameWithoutExtension(path))) return;
        await OpenProject(path);
    }

    private void SidePanelTab_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Avalonia.Controls.Button { CommandParameter: string tag }) SetSidePanelView(tag);
    }

    // the Asset Browser, created the first time ASSETS opens; its window is never shown - its content lives in the tab
    private AssetBrowserWindow? _assetBrowser;
    private void EnsureAssetBrowser()
    {
        if (_assetBrowser != null || AssetsHost == null) return;
        _assetBrowser = new AssetBrowserWindow { OpenProjectHere = path => _ = OpenProjectAskingToSave(path) };
        UpdateAssetRoot();
        AssetsHost.Child = _assetBrowser.TakeBody();
        Closed += (_, _) => { try { _assetBrowser?.Close(); } catch { } };
    }

    // SCRIPTS panel list (mirrors the HIERARCHY rows): click a script to edit it.
    private void RebuildScriptPanel()
    {
        if (ScriptAssetList == null) return;
        if (string.IsNullOrWhiteSpace(_scriptAssetSel) || !_scriptAssets.ContainsKey(_scriptAssetSel))
            _scriptAssetSel = _scriptAssets.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).FirstOrDefault() ?? "";
        _rebuildingScriptPanel = true;
        try
        {
            // Drop the selection BEFORE clearing: Avalonia's selection model cannot reconcile
            // a selected index against a cleared source and throws ArgumentOutOfRange (crash).
            ScriptAssetList.SelectedItem = null;
            ScriptAssetList.Items.Clear();
            var scriptNodes = new List<TreeViewItem>();
            void AddScriptRow(TreeViewItem parent, string name)
            {
                int users = _scriptAttach.Count(kv => kv.Value.Contains(name, StringComparer.OrdinalIgnoreCase));
                var row = new Avalonia.Controls.StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
                if (ScriptLangIcon(name) is Control langIcon) row.Children.Add(langIcon);
                // No explicit foreground: it inherits the row's (gold when selected, like HIERARCHY).
                row.Children.Add(new TextBlock
                {
                    Text = name, FontSize = 11,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                });
                if (users > 0)
                    row.Children.Add(new TextBlock
                    {
                        Text = users == 1 ? "1 use" : $"{users} uses",
                        Foreground = new SolidColorBrush(Color.Parse("#5A5A68")), FontSize = 10,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    });
                var node = new TreeViewItem { Header = row, Tag = name, Foreground = Brush.Parse("#888899") };
                parent.Items.Add(node);
                scriptNodes.Add(node);
            }
            // grouped by scene: each scene lists the scripts attached to its objects; the rest are "Unused"
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (scene, current, scripts) in ScriptsByScene())
            {
                var group = ScriptGroupNode(scene, current);
                ScriptAssetList.Items.Add(group);
                foreach (var name in scripts) { used.Add(name); AddScriptRow(group, name); }
            }
            var unused = GetScriptAssets().Where(n => !used.Contains(n)).ToList();
            if (unused.Count > 0)
            {
                var group = ScriptGroupNode("Unused", false);
                ScriptAssetList.Items.Add(group);
                foreach (var name in unused) AddScriptRow(group, name);
            }
            foreach (var item in scriptNodes)
                if (Equals(item.Tag, _scriptAssetSel)) { ScriptAssetList.SelectedItem = item; break; }
        }
        finally { _rebuildingScriptPanel = false; }
    }

    private void ScriptAssetList_SelectionChanged(object? sender, Avalonia.Controls.SelectionChangedEventArgs e)
    {
        if (_rebuildingScriptPanel) return;
        if (ScriptAssetList?.SelectedItem is TreeViewItem { Tag: string hdr } && hdr.StartsWith(ScriptHeaderTag, StringComparison.Ordinal)) return;   // a scene node: the chevron folds it
        if (ScriptAssetList?.SelectedItem is TreeViewItem { Tag: string name })
            OpenScriptAsset(name);
    }

    private void BtnNewScript_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => NewScriptChoose(sender as Control);

    private void BtnDuplicateScript_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        string src = ScriptAssetList?.SelectedItem is TreeViewItem { Tag: string s } && !s.StartsWith(ScriptHeaderTag, StringComparison.Ordinal) ? s : _scriptAssetSel;
        if (!_scriptAssets.TryGetValue(src, out var code)) return;
        string name = HENGINE.Engine.App.Ui.Bridge.EditorProject.UniqueAssetName(src, _scriptAssets.Keys);
        _scriptAssets[name] = code;
        _scriptAssetSel = name;
        _scriptTarget = name;
        ScriptsChanged("Duplicate Script");
        AppendLog("[GAME] Duplicated script " + src + " as " + name);
        OpenScriptAsset(name);
    }

    private void BtnDeleteScript_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        string target = ScriptAssetList?.SelectedItem is TreeViewItem { Tag: string s } && !s.StartsWith(ScriptHeaderTag, StringComparison.Ordinal) ? s : _scriptAssetSel;
        DeleteScriptAsset(target);
    }

    private string ScriptEntityDisplayName(string id)
    {
        if (FindObject(id) is SceneObject o) return o.Name;
        var light = _lights.FirstOrDefault(l => l.Id == id);
        if (light != null) return light.Name;
        if (IsCameraId(id)) return CameraName(id);
        if (id == "LightNode") return "LightNode";
        return id;
    }

    // Inspector SCRIPTS section (Unity-style): attached scripts for the selection on top,
    // project-wide asset management below. Called on selection, hierarchy and project changes.
    private void RebuildScriptAttachUi()
    {
        var known = new HashSet<string>(_objects.Select(o => o.Id), StringComparer.OrdinalIgnoreCase)
        {
            "LightNode", "CameraNode",
        };
        foreach (var l in _lights) known.Add(l.Id);
        foreach (var c in _extraCameras) known.Add(c.Id);
        foreach (var dead in _scriptAttach.Keys.Where(k => !known.Contains(k)).ToList())
            _scriptAttach.Remove(dead);
        foreach (var k in _scriptAttach.Keys.ToList())
        {
            var list = _scriptAttach[k] ?? new List<string>();
            list.RemoveAll(n => string.IsNullOrWhiteSpace(n) || !_scriptAssets.ContainsKey(n));
            if (list.Count == 0) _scriptAttach.Remove(k);
            else _scriptAttach[k] = list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        if (ScriptPanel == null) return;
        ScriptPanel.Children.Clear();
        string id = GetSelectedEntityId();
        if (string.IsNullOrEmpty(id))
        {
            ScriptPanel.Children.Add(Hint("Select an object to attach game scripts."));
        }
        else
        {
            _scriptAttach.TryGetValue(id, out var attached);
            attached ??= new List<string>();
            var head = new TextBlock
            {
                Text = $"{ScriptEntityDisplayName(id)} — {attached.Count} script{(attached.Count == 1 ? "" : "s")}",
                Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#F0F0F5")),
                FontSize = 12, FontWeight = Avalonia.Media.FontWeight.SemiBold,
            };
            ScriptPanel.Children.Add(head);
            foreach (var asset in attached.ToList())
            {
                string a = asset;
                var row = new DockPanel { LastChildFill = true };
                var name = new TextBlock { Text = a, Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#E6E6EA")), FontSize = 12, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
                var detach = Btn("✕", "Detach " + a + " from this object", () => DetachScriptFromSelected(a));
                var edit = Btn("Edit", "Open " + a + " in the script editor", () => OpenScriptAsset(a));
                DockPanel.SetDock(detach, Dock.Right);
                DockPanel.SetDock(edit, Dock.Right);
                row.Children.Add(detach);
                row.Children.Add(edit);
                var nameRow = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6 };
                if (ScriptLangIcon(a) is Control attachedIcon) nameRow.Children.Add(attachedIcon);
                nameRow.Children.Add(name);
                row.Children.Add(nameRow);
                ScriptPanel.Children.Add(new Border { Child = row, BorderBrush = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#2A2A2E")), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 4) });
            }
            var avail = _scriptAssets.Keys
                .Where(n => !attached.Contains(n, StringComparer.OrdinalIgnoreCase))
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            if (avail.Count > 0)
            {
                var combo = new Avalonia.Controls.ComboBox { FontSize = 10, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, PlaceholderText = "Attach a script..." };
                foreach (var n in avail) combo.Items.Add(new Avalonia.Controls.ComboBoxItem { Content = n, Tag = n });
                var attach = Btn("Attach", "Attach the chosen script to this object", () =>
                {
                    if (combo.SelectedItem is Avalonia.Controls.ComboBoxItem { Tag: string pick })
                        AttachScriptToSelected(pick);
                });
                var addRow = new DockPanel { LastChildFill = true };
                DockPanel.SetDock(attach, Dock.Right);
                addRow.Children.Add(attach);
                addRow.Children.Add(combo);
                ScriptPanel.Children.Add(addRow);
            }
            else ScriptPanel.Children.Add(Hint("Every project script is attached. Create a new one below."));
        }
        ScriptPanel.Children.Add(new TextBlock
        {
            Text = "Project Scripts", Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#F2F2F4")),
            FontSize = 12, FontWeight = Avalonia.Media.FontWeight.SemiBold, Margin = new Thickness(0, 12, 0, 4),
        });
        foreach (var name in GetScriptAssets())
        {
            string n = name;
            var row = new DockPanel { LastChildFill = true };
            var label = new TextBlock { Text = n, Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#E6E6EA")), FontSize = 12, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            var del = Btn("✕", "Delete " + n, () => DeleteScriptAsset(n));
            var edit = Btn("Edit", "Open " + n + " in the script editor", () => OpenScriptAsset(n));
            DockPanel.SetDock(del, Dock.Right);
            DockPanel.SetDock(edit, Dock.Right);
            row.Children.Add(del);
            row.Children.Add(edit);
            var labelRow = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6 };
            if (ScriptLangIcon(n) is Control projectIcon) labelRow.Children.Add(projectIcon);
            labelRow.Children.Add(label);
            row.Children.Add(labelRow);
            ScriptPanel.Children.Add(new Border { Child = row, BorderBrush = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#2A2A2E")), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 4) });
        }
        Button? newBtn = null;
        newBtn = LinkBtn("+ New script", "Create a standalone game script", () => NewScriptChoose(newBtn));
        ScriptPanel.Children.Add(newBtn);
        ScriptPanel.Children.Add(Hint("Scripts run while playing (GAME Mode). Edit opens the Script Assets window; Apply sends to the engine."));
        RebuildScriptPanel();
    }

    private void BtnScripting_Click(object? sender, RoutedEventArgs e)
    {
        if (_scriptWindow != null) { _scriptWindow.Activate(); return; }
        _scriptWindow = new ScriptEditorWindow(this);
        _scriptWindow.Closed += (_, _) => _scriptWindow = null;
        _scriptWindow.Show(this);
    }

    private void OnEditorScriptResult(JsonElement root) => _scriptRun?.TrySetResult(root.Clone());

    public async Task<ScriptRunResult?> RunEditorScript(string source, string mode)
    {
        if (!_isEngineLinked || _scriptRun != null) return null;
        StopPlayback();
        var p = EditorProject.FromJson((await GatherProject()).ToJson());   // a deep copy the ops can change
        string sel = GetSelectedEntityId();
        var objects = p.Objects.Select(od =>
        {
            var t = p.Transforms.TryGetValue(od.Id, out var tr) && tr.Length >= 9 ? tr : FallbackTransform(od.Id);
            return new
            {
                id = od.Id, name = od.Name, primitive = od.Primitive, color = od.Color, selected = od.Id == sel,
                location = t[..3], rotation = t[3..6], scale = t[6..9],
            };
        }).ToList();
        var scene = new { objects, frame = _anim.Frame, frame_start = _anim.FrameStart, frame_end = _anim.FrameEnd, fps = _anim.Fps };

        _scriptRun = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_run_editor_script", data = new { source, mode, scene } }));
        var task = _scriptRun.Task;
        var done = await Task.WhenAny(task, Task.Delay(60000));
        _scriptRun = null;
        if (done != task) return null;
        var r = task.Result;

        bool ok = r.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
        string output = r.TryGetProperty("output", out var o) ? o.GetString() ?? "" : "";
        string? error = r.TryGetProperty("error", out var er) ? er.GetString() : null;
        int? line = r.TryGetProperty("line", out var ln) && ln.ValueKind == JsonValueKind.Number ? ln.GetInt32() : null;
        var ops = r.TryGetProperty("ops", out var opsEl) ? opsEl.EnumerateArray().ToList() : new List<JsonElement>();
        int applied = 0;
        if (ops.Count > 0)
        {
            try { applied = await ApplyScriptOps(p, ops); }
            catch (Exception ex) { ok = false; error = "Applying the script's changes failed: " + ex.Message; }
        }
        if (!ok) AppendLog($"[SCRIPT] {error}{(line is int l ? $" (line {l})" : "")}");
        return new ScriptRunResult(ok, output, error, line, applied);
    }

    // Overlays the keys of a JSON object onto a settings object (property names match case-insensitively).
    private static T MergeSettings<T>(T current, JsonElement changes) where T : class
    {
        var node = JsonSerializer.SerializeToNode(current)!.AsObject();
        foreach (var kv in changes.EnumerateObject())
        {
            string? key = node.Select(n => n.Key).FirstOrDefault(k => string.Equals(k, kv.Name, StringComparison.OrdinalIgnoreCase)
                                                                     || string.Equals(k, kv.Name.Replace("_", ""), StringComparison.OrdinalIgnoreCase));
            if (key == null) throw new ArgumentException($"unknown setting '{kv.Name}'");
            node[key] = JsonNode.Parse(kv.Value.GetRawText());
        }
        return node.Deserialize<T>() ?? current;
    }

    private async Task<int> ApplyScriptOps(EditorProject p, List<JsonElement> ops)
    {
        var idMap = new Dictionary<string, string>();
        string Id(JsonElement op) { var id = op.GetProperty("id").GetString() ?? ""; return idMap.TryGetValue(id, out var m) ? m : id; }
        EditorProject.ObjectData Obj(JsonElement op) =>
            p.Objects.FirstOrDefault(x => x.Id == Id(op)) ?? throw new ArgumentException($"object '{Id(op)}' no longer exists");
        static float[] F(JsonElement e) => e.EnumerateArray().Select(v => v.GetSingle()).ToArray();

        float? frame = null;
        string? select = null;
        bool bake = false;
        int applied = 0;
        foreach (var op in ops)
        {
            switch (op.GetProperty("op").GetString())
            {
                case "add":
                {
                    string prim = op.GetProperty("primitive").GetString() ?? "cube";
                    int n = 1;
                    while (p.Objects.Any(x => x.Id == $"Mesh{n}")) n++;
                    string id = $"Mesh{n}";
                    idMap[op.GetProperty("id").GetString() ?? ""] = id;
                    string name = op.GetProperty("name").GetString() is { Length: > 0 } nm ? nm : Primitives.Title(prim);
                    var od = new EditorProject.ObjectData
                    {
                        Id = id, Primitive = prim, Name = SceneObject.UniqueName(name, p.Objects.Select(x => x.Name)),
                        Color = op.TryGetProperty("color", out var c) && c.ValueKind == JsonValueKind.Array ? F(c) : new[] { 0.8f, 0.8f, 0.8f },
                    };
                    p.Objects.Add(od);
                    p.Transforms[id] = F(op.GetProperty("t"));
                    break;
                }
                case "delete":
                {
                    var od = Obj(op);
                    p.Objects.Remove(od);
                    p.Transforms.Remove(od.Id); p.Scripts.Remove(od.Id); p.Animation.Actions.Remove(od.Id);
                    break;
                }
                case "transform": p.Transforms[Obj(op).Id] = F(op.GetProperty("t")); break;
                case "name": { var od = Obj(op); od.Name = SceneObject.UniqueName(op.GetProperty("name").GetString() ?? od.Name, p.Objects.Where(x => x != od).Select(x => x.Name)); break; }
                case "color": Obj(op).Color = F(op.GetProperty("color")); break;
                case "key": p.Animation.InsertTransformKey(Obj(op).Id, op.GetProperty("frame").GetSingle(), F(op.GetProperty("t"))); break;
                case "frame": frame = op.GetProperty("frame").GetSingle(); break;
                case "frame_range":
                    p.Animation.FrameStart = op.GetProperty("start").GetInt32();
                    p.Animation.FrameEnd = Math.Max(p.Animation.FrameStart, op.GetProperty("end").GetInt32());
                    break;
                case "physics": { var od = Obj(op); od.Physics = MergeSettings(od.Physics ?? new PhysicsSettings(), op.GetProperty("settings")); break; }
                case "particles": { var od = Obj(op); od.Particles = MergeSettings(od.Particles ?? new ParticleSystemSettings { Enabled = true }, op.GetProperty("settings")); break; }
                case "modifier":
                {
                    var od = Obj(op);
                    string type = op.GetProperty("type").GetString() ?? "";
                    var def = ModifierDefs.All.FirstOrDefault(d => string.Equals(d.Type, type, StringComparison.OrdinalIgnoreCase) || string.Equals(d.Title, type, StringComparison.OrdinalIgnoreCase))
                              ?? throw new ArgumentException($"unknown modifier '{type}' (try {string.Join(", ", ModifierDefs.All.Select(d => d.Title))})");
                    var m = ModifierDefs.Create(def.Type, od.Geometry.Modifiers.Select(x => x.Name));
                    if (op.TryGetProperty("params", out var ps))
                        foreach (var kv in ps.EnumerateObject()) m.P[kv.Name] = kv.Value.ValueKind == JsonValueKind.True ? 1 : kv.Value.ValueKind == JsonValueKind.False ? 0 : kv.Value.GetSingle();
                    od.Geometry.Modifiers.Add(m);
                    break;
                }
                case "select": select = Obj(op).Id; break;
                case "gravity": p.Physics.Gravity = op.GetProperty("value").GetSingle(); break;
                case "bake": bake = true; break;
                default: continue;
            }
            applied++;
        }
        await ApplyProject(p);
        if (select != null)
        {
            UpdateTreeViewSelection(select);
            _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_select_entity", entity_id = select }));
        }
        if (frame is float f) SetFrame(f);
        AppendLog($"[SCRIPT] Applied {applied} change{(applied == 1 ? "" : "s")}");
        await RecordDiscrete("Run Script");
        if (bake) await BakePhysics();
        return applied;
    }
}
