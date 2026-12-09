using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Rigging (Bridge/Rigging.cs) in the 3D editor: the RIGGING card, the viewport's skin / pose / bone overlay,
// pose keyframes (I in Pose mode) and Weight Paint (the sculpt mask brush paints the active bone's weights).
public partial class ThreeDEditorWindow
{
    enum RigMode { Object, EditBones, Pose, WeightPaint }
    private RigMode _rigMode = RigMode.Object;
    private readonly Dictionary<string, float[]> _sentVerts = new();   // cage-space vertices last sent per entity
    private bool _buildingRigUi;

    private SceneObject? RigObject => Active is SceneObject o && o.Rig != null ? o : null;

    // ── engine sync ──
    private void AfterMeshSent(string id, float[] cageSpaceVerts)
    {
        _sentVerts[id] = cageSpaceVerts;
        if (FindObject(id) is SceneObject o && o.Rig != null) SendRig(o);
    }

    private void SendRig(SceneObject o)
    {
        if (!_isEngineLinked) return;
        var rig = o.Rig;
        if (rig == null || rig.Bones.Count == 0)
        {
            _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_clear_skin", entity_id = o.Id }));
            _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_bones", data = new { entity_id = o.Id, segs = Array.Empty<float>(), active = -1 } }));
            return;
        }
        try { rig.Validate(o.BaseCage.VertCount); }
        catch (FormatException ex) { AppendLog($"[EDITOR] {o.Name}: armature ignored ({ex.Message})"); o.Rig = null; SendRig(o); return; }
        if (rig.Weights.Count == 0 && !(_editMode && _editObjectId == o.Id))
        {
            rig.AutomaticWeights(o.BaseCage);   // new object, or the mesh's vertices changed in Edit Mode
            AppendLog($"[EDITOR] {o.Name}: vertex weights recomputed (Automatic Weights)");
        }
        bool isActive = o.Id == _activeId;
        bool rest = (_editMode && _editObjectId == o.Id) || (isActive && _rigMode is RigMode.EditBones or RigMode.WeightPaint);
        _controller.SendMessage(JsonSerializer.Serialize(new
        {
            type = "ipc_set_bones", data = new { entity_id = o.Id, segs = rig.BoneSegments(posed: !rest), active = isActive ? rig.Active : -1 },
        }));
        if (rest || rig.Weights.Count == 0 || !_sentVerts.TryGetValue(o.Id, out var verts))
        {
            _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_clear_skin", entity_id = o.Id }));
            return;
        }
        var (idx, w) = rig.SkinBuffers(o.BaseCage, verts);
        _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_skin", data = new { entity_id = o.Id, idx, w } }));
        SendPose(o);
    }

    private void SendPose(SceneObject o)
    {
        if (!_isEngineLinked || o.Rig is not RigData rig || rig.Bones.Count == 0) return;
        bool isActive = o.Id == _activeId;
        bool rest = (_editMode && _editObjectId == o.Id) || (isActive && _rigMode is RigMode.EditBones or RigMode.WeightPaint);
        _controller.SendMessage(JsonSerializer.Serialize(new
        {
            type = "ipc_set_bones", data = new { entity_id = o.Id, segs = rig.BoneSegments(posed: !rest), active = isActive ? rig.Active : -1 },
        }));
        if (!rest) _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_pose", data = new { entity_id = o.Id, mats = rig.SkinMatrices() } }));
    }

    // ── RIGGING card ──
    private void RebuildRigUi()
    {
        if (RigPanel == null) return;
        _buildingRigUi = true;
        try { BuildRigUi(); }
        finally { _buildingRigUi = false; }
    }

