using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Fixed panel layouts per mode: the 3D viewport, the mode's panel, the Hierarchy, the Inspector and the Console are all always
// on screen (no tabs); only the mode's panel (under the viewport, next to the Console) changes:
//
//   Editor    Object / Edit mode -> Timeline     Sculpt mode -> Sculpt    (any interaction mode)
//   Animation Object / Edit mode -> Animation    (the Graph Editor, docked)
//   Node      Object / Edit mode -> Node         (the Geometry Nodes editor of the active object, docked)
//
// Animation and Node mode support Object and Edit mode only: Sculpt and Weight Paint are switched off when they start and are
// not offered while they are on.
public partial class ThreeDEditorWindow
{
    private string _bottomKind = "timeline";

    // false for the interaction modes ("object" | "edit" | "sculpt" | "weight") the current editor mode can't host
    private bool ModeSupports(string interaction) => _mode is EditorMode.Animation or EditorMode.Node ? interaction is "object" or "edit" : true;

    // the panel the current editor mode + interaction mode calls for
    private void RefreshBottomLayout()
    {
        string kind = _mode switch
        {
            EditorMode.Animation => "animation",
            EditorMode.Node => "node",
            _ => IsSculptMode ? "sculpt" : "timeline",
        };
        ShowBottomTab(kind);
    }

    // entering Animation / Node mode: leave the interaction modes it doesn't support
    private void LeaveUnsupportedInteractionModes()
    {
        if (ModeSupports("sculpt") && ModeSupports("weight")) return;
        if (IsSculptMode && ChkSculpt != null) ChkSculpt.IsChecked = false;
        if (_rigMode == RigMode.WeightPaint) SetRigMode(RigMode.Object);
        RefreshInteractionMode();
    }

    // ── the docked Animation panel: the Graph Editor ──
    private bool _graphDocked;

    private void ShowAnimationPanel()
    {
        if (_graphDocked && BottomHostPage.Child != null) { _graphWindow?.Refresh(); return; }
        if (_graphWindow != null && !_graphDocked) _graphWindow.Close();   // the floating one: the panel replaces it
        var g = new GraphEditorWindow(this, docked: true);
        _graphWindow = g;
        _graphDocked = true;
        BottomHostPage.Child = g.TakeBody();
    }

    private void HideAnimationPanel()
    {
        if (!_graphDocked) return;
        _graphDocked = false;
        _graphWindow = null;
        if (BottomHostPage.Child != null) BottomHostPage.Child = null;
    }

    // ── the docked UV panel: UVMap mode swaps the Inspector for the UV editor ──
    private bool _uvDocked;

    private void ShowUVPanel()
    {
        if (_uvDocked) { _uvWindow?.Refresh(); return; }
        _uvWindow?.Close();   // the floating one: the pane replaces it
        var w = new UVEditorWindow(this, docked: true);
        _uvWindow = w;
        _uvDocked = true;
        UVPane.Child = w.TakeBody();
        SetUVPane(true);
    }

    private void HideUVPanel()
    {
        if (!_uvDocked) return;
        _uvDocked = false;
        _uvWindow = null;
        UVPane.Child = null;
        SetUVPane(false);
    }

    // the pane beside the viewport (where the Script Code Editor docks in Game mode)
    private void SetUVPane(bool on)
    {
        var cols = GameSplitGrid.ColumnDefinitions;
        cols[0].Width = on ? new GridLength(460) : new GridLength(0);
        cols[0].MinWidth = on ? 260 : 0;
        cols[1].Width = on ? new GridLength(4) : new GridLength(0);
        GameSplitter.IsVisible = on;
        UVPane.IsVisible = on;
        if (IsVisible)
        {
            ResizeDockedViewportNow();
            if (_resizeDebounceTimer != null) { _isPendingResize = true; _resizeDebounceTimer.Stop(); _resizeDebounceTimer.Start(); }
        }
    }

    // ── the docked Node panel: the Geometry Nodes editor of the active object ──
    private ModifierData? _dockedNodesMod;
    private string? _dockedNodesOwner;

    // follows the selection: shows the active object's Geometry Nodes modifier, or says what to do
    private void RefreshNodePanel()
    {
        if (_bottomKind != "node" || BottomHostPage == null) return;
        var m = Active == null ? null : _modifiers.FirstOrDefault(x => x.Type == "nodes");
        if (m != null && ReferenceEquals(m, _dockedNodesMod) && _dockedNodesOwner == _activeId && BottomHostPage.Child != null) return;
        _dockedNodesMod = m;
        _dockedNodesOwner = _activeId;
        if (m == null) { BottomHostPage.Child = NodePanelPlaceholder(); return; }
        string owner = _activeId ?? "";
        var win = new GeometryNodesWindow(m.Graph, m.Name, json =>
        {
            // the editor may have moved on to another object: only write into the one this was opened from
            if (_activeId != owner || !_modifiers.Contains(m)) return;
            m.Graph = json;
            ModifiersChanged(rebuildUi: false);
            MarkChanged("Edit node tree");
        }, docked: true);
        BottomHostPage.Child = win.TakeBody();
    }

    private void HideNodePanel()
    {
        _dockedNodesMod = null;
        _dockedNodesOwner = null;
        if (BottomHostPage.Child != null) BottomHostPage.Child = null;
    }

    private Control NodePanelPlaceholder()
    {
        var text = new TextBlock
        {
            Text = Active == null ? "Select a mesh object to edit its Geometry Nodes." : "This object has no Geometry Nodes modifier.",
            Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center,
        };
        var panel = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center, Children = { text } };
        if (Active != null)
        {
            var add = new Button { Content = "Add Geometry Nodes", HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(12, 4) };
            add.Click += (_, _) => AddModifier("nodes");   // rebuilds the modifier list, which refreshes this panel
            panel.Children.Add(add);
        }
        return new Border { Background = new SolidColorBrush(Color.Parse("#0E0E14")), Child = panel };
    }
}
