using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// VFX objects (Add > VFX): superpower effects - Lightning, Fire, Water, Wind - separate from particle emitters / systems.
// Each is its own object in the Hierarchy with an icon in the viewport and a VFX card, in one of four modes:
//   Strike    a one-shot hit on the Target, repeating at Rate (or fired with Strike Now / from a script)
//   Surround  a continuous aura wrapped around the Target, sized to its bounds
//   Dynamic   attached to the Target, leaving a trail as it moves
//   Statical  fixed where the VFX object is placed (campfire, fountain, tesla point, wind zone); no Target needed
// The Target is any scene object or the active camera (the player's view). The viewport draws them
// (Bridge/viewport/viewport_vfx.inc); they are saved in the project (EditorProject.Vfx).
public partial class ThreeDEditorWindow
{
    private List<EditorProject.VfxData> _vfx = new();
    private bool _buildingVfxUi;

    public static readonly string[] VfxKinds = { "Lightning", "Fire", "Water", "Wind" };
    public static readonly string[] VfxModes = { "Strike", "Strand", "Surround", "Dynamic", "Statical" };
    private const string VfxCameraTarget = "@camera";

    private EditorProject.VfxData? FindVfx(string? id) => _vfx.FirstOrDefault(v => v.Id == id);
    private static int VfxKindCode(string k) => Math.Max(0, Array.IndexOf(VfxKinds, k)) + 1;   // 1..4
    // the engine's codes (Strand came later, so it is 4)
    private static int VfxModeCode(string m) => m switch { "Strand" => 4, "Surround" => 1, "Dynamic" => 2, "Statical" => 3, _ => 0 };
    private static bool VfxOneShot(string m) => m is "Strike" or "Strand";
    private static string VfxSvg(string kind) => kind switch { "Ocean" => "world_ocean", "Mountain" => "world_mountain", "Landscape" => "world_landscape", "Fire" => "flame", "Water" => "vfx_water", "Wind" => "vfx_wind", _ => "weather_lightning" };

    private static float[] VfxDefaultColor(string kind) => kind switch
    {
        "Fire" => new[] { 1f, 0.55f, 0.15f },
        "Water" => new[] { 0.45f, 0.75f, 1f },
        "Wind" => new[] { 0.85f, 0.92f, 1f },
        _ => new[] { 0.55f, 0.75f, 1f },
    };

    // ── engine ──
    private void SendVfx(EditorProject.VfxData v)
    {
        if (!_isEngineLinked) return;
        if (IsWorldKind(v.Kind)) { SendWorld(v); return; }
        _controller.SendMessage(JsonSerializer.Serialize(new
        {
            type = "ipc_set_vfx",
            data = new
            {
                id = v.Id, name = v.Name, kind = VfxKindCode(v.Kind), mode = VfxModeCode(v.Mode), target = v.Target, source = v.Player, aura = v.SurroundPlayer, color = v.Color,
                intensity = v.Intensity, size = v.Size, speed = v.Speed, rate = v.Rate, playing = v.Playing && !_disabledScene.Contains(v.Id),
                inner_glow = v.InnerGlow, outer_glow = v.OuterGlow,
            },
        }));
    }

    private void SendAllVfx()
    {
        foreach (var v in _vfx) SendVfx(v);
    }

    private void StrikeVfx(EditorProject.VfxData v)
    {
        if (_isEngineLinked) _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_vfx_strike", data = new { id = v.Id } }));
    }

    // ── add / remove ──
    private void AddVfx(string kind) => _ = DiscreteEdit(() =>
    {
        if (!VfxKinds.Contains(kind)) kind = "Lightning";
        string? target = GetSelectedEntityId() is { } sel && FindObject(sel) != null ? sel : null;   // connect to the selected object
        var v = new EditorProject.VfxData
        {
            Id = NewSceneId("Vfx"), Kind = kind, Name = SceneObject.UniqueName(kind + " VFX", AllNames()),
            Mode = target != null ? "Surround" : "Statical", Target = target ?? "", Color = VfxDefaultColor(kind),
            Rate = kind == "Lightning" ? 12 : 20,
        };
        _vfx.Add(v);
        SendVfx(v);
        SendTransformOf(v.Id, new float[] { 0, 1, 0, 0, 0, 0, 1, 1, 1 });
        RebuildHierarchy();
        UpdateTreeViewSelection(v.Id);
        if (_isEngineLinked) _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_select_entity", entity_id = v.Id }));
        AppendLog($"[EDITOR] Added {v.Name}" + (target != null ? $" on {FindObject(target)?.Name}" : ""));
        return $"Add {v.Name}";
    });

