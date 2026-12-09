using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Shape keys (Bridge/ShapeKeys.cs) and drivers (Bridge/Drivers.cs): the SHAPE KEYS and DRIVERS cards, keying
// shape values on the timeline, editing a key's shape in Edit Mode, and evaluating drivers every frame.
public partial class ThreeDEditorWindow
{
    private List<DriverData> _drivers = new();
    private bool _buildingShapeUi;
    // key being edited in Edit Mode: object, key name, and the object's cage before (to restore the basis)
    private (string objId, string key, PolyData orig)? _shapeEdit;
    private readonly Dictionary<string, string> _shapeSig = new();   // object id -> last shown key values

    // ── display ──
    private void RefreshShapeDisplay(SceneObject o)
    {
        if (!_isEngineLinked || o.IsSculpted) return;
        if (o.Id == _activeId ? SceneObject.IsIdentity(CurrentGeometry()) : SceneObject.IsIdentity(o.Geometry))
        {
            SendPolyToEngine(o.Id, o.ShapedCage);
            return;
        }
        if (o.Id == _activeId) { RebuildCubeMesh(); return; }
        o.Mesh = BuildObjectMesh(o);
        SendMeshToEngine(o.Id, o.Mesh);
    }

    private static string ShapeSignature(SceneObject o) =>
        string.Join(";", o.ShapeKeys.Select(k => (k.Mute ? "m" : "") + k.Value.ToString("R", CultureInfo.InvariantCulture)));

    // keyed shape values, then drivers; objects whose key values changed are redrawn
    private void ApplyShapesAndDriversAt(float frame)
    {
        foreach (var o in _objects)
        {
            if (o.ShapeKeys.Count == 0 || !_anim.Actions.TryGetValue(o.Id, out var curves)) continue;
            foreach (var c in curves)
            {
                if (!c.IsShape || c.Keys.Count == 0) continue;
                var k = o.ShapeKeys.FirstOrDefault(x => x.Name == c.ShapeName);
                if (k != null) k.Value = c.Evaluate(frame);
            }
        }
        ApplyDrivers(frame);
        foreach (var o in _objects)
        {
            if (o.ShapeKeys.Count == 0 || o.ShapeEditing) continue;
            string sig = ShapeSignature(o);
            if (_shapeSig.TryGetValue(o.Id, out var old) && old == sig) continue;
            _shapeSig[o.Id] = sig;
            RefreshShapeDisplay(o);
        }
    }

    private double? DriverVariable(string name, float frame)
    {
        switch (name)
        {
            case "frame": return frame;
            case "time": return (frame - _anim.FrameStart) / Math.Max(_anim.Fps, 1);
            case "fps": return _anim.Fps;
        }
        // <object>.shape.<key>
        int si = name.IndexOf(".shape.", StringComparison.Ordinal);
        if (si > 0)
        {
            var o = _objects.FirstOrDefault(x => x.Name == name[..si]);
            var k = o?.ShapeKeys.FirstOrDefault(x => x.Name == name[(si + 7)..]);
            return k?.Value;
        }
        // <object>.<loc|rot|scale>.<x|y|z>
        var parts = name.Split('.');
        if (parts.Length < 3) return null;
        int axis = parts[^1] switch { "x" => 0, "y" => 1, "z" => 2, _ => -1 };
        int group = parts[^2] switch { "loc" or "location" => 0, "rot" or "rotation" => 3, "scale" => 6, _ => -1 };
        if (axis < 0 || group < 0) return null;
        string objName = string.Join(".", parts[..^2]);
        string? id = _objects.FirstOrDefault(x => x.Name == objName)?.Id
                     ?? _lights.FirstOrDefault(l => l.Name == objName)?.Id ?? (objName is "Camera" ? "CameraNode" : null);
        if (id == null) return null;
        var t = _lastTransforms.TryGetValue(id, out var lt) ? lt : FallbackTransform(id);
        return t[group + axis];
    }

