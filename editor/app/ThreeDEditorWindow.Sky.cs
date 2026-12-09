using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Sky Atmosphere: the built-in sky object, like Directional Light. Clouds exist only while it does; with neither it
// nor the sun there is no atmosphere at all (plain studio background), as in Unreal Engine.
public partial class ThreeDEditorWindow
{
    private bool _builtinSkyDeleted;
    private EditorProject.SkySettings _sky = new();
    private bool _buildingSkyUi;

    private static readonly (string name, double m)[] CloudHeightUnits =
    {
        ("km", 1000.0),
        ("m", 1.0),
        ("cm", 0.01),
        ("mm", 0.001),
        ("mi", 1609.344),
        ("yd", 0.9144),
        ("ft", 0.3048)
    };

    // while a Storm or Tornado is in the scene the whole sky is overcast and heavy, the clouds race; the storm/tornado spirals in the sky shader
    private bool TornadoOn => WeatherOn("TornadoNode");
    private float StormCoverage(float own)
    {
        if (StormOn) return Math.Max(own, Math.Min(0.6f + 0.3f * _weather.StormIntensity, 0.95f));
        if (TornadoOn) return Math.Max(own, 0.70f);
        return own;
    }
    private float StormDensity(float own)
    {
        if (StormOn) return Math.Max(own, 1.5f + 0.8f * Math.Min(_weather.StormIntensity, 1.5f));
        if (TornadoOn) return Math.Max(own, 1.8f);
        return own;
    }
    private float StormSpeed(float own)
    {
        if (StormOn) return Math.Max(own, 6f + 14f * Math.Min(_weather.StormIntensity, 1.5f));
        if (TornadoOn) return Math.Max(own, 4.0f);
        return own;
    }

    private void SendSky()
    {
        if (!_isEngineLinked) return;
        bool atmosphere = true;   // with no sun, sky and moon the world is dark (a night with nothing in it), not a grey studio
        bool clouds = !SkyOff || StormOn || TornadoOn;   // a Storm or Tornado brings its own clouds even without a Sky Atmosphere object
        if (StormOn || TornadoOn) atmosphere = true;
        string F(float v) => v.ToString(CultureInfo.InvariantCulture);
        _controller.SendMessage("{\"type\": \"ipc_set_sky\", \"enabled\": " + (atmosphere ? "true" : "false")
            + ", \"coverage\": " + F(clouds ? StormCoverage(_sky.Coverage) : 0f) + ", \"density\": " + F(StormDensity(_sky.Density)) + ", \"speed\": " + F(StormSpeed(_sky.Speed))
            + ", \"height\": " + F(_sky.Height / 1000f)
            + ", \"animate\": " + ((clouds && _sky.Animate) || TornadoOn ? "true" : "false") + "}");
        // the sun: off (deleted / flashlight) means no direct light and no sky glow from it
        _controller.SendMessage("{\"type\": \"ipc_set_view\", \"data\": {\"light_intensity\": " + F(SunOff ? 0f : (float)(SliderLightIntensity?.Value ?? 1.0)) + "}}");
    }

    private void AddDirectionalLight()
    {
        if (!_builtinLightDeleted) { AppendLog("[EDITOR] Directional Light already exists"); return; }
        _ = DiscreteEdit(() =>
        {
            _builtinLightDeleted = false;
            ApplyBuiltinVisibility();
            AppendLog("[EDITOR] Added Directional Light");
            return "Add Directional Light";
        });
    }

    private void AddSky()
    {
        if (!_builtinSkyDeleted) { AppendLog("[EDITOR] Sky Atmosphere already exists"); return; }
        _ = DiscreteEdit(() =>
        {
            _builtinSkyDeleted = false;
            ApplyBuiltinVisibility();
            AppendLog("[EDITOR] Added Sky Atmosphere");
            return "Add Sky Atmosphere";
        });
    }