    // Shift+D / Duplicate on a VFX object: a copy with the same effect, mode, target and settings, placed beside it
    private string DuplicateVfx(EditorProject.VfxData src)
    {
        var v = src.Clone();
        v.Id = NewSceneId("Vfx");
        v.Name = SceneObject.UniqueName(src.Name, AllNames());
        _vfx.Insert(_vfx.IndexOf(src) + 1, v);
        SendVfx(v);
        var ft = FallbackTransform(src.Id);   // the selected object's live transform (the panel), else the last known one
        var t = ft.Length >= 9 ? (float[])ft.Clone() : new float[] { 0, 1, 0, 0, 0, 0, 1, 1, 1 };
        t[0] += 1.2f;
        _lastTransforms[v.Id] = t;
        SendTransformOf(v.Id, t);
        _anim.Actions.Remove(v.Id);
        if (_scriptAttach.TryGetValue(src.Id, out var attached)) _scriptAttach[v.Id] = new List<string>(attached);
        RebuildHierarchy();
        UpdateTreeViewSelection(v.Id);
        if (_isEngineLinked) _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_select_entity", entity_id = v.Id }));
        AppendLog($"[EDITOR] Duplicated {src.Name} as {v.Name}");
        return $"Duplicate {src.Name}";
    }

    private bool DeleteVfx(string id)
    {
        if (FindVfx(id) is not { } v) return false;
        _vfx.Remove(v);
        _anim.Actions.Remove(id);
        if (_isEngineLinked) _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_remove_entity", data = new { entity_id = id } }));
        RebuildHierarchy();
        UpdateTreeViewSelection(null);
        return true;
    }

    // project load: drop the engine's VFX objects that the new project doesn't have, then take the new list
    private void LoadVfx(List<EditorProject.VfxData>? list)
    {
        var next = list?.Select(v => v.Clone()).ToList() ?? new List<EditorProject.VfxData>();
        if (_isEngineLinked)
            foreach (var old in _vfx.Where(o => next.All(n => n.Id != o.Id)))
                _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_remove_entity", data = new { entity_id = old.Id } }));
        _vfx = next;
    }

    // ── VFX card ──
    private void RebuildVfxUi()
    {
        if (VfxObjProps == null) return;
        _buildingVfxUi = true;
        try { BuildVfxUi(); }
        finally { _buildingVfxUi = false; }
    }

    private void VfxEdited(EditorProject.VfxData v, string label)
    {
        if (_buildingVfxUi) return;
        SendVfx(v);
        MarkChanged(label);
    }

    private static string VfxModeHint(string kind, string mode) => (kind, mode) switch
    {
        ("Lightning", "Strike") => "A bolt tears down from the sky onto the target, with a blinding flash and sparks.",
        ("Lightning", "Strand") => "The Player shoots a bolt from their hand into the target, with a flash and sparks.",
        ("Lightning", "Surround") => "Electric arcs crawl over the target's body and leap off it.",
        ("Lightning", "Dynamic") => "The target crackles with arcs and leaves a trail of sparks as it moves.",
        ("Lightning", "Statical") => "A tesla point: arcs lash out from this spot to the ground around it.",
        ("Fire", "Strike") => "A fireball erupts at the target: blast, shockwave ring, embers and smoke.",
        ("Fire", "Strand") => "The Player throws a fireball at the target: blast, shockwave ring, embers and smoke.",
        ("Fire", "Surround") => "Flames lick up the target's sides with rising embers.",
        ("Fire", "Dynamic") => "The target burns and leaves a trail of fire, embers and smoke behind it.",
        ("Fire", "Statical") => "A fire burning at this spot (campfire, torch, brazier).",
        ("Water", "Strike") => "A water blast at the target: crown splash, column and falling droplets.",
        ("Water", "Strand") => "The Player fires a water bolt at the target: crown splash, column and falling droplets.",
        ("Water", "Surround") => "Water rings orbit the target and spiral up around it.",
        ("Water", "Dynamic") => "The target sheds spray and droplets that fall behind it.",
        ("Water", "Statical") => "A fountain jetting up from this spot.",
        ("Wind", "Strike") => "A gust blast at the target: shockwave ring and streaks flying outward.",
        ("Wind", "Strand") => "The Player throws a gust at the target: shockwave ring and streaks flying outward.",
        ("Wind", "Surround") => "A vortex swirls up around the target.",
        ("Wind", "Dynamic") => "Swirling streaks and dust follow the target and trail behind it.",
        ("Wind", "Statical") => "A wind zone blowing along this object's forward (-Z) axis.",
        _ => "",
    };

