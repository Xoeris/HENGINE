using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HENGINE;

// Hierarchy visibility toggles on every row:
//   eye         - hides the object while you work (a mesh disappears; a light / the sky only loses its icon, it keeps acting)
//   flashlight  - (lights and the sky) switches it off in the scene and hides its icon; the 3D view changes with it
//   monitor     - leaves it out of renders (Rendered view / F12) but keeps it in the viewport (not on cameras)
// All three are saved in the project (HiddenInViewport / DisabledInScene / HiddenInRender).
public partial class ThreeDEditorWindow
{
    private HashSet<string> _hiddenView = new(), _hiddenRender = new(), _disabledScene = new();

    private IEnumerable<string> AllEntityIds() =>
        _objects.Select(o => o.Id).Concat(_lights.Select(l => l.Id)).Concat(_extraCameras.Select(c => c.Id)).Concat(_vfx.Select(v => v.Id)).Concat(new[] { "CameraNode", "LightNode", "SkyNode", "RainNode", "SnowNode", "LightningNode", "FogNode", "WindNode", "MoonNode", "GravityNode", "TornadoNode", "StormNode", "TimeNode" });

    private bool IsLightLike(string id) => id is "LightNode" or "SkyNode" || IsWeatherId(id) || FindLight(id) != null || FindVfx(id) != null;

    // the sun / sky as the viewport should see them: deleted or switched off with the flashlight
    private bool SunOff => _builtinLightDeleted || _disabledScene.Contains("LightNode");
    private bool SkyOff => _builtinSkyDeleted || _disabledScene.Contains("SkyNode");
    // no sun, no sky and no moon (deleted or switched off): the world is fully dark - only lights placed in the scene shine
    private bool DarkWorld => SunOff && SkyOff && !WeatherOn("MoonNode");

    // pushes the hidden / icon-hidden / render-hidden flags of every entity to the viewport
    private void ApplyEntityVisibility()
    {
        if (!_isEngineLinked) return;
        foreach (var id in AllEntityIds())
        {
            bool light = IsLightLike(id), eye = _hiddenView.Contains(id);
            bool hidden = IsBuiltinDeleted(id) || _disabledScene.Contains(id) || (!light && eye);
            _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_entity_hidden", data = new { entity_id = id, hidden } }));
            _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_entity_icon_hidden", data = new { entity_id = id, hidden = light && eye } }));
            _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_entity_render_hidden", data = new { entity_id = id, hidden = _hiddenRender.Contains(id) } }));
        }
        SendSky();
        SendWeather();
    }

    private enum VisKind { Eye, Scene, Render }

    private void ToggleVisibility(string id, VisKind kind)
    {
        var set = kind == VisKind.Eye ? _hiddenView : kind == VisKind.Scene ? _disabledScene : _hiddenRender;
        if (!set.Add(id)) set.Remove(id);
        ApplyEntityVisibility();
        DecorateHierarchyRows();
        MarkChanged(kind switch { VisKind.Eye => "Toggle viewport visibility", VisKind.Scene => "Toggle light in scene", _ => "Toggle render visibility" });
    }

