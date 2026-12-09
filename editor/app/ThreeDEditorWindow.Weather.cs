using System;
using System.Linq;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Media;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Weather System: like the Sky Atmosphere's clouds, but every element is its own object - Rain, Snow, Lightning and Fog - added
// from Add > Weather, listed in the Hierarchy, drawn as an icon in the viewport, with its own Inspector panel and its own
// delete / eye / flashlight (a disabled element stops). The viewport renders them as camera-following particle volumes
// and a flash + bolt (Bridge/viewport/viewport_weather.inc); weather is a viewport effect, the path tracer does not draw it.
public partial class ThreeDEditorWindow
{
    private EditorProject.WeatherSettings _weather = new();
    private bool _buildingWeatherUi;
    private string _weatherUiId = "RainNode";

    private static bool IsWeatherId(string? id) => id is "RainNode" or "SnowNode" or "LightningNode" or "FogNode" or "WindNode" or "MoonNode" or "GravityNode" or "TornadoNode" or "StormNode" or "TimeNode";
    private static bool IsBuiltinNodeId(string? id) => id is "CameraNode" or "LightNode" or "SkyNode" || IsWeatherId(id);

    // the static Hierarchy rows (no Tag: RebuildHierarchy rebuilds every Tagged row) and the id each stands for
    private string? BuiltinNodeIdOf(TreeViewItem? n) =>
        n == null ? null : n == CameraNode ? "CameraNode" : n == LightNode ? "LightNode" : n == SkyNode ? "SkyNode"
        : n == RainNode ? "RainNode" : n == SnowNode ? "SnowNode" : n == LightningNode ? "LightningNode" : n == FogNode ? "FogNode" : n == WindNode ? "WindNode" : n == MoonNode ? "MoonNode" : n == GravityNode ? "GravityNode" : n == TornadoNode ? "TornadoNode" : n == StormNode ? "StormNode" : n == TimeNode ? "TimeNode" : null;

    private TreeViewItem? BuiltinNodeFor(string? id) => id switch
    {
        "CameraNode" => CameraNode, "LightNode" => LightNode, "SkyNode" => SkyNode,
        "RainNode" => RainNode, "SnowNode" => SnowNode, "LightningNode" => LightningNode, "FogNode" => FogNode, "WindNode" => WindNode, "MoonNode" => MoonNode, "GravityNode" => GravityNode, "TornadoNode" => TornadoNode, "StormNode" => StormNode, "TimeNode" => TimeNode, _ => null,
    };

    private bool WeatherPresent(string id) => id switch { "RainNode" => _weather.Rain, "SnowNode" => _weather.Snow, "LightningNode" => _weather.Lightning, "FogNode" => _weather.Fog, "WindNode" => _weather.Wind, "MoonNode" => _weather.Moon, "GravityNode" => _weather.Gravity, "TornadoNode" => _weather.Tornado, "StormNode" => _weather.Storm, "TimeNode" => _weather.Time, _ => false };

    private void SetWeatherPresent(string id, bool on)
    {
        switch (id)
        {
            case "RainNode": _weather.Rain = on; break;
            case "SnowNode": _weather.Snow = on; break;
            case "LightningNode": _weather.Lightning = on; break;
            case "FogNode": _weather.Fog = on; break;
            case "WindNode": _weather.Wind = on; SyncPhysicsWind(); break;
            case "MoonNode": _weather.Moon = on; break;
            case "GravityNode": _weather.Gravity = on; if (!on) _physScene.Gravity = -9.81f; break;   // without the object gravity is the default again
            case "TornadoNode": _weather.Tornado = on; break;
            case "TimeNode": _weather.Time = on; break;
            case "StormNode": _weather.Storm = on; break;
        }
    }

    // present in the scene and not switched off with the flashlight
    private bool WeatherOn(string id) => WeatherPresent(id) && !_disabledScene.Contains(id);

