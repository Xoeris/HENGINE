using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Light and camera objects (Add > Light / Camera), Blender style. Lights are point / spot / sun / area with colour,
// power (W, or strength for sun), soft size and spot cone; they light the raster views and the path tracer.
// Cameras: the default HENGINE_CAMERA plus any added ones, each with its own lens / output settings; one is the
// active camera (Numpad 0 looks through it, F12 renders it). The directional DIRECTIONAL_LIGHT stays the sky's sun.
public partial class ThreeDEditorWindow
{
    private List<EditorProject.LightData> _lights = new();
    private List<EditorProject.CameraData> _extraCameras = new();
    private string _activeCamera = "CameraNode";
    private string _camUiId = "CameraNode";   // the camera the CAMERA card is showing
    private bool _buildingLightUi;

    public static readonly string[] LightTypes = { "Point", "Sun", "Spot", "Area" };
    static int LightTypeCode(string t) => t switch { "Spot" => 2, "Sun" => 3, "Area" => 4, _ => 1 };

    private EditorProject.LightData? FindLight(string? id) => _lights.FirstOrDefault(l => l.Id == id);
    private bool IsCameraId(string? id) => id == "CameraNode" || _extraCameras.Any(c => c.Id == id);
    private EditorProject.CameraSettings CamFor(string id) => id == "CameraNode" ? _camera : _extraCameras.FirstOrDefault(c => c.Id == id)?.Settings ?? _camera;
    private string CameraName(string id) => id == "CameraNode" ? BuiltinName("CameraNode") : _extraCameras.FirstOrDefault(c => c.Id == id)?.Name ?? id;

    // ── engine ──
    private void SendLight(EditorProject.LightData l)
    {
        if (!_isEngineLinked) return;
        _controller.SendMessage(JsonSerializer.Serialize(new
        {
            type = "ipc_set_light",
            data = new { id = l.Id, light_type = LightTypeCode(l.Type), color = l.Color, power = l.Power, radius = l.Radius, spot = l.SpotSize, blend = l.SpotBlend },
        }));
    }

    private void SendCameraFor(string id)
    {
        if (!_isEngineLinked) return;
        var c = CamFor(id);
        _controller.SendMessage(JsonSerializer.Serialize(new
        {
            type = "ipc_set_camera",
            data = new
            {
                id, focal = c.FocalLength, sensor = c.SensorWidth, clip_start = c.ClipStart, clip_end = c.ClipEnd, dof = c.DepthOfField,
                fstop = c.FStop, focus = c.FocusDistance, res_x = c.ResolutionX, res_y = c.ResolutionY, @lock = CamFor(_activeCamera).LockToView,
            },
        }));
    }

    private void SendLightsAndCameras()
    {
        if (!_isEngineLinked) return;
        foreach (var l in _lights) SendLight(l);
        SendCameraFor("CameraNode");
        foreach (var c in _extraCameras) SendCameraFor(c.Id);
        SendAllVfx();
        _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_active_camera", data = new { id = _activeCamera } }));
        SendCameraFor(_activeCamera);   // lock flag of the active one
    }

    private void SendTransformOf(string id, float[] t)
    {
        if (!_isEngineLinked) return;
        _controller.SendMessage(JsonSerializer.Serialize(new
        {
            type = "ipc_set_transform", data = new { }, entity_id = id,
            px = t[0], py = t[1], pz = t[2], rx = t[3], ry = t[4], rz = t[5], sx = t[6], sy = t[7], sz = t[8],
        }));
    }

    // ── add / remove ──
    private string NewSceneId(string prefix)
    {
        var used = new HashSet<string>(_objects.Select(o => o.Id).Concat(_lights.Select(l => l.Id)).Concat(_extraCameras.Select(c => c.Id)).Concat(_vfx.Select(v => v.Id)));
        int n = 1;
        while (used.Contains($"{prefix}{n}")) n++;
        return $"{prefix}{n}";
    }

    private IEnumerable<string> AllNames() => _objects.Select(o => o.Name).Concat(_lights.Select(l => l.Name)).Concat(_extraCameras.Select(c => c.Name)).Concat(_vfx.Select(v => v.Name));

