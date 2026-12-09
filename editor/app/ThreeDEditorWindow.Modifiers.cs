using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Inspector "MODIFIERS" panel: the selected object's modifier stack (Bridge/Modifiers.cs). The list lives in
// _modifiers (the working copy, like the other inspector state) and is written back through SaveActive /
// CurrentGeometry. Every change re-evaluates the stack on a worker thread via RebuildCubeMesh.
public partial class ThreeDEditorWindow
{
    private List<ModifierData> _modifiers = new();
    private string? _modifierErrors;

    private static readonly IBrush CardBg = new SolidColorBrush(Color.Parse("#0E0E16"));
    private static readonly IBrush CardBorder = new SolidColorBrush(Color.Parse("#22222E"));
    private static readonly IBrush Gold = new SolidColorBrush(Color.Parse("#FFC94A"));
    private static readonly IBrush TextMain = new SolidColorBrush(Color.Parse("#F0F0F5"));
    private static readonly IBrush TextDim = new SolidColorBrush(Color.Parse("#888899"));
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#E5484D"));

    private void InitModifierUi()
    {
        if (BtnAddModifier == null) return;
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var group in ModifierDefs.All.GroupBy(d => d.Category))
        {
            var cat = new MenuItem { Header = group.Key };
            foreach (var def in group.OrderBy(d => d.Title))
            {
                var item = new MenuItem { Header = def.Title, Tag = def.Type };
                item.Click += (_, _) => AddModifier(def.Type);
                cat.Items.Add(item);
            }
            flyout.Items.Add(cat);
        }
        BtnAddModifier.Flyout = flyout;
        RebuildModifierUi();
    }

    private GeometryNodesWindow? _geoWindow;
    private void OpenGeometryNodes(ModifierData m)
    {
        _geoWindow?.Close();
        string owner = _activeId ?? "";
        _geoWindow = new GeometryNodesWindow(m.Graph, m.Name, json =>
        {
            // the editor may have moved on to another object: only write into the one we opened from
            if (_activeId != owner || !_modifiers.Contains(m)) return;
            m.Graph = json;
            ModifiersChanged(rebuildUi: false);
            MarkChanged("Edit node tree");
        });
        _geoWindow.Closed += (_, _) => { _geoWindow = null; RebuildModifierUi(); };
        _geoWindow.Show(this);
    }

    private void AddModifier(string type)
    {
        if (Active == null) { AppendLog("[EDITOR] Select a mesh object to add a modifier"); return; }
        var m = ModifierDefs.Create(type, _modifiers.Select(x => x.Name));
        _modifiers.Add(m);
        AppendLog($"[EDITOR] Added modifier {m.Name}");
        ModifiersChanged(rebuildUi: true);
    }

    private void ModifiersChanged(bool rebuildUi)
    {
        if (rebuildUi) RebuildModifierUi();
        if (Active == null) return;
        if (_isSculpted) { _isSculpted = false; AppendLog("[EDITOR] Modifier stack changed: sculpted detail replaced by the stack's result"); }
        RebuildCubeMesh();
    }

    // Stack evaluation result from RebuildCubeMesh: errors are shown on the panel.
    private void ShowModifierErrors(IReadOnlyList<string> errors)
    {
        _modifierErrors = errors.Count == 0 ? null : string.Join("\n", errors);
        if (TxtModifierInfo == null) return;
        TxtModifierInfo.Text = _modifierErrors ?? (_modifiers.Count == 0 ? "No modifiers. The mesh is its base cage." : "");
        TxtModifierInfo.Foreground = _modifierErrors != null ? ErrorBrush : TextDim;
        TxtModifierInfo.IsVisible = TxtModifierInfo.Text.Length > 0;
        foreach (var e in errors) AppendLog("[EDITOR] Modifier " + e);
    }

    private void RebuildModifierUi()
    {
        if (ModifierList == null) return;
        ModifierList.Children.Clear();
        for (int i = 0; i < _modifiers.Count; i++) ModifierList.Children.Add(BuildModifierCard(_modifiers[i], i));
        ShowModifierErrors(Array.Empty<string>());
        RefreshNodePanel();   // Node mode: the panel follows the active object's Geometry Nodes modifier
    }

    private Control BuildModifierCard(ModifierData m, int index)
    {
        var def = ModifierDefs.Find(m.Type);
        var body = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6, 0, 0), IsVisible = m.Expanded };

        // header: [x] Name .......... ^ v Apply X
        var header = new DockPanel { LastChildFill = true };
        var enabled = new CheckBox { IsChecked = m.Enabled, VerticalAlignment = VerticalAlignment.Center, MinWidth = 0, Margin = new Thickness(0, 0, 4, 0) };
        ToolTip.SetTip(enabled, "Show in viewport (enable / disable)");
        enabled.IsCheckedChanged += (_, _) => { m.Enabled = enabled.IsChecked == true; ModifiersChanged(rebuildUi: false); };
        DockPanel.SetDock(enabled, Dock.Left);
        header.Children.Add(enabled);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        DockPanel.SetDock(buttons, Dock.Right);
        buttons.Children.Add(SmallButton("▲", "Move up", index > 0, () => MoveModifier(index, -1)));
        buttons.Children.Add(SmallButton("▼", "Move down", index < _modifiers.Count - 1, () => MoveModifier(index, +1)));
        buttons.Children.Add(SmallButton("Apply", "Apply: bake this modifier (and any above it) into the base mesh", m.Enabled, () => ApplyModifier(index)));
        buttons.Children.Add(SmallButton("✕", "Remove", true, () => RemoveModifier(index)));
        header.Children.Add(buttons);

        var title = new Button
        {
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(2, 0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children =
                {
                    Glyph.Icon(m.Expanded ? "chevron_down" : "chevron_right", 10, TextDim),
                    new TextBlock { Text = m.Name, Foreground = m.Enabled ? TextMain : TextDim, FontSize = 10, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center },
                },
            },
        };
        title.Click += (_, _) => { m.Expanded = !m.Expanded; RebuildModifierUi(); };
        header.Children.Add(title);

        if (def != null)
            foreach (var p in def.Params) body.Children.Add(BuildParamRow(m, p));
        if (m.Type == "nodes")
        {
            m.Graph ??= GeoGraph.CreateDefault().ToJson();
            var g = GeoGraph.FromJson(m.Graph);
            body.Children.Add(new TextBlock { Text = $"{g.Nodes.Count} nodes, {g.Links.Count} links", Foreground = TextDim, FontSize = 10 });
            var edit = new Button { Content = "Edit Node Tree...", FontSize = 10, Padding = new Thickness(8, 2), Margin = new Thickness(0, 4, 0, 0) };
            edit.Click += (_, _) => { if (_bottomKind == "node") RefreshNodePanel(); else OpenGeometryNodes(m); };
            body.Children.Add(edit);
        }
        else if (def?.Params.Length == 0)
            body.Children.Add(new TextBlock { Text = "No settings.", Foreground = TextDim, FontSize = 10 });

        return new Border
        {
            Background = CardBg, BorderBrush = CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6),
            Child = new StackPanel { Children = { header, body } },
        };
    }

    private static Button SmallButton(string text, string tip, bool enabled, Action click)
    {
        var b = new Button
        {
            Content = Glyph.Content(text, 10), FontSize = 10, Padding = new Thickness(6, 1), MinHeight = 0, IsEnabled = enabled,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    private Control BuildParamRow(ModifierData m, ParamDef p)
    {
        var label = new TextBlock { Text = p.Label, Foreground = TextMain, FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Width = 100 };
        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(label, Dock.Left);
        row.Children.Add(label);
        switch (p.Kind)
        {
            case ParamKind.Bool:
            {
                var cb = new CheckBox { IsChecked = m.On(p.Key), MinWidth = 0 };
                cb.IsCheckedChanged += (_, _) => { m.P[p.Key] = cb.IsChecked == true ? 1 : 0; ModifiersChanged(rebuildUi: false); };
                row.Children.Add(cb);
                break;
            }
            case ParamKind.Enum:
            {
                var combo = new ComboBox { FontSize = 10, HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (var o in p.Options!) combo.Items.Add(new ComboBoxItem { Content = o });
                combo.SelectedIndex = Math.Clamp(m.I(p.Key), 0, p.Options!.Length - 1);
                combo.SelectionChanged += (_, _) => { m.P[p.Key] = combo.SelectedIndex; ModifiersChanged(rebuildUi: false); };
                row.Children.Add(combo);
                break;
            }
            default:
            {
                bool isInt = p.Kind == ParamKind.Int;
                var bar = new XimeProgressBar
                {
                    Minimum = p.Min,
                    Maximum = p.Max,
                    Value = m.Get(p.Key),
                    Step = isInt ? 1 : 0,
                    ProgressStyle = XimeProgressStyle.Pill,
                    IsSeekable = true,
                    ProgressColor = Color.Parse("#FFC94A"),
                    TrackColor = Color.Parse("#22222E"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Height = 22,
                    Margin = new Thickness(6, 2, 0, 2),
                };
                bar.ValueChanged += (_, e) =>
                {
                    double v = isInt ? Math.Round(e.NewValue) : e.NewValue;
                    m.P[p.Key] = (float)v;
                    ModifiersChanged(rebuildUi: false);
                };
                row.Children.Add(bar);
                break;
            }
        }
        return row;
    }

    private void MoveModifier(int index, int delta)
    {
        int j = index + delta;
        if (j < 0 || j >= _modifiers.Count) return;
        (_modifiers[index], _modifiers[j]) = (_modifiers[j], _modifiers[index]);
        ModifiersChanged(rebuildUi: true);
    }

    private void RemoveModifier(int index)
    {
        if (index < 0 || index >= _modifiers.Count) return;
        AppendLog($"[EDITOR] Removed modifier {_modifiers[index].Name}");
        _modifiers.RemoveAt(index);
        ModifiersChanged(rebuildUi: true);
    }

    // Blender's Apply: the stack up to this modifier becomes the object's base mesh (Edit Mode cage), and
    // those modifiers leave the stack; the ones below keep working on the new base.
    private void ApplyModifier(int index)
    {
        if (Active is not SceneObject o || index < 0 || index >= _modifiers.Count) return;
        if (_editMode) { AppendLog("[EDITOR] Leave Edit Mode (Tab) before applying a modifier"); return; }
        var res = ModifierStack.Evaluate(o.BaseCage, _modifiers, index + 1);
        if (res.Errors.Count > 0) { ShowModifierErrors(res.Errors); return; }
        try { res.Poly.Validate(); }
        catch (FormatException ex) { AppendLog($"[EDITOR] Apply failed: {ex.Message}"); return; }
        string names = string.Join(", ", _modifiers.Take(index + 1).Where(x => x.Enabled).Select(x => x.Name));
        o.BasePoly = res.Poly;
        _defaultCubeMesh = res.Poly.ToMesh();
        _modifiers.RemoveRange(0, index + 1);
        _isSculpted = false;
        AppendLog($"[EDITOR] Applied {names} to {o.Name}: base mesh now {res.Poly.VertCount} verts, {res.Poly.FaceCount} faces");
        RebuildModifierUi();
        if (ModifierStack.IsEmpty(_modifiers))
        {
            // nothing left on top: show the new cage right away (polygon edges in the viewport)
            _currentCubeMesh = _defaultCubeMesh;
            SaveActive();
            if (_isEngineLinked) SendPolyToEngine(o.Id, o.BaseCage);
            if (TxtVertexCount != null) TxtVertexCount.Text = res.Poly.VertCount.ToString();
            if (TxtFaceCount != null) TxtFaceCount.Text = res.Poly.FaceCount.ToString();
            MarkChanged("Apply Modifier");
        }
        else RebuildCubeMesh();
    }
}
