using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Physics (Bridge/Physics.cs) in the 3D editor: the PHYSICS card (per-object type and settings, scene gravity /
// wind / ground), baking the frame range into a cache, and playing the cache back on the timeline. Rigid
// bodies drive their entity's transform; cloth replaces its entity's mesh every frame.
public partial class ThreeDEditorWindow
{
    private PhysicsScene _physScene = new();
    private PhysicsCache? _physCache;
    private bool _physStale = true;
    private CancellationTokenSource? _bakeCts;
    private float _bakeProgress = -1;
    private bool _buildingPhysUi;

    private bool HasPhysics => _objects.Any(o => o.Physics.Type is PhysicsSettings.Active or PhysicsSettings.Cloth);
    private bool IsBaking => _bakeCts != null;

    // ── playback of the cache ──
    private void ApplyPhysicsAt(float frame)
    {
        if (_physCache is not PhysicsCache c || !_isEngineLinked) return;
        int i = c.Index(frame);
        string sel = GetSelectedEntityId();
        foreach (var (id, list) in c.Transforms)
        {
            // only objects that are rigid bodies NOW: a new object that reuses the id of a deleted, baked one must not inherit its motion
            if (FindObject(id) is not { } body || body.Physics.Type != PhysicsSettings.Active || list.Count == 0) continue;
            var t = list[Math.Min(i, list.Count - 1)];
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
        foreach (var (id, cloth) in c.Cloth)
        {
            if (FindObject(id) is not { } cb || cb.Physics.Type != PhysicsSettings.Cloth || cloth.Frames.Count == 0 || (_editMode && _editObjectId == id)) continue;
            var src = cloth.Frames[Math.Min(i, cloth.Frames.Count - 1)];
            var verts = new float[src.Length];
            for (int k = 0; k < verts.Length; k++) verts[k] = src[k] * 0.5f;   // viewport is half scale
            _controller.SendMessage(JsonSerializer.Serialize(new
            {
                type = "ipc_set_mesh", data = new { entity_id = id, verts, faces = cloth.Faces, uvs = cloth.CornerUV },
            }));
        }
    }

    // ── GAME physics ──
    // GAME play simulates live in the engine (the engine's hz_physics.cpp), not from the timeline bake: the same
    // per-object PHYSICS settings and scene gravity / wind / ground, sent just before ipc_play. Bounds go as mesh-space
    // half extents and centre (viewport half scale applied); the engine multiplies in each object's current scale.
    private void SendGamePhysics()
    {
        if (!_isEngineLinked) return;
        var bodies = new List<object>();
        foreach (var o in _objects)
        {
            var s = o.Physics;
            if (s.Type is not (PhysicsSettings.Active or PhysicsSettings.Passive or PhysicsSettings.Collision)) continue;
            var (half, center) = PhysicsMath.Bounds(o.Mesh.Verts, System.Numerics.Vector3.One);
            // Convex Hull: the model's hull (points at scale 1 around the bounding-box centre, faces as index triples); the engine scales it
            float[]? hullPts = null; int[]? hullFaces = null;
            if (s.Shape == PhysicsHull.ShapeName && PhysicsHull.Build(o.Mesh.Verts, center, out var hp, out var hf))
            {
                hullPts = hp.SelectMany(p => new[] { p.X, p.Y, p.Z }).ToArray(); hullFaces = hf;
            }
            bodies.Add(new
            {
                id = o.Id, type = s.Type, shape = s.Shape, mass = s.Mass, friction = s.Friction, bounciness = s.Bounciness,
                linear_damping = s.LinearDamping, angular_damping = s.AngularDamping,
                half = new[] { half.X, half.Y, half.Z }, center = new[] { center.X, center.Y, center.Z },
                hull_pts = hullPts, hull_faces = hullFaces,
            });
        }
        var w = _physScene.Wind;
        _controller.SendMessage(JsonSerializer.Serialize(new
        {
            type = "ipc_set_game_physics",
            data = new
            {
                bodies, gravity = _physScene.Gravity, ground = _physScene.GroundPlane, ground_height = _physScene.GroundHeight,
                wind = new[] { w.X, w.Y, w.Z },
                friction_scale = WeatherFrictionScale(),
            },
        }));
    }

    // ── bake ──
    private async Task<Dictionary<string, float[]>?> RequestSceneTransforms()
    {
        if (!_isEngineLinked) return null;
        var request = _sceneRequest;   // share a request that's already pending (a save / checkpoint asked first)
        if (request == null || request.Task.IsCompleted)
        {
            request = new TaskCompletionSource<Dictionary<string, float[]>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _sceneRequest = request;
            _controller.SendMessage("{\"type\": \"ipc_get_scene\"}");
        }
        var req = request.Task;
        var done = await Task.WhenAny(req, Task.Delay(3000));
        if (ReferenceEquals(_sceneRequest, request)) _sceneRequest = null;
        return done == req ? req.Result : null;
    }

    private async Task<bool> BakePhysics()
    {
        if (IsBaking) return false;
        if (!_isEngineLinked) { AppendLog("[PHYSICS] The engine isn't running"); return false; }
        if (!HasPhysics) { AppendLog("[PHYSICS] Nothing to simulate: give an object Rigid Body (Active) or Cloth"); return false; }
        StopPlayback();
        if (_physCache != null) FreeBake(quiet: true);
        SaveActive();
        SetFrame(_anim.FrameStart);    // animated objects to where the simulation starts
        var transforms = await RequestSceneTransforms();
        if (transforms == null) { AppendLog("[PHYSICS] The engine didn't report the scene - bake cancelled"); return false; }

        int start = _anim.FrameStart, end = _anim.FrameEnd;
        var inputs = new List<PhysicsBodyInput>();
        foreach (var o in _objects)
        {
            if (o.Physics.Type == PhysicsSettings.None) continue;
            var t = transforms.TryGetValue(o.Id, out var tr) && tr.Length >= 9 ? tr : FallbackTransform(o.Id);
            var inp = new PhysicsBodyInput
            {
                Id = o.Id, Name = o.Name, S = o.Physics.Clone(), Mesh = o.Mesh, Transform = (float[])t.Clone(),
                PinSelection = o.BasePoly?.Selection, CageVerts = o.BaseCage.Verts,
            };
            if (o.Physics.Animated && _anim.IsAnimated(o.Id))
            {
                inp.Kinematic = new float[end - start + 1][];
                for (int f = start; f <= end; f++) inp.Kinematic[f - start] = _anim.Evaluate(o.Id, f, t);
            }
            inputs.Add(inp);
        }

        _bakeCts = new CancellationTokenSource();
        var ct = _bakeCts.Token;
        _bakeProgress = 0;
        RebuildPhysicsUi();
        var scene = _physScene.Clone();
        scene.Env = BuildPhysicsEnv(transforms);   // the Ocean floats things, the Tornado pulls them, rain makes the ground slippery
        float fps = _anim.Fps;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        AppendLog($"[PHYSICS] Baking frames {start}-{end} ({inputs.Count} object{(inputs.Count == 1 ? "" : "s")})...");
        try
        {
            int lastPct = -1;
            var cache = await Task.Run(() => PhysicsSolver.Bake(inputs, scene, start, end, fps, p =>
            {
                int pct = (int)(p * 100);
                if (pct == lastPct) return;
                lastPct = pct;
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { _bakeProgress = p; UpdateBakeStatus(); });
            }, ct), ct);
            _physCache = cache;
            _physStale = false;
            AppendLog($"[PHYSICS] Baked {cache.FrameCount} frames in {sw.Elapsed.TotalSeconds:0.0}s");
            return true;
        }
        catch (OperationCanceledException) { AppendLog("[PHYSICS] Bake cancelled"); return false; }
        catch (Exception ex) { AppendLog($"[PHYSICS] Bake failed: {ex.Message}"); return false; }
        finally
        {
            _bakeCts?.Dispose();
            _bakeCts = null;
            _bakeProgress = -1;
            RebuildPhysicsUi();
            SetFrame(_anim.Frame);
        }
    }

    // Drops the cache and puts every simulated object back where / how it started.
    private void FreeBake(bool quiet = false)
    {
        var c = _physCache;
        _physCache = null;
        _physStale = true;
        if (c == null) return;
        if (_isEngineLinked)
        {
            foreach (var id in c.Transforms.Keys)
            {
                if (FindObject(id) == null || !c.InitialTransforms.TryGetValue(id, out var t)) continue;
                _lastTransforms[id] = t;
                _controller.SendMessage(JsonSerializer.Serialize(new
                {
                    type = "ipc_set_transform", data = new { }, entity_id = id,
                    px = t[0], py = t[1], pz = t[2], rx = t[3], ry = t[4], rz = t[5], sx = t[6], sy = t[7], sz = t[8],
                }));
            }
            foreach (var id in c.Cloth.Keys)
                if (FindObject(id) is SceneObject o)
                {
                    if (!o.IsSculpted && SceneObject.IsIdentity(o.Geometry)) SendPolyToEngine(o.Id, o.BaseCage);
                    else SendMeshToEngine(o.Id, o.Mesh);
                }
            if (Active is SceneObject a && c.InitialTransforms.TryGetValue(a.Id, out var st) && a.Id == GetSelectedEntityId())
            {
                _isSyncingFromEngine = true;
                _transformViewModel.Position = new HzVec3 { X = st[0], Y = st[1], Z = st[2] };
                _transformViewModel.Rotation = new HzVec3 { X = st[3], Y = st[4], Z = st[5] };
                _transformViewModel.Scale = new HzVec3 { X = st[6], Y = st[7], Z = st[8] };
                _isSyncingFromEngine = false;
            }
        }
        if (!quiet) AppendLog("[PHYSICS] Bake freed - objects are back at their start state");
        RebuildPhysicsUi();
    }

    // Space / play with an out-of-date simulation bakes first (Blender simulates on playback).
    private async void BakeThenPlay()
    {
        if (await BakePhysics()) { SetFrame(_anim.FrameStart); TogglePlayback(); }
    }
    private bool PlaybackNeedsBake => !_animPlaying && !IsBaking && HasPhysics && (_physStale || _physCache == null);

    private void PhysicsEdited(string label)
    {
        _physStale = true;
        UpdateBakeStatus();
        MarkChanged(label);
    }

    // ── PHYSICS card ──
    private void RebuildPhysicsUi()
    {
        if (PhysicsPanel == null) return;
        _buildingPhysUi = true;
        try { BuildPhysicsUi(); }
        finally { _buildingPhysUi = false; }
    }

    private TextBlock? _bakeStatus;
    private void UpdateBakeStatus()
    {
        if (_bakeStatus == null) return;
        _bakeStatus.Text = _bakeProgress >= 0 ? $"Baking... {_bakeProgress * 100:0}%"
            : _physCache == null ? (HasPhysics ? "Not baked - Bake, or press Play to simulate" : "No simulated objects")
            : _physStale ? $"Baked frames {_physCache.Start}-{_physCache.End} (settings changed - bake again)"
            : $"Baked frames {_physCache.Start}-{_physCache.End}";
        _bakeStatus.Foreground = new SolidColorBrush(Color.Parse(_physCache != null && !_physStale ? "#60C860" : "#888899"));
    }

    private Control PSlider(string label, double min, double max, double value, Action<float> set, string undo, double step = 0) =>
        SliderRow(label, min, max, value, v => { if (_buildingPhysUi) return; set((float)v); PhysicsEdited(undo); }, step, PhysicsDefaults.TryGetValue(label, out var d) ? d : null);

    // the settings' own defaults (PhysicsSettings / PhysicsScene), for the Reset in the right-click menu
    private static readonly Dictionary<string, double> PhysicsDefaults = new()
    {
        ["Mass (kg)"] = 1, ["Damping"] = 0.04, ["Ang. Damp"] = 0.1, ["Friction"] = 0.5, ["Bounciness"] = 0.1,
        ["Quality"] = 6, ["Stiffness"] = 0.9, ["Bending"] = 0.15, ["Air Damp"] = 0.02, ["Thickness"] = 0.02, ["Resolution"] = 900,
        ["Gravity"] = -9.81, ["Substeps"] = 10, ["Iterations"] = 10, ["Wind"] = 0, ["Wind Dir"] = 0,
    };

    // Mass: a number and a unit, from nanograms to gigatonnes (the physics keeps it in kg)
    private static readonly (string name, double kg)[] MassUnits =
        { ("ng", 1e-12), ("µg", 1e-9), ("mg", 1e-6), ("g", 1e-3), ("kg", 1), ("t", 1e3), ("kt", 1e6), ("Mt", 1e9), ("Gt", 1e12) };

    private Control MassRow(PhysicsSettings s)
    {
        int ui = 0;   // the biggest unit the mass is at least one of
        for (int i = MassUnits.Length - 1; i >= 0; i--) if (s.Mass / MassUnits[i].kg >= 1 - 1e-9) { ui = i; break; }
        var well = new ValueWell { Minimum = 0, Maximum = 1000, Format = "0.######", Value = s.Mass / MassUnits[ui].kg };
        well.DefaultValue = 1.0 / MassUnits[ui].kg;   // Reset: 1 kg
        var combo = new ComboBox { ItemsSource = MassUnits.Select(u => u.name).ToArray(), SelectedIndex = ui, FontSize = 11, Width = 70, Margin = new Thickness(6, 0, 0, 0) };
        void Apply(string undo)
        {
            if (_buildingPhysUi || combo.SelectedIndex < 0) return;
            s.Mass = (float)Math.Max(well.Value * MassUnits[combo.SelectedIndex].kg, 1e-12);
            PhysicsEdited(undo);
        }
        well.ValueChanged += _ => Apply("Mass");
        combo.SelectionChanged += (_, _) => { if (combo.SelectedIndex >= 0) well.DefaultValue = 1.0 / MassUnits[combo.SelectedIndex].kg; Apply("Mass unit"); };
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 3) };
        var l = Lbl("Mass", 84); Grid.SetColumn(well, 1); Grid.SetColumn(combo, 2);
        g.Children.Add(l); g.Children.Add(well); g.Children.Add(combo);
        return g;
    }

    private CheckBox PCheck(string text, bool value, Action<bool> set, string undo, string tip)
    {
        var cb = new CheckBox { Content = text, IsChecked = value, FontSize = 10, Foreground = new SolidColorBrush(Color.Parse("#F0F0F5")) };
        ToolTip.SetTip(cb, tip);
        cb.IsCheckedChanged += (_, _) => { if (_buildingPhysUi) return; set(cb.IsChecked == true); PhysicsEdited(undo); };
        return cb;
    }

    private ComboBox PCombo(IEnumerable<string> items, string current, Action<string> set, Func<string, string>? title = null)
    {
        var list = items.ToList();
        var cb = new ComboBox { FontSize = 10, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var it in list) cb.Items.Add(title?.Invoke(it) ?? it);
        cb.SelectedIndex = Math.Max(0, list.IndexOf(current));
        cb.SelectionChanged += (_, _) => { if (!_buildingPhysUi && cb.SelectedIndex >= 0) set(list[cb.SelectedIndex]); };
        return cb;
    }

    private void BuildPhysicsUi()
    {
        PhysicsPanel!.Children.Clear();
        var o = Active;
        if (o != null)
        {
            var s = o.Physics;
            PhysicsPanel.Children.Add(Row("Type", PCombo(PhysicsSettings.Types, s.Type, t =>
            {
                s.Type = t;
                PhysicsEdited($"Physics: {PhysicsSettings.Title(t)}");
                RebuildPhysicsUi();
            }, PhysicsSettings.Title)));

            switch (s.Type)
            {
                case PhysicsSettings.Active or PhysicsSettings.Passive:
                    PhysicsPanel.Children.Add(Row("Shape", PCombo(new[] { "Box", "Sphere", PhysicsHull.ShapeName }, s.Shape, v => { s.Shape = v; PhysicsEdited("Collision shape"); })));
                    if (s.Type == PhysicsSettings.Active)
                    {
                        PhysicsPanel.Children.Add(MassRow(s));
                        PhysicsPanel.Children.Add(PSlider("Damping", 0, 1, s.LinearDamping, v => s.LinearDamping = v, "Damping"));
                        PhysicsPanel.Children.Add(PSlider("Ang. Damp", 0, 1, s.AngularDamping, v => s.AngularDamping = v, "Angular damping"));
                    }
                    PhysicsPanel.Children.Add(PSlider("Friction", 0, 1, s.Friction, v => s.Friction = v, "Friction"));
                    PhysicsPanel.Children.Add(PSlider("Bounciness", 0, 1, s.Bounciness, v => s.Bounciness = v, "Bounciness"));
                    if (s.Type == PhysicsSettings.Passive)
                        PhysicsPanel.Children.Add(PCheck("Animated", s.Animated, v => s.Animated = v, "Animated collider", "Follow this object's keyframes and push active bodies"));
                    break;
                case PhysicsSettings.Cloth:
                    PhysicsPanel.Children.Add(PSlider("Quality", 1, 20, s.Quality, v => s.Quality = (int)MathF.Round(v), "Cloth quality"));
                    PhysicsPanel.Children.Add(PSlider("Stiffness", 0.05, 1, s.Stiffness, v => s.Stiffness = v, "Cloth stiffness"));
                    PhysicsPanel.Children.Add(PSlider("Bending", 0, 1, s.Bending, v => s.Bending = v, "Cloth bending"));
                    PhysicsPanel.Children.Add(PSlider("Air Damp", 0, 0.2, s.AirDamping, v => s.AirDamping = v, "Air damping"));
                    PhysicsPanel.Children.Add(PSlider("Friction", 0, 1, s.Friction, v => s.Friction = v, "Cloth friction"));
                    PhysicsPanel.Children.Add(PSlider("Thickness", 0.002, 0.1, s.Thickness, v => s.Thickness = v, "Cloth thickness"));
                    PhysicsPanel.Children.Add(PSlider("Resolution", 100, 4000, s.Resolution, v => s.Resolution = (int)MathF.Round(v), "Cloth resolution"));
                    PhysicsPanel.Children.Add(Row("Pin", PCombo(new[] { "None", "Top", "Top Corners", "Selected" }, s.Pin, v => { s.Pin = v; PhysicsEdited("Cloth pinning"); })));
                    PhysicsPanel.Children.Add(Hint("Selected pins the vertices selected in Edit Mode. Resolution subdivides the mesh for the simulation."));
                    break;
                case PhysicsSettings.Collision:
                    PhysicsPanel.Children.Add(Row("Shape", PCombo(new[] { "Box", "Sphere", PhysicsHull.ShapeName }, s.Shape, v => { s.Shape = v; PhysicsEdited("Collision shape"); })));
                    PhysicsPanel.Children.Add(PSlider("Friction", 0, 1, s.Friction, v => s.Friction = v, "Friction"));
                    PhysicsPanel.Children.Add(PCheck("Animated", s.Animated, v => s.Animated = v, "Animated collider", "Follow this object's keyframes"));
                    PhysicsPanel.Children.Add(Hint("Cloth and rigid bodies collide with this object but it isn't moved by them."));
                    break;
            }
        }
        else PhysicsPanel.Children.Add(Hint("Select a mesh object to give it physics."));

        // scene
        PhysicsPanel.Children.Add(new TextBlock { Text = "SCENE", Foreground = new SolidColorBrush(Color.Parse("#FFC94A")), FontSize = 10, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 8, 0, 2) });
        var sc = _physScene;
        PhysicsPanel.Children.Add(PSlider("Gravity", -30, 0, sc.Gravity, v => sc.Gravity = v, "Gravity"));
        PhysicsPanel.Children.Add(PSlider("Substeps", 1, 40, sc.Substeps, v => sc.Substeps = (int)MathF.Round(v), "Substeps", step: 1));
        PhysicsPanel.Children.Add(PSlider("Iterations", 1, 40, sc.SolverIterations, v => sc.SolverIterations = (int)MathF.Round(v), "Solver iterations", step: 1));
        PhysicsPanel.Children.Add(PCheck("Ground plane", sc.GroundPlane, v => sc.GroundPlane = v, "Ground plane", "An infinite floor at the grid"));
        PhysicsPanel.Children.Add(PSlider("Wind", 0, 20, sc.WindStrength, v => sc.WindStrength = v, "Wind strength"));
        PhysicsPanel.Children.Add(PSlider("Wind Dir", 0, 360, sc.WindDirection, v => sc.WindDirection = v, "Wind direction"));

        var btns = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        if (IsBaking) btns.Children.Add(Btn("Cancel", "Stop baking", () => _bakeCts?.Cancel()));
        else
        {
            btns.Children.Add(Btn("Bake", "Simulate the frame range into the cache", () => _ = BakePhysics()));
            if (_physCache != null) btns.Children.Add(Btn("Free Bake", "Delete the cache and restore the start state", () => FreeBake()));
        }
        PhysicsPanel.Children.Add(btns);
        _bakeStatus = new TextBlock { FontSize = 10, TextWrapping = TextWrapping.Wrap };
        PhysicsPanel.Children.Add(_bakeStatus);
        UpdateBakeStatus();
    }
}