    private static TextBlock Lbl(string t, double w = 70) => new() { Text = t, Foreground = new SolidColorBrush(Color.Parse("#A4A4AD")), FontSize = 11.5, FontWeight = FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center, Width = w };
    private static TextBlock Hint(string t) => new() { Text = t, Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 10, TextWrapping = TextWrapping.Wrap };
    // a quiet yellow "+ New ..." link, as in the design reference
    private static Button LinkBtn(string t, string tip, Action a)
    {
        var b = new Button { Content = new TextBlock { Text = t, FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#FFC94A")) }, Background = Brushes.Transparent, Padding = new Thickness(0, 8), Margin = new Thickness(0, 2, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        ToolTip.SetTip(b, tip);
        b.Click += (_, _) => a();
        return b;
    }

    private static Button Btn(string t, string tip, Action a)
    {
        var b = new Button { Content = Glyph.Content(t, 11.5), FontSize = 11.5, Padding = new Thickness(10, 4), Margin = new Thickness(0, 0, 4, 4) };
        ToolTip.SetTip(b, tip);
        b.Click += (_, _) => a();
        return b;
    }

    private void BuildRigUi()
    {
        RigPanel!.Children.Clear();
        var o = Active;
        if (o == null) { RigPanel.Children.Add(Hint("Select a mesh object.")); return; }
        if (o.Rig == null)
        {
            RigPanel.Children.Add(Hint("No armature. Add one to pose and animate this mesh with bones."));
            RigPanel.Children.Add(Btn("Add Armature", "One bone through the mesh; add more in Edit Bones", AddArmature));
            return;
        }
        var rig = o.Rig;

        // mode
        var modes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(0, 0, 0, 6) };
        foreach (var (m, t, tip) in new[] { (RigMode.Object, "Object", "Rigged mesh follows the pose"), (RigMode.EditBones, "Edit Bones", "Place bones (rest pose)"),
                                             (RigMode.Pose, "Pose", "Rotate / move bones; I keys the active bone"), (RigMode.WeightPaint, "Weight Paint", "Paint the active bone's influence") })
        {
            var rb = new RadioButton { Content = t, GroupName = "RigMode", IsChecked = _rigMode == m, FontSize = 10, Classes = { "renderModeRadio" } };
            ToolTip.SetTip(rb, tip);
            rb.IsCheckedChanged += (_, _) => { if (rb.IsChecked == true && !_buildingRigUi) SetRigMode(m); };
            modes.Children.Add(rb);
        }
        RigPanel.Children.Add(modes);

        // bones
        var list = new ListBox { MaxHeight = 150, FontSize = 10, Margin = new Thickness(0, 0, 0, 4) };
        for (int i = 0; i < rig.Bones.Count; i++)
        {
            int depth = 0;
            for (int p = rig.Bones[i].Parent; p >= 0; p = rig.Bones[p].Parent) depth++;
            list.Items.Add(new ListBoxItem { Content = new string(' ', depth * 3) + rig.Bones[i].Name + (rig.Bones[i].IK ? "  (IK)" : ""), Padding = new Thickness(6, 2) });
        }
        list.SelectedIndex = rig.Active;
        list.SelectionChanged += (_, _) =>
        {
            if (_buildingRigUi || list.SelectedIndex < 0) return;
            rig.Active = list.SelectedIndex;
            if (_rigMode == RigMode.WeightPaint) PushWeightMask();
            SendPose(o);
            RebuildRigUi();
        };
        RigPanel.Children.Add(list);
        var boneBtns = new WrapPanel();
        boneBtns.Children.Add(Btn("Add Bone", "Extrude a child bone from the active bone's tail (E in Blender)", AddBone));
        boneBtns.Children.Add(Btn("Delete Bone", "Remove the active bone (children move to its parent)", DeleteBone));
        boneBtns.Children.Add(Btn("Remove Armature", "Delete the armature and weights", RemoveArmature));
        RigPanel.Children.Add(boneBtns);

        var bone = rig.ActiveBone;
        if (bone == null) return;
        var name = new TextBox { Text = bone.Name, FontSize = 10 };
        name.LostFocus += (_, _) => RenameBone(name.Text ?? "");
        name.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) RenameBone(name.Text ?? ""); };
        RigPanel.Children.Add(Row("Name", name));