    private void ApplyDrivers(float frame)
    {
        if (_drivers.Count == 0 || !_isEngineLinked) return;
        var moved = new Dictionary<string, float[]>();
        foreach (var d in _drivers)
        {
            if (!d.Enabled) continue;
            double v;
            try { v = DriverExpr.Evaluate(d.Expression, n => DriverVariable(n, frame)); }
            catch (Exception) { continue; }   // shown in the card; a broken driver just doesn't drive
            if (!double.IsFinite(v)) continue;
            if (d.IsShape)
            {
                var k = FindObject(d.TargetId)?.ShapeKeys.FirstOrDefault(x => x.Name == d.Path[6..]);
                if (k != null) k.Value = (float)v;
                continue;
            }
            if (!moved.TryGetValue(d.TargetId, out var t))
                moved[d.TargetId] = t = (float[])(_lastTransforms.TryGetValue(d.TargetId, out var lt) ? lt : FallbackTransform(d.TargetId)).Clone();
            t[d.Channel] = (float)v;
        }
        string sel = GetSelectedEntityId();
        foreach (var (id, t) in moved)
        {
            _lastTransforms[id] = t;
            _controller.SendMessage(JsonSerializer.Serialize(new
            {
                type = "ipc_set_transform", data = new { }, entity_id = id,
                px = t[0], py = t[1], pz = t[2], rx = t[3], ry = t[4], rz = t[5], sx = t[6], sy = t[7], sz = t[8],
            }));
            if (id == sel)
            {
                _isSyncingFromEngine = true;
                _transformViewModel.Position = new HzVec3 { X = t[0], Y = t[1], Z = t[2] };
                _transformViewModel.Rotation = new HzVec3 { X = t[3], Y = t[4], Z = t[5] };
                _transformViewModel.Scale = new HzVec3 { X = t[6], Y = t[7], Z = t[8] };
                _isSyncingFromEngine = false;
            }
        }
    }

    // a transform report from the engine (the user moved something): drivers reading it follow at once
    private void DriversAfterTransform(string id)
    {
        if (_drivers.Count == 0 || _animPlaying || _drivers.Any(d => d.TargetId == id && !d.IsShape)) return;
        ApplyShapesAndDriversAt(_anim.Frame);
    }

    // ── SHAPE KEYS card ──
    private void RebuildShapeKeysUi()
    {
        if (ShapeKeysPanel == null) return;
        _buildingShapeUi = true;
        try { BuildShapeKeysUi(); BuildDriversUi(); }
        finally { _buildingShapeUi = false; }
    }

    private void ShapeEdited(SceneObject o, string label, bool rebuild = false)
    {
        _shapeSig.Remove(o.Id);
        RefreshShapeDisplay(o);
        _shapeSig[o.Id] = ShapeSignature(o);
        MarkChanged(label);
        if (rebuild) RebuildShapeKeysUi();
    }