    // wraps each row's text in [name | eye | (flashlight) | (monitor)]; called after RebuildHierarchy has set plain-text headers
    private void DecorateHierarchyRows()
    {
        var rows = new List<(TreeViewItem item, string id)>();
        foreach (var item in AllRows())
        {
            if (IsFolderRow(item)) continue;
            string? id = item.Tag as string ?? BuiltinNodeIdOf(item);
            if (id != null) rows.Add((item, id));
        }
        foreach (var (item, id) in rows)
        {
            string text = item.Header as string ?? (item.Header is Grid hg ? hg.Children.OfType<TextBlock>().FirstOrDefault()?.Text ?? "" : "");
            bool eyeOff = _hiddenView.Contains(id), sceneOff = _disabledScene.Contains(id), renderOff = _hiddenRender.Contains(id);
            var name = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Opacity = eyeOff || sceneOff ? 0.45 : 1, TextTrimming = TextTrimming.CharacterEllipsis };
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto,Auto"), Margin = new Thickness(0, 0, 4, 0) };
            var pick = RowCheck(item);
            g.Children.Add(pick);
            var gi = new SvgIcon { Source = $"avares://HENGINE/resources/svg/xoeris_group_{GroupIconOf(id)}.svg", Width = 13, Height = 13, Foreground = new SolidColorBrush(Color.Parse("#9A9AA8")), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
            Grid.SetColumn(gi, 1); g.Children.Add(gi);
            Grid.SetColumn(name, 2); g.Children.Add(name);
            var eye = VisButton(eyeOff ? "eye_closed" : "eye", eyeOff, IsLightLike(id) ? "Hide the icon in the viewport (the light keeps acting)" : "Hide in the viewport while editing (temporary)", () => ToggleVisibility(id, VisKind.Eye));
            Grid.SetColumn(eye, 3); g.Children.Add(eye);
            if (IsLightLike(id))
            {
                var fl = VisButton("flashlight", sceneOff, "Switch off in the scene: no light, no icon", () => ToggleVisibility(id, VisKind.Scene));
                Grid.SetColumn(fl, 4); g.Children.Add(fl);
            }
            if (!IsCameraId(id))   // a camera has no render toggle: at least one camera must render
            {
                var mon = VisButton(renderOff ? "monitor_off" : "monitor", renderOff, "Exclude from renders (Rendered view / F12)", () => ToggleVisibility(id, VisKind.Render));
                Grid.SetColumn(mon, 5); g.Children.Add(mon);
            }
            item.Header = g;
        }
    }

    // the group icon left of a row's checkbox: Camera / Light / Weather / Physics / World / VFX, or a cube for a 3D model
    private string GroupIconOf(string id)
    {
        if (IsCameraId(id)) return "camera";
        if (id is "LightNode" or "MoonNode" || FindLight(id) != null) return "light";
        if (id is "SkyNode" or "RainNode" or "SnowNode" or "LightningNode" or "FogNode" or "TornadoNode" or "StormNode") return "weather";
        if (id is "WindNode" or "GravityNode" or "TimeNode") return "physics";
        if (FindVfx(id) is { } v) return IsWorldKind(v.Kind) ? "world" : "vfx";
        return "cube";
    }

    // the row's checkbox: ticked = part of the selection; ticking / unticking edits the (multi) selection
    private readonly Dictionary<TreeViewItem, Action<bool>> _rowChecks = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TreeViewItem, object> RowHooked = new();

    // a small hand-drawn box (a real CheckBox is 32px tall and would stretch the row beyond the Scripts rows)
    private Control RowCheck(TreeViewItem item)
    {
        var tick = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M 2.5,6 L 5,8.5 L 9.5,3.5"), Stroke = new SolidColorBrush(Color.Parse("#1A1A20")), StrokeThickness = 1.6,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round, Stretch = Stretch.None,
        };
        var box = new Border
        {
            Width = 13, Height = 13, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center, Tag = "rowcheck", Child = tick, Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        void Paint(bool on)
        {
            box.Background = on ? new SolidColorBrush(Color.Parse("#E8B84A")) : Brushes.Transparent;
            box.BorderBrush = new SolidColorBrush(Color.Parse(on ? "#E8B84A" : "#5A5A66"));
            tick.IsVisible = on;
        }
        Paint(item.IsSelected);
        ToolTip.SetTip(box, "Select (tick several to select many)");
        box.PointerPressed += (_, e) => { item.IsSelected = !item.IsSelected; e.Handled = true; };   // ticking must not select the row on its own
        _rowChecks[item] = Paint;
        if (!RowHooked.TryGetValue(item, out _))
        {
            RowHooked.Add(item, item);
            item.PropertyChanged += (_, e) =>
            {
                if (e.Property == TreeViewItem.IsSelectedProperty && _rowChecks.TryGetValue(item, out var paint)) paint(item.IsSelected);
            };
        }
        return box;
    }

    private static Button VisButton(string svg, bool off, string tip, Action click)
    {
        var b = new Button
        {
            Width = 22, Height = 20, Padding = new Thickness(0), Margin = new Thickness(2, 0, 0, 0), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Content = new SvgIcon { Source = $"avares://HENGINE/resources/svg/xoeris_{svg}.svg", Width = 13, Height = 13, Foreground = new SolidColorBrush(Color.Parse(off ? "#6C6C76" : "#B4B4BE")) },
        };
        ToolTip.SetTip(b, tip);
        b.Click += (_, e) => { click(); e.Handled = true; };
        b.PointerPressed += (_, e) => e.Handled = true;   // don't select the row
        return b;
    }
}