        switch (_rigMode)
        {
            case RigMode.EditBones:
            {
                var parent = new ComboBox { FontSize = 10, HorizontalAlignment = HorizontalAlignment.Stretch };
                parent.Items.Add("(none)");
                for (int i = 0; i < rig.Bones.Count; i++) parent.Items.Add(rig.Bones[i].Name);
                parent.SelectedIndex = bone.Parent + 1;
                parent.SelectionChanged += (_, _) =>
                {
                    int np = parent.SelectedIndex - 1;
                    int bi = rig.Active;
                    // parents must come before children and never be a descendant
                    for (int p = np; p >= 0; p = rig.Bones[p].Parent) if (p == bi) return;
                    if (np >= bi) { AppendLog("[EDITOR] Pick a parent listed above the bone"); return; }
                    bone.Parent = np;
                    RigEdited("Set bone parent");
                };
                RigPanel.Children.Add(Row("Parent", parent));
                RigPanel.Children.Add(VecRow("Head", bone.Head, -5, 5, () => RigEdited("Move bone head")));
                RigPanel.Children.Add(VecRow("Tail", bone.Tail, -5, 5, () => RigEdited("Move bone tail")));
                RigPanel.Children.Add(Hint("Coordinates are in the object's own space (the mesh spans about -1..1)."));
                break;
            }
            case RigMode.Pose:
            {
                var p = rig.PoseOf(bone.Name);
                RigPanel.Children.Add(VecRow("Rotation", p.Rot, -180, 180, () => PoseEdited()));
                RigPanel.Children.Add(VecRow("Location", p.Loc, -2, 2, () => PoseEdited()));
                RigPanel.Children.Add(VecRow("Scale", p.Scale, 0.05f, 3, () => PoseEdited()));
                var ik = new CheckBox { Content = "Inverse Kinematics (IK)", IsChecked = bone.IK, FontSize = 10, Foreground = new SolidColorBrush(Color.Parse("#F0F0F5")) };
                ik.IsCheckedChanged += (_, _) =>
                {
                    if (_buildingRigUi) return;
                    bone.IK = ik.IsChecked == true;
                    if (bone.IK)
                    {
                        // start the target at the bone's current tail so enabling IK doesn't jump
                        var world = rig.PoseMatrices();
                        var tip = Vector3.Transform(new Vector3(0, (bone.T - bone.H).Length(), 0), world[rig.Active]);
                        bone.IKTarget = new[] { tip.X, tip.Y, tip.Z };
                    }
                    RigEdited(bone.IK ? "Add IK" : "Remove IK");
                };
                RigPanel.Children.Add(ik);
                if (bone.IK)
                {
                    var chain = new NumericUpDown { Minimum = 1, Maximum = 16, Value = bone.IKChain, Increment = 1, FormatString = "0", FontSize = 10, Width = 84 };
                    chain.ValueChanged += (_, e) => { if (!_buildingRigUi && e.NewValue is decimal d) { bone.IKChain = (int)d; PoseEdited("IK chain length"); } };
                    RigPanel.Children.Add(Row("Chain", chain));
                    RigPanel.Children.Add(VecRow("IK Target", bone.IKTarget, -5, 5, () => PoseEdited("Move IK target")));
                }
                var pb = new WrapPanel();
                pb.Children.Add(Btn("◆ Key Bone (I)", "Keyframe the active bone's pose at the current frame", InsertPoseKeyframe));
                pb.Children.Add(Btn("Reset Pose", "Clear the active bone's rotation / location / scale (Alt+R/G/S)", () => { rig.Pose[bone.Name] = new BonePose(); PoseEdited("Clear pose"); RebuildRigUi(); }));
                pb.Children.Add(Btn("Reset All", "Clear every bone's pose", () => { rig.Pose.Clear(); PoseEdited("Clear all poses"); RebuildRigUi(); }));
                RigPanel.Children.Add(pb);
                break;
            }
            case RigMode.WeightPaint:
            {
                RigPanel.Children.Add(Hint($"Painting '{bone.Name}': drag on the mesh to add weight (red = 1), Ctrl to remove (blue = 0). Pick another bone in the list to paint it."));
                RigPanel.Children.Add(SliderRow("Radius", 0.02, 2, _wpRadius, v => { _wpRadius = v; SendWeightBrush(); }));
                RigPanel.Children.Add(SliderRow("Strength", 0.02, 1, _wpStrength, v => { _wpStrength = v; SendWeightBrush(); }));
                break;
            }
        }
        var wb = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        wb.Children.Add(Btn("Automatic Weights", "Weights from distance to the bones (Ctrl+P > With Automatic Weights)", AutoWeights));
        wb.Children.Add(Btn("Normalize All", "Make every vertex's weights add up to 1", () => { rig.NormalizeWeights(o.BaseCage.VertCount); RigEdited("Normalize weights"); if (_rigMode == RigMode.WeightPaint) PushWeightMask(); }));
        RigPanel.Children.Add(wb);
        RigPanel.Children.Add(Hint(rig.Weights.Count == 0 ? "No weights yet: press Automatic Weights so the mesh follows the bones." : $"{rig.Bones.Count} bones, weights for {rig.Weights.Count}."));
    }

    private Control Row(string label, Control c)
    {
        var d = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 4) };
        var l = Lbl(label);
        DockPanel.SetDock(l, Dock.Left);
        d.Children.Add(l);
        d.Children.Add(c);
        return d;
    }

    private Control VecRow(string label, float[] v, float min, float max, Action changed)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 2, 0, 4) };
        sp.Children.Add(new TextBlock { Text = TitleCase(label), Foreground = new SolidColorBrush(Color.Parse("#A4A4AD")), FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4) });
        for (int i = 0; i < 3; i++)
        {
            int k = i;
            var bar = new XimeProgressBar
            {
                Minimum = Math.Min(min, v[k]),
                Maximum = Math.Max(max, v[k]),
                Value = v[k],
                ProgressStyle = XimeProgressStyle.Pill,
                IsSeekable = true,
                ProgressColor = Color.Parse("#FFC94A"),
                TrackColor = Color.Parse("#22222E"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 2, 0, 2),
            };
            bar.ValueChanged += (_, e) =>
            {
                if (_buildingRigUi) return;
                v[k] = (float)e.NewValue;
                changed();
            };
            var d = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 1) };
            var axis = new TextBlock { Text = "XYZ"[k].ToString(), Width = 12, FontSize = 10, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center,
                                       Foreground = new SolidColorBrush(Color.Parse(k == 0 ? "#F05050" : k == 1 ? "#60C860" : "#5080F0")) };
            DockPanel.SetDock(axis, Dock.Left);
            d.Children.Add(axis);
            d.Children.Add(bar);
            sp.Children.Add(d);
        }
        return sp;
    }

    // The true default of a setting, for the Reset in a slider's right-click menu: the value a freshly created settings object holds
    // (lights, VFX and World tiles start with their own per-kind values, as when they are added).
    private static readonly Dictionary<Type, object> FreshSettings = new();
    private static double? Def(object? obj, string prop)
    {
        if (obj == null) return null;
        try
        {
            var t = obj.GetType();
            object? fresh;
            if (obj is EditorProject.LightData l)
                fresh = new EditorProject.LightData { Type = l.Type, Power = l.Type == "Sun" ? 3 : l.Type == "Area" ? 400 : 1000, Radius = l.Type == "Area" ? 1 : 0.1f };
            else if (obj is EditorProject.VfxData v)
            {
                var f = new EditorProject.VfxData { Kind = v.Kind, Mode = v.Mode, Rate = v.Kind == "Lightning" ? 12 : 20 };
                if (IsWorldKind(v.Kind)) ApplyWorldDefaults(f);
                fresh = f;
            }
            else if (!FreshSettings.TryGetValue(t, out fresh)) { fresh = Activator.CreateInstance(t); if (fresh != null) FreshSettings[t] = fresh; }
            if (fresh == null) return null;
            object? val = t.GetProperty(prop)?.GetValue(fresh) ?? t.GetField(prop)?.GetValue(fresh);
            return val is float or double or int or long or short or byte ? Convert.ToDouble(val) : null;
        }
        catch { return null; }
    }

    private Control SliderRow(string label, double min, double max, double value, Action<double> changed, double step = 0, double? def = null)
    {
        var well = new ValueWell { Minimum = min, Maximum = max, Step = step, Value = value, Format = step >= 1 ? "0" : "0.##" };
        if (def is double d0) well.DefaultValue = d0;   // else Reset puts back the value the field first showed
        well.ValueChanged += changed;
        var d = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 3) };
        var l = Lbl(label);
        l.Width = double.NaN; l.MinWidth = 84; l.MaxWidth = 120; l.TextWrapping = TextWrapping.Wrap; l.Margin = new Thickness(0, 0, 6, 0);   // long labels wrap instead of running under the value
        DockPanel.SetDock(l, Dock.Left);
        d.Children.Add(l);
        d.Children.Add(well);
        return d;
    }

    // ── operations ──
    private void RigEdited(string label)
    {
        if (RigObject is SceneObject o) SendRig(o);
        _ = RecordDiscrete(label);
    }

    private void PoseEdited(string label = "Pose bone")
    {
        if (RigObject is not SceneObject o) return;
        SendPose(o);
        if (BtnAutoKey?.IsChecked == true && _rigMode == RigMode.Pose) InsertPoseKeyframe(quiet: true);
        MarkChanged(label);
    }

    private void AddArmature()
    {
        if (Active is not SceneObject o) return;
        var cage = o.BaseCage;
        float minY = float.MaxValue, maxY = float.MinValue, cx = 0, cz = 0;
        for (int i = 0; i < cage.VertCount; i++) { minY = Math.Min(minY, cage.Verts[i * 3 + 1]); maxY = Math.Max(maxY, cage.Verts[i * 3 + 1]); cx += cage.Verts[i * 3]; cz += cage.Verts[i * 3 + 2]; }
        cx /= Math.Max(1, cage.VertCount); cz /= Math.Max(1, cage.VertCount);
        o.Rig = new RigData();
        o.Rig.Bones.Add(new Bone { Name = "Bone", Head = new[] { cx, minY, cz }, Tail = new[] { cx, minY + (maxY - minY) * 0.5f, cz } });
        o.Rig.Bones.Add(new Bone { Name = "Bone.001", Parent = 0, Head = new[] { cx, minY + (maxY - minY) * 0.5f, cz }, Tail = new[] { cx, maxY, cz } });
        o.Rig.AutomaticWeights(cage);
        _rigMode = RigMode.Pose;
        AppendLog($"[EDITOR] {o.Name}: armature added (2 bones, automatic weights). Pose mode: rotate the bones in the RIGGING card.");
        RebuildRigUi();
        RigEdited("Add Armature");
    }

    private void RemoveArmature()
    {
        if (RigObject is not SceneObject o) return;
        SetRigMode(RigMode.Object);
        o.Rig = null;
        if (_anim.Actions.TryGetValue(o.Id, out var list)) list.RemoveAll(c => c.IsPose);
        PruneEmptyCurves();
        SendRig(o);
        RebuildRigUi();
        UpdateAnimationUi();
        _ = RecordDiscrete("Remove Armature");
    }

    private void AddBone()
    {
        if (RigObject is not SceneObject o || o.Rig!.ActiveBone is not Bone parent) return;
        var rig = o.Rig;
        var dir = parent.T - parent.H;
        var tail = parent.T + dir * 0.8f;
        var b = new Bone { Name = rig.UniqueBoneName(parent.Name), Parent = rig.Active, Head = (float[])parent.Tail.Clone(), Tail = new[] { tail.X, tail.Y, tail.Z } };
        rig.Bones.Add(b);
        rig.Active = rig.Bones.Count - 1;
        if (_rigMode == RigMode.Object) _rigMode = RigMode.EditBones;
        RebuildRigUi();
        RigEdited("Add bone");
    }

    private void DeleteBone()
    {
        if (RigObject is not SceneObject o || o.Rig!.ActiveBone is not Bone b) return;
        var rig = o.Rig;
        int bi = rig.Active;
        if (rig.Bones.Count == 1) { RemoveArmature(); return; }
        foreach (var c in rig.Bones) { if (c.Parent == bi) c.Parent = b.Parent; else if (c.Parent > bi) c.Parent--; }
        rig.Bones.RemoveAt(bi);
        rig.Weights.Remove(b.Name);
        rig.Pose.Remove(b.Name);
        if (_anim.Actions.TryGetValue(o.Id, out var list)) list.RemoveAll(c => c.IsPose && c.Bone == b.Name);
        PruneEmptyCurves();
        rig.Active = Math.Clamp(bi - 1, 0, rig.Bones.Count - 1);
        RebuildRigUi();
        UpdateAnimationUi();
        RigEdited("Delete bone");
    }

    private void RenameBone(string name)
    {
        if (RigObject is not SceneObject o || o.Rig!.ActiveBone is not Bone b) return;
        name = name.Trim();
        if (name.Length == 0 || name == b.Name || name.Contains(':')) return;
        name = o.Rig.UniqueBoneName(name);
        string old = b.Name;
        b.Name = name;
        if (o.Rig.Weights.Remove(old, out var w)) o.Rig.Weights[name] = w;
        if (o.Rig.Pose.Remove(old, out var p)) o.Rig.Pose[name] = p;
        _anim.RenameBone(o.Id, old, name);
        RebuildRigUi();
        RigEdited("Rename bone");
    }

    private void AutoWeights()
    {
        if (RigObject is not SceneObject o) return;
        o.Rig!.AutomaticWeights(o.BaseCage);
        if (_rigMode == RigMode.WeightPaint) PushWeightMask();
        AppendLog($"[EDITOR] {o.Name}: automatic weights for {o.Rig.Bones.Count} bones");
        RebuildRigUi();
        RigEdited("Automatic weights");
    }

    public void InsertPoseKeyframe() => InsertPoseKeyframe(quiet: false);
    private void InsertPoseKeyframe(bool quiet)
    {
        if (RigObject is not SceneObject o || o.Rig!.ActiveBone is not Bone b) return;
        float f = MathF.Round(_anim.Frame);
        _anim.InsertPoseKey(o.Id, b, o.Rig.PoseOf(b.Name), f);
        UpdateAnimationUi();
        if (!quiet)
        {
            AppendLog($"[EDITOR] Keyed bone '{b.Name}' at frame {f}");
            _ = RecordDiscrete("Insert pose keyframe");
        }
    }

    public bool InPoseMode => _rigMode == RigMode.Pose && RigObject != null;

    // ── modes ──
    private double _wpRadius = 0.25, _wpStrength = 0.5;

    private void SetRigMode(RigMode m)
    {
        if (m == _rigMode) return;
        var prev = _rigMode;
        _rigMode = m;
        if (prev == RigMode.WeightPaint) LeaveWeightPaint();
        if (m == RigMode.WeightPaint) EnterWeightPaint();
        if (RigObject is SceneObject o) SendRig(o);
        RebuildRigUi();
        RefreshInteractionMode();
    }

    private void EnterWeightPaint()
    {
        if (RigObject is not SceneObject o || !_isEngineLinked) return;
        if (_editMode) SetEditMode(false);
        if (ChkSculpt?.IsChecked == true) ChkSculpt.IsChecked = false;
        // paint on the cage itself so mask vertices are cage vertices
        SendPolyToEngine(o.Id, o.BaseCage);
        _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_select_entity", entity_id = o.Id }));
        _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_weight_mode", on = true }));
        PushWeightMask();
        SendWeightBrush();
        AppendLog("[EDITOR] Weight Paint: drag on the mesh to paint the active bone's weight (Ctrl removes)");
    }

    private void LeaveWeightPaint()
    {
        if (!_isEngineLinked) return;
        _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_weight_mode", on = false }));
        _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_sculpt_mask", op = "clear" }));
        SendSculptSettings();   // back to the Sculpt panel's own state (off unless it's switched on)
        SendCubeMeshToEngine();  // the evaluated mesh again (modifiers), then the skin
    }

    private void SendWeightBrush()
    {
        if (!_isEngineLinked || _rigMode != RigMode.WeightPaint) return;
        _controller.SendMessage(JsonSerializer.Serialize(new
        {
            type = "ipc_set_sculpt",
            data = new { enabled = true, brush = 15, radius = _wpRadius, strength = _wpStrength, falloff = 0, symmetry = 0, autosmooth = 0.0, front_only = true },
        }));
    }

    private void PushWeightMask()
    {
        if (RigObject is not SceneObject o || o.Rig!.ActiveBone is not Bone b) return;
        int vc = o.BaseCage.VertCount;
        var w = o.Rig.Weights.TryGetValue(b.Name, out var arr) && arr.Length == vc ? arr : new float[vc];
        _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_mask", data = new { entity_id = o.Id, values = w } }));
    }

    private void OnWeightsPainted(JsonElement root)
    {
        if (_rigMode != RigMode.WeightPaint || RigObject is not SceneObject o || o.Rig!.ActiveBone is not Bone b) return;
        if (root.GetProperty("entity_id").GetString() != o.Id) return;
        var v = root.GetProperty("values").EnumerateArray().Select(e => e.GetSingle()).ToArray();
        if (v.Length != o.BaseCage.VertCount) return;
        o.Rig.Weights[b.Name] = v;
        _ = RecordDiscrete($"Weight paint '{b.Name}'");
    }
}