    private void BuildShapeKeysUi()
    {
        ShapeKeysPanel!.Children.Clear();
        var o = Active;
        if (o == null) { ShapeKeysPanel.Children.Add(Hint("Select a mesh object to give it shape keys.")); return; }
        if (o.IsSculpted) { ShapeKeysPanel.Children.Add(Hint("Shape keys work on the Edit Mode cage: enter Edit Mode once to turn the sculpt into the base mesh.")); return; }
        int vf = o.BaseCage.Verts.Length;

        if (_shapeEdit is { } se && se.objId == o.Id)
        {
            ShapeKeysPanel.Children.Add(Hint($"Editing key \"{se.key}\" - move vertices in Edit Mode (don't add or delete any), then leave Edit Mode (Tab)."));
            ShapeKeysPanel.Children.Add(Btn("Finish Key Edit", "Store the edited shape in the key and bring the Basis back", FinishShapeEdit));
            return;
        }

        var bar = new WrapPanel();
        bar.Children.Add(Btn(o.ShapeKeys.Count == 0 ? "Add Basis + Key" : "Add Key", "A new shape key (a copy of the Basis); edit it with Edit", () =>
        {
            var k = new ShapeKeyData { Name = ShapeKeyMath.UniqueName(o.ShapeKeys, $"Key {o.ShapeKeys.Count + 1}"), Verts = (float[])o.BaseCage.Verts.Clone() };
            o.ShapeKeys.Add(k);
            ShapeEdited(o, "Add Shape Key", rebuild: true);
        }));
        if (o.ShapeKeys.Count > 0)
            bar.Children.Add(Btn("New from Mix", "A key holding the current mix of all keys", () =>
            {
                o.ShapeKeys.Add(new ShapeKeyData { Name = ShapeKeyMath.UniqueName(o.ShapeKeys, "Mix"), Verts = (float[])o.ShapedCage.Verts.Clone() });
                ShapeEdited(o, "Shape Key from Mix", rebuild: true);
            }));
        ShapeKeysPanel.Children.Add(bar);
        if (o.ShapeKeys.Count == 0)
        {
            ShapeKeysPanel.Children.Add(Hint("Shape keys store alternative vertex positions (facial expressions, corrective shapes, morphs) blended by a value you can animate."));
            return;
        }
        ShapeKeysPanel.Children.Add(Hint("Basis = the Edit Mode mesh. Each key blends in by its value."));

        foreach (var k in o.ShapeKeys.ToList())
        {
            bool valid = k.Verts.Length == vf;
            var box = new StackPanel { Spacing = 2, Margin = new Thickness(0, 4, 0, 0) };
            var head = new DockPanel();
            var name = new TextBox { Text = k.Name, FontSize = 10, MinWidth = 90 };
            name.LostFocus += (_, _) =>
            {
                string nn = (name.Text ?? "").Trim();
                if (nn.Length == 0 || nn == k.Name || o.ShapeKeys.Any(x => x != k && x.Name == nn)) { name.Text = k.Name; return; }
                string old = k.Name;
                k.Name = nn;
                if (_anim.Actions.TryGetValue(o.Id, out var cl)) foreach (var c in cl.Where(c => c.IsShape && c.ShapeName == old)) c.Path = "shape:" + nn;
                foreach (var d in _drivers.Where(d => d.TargetId == o.Id && d.Path == "shape:" + old)) d.Path = "shape:" + nn;
                MarkChanged("Rename Shape Key");
            };
            var mute = new CheckBox { IsChecked = !k.Mute, FontSize = 10, Margin = new Thickness(4, 0, 0, 0) };
            ToolTip.SetTip(mute, "Enabled");
            mute.IsCheckedChanged += (_, _) => { if (_buildingShapeUi) return; k.Mute = mute.IsChecked != true; ShapeEdited(o, "Mute Shape Key"); };
            var btns = new StackPanel { Orientation = Orientation.Horizontal };
            btns.Children.Add(Btn("◆", "Insert a keyframe for this value at the current frame", () =>
            {
                _anim.Curve(o.Id, "shape:" + k.Name, 0, true).SetKey(_anim.Frame, k.Value);
                MarkChanged($"Key {k.Name}");
                AppendLog($"[EDITOR] Keyed shape {k.Name} = {k.Value:0.###} at frame {_anim.Frame:0}");
            }));
            btns.Children.Add(Btn("Edit", "Shape this key in Edit Mode", () => StartShapeEdit(o, k)));
            btns.Children.Add(Btn("✕", "Delete this key", () =>
            {
                o.ShapeKeys.Remove(k);
                if (_anim.Actions.TryGetValue(o.Id, out var cl)) cl.RemoveAll(c => c.IsShape && c.ShapeName == k.Name);
                _drivers.RemoveAll(d => d.TargetId == o.Id && d.Path == "shape:" + k.Name);
                ShapeEdited(o, "Delete Shape Key", rebuild: true);
            }));
            DockPanel.SetDock(btns, Dock.Right); DockPanel.SetDock(mute, Dock.Left);
            head.Children.Add(mute); head.Children.Add(btns); head.Children.Add(name);
            box.Children.Add(head);
            if (!valid) box.Children.Add(Hint("The mesh's vertex count changed since this key was made: it's ignored. Delete it and add a new one."));
            else
            {
                box.Children.Add(SliderRow("Value", k.Min, k.Max, Math.Clamp(k.Value, k.Min, k.Max), v =>
                {
                    if (_buildingShapeUi) return;
                    k.Value = (float)v;
                    _shapeSig.Remove(o.Id);
                    RefreshShapeDisplay(o);
                    _shapeSig[o.Id] = ShapeSignature(o);
                    if (BtnAutoKey?.IsChecked == true) _anim.Curve(o.Id, "shape:" + k.Name, 0, true).SetKey(_anim.Frame, k.Value);
                    MarkChanged("Shape Key Value");
                }));
                var range = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                range.Children.Add(new TextBlock { Text = "Range", FontSize = 10, Foreground = new SolidColorBrush(Color.Parse("#888899")), VerticalAlignment = VerticalAlignment.Center });
                range.Children.Add(NumBox(k.Min, -10, 10, v => { k.Min = Math.Min(v, k.Max - 0.01f); ShapeEdited(o, "Shape Key Range", rebuild: true); }));
                range.Children.Add(NumBox(k.Max, -10, 10, v => { k.Max = Math.Max(v, k.Min + 0.01f); ShapeEdited(o, "Shape Key Range", rebuild: true); }));
                box.Children.Add(range);
            }
            ShapeKeysPanel.Children.Add(box);
        }
    }