    private static string WeatherSvg(string id) => id switch { "SnowNode" => "weather_snow", "LightningNode" => "weather_lightning", "FogNode" => "weather_fog", "WindNode" => "weather_wind", "MoonNode" => "weather_moon", "GravityNode" => "physics_gravity", "TornadoNode" => "weather_tornado", "StormNode" => "weather_storm", "TimeNode" => "physics_time", _ => "weather_rain" };

    private void AddWeather(string kind)
    {
        string id = kind switch { "snow" => "SnowNode", "lightning" => "LightningNode", "fog" => "FogNode", "wind" => "WindNode", "moon" => "MoonNode", "gravity" => "GravityNode", "tornado" => "TornadoNode", "storm" => "StormNode", "time" => "TimeNode", _ => "RainNode" };
        string name = BuiltinName(id);
        if (WeatherPresent(id)) { AppendLog($"[EDITOR] {name} already exists"); return; }
        _ = DiscreteEdit(() =>
        {
            SetWeatherPresent(id, true);
            ApplyBuiltinVisibility();
            AppendLog($"[EDITOR] Added {name}");
            return $"Add {name}";
        });
    }

    // the Wind object drives the physics wind too (Physics > Wind / Wind Dir), while it is in the scene and switched on
    private void SyncPhysicsWind()
    {
        if (!_weather.WindPhysics || !WeatherOn("WindNode")) return;
        _physScene.WindStrength = Math.Clamp(_weather.WindSpeed, 0f, 20f);
        _physScene.WindDirection = ((_weather.WindDirection % 360f) + 360f) % 360f;
    }

    // Storm strength per type [Thunderstorm, Supercell, Tropical Storm, Hurricane, Superstorm]: wind (m/s) and strikes / minute at intensity 1
    private static readonly float[] StormWind = { 12f, 22f, 32f, 52f, 70f };
    private static readonly float[] StormStrikes = { 14f, 16f, 9f, 6f, 5f };

    private bool StormOn => WeatherOn("StormNode");

