using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Per-object particle systems (Bridge/Particles.cs): the PARTICLES card, and evaluating every system at the
// timeline's frame. Live particles go to the viewport as a raw float file per system ("ipc_set_particles").
public partial class ThreeDEditorWindow
{
    private readonly Dictionary<string, ParticleSimulator> _psims = new();
    private readonly Dictionary<string, int> _pslots = new();   // object id -> viewport particle slot
    private readonly HashSet<int> _pslotsShown = new();
    private int _pframeParity;
    private bool _buildingPartUi;

    static readonly (string name, Action<ParticleSystemSettings> apply)[] ParticleSystemPresets =
    {
        ("Fire", s => { s.Count = 3000; s.Lifetime = 24; s.NormalVelocity = 0.6f; s.RandomVelocity = 0.4f; s.GravityFactor = -0.25f; s.Drag = 0.6f;
                        s.Turbulence = 2.5f; s.Size = 0.07f; s.SizeEnd = 0.2f; s.ColorStart = "#FFC850FF"; s.ColorEnd = "#FF200000"; s.Additive = true; s.Collide = false; }),
        ("Smoke", s => { s.Count = 1500; s.Lifetime = 90; s.NormalVelocity = 0.3f; s.RandomVelocity = 0.2f; s.GravityFactor = -0.08f; s.Drag = 0.4f;
                         s.Turbulence = 1.2f; s.Size = 0.12f; s.SizeEnd = 4f; s.ColorStart = "#8C8C96A0"; s.ColorEnd = "#50505500"; s.Additive = false; s.Collide = false; }),
        ("Sparks", s => { s.Count = 1200; s.Lifetime = 40; s.NormalVelocity = 3f; s.RandomVelocity = 2f; s.GravityFactor = 1f; s.Drag = 0.05f;
                          s.Turbulence = 0; s.Size = 0.02f; s.SizeEnd = 0.5f; s.ColorStart = "#FFF0B0FF"; s.ColorEnd = "#FF600000"; s.Additive = true; s.Collide = true; s.Bounce = 0.5f; }),
        ("Snow", s => { s.Count = 4000; s.Lifetime = 200; s.EmitFrom = "Faces"; s.NormalVelocity = 0; s.RandomVelocity = 0.2f; s.GravityFactor = 0.05f; s.Drag = 1.5f;
                        s.Turbulence = 0.6f; s.Size = 0.025f; s.SizeEnd = 1; s.ColorStart = "#FFFFFFF0"; s.ColorEnd = "#F0F4FFC0"; s.Additive = false; s.Collide = true; s.Bounce = 0; }),
        ("Rain", s => { s.Count = 6000; s.Lifetime = 40; s.NormalVelocity = 0; s.RandomVelocity = 0.05f; s.Velocity = new float[] { 0, -8, 0 }; s.GravityFactor = 1; s.Drag = 0;
                        s.Turbulence = 0; s.Size = 0.012f; s.SizeEnd = 1; s.ColorStart = "#B4C8FFB0"; s.ColorEnd = "#B4C8FF60"; s.Additive = false; s.Collide = true; s.Bounce = 0.1f; }),
        ("Magic", s => { s.Count = 2500; s.Lifetime = 60; s.NormalVelocity = 0.4f; s.RandomVelocity = 0.3f; s.GravityFactor = -0.1f; s.Drag = 0.3f; s.Vortex = 3f;
                         s.Turbulence = 0.8f; s.Size = 0.03f; s.SizeEnd = 0; s.ColorStart = "#A070FFFF"; s.ColorEnd = "#40E0FF00"; s.Additive = true; s.Collide = false; }),
    };

    private int ParticleSlot(string id)
    {
        if (!_pslots.TryGetValue(id, out int s)) { s = _pslots.Count == 0 ? 1 : _pslots.Values.Max() + 1; _pslots[id] = s; }
        return s;
    }

    private float[] EmitterTransformAt(string id, float frame)
    {
        if (_physCache != null && _physCache.Transforms.TryGetValue(id, out var list) && list.Count > 0) return list[_physCache.Index(frame)];
        if (_anim.IsAnimated(id)) return _anim.Evaluate(id, frame, FallbackTransform(id));
        return FallbackTransform(id);
    }

