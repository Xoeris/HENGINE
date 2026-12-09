using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace HENGINE;

// Blender-style Properties tabs: the mesh inspector's sections are grouped (Tag="tab:<key>" in the XAML) and a
// HIDE-style activity bar on the right edge shows one group at a time - Tool, Scene, Object, Modifiers,
// Particles, Physics, Object Data, Material.
public partial class ThreeDEditorWindow
{
    // icon: resources/svg/xoeris_<icon>.svg
    static readonly (string key, string title, string color, string icon)[] InspectorTabDefs =
    {
        ("tool", "Tool (sculpt, utilities)", "#B0B0C0", "tool"),
        ("scene", "Scene (project)", "#C8C8D8", "scene"),
        ("object", "Object (transform, drivers, script)", "#F0A040", "object"),
        ("modifiers", "Modifiers", "#5AA0F0", "modifiers"),
        ("particles", "Particles", "#E0B040", "particles"),
        ("physics", "Physics", "#6AC0E0", "physics"),
        ("data", "Object Data (mesh, shape keys, UV, rig)", "#60D080", "object_data"),
        ("material", "Material", "#E06060", "material"),
    };

    private string _inspectorTab = "object";
    private readonly System.Collections.Generic.Dictionary<string, Button> _tabButtons = new();

    private void BuildInspectorTabs()
    {
        if (PropertyTabs == null) return;
        PropertyTabs.Children.Clear();
        _tabButtons.Clear();
        foreach (var (key, title, color, icon) in InspectorTabDefs)
        {
            // resources/svg/xoeris_*.svg in the tab's colour, on a HIDE activity button (Classes activity right)
            var b = new Button { Content = new SvgIcon { Source = $"avares://HENGINE/resources/svg/xoeris_{icon}.svg", Width = 16, Height = 16, Foreground = new SolidColorBrush(Color.Parse(color)) } };
            b.Classes.Add("activity");
            b.Classes.Add("right");
            ToolTip.SetTip(b, title);
            string k = key;
            b.Click += (_, _) => SetInspectorTab(k);
            _tabButtons[key] = b;
            PropertyTabs.Children.Add(b);
        }
        SetInspectorTab(_inspectorTab);
    }

    private void SetInspectorTab(string key)
    {
        _inspectorTab = key;
        foreach (var (k, b) in _tabButtons) b.Tag = k == key ? "Active" : null;   // IDE active state
        var host = MeshInspectorPanel.Content is LayoutTransformControl lt ? lt.Child : MeshInspectorPanel.Content;   // ThemeInspector wraps it for the inspector scale
        if (host is not StackPanel sections) return;
        foreach (var c in sections.Children.OfType<Expander>())
            if (c.Tag is string t && t.StartsWith("tab:", StringComparison.Ordinal))
            {
                c.IsVisible = t[4..] == key;
                if (c.IsVisible) c.IsExpanded = true;
            }
        MeshInspectorPanel.Offset = new Vector(0, 0);
    }
}