    private void SendWeather()
    {
        if (!_isEngineLinked) return;
        var w = _weather;
        bool storm = StormOn;
        int st = Math.Clamp(w.StormType, 0, 4);
        float si = storm ? Math.Clamp(w.StormIntensity, 0f, 1.5f) : 0f;
        // while a Storm is in the scene it takes over: rain, wind and lightning are forced on at the strength it asks for, whether or
        // not their own objects exist, and never below what those objects ask for
        bool rainOn = WeatherOn("RainNode") || storm, windOn = WeatherOn("WindNode") || storm, ltOn = WeatherOn("LightningNode") || storm;
        float rainI = storm ? Math.Max(WeatherOn("RainNode") ? w.RainIntensity : 0f, Math.Clamp(0.3f + 0.7f * si, 0f, 1f)) : w.RainIntensity;
        float rainWind = w.RainWind + (storm ? si * 8f : 0f);
        float windSpeed = storm ? Math.Max(WeatherOn("WindNode") ? w.WindSpeed : 0f, StormWind[st] * si) : w.WindSpeed;
        float windGust = storm ? Math.Max(WeatherOn("WindNode") ? w.WindGust : 0f, Math.Min(0.35f + 0.4f * si, 1f)) : w.WindGust;
        float windTurb = storm ? Math.Max(WeatherOn("WindNode") ? w.WindTurbulence : 0f, Math.Min(0.5f * si, 2f)) : w.WindTurbulence;
        float ltRate = storm ? Math.Max(WeatherOn("LightningNode") ? w.LightningRate : 0f, Math.Clamp(StormStrikes[st] * si, 0.5f, 30f)) : w.LightningRate;
        float ltBright = storm ? Math.Max(w.LightningBrightness, Math.Min(0.8f + 0.4f * si, 2f)) : w.LightningBrightness;
        float ltRadius = storm ? Math.Max(w.LightningRadius, 150f) : w.LightningRadius;
        _controller.SendMessage(JsonSerializer.Serialize(new
        {
            type = "ipc_set_weather",
            data = new
            {
                rain = rainOn, rain_intensity = rainI, rain_speed = w.RainSpeed, rain_wind = rainWind, rain_length = w.RainLength, rain_opacity = w.RainOpacity, rain_realistic = w.RainRealistic,
                snow = WeatherOn("SnowNode"), snow_intensity = w.SnowIntensity, snow_speed = w.SnowSpeed, snow_wind = w.SnowWind, snow_size = w.SnowSize, snow_turbulence = w.SnowTurbulence,
                lightning = ltOn, lightning_rate = ltRate, lightning_brightness = ltBright, lightning_radius = ltRadius, lightning_style = w.LightningStyle, lightning_glow = w.LightningGlow, lightning_outer_glow = w.LightningOuterGlow, lightning_color = w.LightningColor,
                wind = windOn, wind_speed = windSpeed, wind_direction = w.WindDirection, wind_gust = windGust, wind_turbulence = windTurb,
                moon = WeatherOn("MoonNode"), moon_intensity = w.MoonIntensity, moon_color = w.MoonColor, moon_size = w.MoonSize, moon_phase = w.MoonPhase, moon_glow = w.MoonGlow, stars = DarkWorld ? 0f : w.Stars,   // stars 0 with the moon off = fully dark
                fog = WeatherOn("FogNode"), fog_density = w.FogDensity, fog_height = w.FogHeight, fog_noise = w.FogNoise, fog_wind = w.FogWind, fog_scatter = w.FogScatter,
                tornado = WeatherOn("TornadoNode"), tornado_radius = w.TornadoRadius, tornado_height = w.TornadoAutoHeight ? 0f : w.TornadoHeight, tornado_speed = w.TornadoSpeed, tornado_debris = w.TornadoDebris, tornado_intensity = w.TornadoIntensity,
                tornado_follow = w.TornadoFollow, tornado_travel = w.TornadoTravel, tornado_power = w.TornadoPower, tornado_color = w.TornadoColor,
                tornado_wind_x = MeanWind().x, tornado_wind_z = MeanWind().z,
                storm = storm, storm_type = st, storm_size = w.StormSize, storm_eye = w.StormEye, storm_intensity = si, storm_spin = w.StormSpin, storm_darkness = w.StormDarkness,
                storm_x = w.StormOffsetX, storm_z = w.StormOffsetZ,
            },
        }));
        SendSky();   // the Storm also drives the sky's clouds
        SendTime();
    }

