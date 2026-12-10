using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Material shader graph: a small node graph compiled to a GLSL snippet that HENGINEViewport.dll
    // splices into its material fragment shader (see kMatHead in hengine_viewport.cpp). The snippet
    // defines  void hz_material(vec3 P, vec3 L, vec3 N, vec3 V, vec2 UV, out vec3 baseColor, out vec3 emission,
    //                           out float roughness, out float metallic, out vec3 normal)
    // with P world position, L local position, N world normal, V direction to the eye, UV the mesh's UV map.
    // Image Texture nodes sample uTex0..uTex3 (up to four images per material; the compiler assigns slots
    // and reports each slot's file in ShaderCompileResult.Images).
    //
    // Every unconnected input is an editable constant, so "parameter" nodes (Color, Value) are just
    // nodes whose single input is passed straight through.

    public enum PortType { Float, Vec3, Shader }   // Shader: a BSDF (Principled) into Material Output.Surface

    public sealed class PortDef
    {
        public string Name { get; }
        public PortType Type { get; }
        public float[] Default { get; }          // 1 value (Float) or 3 (Vec3)
        public string? DefaultExpr { get; }      // non-editable GLSL default (e.g. "L"); overrides Default
        public PortDef(string name, PortType type, float[]? def = null, string? defaultExpr = null)
        {
            Name = name; Type = type; DefaultExpr = defaultExpr;
            Default = def ?? (type == PortType.Float ? new[] { 0f } : new[] { 0f, 0f, 0f });
        }
        public bool Editable => DefaultExpr == null && Type != PortType.Shader;
    }

    public sealed class NodeDef
    {
        public string Type { get; init; } = "";
        public string Title { get; init; } = "";
        public PortDef[] Inputs { get; init; } = Array.Empty<PortDef>();
        public PortDef[] Outputs { get; init; } = Array.Empty<PortDef>();
        // input expressions (already converted to each input's type) -> one expression per output
        public Func<string[], string[]> Emit { get; init; } = _ => Array.Empty<string>();
        public bool Hidden { get; init; }   // kept only so old graphs load (not offered in the Add menu)
    }

    public static class ShaderNodeLibrary
    {
        static float[] V(float x, float y, float z) => new[] { x, y, z };
        static float[] F(float x) => new[] { x };

        public static readonly NodeDef[] All =
        {
            new NodeDef { Type = "output", Title = "Material Output",
                Inputs = new[] { new PortDef("Surface", PortType.Shader), new PortDef("Base Color", PortType.Vec3, V(0.8f, 0.8f, 0.8f)), new PortDef("Metallic", PortType.Float, F(0f)),
                                 new PortDef("Roughness", PortType.Float, F(0.5f)), new PortDef("Normal", PortType.Vec3, defaultExpr: "N"),
                                 new PortDef("Emission", PortType.Vec3, V(0, 0, 0)) } },
            new NodeDef { Type = "image", Title = "Image Texture",
                Inputs = new[] { new PortDef("Vector", PortType.Vec3, defaultExpr: "vec3(UV, 0.0)") },
                Outputs = new[] { new PortDef("Color", PortType.Vec3), new PortDef("Alpha", PortType.Float) } },   // emitted by the compiler (needs its slot)
            // Video Texture: like Image Texture (same slot sampling), but the editor streams the video's frames into its slot while it plays
            new NodeDef { Type = "video", Title = "Video Texture",
                Inputs = new[] { new PortDef("Vector", PortType.Vec3, defaultExpr: "vec3(UV, 0.0)") },
                Outputs = new[] { new PortDef("Color", PortType.Vec3), new PortDef("Alpha", PortType.Float) } },
            new NodeDef { Type = "uv", Title = "UV Map",
                Outputs = new[] { new PortDef("UV", PortType.Vec3) }, Emit = _ => new[] { "vec3(UV, 0.0)" } },
            new NodeDef { Type = "mapping", Title = "Mapping",
                Inputs = new[] { new PortDef("Vector", PortType.Vec3, defaultExpr: "vec3(UV, 0.0)"), new PortDef("Scale", PortType.Vec3, V(1, 1, 1)),
                                 new PortDef("Offset", PortType.Vec3, V(0, 0, 0)), new PortDef("Rotation", PortType.Float, F(0f)) },
                Outputs = new[] { new PortDef("Vector", PortType.Vec3) },
                Emit = i => new[] { $"hz_mapping({i[0]}, {i[1]}, {i[2]}, {i[3]})" } },
            new NodeDef { Type = "normal_map", Title = "Normal Map",
                Inputs = new[] { new PortDef("Color", PortType.Vec3, V(0.5f, 0.5f, 1f)), new PortDef("Strength", PortType.Float, F(1f)) },
                Outputs = new[] { new PortDef("Normal", PortType.Vec3) },
                Emit = i => new[] { $"hz_normal_map(N, P, UV, {i[0]}, {i[1]})" } },
            new NodeDef { Type = "bump", Title = "Bump",
                Inputs = new[] { new PortDef("Height", PortType.Float, F(0.5f)), new PortDef("Strength", PortType.Float, F(1f)) },
                Outputs = new[] { new PortDef("Normal", PortType.Vec3) },
                Emit = i => new[] { $"hz_bump(N, P, {i[0]}, {i[1]})" } },
            new NodeDef { Type = "invert", Title = "Invert",
                Inputs = new[] { new PortDef("Color", PortType.Vec3, V(0, 0, 0)) },
                Outputs = new[] { new PortDef("Color", PortType.Vec3) }, Emit = i => new[] { $"(vec3(1.0) - {i[0]})" } },
            new NodeDef { Type = "color", Title = "Color",
                Inputs = new[] { new PortDef("Color", PortType.Vec3, V(0.8f, 0.45f, 0.2f)) },
                Outputs = new[] { new PortDef("Color", PortType.Vec3) }, Emit = i => new[] { i[0] } },
            new NodeDef { Type = "value", Title = "Value",
                Inputs = new[] { new PortDef("Value", PortType.Float, F(0.5f)) },
                Outputs = new[] { new PortDef("Value", PortType.Float) }, Emit = i => new[] { i[0] } },
            new NodeDef { Type = "position", Title = "Position",
                Outputs = new[] { new PortDef("Local", PortType.Vec3), new PortDef("World", PortType.Vec3) }, Emit = _ => new[] { "L", "P" } },
            new NodeDef { Type = "normal", Title = "Normal",
                Outputs = new[] { new PortDef("Normal", PortType.Vec3) }, Emit = _ => new[] { "N" } },
            new NodeDef { Type = "fresnel", Title = "Fresnel",
                Inputs = new[] { new PortDef("Power", PortType.Float, F(3f)) },
                Outputs = new[] { new PortDef("Fac", PortType.Float) },
                Emit = i => new[] { $"pow(1.0 - clamp(dot(N, V), 0.0, 1.0), max({i[0]}, 0.0001))" } },
            new NodeDef { Type = "noise", Title = "Noise",
                Inputs = new[] { new PortDef("Vector", PortType.Vec3, defaultExpr: "L"), new PortDef("Scale", PortType.Float, F(4f)) },
                Outputs = new[] { new PortDef("Fac", PortType.Float) },
                Emit = i => new[] { $"hz_fbm({i[0]} * {i[1]})" } },
            new NodeDef { Type = "checker", Title = "Checker",
                Inputs = new[] { new PortDef("Vector", PortType.Vec3, defaultExpr: "L"), new PortDef("Scale", PortType.Float, F(4f)),
                                 new PortDef("Color A", PortType.Vec3, V(0.9f, 0.9f, 0.9f)), new PortDef("Color B", PortType.Vec3, V(0.15f, 0.15f, 0.15f)) },
                Outputs = new[] { new PortDef("Color", PortType.Vec3), new PortDef("Fac", PortType.Float) },
                Emit = i => new[] { $"mix({i[2]}, {i[3]}, hz_checker({i[0]} * {i[1]}))", $"hz_checker({i[0]} * {i[1]})" } },
            new NodeDef { Type = "mix", Title = "Mix",
                Inputs = new[] { new PortDef("Fac", PortType.Float, F(0.5f)), new PortDef("A", PortType.Vec3, V(0, 0, 0)), new PortDef("B", PortType.Vec3, V(1, 1, 1)) },
                Outputs = new[] { new PortDef("Color", PortType.Vec3) },
                Emit = i => new[] { $"mix({i[1]}, {i[2]}, clamp({i[0]}, 0.0, 1.0))" } },
            new NodeDef { Type = "multiply", Title = "Multiply",
                Inputs = new[] { new PortDef("A", PortType.Vec3, V(1, 1, 1)), new PortDef("B", PortType.Vec3, V(1, 1, 1)) },
                Outputs = new[] { new PortDef("Color", PortType.Vec3) }, Emit = i => new[] { $"({i[0]} * {i[1]})" } },
            new NodeDef { Type = "add", Title = "Add",
                Inputs = new[] { new PortDef("A", PortType.Vec3, V(0, 0, 0)), new PortDef("B", PortType.Vec3, V(0, 0, 0)) },
                Outputs = new[] { new PortDef("Color", PortType.Vec3) }, Emit = i => new[] { $"({i[0]} + {i[1]})" } },
            // ── shaders ──
            new NodeDef { Type = "principled", Title = "Principled BSDF", Hidden = true,   // legacy: FromJson turns it into Aureon USR
                Inputs = new[] { new PortDef("Base Color", PortType.Vec3, V(0.8f, 0.8f, 0.8f)), new PortDef("Metallic", PortType.Float, F(0f)),
                                 new PortDef("Roughness", PortType.Float, F(0.5f)), new PortDef("Normal", PortType.Vec3, defaultExpr: "N"),
                                 new PortDef("Emission Color", PortType.Vec3, V(1, 1, 1)), new PortDef("Emission Strength", PortType.Float, F(0f)),
                                 new PortDef("Transmission", PortType.Float, F(0f)), new PortDef("IOR", PortType.Float, F(1.45f)),
                                 new PortDef("Alpha", PortType.Float, F(1f)), new PortDef("Thin Wall", PortType.Float, F(0f)) },   // Alpha / Thin Wall: graph data for the path tracer (the viewport shader has no alpha output yet)
                Outputs = new[] { new PortDef("BSDF", PortType.Shader) } },   // read by the compiler through Material Output.Surface
            // Aureon USR (Unified Surface Response): HENGINE's own surface model, the counterpart of the Principled BSDF in Xoeris
            // terms. Essence (Base) / Reflectance (Metal, Sheen, Lustre) / Surface (Spread, Relief, Microdetail) / Radiance (Emission) /
            // Passage (Transmission) / Depth (Subsurface). The first six inputs line up with the Principled BSDF's so the compiler treats
            // both alike; Sheen, Lustre, Microdetail and Subsurface are graph data the viewport shader does not read yet.
            new NodeDef { Type = "aureon", Title = "Aureon USR",
                Inputs = new[] { new PortDef("Base", PortType.Vec3, V(0.8f, 0.8f, 0.8f)), new PortDef("Metal", PortType.Float, F(0f)),
                                 new PortDef("Spread", PortType.Float, F(0.5f)), new PortDef("Relief", PortType.Vec3, defaultExpr: "N"),
                                 new PortDef("Emission", PortType.Vec3, V(1, 1, 1)), new PortDef("Emission Strength", PortType.Float, F(0f)),
                                 new PortDef("Sheen", PortType.Float, F(0f)), new PortDef("Lustre", PortType.Float, F(0.5f)), new PortDef("Microdetail", PortType.Float, F(0f)),
                                 new PortDef("Transmission", PortType.Float, F(0f)), new PortDef("Subsurface", PortType.Float, F(0f)),
                                 new PortDef("Clearcoat", PortType.Float, F(0f)), new PortDef("Coat Spread", PortType.Float, F(0.1f)), new PortDef("Anisotropy", PortType.Float, F(0f)),
                                 new PortDef("Alpha", PortType.Float, F(1f)), new PortDef("Clip", PortType.Float, F(0f)),   // Clip: alpha below it is discarded (0 = off)
                                 new PortDef("Occlusion", PortType.Float, F(1f)) },   // Occlusion: how much ambient light and sky reflection reach the surface (1 = all; imported ORM / AO maps feed it)
                Outputs = new[] { new PortDef("Aureon", PortType.Shader) } },
            // ── textures ──
            new NodeDef { Type = "voronoi", Title = "Voronoi Texture",
                Inputs = new[] { new PortDef("Vector", PortType.Vec3, defaultExpr: "L"), new PortDef("Scale", PortType.Float, F(5f)), new PortDef("Randomness", PortType.Float, F(1f)) },
                Outputs = new[] { new PortDef("Distance", PortType.Float), new PortDef("Color", PortType.Vec3) },
                Emit = i => new[] { $"hz_voronoi({i[0]} * {i[1]}, {i[2]}).x", $"hz_cellcolor({i[0]} * {i[1]}, {i[2]})" } },
            new NodeDef { Type = "wave", Title = "Wave Texture",
                Inputs = new[] { new PortDef("Vector", PortType.Vec3, defaultExpr: "L"), new PortDef("Scale", PortType.Float, F(5f)), new PortDef("Distortion", PortType.Float, F(0f)) },
                Outputs = new[] { new PortDef("Fac", PortType.Float) },
                Emit = i => new[] { $"(0.5 + 0.5 * sin(({i[0]}.x + {i[0]}.y + {i[0]}.z) * {i[1]} + {i[2]} * hz_fbm({i[0]} * {i[1]})))" } },
            new NodeDef { Type = "gradient", Title = "Gradient Texture",
                Inputs = new[] { new PortDef("Vector", PortType.Vec3, defaultExpr: "L") },
                Outputs = new[] { new PortDef("Fac", PortType.Float) },
                Emit = i => new[] { $"clamp({i[0]}.x * 0.5 + 0.5, 0.0, 1.0)" } },
            // ── colour ──
            new NodeDef { Type = "ramp", Title = "Color Ramp",
                Inputs = new[] { new PortDef("Fac", PortType.Float, F(0.5f)), new PortDef("Position A", PortType.Float, F(0f)), new PortDef("Color A", PortType.Vec3, V(0, 0, 0)),
                                 new PortDef("Position B", PortType.Float, F(1f)), new PortDef("Color B", PortType.Vec3, V(1, 1, 1)) },
                Outputs = new[] { new PortDef("Color", PortType.Vec3) },
                Emit = i => new[] { $"mix({i[2]}, {i[4]}, clamp(({i[0]} - {i[1]}) / max({i[3]} - {i[1]}, 1e-5), 0.0, 1.0))" } },
            new NodeDef { Type = "hsv", Title = "Hue/Saturation/Value",
                Inputs = new[] { new PortDef("Color", PortType.Vec3, V(0.8f, 0.8f, 0.8f)), new PortDef("Hue", PortType.Float, F(0.5f)),
                                 new PortDef("Saturation", PortType.Float, F(1f)), new PortDef("Value", PortType.Float, F(1f)) },
                Outputs = new[] { new PortDef("Color", PortType.Vec3) },
                Emit = i => new[] { $"hz_hsv({i[0]}, {i[1]}, {i[2]}, {i[3]})" } },
            new NodeDef { Type = "brightcontrast", Title = "Bright/Contrast",
                Inputs = new[] { new PortDef("Color", PortType.Vec3, V(0.8f, 0.8f, 0.8f)), new PortDef("Bright", PortType.Float, F(0f)), new PortDef("Contrast", PortType.Float, F(0f)) },
                Outputs = new[] { new PortDef("Color", PortType.Vec3) },
                Emit = i => new[] { $"max(({i[0]} - 0.5) * (1.0 + {i[2]}) + 0.5 + {i[1]}, vec3(0.0))" } },
            // ── converter ──
            new NodeDef { Type = "maprange", Title = "Map Range",
                Inputs = new[] { new PortDef("Value", PortType.Float, F(0.5f)), new PortDef("From Min", PortType.Float, F(0f)), new PortDef("From Max", PortType.Float, F(1f)),
                                 new PortDef("To Min", PortType.Float, F(0f)), new PortDef("To Max", PortType.Float, F(1f)) },
                Outputs = new[] { new PortDef("Result", PortType.Float) },
                Emit = i => new[] { $"mix({i[3]}, {i[4]}, clamp(({i[0]} - {i[1]}) / max({i[2]} - {i[1]}, 1e-5), 0.0, 1.0))" } },
            new NodeDef { Type = "separate", Title = "Separate XYZ/RGB",
                Inputs = new[] { new PortDef("Vector", PortType.Vec3, V(0, 0, 0)) },
                Outputs = new[] { new PortDef("X", PortType.Float), new PortDef("Y", PortType.Float), new PortDef("Z", PortType.Float) },
                Emit = i => new[] { $"({i[0]}).x", $"({i[0]}).y", $"({i[0]}).z" } },
            new NodeDef { Type = "combine", Title = "Combine XYZ/RGB",
                Inputs = new[] { new PortDef("X", PortType.Float, F(0f)), new PortDef("Y", PortType.Float, F(0f)), new PortDef("Z", PortType.Float, F(0f)) },
                Outputs = new[] { new PortDef("Vector", PortType.Vec3) },
                Emit = i => new[] { $"vec3({i[0]}, {i[1]}, {i[2]})" } },
            new NodeDef { Type = "math_mul", Title = "Math: Multiply",
                Inputs = new[] { new PortDef("A", PortType.Float, F(1f)), new PortDef("B", PortType.Float, F(1f)) },
                Outputs = new[] { new PortDef("Value", PortType.Float) }, Emit = i => new[] { $"({i[0]} * {i[1]})" } },
            new NodeDef { Type = "math_add", Title = "Math: Add",
                Inputs = new[] { new PortDef("A", PortType.Float, F(0f)), new PortDef("B", PortType.Float, F(0f)) },
                Outputs = new[] { new PortDef("Value", PortType.Float) }, Emit = i => new[] { $"({i[0]} + {i[1]})" } },
            new NodeDef { Type = "math_pow", Title = "Math: Power",
                Inputs = new[] { new PortDef("Base", PortType.Float, F(0.5f)), new PortDef("Exponent", PortType.Float, F(2f)) },
                Outputs = new[] { new PortDef("Value", PortType.Float) }, Emit = i => new[] { $"pow(max({i[0]}, 0.0), {i[1]})" } },
            new NodeDef { Type = "math_sub", Title = "Math: Subtract",
                Inputs = new[] { new PortDef("A", PortType.Float, F(1f)), new PortDef("B", PortType.Float, F(0f)) },
                Outputs = new[] { new PortDef("Value", PortType.Float) }, Emit = i => new[] { $"({i[0]} - {i[1]})" } },
            new NodeDef { Type = "clamp", Title = "Clamp",
                Inputs = new[] { new PortDef("Value", PortType.Float, F(0.5f)), new PortDef("Min", PortType.Float, F(0f)), new PortDef("Max", PortType.Float, F(1f)) },
                Outputs = new[] { new PortDef("Result", PortType.Float) }, Emit = i => new[] { $"clamp({i[0]}, {i[1]}, {i[2]})" } },
        };

        public static bool IsSurfaceShader(string type) => type is "principled" or "aureon";
        public static bool IsTextureNode(string type) => type is "image" or "video";   // both keep their file in Strings["Image"]
        public static bool IsVideoFile(string? path) =>
            path != null && System.IO.Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" or ".m4v" or ".wmv" or ".gif";

        // the input a Principled-BSDF-style name stands for on a node: Aureon renames Base Color / Metallic / Roughness / Normal / Emission Color
        public static string PortOf(GraphNode host, string principled) => host.Type == "aureon"
            ? principled switch { "Base Color" => "Base", "Metallic" => "Metal", "Roughness" => "Spread", "Normal" => "Relief", "Emission Color" => "Emission", _ => principled }
            : host.Type == "output" && principled == "Emission Color" ? "Emission" : principled;

        public static NodeDef Get(string type) =>
            All.FirstOrDefault(d => d.Type == type) ?? throw new ArgumentException($"unknown shader node type '{type}'");
    }

    public sealed class GraphNode
    {
        public int Id { get; set; }
        public string Type { get; set; } = "";
        public float X { get; set; }
        public float Y { get; set; }
        public Dictionary<string, float[]> Values { get; set; } = new();  // edited constants by input name
        public Dictionary<string, string> Strings { get; set; } = new();  // text settings (Image Texture: "Image" = file path)
        [System.Text.Json.Serialization.JsonIgnore] public NodeDef Def => ShaderNodeLibrary.Get(Type);

        public float[] ValueOf(PortDef input) => Values.TryGetValue(input.Name, out var v) ? v : input.Default;
    }

    public sealed class GraphLink
    {
        public int FromNode { get; set; }
        public string FromPort { get; set; } = "";
        public int ToNode { get; set; }
        public string ToPort { get; set; } = "";
    }

    public sealed class ShaderGraph
    {
        public List<GraphNode> Nodes { get; set; } = new();
        public List<GraphLink> Links { get; set; } = new();
        public int NextId { get; set; } = 1;

        // Output node fed by a Color node - what a fresh material starts as.
        public static ShaderGraph CreateDefault()
        {
            var g = new ShaderGraph();
            var color = g.AddNode("color", 40, 60);
            var aureon = g.AddNode("aureon", 240, 40);
            var output = g.AddNode("output", 520, 60);
            g.Connect(color.Id, "Color", aureon.Id, "Base");
            g.Connect(aureon.Id, "Aureon", output.Id, "Surface");
            return g;
        }

        public GraphNode? Find(int id) => Nodes.FirstOrDefault(n => n.Id == id);

        public GraphNode AddNode(string type, float x, float y)
        {
            ShaderNodeLibrary.Get(type);  // validate
            var n = new GraphNode { Id = NextId++, Type = type, X = x, Y = y };
            Nodes.Add(n);
            return n;
        }

        public void RemoveNode(int id)
        {
            Nodes.RemoveAll(n => n.Id == id);
            Links.RemoveAll(l => l.FromNode == id || l.ToNode == id);
        }

        // Links an output to an input. An input takes one link (a new one replaces the old); links that
        // would create a cycle, or name missing nodes/ports, are refused. Returns false with a reason.
        public bool Connect(int fromNode, string fromPort, int toNode, string toPort) => TryConnect(fromNode, fromPort, toNode, toPort, out _);

        public bool TryConnect(int fromNode, string fromPort, int toNode, string toPort, out string reason)
        {
            var a = Find(fromNode); var b = Find(toNode);
            if (a == null || b == null) { reason = "node not found"; return false; }
            if (!a.Def.Outputs.Any(p => p.Name == fromPort)) { reason = $"{a.Def.Title} has no output '{fromPort}'"; return false; }
            if (!b.Def.Inputs.Any(p => p.Name == toPort)) { reason = $"{b.Def.Title} has no input '{toPort}'"; return false; }
            if (fromNode == toNode || DependsOn(fromNode, toNode)) { reason = "that link would create a cycle"; return false; }
            Links.RemoveAll(l => l.ToNode == toNode && l.ToPort == toPort);
            Links.Add(new GraphLink { FromNode = fromNode, FromPort = fromPort, ToNode = toNode, ToPort = toPort });
            reason = "";
            return true;
        }

        public void Disconnect(int toNode, string toPort) => Links.RemoveAll(l => l.ToNode == toNode && l.ToPort == toPort);

        public GraphLink? LinkInto(int toNode, string toPort) => Links.FirstOrDefault(l => l.ToNode == toNode && l.ToPort == toPort);

        // true if `node` (transitively) takes input from `upstream`
        private bool DependsOn(int node, int upstream)
        {
            var stack = new Stack<int>(new[] { node });
            var seen = new HashSet<int>();
            while (stack.Count > 0)
            {
                int n = stack.Pop();
                if (n == upstream) return true;
                if (!seen.Add(n)) continue;
                foreach (var l in Links.Where(l => l.ToNode == n)) stack.Push(l.FromNode);
            }
            return false;
        }

        // Principled BSDF is Blender's; HENGINE's surface shader is Aureon USR. Old graphs: every Principled node becomes an Aureon
        // node in place, its constants and links moved to the matching Aureon inputs (IOR / Thin Wall have no Aureon input and go).
        public void MigratePrincipled()
        {
            foreach (var n in Nodes.Where(n => n.Type == "principled").ToList())
            {
                var probe = new GraphNode { Type = "aureon" };
                var values = new Dictionary<string, float[]>();
                foreach (var (k, v) in n.Values)
                {
                    string to = ShaderNodeLibrary.PortOf(probe, k);
                    if (probe.Def.Inputs.Any(p => p.Name == to)) values[to] = v;
                }
                n.Type = "aureon";
                n.Values = values;
                foreach (var l in Links.ToList())
                {
                    if (l.FromNode == n.Id) l.FromPort = "Aureon";
                    if (l.ToNode != n.Id) continue;
                    string to = ShaderNodeLibrary.PortOf(probe, l.ToPort);
                    if (probe.Def.Inputs.Any(p => p.Name == to)) l.ToPort = to; else Links.Remove(l);
                }
            }
        }

        static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
        public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);
        public static ShaderGraph FromJson(string json)
        {
            var g = JsonSerializer.Deserialize<ShaderGraph>(json) ?? throw new FormatException("empty shader graph");
            foreach (var n in g.Nodes) ShaderNodeLibrary.Get(n.Type);  // reject unknown node types early
            g.MigratePrincipled();
            g.NextId = Math.Max(g.NextId, g.Nodes.Count == 0 ? 1 : g.Nodes.Max(n => n.Id) + 1);
            return g;
        }
    }

    public sealed class ShaderCompileResult
    {
        public bool Ok { get; init; }
        public string Glsl { get; init; } = "";
        public string Hsl { get; init; } = "";               // E4: proprietary HSL 1.1 shader source
        public string Error { get; init; } = "";
        public List<string> Images { get; init; } = new();   // texture slot -> image file (Image Texture nodes)
        public List<int> ImageNodeIds { get; init; } = new(); // texture slot -> Image Texture node id
        public List<bool> Videos { get; init; } = new();      // texture slot -> fed by a Video Texture (frames streamed by the editor)
    }

    // What the path tracer can use of a graph: the Material Output's inputs when they're constants, Color /
    // Value nodes, or an Image Texture (its slot) feeding Base Color. Anything procedural falls back to the
    // input's default.
    public sealed class PTMaterial
    {
        public float[] Base = { 0.8f, 0.8f, 0.8f };
        public float Metallic, Roughness = 0.5f;
        public float[] Emission = { 0, 0, 0 };
        public int TexSlot = -1;
        public float Transmission = 0f;
        public float IOR = 1.45f;
        public float Alpha = 1f;
        public bool ThinWall;
        // Aureon USR extras
        public float Sheen, Lustre = 0.5f, Microdetail, Subsurface, Clearcoat, CoatSpread = 0.1f, Anisotropy, Clip;
        public bool AlphaTex;   // alpha comes from the alpha channel of the image feeding Alpha
    }

    public static class ShaderGraphCompiler
    {
        public static PTMaterial EvaluateForPathTracer(ShaderGraph g)
        {
            var r = new PTMaterial();
            var output = g.Nodes.FirstOrDefault(n => n.Type == "output");
            if (output == null) return r;
            var compiled = Compile(g);
            var imageSlots = compiled.Images;
            int imageIndex(GraphNode n) => compiled.ImageNodeIds.IndexOf(n.Id);   // the compiler's slot order
            var surfLink = g.LinkInto(output.Id, "Surface");
            var bsdf = surfLink != null && g.Find(surfLink.FromNode) is GraphNode b && ShaderNodeLibrary.IsSurfaceShader(b.Type) ? b : null;
            var host = bsdf ?? output;
            float[] Value(string port, float[] fallback)
            {
                port = ShaderNodeLibrary.PortOf(host, port);
                var def = host.Def.Inputs.FirstOrDefault(p => p.Name == port);
                if (def == null) return fallback;   // this shader has no such input (e.g. IOR on Aureon)
                var link = g.LinkInto(host.Id, port);
                if (link == null) return host.ValueOf(def);
                var src = g.Find(link.FromNode);
                if (src == null) return fallback;
                if (src.Type is "color" or "value") return src.ValueOf(src.Def.Inputs[0]);
                return fallback;
            }
            r.Base = Value("Base Color", r.Base);
            r.Metallic = Value("Metallic", new[] { 0f })[0];
            r.Roughness = Value("Roughness", new[] { 0.5f })[0];
            r.Emission = Value("Emission Color", r.Emission);
            r.Transmission = Value("Transmission", new[] { 0f })[0];
            r.IOR = Value("IOR", new[] { 1.45f })[0];
            r.Alpha = Value("Alpha", new[] { 1f })[0];
            r.ThinWall = Value("Thin Wall", new[] { 0f })[0] > 0.5f;
            r.Sheen = Value("Sheen", new[] { 0f })[0]; r.Lustre = Value("Lustre", new[] { 0.5f })[0]; r.Microdetail = Value("Microdetail", new[] { 0f })[0];
            r.Subsurface = Value("Subsurface", new[] { 0f })[0]; r.Clearcoat = Value("Clearcoat", new[] { 0f })[0]; r.CoatSpread = Value("Coat Spread", new[] { 0.1f })[0];
            r.Anisotropy = Value("Anisotropy", new[] { 0f })[0]; r.Clip = Value("Clip", new[] { 0f })[0];
            var alphaLink = g.LinkInto(host.Id, "Alpha");
            r.AlphaTex = alphaLink != null && alphaLink.FromPort == "Alpha" && g.Find(alphaLink.FromNode) is { } an && ShaderNodeLibrary.IsTextureNode(an.Type);
            if (bsdf != null)
            {
                float k = Value("Emission Strength", new[] { 0f })[0];
                r.Emission = r.Emission.Select(x => x * k).ToArray();
            }
            var baseLink = g.LinkInto(host.Id, ShaderNodeLibrary.PortOf(host, "Base Color"));
            // the base colour is an image, optionally multiplied by constant colours (Image -> Multiply(Color) -> Base): the image
            // slot plus the product of the constants as a tint (the path tracers multiply base by the texel)
            (GraphNode? Img, float[] Tint)? Resolve(GraphNode? node, string fromPort, int depth)
            {
                if (node == null || depth > 8) return null;
                if (ShaderNodeLibrary.IsTextureNode(node.Type)) return fromPort == "Color" ? (node, new[] { 1f, 1f, 1f }) : null;
                if (node.Type == "color") return (null, Vec3(node.ValueOf(node.Def.Inputs[0])));
                if (node.Type != "multiply") return null;
                var parts = new List<(GraphNode? Img, float[] Tint)>();
                foreach (var input in node.Def.Inputs.Take(2))
                {
                    var l = g.LinkInto(node.Id, input.Name);
                    if (l == null) { parts.Add((null, Vec3(node.ValueOf(input)))); continue; }
                    var sub = Resolve(g.Find(l.FromNode), l.FromPort, depth + 1);
                    if (sub == null) return null;
                    parts.Add(sub.Value);
                }
                if (parts[0].Img != null && parts[1].Img != null) return null;   // two images: not representable
                return (parts[0].Img ?? parts[1].Img, new[] { parts[0].Tint[0] * parts[1].Tint[0], parts[0].Tint[1] * parts[1].Tint[1], parts[0].Tint[2] * parts[1].Tint[2] });
            }
            static float[] Vec3(float[] v) => v.Length >= 3 ? v : new[] { v[0], v[0], v[0] };
            if (baseLink != null && Resolve(g.Find(baseLink.FromNode), baseLink.FromPort, 0) is { Img: { } img } res)
            {
                int k = imageIndex(img);
                if (k >= 0 && k < imageSlots.Count) { r.TexSlot = k; r.Base = res.Tint; }
            }
            if (r.Base.Length == 1) r.Base = new[] { r.Base[0], r.Base[0], r.Base[0] };
            if (r.Emission.Length == 1) r.Emission = new[] { r.Emission[0], r.Emission[0], r.Emission[0] };
            return r;
        }

        // Helper functions available to every node's expression.
        public const string Prelude = @"float hz_hash(vec3 p) { p = fract(p * 0.3183099 + 0.1); p *= 17.0; return fract(p.x * p.y * p.z * (p.x + p.y + p.z)); }
float hz_noise(vec3 x) {
    vec3 i = floor(x), f = fract(x); f = f * f * (3.0 - 2.0 * f);
    return mix(mix(mix(hz_hash(i + vec3(0,0,0)), hz_hash(i + vec3(1,0,0)), f.x), mix(hz_hash(i + vec3(0,1,0)), hz_hash(i + vec3(1,1,0)), f.x), f.y),
               mix(mix(hz_hash(i + vec3(0,0,1)), hz_hash(i + vec3(1,0,1)), f.x), mix(hz_hash(i + vec3(0,1,1)), hz_hash(i + vec3(1,1,1)), f.x), f.y), f.z);
}
float hz_fbm(vec3 x) { float a = 0.5, s = 0.0; for (int k = 0; k < 4; ++k) { s += a * hz_noise(x); x *= 2.03; a *= 0.5; } return s / 0.9375; }
float hz_checker(vec3 x) { vec3 c = floor(x + 1e-4); return mod(c.x + c.y + c.z, 2.0); }
vec3 hz_mapping(vec3 v, vec3 s, vec3 o, float rotDeg) {
    float a = radians(rotDeg), c = cos(a), sn = sin(a);
    vec3 r = vec3(v.x * c - v.y * sn, v.x * sn + v.y * c, v.z);
    return r * s + o;
}
// tangent frame from screen-space derivatives (no stored tangents needed)
vec3 hz_normal_map(vec3 N, vec3 P, vec2 uv, vec3 c, float s) {
    vec3 dp1 = dFdx(P), dp2 = dFdy(P);
    vec2 du1 = dFdx(uv), du2 = dFdy(uv);
    vec3 dp2perp = cross(dp2, N), dp1perp = cross(N, dp1);
    vec3 T = dp2perp * du1.x + dp1perp * du2.x;
    vec3 B = dp2perp * du1.y + dp1perp * du2.y;
    float inv = inversesqrt(max(max(dot(T, T), dot(B, B)), 1e-20));
    vec3 m = c * 2.0 - 1.0;
    m.xy *= s;
    return normalize(T * inv * m.x + B * inv * m.y + N * m.z);
}
vec3 hz_hash3(vec3 p) { return fract(sin(vec3(dot(p, vec3(127.1, 311.7, 74.7)), dot(p, vec3(269.5, 183.3, 246.1)), dot(p, vec3(113.5, 271.9, 124.6)))) * 43758.5453); }
// x: distance to the nearest feature point, yzw: that cell's id
vec4 hz_voronoi(vec3 x, float rnd) {
    vec3 i = floor(x), f = fract(x);
    float best = 1e9; vec3 id = vec3(0.0);
    for (int a = -1; a <= 1; a++) for (int b = -1; b <= 1; b++) for (int c = -1; c <= 1; c++) {
        vec3 g = vec3(a, b, c);
        vec3 o = hz_hash3(i + g) * clamp(rnd, 0.0, 1.0);
        float d = length(g + o - f);
        if (d < best) { best = d; id = i + g; }
    }
    return vec4(best, id);
}
vec3 hz_cellcolor(vec3 x, float rnd) { return hz_hash3(hz_voronoi(x, rnd).yzw + 0.37); }
vec3 hz_hsv(vec3 c, float h, float s, float v) {
    vec4 K = vec4(0.0, -1.0 / 3.0, 2.0 / 3.0, -1.0);
    vec4 p = mix(vec4(c.bg, K.wz), vec4(c.gb, K.xy), step(c.b, c.g));
    vec4 q = mix(vec4(p.xyw, c.r), vec4(c.r, p.yzx), step(p.x, c.r));
    float d = q.x - min(q.w, q.y), e = 1.0e-10;
    vec3 hsv = vec3(abs(q.z + (q.w - q.y) / (6.0 * d + e)), d / (q.x + e), q.x);
    hsv.x = fract(hsv.x + h - 0.5); hsv.y = clamp(hsv.y * s, 0.0, 1.0); hsv.z *= v;
    vec3 rgb = clamp(abs(mod(hsv.x * 6.0 + vec3(0.0, 4.0, 2.0), 6.0) - 3.0) - 1.0, 0.0, 1.0);
    return hsv.z * mix(vec3(1.0), rgb, hsv.y);
}
vec3 hz_bump(vec3 N, vec3 P, float h, float s) {
    vec3 dpdx = dFdx(P), dpdy = dFdy(P);
    float dhdx = dFdx(h), dhdy = dFdy(h);
    vec3 r1 = cross(dpdy, N), r2 = cross(N, dpdx);
    float det = dot(dpdx, r1);
    vec3 g = sign(det) * (dhdx * r1 + dhdy * r2);
    return normalize(abs(det) * N - s * 0.1 * g);
}
";

        static string Lit(float f)
        {
            var s = f.ToString("0.0#####", CultureInfo.InvariantCulture);
            return s;
        }

        static string Literal(PortType t, float[] v) =>
            t == PortType.Float ? Lit(v[0]) : t == PortType.Shader ? "0.0" : $"vec3({Lit(v[0])}, {Lit(v[1])}, {Lit(v[2])})";

        static string Convert(string expr, PortType from, PortType to) =>
            from == to ? expr : from == PortType.Shader || to == PortType.Shader ? (to == PortType.Vec3 ? "vec3(0.0)" : "0.0")
            : to == PortType.Vec3 ? $"vec3({expr})" : $"dot({expr}, vec3(0.333333))";

        public static ShaderCompileResult Compile(ShaderGraph g)
        {
            var outputs = g.Nodes.Where(n => n.Type == "output").ToList();
            if (outputs.Count != 1)
                return new ShaderCompileResult { Error = outputs.Count == 0 ? "the graph needs a Material Output node" : "the graph has more than one Material Output node" };

            // depth-first topological order of everything the output depends on
            var order = new List<GraphNode>();
            var state = new Dictionary<int, int>();  // 1 visiting, 2 done
            string? cycle = null;
            void Visit(GraphNode n)
            {
                if (cycle != null) return;
                if (state.TryGetValue(n.Id, out var st)) { if (st == 1) cycle = n.Def.Title; return; }
                state[n.Id] = 1;
                foreach (var l in g.Links.Where(l => l.ToNode == n.Id))
                    if (g.Find(l.FromNode) is GraphNode src) Visit(src);
                state[n.Id] = 2;
                order.Add(n);
            }
            Visit(outputs[0]);
            if (cycle != null) return new ShaderCompileResult { Error = $"cycle through {cycle}" };

            // texture slots for the Image Texture nodes that feed the output
            var images = new List<string>();
            var slotOf = new Dictionary<int, int>();
            var imageIds = new List<int>();
            var videos = new List<bool>();
            foreach (var n in order.Where(n => ShaderNodeLibrary.IsTextureNode(n.Type)))
            {
                videos.Add(n.Type == "video");
                if (images.Count == 4) return new ShaderCompileResult { Error = "a material can use at most 4 image textures" };
                slotOf[n.Id] = images.Count;
                imageIds.Add(n.Id);
                images.Add(n.Strings.TryGetValue("Image", out var path) ? path : "");
            }

            var sb = new StringBuilder();
            sb.Append(Prelude);
            // hz_material2: hz_material plus Sheen / Lustre (specular) / Microdetail / Subsurface (the viewport picks its main() by this name; older saved snippets keep hz_material)
            sb.AppendLine("void hz_material2(vec3 P, vec3 L, vec3 N, vec3 V, vec2 UV, out vec3 baseColor, out vec3 emission, out float roughness, out float metallic, out vec3 normal, out float sheen, out float lustre, out float microdetail, out float subsurface, out float clearcoat, out float coatRough, out float aniso, out float alpha, out float clip) {");
            sb.AppendLine("    sheen = 0.0; lustre = 0.5; microdetail = 0.0; subsurface = 0.0; clearcoat = 0.0; coatRough = 0.1; aniso = 0.0; alpha = 1.0; clip = 0.0;");
            var vars = new Dictionary<(int, string), (string name, PortType type)>();
            var inputsOf = new Dictionary<int, string[]>();   // Principled BSDF: its input expressions, used by the output
            foreach (var n in order)
            {
                var def = n.Def;
                var ins = new string[def.Inputs.Length];
                for (int k = 0; k < def.Inputs.Length; k++)
                {
                    var port = def.Inputs[k];
                    var link = g.LinkInto(n.Id, port.Name);
                    if (link != null && vars.TryGetValue((link.FromNode, link.FromPort), out var src))
                        ins[k] = Convert(src.name, src.type, port.Type);
                    else
                        ins[k] = port.DefaultExpr ?? Literal(port.Type, n.ValueOf(port));
                }
                if (ShaderNodeLibrary.IsSurfaceShader(n.Type)) { inputsOf[n.Id] = ins; continue; }
                if (n.Type == "output")
                {
                    string In(string name) => ins[Array.FindIndex(def.Inputs, p => p.Name == name)];
                    var surf = g.LinkInto(n.Id, "Surface");
                    if (surf != null && g.Find(surf.FromNode) is GraphNode bsdf && ShaderNodeLibrary.IsSurfaceShader(bsdf.Type) && inputsOf.TryGetValue(bsdf.Id, out var bi))
                    {
                        sb.AppendLine($"    baseColor = clamp({bi[0]}, 0.0, 1.0);  // Principled BSDF");
                        sb.AppendLine($"    metallic = clamp({bi[1]}, 0.0, 1.0);");
                        sb.AppendLine($"    roughness = clamp({bi[2]}, 0.0, 1.0);");
                        sb.AppendLine($"    normal = {bi[3]};");
                        sb.AppendLine($"    emission = max({bi[4]} * {bi[5]}, vec3(0.0));");
                        int ao = Array.FindIndex(bsdf.Def.Inputs, p => p.Name == "Occlusion");
                        if (ao >= 0) sb.AppendLine($"    hzMatOcc = clamp({bi[ao]}, 0.0, 1.0);");   // a global of the lighting code: scales the ambient term
                        foreach (var (port, glsl) in new[] { ("Sheen", "sheen"), ("Lustre", "lustre"), ("Microdetail", "microdetail"), ("Subsurface", "subsurface"), ("Clearcoat", "clearcoat"), ("Coat Spread", "coatRough"), ("Anisotropy", "aniso"), ("Alpha", "alpha"), ("Clip", "clip") })
                        {
                            int at = Array.FindIndex(bsdf.Def.Inputs, p => p.Name == port);
                            if (at >= 0) sb.AppendLine($"    {glsl} = clamp({bi[at]}, 0.0, 1.0);");
                        }
                        continue;
                    }
                    sb.AppendLine($"    baseColor = clamp({In("Base Color")}, 0.0, 1.0);");
                    sb.AppendLine($"    metallic = clamp({In("Metallic")}, 0.0, 1.0);");
                    sb.AppendLine($"    roughness = clamp({In("Roughness")}, 0.0, 1.0);");
                    sb.AppendLine($"    normal = {In("Normal")};");
                    sb.AppendLine($"    emission = max({In("Emission")}, vec3(0.0));");
                    continue;
                }
                string[] exprs;
                if (ShaderNodeLibrary.IsTextureNode(n.Type))
                {
                    string tv = $"t{n.Id}";
                    sb.AppendLine($"    vec4 {tv} = texture(uTex{slotOf[n.Id]}, ({ins[0]}).xy);  // Image Texture");
                    exprs = new[] { $"{tv}.rgb", $"{tv}.a" };
                }
                else exprs = def.Emit(ins);
                for (int k = 0; k < def.Outputs.Length; k++)
                {
                    var o = def.Outputs[k];
                    string name = $"n{n.Id}_{k}";
                    if (o.Type == PortType.Shader) continue;
                    sb.AppendLine($"    {(o.Type == PortType.Float ? "float" : "vec3")} {name} = {exprs[k]};  // {def.Title}.{o.Name}");
                    vars[(n.Id, o.Name)] = (name, o.Type);
                }
            }
            sb.AppendLine("}");
            string hsl = CompileHsl(g, order, slotOf, images.Count);
            return new ShaderCompileResult { Ok = true, Glsl = sb.ToString(), Hsl = hsl, Images = images, ImageNodeIds = imageIds, Videos = videos };
        }

        // E4: compile the node graph directly to proprietary HSL 1.1 (ARCHITECTURE §10.6).
        // Produces a complete, self-contained HSL shader accepted by source/HSL (hslc -> SPIR-V / GLSL ES 3.00).
        static string HslLiteral(PortType t, float[] v) =>
            t == PortType.Float ? Lit(v[0]) : t == PortType.Shader ? "0.0" : $"float3({Lit(v[0])}, {Lit(v[1])}, {Lit(v[2])})";

        static string HslConvert(string expr, PortType from, PortType to) =>
            from == to ? expr : from == PortType.Shader || to == PortType.Shader ? (to == PortType.Vec3 ? "float3(0.0)" : "0.0")
            : to == PortType.Vec3 ? $"float3({expr})" : $"dot({expr}, float3(0.333333))";

        static string ToHslExpr(string glslExpr) =>
            glslExpr.Replace("vec3(", "float3(").Replace("vec2(", "float2(").Replace("vec4(", "float4(");

        static string CompileHsl(ShaderGraph g, List<GraphNode> order, Dictionary<int, int> slotOf, int texCount)
        {
            var h = new StringBuilder();
            h.AppendLine("// Generated by HENGINE ShaderGraph -> HSL 1.1 (ARCHITECTURE §10.6)");
            h.AppendLine("shader MaterialGraph {");
            h.AppendLine("    properties {");
            h.AppendLine("        float4x4 MVP; float4x4 Model; float3 Eye; float Lit;");
            h.AppendLine("        float3 SunDir; float3 SunCol; float3 SkyUp; float3 SkyDown; float Exposure;");
            for (int t = 0; t < texCount; t++) h.AppendLine($"        texture2D Tex{t};");
            h.AppendLine("    }");
            h.AppendLine("    attributes { float3 position; float3 normal; float2 uv; }");
            h.AppendLine("    varyings { float3 world; float3 local; float3 normal; float2 uv; }");
            h.AppendLine(@"
    fn hz_hash(float3 pIn) -> float {
        var p = fract(pIn * 0.3183099 + float3(0.1));
        p *= 17.0;
        return fract(p.x * p.y * p.z * (p.x + p.y + p.z));
    }
    fn hz_noise(float3 x) -> float {
        let i = floor(x);
        var f = fract(x);
        f = f * f * (float3(3.0) - 2.0 * f);
        let a = mix(mix(hz_hash(i), hz_hash(i + float3(1.0, 0.0, 0.0)), f.x),
                    mix(hz_hash(i + float3(0.0, 1.0, 0.0)), hz_hash(i + float3(1.0, 1.0, 0.0)), f.x), f.y);
        let b = mix(mix(hz_hash(i + float3(0.0, 0.0, 1.0)), hz_hash(i + float3(1.0, 0.0, 1.0)), f.x),
                    mix(hz_hash(i + float3(0.0, 1.0, 1.0)), hz_hash(i + float3(1.0, 1.0, 1.0)), f.x), f.y);
        return mix(a, b, f.z);
    }
    fn hz_fbm(float3 xIn) -> float {
        var x = xIn;
        var a = 0.5;
        var s = 0.0;
        for k in 0..4 { s += a * hz_noise(x); x *= 2.03; a *= 0.5; }
        return s / 0.9375;
    }
    fn hz_checker(float3 x) -> float {
        let c = floor(x + float3(1e-4));
        let sum = c.x + c.y + c.z;
        return sum - 2.0 * floor(sum * 0.5);
    }
    fn hz_mapping(float3 v, float3 s, float3 o, float rotDeg) -> float3 {
        let a = radians(rotDeg);
        let c = cos(a);
        let sn = sin(a);
        return float3(v.x * c - v.y * sn, v.x * sn + v.y * c, v.z) * s + o;
    }
    fn hz_normal_map(float3 N, float3 P, float2 uv, float3 c, float s) -> float3 {
        var refUp = float3(0.0, 1.0, 0.0);
        if (abs(N.y) >= 0.99) { refUp = float3(1.0, 0.0, 0.0); }
        let T = normalize(cross(refUp, N));
        let B = cross(N, T);
        let m = c * 2.0 - float3(1.0);
        return normalize(T * (m.x * s) + B * (m.y * s) + N * m.z);
    }
    fn hz_bump(float3 N, float3 P, float h, float s) -> float3 { return N; }
    fn hz_hash3(float3 p) -> float3 {
        return fract(sin(float3(dot(p, float3(127.1, 311.7, 74.7)), dot(p, float3(269.5, 183.3, 246.1)), dot(p, float3(113.5, 271.9, 124.6)))) * 43758.5453);
    }
    fn hz_voronoi(float3 x, float rnd) -> float4 {
        let i = floor(x);
        let f = fract(x);
        var best = 1e9;
        var id = float3(0.0);
        for ia in 0..3 {
            for ib in 0..3 {
                for ic in 0..3 {
                    let g = float3(float(ia - 1), float(ib - 1), float(ic - 1));
                    let o = hz_hash3(i + g) * clamp(rnd, 0.0, 1.0);
                    let d = length(g + o - f);
                    if (d < best) { best = d; id = i + g; }
                }
            }
        }
        return float4(best, id);
    }
    fn hz_cellcolor(float3 x, float rnd) -> float3 { return hz_hash3(hz_voronoi(x, rnd).yzw + float3(0.37)); }
    fn hz_hsv(float3 c, float h, float s, float v) -> float3 {
        let K = float4(0.0, -1.0 / 3.0, 2.0 / 3.0, -1.0);
        let p = mix(float4(c.bg, K.wz), float4(c.gb, K.xy), step(c.b, c.g));
        let q = mix(float4(p.xyw, c.r), float4(c.r, p.yzx), step(p.x, c.r));
        let d = q.x - min(q.w, q.y);
        let e = 1.0e-10;
        let hx = fract(abs(q.z + (q.w - q.y) / (6.0 * d + e)) + h - 0.5);
        let hy = clamp((d / (q.x + e)) * s, 0.0, 1.0);
        let hz = q.x * v;
        let k6 = hx * 6.0 + float3(0.0, 4.0, 2.0);
        let m6 = k6 - 6.0 * floor(k6 / 6.0);
        let rgb = clamp(abs(m6 - float3(3.0)) - float3(1.0), float3(0.0), float3(1.0));
        return hz * mix(float3(1.0), rgb, hy);
    }
    vertex {
        vary.local = attr.position;
        vary.world = (Model * float4(attr.position, 1.0)).xyz;
        vary.normal = (Model * float4(attr.normal, 0.0)).xyz;
        vary.uv = attr.uv;
        return MVP * float4(attr.position, 1.0);
    }
    fragment {
        let P = vary.world;
        let L = vary.local;
        var N = normalize(vary.normal);
        if (!front_facing()) { N = -N; }
        let V = normalize(Eye - P);
        let UV = vary.uv;
        var baseColor = float3(0.8);
        var emission = float3(0.0);
        var roughness = 0.5;
        var metallic = 0.0;
        var outN = N;");

            var vars = new Dictionary<(int, string), (string name, PortType type)>();
            var inputsOf = new Dictionary<int, string[]>();
            foreach (var n in order)
            {
                var def = n.Def;
                var ins = new string[def.Inputs.Length];
                for (int k = 0; k < def.Inputs.Length; k++)
                {
                    var port = def.Inputs[k];
                    var link = g.LinkInto(n.Id, port.Name);
                    if (link != null && vars.TryGetValue((link.FromNode, link.FromPort), out var src))
                        ins[k] = HslConvert(src.name, src.type, port.Type);
                    else
                        ins[k] = port.DefaultExpr != null ? ToHslExpr(port.DefaultExpr) : HslLiteral(port.Type, n.ValueOf(port));
                }
                if (ShaderNodeLibrary.IsSurfaceShader(n.Type)) { inputsOf[n.Id] = ins; continue; }
                if (n.Type == "output")
                {
                    string In(string name) => ins[Array.FindIndex(def.Inputs, p => p.Name == name)];
                    var surf = g.LinkInto(n.Id, "Surface");
                    if (surf != null && g.Find(surf.FromNode) is GraphNode bsdf && ShaderNodeLibrary.IsSurfaceShader(bsdf.Type) && inputsOf.TryGetValue(bsdf.Id, out var bi))
                    {
                        h.AppendLine($"        baseColor = clamp({bi[0]}, float3(0.0), float3(1.0));");
                        h.AppendLine($"        metallic = clamp({bi[1]}, 0.0, 1.0);");
                        h.AppendLine($"        roughness = clamp({bi[2]}, 0.0, 1.0);");
                        h.AppendLine($"        outN = normalize({bi[3]});");
                        h.AppendLine($"        emission = max({bi[4]} * {bi[5]}, float3(0.0));");
                        continue;
                    }
                    h.AppendLine($"        baseColor = clamp({In("Base Color")}, float3(0.0), float3(1.0));");
                    h.AppendLine($"        metallic = clamp({In("Metallic")}, 0.0, 1.0);");
                    h.AppendLine($"        roughness = clamp({In("Roughness")}, 0.0, 1.0);");
                    h.AppendLine($"        outN = normalize({In("Normal")});");
                    h.AppendLine($"        emission = max({In("Emission")}, float3(0.0));");
                    continue;
                }
                string[] exprs;
                if (ShaderNodeLibrary.IsTextureNode(n.Type))
                {
                    string tv = $"t{n.Id}";
                    h.AppendLine($"        let {tv} = sample(Tex{slotOf[n.Id]}, ({ins[0]}).xy);");
                    exprs = new[] { $"{tv}.rgb", $"{tv}.a" };
                }
                else
                {
                    exprs = def.Emit(ins).Select(ToHslExpr).ToArray();
                }
                for (int k = 0; k < def.Outputs.Length; k++)
                {
                    var o = def.Outputs[k];
                    string name = $"n{n.Id}_{k}";
                    if (o.Type == PortType.Shader) continue;
                    h.AppendLine($"        let {name} = {exprs[k]};  // {def.Title}.{o.Name}");
                    vars[(n.Id, o.Name)] = (name, o.Type);
                }
            }
            h.AppendLine(@"        if (Lit < 0.5) { return float4(baseColor + emission, 1.0); }
        let ndl = max(dot(outN, SunDir), 0.0);
        let hemi = mix(SkyDown, SkyUp, clamp(outN.y * 0.5 + 0.5, 0.0, 1.0));
        let a = pow(max(baseColor, float3(0.0)), float3(2.2));
        let hdr = a * (1.0 - metallic * 0.7) * (SunCol * ndl / 3.14159265 + hemi) + emission;
        let x = clamp((hdr * Exposure * (2.51 * hdr * Exposure + float3(0.03))) / (hdr * Exposure * (2.43 * hdr * Exposure + float3(0.59)) + float3(0.14)), float3(0.0), float3(1.0));
        return float4(pow(x, float3(1.0 / 2.2)), 1.0);
    }
}");
            return h.ToString();
        }
    }
}
