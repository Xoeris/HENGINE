using System;
using System.Text.Json;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace HENGINE;

// Deleting the built-in camera (CameraNode) and sun (LightNode) like any other object: they're hidden in the
// viewport (SetEntityHidden) and the Hierarchy, saved in the project, so undo brings them back. And the light
// icons: resources/svg/xoeris_light_*.svg rasterized here and drawn by the viewport instead of 3D spheres.
public partial class ThreeDEditorWindow
{
    private bool _builtinCameraDeleted, _builtinLightDeleted;

    private bool IsBuiltinDeleted(string id) => IsWeatherId(id) ? !WeatherPresent(id) : id == "CameraNode" ? _builtinCameraDeleted : id == "SkyNode" ? _builtinSkyDeleted : id == "LightNode" && _builtinLightDeleted;

    private string? DeleteBuiltin(string id)
    {
        if (id == "CameraNode") _builtinCameraDeleted = true;
        else if (id == "LightNode") _builtinLightDeleted = true;
        else if (id == "SkyNode") _builtinSkyDeleted = true;
        else if (IsWeatherId(id)) SetWeatherPresent(id, false);
        else return null;
        if (id == "CameraNode" && _activeCamera == "CameraNode" && _extraCameras.Count > 0) SetActiveCamera(_extraCameras[0].Id, record: false);
        ApplyBuiltinVisibility();
        UpdateTreeViewSelection(null);
        string name = BuiltinName(id);
        AppendLog($"[EDITOR] Deleted {name}");
        return $"Delete {name}";
    }

    private void ApplyBuiltinVisibility()
    {
        if (CameraNode != null) CameraNode.IsVisible = !_builtinCameraDeleted;
        if (LightNode != null) LightNode.IsVisible = !_builtinLightDeleted;
        if (SkyNode != null) SkyNode.IsVisible = !_builtinSkyDeleted;
        if (RainNode != null) RainNode.IsVisible = _weather.Rain;
        if (SnowNode != null) SnowNode.IsVisible = _weather.Snow;
        if (LightningNode != null) LightningNode.IsVisible = _weather.Lightning;
        if (FogNode != null) FogNode.IsVisible = _weather.Fog;
        if (WindNode != null) WindNode.IsVisible = _weather.Wind;
        if (MoonNode != null) MoonNode.IsVisible = _weather.Moon;
        if (GravityNode != null) GravityNode.IsVisible = _weather.Gravity;
        if (TornadoNode != null) TornadoNode.IsVisible = _weather.Tornado;
        if (StormNode != null) StormNode.IsVisible = _weather.Storm;
        if (TimeNode != null) TimeNode.IsVisible = _weather.Time;
        ApplyEntityVisibility();
    }

    // ── light icons ──
    private static readonly (int kind, string svg)[] LightIconSvgs =
    {
        (0, "light_sun"), (1, "light_point"), (2, "light_spot"), (3, "light_sun"), (4, "light_area"), (5, "sky"),
        (6, "weather_rain"), (7, "weather_snow"), (8, "weather_lightning"), (9, "weather_fog"),
        (14, "weather_wind"),   // the Wind object (global wind)
        (15, "weather_moon"),   // the Moon object
        (16, "physics_gravity"), (17, "weather_tornado"), (18, "weather_storm"), (22, "physics_time"),   // Gravity, Tornado, Storm, Time
        (19, "world_ocean"), (20, "world_mountain"), (21, "world_landscape"),   // World tiles
        (10, "weather_lightning"), (11, "flame"), (12, "vfx_water"), (13, "vfx_wind"),   // VFX: Lightning / Fire / Water / Wind
    };

    private void SendLightIcons()
    {
        if (!_isEngineLinked) return;
        const int S = 64;
        foreach (var (kind, svg) in LightIconSvgs)
        {
            try
            {
                var icon = new SvgIcon { Source = $"avares://HENGINE/resources/svg/xoeris_{svg}.svg", Width = S, Height = S, Foreground = Brushes.White };
                icon.Measure(new Size(S, S));
                icon.Arrange(new Rect(0, 0, S, S));
                using var rtb = new RenderTargetBitmap(new PixelSize(S, S), new Vector(96, 96));
                rtb.Render(icon);
                var bgra = new byte[S * S * 4];
                var h = System.Runtime.InteropServices.GCHandle.Alloc(bgra, System.Runtime.InteropServices.GCHandleType.Pinned);
                try { rtb.CopyPixels(new PixelRect(0, 0, S, S), h.AddrOfPinnedObject(), bgra.Length, S * 4); }
                finally { h.Free(); }
                // BGRA premultiplied -> RGBA straight
                var rgba = new byte[bgra.Length];
                for (int i = 0; i < S * S; i++)
                {
                    int a = bgra[i * 4 + 3];
                    float k = a > 0 ? 255f / a : 0;
                    rgba[i * 4] = (byte)Math.Min(255, bgra[i * 4 + 2] * k);
                    rgba[i * 4 + 1] = (byte)Math.Min(255, bgra[i * 4 + 1] * k);
                    rgba[i * 4 + 2] = (byte)Math.Min(255, bgra[i * 4] * k);
                    rgba[i * 4 + 3] = (byte)a;
                }
                _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_light_icon", data = new { kind, width = S, height = S, rgba = Convert.ToBase64String(rgba) } }));
            }
            catch (Exception ex) { AppendLog($"[EDITOR] Light icon {svg}: {ex.Message}"); }
        }
    }
}