    private void AddLight(string type) => _ = DiscreteEdit(() =>
    {
        var l = new EditorProject.LightData
        {
            Id = NewSceneId("Light"), Type = type, Name = SceneObject.UniqueName(type == "Sun" ? "Sun" : type + " Light", AllNames()),
            Power = type == "Sun" ? 1 : type == "Area" ? 400 : 1000, Radius = type == "Area" ? 1 : 0.1f,
        };
        _lights.Add(l);
        SendLight(l);
        // Blender puts new lights at the 3D cursor; here: above the scene, pointing down for spot / sun / area
        SendTransformOf(l.Id, type is "Point" ? new float[] { 0, 3, 0, 0, 0, 0, 1, 1, 1 } : new float[] { 0, 4, 0, -90, 0, 0, 1, 1, 1 });
        RebuildHierarchy();
        UpdateTreeViewSelection(l.Id);
        if (_isEngineLinked) _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_select_entity", entity_id = l.Id }));
        AppendLog($"[EDITOR] Added {l.Name}");
        return $"Add {l.Name}";
    });

    private void AddCamera() => _ = DiscreteEdit(() =>
    {
        var c = new EditorProject.CameraData { Id = NewSceneId("Camera"), Name = SceneObject.UniqueName("Camera", AllNames()), Settings = _camera.Clone() };
        c.Settings.LockToView = false;
        _extraCameras.Add(c);
        SendCameraFor(c.Id);
        SendTransformOf(c.Id, new float[] { 4.5f, 2.2f, 3.0f, -17.5f, 56.0f, 0, 1, 1, 1 });
        RebuildHierarchy();
        UpdateTreeViewSelection(c.Id);
        if (_isEngineLinked) _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_select_entity", entity_id = c.Id }));
        AppendLog($"[EDITOR] Added {c.Name} (Set Active Camera to look through it)");
        return $"Add {c.Name}";
    });

    // Delete for lights / added cameras; returns false for anything else.
    private bool DeleteLightOrCamera(string id)
    {
        if (FindLight(id) is { } l) { _lights.Remove(l); }
        else if (_extraCameras.FirstOrDefault(c => c.Id == id) is { } c)
        {
            _extraCameras.Remove(c);
            if (_activeCamera == id) SetActiveCamera("CameraNode", record: false);
        }
        else return false;
        _anim.Actions.Remove(id);
        if (_isEngineLinked) _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_remove_entity", data = new { entity_id = id } }));
        RebuildHierarchy();
        UpdateTreeViewSelection(null);
        return true;
    }

    private void SetActiveCamera(string id, bool record = true)
    {
        _activeCamera = IsCameraId(id) ? id : "CameraNode";
        if (_isEngineLinked) _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_active_camera", data = new { id = _activeCamera } }));
        SendCameraFor(_activeCamera);
        RebuildHierarchy();
        RebuildCameraUi();
        if (record) { AppendLog($"[EDITOR] Active camera: {CameraName(_activeCamera)}"); MarkChanged("Set active camera"); }
    }

    // ── LIGHT card ──
    private void RebuildLightUi()
    {
        if (LightObjProps == null) return;
        _buildingLightUi = true;
        try { BuildLightUi(); }
        finally { _buildingLightUi = false; }
    }

    private void LightEdited(EditorProject.LightData l, string label)
    {
        SendLight(l);
        MarkChanged(label);
    }

    private Control LSlider(EditorProject.LightData l, string label, double min, double max, double value, Action<float> set, string undo, double? def = null) =>
        SliderRow(label, min, max, value, v => { if (_buildingLightUi) return; set((float)v); LightEdited(l, undo); }, def: def);

