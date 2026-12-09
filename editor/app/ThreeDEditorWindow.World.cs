using System;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// World tiles (Add > World): Ocean, Mountain and Landscape. Each is an object you place (its icon is the tile's centre), listed in
// the Hierarchy, saved with the project and shown as procedural geometry by the viewport (Bridge/viewport/viewport_world.inc).
// They live in the VFX list (EditorProject.VfxData with Kind = Ocean | Mountain | Landscape), so duplicate, delete, rename, the eye /
// monitor toggles and save / load are the VFX objects' own; only the card (here) and the data sent to the engine differ.
public partial class ThreeDEditorWindow
{
    public static readonly string[] WorldKinds = { "Ocean", "Mountain", "Landscape" };
    private static bool IsWorldKind(string k) => k is "Ocean" or "Mountain" or "Landscape";
    private static int WorldKindCode(string k) => k switch { "Ocean" => 1, "Mountain" => 2, _ => 3 };

    private void SendWorld(EditorProject.VfxData v)
    {
        if (!_isEngineLinked) return;
        _controller.SendMessage(JsonSerializer.Serialize(new
        {
            type = "ipc_set_world",
            data = new
            {
                id = v.Id, kind = WorldKindCode(v.Kind), seed = v.WSeed, count = v.WCount, blend = v.WBlend, visible = v.Playing && !_disabledScene.Contains(v.Id),
                // size, height, scale, ruggedness, erosion, spread, snow line, vegetation, speed, foam, water level, deep colour, shallow colour
                @params = new[] { v.WSize, v.WHeight, v.WScale, v.WRugged, v.WErosion, v.WSpread, v.WSnow, v.WVeg, v.WSpeed, v.WFoam, v.WLevel,
                                  v.WDeep[0], v.WDeep[1], v.WDeep[2], v.WShallow[0], v.WShallow[1], v.WShallow[2] },
            },
        }));
    }

    private static void ApplyWorldDefaults(EditorProject.VfxData v)
    {
        switch (v.Kind)
        {
            case "Ocean": v.WSize = 1000; v.WHeight = 1.6f; v.WScale = 45; v.WRugged = 0.5f; v.WSpeed = 1; v.WFoam = 1; v.WLevel = 1.5f; break;
            case "Mountain": v.WSize = 2000; v.WHeight = 900; v.WCount = 1; v.WSpread = 0.6f; v.WRugged = 0.5f; v.WErosion = 0.5f; v.WSnow = 0.5f; v.WVeg = 0.6f; break;
            default: v.WSize = 1500; v.WHeight = 160; v.WScale = 260; v.WRugged = 0.5f; v.WErosion = 0.5f; v.WVeg = 0.6f; v.WSnow = 1.5f; v.WBlend = true; break;
        }
    }

    private void AddWorld(string kind) => _ = DiscreteEdit(() =>
    {
        if (!WorldKinds.Contains(kind)) kind = "Landscape";
        var v = new EditorProject.VfxData
        {
            Id = NewSceneId("Vfx"), Kind = kind, Name = SceneObject.UniqueName(kind, AllNames()), Mode = "Statical", WSeed = Random.Shared.Next(1, 999),
        };
        ApplyWorldDefaults(v);
        _vfx.Add(v);
        SendVfx(v);
        SendTransformOf(v.Id, new float[] { 0, 0, 0, 0, 0, 0, 1, 1, 1 });
        RebuildHierarchy();
        UpdateTreeViewSelection(v.Id);
        if (_isEngineLinked) _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_select_entity", entity_id = v.Id }));
        AppendLog($"[EDITOR] Added {v.Name}");
        return $"Add {v.Name}";
    });

    private static readonly (string name, double m)[] LengthUnits = { ("cm", 0.01), ("m", 1), ("km", 1000), ("mi", 1609.344), ("Mm", 1e6) };

