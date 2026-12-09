using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Material tab, laid out like Blender's Properties > Material > Surface: the surface shader, then one labelled row per
// socket (Base Color well, Metallic / Roughness / IOR / Transmission sliders, Normal) and an Emission sub-panel. Each row
// edits the active object's shader graph in place - the constant on the shader node, or on the Color / Value node feeding
// the socket - and recompiles it for the viewport. A socket driven by any other node shows that node instead of a control.
public partial class ThreeDEditorWindow
{
    private bool _buildingMaterial;

    private void RebuildMaterialPanel()
    {
        if (MaterialSurfaceRows == null) return;
        _buildingMaterial = true;
        try
        {
            var rows = MaterialSurfaceRows;
            rows.Children.Clear();
            var g = _materialGraph;
            var output = g.Nodes.FirstOrDefault(n => n.Type == "output");
            if (Active == null || output == null)
            {
                rows.Children.Add(MatNote("Select a mesh object to edit its material."));
                return;
            }
            var surf = g.LinkInto(output.Id, "Surface");
            var host = surf != null && g.Find(surf.FromNode) is { } b && ShaderNodeLibrary.IsSurfaceShader(b.Type) ? b : output;

            rows.Children.Add(MatRow("Surface", MatShaderPicker(host)));
            if (host.Type == "aureon") BuildAureonRows(rows, host);
            else BuildPrincipledRows(rows, host);
        }
        finally { _buildingMaterial = false; }
    }

    private void BuildPrincipledRows(Panel rows, GraphNode host)
    {
        var g = _materialGraph;
        bool bsdf = host.Type == "principled";
        rows.Children.Add(MatColorRow("Base Color", host, "Base Color"));
        rows.Children.Add(MatSliderRow("Metallic", host, "Metallic", 0, 1, 0.01, "0.000"));
        rows.Children.Add(MatSliderRow("Roughness", host, "Roughness", 0, 1, 0.01, "0.000"));
        if (bsdf)
        {
            rows.Children.Add(MatSliderRow("IOR", host, "IOR", 1, 3, 0.01, "0.000"));
            rows.Children.Add(MatSliderRow("Alpha", host, "Alpha", 0, 1, 0.01, "0.000"));
            rows.Children.Add(MatSliderRow("Transmission", host, "Transmission", 0, 1, 0.01, "0.000"));
            rows.Children.Add(MatCheckRow("Thin Wall", host, "Thin Wall"));
        }
        rows.Children.Add(MatReliefRow("Normal", host, "Normal"));
        var emission = new StackPanel { Spacing = 4, Margin = new Thickness(0, 4, 0, 0) };
        emission.Children.Add(MatColorRow(bsdf ? "Color" : "Emission", host, bsdf ? "Emission Color" : "Emission"));
        if (bsdf) emission.Children.Add(MatSliderRow("Strength", host, "Emission Strength", 0, 20, 0.05, "0.00"));
        rows.Children.Add(MatGroup("Emission", emission, false));
    }

    // Aureon USR: its Xoeris groups, each a sub-panel (Essence / Reflectance / Surface / Radiance / Passage / Depth)
    private void BuildAureonRows(Panel rows, GraphNode host)
    {
        StackPanel Group(string title, bool open, params Control[] c)
        {
            var sp = new StackPanel { Spacing = 4, Margin = new Thickness(0, 4, 0, 0) };
            foreach (var x in c) sp.Children.Add(x);
            rows.Children.Add(MatGroup(title, sp, open));
            return sp;
        }
        Group("Essence", true, MatBaseRow("Base", host, "Base"));
        Group("Reflectance", true,
            MatSliderRow("Metal", host, "Metal", 0, 1, 0.01, "0.000"),
            MatSliderRow("Sheen", host, "Sheen", 0, 1, 0.01, "0.000"),
            MatSliderRow("Lustre", host, "Lustre", 0, 1, 0.01, "0.000"),
            MatSliderRow("Anisotropy", host, "Anisotropy", 0, 0.95, 0.01, "0.000"));
        Group("Coat", false,
            MatSliderRow("Clearcoat", host, "Clearcoat", 0, 1, 0.01, "0.000"),
            MatSliderRow("Coat Spread", host, "Coat Spread", 0, 1, 0.01, "0.000"));
        Group("Surface", true,
            MatSliderRow("Spread", host, "Spread", 0, 1, 0.01, "0.000"),
            MatReliefRow("Relief", host, "Relief"),
            MatSliderRow("Microdetail", host, "Microdetail", 0, 1, 0.01, "0.000"),
            MatSliderRow("Occlusion", host, "Occlusion", 0, 1, 0.01, "0.000"));
        Group("Radiance", false, MatColorRow("Emission", host, "Emission"), MatSliderRow("Strength", host, "Emission Strength", 0, 20, 0.05, "0.00"));
        Group("Passage", false,
            MatSliderRow("Transmission", host, "Transmission", 0, 1, 0.01, "0.000"),
            MatSliderRow("Alpha", host, "Alpha", 0, 1, 0.01, "0.000"),
            MatSliderRow("Clip", host, "Clip", 0, 1, 0.01, "0.000"));
        Group("Depth", false, MatSliderRow("Subsurface", host, "Subsurface", 0, 1, 0.01, "0.000"));
    }