    private void BuildLightUi()
    {
        var p = LightObjProps!;
        p.Children.Clear();
        if (FindLight(_selectedEntityId) is not { } l) return;
        var name = new TextBox { Text = l.Name, FontSize = 11 };
        void Rename()
        {
            var n = (name.Text ?? "").Trim();
            if (n.Length == 0 || n == l.Name) return;
            l.Name = SceneObject.UniqueName(n, AllNames().Where(x => x != l.Name));
            RebuildHierarchy();
            MarkChanged("Rename light");
        }
        name.LostFocus += (_, _) => Rename();
        name.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) Rename(); };
        p.Children.Add(Row("Name", name));

        var type = new ComboBox { FontSize = 10, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var t in LightTypes) type.Items.Add(t);
        type.SelectedIndex = Array.IndexOf(LightTypes, l.Type);
        type.SelectionChanged += (_, _) =>
        {
            if (_buildingLightUi || type.SelectedIndex < 0) return;
            l.Type = LightTypes[type.SelectedIndex];
            if (l.Type == "Sun" && l.Power > 50) l.Power = 3;
            else if (l.Type != "Sun" && l.Power < 10) l.Power = 1000;
            LightEdited(l, "Light type");
            RebuildLightUi();
        };
        p.Children.Add(Row("Type", type));

        var color = new TextBox { Text = ToHex(l.Color), FontSize = 10, FontFamily = new FontFamily("Consolas") };
        void SetColor()
        {
            var t = (color.Text ?? "").Trim().TrimStart('#');
            if (t.Length == 6 && uint.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
            {
                l.Color = new[] { (v >> 16 & 255) / 255f, (v >> 8 & 255) / 255f, (v & 255) / 255f };
                LightEdited(l, "Light colour");
            }
            else AppendLog("[EDITOR] Light colour: use #RRGGBB");
        }
        color.LostFocus += (_, _) => SetColor();
        color.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) SetColor(); };
        var lightWell = XimeColorPicker.Well(() => l.Color, (r, g, b) =>
        {
            l.Color = new[] { r, g, b };
            color.Text = ToHex(l.Color);
            LightEdited(l, "Light colour");
        }, width: 44, height: 24);
        lightWell.Margin = new Thickness(0, 0, 6, 0);
        var colorRow = new DockPanel();
        DockPanel.SetDock(lightWell, Dock.Left);
        colorRow.Children.Add(lightWell); colorRow.Children.Add(color);
        p.Children.Add(Row("Color", colorRow));
        var swatches = new WrapPanel();
        foreach (var (n, hex) in new[] { ("White", "FFFFFF"), ("Warm", "FFD8A8"), ("Candle", "FFB060"), ("Cool", "BFD8FF"), ("Red", "FF4030"), ("Green", "40FF70"), ("Blue", "4070FF") })
            swatches.Children.Add(Btn(n, "#" + hex, () => { color.Text = "#" + hex; SetColor(); }));
        p.Children.Add(swatches);

        if (l.Type == "Sun") p.Children.Add(LSlider(l, "Strength", 0, 20, l.Power, v => l.Power = v, "Sun strength", def: Def(l, "Power")));
        else p.Children.Add(LSlider(l, "Power (W)", 0, 10000, l.Power, v => l.Power = v, "Light power", def: Def(l, "Power")));
        p.Children.Add(LSlider(l, l.Type == "Area" ? "Size" : "Radius", 0, l.Type == "Area" ? 10 : 2, l.Radius, v => l.Radius = v, "Light size", def: Def(l, "Radius")));
        if (l.Type == "Spot")
        {
            p.Children.Add(LSlider(l, "Spot Size", 1, 180, l.SpotSize, v => l.SpotSize = v, "Spot size", def: Def(l, "SpotSize")));
            p.Children.Add(LSlider(l, "Blend", 0, 1, l.SpotBlend, v => l.SpotBlend = v, "Spot blend", def: Def(l, "SpotBlend")));
        }
        p.Children.Add(Hint(l.Type switch
        {
            "Sun" => "Parallel light from one direction (rotate it; it shines along its -Z). No shadows yet; the sky sun keeps casting them.",
            "Spot" => "A cone of light along the light's -Z. Rotate it with R, move it with G.",
            "Area" => "A large soft light (treated as a sphere of this size in Aetheris).",
            _ => "Shines in all directions, falling off with distance (1 / d²).",
        }));
    }

    static string ToHex(float[] c) => "#" + string.Concat(c.Take(3).Select(v => ((int)Math.Round(Math.Clamp(v, 0, 1) * 255)).ToString("X2")));
}