    private void BuildWorldUi(EditorProject.VfxData v, Panel p)
    {
        TxtVfxSub.Text = $"World · {v.Kind}";
        var name = new TextBox { Text = v.Name, FontSize = 11 };
        void Rename()
        {
            var n = (name.Text ?? "").Trim();
            if (n.Length == 0 || n == v.Name) return;
            v.Name = SceneObject.UniqueName(n, AllNames().Where(x => x != v.Name));
            RebuildHierarchy();
            TxtVfxTitle.Text = v.Name;
            MarkChanged("Rename " + v.Kind);
        }
        name.LostFocus += (_, _) => Rename();
        name.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) Rename(); };
        p.Children.Add(Row("Name", name));

        Control S(string label, double min, double max, double value, Action<float> set, string undo, double? def = null) =>
            SliderRow(label, min, max, value, x => { if (_buildingVfxUi) return; set((float)x); VfxEdited(v, undo); }, def: def);
        // a length with its own unit (cm, m, km, mi, Mm), like Mass: the engine keeps metres
        Control Len(string label, double minM, double maxM, double valueM, Action<float> set, string undo, double? defM = null)
        {
            double cur = valueM;
            int ui = 1;   // the biggest unit the value is at least one of (metres when it is smaller than a metre)
            for (int i = LengthUnits.Length - 1; i >= 1; i--) if (Math.Abs(cur) / LengthUnits[i].m >= 1 - 1e-9) { ui = i; break; }
            var well = new ValueWell { Minimum = minM / LengthUnits[ui].m, Maximum = maxM / LengthUnits[ui].m, Format = "0.######", Value = cur / LengthUnits[ui].m };
            well.DefaultValue = (defM ?? valueM) / LengthUnits[ui].m;
            var combo = new ComboBox { ItemsSource = LengthUnits.Select(u => u.name).ToArray(), SelectedIndex = ui, FontSize = 11, Width = 70, Margin = new Thickness(6, 0, 0, 0) };
            well.ValueChanged += x =>
            {
                if (_buildingVfxUi || combo.SelectedIndex < 0) return;
                cur = x * LengthUnits[combo.SelectedIndex].m;
                set((float)cur); VfxEdited(v, undo);
            };
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedIndex < 0) return;
                double u = LengthUnits[combo.SelectedIndex].m;   // the same length in the new unit
                well.Minimum = minM / u; well.Maximum = maxM / u; well.Value = cur / u; well.DefaultValue = (defM ?? valueM) / u;
            };
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 3) };
            var l = Lbl(label, 84); Grid.SetColumn(well, 1); Grid.SetColumn(combo, 2);
            g.Children.Add(l); g.Children.Add(well); g.Children.Add(combo);
            return g;
        }
        void Well(string label, Func<float[]> get, Action<float[]> set, string undo)
        {
            var w = XimeColorPicker.Well(get, (r, g, b) => { set(new[] { r, g, b }); VfxEdited(v, undo); }, width: 44, height: 24);
            w.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            p.Children.Add(Row(label, w));
        }

        p.Children.Add(Len("Size", 100, v.Kind == "Ocean" ? 1_000_000 : 8000, v.WSize, x => v.WSize = x, v.Kind + " size", Def(v, "WSize")));   // a real sea is hundreds of km across
        switch (v.Kind)
        {
            case "Ocean":
                p.Children.Add(Len("Wave Height", 0.01, 200, v.WHeight, x => v.WHeight = x, "Wave height", Def(v, "WHeight")));
                p.Children.Add(S("Wave Length (m)", 8, 300, v.WScale, x => v.WScale = x, "Wave length", def: Def(v, "WScale")));
                p.Children.Add(S("Choppiness", 0, 1.5, v.WRugged, x => v.WRugged = x, "Choppiness", def: Def(v, "WRugged")));
                p.Children.Add(S("Speed", 0, 4, v.WSpeed, x => v.WSpeed = x, "Wave speed", def: Def(v, "WSpeed")));
                p.Children.Add(S("Foam", 0, 2, v.WFoam, x => v.WFoam = x, "Foam", def: Def(v, "WFoam")));
                p.Children.Add(Len("Water Level", -10_000, 10_000, v.WLevel, x => v.WLevel = x, "Water level", Def(v, "WLevel")));
                Well("Deep Color", () => v.WDeep, c => v.WDeep = c, "Deep water colour");
                Well("Shallow Color", () => v.WShallow, c => v.WShallow = c, "Shallow water colour");
                break;
            case "Mountain":
                p.Children.Add(S("Height (m)", 50, 3000, v.WHeight, x => v.WHeight = x, "Mountain height", def: Def(v, "WHeight")));
                p.Children.Add(S("Peaks", 1, 12, v.WCount, x => v.WCount = (int)MathF.Round(x), "Mountain peaks", def: Def(v, "WCount")));
                p.Children.Add(S("Spread", 0, 1, v.WSpread, x => v.WSpread = x, "Mountain spread", def: Def(v, "WSpread")));
                p.Children.Add(S("Ruggedness", 0, 1, v.WRugged, x => v.WRugged = x, "Ruggedness", def: Def(v, "WRugged")));
                p.Children.Add(S("Erosion", 0, 1, v.WErosion, x => v.WErosion = x, "Erosion", def: Def(v, "WErosion")));
                p.Children.Add(S("Snow Line", 0, 1.2, v.WSnow, x => v.WSnow = x, "Snow line", def: Def(v, "WSnow")));
                p.Children.Add(S("Vegetation", 0, 1, v.WVeg, x => v.WVeg = x, "Vegetation", def: Def(v, "WVeg")));
                break;
            default:
                p.Children.Add(S("Height (m)", 5, 800, v.WHeight, x => v.WHeight = x, "Landscape height", def: Def(v, "WHeight")));
                p.Children.Add(S("Feature Size (m)", 40, 1500, v.WScale, x => v.WScale = x, "Feature size", def: Def(v, "WScale")));
                p.Children.Add(S("Ruggedness", 0, 1, v.WRugged, x => v.WRugged = x, "Ruggedness", def: Def(v, "WRugged")));
                p.Children.Add(S("Erosion", 0, 1, v.WErosion, x => v.WErosion = x, "Erosion", def: Def(v, "WErosion")));
                p.Children.Add(S("Vegetation", 0, 1, v.WVeg, x => v.WVeg = x, "Vegetation", def: Def(v, "WVeg")));
                p.Children.Add(S("Snow Line", 0.3, 1.5, v.WSnow, x => v.WSnow = x, "Snow line", def: Def(v, "WSnow")));
                break;
        }
        p.Children.Add(S("Seed", 1, 999, v.WSeed, x => v.WSeed = (int)MathF.Round(x), "Seed", def: Def(v, "WSeed")));

        var buttons = new WrapPanel();
        var vis = new CheckBox { Content = "Visible", IsChecked = v.Playing, FontSize = 10, Foreground = Brushes.WhiteSmoke, Margin = new Thickness(0, 0, 10, 0) };
        vis.IsCheckedChanged += (_, _) => { if (_buildingVfxUi) return; v.Playing = vis.IsChecked == true; VfxEdited(v, "Tile visible"); };
        buttons.Children.Add(vis);
        if (v.Kind == "Landscape")
        {
            var blend = new CheckBox { Content = "Blend Edges", IsChecked = v.WBlend, FontSize = 10, Foreground = Brushes.WhiteSmoke, Margin = new Thickness(0, 0, 10, 0) };
            ToolTip.SetTip(blend, "Fade the relief to the ground at the tile's edges, so it meets the flat ground (or another tile) cleanly");
            blend.IsCheckedChanged += (_, _) => { if (_buildingVfxUi) return; v.WBlend = blend.IsChecked == true; VfxEdited(v, "Blend edges"); };
            buttons.Children.Add(blend);
        }
        buttons.Children.Add(Btn("New Seed", "#FFC94A", () => { v.WSeed = Random.Shared.Next(1, 999); VfxEdited(v, "New seed"); RebuildVfxUi(); }));
        p.Children.Add(buttons);

        p.Children.Add(Hint(v.Kind switch
        {
            "Ocean" => "A tile of open sea, centred on this object's icon. The surface sits Water Level metres above the ground (keep it above the Wave Height so the troughs do not dip into the ground) and thins out to the shore at the tile's edge. Wave Length is the longest swell; shorter ones ride on it.",
            "Mountain" => "One peak, or a range of up to 12, standing on the ground at this object's icon. Ruggedness and Erosion shape the flanks, the Snow Line is a fraction of the height. Mountains are viewport geometry: objects stand in front of them and are lit by the same sun / moon, but they do not cast shadows.",
            _ => "Rolling plains and highlands, centred on this object's icon. Place several tiles side by side with the same Seed and Feature Size and the relief carries on from one to the next (turn Blend Edges off to make them join).",
        } + " Tiles are drawn over the path-traced image in the Rendered view, not traced."));
    }
}
