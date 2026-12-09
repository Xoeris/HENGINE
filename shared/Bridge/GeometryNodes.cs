using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Geometry Nodes (Blender's procedural modelling), as a modifier: a node tree whose Group Input is the mesh the
    // stack has so far and whose Group Output replaces it. Values flow as constants (no per-element fields): nodes
    // produce geometry, numbers or vectors; everything is evaluated in the object's mesh space (the editor's cage
    // units, a primitive spans -1..1).
    public enum GeoPort { Geometry, Float, Vector, Image, Color }   // Image / Color: compositor nodes

    public sealed record GeoPortDef(string Name, GeoPort Type, float[]? Default = null, string[]? Options = null, float Min = float.NegativeInfinity, float Max = float.PositiveInfinity)
    {
        public float[] Def => Default ?? (Type is GeoPort.Vector or GeoPort.Color or GeoPort.Image ? new float[] { 0, 0, 0 } : new float[] { 0 });
    }

    public sealed class GeoNodeDef
    {
        public string Type = "", Title = "", Category = "";
        public GeoPortDef[] Inputs = Array.Empty<GeoPortDef>();
        public GeoPortDef[] Outputs = Array.Empty<GeoPortDef>();
    }

    public sealed class GeoNode
    {
        public int Id { get; set; }
        public string Type { get; set; } = "";
        public float X { get; set; }
        public float Y { get; set; }
        public Dictionary<string, float[]> Values { get; set; } = new();
        public float[] ValueOf(GeoPortDef p) => Values.TryGetValue(p.Name, out var v) ? v : p.Def;
    }

    public sealed class GeoLink
    {
        public int FromNode { get; set; }
        public string FromPort { get; set; } = "";
        public int ToNode { get; set; }
        public string ToPort { get; set; } = "";
    }

    public sealed class GeoGraph
    {
        public List<GeoNode> Nodes { get; set; } = new();
        public List<GeoLink> Links { get; set; } = new();
        public int NextId { get; set; } = 1;
        // the node set this graph uses (Geometry Nodes, or the compositor's CompNodeLibrary)
        [JsonIgnore] public Func<string, GeoNodeDef> Lib { get; set; } = GeoNodeLibrary.Get;

        public GeoNode? Find(int id) => Nodes.FirstOrDefault(n => n.Id == id);
        public GeoLink? LinkInto(int node, string port) => Links.FirstOrDefault(l => l.ToNode == node && l.ToPort == port);

        public GeoNode Add(string type, float x, float y)
        {
            Lib(type);
            var n = new GeoNode { Id = NextId++, Type = type, X = x, Y = y };
            Nodes.Add(n);
            return n;
        }

        public void Remove(int id) { Nodes.RemoveAll(n => n.Id == id); Links.RemoveAll(l => l.FromNode == id || l.ToNode == id); }

        // one link per input; refuses links that would make a cycle or connect different kinds
        public bool Connect(int from, string fromPort, int to, string toPort)
        {
            if (from == to || Find(from) is not GeoNode a || Find(to) is not GeoNode b) return false;
            var op = Lib(a.Type).Outputs.FirstOrDefault(p => p.Name == fromPort);
            var ip = Lib(b.Type).Inputs.FirstOrDefault(p => p.Name == toPort);
            if (op == null || ip == null) return false;
            if ((op.Type == GeoPort.Geometry) != (ip.Type == GeoPort.Geometry)) return false;
            if (op.Type == GeoPort.Image && ip.Type != GeoPort.Image) return false;   // values / colours may feed image inputs, not the reverse
            // cycle: does `to` reach `from` downstream?
            var stack = new Stack<int>(new[] { to }); var seen = new HashSet<int>();
            while (stack.Count > 0)
            {
                int cur = stack.Pop();
                if (cur == from) return false;
                if (!seen.Add(cur)) continue;
                foreach (var l in Links.Where(l => l.FromNode == cur)) stack.Push(l.ToNode);
            }
            Links.RemoveAll(l => l.ToNode == to && l.ToPort == toPort);
            Links.Add(new GeoLink { FromNode = from, FromPort = fromPort, ToNode = to, ToPort = toPort });
            return true;
        }

        public string ToJson() => JsonSerializer.Serialize(this);
        public static GeoGraph FromJson(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return CreateDefault();
            try { return JsonSerializer.Deserialize<GeoGraph>(json) ?? CreateDefault(); } catch { return CreateDefault(); }
        }

        // Group Input -> Group Output, like a new Geometry Nodes modifier in Blender
        public static GeoGraph CreateDefault()
        {
            var g = new GeoGraph();
            var i = g.Add("input", 40, 120);
            var o = g.Add("output", 520, 120);
            g.Connect(i.Id, "Geometry", o.Id, "Geometry");
            return g;
        }
    }

    public static class GeoNodeLibrary
    {
        static GeoPortDef G(string n) => new(n, GeoPort.Geometry);
        static GeoPortDef F(string n, float d, float min = float.NegativeInfinity, float max = float.PositiveInfinity) => new(n, GeoPort.Float, new[] { d }, null, min, max);
        static GeoPortDef I(string n, float d, float min, float max) => new(n, GeoPort.Float, new[] { d }, null, min, max);
        static GeoPortDef V(string n, float x, float y, float z) => new(n, GeoPort.Vector, new[] { x, y, z });
        static GeoPortDef E(string n, params string[] opts) => new(n, GeoPort.Float, new float[] { 0 }, opts);
        static GeoPortDef B(string n, bool d) => new(n, GeoPort.Float, new[] { d ? 1f : 0f }, new[] { "Off", "On" });

        public static readonly GeoNodeDef[] All =
        {
            new() { Type = "input", Title = "Group Input", Category = "Input", Outputs = new[] { G("Geometry") } },
            new() { Type = "output", Title = "Group Output", Category = "Output", Inputs = new[] { G("Geometry") } },
            // values
            new() { Type = "value", Title = "Value", Category = "Input", Inputs = new[] { F("Value", 1) }, Outputs = new[] { F("Value", 0) } },
            new() { Type = "vector", Title = "Vector", Category = "Input", Inputs = new[] { V("Vector", 0, 0, 0) }, Outputs = new[] { V("Vector", 0, 0, 0) } },
            new() { Type = "random", Title = "Random Value", Category = "Utilities", Inputs = new[] { F("Min", 0), F("Max", 1), I("Seed", 0, 0, 10000) }, Outputs = new[] { F("Value", 0) } },
            new() { Type = "math", Title = "Math", Category = "Utilities",
                Inputs = new[] { E("Operation", "Add", "Subtract", "Multiply", "Divide", "Power", "Minimum", "Maximum", "Sine", "Cosine", "Absolute"), F("A", 0.5f), F("B", 0.5f) },
                Outputs = new[] { F("Value", 0) } },
            new() { Type = "vmath", Title = "Vector Math", Category = "Utilities",
                Inputs = new[] { E("Operation", "Add", "Subtract", "Multiply", "Scale", "Normalize", "Cross Product"), V("A", 0, 0, 0), V("B", 0, 0, 0), F("Scale", 1) },
                Outputs = new[] { V("Vector", 0, 0, 0) } },
            new() { Type = "combine", Title = "Combine XYZ", Category = "Utilities", Inputs = new[] { F("X", 0), F("Y", 0), F("Z", 0) }, Outputs = new[] { V("Vector", 0, 0, 0) } },
            // mesh primitives
            new() { Type = "cube", Title = "Cube", Category = "Mesh Primitives", Inputs = new[] { V("Size", 2, 2, 2) }, Outputs = new[] { G("Mesh") } },
            new() { Type = "sphere", Title = "UV Sphere", Category = "Mesh Primitives", Inputs = new[] { I("Segments", 24, 3, 256), I("Rings", 12, 2, 128), F("Radius", 1, 0) }, Outputs = new[] { G("Mesh") } },
            new() { Type = "cylinder", Title = "Cylinder", Category = "Mesh Primitives", Inputs = new[] { I("Vertices", 24, 3, 256), F("Radius", 1, 0), F("Depth", 2, 0) }, Outputs = new[] { G("Mesh") } },
            new() { Type = "cone", Title = "Cone", Category = "Mesh Primitives", Inputs = new[] { I("Vertices", 24, 3, 256), F("Radius Bottom", 1, 0), F("Radius Top", 0, 0), F("Depth", 2, 0) }, Outputs = new[] { G("Mesh") } },
            new() { Type = "grid", Title = "Grid", Category = "Mesh Primitives", Inputs = new[] { F("Size X", 2, 0), F("Size Y", 2, 0), I("Vertices X", 10, 2, 1000), I("Vertices Y", 10, 2, 1000) }, Outputs = new[] { G("Mesh") } },
            new() { Type = "line", Title = "Mesh Line", Category = "Mesh Primitives", Inputs = new[] { I("Count", 10, 1, 10000), V("Offset", 0, 0, 1) }, Outputs = new[] { G("Mesh") } },
            // geometry
            new() { Type = "transform", Title = "Transform Geometry", Category = "Geometry",
                Inputs = new[] { G("Geometry"), V("Translation", 0, 0, 0), V("Rotation", 0, 0, 0), V("Scale", 1, 1, 1) }, Outputs = new[] { G("Geometry") } },
            new() { Type = "join", Title = "Join Geometry", Category = "Geometry", Inputs = new[] { G("Geometry"), G("Geometry 2"), G("Geometry 3"), G("Geometry 4") }, Outputs = new[] { G("Geometry") } },
            new() { Type = "setpos", Title = "Set Position", Category = "Geometry",
                Inputs = new[] { G("Geometry"), V("Offset", 0, 0, 0), F("Noise Strength", 0), F("Noise Scale", 2, 0.01f), I("Seed", 0, 0, 10000) }, Outputs = new[] { G("Geometry") } },
            new() { Type = "bbox", Title = "Bounding Box", Category = "Geometry", Inputs = new[] { G("Geometry") }, Outputs = new[] { G("Bounding Box") } },
            new() { Type = "delete", Title = "Delete Geometry", Category = "Geometry",
                Inputs = new[] { G("Geometry"), E("Axis", "X", "Y", "Z"), E("Keep", "Below", "Above"), F("Threshold", 0) }, Outputs = new[] { G("Geometry") } },
            // mesh
            new() { Type = "subdivide", Title = "Subdivide Mesh", Category = "Mesh", Inputs = new[] { G("Mesh"), I("Level", 1, 0, 5) }, Outputs = new[] { G("Mesh") } },
            new() { Type = "subsurf", Title = "Subdivision Surface", Category = "Mesh", Inputs = new[] { G("Mesh"), I("Level", 1, 0, 5) }, Outputs = new[] { G("Mesh") } },
            new() { Type = "extrude", Title = "Extrude Mesh", Category = "Mesh", Inputs = new[] { G("Mesh"), F("Offset Scale", 0.3f), B("Individual", true) }, Outputs = new[] { G("Mesh") } },
            new() { Type = "scale_el", Title = "Scale Elements", Category = "Mesh", Inputs = new[] { G("Geometry"), F("Scale", 0.8f, 0) }, Outputs = new[] { G("Geometry") } },
            new() { Type = "flip", Title = "Flip Faces", Category = "Mesh", Inputs = new[] { G("Mesh") }, Outputs = new[] { G("Mesh") } },
            new() { Type = "triangulate", Title = "Triangulate", Category = "Mesh", Inputs = new[] { G("Mesh") }, Outputs = new[] { G("Mesh") } },
            new() { Type = "merge", Title = "Merge by Distance", Category = "Mesh", Inputs = new[] { G("Geometry"), F("Distance", 0.001f, 0) }, Outputs = new[] { G("Geometry") } },
            // points / instances
            new() { Type = "distribute", Title = "Distribute Points on Faces", Category = "Point",
                Inputs = new[] { G("Mesh"), F("Density", 10, 0), I("Seed", 0, 0, 10000) }, Outputs = new[] { G("Points") } },
            new() { Type = "mesh2points", Title = "Mesh to Points", Category = "Point", Inputs = new[] { G("Mesh"), E("Mode", "Vertices", "Faces") }, Outputs = new[] { G("Points") } },
            new() { Type = "instance", Title = "Instance on Points", Category = "Instances",
                Inputs = new[] { G("Points"), G("Instance"), V("Scale", 1, 1, 1), F("Random Scale", 0, 0, 1), F("Random Rotation", 0, 0, 360), B("Align to Normal", false), I("Seed", 0, 0, 10000) },
                Outputs = new[] { G("Instances") } },
            new() { Type = "realize", Title = "Realize Instances", Category = "Instances", Inputs = new[] { G("Geometry") }, Outputs = new[] { G("Geometry") } },
        };

        public static GeoNodeDef Get(string type) => All.FirstOrDefault(d => d.Type == type) ?? throw new ArgumentException($"unknown geometry node '{type}'");
    }

    // ── evaluation ──
    public sealed class Geo
    {
        public PMesh Mesh = new();
        public List<(Vector3 p, Vector3 n)> Points = new();
        public Geo Clone() => new() { Mesh = Mesh.Clone(), Points = Points.ToList() };
        public static Geo Of(PMesh m) => new() { Mesh = m };
    }

    public static class GeometryNodes
    {
        public static PMesh Evaluate(PMesh input, string? graphJson, out string? error)
        {
            error = null;
            var g = GeoGraph.FromJson(graphJson);
            var output = g.Nodes.FirstOrDefault(n => n.Type == "output");
            if (output == null) { error = "no Group Output node"; return input; }
            var ev = new Evaluator(g, input);
            var geo = ev.Geometry(output, "Geometry");
            if (geo.Mesh.F.Count == 0 && geo.Points.Count > 0)
                geo.Mesh = PointsAsMesh(geo.Points);   // points alone would vanish: show them as small tetrahedra
            error = ev.Error;
            return geo.Mesh;
        }

        static PMesh PointsAsMesh(List<(Vector3 p, Vector3 n)> pts)
        {
            var m = new PMesh();
            const float s = 0.03f;
            foreach (var (p, _) in pts)
            {
                int b = m.V.Count;
                m.V.Add(p + new Vector3(s, s, s)); m.V.Add(p + new Vector3(-s, -s, s)); m.V.Add(p + new Vector3(-s, s, -s)); m.V.Add(p + new Vector3(s, -s, -s));
                m.AddFace(new[] { b, b + 1, b + 2 }, null); m.AddFace(new[] { b, b + 3, b + 1 }, null);
                m.AddFace(new[] { b, b + 2, b + 3 }, null); m.AddFace(new[] { b + 1, b + 3, b + 2 }, null);
            }
            return m;
        }

        sealed class Evaluator
        {
            readonly GeoGraph _g;
            readonly PMesh _input;
            readonly Dictionary<(int, string), object> _memo = new();
            readonly HashSet<int> _busy = new();
            public string? Error;

            public Evaluator(GeoGraph g, PMesh input) { _g = g; _input = input; }

            // an input's value: the linked output, or the node's own constant
            object In(GeoNode n, string port)
            {
                var def = GeoNodeLibrary.Get(n.Type).Inputs.First(p => p.Name == port);
                var link = _g.LinkInto(n.Id, port);
                if (link != null && _g.Find(link.FromNode) is GeoNode src)
                {
                    var v = Out(src, link.FromPort);
                    if (def.Type == GeoPort.Geometry) return v as Geo ?? new Geo();
                    var f = v as float[] ?? def.Def;
                    if (def.Type == GeoPort.Vector && f.Length == 1) return new[] { f[0], f[0], f[0] };   // float -> vector
                    if (def.Type == GeoPort.Float && f.Length == 3) return new[] { f[0] };                // vector -> x
                    return f;
                }
                return def.Type == GeoPort.Geometry ? new Geo() : n.ValueOf(def);
            }

            public Geo Geometry(GeoNode n, string port) => In(n, port) as Geo ?? new Geo();
            float Fv(GeoNode n, string p) => ((float[])In(n, p))[0];
            int Iv(GeoNode n, string p) => (int)MathF.Round(Fv(n, p));
            Vector3 Vv(GeoNode n, string p) { var v = (float[])In(n, p); return new Vector3(v[0], v[1], v[2]); }
            Geo Gin(GeoNode n, string p) => ((Geo)In(n, p)).Clone();

            object Out(GeoNode n, string port)
            {
                if (_memo.TryGetValue((n.Id, port), out var cached)) return cached;
                if (!_busy.Add(n.Id)) { Error = "the node tree has a loop"; return new Geo(); }
                object r;
                try { r = Compute(n, port); }
                catch (Exception ex) { Error = $"{GeoNodeLibrary.Get(n.Type).Title}: {ex.Message}"; r = new Geo(); }
                _busy.Remove(n.Id);
                _memo[(n.Id, port)] = r;
                return r;
            }

            object Compute(GeoNode n, string port)
            {
                switch (n.Type)
                {
                    case "input": return Geo.Of(_input.Clone());
                    case "value": return new[] { Fv(n, "Value") };
                    case "vector": { var v = Vv(n, "Vector"); return new[] { v.X, v.Y, v.Z }; }
                    case "combine": return new[] { Fv(n, "X"), Fv(n, "Y"), Fv(n, "Z") };
                    case "random":
                    {
                        float t = Hash(Iv(n, "Seed"), n.Id, 7);
                        return new[] { Fv(n, "Min") + (Fv(n, "Max") - Fv(n, "Min")) * t };
                    }
                    case "math":
                    {
                        float a = Fv(n, "A"), b = Fv(n, "B");
                        float v = Iv(n, "Operation") switch
                        {
                            0 => a + b, 1 => a - b, 2 => a * b, 3 => b == 0 ? 0 : a / b, 4 => MathF.Pow(a, b), 5 => MathF.Min(a, b), 6 => MathF.Max(a, b),
                            7 => MathF.Sin(a), 8 => MathF.Cos(a), _ => MathF.Abs(a),
                        };
                        return new[] { v };
                    }
                    case "vmath":
                    {
                        var a = Vv(n, "A"); var b = Vv(n, "B"); float s = Fv(n, "Scale");
                        var v = Iv(n, "Operation") switch
                        {
                            0 => a + b, 1 => a - b, 2 => a * b, 3 => a * s, 4 => a.LengthSquared() > 0 ? Vector3.Normalize(a) : a, _ => Vector3.Cross(a, b),
                        };
                        return new[] { v.X, v.Y, v.Z };
                    }
                    case "cube": { var s = Vv(n, "Size") * 0.5f; return Geo.Of(Scale(PMesh.From(Primitives.MakePoly("cube")), s)); }
                    case "sphere": return Geo.Of(Sphere(Iv(n, "Segments"), Iv(n, "Rings"), Fv(n, "Radius")));
                    case "cylinder": return Geo.Of(Cone(Iv(n, "Vertices"), Fv(n, "Radius"), Fv(n, "Radius"), Fv(n, "Depth")));
                    case "cone": return Geo.Of(Cone(Iv(n, "Vertices"), Fv(n, "Radius Bottom"), Fv(n, "Radius Top"), Fv(n, "Depth")));
                    case "grid": return Geo.Of(Grid(Fv(n, "Size X"), Fv(n, "Size Y"), Iv(n, "Vertices X"), Iv(n, "Vertices Y")));
                    case "line":
                    {
                        // a line of points (Blender's Mesh Line: vertices only); good as instance points
                        var g = new Geo(); var off = Vv(n, "Offset");
                        int c = Math.Clamp(Iv(n, "Count"), 1, 10000);
                        for (int i = 0; i < c; i++) g.Points.Add((off * i, Vector3.UnitY));
                        return g;
                    }
                    case "transform":
                    {
                        var g = Gin(n, "Geometry");
                        var r = Vv(n, "Rotation");
                        var m = Matrix4x4.CreateScale(Vv(n, "Scale")) * Matrix4x4.CreateFromQuaternion(PhysicsMath.FromEuler(r.X, r.Y, r.Z)) * Matrix4x4.CreateTranslation(Vv(n, "Translation"));
                        return Transform(g, m);
                    }
                    case "join":
                    {
                        var g = new Geo();
                        foreach (var p in new[] { "Geometry", "Geometry 2", "Geometry 3", "Geometry 4" }) Append(g, (Geo)In(n, p));
                        return g;
                    }
                    case "setpos":
                    {
                        var g = Gin(n, "Geometry");
                        var off = Vv(n, "Offset"); float ns = Fv(n, "Noise Strength"), sc = Fv(n, "Noise Scale"); int seed = Iv(n, "Seed");
                        Vector3 Move(Vector3 p) => ns == 0 ? p + off
                            : p + off + new Vector3(Noise(p * sc, seed) - 0.5f, Noise(p * sc + new Vector3(31, 17, 5), seed) - 0.5f, Noise(p * sc + new Vector3(7, 43, 23), seed) - 0.5f) * (2 * ns);
                        for (int i = 0; i < g.Mesh.V.Count; i++) g.Mesh.V[i] = Move(g.Mesh.V[i]);
                        for (int i = 0; i < g.Points.Count; i++) g.Points[i] = (Move(g.Points[i].p), g.Points[i].n);
                        return g;
                    }
                    case "bbox":
                    {
                        var g = (Geo)In(n, "Geometry");
                        var all = g.Mesh.V.Concat(g.Points.Select(p => p.p)).ToList();
                        if (all.Count == 0) return new Geo();
                        var lo = all.Aggregate(Vector3.Min); var hi = all.Aggregate(Vector3.Max);
                        var box = PMesh.From(Primitives.MakePoly("cube"));
                        for (int i = 0; i < box.V.Count; i++) box.V[i] = lo + (box.V[i] + Vector3.One) * 0.5f * (hi - lo);
                        return Geo.Of(box);
                    }
                    case "delete":
                    {
                        var g = Gin(n, "Geometry");
                        int axis = Iv(n, "Axis"); bool above = Iv(n, "Keep") == 1; float th = Fv(n, "Threshold");
                        bool Keep(Vector3 p) { float c = axis == 0 ? p.X : axis == 1 ? p.Y : p.Z; return above ? c >= th : c <= th; }
                        var m = new PMesh { V = g.Mesh.V };
                        for (int f = 0; f < g.Mesh.F.Count; f++) if (g.Mesh.F[f].All(i => Keep(g.Mesh.V[i]))) m.AddFace(g.Mesh.F[f], g.Mesh.UV[f]);
                        g.Mesh = Compact(m);
                        g.Points = g.Points.Where(p => Keep(p.p)).ToList();
                        return g;
                    }
                    case "subdivide": { var g = Gin(n, "Mesh"); g.Mesh = ModifierStack.Subsurf(g.Mesh, Math.Clamp(Iv(n, "Level"), 0, 5), simple: true); return g; }
                    case "subsurf": { var g = Gin(n, "Mesh"); g.Mesh = ModifierStack.Subsurf(g.Mesh, Math.Clamp(Iv(n, "Level"), 0, 5), simple: false); return g; }
                    case "extrude": { var g = Gin(n, "Mesh"); g.Mesh = Extrude(g.Mesh, Fv(n, "Offset Scale"), Iv(n, "Individual") == 1); return g; }
                    case "scale_el":
                    {
                        var g = Gin(n, "Geometry"); float s = Fv(n, "Scale");
                        var m = new PMesh();
                        for (int f = 0; f < g.Mesh.F.Count; f++)
                        {
                            var face = g.Mesh.F[f];
                            var c = face.Aggregate(Vector3.Zero, (a, i) => a + g.Mesh.V[i]) / face.Length;
                            int b = m.V.Count;
                            foreach (int i in face) m.V.Add(c + (g.Mesh.V[i] - c) * s);
                            m.AddFace(Enumerable.Range(b, face.Length).ToArray(), g.Mesh.UV[f]);
                        }
                        g.Mesh = m;
                        return g;
                    }
                    case "flip":
                    {
                        var g = Gin(n, "Mesh");
                        for (int f = 0; f < g.Mesh.F.Count; f++)
                        {
                            g.Mesh.F[f] = g.Mesh.F[f].Reverse().ToArray();
                            if (g.Mesh.UV[f] is float[] uv) { var r = new float[uv.Length]; int k = uv.Length / 2; for (int i = 0; i < k; i++) { r[i * 2] = uv[(k - 1 - i) * 2]; r[i * 2 + 1] = uv[(k - 1 - i) * 2 + 1]; } g.Mesh.UV[f] = r; }
                        }
                        return g;
                    }
                    case "triangulate": { var g = Gin(n, "Mesh"); g.Mesh = PMesh.FromTriangles(g.Mesh.ToTriangles()); return g; }
                    case "merge": { var g = Gin(n, "Geometry"); ModifierStack.Weld(g.Mesh, Fv(n, "Distance")); return g; }
                    case "distribute": return Distribute((Geo)In(n, "Mesh"), Fv(n, "Density"), Iv(n, "Seed"));
                    case "mesh2points":
                    {
                        var src = (Geo)In(n, "Mesh"); var g = new Geo();
                        var m = src.Mesh;
                        if (Iv(n, "Mode") == 0)
                        {
                            var nrm = VertexNormals(m);
                            for (int i = 0; i < m.V.Count; i++) g.Points.Add((m.V[i], nrm[i]));
                        }
                        else
                            foreach (var f in m.F)
                            {
                                var c = f.Aggregate(Vector3.Zero, (a, i) => a + m.V[i]) / f.Length;
                                g.Points.Add((c, FaceNormal(m, f)));
                            }
                        return g;
                    }
                    case "instance":
                    {
                        var pts = (Geo)In(n, "Points"); var inst = (Geo)In(n, "Instance");
                        var sc = Vv(n, "Scale"); float rs = Fv(n, "Random Scale"), rr = Fv(n, "Random Rotation"); bool align = Iv(n, "Align to Normal") == 1; int seed = Iv(n, "Seed");
                        var outG = new Geo();
                        var points = pts.Points.Count > 0 ? pts.Points : pts.Mesh.V.Select(v => (v, Vector3.UnitY)).ToList();
                        if (inst.Mesh.F.Count == 0 && inst.Points.Count == 0) return outG;
                        if ((long)points.Count * inst.Mesh.V.Count > 3_000_000) throw new InvalidOperationException("too many instances (over 3 million vertices)");
                        for (int i = 0; i < points.Count; i++)
                        {
                            var (p, nr) = points[i];
                            float s = 1 + (Hash(seed, i, 1) * 2 - 1) * rs;
                            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, (Hash(seed, i, 2) * 2 - 1) * rr * MathF.PI / 180f);
                            if (align && nr.LengthSquared() > 1e-8f)
                            {
                                var nn = Vector3.Normalize(nr);
                                var axis = Vector3.Cross(Vector3.UnitY, nn);
                                float ang = MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.UnitY, nn), -1, 1));
                                var align2 = axis.LengthSquared() > 1e-8f ? Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), ang) : (nn.Y < 0 ? Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI) : Quaternion.Identity);
                                q = align2 * q;
                            }
                            var m = Matrix4x4.CreateScale(sc * s) * Matrix4x4.CreateFromQuaternion(q) * Matrix4x4.CreateTranslation(p);
                            Append(outG, Transform(inst.Clone(), m));
                        }
                        return outG;
                    }
                    case "realize": return Gin(n, "Geometry");
                    case "output": return Gin(n, "Geometry");
                }
                return new Geo();
            }
        }

        // ── helpers ──
        static float Hash(int seed, int i, int k)
        {
            uint h = (uint)(seed * 747796405) ^ (uint)(i * 2891336453) ^ (uint)(k * 1181783497) ^ 0x9E3779B9u;
            h ^= h >> 16; h *= 0x7FEB352Du; h ^= h >> 15; h *= 0x846CA68Bu; h ^= h >> 16;
            return (h >> 8) * (1f / 16777216f);
        }

        static float Noise(Vector3 p, int seed)
        {
            var i = new Vector3(MathF.Floor(p.X), MathF.Floor(p.Y), MathF.Floor(p.Z));
            var f = p - i;
            var u = f * f * (new Vector3(3) - 2 * f);
            float H(float x, float y, float z) => Hash(seed, (int)x * 73856093 ^ (int)y * 19349663 ^ (int)z * 83492791, 11);
            float L(float a, float b, float t) => a + (b - a) * t;
            return L(L(L(H(i.X, i.Y, i.Z), H(i.X + 1, i.Y, i.Z), u.X), L(H(i.X, i.Y + 1, i.Z), H(i.X + 1, i.Y + 1, i.Z), u.X), u.Y),
                     L(L(H(i.X, i.Y, i.Z + 1), H(i.X + 1, i.Y, i.Z + 1), u.X), L(H(i.X, i.Y + 1, i.Z + 1), H(i.X + 1, i.Y + 1, i.Z + 1), u.X), u.Y), u.Z);
        }

        static PMesh Scale(PMesh m, Vector3 s) { for (int i = 0; i < m.V.Count; i++) m.V[i] *= s; return m; }

        static Geo Transform(Geo g, Matrix4x4 m)
        {
            for (int i = 0; i < g.Mesh.V.Count; i++) g.Mesh.V[i] = Vector3.Transform(g.Mesh.V[i], m);
            for (int i = 0; i < g.Points.Count; i++)
            {
                var nn = Vector3.TransformNormal(g.Points[i].n, m);
                g.Points[i] = (Vector3.Transform(g.Points[i].p, m), nn.LengthSquared() > 0 ? Vector3.Normalize(nn) : nn);
            }
            // a mirroring scale flips the winding
            if (m.GetDeterminant() < 0)
                for (int f = 0; f < g.Mesh.F.Count; f++) { g.Mesh.F[f] = g.Mesh.F[f].Reverse().ToArray(); g.Mesh.UV[f] = null; }
            return g;
        }

        static void Append(Geo dst, Geo src)
        {
            int b = dst.Mesh.V.Count;
            dst.Mesh.V.AddRange(src.Mesh.V);
            for (int f = 0; f < src.Mesh.F.Count; f++) dst.Mesh.AddFace(src.Mesh.F[f].Select(i => i + b).ToArray(), src.Mesh.UV[f]);
            dst.Points.AddRange(src.Points);
        }

        static PMesh Compact(PMesh m)
        {
            var map = new Dictionary<int, int>();
            var r = new PMesh();
            for (int f = 0; f < m.F.Count; f++)
            {
                var nf = m.F[f].Select(i => { if (!map.TryGetValue(i, out int j)) { j = r.V.Count; r.V.Add(m.V[i]); map[i] = j; } return j; }).ToArray();
                r.AddFace(nf, m.UV[f]);
            }
            return r;
        }

        static Vector3 FaceNormal(PMesh m, int[] f)
        {
            var n = Vector3.Zero;
            for (int i = 0; i < f.Length; i++)
            {
                var a = m.V[f[i]]; var b = m.V[f[(i + 1) % f.Length]];
                n += new Vector3((a.Y - b.Y) * (a.Z + b.Z), (a.Z - b.Z) * (a.X + b.X), (a.X - b.X) * (a.Y + b.Y));
            }
            return n.LengthSquared() > 1e-20f ? Vector3.Normalize(n) : Vector3.UnitY;
        }

        static Vector3[] VertexNormals(PMesh m)
        {
            var n = new Vector3[m.V.Count];
            foreach (var f in m.F) { var fn = FaceNormal(m, f); foreach (int i in f) n[i] += fn; }
            for (int i = 0; i < n.Length; i++) n[i] = n[i].LengthSquared() > 0 ? Vector3.Normalize(n[i]) : Vector3.UnitY;
            return n;
        }

        static PMesh Sphere(int seg, int rings, float r)
        {
            seg = Math.Clamp(seg, 3, 256); rings = Math.Clamp(rings, 2, 128);
            var m = new PMesh();
            m.V.Add(new Vector3(0, r, 0));
            for (int j = 1; j < rings; j++)
            {
                float t = MathF.PI * j / rings;
                for (int i = 0; i < seg; i++) { float a = 2 * MathF.PI * i / seg; m.V.Add(new Vector3(MathF.Sin(t) * MathF.Cos(a), MathF.Cos(t), MathF.Sin(t) * MathF.Sin(a)) * r); }
            }
            m.V.Add(new Vector3(0, -r, 0));
            int bottom = m.V.Count - 1;
            int Idx(int j, int i) => 1 + (j - 1) * seg + (i % seg);
            for (int i = 0; i < seg; i++) m.AddFace(new[] { 0, Idx(1, i + 1), Idx(1, i) }, null);
            for (int j = 1; j < rings - 1; j++)
                for (int i = 0; i < seg; i++) m.AddFace(new[] { Idx(j, i), Idx(j, i + 1), Idx(j + 1, i + 1), Idx(j + 1, i) }, null);
            for (int i = 0; i < seg; i++) m.AddFace(new[] { bottom, Idx(rings - 1, i), Idx(rings - 1, i + 1) }, null);
            return m;
        }

        static PMesh Cone(int n, float rb, float rt, float depth)
        {
            n = Math.Clamp(n, 3, 256);
            var m = new PMesh();
            float h = depth / 2;
            for (int i = 0; i < n; i++) { float a = 2 * MathF.PI * i / n; m.V.Add(new Vector3(MathF.Cos(a) * rb, -h, MathF.Sin(a) * rb)); }
            bool tip = rt <= 1e-5f;
            if (tip) m.V.Add(new Vector3(0, h, 0));
            else for (int i = 0; i < n; i++) { float a = 2 * MathF.PI * i / n; m.V.Add(new Vector3(MathF.Cos(a) * rt, h, MathF.Sin(a) * rt)); }
            for (int i = 0; i < n; i++)
            {
                int a = i, b = (i + 1) % n;
                if (tip) m.AddFace(new[] { a, n, b }, null);
                else m.AddFace(new[] { a, n + a, n + b, b }, null);
            }
            m.AddFace(Enumerable.Range(0, n).ToArray(), null);                             // bottom cap (faces down)
            if (!tip) m.AddFace(Enumerable.Range(n, n).Reverse().ToArray(), null);          // top cap
            return m;
        }

        static PMesh Grid(float sx, float sy, int nx, int ny)
        {
            nx = Math.Clamp(nx, 2, 1000); ny = Math.Clamp(ny, 2, 1000);
            var m = new PMesh();
            for (int j = 0; j < ny; j++)
                for (int i = 0; i < nx; i++) m.V.Add(new Vector3((i / (nx - 1f) - 0.5f) * sx, 0, (j / (ny - 1f) - 0.5f) * sy));
            for (int j = 0; j + 1 < ny; j++)
                for (int i = 0; i + 1 < nx; i++)
                {
                    int a = j * nx + i;
                    float u0 = i / (nx - 1f), u1 = (i + 1) / (nx - 1f), v0 = j / (ny - 1f), v1 = (j + 1) / (ny - 1f);
                    m.AddFace(new[] { a, a + nx, a + nx + 1, a + 1 }, new[] { u0, v0, u0, v1, u1, v1, u1, v0 });
                }
            return m;
        }

        // every face moved out along its normal, joined back by side quads (Individual) or as one region
        static PMesh Extrude(PMesh m, float offset, bool individual)
        {
            var r = new PMesh { V = m.V.ToList() };
            if (individual)
            {
                for (int f = 0; f < m.F.Count; f++)
                {
                    var face = m.F[f]; var n = FaceNormal(m, face) * offset;
                    int b = r.V.Count;
                    foreach (int i in face) r.V.Add(m.V[i] + n);
                    for (int i = 0; i < face.Length; i++)
                    {
                        int a0 = face[i], a1 = face[(i + 1) % face.Length];
                        r.AddFace(new[] { a0, a1, b + (i + 1) % face.Length, b + i }, null);
                    }
                    r.AddFace(Enumerable.Range(b, face.Length).ToArray(), m.UV[f]);
                }
                return r;
            }
            var vn = VertexNormals(m);
            int bb = r.V.Count;
            for (int i = 0; i < m.V.Count; i++) r.V.Add(m.V[i] + vn[i] * offset);
            var edgeCount = new Dictionary<(int, int), int>();
            foreach (var f in m.F)
                for (int i = 0; i < f.Length; i++) { int a = f[i], b = f[(i + 1) % f.Length]; var k = a < b ? (a, b) : (b, a); edgeCount[k] = edgeCount.GetValueOrDefault(k) + 1; }
            for (int fi = 0; fi < m.F.Count; fi++)
            {
                var f = m.F[fi];
                r.AddFace(f.Select(i => i + bb).ToArray(), m.UV[fi]);
                for (int i = 0; i < f.Length; i++)
                {
                    int a = f[i], b = f[(i + 1) % f.Length];
                    if (edgeCount[a < b ? (a, b) : (b, a)] == 1) r.AddFace(new[] { a, b, b + bb, a + bb }, null);   // boundary: side wall
                }
            }
            return r;
        }

        static Geo Distribute(Geo src, float density, int seed)
        {
            var g = new Geo();
            var m = src.Mesh;
            var tris = new List<(Vector3 a, Vector3 b, Vector3 c)>();
            foreach (var f in m.F) for (int i = 1; i + 1 < f.Length; i++) tris.Add((m.V[f[0]], m.V[f[i]], m.V[f[i + 1]]));
            int k = 0;
            for (int t = 0; t < tris.Count; t++)
            {
                var (a, b, c) = tris[t];
                var cr = Vector3.Cross(b - a, c - a);
                float area = cr.Length() * 0.5f;
                if (area <= 0) continue;
                var n = cr / (area * 2);
                // expected count = area * density; the fractional part decided by a hash (stable per triangle)
                float want = area * Math.Max(density, 0);
                int count = (int)want + (Hash(seed, t, 3) < want - (int)want ? 1 : 0);
                if (g.Points.Count + count > 200000) break;
                for (int i = 0; i < count; i++, k++)
                {
                    float u = Hash(seed, k, 4), v = Hash(seed, k, 5);
                    if (u + v > 1) { u = 1 - u; v = 1 - v; }
                    g.Points.Add((a + (b - a) * u + (c - a) * v, n));
                }
            }
            return g;
        }
    }
}