    private void BuildVfxUi()
    {
        var p = VfxObjProps!;
        p.Children.Clear();
        if (FindVfx(_selectedEntityId) is not { } v) return;
        TxtVfxTitle.Text = v.Name;
        TxtVfxSub.Text = $"{v.Kind} · {v.Mode}";
        VfxIcon.Source = $"avares://HENGINE/resources/svg/xoeris_{VfxSvg(v.Kind)}.svg";
        if (IsWorldKind(v.Kind)) { BuildWorldUi(v, p); return; }   // a World tile has its own card

        var name = new TextBox { Text = v.Name, FontSize = 11 };
        void Rename()
        {
            var n = (name.Text ?? "").Trim();
            if (n.Length == 0 || n == v.Name) return;
            v.Name = SceneObject.UniqueName(n, AllNames().Where(x => x != v.Name));
            RebuildHierarchy();
            TxtVfxTitle.Text = v.Name;
            SendVfx(v);   // scripts fire it by name: vfx_strike(name)
            MarkChanged("Rename VFX");
        }
        name.LostFocus += (_, _) => Rename();
        name.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) Rename(); };
        p.Children.Add(Row("Name", name));

        ComboBox Combo(string[] items, string value, Action<string> set, string undo)
        {
            var c = new ComboBox { FontSize = 10, HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var i in items) c.Items.Add(i);
            c.SelectedIndex = Math.Max(0, Array.IndexOf(items, value));
            c.SelectionChanged += (_, _) =>
            {
                if (_buildingVfxUi || c.SelectedIndex < 0) return;
                set(items[c.SelectedIndex]);
                VfxEdited(v, undo);
                RebuildVfxUi();
            };
            return c;
        }
        p.Children.Add(Row("Effect", Combo(VfxKinds, v.Kind, k =>
        {
            // a new effect gets its own colour unless the user picked one
            if (v.Color.SequenceEqual(VfxDefaultColor(v.Kind))) v.Color = VfxDefaultColor(k);
            v.Kind = k;
            RebuildHierarchy();
        }, "VFX effect")));
        p.Children.Add(Row("Mode", Combo(VfxModes, v.Mode, m => v.Mode = m, "VFX mode")));

        // Target: the player's view (active camera) or any scene object
        var targets = new List<(string id, string label)> { ("", "(none)"), (VfxCameraTarget, "Active Camera (player view)") };
        targets.AddRange(_objects.Select(o => (o.Id, o.Name)));
        var target = new ComboBox { FontSize = 10, HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = v.Mode != "Statical" };
        foreach (var (_, label) in targets) target.Items.Add(label);
        target.SelectedIndex = Math.Max(0, targets.FindIndex(t => t.id == v.Target));
        target.SelectionChanged += (_, _) =>
        {
            if (_buildingVfxUi || target.SelectedIndex < 0) return;
            v.Target = targets[target.SelectedIndex].id;
            VfxEdited(v, "VFX target");
        };
        if (v.Mode is "Strike" or "Strand" or "Surround" or "Dynamic" or "Statical")
        {
            // Strand: who throws it (the camera when none is picked); Surround: who channels it into the target (optional)
            var players = new List<(string id, string label)>();
            players.Add(("", v.Mode == "Strand" ? "(none: the active camera)" : "(none)"));
            players.Add((VfxCameraTarget, "Active Camera (player view)"));
            players.AddRange(_objects.Select(o => (o.Id, o.Name)));   // every object, like Target
            var player = new ComboBox { FontSize = 10, HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var (_, label) in players) player.Items.Add(label);
            player.SelectedIndex = Math.Max(0, players.FindIndex(t => t.id == v.Player));
            player.SelectionChanged += (_, _) =>
            {
                if (_buildingVfxUi || player.SelectedIndex < 0) return;
                v.Player = players[player.SelectedIndex].id;
                VfxEdited(v, "VFX player");
            };
            p.Children.Add(Row("Player", player));
        }
        p.Children.Add(Row("Target", target));

        var well = XimeColorPicker.Well(() => v.Color, (r, g, b) => { v.Color = new[] { r, g, b }; VfxEdited(v, "VFX colour"); }, width: 44, height: 24);
        well.HorizontalAlignment = HorizontalAlignment.Left;
        p.Children.Add(Row("Color", well));

        Control S(string label, double min, double max, double value, Action<float> set, string undo, double? def = null) =>
            SliderRow(label, min, max, value, x => { if (_buildingVfxUi) return; set((float)x); VfxEdited(v, undo); }, def: def);
        p.Children.Add(S("Intensity", 0, 3, v.Intensity, x => v.Intensity = x, "VFX intensity", def: Def(v, "Intensity")));
        p.Children.Add(S(v.Mode == "Statical" ? "Size (m)" : "Size", 0.1, 5, v.Size, x => v.Size = x, "VFX size", def: Def(v, "Size")));
        p.Children.Add(S("Speed", 0.1, 4, v.Speed, x => v.Speed = x, "VFX speed", def: Def(v, "Speed")));
        if (VfxOneShot(v.Mode)) p.Children.Add(S("Strikes / Minute", 0, 120, v.Rate, x => v.Rate = x, "VFX strike rate", def: Def(v, "Rate")));
        if (v.Kind == "Lightning")
        {
            p.Children.Add(S("Inner Glow", 0, 3, v.InnerGlow, x => v.InnerGlow = x, "VFX inner glow", def: Def(v, "InnerGlow")));
            p.Children.Add(S("Outer Glow", 0, 3, v.OuterGlow, x => v.OuterGlow = x, "VFX outer glow", def: Def(v, "OuterGlow")));
        }

        var play = new CheckBox { Content = "Playing", IsChecked = v.Playing, FontSize = 10, Foreground = Brushes.WhiteSmoke, Margin = new Thickness(0, 0, 10, 0) };
        play.IsCheckedChanged += (_, _) => { if (_buildingVfxUi) return; v.Playing = play.IsChecked == true; VfxEdited(v, "VFX playing"); };
        var buttons = new WrapPanel { ItemSpacing = 4, LineSpacing = 4 };
        buttons.Children.Add(play);
        if (v.Mode == "Strand")
        {
            var aura = new CheckBox { Content = "Surround Player", IsChecked = v.SurroundPlayer, FontSize = 10, Foreground = Brushes.WhiteSmoke, Margin = new Thickness(0, 0, 10, 0) };
            ToolTip.SetTip(aura, "The Player wears the power as a Surround aura while throwing it (flaring up at each throw)");
            aura.IsCheckedChanged += (_, _) => { if (_buildingVfxUi) return; v.SurroundPlayer = aura.IsChecked == true; VfxEdited(v, "VFX surround player"); };
            buttons.Children.Add(aura);
        }
        if (VfxOneShot(v.Mode)) buttons.Children.Add(Btn("Strike Now", "#FFC94A", () => StrikeVfx(v)));
        p.Children.Add(buttons);

        string hint = VfxModeHint(v.Kind, v.Mode);
        if (v.Mode != "Statical" && string.IsNullOrEmpty(v.Target)) hint += " Pick a Target to connect it to.";
        if (v.Mode == "Strand") hint += " Player is where it is thrown from: the active camera's view (in Play, the player's camera) or any object. Surround Player wraps them in the power while they throw it.";
        if (v.Mode == "Strike") hint += " Pick a Player to have them summon it: a burst leaps from the Player up into the sky, then the strike comes down on the target.";
        if (v.Mode == "Statical") hint += " Pick a Player to have them channel it into this spot: a continuous stream from the Player feeding the effect.";
        if (v.Mode == "Dynamic") hint += " Pick a Player to have them channel it into the target as it moves: the stream follows it while the trail plays.";
        if (v.Mode == "Surround") hint += " Pick a Player to have them channel it: a continuous stream from the Player into the target (arcs, a flamethrower, a water stream, a wind jet).";
        if (v.Kind == "Lightning") hint += " Inner Glow lights the channel itself, Outer Glow is the wide haze and flash around it.";
        if (VfxOneShot(v.Mode)) hint += " Strikes / Minute 0 = only when fired (Strike Now, or vfx_strike(\"" + v.Name + "\") from a script).";
        hint += " Scripts drive every VFX by name: vfx_play, vfx_stop, vfx_set(\"" + v.Name + "\", intensity=2, color=(1,0.4,0.2), inner_glow=1.5 ...), vfx_get.";
        p.Children.Add(Hint(hint));
    }
}