    private void ApplyParticlesAt(float frame)
    {
        if (!_isEngineLinked) return;
        _pframeParity ^= 1;
        var wanted = new HashSet<int>();
        foreach (var o in _objects)
        {
            var s = o.Particles;
            if (!s.Enabled || s.Count <= 0) { _psims.Remove(o.Id); continue; }
            string id = o.Id;
            var t0 = EmitterTransformAt(id, s.FrameStart);
            string key = JsonSerializer.Serialize(s) + "|" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o.Mesh) + "|" + string.Join(",", t0)
                         + "|" + JsonSerializer.Serialize(_physScene) + "|" + _anim.Fps + "|" + (_anim.Actions.TryGetValue(id, out var cv) ? JsonSerializer.Serialize(cv) : "")
                         + "|" + (_physCache?.GetHashCode() ?? 0);
            if (!_psims.TryGetValue(id, out var sim) || sim.Key != key)
            {
                var mesh = o.Mesh;
                sim = new ParticleSimulator(s, mesh, f => EmitterTransformAt(id, f), _physScene, _anim.Fps, key);
                _psims[id] = sim;
            }
            sim.SimulateTo(frame);
            var buf = sim.Buffer();
            int slot = ParticleSlot(id);
            wanted.Add(slot);
            int count = buf.Length / 8;
            string path = "";
            if (count > 0)
            {
                path = Path.Combine(Path.GetTempPath(), $"hz_particles_{Environment.ProcessId}_{slot}_{_pframeParity}.bin");
                try { File.WriteAllBytes(path, MemoryMarshal.AsBytes(buf.AsSpan()).ToArray()); }
                catch (IOException) { continue; }   // the engine is still reading last frame's file: skip a frame
            }
            _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_particles", data = new { slot, path, count, additive = s.Additive } }));
        }
        foreach (int slot in _pslotsShown.Where(x => !wanted.Contains(x)).ToList())
            _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_particles", data = new { slot, count = 0 } }));
        _pslotsShown.Clear();
        _pslotsShown.UnionWith(wanted);
    }

    private void ParticlesEdited(string label)
    {
        ApplyParticlesAt(_anim.Frame);
        MarkChanged(label);
    }

    // ── PARTICLES card ──
    private void RebuildParticlesUi()
    {
        if (ParticlesPanel == null) return;
        _buildingPartUi = true;
        try { BuildParticlesUi(); }
        finally { _buildingPartUi = false; }
    }

    private Control QSlider(string label, double min, double max, double value, Action<float> set, string undo, double step = 0, double? def = null) =>
        SliderRow(label, min, max, value, v => { if (_buildingPartUi) return; set((float)v); ParticlesEdited(undo); }, step, def);

    private void BuildParticlesUi()
    {
        ParticlesPanel!.Children.Clear();
        var o = Active;
        if (o == null) { ParticlesPanel.Children.Add(Hint("Select a mesh object to emit particles from it.")); return; }
        var s = o.Particles;
        var on = new CheckBox { Content = "Particle System", IsChecked = s.Enabled, FontSize = 10, Foreground = new SolidColorBrush(Color.Parse("#F0F0F5")) };
        on.IsCheckedChanged += (_, _) =>
        {
            if (_buildingPartUi) return;
            s.Enabled = on.IsChecked == true;
            if (s.Enabled && s.FrameEnd <= s.FrameStart) { s.FrameStart = _anim.FrameStart; s.FrameEnd = _anim.FrameEnd; }
            ParticlesEdited(s.Enabled ? "Add particle system" : "Remove particle system");
            RebuildParticlesUi();
        };
        ParticlesPanel.Children.Add(on);
        if (!s.Enabled) { ParticlesPanel.Children.Add(Hint("Emits particles from this object's surface along the timeline (press Space).")); return; }

        var presets = new WrapPanel();
        foreach (var (name, apply) in ParticleSystemPresets)
            presets.Children.Add(Btn(name, $"{name} preset", () => { apply(s); ParticlesEdited($"Particles: {name}"); RebuildParticlesUi(); }));
        ParticlesPanel.Children.Add(presets);

        ParticlesPanel.Children.Add(Section("EMISSION"));
        ParticlesPanel.Children.Add(QSlider("Number", 10, 20000, s.Count, v => s.Count = (int)v, "Particle count", step: 1, def: Def(s, "Count")));
        ParticlesPanel.Children.Add(QSlider("Frame Start", -100, 1000, s.FrameStart, v => s.FrameStart = (int)v, "Emission start", step: 1, def: Def(s, "FrameStart")));
        ParticlesPanel.Children.Add(QSlider("Frame End", -100, 1000, s.FrameEnd, v => s.FrameEnd = (int)v, "Emission end", step: 1, def: Def(s, "FrameEnd")));
        ParticlesPanel.Children.Add(QSlider("Lifetime", 1, 500, s.Lifetime, v => s.Lifetime = v, "Particle lifetime", def: Def(s, "Lifetime")));
        ParticlesPanel.Children.Add(QSlider("Life Random", 0, 1, s.LifetimeRandom, v => s.LifetimeRandom = v, "Lifetime randomness", def: Def(s, "LifetimeRandom")));
        ParticlesPanel.Children.Add(Row("Emit From", PCombo(new[] { "Faces", "Verts", "Volume" }, s.EmitFrom, v => { s.EmitFrom = v; ParticlesEdited("Emit from"); })));
        ParticlesPanel.Children.Add(QSlider("Seed", 0, 100, s.Seed, v => s.Seed = (int)v, "Particle seed", step: 1, def: Def(s, "Seed")));

        ParticlesPanel.Children.Add(Section("VELOCITY & FORCES"));
        ParticlesPanel.Children.Add(QSlider("Normal", -10, 10, s.NormalVelocity, v => s.NormalVelocity = v, "Normal velocity", def: Def(s, "NormalVelocity")));
        ParticlesPanel.Children.Add(QSlider("Random", 0, 10, s.RandomVelocity, v => s.RandomVelocity = v, "Random velocity", def: Def(s, "RandomVelocity")));
        ParticlesPanel.Children.Add(VecRow("Initial Velocity", s.Velocity, -20, 20, () => { if (!_buildingPartUi) ParticlesEdited("Initial velocity"); }));
        ParticlesPanel.Children.Add(QSlider("Gravity", -2, 2, s.GravityFactor, v => s.GravityFactor = v, "Gravity factor", def: Def(s, "GravityFactor")));
        ParticlesPanel.Children.Add(QSlider("Drag", 0, 3, s.Drag, v => s.Drag = v, "Drag", def: Def(s, "Drag")));
        ParticlesPanel.Children.Add(QSlider("Turbulence", 0, 10, s.Turbulence, v => s.Turbulence = v, "Turbulence", def: Def(s, "Turbulence")));
        ParticlesPanel.Children.Add(QSlider("Turb. Scale", 0.1, 10, s.TurbulenceScale, v => s.TurbulenceScale = v, "Turbulence scale", def: Def(s, "TurbulenceScale")));
        ParticlesPanel.Children.Add(QSlider("Vortex", -10, 10, s.Vortex, v => s.Vortex = v, "Vortex", def: Def(s, "Vortex")));
        ParticlesPanel.Children.Add(PCheckP("Scene wind", s.UseWind, v => s.UseWind = v, "Wind from the PHYSICS card pushes the particles"));
        ParticlesPanel.Children.Add(PCheckP("Collide with ground", s.Collide, v => s.Collide = v, "Bounce on the physics ground plane"));
        if (s.Collide) ParticlesPanel.Children.Add(QSlider("Bounce", 0, 1, s.Bounce, v => s.Bounce = v, "Bounce", def: Def(s, "Bounce")));

        ParticlesPanel.Children.Add(Section("RENDER"));
        ParticlesPanel.Children.Add(QSlider("Size", 0.002, 1, s.Size, v => s.Size = v, "Particle size", def: Def(s, "Size")));
        ParticlesPanel.Children.Add(QSlider("Size Random", 0, 1, s.SizeRandom, v => s.SizeRandom = v, "Size randomness", def: Def(s, "SizeRandom")));
        ParticlesPanel.Children.Add(QSlider("Size at Death", 0, 5, s.SizeEnd, v => s.SizeEnd = v, "Size at death", def: Def(s, "SizeEnd")));
        ParticlesPanel.Children.Add(Row("Color Start", ColorBox(s.ColorStart, v => s.ColorStart = v)));
        ParticlesPanel.Children.Add(Row("Color End", ColorBox(s.ColorEnd, v => s.ColorEnd = v)));
        ParticlesPanel.Children.Add(PCheckP("Additive (glow)", s.Additive, v => s.Additive = v, "Additive blending for fire / sparks; off for smoke / snow"));
        ParticlesPanel.Children.Add(Hint("Colours are #RRGGBBAA. Particles show in the viewport (Solid / Material / Shaded), not in Aetheris renders."));
    }

    private static TextBlock Section(string t) => new()
    {
        Text = TitleCase(t), Foreground = new SolidColorBrush(Color.Parse("#F2F2F4")), FontSize = 12, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 4),
    };

    private CheckBox PCheckP(string text, bool value, Action<bool> set, string tip)
    {
        var cb = new CheckBox { Content = text, IsChecked = value, FontSize = 10, Foreground = new SolidColorBrush(Color.Parse("#F0F0F5")) };
        ToolTip.SetTip(cb, tip);
        cb.IsCheckedChanged += (_, _) => { if (_buildingPartUi) return; set(cb.IsChecked == true); ParticlesEdited(text); RebuildParticlesUi(); };
        return cb;
    }

    private TextBox ColorBox(string value, Action<string> set)
    {
        var tb = new TextBox { Text = value, FontSize = 10, FontFamily = new FontFamily("Consolas") };
        void Commit()
        {
            var v = (tb.Text ?? "").Trim();
            if (!v.StartsWith('#')) v = "#" + v;
            if (ParticleSystemSettings.ParseColor(v, new System.Numerics.Vector4(-1)).X < 0) { AppendLog("[EDITOR] Colours are #RRGGBB or #RRGGBBAA"); return; }
            set(v.ToUpperInvariant());
            ParticlesEdited("Particle colour");
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) Commit(); };
        return tb;
    }
}