    private void RebuildWeatherUi(string id)
    {
        if (WeatherObjProps == null) return;
        _weatherUiId = id;
        _buildingWeatherUi = true;
        try
        {
            string title = BuiltinName(id);
            TxtWeatherTitle.Text = title;
            TxtWeatherSection.Text = BuiltinDefaultName(id).ToUpperInvariant();
            WeatherIcon.Source = $"avares://HENGINE/resources/svg/xoeris_{WeatherSvg(id)}.svg";
            var rows = WeatherObjProps;
            rows.Children.Clear();
            var w = _weather;
            void Edited(string what) { if (_buildingWeatherUi) return; SendWeather(); if (id == "WindNode") SyncPhysicsWind(); MarkChanged(what); }
            switch (id)
            {
                case "RainNode":
                    TxtWeatherSub.Text = "Falling rain streaks around the camera";
                    rows.Children.Add(SliderRow("Intensity", 0, 1, w.RainIntensity, v => { w.RainIntensity = (float)v; Edited("Rain intensity"); }, def: Def(w, "RainIntensity")));
                    rows.Children.Add(SliderRow("Fall Speed", 4, 40, w.RainSpeed, v => { w.RainSpeed = (float)v; Edited("Rain speed"); }, def: Def(w, "RainSpeed")));
                    rows.Children.Add(SliderRow("Wind", -10, 10, w.RainWind, v => { w.RainWind = (float)v; Edited("Rain wind"); }, def: Def(w, "RainWind")));
                    rows.Children.Add(SliderRow("Streak Length", 0.2, 2, w.RainLength, v => { w.RainLength = (float)v; Edited("Rain streak length"); }, def: Def(w, "RainLength")));
                    rows.Children.Add(SliderRow("Opacity", 0, 1, w.RainOpacity, v => { w.RainOpacity = (float)v; Edited("Rain opacity"); }, def: Def(w, "RainOpacity")));
                    var real = new CheckBox { Content = "Realistic Rain (ground splashes)", IsChecked = w.RainRealistic, FontSize = 10, Foreground = Brushes.WhiteSmoke };
                    real.IsCheckedChanged += (_, _) => { if (_buildingWeatherUi) return; w.RainRealistic = real.IsChecked == true; Edited("Realistic rain"); };
                    rows.Children.Add(real);
                    rows.Children.Add(Hint("Rain falls from the ground up to the cloud base (1.5 km) and fades out as you enter the clouds. Realistic Rain adds impact rings and droplets where it reaches the ground."));
                    break;
                case "SnowNode":
                    TxtWeatherSub.Text = "Drifting snowflakes around the camera";
                    rows.Children.Add(SliderRow("Intensity", 0, 1, w.SnowIntensity, v => { w.SnowIntensity = (float)v; Edited("Snow intensity"); }, def: Def(w, "SnowIntensity")));
                    rows.Children.Add(SliderRow("Fall Speed", 0.3, 6, w.SnowSpeed, v => { w.SnowSpeed = (float)v; Edited("Snow speed"); }, def: Def(w, "SnowSpeed")));
                    rows.Children.Add(SliderRow("Wind", -6, 6, w.SnowWind, v => { w.SnowWind = (float)v; Edited("Snow wind"); }, def: Def(w, "SnowWind")));
                    rows.Children.Add(SliderRow("Flake Size", 0.02, 0.2, w.SnowSize, v => { w.SnowSize = (float)v; Edited("Snow flake size"); }, def: Def(w, "SnowSize")));
                    rows.Children.Add(SliderRow("Turbulence", 0, 3, w.SnowTurbulence, v => { w.SnowTurbulence = (float)v; Edited("Snow turbulence"); }, def: Def(w, "SnowTurbulence")));
                    break;
                case "WindNode":
                    TxtWeatherSub.Text = "Global wind for weather, VFX and physics";
                    rows.Children.Add(SliderRow("Speed (m/s)", 0, 40, w.WindSpeed, v => { w.WindSpeed = (float)v; Edited("Wind speed"); }, def: Def(w, "WindSpeed")));
                    rows.Children.Add(SliderRow("Direction (deg)", 0, 360, w.WindDirection, v => { w.WindDirection = (float)v; Edited("Wind direction"); }, def: Def(w, "WindDirection")));
                    rows.Children.Add(SliderRow("Gusts", 0, 1, w.WindGust, v => { w.WindGust = (float)v; Edited("Wind gusts"); }, def: Def(w, "WindGust")));
                    rows.Children.Add(SliderRow("Turbulence", 0, 2, w.WindTurbulence, v => { w.WindTurbulence = (float)v; Edited("Wind turbulence"); }, def: Def(w, "WindTurbulence")));
                    var phys = new CheckBox { Content = "Drive physics wind (cloth, particles, bodies)", IsChecked = w.WindPhysics, FontSize = 10, Foreground = Brushes.WhiteSmoke };
                    phys.IsCheckedChanged += (_, _) => { if (_buildingWeatherUi) return; w.WindPhysics = phys.IsChecked == true; Edited("Wind drives physics"); };
                    rows.Children.Add(phys);
                    rows.Children.Add(Hint("One wind for the whole scene: rain and snow slant and drift with it, fog drifts, fire and smoke lean, spray and wind streaks blow along it. Direction is in degrees around Y (0 = +X, 90 = +Z), the same as the physics wind. Gusts make the speed breathe; Turbulence adds swirl to snow and VFX."));
                    break;
                case "GravityNode":
                    TxtWeatherSub.Text = "The scene's gravity (Physics group)";
                    {
                        var presets = new (string name, float g)[] { ("Earth", 9.81f), ("Moon", 1.62f), ("Mars", 3.71f), ("Jupiter", 24.79f), ("Zero-G", 0f), ("Custom", -1f) };
                        float strength = Math.Abs(_physScene.Gravity);
                        int pi = Array.FindIndex(presets, p => p.g >= 0 && Math.Abs(p.g - strength) < 0.005f);
                        var combo = new ComboBox { ItemsSource = presets.Select(p => p.name).ToArray(), SelectedIndex = pi >= 0 ? pi : presets.Length - 1, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, FontSize = 11 };
                        combo.SelectionChanged += (_, _) =>
                        {
                            if (_buildingWeatherUi || combo.SelectedIndex < 0 || presets[combo.SelectedIndex].g < 0) return;
                            _physScene.Gravity = (w.GravityUp ? 1f : -1f) * presets[combo.SelectedIndex].g;
                            Edited("Gravity preset");
                            RebuildWeatherUi(id);
                        };
                        rows.Children.Add(Row("Preset", combo));
                    }
                    rows.Children.Add(SliderRow("Strength (m/s²)", 0, 50, Math.Abs(_physScene.Gravity), v => { _physScene.Gravity = (w.GravityUp ? 1f : -1f) * (float)v; Edited("Gravity strength"); }, def: 9.81));
                    var gUp = new CheckBox { Content = "Pull up instead of down", IsChecked = w.GravityUp, FontSize = 10, Foreground = Brushes.WhiteSmoke };
                    gUp.IsCheckedChanged += (_, _) => { if (_buildingWeatherUi) return; w.GravityUp = gUp.IsChecked == true; _physScene.Gravity = (w.GravityUp ? 1f : -1f) * Math.Abs(_physScene.Gravity); Edited("Gravity direction"); };
                    rows.Children.Add(gUp);
                    rows.Children.Add(Hint("While this object is in the scene it sets the gravity of rigid bodies, cloth and particles (the same value as the Physics card's Gravity). Delete it to go back to Earth gravity, 9.81 m/s² down. Earth is 9.81, the Moon 1.62, Mars 3.71, Jupiter 24.79."));
                    break;
                case "TornadoNode":
                    TxtWeatherSub.Text = "A rotating funnel with debris";
                    rows.Children.Add(SliderRow("Radius (m)", 5, 200, w.TornadoRadius, v => { w.TornadoRadius = (float)v; Edited("Tornado radius"); }, def: Def(w, "TornadoRadius")));
                    var autoH = new CheckBox { Content = "Height: ground to cloud base (like Lightning)", IsChecked = w.TornadoAutoHeight, FontSize = 10, Foreground = Brushes.WhiteSmoke };
                    autoH.IsCheckedChanged += (_, _) => { if (_buildingWeatherUi) return; w.TornadoAutoHeight = autoH.IsChecked == true; Edited("Tornado auto height"); RebuildWeatherUi(id); };
                    rows.Children.Add(autoH);
                    if (!w.TornadoAutoHeight) rows.Children.Add(SliderRow("Height (m)", 20, 3000, w.TornadoHeight, v => { w.TornadoHeight = (float)v; Edited("Tornado height"); }, def: Def(w, "TornadoHeight")));
                    rows.Children.Add(SliderRow("Rotation Speed", 0.2, 4, w.TornadoSpeed, v => { w.TornadoSpeed = (float)v; Edited("Tornado speed"); }, def: Def(w, "TornadoSpeed")));
                    rows.Children.Add(SliderRow("Density", 0, 2, w.TornadoIntensity, v => { w.TornadoIntensity = (float)v; Edited("Tornado density"); }, def: Def(w, "TornadoIntensity")));
                    rows.Children.Add(SliderRow("Debris", 0, 3, w.TornadoDebris, v => { w.TornadoDebris = (float)v; Edited("Tornado debris"); }, def: Def(w, "TornadoDebris")));
                    var torWell = XimeColorPicker.Well(() => w.TornadoColor, (r, g, b) => { w.TornadoColor = new[] { r, g, b }; Edited("Tornado colour"); }, width: 44, height: 24);
                    torWell.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
                    rows.Children.Add(Row("Color", torWell));
                    rows.Children.Add(new TextBlock { Text = "PULL", FontSize = 10, FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(Color.Parse("#FFC94A")), Margin = new Avalonia.Thickness(0, 8, 0, 2) });
                    rows.Children.Add(SliderRow("Power", 0, 5, w.TornadoPower, v => { w.TornadoPower = (float)v; Edited("Tornado power"); }, def: Def(w, "TornadoPower")));
                    var follow = new CheckBox { Content = "Follow the wind (dynamic tornado)", IsChecked = w.TornadoFollow, FontSize = 10, Foreground = Brushes.WhiteSmoke };
                    follow.IsCheckedChanged += (_, _) => { if (_buildingWeatherUi) return; w.TornadoFollow = follow.IsChecked == true; Edited("Tornado follows wind"); };
                    rows.Children.Add(follow);
                    rows.Children.Add(SliderRow("Travel Speed", 0, 4, w.TornadoTravel, v => { w.TornadoTravel = (float)v; Edited("Tornado travel"); }, def: Def(w, "TornadoTravel")));
                    rows.Children.Add(Btn("Restart Path", "Put a travelling tornado back at its icon", () => { if (_isEngineLinked) _controller.SendMessage("{\"type\": \"ipc_reset_tornado\"}"); }));
                    rows.Children.Add(Hint("The funnel stands where this object's icon is and reaches from the ground to the cloud base (Height 0, like a Lightning bolt); set a Height to make it shorter. Radius is measured at the top of the funnel; it narrows toward the ground. " +
                                           "Follow the wind makes it travel along the Wind object's direction (half the wind speed x Travel Speed) and wander, dissolving after about 1.5 km and forming again at the icon. " +
                                           "Power is how hard it pulls: light objects with a physics body (a mass under about 6 x Power kg) are drawn in, spun round and lifted, in GAME play and in the timeline bake; heavy ones barely feel it. Debris is the solid wreckage it carries."));
                    break;
                case "TimeNode":
                    BuildTimeUi(rows, w, Edited);
                    break;
                case "StormNode":
                    TxtWeatherSub.Text = "Takes over the sky, rain, wind and lightning";
                    var stype = new ComboBox { ItemsSource = new[] { "Thunderstorm", "Supercell", "Tropical Storm", "Hurricane", "Superstorm" }, SelectedIndex = Math.Clamp(w.StormType, 0, 4), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, FontSize = 11 };
                    stype.SelectionChanged += (_, _) =>
                    {
                        if (_buildingWeatherUi || stype.SelectedIndex < 0) return;
                        w.StormType = stype.SelectedIndex;
                        // each type starts from its own size and shape; the sliders then adjust it
                        (w.StormSize, w.StormEye, w.StormIntensity, w.StormDarkness, w.StormSpin) = w.StormType switch
                        {
                            0 => (8f, 0f, 0.6f, 0.8f, 0.3f),
                            1 => (25f, 0f, 0.8f, 1f, 0.6f),
                            2 => (120f, 8f, 0.7f, 0.9f, 1f),
                            3 => (250f, 20f, 1f, 1f, 1f),
                            _ => (400f, 35f, 1.4f, 1.3f, 1.2f),
                        };
                        Edited("Storm type");
                        RebuildWeatherUi(id);
                    };
                    rows.Children.Add(Row("Type", stype));
                    rows.Children.Add(SliderRow("Size (km)", 3, 500, w.StormSize, v => { w.StormSize = (float)v; Edited("Storm size"); }, def: Def(w, "StormSize")));
                    rows.Children.Add(SliderRow("Eye (km)", 0, 60, w.StormEye, v => { w.StormEye = (float)v; Edited("Storm eye"); }, def: Def(w, "StormEye")));
                    rows.Children.Add(SliderRow("Intensity", 0, 1.5, w.StormIntensity, v => { w.StormIntensity = (float)v; Edited("Storm intensity"); }, def: Def(w, "StormIntensity")));
                    rows.Children.Add(SliderRow("Darkness", 0, 1.5, w.StormDarkness, v => { w.StormDarkness = (float)v; Edited("Storm darkness"); }, def: Def(w, "StormDarkness")));
                    rows.Children.Add(SliderRow("Rotation", 0, 3, w.StormSpin, v => { w.StormSpin = (float)v; Edited("Storm rotation"); }, def: Def(w, "StormSpin")));
                    rows.Children.Add(SliderRow("Offset X (km)", -400, 400, w.StormOffsetX, v => { w.StormOffsetX = (float)v; Edited("Storm offset"); }, def: Def(w, "StormOffsetX")));
                    rows.Children.Add(SliderRow("Offset Z (km)", -400, 400, w.StormOffsetZ, v => { w.StormOffsetZ = (float)v; Edited("Storm offset"); }, def: Def(w, "StormOffsetZ")));
                    rows.Children.Add(Hint("A global controller: while a Storm is in the scene it forces the sky's clouds into a storm (a hurricane is a rotating spiral with a clear eye), and turns on rain, wind and lightning at its strength even if those objects are absent; Rain, Wind and Lightning objects can only add to it. The storm is centred on this object's icon plus the Offset; stand inside it, or move the offset to watch it from outside."));
                    break;
                case "MoonNode":
                    TxtWeatherSub.Text = "The night sky's moon and its light";
                    rows.Children.Add(SliderRow("Light Intensity", 0, 5, w.MoonIntensity, v => { w.MoonIntensity = (float)v; Edited("Moon intensity"); }, def: Def(w, "MoonIntensity")));
                    var moonWell = XimeColorPicker.Well(() => w.MoonColor, (r, g, b) => { w.MoonColor = new[] { r, g, b }; Edited("Moon colour"); }, width: 44, height: 24);
                    moonWell.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
                    rows.Children.Add(Row("Color", moonWell));
                    rows.Children.Add(SliderRow("Size", 0.2, 5, w.MoonSize, v => { w.MoonSize = (float)v; Edited("Moon size"); }, def: Def(w, "MoonSize")));
                    rows.Children.Add(SliderRow("Phase", 0, 1, w.MoonPhase, v => { w.MoonPhase = (float)v; Edited("Moon phase"); }, def: Def(w, "MoonPhase")));
                    rows.Children.Add(SliderRow("Glow", 0, 3, w.MoonGlow, v => { w.MoonGlow = (float)v; Edited("Moon glow"); }, def: Def(w, "MoonGlow")));
                    rows.Children.Add(SliderRow("Stars", 0, 3, w.Stars, v => { w.Stars = (float)v; Edited("Stars"); }, def: Def(w, "Stars")));
                    rows.Children.Add(Hint("The moon shows when the Directional Light's intensity is 0 (night). Move this object's icon to move the moon: it sits in the sky in the direction of the icon from the origin, and its light and shadows come from there. Phase 0 is a new moon, 1 a full moon. Delete it for a moonless night of stars."));
                    break;
                case "FogNode":
                    TxtWeatherSub.Text = "Volumetric fog that swallows the distance";
                    rows.Children.Add(SliderRow("Density", 0, 1, w.FogDensity, v => { w.FogDensity = (float)v; Edited("Fog density"); }, def: Def(w, "FogDensity")));
                    rows.Children.Add(SliderRow("Height", 1, 100, w.FogHeight, v => { w.FogHeight = (float)v; Edited("Fog height"); }, def: Def(w, "FogHeight")));
                    rows.Children.Add(SliderRow("Wisps", 0, 1, w.FogNoise, v => { w.FogNoise = (float)v; Edited("Fog wisps"); }, def: Def(w, "FogNoise")));
                    rows.Children.Add(SliderRow("Drift", -6, 6, w.FogWind, v => { w.FogWind = (float)v; Edited("Fog drift"); }, def: Def(w, "FogWind")));
                    rows.Children.Add(SliderRow("Sun Glow", 0, 1, w.FogScatter, v => { w.FogScatter = (float)v; Edited("Fog sun glow"); }, def: Def(w, "FogScatter")));
                    rows.Children.Add(Hint("Thick near the ground and thinning with height: distant objects fade into it as silhouettes, banks and wisps drift with the wind, and it glows toward the sun."));
                    break;
                default:
                    TxtWeatherSub.Text = "Lightning strikes around this object";
                    var style = new ComboBox { ItemsSource = new[] { "Classic", "Crackle", "Braided", "Branching", "Plasma" }, SelectedIndex = Math.Clamp(w.LightningStyle, 0, 4), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, FontSize = 11 };
                    style.SelectionChanged += (_, _) => { if (_buildingWeatherUi || style.SelectedIndex < 0) return; w.LightningStyle = style.SelectedIndex; Edited("Lightning style"); };
                    var styleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("80,*"), Margin = new Avalonia.Thickness(0, 0, 0, 4) };
                    styleRow.Children.Add(new TextBlock { Text = "Style", FontSize = 10, Foreground = Brushes.WhiteSmoke, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
                    Grid.SetColumn(style, 1);
                    styleRow.Children.Add(style);
                    rows.Children.Add(styleRow);
                    var ltWell = XimeColorPicker.Well(() => w.LightningColor, (r, g, b) => { w.LightningColor = new[] { r, g, b }; Edited("Lightning colour"); }, width: 44, height: 24);
                    ltWell.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
                    rows.Children.Add(Row("Color", ltWell));
                    rows.Children.Add(SliderRow("Strikes / Minute", 0.5, 30, w.LightningRate, v => { w.LightningRate = (float)v; Edited("Lightning rate"); }, def: Def(w, "LightningRate")));
                    rows.Children.Add(SliderRow("Brightness", 0, 2, w.LightningBrightness, v => { w.LightningBrightness = (float)v; Edited("Lightning brightness"); }, def: Def(w, "LightningBrightness")));
                    rows.Children.Add(SliderRow("Bolt Glow", 0, 3, w.LightningGlow, v => { w.LightningGlow = (float)v; Edited("Lightning bolt glow"); }, def: Def(w, "LightningGlow")));
                    rows.Children.Add(SliderRow("Outer Glow", 0, 3, w.LightningOuterGlow, v => { w.LightningOuterGlow = (float)v; Edited("Lightning outer glow"); }, def: Def(w, "LightningOuterGlow")));
                    rows.Children.Add(SliderRow("Strike Radius", 10, 500, w.LightningRadius, v => { w.LightningRadius = (float)v; Edited("Lightning strike radius"); }, def: Def(w, "LightningRadius")));
                    rows.Children.Add(Hint("Strikes land at random spots in the world around this object (move its icon to move the storm), not in front of the camera. The bolt reaches from the cloud base to the ground."));
                    break;
            }
            rows.Children.Add(Hint("Delete this object to remove it. The flashlight icon in the Hierarchy switches it off without deleting it."));
        }
        finally { _buildingWeatherUi = false; }
    }
}