    private Control NumBox(float value, double min, double max, Action<float> set)
    {
        var n = new NumericUpDown { Value = (decimal)value, Minimum = (decimal)min, Maximum = (decimal)max, Increment = 0.1m, FontSize = 10, Width = 90, FormatString = "0.00" };
        n.ValueChanged += (_, e) => { if (!_buildingShapeUi && e.NewValue is decimal v) set((float)v); };
        return n;
    }

    private void StartShapeEdit(SceneObject o, ShapeKeyData k)
    {
        if (_editMode) { AppendLog("[EDITOR] Leave Edit Mode first, then press Edit on the key"); return; }
        if (k.Verts.Length != o.BaseCage.Verts.Length) return;
        var orig = o.BaseCage.Clone();
        var shaped = orig.Clone();
        shaped.Verts = (float[])k.Verts.Clone();
        o.BasePoly = shaped;
        o.ShapeEditing = true;
        _shapeEdit = (o.Id, k.Name, orig);
        if (o.Id == _activeId) _defaultCubeMesh = shaped.ToMesh();
        SetEditMode(true);
        if (!_editMode)
        {
            // Edit Mode couldn't start (engine not running...): undo the swap
            o.BasePoly = orig; o.ShapeEditing = false; _shapeEdit = null;
            return;
        }
        AppendLog($"[EDITOR] Editing shape key {k.Name}: move vertices, then Tab to store it");
        RebuildShapeKeysUi();
    }

    // Called when Edit Mode ends (and from the card's button): the edited positions go into the key, the
    // Basis comes back. Adding / deleting vertices while editing a key can't be stored: the Basis is restored.
    private void FinishShapeEdit()
    {
        if (_shapeEdit is not { } se) return;
        if (_editMode) { SetEditMode(false); return; }   // SetEditMode(false) calls back here
        _shapeEdit = null;
        if (FindObject(se.objId) is not SceneObject o) return;
        var edited = o.BaseCage;
        var k = o.ShapeKeys.FirstOrDefault(x => x.Name == se.key);
        bool same = edited.Verts.Length == se.orig.Verts.Length && edited.FaceSizes.AsSpan().SequenceEqual(se.orig.FaceSizes) && edited.Indices.AsSpan().SequenceEqual(se.orig.Indices);
        if (k != null && same)
        {
            k.Verts = (float[])edited.Verts.Clone();
            if (Math.Abs(k.Value) < 1e-6f) k.Value = 1;   // show the result
        }
        else AppendLog("[EDITOR] The key edit added or removed geometry, so it couldn't be stored - the mesh was restored");
        var basis = se.orig.Clone();
        if (same) basis.Selection = edited.Selection;
        o.BasePoly = basis;
        o.ShapeEditing = false;
        if (o.Id == _activeId) { _defaultCubeMesh = basis.ToMesh(); SaveActive(); }
        ShapeEdited(o, $"Edit Shape Key {se.key}", rebuild: true);
    }

