using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // ── Modifier stack (Blender-style, non-destructive) ──────────────────────────────────────────────
    // Each object keeps an ordered list of ModifierData on top of its base cage (BasePoly / primitive).
    // ModifierStack.Evaluate runs them top to bottom on a polygon mesh and returns the final polygons;
    // the editor triangulates that for the viewport. "Apply" bakes the stack up to a modifier into the
    // base cage. Parameters are plain floats keyed by name (bools are 0/1, enums an index) so projects
    // serialize them as JSON without per-type classes.

    public sealed class ModifierData
    {
        public string Type { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public bool Expanded { get; set; } = true;
        public Dictionary<string, float> P { get; set; } = new();
        public string? Graph { get; set; }   // Geometry Nodes: the node tree (Bridge/GeometryNodes.cs, JSON)

        public float Get(string key) => P.TryGetValue(key, out var v) ? v : ModifierDefs.Default(Type, key);
        public bool On(string key) => Get(key) >= 0.5f;
        public int I(string key) => (int)MathF.Round(Get(key));

        public ModifierData Clone() => new() { Type = Type, Name = Name, Enabled = Enabled, Expanded = Expanded, P = new(P), Graph = Graph };
    }

    public enum ParamKind { Float, Int, Bool, Enum }

    public sealed record ParamDef(string Key, string Label, ParamKind Kind, float Min, float Max, float Default, string[]? Options = null);

    public sealed record ModifierDef(string Type, string Title, string Category, ParamDef[] Params);

    public static class ModifierDefs
    {
        static ParamDef F(string k, string l, float min, float max, float d) => new(k, l, ParamKind.Float, min, max, d);
        static ParamDef N(string k, string l, int min, int max, int d) => new(k, l, ParamKind.Int, min, max, d);
        static ParamDef B(string k, string l, bool d) => new(k, l, ParamKind.Bool, 0, 1, d ? 1 : 0);
        static ParamDef E(string k, string l, int d, params string[] o) => new(k, l, ParamKind.Enum, 0, o.Length - 1, d, o);

        public static readonly ModifierDef[] All =
        {
            new("array", "Array", "Generate", new[]
            {
                N("count", "Count", 1, 64, 2),
                F("relX", "Relative Offset X", -5, 5, 1), F("relY", "Relative Offset Y", -5, 5, 0), F("relZ", "Relative Offset Z", -5, 5, 0),
                F("conX", "Constant Offset X", -10, 10, 0), F("conY", "Constant Offset Y", -10, 10, 0), F("conZ", "Constant Offset Z", -10, 10, 0),
                B("merge", "Merge", false), F("mergeDist", "Merge Distance", 0, 0.5f, 0.01f),
            }),
            new("bevel", "Bevel", "Generate", new[] { F("width", "Width", 0.001f, 1, 0.1f) }),
            new("boolean", "Boolean", "Generate", new[]
            {
                E("op", "Operation", 1, "Union", "Difference", "Intersect"),
                E("shape", "Cutter", 0, "Sphere", "Cube", "Cylinder"),
                F("size", "Cutter Size", 0.05f, 5, 0.8f),
                F("x", "Cutter X", -5, 5, 1), F("y", "Cutter Y", -5, 5, 1), F("z", "Cutter Z", -5, 5, 1),
            }),
            new("mirror", "Mirror", "Generate", new[]
            {
                B("x", "Axis X", true), B("y", "Axis Y", false), B("z", "Axis Z", false),
                B("clip", "Clipping / Merge", true), F("mergeDist", "Merge Distance", 0, 0.5f, 0.001f),
            }),
            new("remesh", "Remesh", "Generate", new[] { F("edge", "Edge Length", 0.02f, 1, 0.15f) }),
            new("solidify", "Solidify", "Generate", new[]
            {
                F("thickness", "Thickness", -2, 2, 0.1f), F("offset", "Offset", -1, 1, -1), B("rim", "Fill Rim", true),
            }),
            new("subsurf", "Subdivision Surface", "Generate", new[]
            {
                N("levels", "Levels", 0, 5, 1), B("simple", "Simple", false),
            }),
            new("triangulate", "Triangulate", "Generate", Array.Empty<ParamDef>()),
            new("nodes", "Geometry Nodes", "Generate", Array.Empty<ParamDef>()),
            new("weld", "Weld", "Generate", new[] { F("dist", "Distance", 0, 0.5f, 0.001f) }),
            new("decimate", "Decimate", "Generate", new[] { F("ratio", "Ratio", 0.01f, 1, 0.5f) }),
            new("displace", "Displace", "Deform", new[]
            {
                F("strength", "Strength", -2, 2, 0.2f), F("scale", "Noise Scale", 0.05f, 20, 2),
                E("dir", "Direction", 0, "Normal", "X", "Y", "Z"), N("seed", "Seed", 0, 999, 0),
            }),
            new("smooth", "Smooth", "Deform", new[]
            {
                F("factor", "Factor", 0, 1, 0.5f), N("iterations", "Repeat", 0, 50, 5), B("keepVolume", "Preserve Volume", true),
            }),
        };

        public static ModifierDef? Find(string type) => All.FirstOrDefault(d => d.Type == type);

        public static float Default(string type, string key) =>
            Find(type)?.Params.FirstOrDefault(p => p.Key == key)?.Default ?? 0;

        public static ModifierData Create(string type, IEnumerable<string> takenNames)
        {
            var def = Find(type) ?? throw new ArgumentException("unknown modifier " + type);
            var m = new ModifierData { Type = type, Name = SceneObject.UniqueName(def.Title, takenNames) };
            foreach (var p in def.Params) m.P[p.Key] = p.Default;
            return m;
        }
    }

    // Working polygon mesh for the modifiers: positions + n-gon faces (CCW seen from outside).
    public sealed class PMesh
    {
        public List<Vector3> V = new();
        public List<int[]> F = new();
        public List<float[]?> UV = new();   // per face: 2 floats per corner, or null (box-projected on output)

        public void AddFace(int[] f, float[]? uv) { F.Add(f); UV.Add(uv); }

        public static PMesh From(PolyData p)
        {
            var m = new PMesh();
            for (int i = 0; i < p.VertCount; i++) m.V.Add(new Vector3(p.Verts[i * 3], p.Verts[i * 3 + 1], p.Verts[i * 3 + 2]));
            int k = 0;
            bool uv = p.UVs != null && p.UVs.Length == p.Indices.Length * 2;
            foreach (int n in p.FaceSizes)
            {
                // loose edges don't survive modifiers
                if (n >= 3) m.AddFace(p.Indices.Skip(k).Take(n).ToArray(), uv ? p.UVs!.Skip(k * 2).Take(n * 2).ToArray() : null);
                k += n;
            }
            return m;
        }

        public static PMesh FromTriangles(EditableMesh e)
        {
            var m = new PMesh();
            for (int i = 0; i < e.VertCount; i++) m.V.Add(new Vector3(e.Verts[i * 3], e.Verts[i * 3 + 1], e.Verts[i * 3 + 2]));
            bool uv = e.CornerUV != null && e.CornerUV.Length == e.Faces.Length * 2;
            for (int t = 0; t < e.FaceCount; t++)
                m.AddFace(new[] { e.Faces[t * 3], e.Faces[t * 3 + 1], e.Faces[t * 3 + 2] }, uv ? e.CornerUV!.Skip(t * 6).Take(6).ToArray() : null);
            return m;
        }

        public PolyData ToPoly()
        {
            var p = new PolyData
            {
                Verts = V.SelectMany(v => new[] { v.X, v.Y, v.Z }).ToArray(),
                FaceSizes = F.Select(f => f.Length).ToArray(),
                Indices = F.SelectMany(f => f).ToArray(),
            };
            if (UV.Count == F.Count && UV.Any(u => u != null))
            {
                var uv = new float[p.Indices.Length * 2];
                int k = 0;
                for (int fi = 0; fi < F.Count; fi++)
                {
                    int n = F[fi].Length;
                    if (UV[fi] is float[] u && u.Length == n * 2) Array.Copy(u, 0, uv, k * 2, n * 2);
                    else UVTools.BoxProjectFace(p, k, n, uv);
                    k += n;
                }
                p.UVs = uv;
            }
            return p;
        }

        public EditableMesh ToTriangles() => ToPoly().ToMesh();

        public PMesh Clone() => new()
        {
            V = new List<Vector3>(V), F = F.Select(f => (int[])f.Clone()).ToList(), UV = UV.Select(u => (float[]?)u?.Clone()).ToList(),
        };

        public Vector3 FaceNormal(int[] f)   // Newell, unit
        {
            Vector3 n = Vector3.Zero;
            for (int i = 0; i < f.Length; i++)
            {
                Vector3 a = V[f[i]], b = V[f[(i + 1) % f.Length]];
                n += new Vector3((a.Y - b.Y) * (a.Z + b.Z), (a.Z - b.Z) * (a.X + b.X), (a.X - b.X) * (a.Y + b.Y));
            }
            float l = n.Length();
            return l > 1e-12f ? n / l : Vector3.Zero;
        }

        // area-weighted vertex normals
        public Vector3[] VertexNormals()
        {
            var n = new Vector3[V.Count];
            foreach (var f in F)
            {
                Vector3 fn = Vector3.Zero;
                for (int i = 0; i < f.Length; i++) fn += Vector3.Cross(V[f[i]], V[f[(i + 1) % f.Length]]);
                foreach (int i in f) n[i] += fn;
            }
            for (int i = 0; i < n.Length; i++) { float l = n[i].Length(); n[i] = l > 1e-12f ? n[i] / l : Vector3.UnitY; }
            return n;
        }

        public (Vector3 min, Vector3 max) Bounds()
        {
            if (V.Count == 0) return (Vector3.Zero, Vector3.Zero);
            Vector3 lo = V[0], hi = V[0];
            foreach (var v in V) { lo = Vector3.Min(lo, v); hi = Vector3.Max(hi, v); }
            return (lo, hi);
        }

        // edge (min,max) -> number of faces using it
        public Dictionary<(int, int), int> EdgeUse()
        {
            var d = new Dictionary<(int, int), int>();
            foreach (var f in F)
                for (int i = 0; i < f.Length; i++)
                {
                    int a = f[i], b = f[(i + 1) % f.Length];
                    var k = a < b ? (a, b) : (b, a);
                    d[k] = d.GetValueOrDefault(k) + 1;
                }
            return d;
        }

        // Drops repeated consecutive indices, faces with < 3 distinct vertices, and unused vertices.
        public void Clean()
        {
            var faces = new List<int[]>();
            var uvs = new List<float[]?>();
            for (int fi = 0; fi < F.Count; fi++)
            {
                var f = F[fi];
                float[]? fu = fi < UV.Count && UV[fi]?.Length == f.Length * 2 ? UV[fi] : null;
                var g = new List<int>(f.Length);
                var gu = new List<float>(f.Length * 2);
                for (int k = 0; k < f.Length; k++)
                {
                    if (g.Count > 0 && g[^1] == f[k]) continue;
                    g.Add(f[k]);
                    if (fu != null) { gu.Add(fu[k * 2]); gu.Add(fu[k * 2 + 1]); }
                }
                while (g.Count > 1 && g[0] == g[^1]) { g.RemoveAt(g.Count - 1); if (fu != null) gu.RemoveRange(gu.Count - 2, 2); }
                if (g.Distinct().Count() < 3) continue;
                faces.Add(g.ToArray());
                uvs.Add(fu != null ? gu.ToArray() : null);
            }
            F = faces;
            UV = uvs;
            var map = new int[V.Count];
            Array.Fill(map, -1);
            var nv = new List<Vector3>();
            foreach (var f in F)
                for (int i = 0; i < f.Length; i++)
                {
                    if (map[f[i]] < 0) { map[f[i]] = nv.Count; nv.Add(V[f[i]]); }
                    f[i] = map[f[i]];
                }
            V = nv;
        }

        public double Volume()
        {
            double v = 0;
            foreach (var f in F)
                for (int i = 1; i + 1 < f.Length; i++)
                    v += Vector3.Dot(V[f[0]], Vector3.Cross(V[f[i]], V[f[i + 1]]));
            return v / 6.0;
        }
    }

    public sealed class ModifierResult
    {
        public PolyData Poly = new();
        public List<string> Errors = new();   // per-modifier problems (shown in the stack, the modifier is skipped)
    }

    public static class ModifierStack
    {
        public static bool IsEmpty(IEnumerable<ModifierData>? mods) => mods == null || !mods.Any(m => m.Enabled);

        // Runs the enabled modifiers (up to `upTo` exclusive, or all) on `cage`.
        public static ModifierResult Evaluate(PolyData cage, IReadOnlyList<ModifierData> mods, int upTo = int.MaxValue)
        {
            var res = new ModifierResult();
            var m = PMesh.From(cage);
            for (int i = 0; i < mods.Count && i < upTo; i++)
            {
                var md = mods[i];
                if (!md.Enabled) continue;
                try
                {
                    var next = Apply(md, m, out string? err);
                    if (err != null) res.Errors.Add($"{md.Name}: {err}");
                    if (next != null && next.F.Count > 0) m = next;
                }
                catch (Exception ex) { res.Errors.Add($"{md.Name}: {ex.Message}"); }
            }
            res.Poly = m.ToPoly();
            return res;
        }

        static PMesh? Apply(ModifierData d, PMesh m, out string? err)
        {
            err = null;
            switch (d.Type)
            {
                case "nodes": return GeometryNodes.Evaluate(m, d.Graph, out err);
                case "subsurf": return Subsurf(m, Math.Clamp(d.I("levels"), 0, 5), d.On("simple"));
                case "mirror": return Mirror(m, d.On("x"), d.On("y"), d.On("z"), d.On("clip"), d.Get("mergeDist"));
                case "array": return ArrayMod(m, d);
                case "solidify": return Solidify(m, d.Get("thickness"), d.Get("offset"), d.On("rim"));
                case "bevel": return Bevel(m, d.Get("width"), out err);
                case "weld": { var r = m.Clone(); Weld(r, d.Get("dist")); return r; }
                case "triangulate": return PMesh.FromTriangles(m.ToTriangles());
                case "smooth": return Smooth(m, d.Get("factor"), d.I("iterations"), d.On("keepVolume"));
                case "displace": return Displace(m, d.Get("strength"), d.Get("scale"), d.I("dir"), d.I("seed"));
                case "decimate": return Decimate(m, d.Get("ratio"));
                case "boolean": return BooleanMod(m, d, out err);
                case "remesh": return Remesh(m, d.Get("edge"), out err);
                default: err = "unknown modifier type"; return null;
            }
        }

        // ── Subdivision Surface (Catmull-Clark; boundaries kept sharp-creased like Blender's default) ──
        public static PMesh Subsurf(PMesh m, int levels, bool simple)
        {
            for (int l = 0; l < levels; l++)
            {
                if ((long)m.F.Sum(f => f.Length) > 4_000_000) break;   // runaway guard
                m = SubdivideOnce(m, simple);
            }
            return m;
        }

        static PMesh SubdivideOnce(PMesh m, bool simple)
        {
            int nv = m.V.Count;
            var r = new PMesh();
            // face points
            var fp = new Vector3[m.F.Count];
            for (int i = 0; i < m.F.Count; i++)
            {
                Vector3 c = Vector3.Zero;
                foreach (int v in m.F[i]) c += m.V[v];
                fp[i] = c / m.F[i].Length;
            }
            // edges -> adjacent faces
            var edgeFaces = new Dictionary<(int, int), List<int>>();
            for (int fi = 0; fi < m.F.Count; fi++)
            {
                var f = m.F[fi];
                for (int i = 0; i < f.Length; i++)
                {
                    int a = f[i], b = f[(i + 1) % f.Length];
                    var k = a < b ? (a, b) : (b, a);
                    if (!edgeFaces.TryGetValue(k, out var list)) edgeFaces[k] = list = new List<int>(2);
                    list.Add(fi);
                }
            }
            // new vertex positions
            var vFaces = new List<int>[nv];
            var vEdges = new List<(int, int)>[nv];
            for (int i = 0; i < nv; i++) { vFaces[i] = new(); vEdges[i] = new(); }
            for (int fi = 0; fi < m.F.Count; fi++) foreach (int v in m.F[fi]) vFaces[v].Add(fi);
            foreach (var k in edgeFaces.Keys) { vEdges[k.Item1].Add(k); vEdges[k.Item2].Add(k); }

            for (int i = 0; i < nv; i++)
            {
                Vector3 P = m.V[i];
                if (simple || vFaces[i].Count == 0) { r.V.Add(P); continue; }
                var boundary = vEdges[i].Where(k => edgeFaces[k].Count != 2).ToList();
                if (boundary.Count >= 2)
                {
                    // crease / boundary vertex: B-spline curve rule along the boundary
                    if (boundary.Count == 2)
                    {
                        Vector3 a = m.V[boundary[0].Item1 == i ? boundary[0].Item2 : boundary[0].Item1];
                        Vector3 b = m.V[boundary[1].Item1 == i ? boundary[1].Item2 : boundary[1].Item1];
                        r.V.Add(P * 0.75f + (a + b) * 0.125f);
                    }
                    else r.V.Add(P);  // corner of several boundaries: keep
                    continue;
                }
                int n = vFaces[i].Count;
                Vector3 F = Vector3.Zero, R = Vector3.Zero;
                foreach (int fi in vFaces[i]) F += fp[fi];
                foreach (var k in vEdges[i]) R += (m.V[k.Item1] + m.V[k.Item2]) * 0.5f;
                F /= n;
                R /= vEdges[i].Count;
                r.V.Add((F + 2 * R + (n - 3) * P) / n);
            }
            // edge points
            var ep = new Dictionary<(int, int), int>();
            foreach (var (k, faces) in edgeFaces)
            {
                Vector3 mid = (m.V[k.Item1] + m.V[k.Item2]) * 0.5f;
                Vector3 p = !simple && faces.Count == 2 ? (m.V[k.Item1] + m.V[k.Item2] + fp[faces[0]] + fp[faces[1]]) * 0.25f : mid;
                ep[k] = r.V.Count;
                r.V.Add(p);
            }
            // face points + quads (UVs: corner, edge midpoints, face centre)
            for (int fi = 0; fi < m.F.Count; fi++)
            {
                var f = m.F[fi];
                float[]? fu = fi < m.UV.Count && m.UV[fi]?.Length == f.Length * 2 ? m.UV[fi] : null;
                float cu = 0, cv = 0;
                if (fu != null) { for (int i = 0; i < f.Length; i++) { cu += fu[i * 2]; cv += fu[i * 2 + 1]; } cu /= f.Length; cv /= f.Length; }
                int c = r.V.Count;
                r.V.Add(fp[fi]);
                for (int i = 0; i < f.Length; i++)
                {
                    int ip = (i + f.Length - 1) % f.Length, inx = (i + 1) % f.Length;
                    int prev = f[ip], cur = f[i], next = f[inx];
                    int eNext = ep[cur < next ? (cur, next) : (next, cur)], ePrev = ep[prev < cur ? (prev, cur) : (cur, prev)];
                    float[]? q = fu == null ? null : new[]
                    {
                        fu[i * 2], fu[i * 2 + 1],
                        (fu[i * 2] + fu[inx * 2]) * 0.5f, (fu[i * 2 + 1] + fu[inx * 2 + 1]) * 0.5f,
                        cu, cv,
                        (fu[ip * 2] + fu[i * 2]) * 0.5f, (fu[ip * 2 + 1] + fu[i * 2 + 1]) * 0.5f,
                    };
                    r.AddFace(new[] { cur, eNext, c, ePrev }, q);
                }
            }
            return r;
        }

        // ── Mirror ──
        public static PMesh Mirror(PMesh m, bool x, bool y, bool z, bool clip, float dist)
        {
            var r = m.Clone();
            for (int axis = 0; axis < 3; axis++)
            {
                if (!(axis == 0 ? x : axis == 1 ? y : z)) continue;
                int n = r.V.Count;
                var map = new int[n];
                for (int i = 0; i < n; i++)
                {
                    Vector3 v = r.V[i];
                    float c = axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;
                    if (clip && MathF.Abs(c) <= Math.Max(dist, 1e-6f))
                    {
                        // on the mirror plane: snap to it and share the vertex with its mirror image
                        if (axis == 0) v.X = 0; else if (axis == 1) v.Y = 0; else v.Z = 0;
                        r.V[i] = v;
                        map[i] = i;
                        continue;
                    }
                    map[i] = r.V.Count;
                    r.V.Add(axis == 0 ? new Vector3(-v.X, v.Y, v.Z) : axis == 1 ? new Vector3(v.X, -v.Y, v.Z) : new Vector3(v.X, v.Y, -v.Z));
                }
                int fc = r.F.Count;
                var seen = clip ? new HashSet<string>(r.F.Select(Key)) : null;
                for (int fi = 0; fi < fc; fi++)
                {
                    var f = r.F[fi];
                    var g = new int[f.Length];
                    for (int i = 0; i < f.Length; i++) g[i] = map[f[f.Length - 1 - i]];   // reversed: mirroring flips winding
                    // faces lying in the mirror plane would be doubled back to back: skip the copies
                    if (seen != null && seen.Contains(Key(g))) continue;
                    float[]? u = fi < r.UV.Count ? r.UV[fi] : null;
                    float[]? gu = null;
                    if (u != null && u.Length == f.Length * 2)
                    {
                        gu = new float[u.Length];
                        for (int i = 0; i < f.Length; i++) { gu[i * 2] = u[(f.Length - 1 - i) * 2]; gu[i * 2 + 1] = u[(f.Length - 1 - i) * 2 + 1]; }
                    }
                    r.AddFace(g, gu);
                }
                r.Clean();
            }
            return r;

            static string Key(int[] f) => string.Join(",", f.OrderBy(i => i));
        }

        // ── Array ──
        static PMesh ArrayMod(PMesh m, ModifierData d)
        {
            int count = Math.Clamp(d.I("count"), 1, 64);
            var (lo, hi) = m.Bounds();
            Vector3 size = hi - lo;
            Vector3 step = new Vector3(d.Get("relX") * size.X, d.Get("relY") * size.Y, d.Get("relZ") * size.Z)
                         + new Vector3(d.Get("conX"), d.Get("conY"), d.Get("conZ"));
            var r = new PMesh();
            for (int c = 0; c < count; c++)
            {
                int baseIdx = r.V.Count;
                foreach (var v in m.V) r.V.Add(v + step * c);
                for (int fi = 0; fi < m.F.Count; fi++) r.AddFace(m.F[fi].Select(i => i + baseIdx).ToArray(), fi < m.UV.Count ? (float[]?)m.UV[fi]?.Clone() : null);
            }
            if (d.On("merge")) Weld(r, Math.Max(d.Get("mergeDist"), 1e-5f));
            return r;
        }

        // ── Solidify ──
        static PMesh Solidify(PMesh m, float thickness, float offset, bool rim)
        {
            var n = m.VertexNormals();
            int nv = m.V.Count;
            var r = new PMesh();
            float outer = thickness * (offset + 1) * 0.5f, inner = thickness * (offset - 1) * 0.5f;
            for (int i = 0; i < nv; i++) r.V.Add(m.V[i] + n[i] * outer);
            for (int i = 0; i < nv; i++) r.V.Add(m.V[i] + n[i] * inner);
            for (int fi = 0; fi < m.F.Count; fi++)
            {
                var f = m.F[fi];
                float[]? u = fi < m.UV.Count ? m.UV[fi] : null;
                r.AddFace((int[])f.Clone(), (float[]?)u?.Clone());
                float[]? ru = null;
                if (u != null && u.Length == f.Length * 2)
                {
                    ru = new float[u.Length];
                    for (int i = 0; i < f.Length; i++) { ru[i * 2] = u[(f.Length - 1 - i) * 2]; ru[i * 2 + 1] = u[(f.Length - 1 - i) * 2 + 1]; }
                }
                r.AddFace(f.Reverse().Select(i => i + nv).ToArray(), ru);
            }
            if (rim)
            {
                var use = m.EdgeUse();
                foreach (var f in m.F)
                    for (int i = 0; i < f.Length; i++)
                    {
                        int a = f[i], b = f[(i + 1) % f.Length];
                        if (use[a < b ? (a, b) : (b, a)] != 1) continue;
                        r.AddFace(new[] { b, a, a + nv, b + nv }, null);
                    }
            }
            return r;
        }

        // ── Bevel (viewport DLL's edit-mode bevel on every edge) ──
        [DllImport("HENGINEViewport.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int HzPoly_Op(int op, float a, float[] verts, int vcount, int[] faceSizes, int fcount, int[] indices,
                                    float[]? outV, int[]? outFaceSizes, int[]? outIdx, int[] outCounts);

        static PMesh? Bevel(PMesh m, float width, out string? err)
        {
            err = null;
            var p = m.ToPoly();
            var counts = new int[3];
            try
            {
                if (HzPoly_Op(1, width, p.Verts, p.VertCount, p.FaceSizes, p.FaceSizes.Length, p.Indices, null, null, null, counts) == 0)
                { err = "bevel failed"; return null; }
                var r = new PolyData { Verts = new float[counts[0] * 3], FaceSizes = new int[counts[1]], Indices = new int[counts[2]] };
                if (HzPoly_Op(1, width, p.Verts, p.VertCount, p.FaceSizes, p.FaceSizes.Length, p.Indices, r.Verts, r.FaceSizes, r.Indices, counts) == 0)
                { err = "bevel failed"; return null; }
                return PMesh.From(r);
            }
            catch (DllNotFoundException) { err = "needs HENGINEViewport.dll"; return null; }
            catch (EntryPointNotFoundException) { err = "HENGINEViewport.dll is too old"; return null; }
        }

        // ── Weld (merge by distance) ──
        public static void Weld(PMesh m, float dist)
        {
            if (m.V.Count == 0) return;
            float cell = Math.Max(dist, 1e-6f);
            var grid = new Dictionary<(int, int, int), List<int>>();
            var map = new int[m.V.Count];
            (int, int, int) Cell(Vector3 v) => ((int)MathF.Floor(v.X / cell), (int)MathF.Floor(v.Y / cell), (int)MathF.Floor(v.Z / cell));
            for (int i = 0; i < m.V.Count; i++)
            {
                var c = Cell(m.V[i]);
                int found = -1;
                for (int dx = -1; dx <= 1 && found < 0; dx++)
                    for (int dy = -1; dy <= 1 && found < 0; dy++)
                        for (int dz = -1; dz <= 1 && found < 0; dz++)
                            if (grid.TryGetValue((c.Item1 + dx, c.Item2 + dy, c.Item3 + dz), out var list))
                                foreach (int j in list)
                                    if (Vector3.Distance(m.V[i], m.V[j]) <= dist) { found = j; break; }
                if (found >= 0) { map[i] = found; continue; }
                map[i] = i;
                if (!grid.TryGetValue(c, out var l2)) grid[c] = l2 = new List<int>();
                l2.Add(i);
            }
            foreach (var f in m.F) for (int i = 0; i < f.Length; i++) f[i] = map[f[i]];
            m.Clean();
        }

        // ── Smooth (Laplacian; optionally keeps the enclosed volume, like the old smoothing) ──
        static PMesh Smooth(PMesh m, float factor, int iterations, bool keepVolume)
        {
            var r = m.Clone();
            var nb = new HashSet<int>[r.V.Count];
            for (int i = 0; i < nb.Length; i++) nb[i] = new HashSet<int>();
            foreach (var f in r.F)
                for (int i = 0; i < f.Length; i++) { int a = f[i], b = f[(i + 1) % f.Length]; nb[a].Add(b); nb[b].Add(a); }
            double before = r.Volume();
            for (int it = 0; it < iterations; it++)
            {
                var next = new Vector3[r.V.Count];
                for (int i = 0; i < r.V.Count; i++)
                {
                    if (nb[i].Count == 0) { next[i] = r.V[i]; continue; }
                    Vector3 c = Vector3.Zero;
                    foreach (int j in nb[i]) c += r.V[j];
                    c /= nb[i].Count;
                    next[i] = r.V[i] + (c - r.V[i]) * factor;
                }
                r.V = next.ToList();
            }
            double after = r.Volume();
            if (keepVolume && before > 1e-9 && after > before * 1e-3)
            {
                float k = (float)Math.Cbrt(before / after);
                Vector3 c = Vector3.Zero;
                foreach (var v in r.V) c += v;
                c /= Math.Max(1, r.V.Count);
                for (int i = 0; i < r.V.Count; i++) r.V[i] = c + (r.V[i] - c) * k;
            }
            return r;
        }

        // ── Displace (3D value noise) ──
        static float Hash(int x, int y, int z, int seed)
        {
            uint h = (uint)x * 374761393u + (uint)y * 668265263u + (uint)z * 2246822519u + (uint)seed * 3266489917u;
            h = (h ^ (h >> 13)) * 1274126177u;
            return ((h ^ (h >> 16)) & 0xFFFFFF) / 16777215f;
        }
        static float Noise(Vector3 p, int seed)
        {
            int xi = (int)MathF.Floor(p.X), yi = (int)MathF.Floor(p.Y), zi = (int)MathF.Floor(p.Z);
            float fx = p.X - xi, fy = p.Y - yi, fz = p.Z - zi;
            float u = fx * fx * (3 - 2 * fx), v = fy * fy * (3 - 2 * fy), w = fz * fz * (3 - 2 * fz);
            float L(float a, float b, float t) => a + (b - a) * t;
            float H(int a, int b, int c) => Hash(xi + a, yi + b, zi + c, seed);
            return L(L(L(H(0, 0, 0), H(1, 0, 0), u), L(H(0, 1, 0), H(1, 1, 0), u), v),
                     L(L(H(0, 0, 1), H(1, 0, 1), u), L(H(0, 1, 1), H(1, 1, 1), u), v), w);
        }
        static PMesh Displace(PMesh m, float strength, float scale, int dir, int seed)
        {
            var r = m.Clone();
            var n = r.VertexNormals();
            for (int i = 0; i < r.V.Count; i++)
            {
                Vector3 p = r.V[i] * scale;
                float h = 0.5f * Noise(p, seed) + 0.3f * Noise(p * 2.03f, seed + 1) + 0.2f * Noise(p * 4.01f, seed + 2);
                float d = (h - 0.5f) * 2f * strength;
                Vector3 axis = dir switch { 1 => Vector3.UnitX, 2 => Vector3.UnitY, 3 => Vector3.UnitZ, _ => n[i] };
                r.V[i] += axis * d;
            }
            return r;
        }

        // ── Decimate (vertex clustering to about ratio * vertex count) ──
        static PMesh Decimate(PMesh m, float ratio)
        {
            if (ratio >= 0.999f) return m;
            var tri = PMesh.FromTriangles(m.ToTriangles());
            int target = Math.Max(4, (int)(tri.V.Count * Math.Clamp(ratio, 0.01f, 1f)));
            var (lo, hi) = tri.Bounds();
            Vector3 size = Vector3.Max(hi - lo, new Vector3(1e-4f));
            // start from a cell size that gives ~target occupied cells on a surface, then refine
            float cell = MathF.Sqrt((size.X * size.Y + size.Y * size.Z + size.Z * size.X) * 2 / target);
            PMesh best = tri;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                var r = Cluster(tri, lo, cell);
                best = r;
                float got = r.V.Count;
                if (got <= target * 1.15f && got >= target * 0.6f) break;
                cell *= MathF.Sqrt(got / target);
            }
            return best;
        }
        static PMesh Cluster(PMesh m, Vector3 origin, float cell)
        {
            var sum = new Dictionary<(int, int, int), (Vector3 p, int n, int idx)>();
            var map = new int[m.V.Count];
            var r = new PMesh();
            for (int i = 0; i < m.V.Count; i++)
            {
                Vector3 q = (m.V[i] - origin) / cell;
                var k = ((int)MathF.Floor(q.X), (int)MathF.Floor(q.Y), (int)MathF.Floor(q.Z));
                if (!sum.TryGetValue(k, out var s)) { s = (Vector3.Zero, 0, r.V.Count); r.V.Add(Vector3.Zero); }
                s = (s.p + m.V[i], s.n + 1, s.idx);
                sum[k] = s;
                map[i] = s.idx;
            }
            foreach (var s in sum.Values) r.V[s.idx] = s.p / s.n;
            foreach (var f in m.F) r.AddFace(f.Select(i => map[i]).ToArray(), null);
            r.Clean();
            return r;
        }

        // ── Boolean (Manifold) against a built-in cutter shape ──
        static PMesh? BooleanMod(PMesh m, ModifierData d, out string? err)
        {
            err = null;
            var a = m.ToTriangles();
            if (!CubeMeshPipeline.IsCleanForNative(a)) { err = "mesh isn't a clean closed solid"; return null; }
            float s = d.Get("size");
            var c = new Vector3(d.Get("x"), d.Get("y"), d.Get("z"));
            EditableMesh cutter = d.I("shape") switch
            {
                1 => Transform(Primitives.Make("cube"), s, c),
                2 => Transform(Primitives.Make("cylinder"), s, c),
                _ => EditableMesh.MakeIcosphere(s, c.X, c.Y, c.Z),
            };
            var op = d.I("op") switch { 0 => BooleanOp.Union, 2 => BooleanOp.Intersection, _ => BooleanOp.Difference };
            var vm = new BooleanViewModel { MeshA = a, MeshB = cutter, Operation = op };
            var result = vm.Apply();
            if (result == null || vm.LastStatus != 0) { err = $"boolean failed (status {vm.LastStatus})"; return null; }
            if (result.FaceCount == 0) return new PMesh();   // e.g. intersect with nothing: empty is the right answer
            return PMesh.FromTriangles(result);
        }
        static EditableMesh Transform(EditableMesh e, float s, Vector3 c)
        {
            var v = (float[])e.Verts.Clone();
            for (int i = 0; i < e.VertCount; i++) { v[i * 3] = v[i * 3] * s + c.X; v[i * 3 + 1] = v[i * 3 + 1] * s + c.Y; v[i * 3 + 2] = v[i * 3 + 2] * s + c.Z; }
            return new EditableMesh(v, e.Faces);
        }

        // ── Remesh (libigl isotropic) ──
        static PMesh? Remesh(PMesh m, float edge, out string? err)
        {
            err = null;
            var a = m.ToTriangles();
            if (!CubeMeshPipeline.IsCleanForNative(a)) { err = "mesh isn't a clean closed solid"; return null; }
            var r = new RemeshViewModel { Target = a, EdgeLength = edge }.Apply();
            if (r == null) { err = "remesh failed"; return null; }
            return PMesh.FromTriangles(r);
        }

        // Old projects: the fixed subdivide / smooth / boolean / remesh settings become a stack.
        public static List<ModifierData> FromLegacy(EditorProject.GeometrySettings g)
        {
            var list = new List<ModifierData>();
            var names = new List<string>();
            ModifierData Add(string t) { var m = ModifierDefs.Create(t, names); names.Add(m.Name); list.Add(m); return m; }
            if (g.Subdivision > 0) { var m = Add("subsurf"); m.P["levels"] = g.Subdivision; m.P["simple"] = 1; }
            if (g.SmoothPasses > 0) { var m = Add("smooth"); m.P["iterations"] = g.SmoothPasses; m.P["factor"] = 1; }
            if (g.BooleanOp != nameof(BooleanOp.None) && Enum.TryParse<BooleanOp>(g.BooleanOp, out var op))
            {
                var m = Add("boolean");
                m.P["op"] = op switch { BooleanOp.Union => 0, BooleanOp.Intersection => 2, _ => 1 };
                m.P["size"] = g.CutterRadius;
                m.P["x"] = g.CutterCenter[0]; m.P["y"] = g.CutterCenter[1]; m.P["z"] = g.CutterCenter[2];
            }
            if (g.Remesh) { var m = Add("remesh"); m.P["edge"] = g.RemeshEdge; }
            return list;
        }
    }
}
