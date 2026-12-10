using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using HENGINE.Core;

namespace HENGINE;

// GAME Mode (HIDE's VOLTRIX switch): game scripts are Unity-style separated assets -
// edited in the docked SCRIPT ASSETS pane, attached in the Inspector's SCRIPTS section.
// The layout never swaps: GAME mode keeps the EDITOR arrangement (viewport left/center,
// side panel right) and only docks the script pane beside the viewport.
public partial class ThreeDEditorWindow
{
    private const string GameModeKey = "GameMode";

    /// <summary>
    /// Game making (scripting: the Scripts activity icon and panel, script assets, the script pane, the Inspector's SCRIPTS section, and the Game mode)
    /// and Play (BtnGamePlay, Ctrl+P) belong to GameWindow, which always has them on top of every 3D tool. The 3D window has none of it.
    /// </summary>
    protected virtual bool SupportsGameTools => false;

    private void ApplySuiteTools()
    {
        if (SupportsGameTools) return;
        Detach(NavCode);
        Detach(ScriptsView);
        Detach(MenuWordWrap);   // the code editor's setting
        Detach(BtnGamePlay);    // Play runs game scripts with live physics: a game tool
        Detach(TxtGamePlayState);
        Detach(ScriptPanel.GetLogicalAncestors().OfType<Expander>().FirstOrDefault());
    }

    // takes a control out of the tree (the code that still refers to it by name keeps a valid, unseen object)
    private static void Detach(Control? c)
    {
        switch (c?.Parent)
        {
            case Panel p: p.Children.Remove(c!); break;
            case ItemsControl ic: ic.Items.Remove(c); break;
            case ContentControl cc when ReferenceEquals(cc.Content, c): cc.Content = null; break;
            default: if (c != null) c.IsVisible = false; break;
        }
    }

    // HIDE's VOLTRIX cooldown: 0.75s after each switch the switch ignores presses, so spamming it can't restart the transition
    private const double GameCooldownSeconds = 0.75;
    private DateTime _lastGameToggle = DateTime.MinValue;
    private bool CanToggleGame => (DateTime.UtcNow - _lastGameToggle).TotalSeconds >= GameCooldownSeconds;
    private bool _syncingGameToggle;

    private void GameModeToggle_Changed(object? sender, RoutedEventArgs e)
    {
        if (_syncingGameToggle || GameModeToggle == null) return;
        bool want = GameModeToggle.IsChecked == true;
        if (!CanToggleGame) { SyncGameToggle(!want); return; }   // keeps the switch honest when a press was ignored
        _lastGameToggle = DateTime.UtcNow;
        SetEditorMode(want ? _pickedMode : EditorMode.Editor);
    }

    private void SyncGameToggle(bool on)
    {
        if (GameModeToggle == null || GameModeToggle.IsChecked == on) return;
        _syncingGameToggle = true;
        GameModeToggle.IsChecked = on;
        _syncingGameToggle = false;
    }

    // while cooling down the press is swallowed before the toggle can flip and start its thumb animation (no jitter)
    private void WireGameCooldown()
    {
        if (GameModeToggle == null) return;
        foreach (Control c in new Control[] { GameModeToggle, GameModeMenuBtn, GameModeSelector })
        {
            c.AddHandler(PointerPressedEvent, (_, e) => { if (!CanToggleGame) e.Handled = true; }, RoutingStrategies.Tunnel);
            c.AddHandler(KeyDownEvent, (_, e) => { if (!CanToggleGame && e.Key is Key.Space or Key.Enter) e.Handled = true; }, RoutingStrategies.Tunnel);
        }
    }

    private void SetGameMode(bool on)
    {
        if (GameSplitGrid == null || GameScriptPane == null || GameSplitter == null) return;
        var cols = GameSplitGrid.ColumnDefinitions;
        if (!on) StopIdeConnector();
        bool pane = on && !_externalEditor;   // the code lives in HIDE instead
        cols[0].Width = pane ? new GridLength(460) : new GridLength(0);
        cols[0].MinWidth = pane ? 260 : 0;
        cols[1].Width = pane ? new GridLength(4) : new GridLength(0);
        GameSplitter.IsVisible = pane;
        GameScriptPane.IsVisible = pane;
        if (pane) RebuildDockedScriptEditor();
        SyncGameToggle(on);
        EngineSettings.Set(GameModeKey, on);
        // The viewport and side panel never trade places: GAME mode keeps the EDITOR layout
        // (viewport left/center, Hierarchy/Inspector right) and only docks the SCRIPT ASSETS
        // pane beside the viewport. Swapping them across the screen was reported as incorrect.
        if (IsVisible)
        {
            ResizeDockedViewportNow();   // the viewport changed size with the pane
            if (_resizeDebounceTimer != null) { _isPendingResize = true; _resizeDebounceTimer.Stop(); _resizeDebounceTimer.Start(); }
        }
        if (pane) AppendLog("[EDITOR] GAME Mode: script assets beside the view (Ctrl+Enter applies, Ctrl+Alt+G toggles)");
    }

    // Read by ThreeDEditorWindow_SizeChanged to skip resizes mid-transition (kept for compatibility).
    private bool _gameSwapping;

    // restore the last state on open
    private void RestoreGameMode()
    {
        WireGameCooldown();
        WireGameHold();
        LoadPickedMode();
        if (SupportsGameTools && EngineSettings.GetBool(GameModeKey, false)) { _mode = EditorMode.Game; SetGameMode(true); UpdateModeLabel(); }
    }
}
