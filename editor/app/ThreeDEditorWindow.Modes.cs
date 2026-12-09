using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using HENGINE.Core;

namespace HENGINE;

// The title bar's mode switch (a split button: label | chevron). Editor is the default; a plain click switches from Editor
// to the picked mode (Game by default) and back. Shift+Click, a 2 second hold, or the chevron opens the menu of modes;
// choosing one picks it and switches to it.
public partial class ThreeDEditorWindow
{
    private enum EditorMode { Editor, Game, Animation, Node, UV, Compositing }

    private EditorMode _mode = EditorMode.Editor;     // what is on now
    private EditorMode _pickedMode = EditorMode.Game; // what a plain click switches to
    private const string ModePickKey = "EditorModePick";
    private const int ModeHoldMs = 2000;
    private List<Window> _modeWindows = new();
    private DispatcherTimer? _modeHold;
    private bool _modeHoldFired;

    private static readonly (EditorMode mode, string title)[] ModeItems =
    {
        (EditorMode.Game, "Game"), (EditorMode.Animation, "Anim"), (EditorMode.Node, "Node"),
        (EditorMode.UV, "UVMap"), (EditorMode.Compositing, "Comps"),
    };

    private static string ModeLabel(EditorMode m) => m switch
    {
        EditorMode.Game => "GAME", EditorMode.Animation => "ANIM", EditorMode.Node => "NODE", EditorMode.UV => "UVMAP", EditorMode.Compositing => "COMPS", _ => "EDIT",
    };

    private void UpdateModeLabel()
    {
        if (GameModeToggle != null) GameModeToggle.Content = ModeLabel(_mode);
    }

    private void LoadPickedMode()
    {
        if (Enum.TryParse(EngineSettings.GetString(ModePickKey, "Game"), out EditorMode m) && m != EditorMode.Editor) _pickedMode = m;
        if (!SupportsGameTools && _pickedMode == EditorMode.Game) _pickedMode = EditorMode.Animation;   // the 3D window has no Game mode
        UpdateModeLabel();
    }

    private void SetEditorMode(EditorMode m)
    {
        if (m == EditorMode.Game && !SupportsGameTools) return;
        if (m == _mode) { SyncGameToggle(m != EditorMode.Editor); return; }
        var old = _mode;
        _mode = m;
        ExitMode(old);
        EnterMode(m);
        LeaveUnsupportedInteractionModes();   // Animation / Node mode: Object and Edit mode only
        RefreshBottomLayout();                // the fixed layout of the mode: Timeline / Sculpt / Animation / Node + Console
        SyncGameToggle(m != EditorMode.Editor);
        UpdateModeLabel();
    }

    private void ExitMode(EditorMode old)
    {
        if (old == EditorMode.Game) { SetGameMode(false); return; }
        if (old == EditorMode.UV) HideUVPanel();
        foreach (var w in _modeWindows.ToList()) { try { w.Close(); } catch { } }
        _modeWindows.Clear();
    }

    private void EnterMode(EditorMode m)
    {
        var none = new RoutedEventArgs();
        switch (m)
        {
            case EditorMode.Game:
                _externalEditor = false;
                SetGameMode(true);
                break;
            case EditorMode.Animation:
                break;   // the Animation panel (the Graph Editor) is docked by RefreshBottomLayout
            case EditorMode.Node:
                // the Node panel shows the active object's Geometry Nodes modifier, added first when it has none
                if (Active != null && !_modifiers.Any(x => x.Type == "nodes")) AddModifier("nodes");
                break;
            case EditorMode.UV:
                ShowUVPanel();   // docks beside the viewport like the Script Code Editor
                break;
            case EditorMode.Compositing:
                OpenModeWindow(() => OpenRenderWindow(startNow: false));   // the compositor lives in the Render window's side panel
                break;
        }
        AppendLog($"[EDITOR] {ModeLabel(m)} mode");
    }

    // Node mode: the Geometry Nodes editor of the active object - its Geometry Nodes modifier, added first when it has none
    private void OpenGeometryNodeEditor()
    {
        if (Active == null) { AppendLog("[EDITOR] Select a mesh object to open its Geometry Nodes"); return; }
        var m = _modifiers.FirstOrDefault(x => x.Type == "nodes");
        if (m == null)
        {
            AddModifier("nodes");
            m = _modifiers.LastOrDefault(x => x.Type == "nodes");
        }
        if (m != null) OpenGeometryNodes(m);
    }

    // remembers the windows a mode opened so leaving the mode closes them
    private void OpenModeWindow(Action open)
    {
        var before = OwnedWindows.ToList();
        open();
        _modeWindows = OwnedWindows.Except(before).ToList();
    }

    private void ShowModeMenu()
    {
        if (GameModeToggle == null) return;
        var menu = new ContextMenu();
        foreach (var (mode, title) in ModeItems)
        {
            if (mode == EditorMode.Game && !SupportsGameTools) continue;
            var m = mode;
            var item = new MenuItem { Header = title, ToggleType = MenuItemToggleType.Radio, GroupName = "EditorMode", IsChecked = _pickedMode == m };
            item.Click += (_, _) =>
            {
                _pickedMode = m;
                EngineSettings.Set(ModePickKey, m.ToString());
                if (CanToggleGame) { _lastGameToggle = DateTime.UtcNow; SetEditorMode(m); }
            };
            menu.Items.Add(item);
        }
        menu.Open(GameModeToggle);
    }

    // Shift+Click, the chevron, or a 2 second hold open the menu; a plain click flips Editor <-> the picked mode
    private void WireModeSwitch()
    {
        if (GameModeToggle == null) return;
        GameModeToggle.AddHandler(PointerPressedEvent, (_, e) =>
        {
            var pt = e.GetCurrentPoint(GameModeToggle);
            if (!pt.Properties.IsLeftButtonPressed) return;
            _modeHoldFired = false;
            _modeHold?.Stop();
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                e.Handled = true;   // the switch must not flip
                _modeHoldFired = true;
                ShowModeMenu();
                return;
            }
            _modeHold = new DispatcherTimer(TimeSpan.FromMilliseconds(ModeHoldMs), DispatcherPriority.Input, (_, _) =>
            {
                _modeHold?.Stop();
                _modeHoldFired = true;
                ShowModeMenu();
            });
            _modeHold.Start();
        }, RoutingStrategies.Tunnel, handledEventsToo: false);
        // a menu opened by shift / hold must not also flip the switch on release
        GameModeToggle.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            _modeHold?.Stop();
            if (_modeHoldFired) { e.Handled = true; _modeHoldFired = false; }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        if (GameModeSelector != null) GameModeSelector.Click += (_, _) => ShowModeMenu();
        GameModeToggle.AddHandler(PointerCaptureLostEvent, (_, _) => _modeHold?.Stop(), RoutingStrategies.Bubble, handledEventsToo: true);
    }
}
