using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Grease Pencil (Bridge/GreasePencil.cs + viewport_gpencil.inc): draw 2D strokes in the 3D view. The Grease Pencil
// window picks the tool (Draw / Erase / Off), the drawing plane, the brush and the layers; strokes are keyed per
// layer on the timeline (Auto Keying on = drawing on an unkeyed frame starts a new drawing there), with onion
// skinning of the neighbouring keys. Each stroke / erase is one undo step.
public partial class ThreeDEditorWindow
{
    private GreasePencilData _gp = new();
    private string _gpTool = "none";
    private readonly List<(GPLayerData layer, GPFrameData frame, GPStrokeData stroke)> _gpShown = new();
    private Border? _gpHost;          // the Grease Pencil panel: the third row of the right side panel, below the Inspector
    private GridSplitter? _gpSplit;
    private StackPanel? _gpPanel;
    private bool _buildingGp;

    private void BtnGreasePencil_Click(object? sender, RoutedEventArgs e)
    {
        if (_gpHost != null) { CloseGpPanel(); return; }
        var rows = RightSidePanel.RowDefinitions;
        _gpPanel = new StackPanel { Spacing = 5, Margin = new Thickness(10) };
        var close = new Button { Content = "✕", Padding = new Thickness(6, 2), Background = Brushes.Transparent };
        close.Click += (_, _) => CloseGpPanel();
        var head = new DockPanel { Height = 36, Margin = new Thickness(16, 0, 6, 0) };   // the Inspector's header
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        head.Children.Add(new TextBlock { Text = "Grease Pencil", Foreground = new SolidColorBrush(Color.Parse("#F2F2F4")), FontSize = 13, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var body = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        body.Children.Add(head);
        var sv = new ScrollViewer { Content = _gpPanel };
        ThemeInspector(sv);   // the Inspector's look: flat panel, rounded wells, 0.85 scale
        body.Children.Add(sv);
        _gpHost = new Border { Background = new SolidColorBrush(Color.Parse("#181818")), ClipToBounds = true, Child = body };
        _gpSplit = new GridSplitter { ResizeDirection = GridResizeDirection.Rows, ResizeBehavior = GridResizeBehavior.PreviousAndNext, ShowsPreview = false, ZIndex = 5 };
        _gpSplit.Classes.Add("panelSplitterH");
        Grid.SetRow(_gpSplit, 3); Grid.SetRow(_gpHost, 4);
        RightSidePanel.Children.Add(_gpSplit);
        RightSidePanel.Children.Add(_gpHost);
        rows[3].Height = new GridLength(4);
        rows[4].MinHeight = 120;
        rows[4].Height = new GridLength(280);
        if (_gp.Layers.Count == 0) _gp.Layers.Add(new GPLayerData { Name = "Lines" });
        SetGpTool("draw");
    }

    private void CloseGpPanel()
    {
        if (_gpHost == null) return;
        RightSidePanel.Children.Remove(_gpHost);
        if (_gpSplit != null) RightSidePanel.Children.Remove(_gpSplit);
        _gpHost = null; _gpSplit = null; _gpPanel = null;
        var rows = RightSidePanel.RowDefinitions;
        rows[3].Height = new GridLength(0);
        rows[4].MinHeight = 0;
        rows[4].Height = new GridLength(0);
        SetGpTool("none");
    }

    private void SetGpTool(string tool)
    {
        _gpTool = tool;
        if (_isEngineLinked)
            _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_gp_mode", data = new { tool, plane = _gp.Plane, radius = 14 } }));
        RebuildGpUi();
        if (tool != "none") AppendLog($"[EDITOR] Grease Pencil: {(tool == "draw" ? "Draw" : "Erase")} - left drag in the viewport (middle mouse still navigates)");
    }

    // what's visible at the current frame, plus onion-skin ghosts; ids index _gpShown
    private void SendGp()
    {
        if (!_isEngineLinked) return;
        _gpShown.Clear();
        var data = new List<float>();
        int frame = (int)MathF.Round(_anim.Frame);
        void Add(int id, GPStrokeData s, float[] col, float alpha)
        {
            if (s.Points.Length < 3) return;
            data.Add(id); data.Add(col[0]); data.Add(col[1]); data.Add(col[2]); data.Add(col.Length > 3 ? col[3] * alpha : alpha);
            data.Add(s.Thickness); data.Add(s.Points.Length / 3); data.AddRange(s.Points);
        }
        foreach (var layer in _gp.Layers.Where(l => l.Visible))
        {
            var keys = layer.Frames.OrderBy(f => f.Frame).ToList();
            var cur = layer.At(frame);
            if (_gp.Onion && cur != null)
            {
                int ci = keys.IndexOf(cur);
                for (int k = 1; k <= _gp.OnionBefore; k++)
                    if (ci - k >= 0) foreach (var s in keys[ci - k].Strokes) Add(-1, s, new[] { 0.95f, 0.3f, 0.25f, 1f }, 0.35f / k);
                for (int k = 1; k <= _gp.OnionAfter; k++)
                    if (ci + k < keys.Count) foreach (var s in keys[ci + k].Strokes) Add(-1, s, new[] { 0.3f, 0.85f, 0.4f, 1f }, 0.35f / k);
            }
            if (cur == null) continue;
            foreach (var s in cur.Strokes)
            {
                _gpShown.Add((layer, cur, s));
                Add(_gpShown.Count - 1, s, s.Color, layer.Opacity);
            }
        }
        _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_gp_strokes", data = new { data } }));
    }

    // "gp_stroke" from the engine: add to the active layer's drawing for this frame
    private void OnGpStroke(JsonElement root)
    {
        var pts = root.GetProperty("points").EnumerateArray().Select(v => v.GetSingle()).ToArray();
        if (pts.Length < 3) return;
        var layer = _gp.Active;
        if (layer.Locked) { AppendLog($"[EDITOR] Layer {layer.Name} is locked"); SendGp(); return; }
        int frame = (int)MathF.Round(_anim.Frame);
        var key = layer.Frames.FirstOrDefault(f => f.Frame == frame);
        if (key == null)
        {
            // Auto Keying: a new drawing on this frame; otherwise draw into the held drawing (or start the first one)
            key = BtnAutoKey?.IsChecked == true || layer.Frames.Count == 0 ? new GPFrameData { Frame = frame } : layer.At(frame);
            if (key != null && !layer.Frames.Contains(key)) layer.Frames.Add(key);
        }
        key!.Strokes.Add(new GPStrokeData { Points = pts, Color = (float[])_gp.BrushColor.Clone(), Thickness = _gp.BrushThickness });
        SendGp();
        RebuildGpUi();
        _ = RecordDiscrete("Grease Pencil stroke");
    }

    private void OnGpErase(JsonElement root)
    {
        int id = root.GetProperty("id").GetInt32();
        if (id < 0 || id >= _gpShown.Count) return;
        var (layer, frame, stroke) = _gpShown[id];
        if (layer.Locked) return;
        frame.Strokes.Remove(stroke);
        SendGp();
        _ = RecordDiscrete("Erase stroke");
    }

    // ── panel ──
    private void RebuildGpUi()
    {
        if (_gpPanel == null) return;
        _buildingGp = true;
        try { BuildGpUi(); }
        finally { _buildingGp = false; }
    }

    private void GpEdited(string label, bool rebuild = true)
    {
        SendGp();
        if (rebuild) RebuildGpUi();
        MarkChanged(label);
    }

    private void BuildGpUi()
    {
        var p = _gpPanel!;
        p.Children.Clear();
        TextBlock H(string t) => new() { Text = TitleCase(t), Foreground = new SolidColorBrush(Color.Parse("#F2F2F4")), FontSize = 13, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 4) };

        p.Children.Add(H("TOOL"));
        var tools = new WrapPanel();
        foreach (var (t, label) in new[] { ("draw", "✎ Draw"), ("erase", "⌫ Erase"), ("none", "Off (select)") })
        {
            var rb = new RadioButton { Content = Glyph.Content(label, 11), GroupName = "gptool", IsChecked = _gpTool == t, FontSize = 11, Margin = new Thickness(0, 0, 8, 0), Foreground = Brushes.White };
            rb.IsCheckedChanged += (_, _) => { if (!_buildingGp && rb.IsChecked == true) SetGpTool(t); };
            tools.Children.Add(rb);
        }
        p.Children.Add(tools);
        var plane = new ComboBox { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var s in new[] { "View (through the orbit centre)", "Floor (Y = 0)", "Front (Z = 0)", "Side (X = 0)" }) plane.Items.Add(s);
        plane.SelectedIndex = _gp.Plane;
        plane.SelectionChanged += (_, _) => { if (_buildingGp || plane.SelectedIndex < 0) return; _gp.Plane = plane.SelectedIndex; SetGpTool(_gpTool); MarkChanged("Drawing plane"); };
        p.Children.Add(Row("Plane", plane));

        p.Children.Add(H("BRUSH"));
        p.Children.Add(SliderRow("Thickness", 1, 40, _gp.BrushThickness, v => { if (!_buildingGp) _gp.BrushThickness = (float)v; }, def: Def(_gp, "BrushThickness")));
        p.Children.Add(SliderRow("Opacity", 0.05, 1, _gp.BrushColor[3], v => { if (!_buildingGp) _gp.BrushColor[3] = (float)v; }));
        var swatches = new WrapPanel();
        foreach (var hex in new[] { "0D0D10", "FFFFFF", "E03030", "F08020", "F0D040", "40C060", "3080F0", "8050D0", "D050A0", "808080" })
        {
            var c = Color.Parse("#" + hex);
            bool cur = Math.Abs(_gp.BrushColor[0] - c.R / 255f) < 0.01f && Math.Abs(_gp.BrushColor[1] - c.G / 255f) < 0.01f && Math.Abs(_gp.BrushColor[2] - c.B / 255f) < 0.01f;
            var b = new Button
            {
                Width = 24, Height = 24, Margin = new Thickness(0, 0, 4, 4), Background = new SolidColorBrush(c),
                BorderBrush = new SolidColorBrush(Color.Parse(cur ? "#FFC94A" : "#333344")), BorderThickness = new Thickness(cur ? 2 : 1),
            };
            b.Click += (_, _) => { _gp.BrushColor[0] = c.R / 255f; _gp.BrushColor[1] = c.G / 255f; _gp.BrushColor[2] = c.B / 255f; RebuildGpUi(); };
            swatches.Children.Add(b);
        }
        p.Children.Add(swatches);
        p.Children.Add(Row("Color", XimeColorPicker.Well(() => _gp.BrushColor, (r, g, b) =>
        {
            _gp.BrushColor[0] = r; _gp.BrushColor[1] = g; _gp.BrushColor[2] = b;   // the next stroke uses it
        }, height: 24)));

        p.Children.Add(H("LAYERS"));
        var list = new ListBox { MaxHeight = 160, FontSize = 11 };
        for (int i = _gp.Layers.Count - 1; i >= 0; i--)   // top layer first, like Blender
        {
            var l = _gp.Layers[i];
            int idx = i;
            var row = new DockPanel();
            var vis = new CheckBox { IsChecked = l.Visible, MinWidth = 0, Padding = new Thickness(0), Margin = new Thickness(0, 0, 4, 0) };
            ToolTip.SetTip(vis, "Visible");
            vis.IsCheckedChanged += (_, _) => { if (_buildingGp) return; l.Visible = vis.IsChecked == true; GpEdited("Layer visibility"); };
            var lk = new CheckBox { IsChecked = l.Locked, Content = Glyph.Content("🔒", 10), FontSize = 9, MinWidth = 0, Padding = new Thickness(2, 0) };
            ToolTip.SetTip(lk, "Locked (can't draw or erase)");
            lk.IsCheckedChanged += (_, _) => { if (_buildingGp) return; l.Locked = lk.IsChecked == true; GpEdited("Layer lock", rebuild: false); };
            DockPanel.SetDock(vis, Dock.Left); DockPanel.SetDock(lk, Dock.Right);
            row.Children.Add(vis); row.Children.Add(lk);
            row.Children.Add(new TextBlock { Text = $"{l.Name}  ({l.Frames.Count} key{(l.Frames.Count == 1 ? "" : "s")})", VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White });
            list.Items.Add(new ListBoxItem { Content = row, Tag = idx, Padding = new Thickness(4, 2) });
        }
        list.SelectedIndex = _gp.Layers.Count - 1 - _gp.ActiveLayer;
        list.SelectionChanged += (_, _) => { if (_buildingGp || list.SelectedItem is not ListBoxItem { Tag: int i }) return; _gp.ActiveLayer = i; RebuildGpUi(); };
        p.Children.Add(list);
        var lb = new WrapPanel();
        lb.Children.Add(Btn("Add Layer", "A new layer on top", () =>
        {
            _gp.Layers.Add(new GPLayerData { Name = SceneObject.UniqueName("Layer", _gp.Layers.Select(x => x.Name)) });
            _gp.ActiveLayer = _gp.Layers.Count - 1;
            GpEdited("Add layer");
        }));
        lb.Children.Add(Btn("Remove Layer", "Delete the active layer and its drawings", () =>
        {
            if (_gp.Layers.Count == 0) return;
            _gp.Layers.RemoveAt(_gp.ActiveLayer);
            _gp.ActiveLayer = Math.Max(0, _gp.ActiveLayer - 1);
            GpEdited("Remove layer");
        }));
        p.Children.Add(lb);
        var active = _gp.Active;
        var name = new TextBox { Text = active.Name, FontSize = 11 };
        name.LostFocus += (_, _) => { if ((name.Text ?? "").Trim().Length > 0 && name.Text != active.Name) { active.Name = name.Text!.Trim(); GpEdited("Rename layer"); } };
        p.Children.Add(Row("Name", name));
        p.Children.Add(SliderRow("Layer Opacity", 0, 1, active.Opacity, v => { if (_buildingGp) return; active.Opacity = (float)v; GpEdited("Layer opacity", rebuild: false); }, def: Def(active, "Opacity")));

        p.Children.Add(H("KEYFRAMES (ACTIVE LAYER)"));
        int frame = (int)MathF.Round(_anim.Frame);
        var keys = active.Frames.OrderBy(f => f.Frame).ToList();
        var keyRow = new WrapPanel();
        foreach (var k in keys)
        {
            var kf = k;
            var b = new Button { Content = kf.Frame.ToString(), FontSize = 10, Padding = new Thickness(6, 1), Margin = new Thickness(0, 0, 3, 3) };
            if (kf == active.At(frame)) b.BorderBrush = new SolidColorBrush(Color.Parse("#FFC94A"));
            ToolTip.SetTip(b, $"{kf.Strokes.Count} strokes - click to go to frame {kf.Frame}");
            b.Click += (_, _) => { SetFrame(kf.Frame); RebuildGpUi(); };
            keyRow.Children.Add(b);
        }
        if (keys.Count == 0) keyRow.Children.Add(Hint("No drawings yet - draw in the viewport."));
        p.Children.Add(keyRow);
        var kb = new WrapPanel();
        kb.Children.Add(Btn("Blank Key", "A new empty drawing at this frame", () =>
        {
            active.Frames.RemoveAll(f => f.Frame == frame);
            active.Frames.Add(new GPFrameData { Frame = frame });
            GpEdited("Insert blank keyframe");
        }));
        kb.Children.Add(Btn("Duplicate Key", "Copy the drawing shown now to this frame (to change it slightly)", () =>
        {
            if (active.At(frame) is not GPFrameData src || src.Frame == frame) return;
            var copy = src.Clone(); copy.Frame = frame;
            active.Frames.Add(copy);
            GpEdited("Duplicate keyframe");
        }));
        kb.Children.Add(Btn("Delete Key", "Remove the drawing keyed at this frame", () =>
        {
            if (active.Frames.RemoveAll(f => f.Frame == frame) > 0) GpEdited("Delete keyframe");
        }));
        kb.Children.Add(Btn("Clear", "Erase every stroke of the drawing shown now", () =>
        {
            if (active.At(frame) is GPFrameData f && f.Strokes.Count > 0) { f.Strokes.Clear(); GpEdited("Clear drawing"); }
        }));
        p.Children.Add(kb);

        p.Children.Add(H("ONION SKIN"));
        var onion = new CheckBox { Content = "Show neighbouring keys", IsChecked = _gp.Onion, FontSize = 11, Foreground = Brushes.White };
        onion.IsCheckedChanged += (_, _) => { if (_buildingGp) return; _gp.Onion = onion.IsChecked == true; GpEdited("Onion skin"); };
        p.Children.Add(onion);
        if (_gp.Onion)
        {
            p.Children.Add(SliderRow("Before", 0, 5, _gp.OnionBefore, v => { if (_buildingGp) return; _gp.OnionBefore = (int)Math.Round(v); GpEdited("Onion skin", rebuild: false); }, def: Def(_gp, "OnionBefore")));
            p.Children.Add(SliderRow("After", 0, 5, _gp.OnionAfter, v => { if (_buildingGp) return; _gp.OnionAfter = (int)Math.Round(v); GpEdited("Onion skin", rebuild: false); }, def: Def(_gp, "OnionAfter")));
        }
        p.Children.Add(Hint("Auto Keying (the record button on the timeline) on: drawing on a frame without a key starts a new drawing there - frame-by-frame animation."));
    }
}