    private static Control MatGroup(string title, Control content, bool open) => new Expander
    {
        Classes = { "inspectorSection" }, IsExpanded = open,
        Header = new TextBlock { Text = title, Foreground = new SolidColorBrush(Color.Parse("#F2F2F4")), FontSize = 13, FontWeight = FontWeight.SemiBold },
        Content = content,
    };

    // Normal / Relief socket: Default, a Normal Map image, or a Height Map image (becomes a Bump). The map is an Image Texture node
    // (its file is picked here) feeding a Normal Map / Bump node feeding the socket - the same nodes the Material Graph shows.
    private Control MatReliefRow(string label, GraphNode host, string portName)
    {
        var g = _materialGraph;
        var link = g.LinkInto(host.Id, portName);
        var map = link == null ? null : g.Find(link.FromNode);
        if (map != null && map.Type is not ("normal_map" or "bump"))
            return MatRow(label, MatWell(map.Def.Title));   // wired to something else in the graph
        var imgLink = map == null ? null : g.LinkInto(map.Id, map.Type == "bump" ? "Height" : "Color");
        var img = imgLink == null ? null : g.Find(imgLink.FromNode);
        if (img != null && img.Type != "image") img = null;

        var stack = new StackPanel { Spacing = 4 };
        var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = new[] { "Default", "Normal Map", "Height Map" } };
        combo.SelectedIndex = map == null ? 0 : map.Type == "normal_map" ? 1 : 2;
        combo.SelectionChanged += async (_, _) =>
        {
            if (_buildingMaterial) return;
            SetReliefKind(host, portName, combo.SelectedIndex);
            if (combo.SelectedIndex > 0) await PickReliefImage(host, portName);
            RebuildMaterialPanel();
        };
        stack.Children.Add(combo);
        if (map != null)
        {
            string file = img != null && img.Strings.TryGetValue("Image", out var f) && !string.IsNullOrEmpty(f) ? System.IO.Path.GetFileName(f) : "Choose image...";
            var pick = new Button { Content = file, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, FontSize = 11 };
            pick.Click += async (_, _) => { await PickReliefImage(host, portName); RebuildMaterialPanel(); };
            stack.Children.Add(pick);
            stack.Children.Add(MatSliderRow("Strength", map, "Strength", 0, map.Type == "bump" ? 5 : 3, 0.05, "0.00"));
        }
        return MatRow(label, stack);
    }

    private void SetReliefKind(GraphNode host, string portName, int kind)
    {
        var g = _materialGraph;
        var link = g.LinkInto(host.Id, portName);
        var old = link == null ? null : g.Find(link.FromNode);
        string? file = null;
        if (old != null && old.Type is "normal_map" or "bump")
        {
            var il = g.LinkInto(old.Id, old.Type == "bump" ? "Height" : "Color");
            if (il != null && g.Find(il.FromNode) is { Type: "image" } oi)
            {
                oi.Strings.TryGetValue("Image", out file);
                g.RemoveNode(oi.Id);
            }
            g.RemoveNode(old.Id);
        }
        if (kind > 0)
        {
            var map = g.AddNode(kind == 1 ? "normal_map" : "bump", host.X - 140, host.Y + 120);
            var img = g.AddNode("image", map.X - 200, map.Y);
            if (file != null) img.Strings["Image"] = file;
            g.Connect(img.Id, "Color", map.Id, kind == 1 ? "Color" : "Height");
            g.Connect(map.Id, "Normal", host.Id, portName);
        }
        MaterialEdited();
    }

    private async System.Threading.Tasks.Task PickReliefImage(GraphNode host, string portName)
    {
        var g = _materialGraph;
        var link = g.LinkInto(host.Id, portName);
        var map = link == null ? null : g.Find(link.FromNode);
        var il = map == null ? null : g.LinkInto(map.Id, map.Type == "bump" ? "Height" : "Color");
        if (il == null || g.Find(il.FromNode) is not { Type: "image" } img) return;
        var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = map!.Type == "bump" ? "Height map" : "Normal map", AllowMultiple = false,
            FileTypeFilter = new[] { new Avalonia.Platform.Storage.FilePickerFileType("Images") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.tga", "*.bmp", "*.exr", "*.hdr" } } },
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not string path) return;
        img.Strings["Image"] = path;
        MaterialEdited();
    }

    private Control MatLinkRow(string label, GraphNode host, string portName)
    {
        var link = _materialGraph.LinkInto(host.Id, portName);
        return MatRow(label, MatWell(link != null && _materialGraph.Find(link.FromNode) is { } n ? n.Def.Title : "Default"));
    }

    // which surface shader the material uses; switching keeps the values and links of the sockets both shaders share
    private Control MatShaderPicker(GraphNode host)
    {
        // Aureon USR is HENGINE's surface shader (Blender's Principled BSDF is not offered; old graphs are converted on load)
        var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = new[] { "Aureon USR" } };
        combo.SelectedIndex = host.Type == "aureon" ? 0 : -1;
        if (host.Type == "output") combo.PlaceholderText = "Material Output";
        combo.SelectionChanged += (_, _) =>
        {
            if (_buildingMaterial || combo.SelectedIndex < 0) return;
            SwitchSurfaceShader("aureon");
        };
        return combo;
    }

    // Base: a flat colour, an image or a video. Image / Video put an Image Texture / Video Texture node into the socket (the same
    // nodes the Material Graph shows); a video's frames are streamed into its texture slot while the editor runs.
    private Control MatBaseRow(string label, GraphNode host, string portName)
    {
        var g = _materialGraph;
        var link = g.LinkInto(host.Id, portName);
        var src = link == null ? null : g.Find(link.FromNode);
        int kind = src == null || src.Type == "color" ? 0 : src.Type == "image" ? 1 : src.Type == "video" ? 2 : -1;
        if (kind < 0) return MatRow(label, MatWell(src!.Def.Title));   // wired to something else in the graph
        var stack = new StackPanel { Spacing = 4 };
        var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = new[] { "Color", "Image Texture", "Video Texture" }, SelectedIndex = kind };
        combo.SelectionChanged += async (_, _) =>
        {
            if (_buildingMaterial || combo.SelectedIndex < 0) return;
            SetBaseSource(host, portName, combo.SelectedIndex);
            if (combo.SelectedIndex > 0) await PickBaseTexture(host, portName);
            RebuildMaterialPanel();
        };
        stack.Children.Add(MatRow(label, combo));
        if (kind == 0) stack.Children.Add(MatColorRow("", host, portName));
        else
        {
            string file = src!.Strings.TryGetValue("Image", out var f) && !string.IsNullOrEmpty(f) ? System.IO.Path.GetFileName(f) : (kind == 2 ? "Choose video..." : "Choose image...");
            var pick = new Button { Content = file, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, FontSize = 11 };
            pick.Click += async (_, _) => { await PickBaseTexture(host, portName); RebuildMaterialPanel(); };
            stack.Children.Add(MatRow("", pick));
        }
        return stack;
    }

    private void SetBaseSource(GraphNode host, string portName, int kind)
    {
        var g = _materialGraph;
        var link = g.LinkInto(host.Id, portName);
        var old = link == null ? null : g.Find(link.FromNode);
        if (old != null && (old.Type is "color" || ShaderNodeLibrary.IsTextureNode(old.Type)))
        {
            if (old.Type == "color" && old.Values.TryGetValue("Color", out var c)) host.Values[portName] = (float[])c.Clone();   // keep the colour
            g.RemoveNode(old.Id);
        }
        g.Disconnect(host.Id, portName);
        if (kind > 0)
        {
            var tex = g.AddNode(kind == 2 ? "video" : "image", host.X - 220, host.Y);
            g.Connect(tex.Id, "Color", host.Id, portName);
        }
        MaterialEdited();
    }

    private async System.Threading.Tasks.Task PickBaseTexture(GraphNode host, string portName)
    {
        var g = _materialGraph;
        var link = g.LinkInto(host.Id, portName);
        if (link == null || g.Find(link.FromNode) is not { } tex || !ShaderNodeLibrary.IsTextureNode(tex.Type)) return;
        bool video = tex.Type == "video";
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = video ? "Video texture" : "Image texture", AllowMultiple = false,
            FileTypeFilter = new[] { video
                ? new FilePickerFileType("Videos") { Patterns = new[] { "*.mp4", "*.mov", "*.mkv", "*.avi", "*.webm", "*.m4v", "*.wmv", "*.gif" } }
                : new FilePickerFileType("Images") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.tga", "*.bmp", "*.webp", "*.exr", "*.hdr" } } },
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not string path) return;
        tex.Strings["Image"] = path;
        MaterialEdited();
    }

    private static readonly string[] SharedSurfaceSockets = { "Base Color", "Metallic", "Roughness", "Normal", "Emission Color", "Emission Strength", "Transmission" };

    private void SwitchSurfaceShader(string type)
    {
        var g = _materialGraph;
        var output = g.Nodes.FirstOrDefault(n => n.Type == "output");
        if (output == null) return;
        var surf = g.LinkInto(output.Id, "Surface");
        var old = surf != null && g.Find(surf.FromNode) is { } o && ShaderNodeLibrary.IsSurfaceShader(o.Type) ? o : output;
        if (old.Type == type) return;
        var node = g.AddNode(type, old == output ? output.X - 260 : old.X, old == output ? output.Y - 20 : old.Y);
        foreach (var shared in SharedSurfaceSockets)
        {
            string from = ShaderNodeLibrary.PortOf(old, shared), to = ShaderNodeLibrary.PortOf(node, shared);
            if (!old.Def.Inputs.Any(p => p.Name == from) || !node.Def.Inputs.Any(p => p.Name == to)) continue;
            if (old.Values.TryGetValue(from, out var v)) node.Values[to] = (float[])v.Clone();
            var link = g.LinkInto(old.Id, from);
            if (link != null) { int src = link.FromNode; string sp = link.FromPort; g.Disconnect(old.Id, from); g.Connect(src, sp, node.Id, to); }
        }
        if (old != output) g.RemoveNode(old.Id);
        g.Connect(node.Id, node.Def.Outputs[0].Name, output.Id, "Surface");
        MaterialEdited();
        RebuildMaterialPanel();
    }

    // the node + port whose constant a socket shows: the socket itself, or the Color / Value node wired into it (null: driven by another node)
    private (GraphNode node, PortDef port)? MatTarget(GraphNode host, string portName)
    {
        var def = host.Def.Inputs.First(p => p.Name == portName);
        var link = _materialGraph.LinkInto(host.Id, portName);
        if (link == null) return (host, def);
        var src = _materialGraph.Find(link.FromNode);
        if (src != null && src.Type is "color" or "value") return (src, src.Def.Inputs[0]);
        return null;
    }

    private Control MatDriven(GraphNode host, string portName)
    {
        var link = _materialGraph.LinkInto(host.Id, portName);
        var src = link == null ? null : _materialGraph.Find(link.FromNode);
        return MatWell(src?.Def.Title ?? "Linked");
    }

    private static Control MatNote(string text) =>
        new TextBlock { Text = text, Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 11, TextWrapping = TextWrapping.Wrap };

    private static Control MatWell(string text) => new Border
    {
        Background = new SolidColorBrush(Color.Parse("#2A2A2D")), CornerRadius = new CornerRadius(8), MinHeight = 30, Padding = new Thickness(10, 0),
        Child = new TextBlock { Text = text, Foreground = new SolidColorBrush(Color.Parse("#E6E6EA")), FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
    };

    // Blender's property row: the label right-aligned in a narrow column, the control beside it
    private static Control MatRow(string label, Control field)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("110,*"), Margin = new Thickness(0, 1) };
        var t = new TextBlock { Text = label, Foreground = new SolidColorBrush(Color.Parse("#A4A4AD")), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        Grid.SetColumn(field, 1);
        grid.Children.Add(t);
        grid.Children.Add(field);
        return grid;
    }

    private Control MatSliderRow(string label, GraphNode host, string portName, double min, double max, double step, string format)
    {
        if (MatTarget(host, portName) is not var (node, port)) return MatRow(label, MatDriven(host, portName));
        var bar = new XimeProgressBar
        {
            Minimum = min, Maximum = max, Step = step, ProgressStyle = XimeProgressStyle.Pill, IsSeekable = true, ValueFormat = format,
            Value = Math.Clamp(node.ValueOf(port)[0], min, max),
        };
        bar.DefaultValue = Math.Clamp(port.Default.Length > 0 ? port.Default[0] : 0f, min, max);   // Reset: the socket's own default
        bar.ValueChanged += (_, _) =>
        {
            if (_buildingMaterial) return;
            node.Values[port.Name] = new[] { (float)bar.Value };
            MaterialEdited();
        };
        return MatRow(label, bar);
    }

    // a 0 / 1 socket shown as Blender's checkbox
    private Control MatCheckRow(string label, GraphNode host, string portName)
    {
        if (MatTarget(host, portName) is not var (node, port)) return MatRow(label, MatDriven(host, portName));
        var box = new CheckBox { IsChecked = node.ValueOf(port)[0] > 0.5f, VerticalAlignment = VerticalAlignment.Center };
        box.IsCheckedChanged += (_, _) =>
        {
            if (_buildingMaterial) return;
            node.Values[port.Name] = new[] { box.IsChecked == true ? 1f : 0f };
            MaterialEdited();
        };
        return MatRow(label, box);
    }

    private Control MatColorRow(string label, GraphNode host, string portName)
    {
        if (MatTarget(host, portName) is not var (node, port)) return MatRow(label, MatDriven(host, portName));
        Color Cur() { var c = node.ValueOf(port); return Color.FromRgb(ToByte(c[0]), ToByte(c[c.Length > 1 ? 1 : 0]), ToByte(c[c.Length > 2 ? 2 : 0])); }
        var swatch = new Border { CornerRadius = new CornerRadius(8), MinHeight = 30, Background = new SolidColorBrush(Cur()) };
        var well = new Button { Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = swatch };
        // the colour popup: Wheel / Square / RGB / HSV / HSL with hex, built fresh each time it opens (so "original" is the current colour)
        var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        flyout.Opening += (_, _) =>
        {
            var cur = node.ValueOf(port);
            var picker = new XimeColorPicker(cur[0], cur[cur.Length > 1 ? 1 : 0], cur[cur.Length > 2 ? 2 : 0]);
            picker.ColorChanged += (r, gg, bb) =>
            {
                if (_buildingMaterial) return;
                node.Values[port.Name] = new[] { r, gg, bb };
                swatch.Background = new SolidColorBrush(Cur());
                MaterialEdited();
            };
            flyout.Content = picker;
        };
        well.Flyout = flyout;
        return MatRow(label, well);
    }

    private static byte ToByte(float f) => (byte)Math.Round(Math.Clamp(f, 0f, 1f) * 255f);

    // recompile the edited graph for the viewport (the path tracer reads the graph itself)
    private void MaterialEdited()
    {
        var r = ShaderGraphCompiler.Compile(_materialGraph);
        if (!r.Ok) { AppendLog("[EDITOR] Material: " + r.Error); return; }
        _materialGlsl = r.Glsl;
        SendMaterialToEngine();
    }
}