    // ── DRIVERS card ──
    private void BuildDriversUi()
    {
        if (DriversPanel == null) return;
        DriversPanel.Children.Clear();
        string id = GetSelectedEntityId();
        var o = FindObject(id);
        bool isLight = _lights.Any(l => l.Id == id);
        if (string.IsNullOrEmpty(id) || (o == null && !isLight))
        {
            DriversPanel.Children.Add(Hint("Select an object to drive its properties with expressions."));
            return;
        }
        DriversPanel.Children.Add(Hint("Expressions run every frame. Variables: frame, time, and other objects' Name.loc.x / Name.rot.z / Name.scale.y / Name.shape.Key. Functions: sin cos abs min max clamp lerp noise ..."));
        var targets = new List<(string path, int index, string title)>();
        foreach (var (p, t) in new[] { ("location", "Location"), ("rotation", "Rotation"), ("scale", "Scale") })
            for (int i = 0; i < 3; i++) targets.Add((p, i, $"{t} {"XYZ"[i]}"));
        if (o != null) foreach (var k in o.ShapeKeys) targets.Add(("shape:" + k.Name, 0, "Shape " + k.Name));

        DriversPanel.Children.Add(Btn("Add Driver", "Drive a property of this object with an expression", () =>
        {
            var used = _drivers.Where(d => d.TargetId == id).Select(d => (d.Path, d.Index)).ToHashSet();
            var free = targets.FirstOrDefault(t => !used.Contains((t.path, t.index)));
            if (free.path == null) { AppendLog("[EDITOR] Every property of this object already has a driver"); return; }
            _drivers.Add(new DriverData { TargetId = id, Path = free.path, Index = free.index, Expression = free.path.StartsWith("shape:") ? "(sin(frame / 12) + 1) / 2" : "sin(frame / 12)" });
            DriversEdited("Add Driver", rebuild: true);
        }));

        foreach (var d in _drivers.Where(d => d.TargetId == id).ToList())
        {
            var box = new StackPanel { Spacing = 2, Margin = new Thickness(0, 4, 0, 0) };
            var head = new DockPanel();
            var on = new CheckBox { IsChecked = d.Enabled, FontSize = 10 };
            on.IsCheckedChanged += (_, _) => { if (_buildingShapeUi) return; d.Enabled = on.IsChecked == true; DriversEdited("Toggle Driver"); };
            var prop = new ComboBox { FontSize = 10, MinWidth = 120 };
            foreach (var t in targets) prop.Items.Add(t.title);
            prop.SelectedItem = d.Title;
            prop.SelectionChanged += (_, _) =>
            {
                if (_buildingShapeUi || prop.SelectedItem is not string s) return;
                var t = targets.First(x => x.title == s);
                d.Path = t.path; d.Index = t.index;
                DriversEdited("Driver Property");
            };
            var del = Btn("✕", "Remove this driver", () => { _drivers.Remove(d); DriversEdited("Remove Driver", rebuild: true); });
            DockPanel.SetDock(on, Dock.Left); DockPanel.SetDock(del, Dock.Right);
            head.Children.Add(on); head.Children.Add(del); head.Children.Add(prop);
            box.Children.Add(head);
            var expr = new TextBox { Text = d.Expression, FontSize = 10, FontFamily = new FontFamily("Consolas,Menlo,monospace") };
            var status = new TextBlock { FontSize = 10, TextWrapping = TextWrapping.Wrap };
            void Check()
            {
                try
                {
                    double v = DriverExpr.Evaluate(d.Expression, n => DriverVariable(n, _anim.Frame));
                    status.Text = $"= {v.ToString("0.####", CultureInfo.InvariantCulture)}";
                    status.Foreground = new SolidColorBrush(Color.Parse("#7FD08A"));
                }
                catch (Exception ex)
                {
                    status.Text = ex.Message;
                    status.Foreground = new SolidColorBrush(Color.Parse("#FF7070"));
                }
            }
            expr.LostFocus += (_, _) =>
            {
                if (expr.Text == d.Expression) return;
                d.Expression = expr.Text ?? "";
                Check();
                DriversEdited("Driver Expression");
            };
            expr.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { d.Expression = expr.Text ?? ""; Check(); DriversEdited("Driver Expression"); e.Handled = true; } };
            Check();
            box.Children.Add(expr);
            box.Children.Add(status);
            DriversPanel.Children.Add(box);
        }
    }

    private void DriversEdited(string label, bool rebuild = false)
    {
        ApplyShapesAndDriversAt(_anim.Frame);
        MarkChanged(label);
        if (rebuild) RebuildShapeKeysUi();
    }
}