    private Control CloudHeightRow(Action<string> edited)
    {
        string curUnit = string.IsNullOrEmpty(_sky.HeightUnit) ? "km" : _sky.HeightUnit;
        int ui = Array.FindIndex(CloudHeightUnits, u => string.Equals(u.name, curUnit, StringComparison.OrdinalIgnoreCase));
        if (ui < 0) ui = 0;
        double uScale = CloudHeightUnits[ui].m;
        double minM = 50.0, maxM = 25000.0, defM = 1500.0;
        var well = new ValueWell
        {
            Minimum = minM / uScale,
            Maximum = maxM / uScale,
            Step = Math.Max(0.05, 10.0 / uScale),
            Format = "0.##",
            Value = _sky.Height / uScale,
            DefaultValue = defM / uScale
        };
        var combo = new ComboBox
        {
            ItemsSource = CloudHeightUnits.Select(u => u.name).ToArray(),
            SelectedIndex = ui,
            FontSize = 11,
            Width = 70,
            Margin = new Thickness(6, 0, 0, 0)
        };
        well.ValueChanged += v =>
        {
            if (_buildingSkyUi || combo.SelectedIndex < 0) return;
            double scale = CloudHeightUnits[combo.SelectedIndex].m;
            _sky.Height = (float)Math.Clamp(v * scale, minM, maxM);
            edited("Cloud height position");
        };
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex < 0) return;
            var newUnit = CloudHeightUnits[combo.SelectedIndex];
            _sky.HeightUnit = newUnit.name;
            double newScale = newUnit.m;
            well.Minimum = minM / newScale;
            well.Maximum = maxM / newScale;
            well.Step = Math.Max(0.05, 10.0 / newScale);
            well.Value = _sky.Height / newScale;
            well.DefaultValue = defM / newScale;
            edited("Cloud height unit");
        };
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 3) };
        var l = Lbl("Height Position");
        l.Width = double.NaN; l.MinWidth = 84; l.MaxWidth = 120; l.TextWrapping = TextWrapping.Wrap; l.Margin = new Thickness(0, 0, 6, 0);
        Grid.SetColumn(l, 0);
        Grid.SetColumn(well, 1);
        Grid.SetColumn(combo, 2);
        g.Children.Add(l);
        g.Children.Add(well);
        g.Children.Add(combo);
        return g;
    }

    private void RebuildSkyUi()
    {
        if (SkyObjProps == null) return;
        _buildingSkyUi = true;
        try
        {
            SkyObjProps.Children.Clear();
            void Edited(string what) { if (_buildingSkyUi) return; SendSky(); MarkChanged(what); }
            SkyObjProps.Children.Add(SliderRow("Coverage", 0, 1, _sky.Coverage, v => { _sky.Coverage = (float)v; Edited("Cloud coverage"); }, def: Def(_sky, "Coverage")));
            SkyObjProps.Children.Add(SliderRow("Density", 0, 5, _sky.Density, v => { _sky.Density = (float)v; Edited("Cloud density"); }, def: Def(_sky, "Density")));
            SkyObjProps.Children.Add(SliderRow("Speed", 0, 10, _sky.Speed, v => { _sky.Speed = (float)v; Edited("Cloud speed"); }, def: Def(_sky, "Speed")));
            SkyObjProps.Children.Add(CloudHeightRow(Edited));
            var anim = new CheckBox { Content = "Animate clouds (endless, real-time)", IsChecked = _sky.Animate, FontSize = 10, Foreground = Avalonia.Media.Brushes.WhiteSmoke };
            anim.IsCheckedChanged += (_, _) => { if (_buildingSkyUi) return; _sky.Animate = anim.IsChecked == true; Edited("Animate clouds"); };
            SkyObjProps.Children.Add(anim);
            SkyObjProps.Children.Add(Hint("Delete this object for a sky without clouds. Delete the Directional Light too and the atmosphere is gone."));
        }
        finally { _buildingSkyUi = false; }
    }
}