using System;
using System.Collections.Generic;
using System.Linq;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// What the World and Weather objects do to physics (Bridge/PhysicsEnv.cs): the timeline bake gets it here; GAME play asks the viewport
// (which draws the same sea and tornado) from the engine host.
public partial class ThreeDEditorWindow
{
    // the mean wind (m/s, x and z) the scene blows with: the Wind object, and a Storm's own wind on top of it
    private (float x, float z) MeanWind()
    {
        var w = _weather;
        bool storm = StormOn;
        int st = Math.Clamp(w.StormType, 0, 4);
        float si = storm ? Math.Clamp(w.StormIntensity, 0f, 1.5f) : 0f;
        bool windOn = WeatherOn("WindNode") || storm;
        if (!windOn) return (0f, 0f);
        float speed = storm ? Math.Max(WeatherOn("WindNode") ? w.WindSpeed : 0f, StormWind[st] * si) : w.WindSpeed;
        float a = w.WindDirection * MathF.PI / 180f;
        return (MathF.Cos(a) * speed, MathF.Sin(a) * speed);
    }

    // rain and snow make the ground slippery: the factor the contact friction is multiplied by
    private float WeatherFrictionScale()
    {
        var w = _weather;
        float f = 1f;
        if (WeatherOn("RainNode") || StormOn) f *= Math.Clamp(1f - 0.45f * (StormOn ? Math.Max(w.RainIntensity, 0.6f) : w.RainIntensity), 0.35f, 1f);
        if (WeatherOn("SnowNode")) f *= 0.6f;
        return f;
    }

    private PhysicsEnv BuildPhysicsEnv(IDictionary<string, float[]>? transforms = null)
    {
        float[] PosOf(string id) =>
            transforms != null && transforms.TryGetValue(id, out var t) && t.Length >= 9 ? t : FallbackTransform(id);
        var env = new PhysicsEnv { FrictionScale = WeatherFrictionScale() };
        foreach (var v in _vfx.Where(x => x.Kind == "Ocean" && x.Playing && !_disabledScene.Contains(x.Id) && !_hiddenView.Contains(x.Id)))
        {
            var t = PosOf(v.Id);
            env.Water.Add(new WaterTile { X = t[0], Y = t[1], Z = t[2], Size = v.WSize, Level = v.WLevel, Height = v.WHeight, Scale = v.WScale, Rough = v.WRugged, Speed = v.WSpeed, Seed = v.WSeed });
        }
        if (WeatherOn("TornadoNode"))
        {
            var t = PosOf("TornadoNode"); var w = _weather; var (wx, wz) = MeanWind();
            env.Tornado = new TornadoEnv
            {
                On = true, Follow = w.TornadoFollow, X = t[0], Z = t[2], Radius = w.TornadoRadius, Power = w.TornadoPower, Speed = w.TornadoSpeed,
                Travel = w.TornadoTravel, WindX = wx, WindZ = wz,
                Height = w.TornadoAutoHeight ? _sky.Height : w.TornadoHeight,   // the viewport's default span is the cloud base
            };
        }
        return env;
    }
}
