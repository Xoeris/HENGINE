using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // UV mapping for polygon meshes (PolyData.UVs: 2 floats per face corner, parallel to Indices). Corner UVs
    // mean seams are simply corners of the same vertex with different UVs, as in Blender.
    //
    // Unwraps (whole mesh): Smart UV Project (angle-based charts, packed), Cube / Cylinder / Sphere / Planar
    // projection, Reset (every face fills the unit square). Islands + packing are shared by the UV editor.
    public static class UVTools
    {
        // ── helpers ──
        static Vector3 V(PolyData p, int i) => new(p.Verts[i * 3], p.Verts[i * 3 + 1], p.Verts[i * 3 + 2]);

        public static IEnumerable<(int face, int start, int n)> Faces(PolyData p)
        {
            int k = 0, f = 0;
            foreach (int n in p.FaceSizes) { yield return (f++, k, n); k += n; }
        }

        static Vector3 Normal(PolyData p, int start, int n)
        {
            Vector3 s = Vector3.Zero;
            for (int i = 0; i < n; i++)
            {
                Vector3 a = V(p, p.Indices[start + i]), b = V(p, p.Indices[start + (i + 1) % n]);
                s += new Vector3((a.Y - b.Y) * (a.Z + b.Z), (a.Z - b.Z) * (a.X + b.X), (a.X - b.X) * (a.Y + b.Y));
            }
            float l = s.Length();
            return l > 1e-12f ? s / l : Vector3.UnitY;
        }

        static (Vector3 t, Vector3 b) Frame(Vector3 n)
        {
            var up = MathF.Abs(n.Y) > 0.99f ? new Vector3(0, 0, -MathF.Sign(n.Y)) : Vector3.UnitY;
            var t = Vector3.Normalize(Vector3.Cross(up, n));
            return (t, Vector3.Cross(n, t));
        }

        static (Vector3 min, Vector3 max) Bounds(PolyData p)
        {
            if (p.VertCount == 0) return (Vector3.Zero, Vector3.One);
            Vector3 lo = V(p, 0), hi = lo;
            for (int i = 1; i < p.VertCount; i++) { lo = Vector3.Min(lo, V(p, i)); hi = Vector3.Max(hi, V(p, i)); }
            return (lo, hi);
        }

        // Box projection of one face, matching the viewport's fallback (cage units * 0.5 + 0.5).
        public static void BoxProjectFace(PolyData p, int start, int n, float[] uv)
        {
            var nn = Normal(p, start, n);
            int ax = MathF.Abs(nn.X) > MathF.Abs(nn.Y) ? (MathF.Abs(nn.X) > MathF.Abs(nn.Z) ? 0 : 2) : (MathF.Abs(nn.Y) > MathF.Abs(nn.Z) ? 1 : 2);
            for (int k = 0; k < n; k++)
            {
                var q = V(p, p.Indices[start + k]);
                (float u, float v) = ax == 0 ? (q.Z, q.Y) : ax == 1 ? (q.X, q.Z) : (q.X, q.Y);
                uv[(start + k) * 2] = u * 0.5f + 0.5f;
                uv[(start + k) * 2 + 1] = v * 0.5f + 0.5f;
            }
        }

        // After an edit: faces whose vertex loop survived keep their UVs (rotated to the new start corner);
        // new faces are box-projected. Null when the old mesh had no UVs.
        public static float[]? CarryUVs(PolyData? old, PolyData neu)
        {
            if (old?.UVs == null) return null;
            var map = new Dictionary<string, List<(int v, float u, float w)>>();
            foreach (var (_, st, n) in Faces(old))
            {
                var corners = Enumerable.Range(0, n).Select(k => (old.Indices[st + k], old.UVs[(st + k) * 2], old.UVs[(st + k) * 2 + 1])).ToList();
                map[Key(old.Indices, st, n)] = corners;
            }
            var uv = new float[neu.Indices.Length * 2];
            foreach (var (_, st, n) in Faces(neu))
            {
                if (map.TryGetValue(Key(neu.Indices, st, n), out var corners))
                {
                    for (int k = 0; k < n; k++)
                    {
                        var c = corners.First(x => x.v == neu.Indices[st + k]);
                        uv[(st + k) * 2] = c.u; uv[(st + k) * 2 + 1] = c.w;
                    }
                }
                else BoxProjectFace(neu, st, n, uv);
            }
            return uv;

            static string Key(int[] idx, int st, int n) => string.Join(",", idx.Skip(st).Take(n).OrderBy(i => i));
        }

        // ── projections ──
        public static void Reset(PolyData p)
        {
            var uv = new float[p.Indices.Length * 2];
            foreach (var (_, st, n) in Faces(p))
            {
                if (n == 4)
                {
                    float[] q = { 0, 0, 1, 0, 1, 1, 0, 1 };
                    Array.Copy(q, 0, uv, st * 2, 8);
                    continue;
                }
                for (int k = 0; k < n; k++)
                {
                    double a = 2 * Math.PI * k / Math.Max(n, 1) - Math.PI / 2;
                    uv[(st + k) * 2] = 0.5f + 0.5f * (float)Math.Cos(a);
                    uv[(st + k) * 2 + 1] = 0.5f + 0.5f * (float)Math.Sin(a);
                }
            }
            p.UVs = uv;
        }

        public static void Cube(PolyData p)
        {
            var (lo, hi) = Bounds(p);
            float size = MathF.Max(MathF.Max(hi.X - lo.X, hi.Y - lo.Y), MathF.Max(hi.Z - lo.Z, 1e-6f));
            var uv = new float[p.Indices.Length * 2];
            foreach (var (_, st, n) in Faces(p))
            {
                var nn = Normal(p, st, n);
                int ax = MathF.Abs(nn.X) > MathF.Abs(nn.Y) ? (MathF.Abs(nn.X) > MathF.Abs(nn.Z) ? 0 : 2) : (MathF.Abs(nn.Y) > MathF.Abs(nn.Z) ? 1 : 2);
                float sgn = (ax == 0 ? nn.X : ax == 1 ? nn.Y : nn.Z) >= 0 ? 1 : -1;
                for (int k = 0; k < n; k++)
                {
                    var q = (V(p, p.Indices[st + k]) - lo) / size;
                    (float u, float v) = ax == 0 ? (sgn > 0 ? 1 - q.Z : q.Z, q.Y) : ax == 1 ? (q.X, sgn > 0 ? 1 - q.Z : q.Z) : (sgn > 0 ? q.X : 1 - q.X, q.Y);
                    uv[(st + k) * 2] = u; uv[(st + k) * 2 + 1] = v;
                }
            }
            p.UVs = uv;
        }

        // axis: 0 X, 1 Y, 2 Z (project along it)
        public static void Planar(PolyData p, int axis)
        {
            var (lo, hi) = Bounds(p);
            var uv = new float[p.Indices.Length * 2];
            for (int i = 0; i < p.Indices.Length; i++)
            {
                var q = V(p, p.Indices[i]);
                Vector3 s = Vector3.Max(hi - lo, new Vector3(1e-6f));
                Vector3 r = (q - lo) / s;
                (float u, float v) = axis == 0 ? (r.Z, r.Y) : axis == 1 ? (r.X, r.Z) : (r.X, r.Y);
                uv[i * 2] = u; uv[i * 2 + 1] = v;
            }
            p.UVs = uv;
        }

        public static void Cylinder(PolyData p) => Wrap(p, sphere: false);
        public static void Sphere(PolyData p) => Wrap(p, sphere: true);

        static void Wrap(PolyData p, bool sphere)
        {
            var (lo, hi) = Bounds(p);
            Vector3 c = (lo + hi) * 0.5f;
            float h = MathF.Max(hi.Y - lo.Y, 1e-6f);
            var uv = new float[p.Indices.Length * 2];
            foreach (var (_, st, n) in Faces(p))
            {
                for (int k = 0; k < n; k++)
                {
                    var q = V(p, p.Indices[st + k]) - c;
                    float u = 0.5f - MathF.Atan2(q.Z, q.X) / (2 * MathF.PI);
                    float v = sphere ? 1 - MathF.Acos(Math.Clamp(q.Y / MathF.Max(q.Length(), 1e-6f), -1, 1)) / MathF.PI : (q.Y + h * 0.5f) / h;
                    uv[(st + k) * 2] = u; uv[(st + k) * 2 + 1] = v;
                }
                // a face straddling the seam: move its low-u corners past 1 so it doesn't span the whole map
                float mn = float.MaxValue, mx = float.MinValue;
                for (int k = 0; k < n; k++) { mn = MathF.Min(mn, uv[(st + k) * 2]); mx = MathF.Max(mx, uv[(st + k) * 2]); }
                if (mx - mn > 0.5f)
                    for (int k = 0; k < n; k++) if (uv[(st + k) * 2] < 0.5f) uv[(st + k) * 2] += 1;
            }
            p.UVs = uv;
        }

        // Smart UV Project: grow charts of faces whose normals stay within `angleDeg` of the chart's seed,
        // flatten each chart onto its average plane, then pack all charts into the unit square.
        public static void Smart(PolyData p, float angleDeg = 66f, float margin = 0.02f)
        {
            var faces = Faces(p).ToList();
            int fc = faces.Count;
            var normals = faces.Select(f => Normal(p, f.start, f.n)).ToArray();
            var area = faces.Select(f => FaceArea(p, f.start, f.n)).ToArray();
            // edge -> faces
            var edgeFaces = new Dictionary<(int, int), List<int>>();
            foreach (var (fi, st, n) in faces)
                for (int k = 0; k < n; k++)
                {
                    int a = p.Indices[st + k], b = p.Indices[st + (k + 1) % n];
                    var key = a < b ? (a, b) : (b, a);
                    if (!edgeFaces.TryGetValue(key, out var l)) edgeFaces[key] = l = new List<int>();
                    l.Add(fi);
                }
            float cosLimit = MathF.Cos(angleDeg * MathF.PI / 180f);
            var chart = new int[fc];
            Array.Fill(chart, -1);
            var charts = new List<List<int>>();
            foreach (int seed in Enumerable.Range(0, fc).OrderByDescending(i => area[i]))
            {
                if (chart[seed] >= 0 || faces[seed].n < 3) continue;
                int id = charts.Count;
                var list = new List<int>();
                var q = new Queue<int>();
                q.Enqueue(seed); chart[seed] = id;
                Vector3 sn = normals[seed];
                while (q.Count > 0)
                {
                    int f = q.Dequeue();
                    list.Add(f);
                    var (_, st, n) = faces[f];
                    for (int k = 0; k < n; k++)
                    {
                        int a = p.Indices[st + k], b = p.Indices[st + (k + 1) % n];
                        foreach (int g in edgeFaces[a < b ? (a, b) : (b, a)])
                            if (chart[g] < 0 && faces[g].n >= 3 && Vector3.Dot(normals[g], sn) >= cosLimit) { chart[g] = id; q.Enqueue(g); }
                    }
                }
                charts.Add(list);
            }
            var uv = new float[p.Indices.Length * 2];
            var islands = new List<List<int>>();
            foreach (var list in charts)
            {
                Vector3 an = Vector3.Zero;
                foreach (int f in list) an += normals[f] * area[f];
                an = an.LengthSquared() > 1e-12f ? Vector3.Normalize(an) : normals[list[0]];
                var (t, b) = Frame(an);
                foreach (int f in list)
                {
                    var (_, st, n) = faces[f];
                    for (int k = 0; k < n; k++)
                    {
                        var q3 = V(p, p.Indices[st + k]);
                        uv[(st + k) * 2] = Vector3.Dot(q3, t);
                        uv[(st + k) * 2 + 1] = Vector3.Dot(q3, b);
                    }
                }
                islands.Add(list);
            }
            p.UVs = uv;
            Pack(p, islands, margin);
        }

        static float FaceArea(PolyData p, int st, int n)
        {
            Vector3 s = Vector3.Zero, o = V(p, p.Indices[st]);
            for (int k = 1; k + 1 < n; k++) s += Vector3.Cross(V(p, p.Indices[st + k]) - o, V(p, p.Indices[st + k + 1]) - o);
            return s.Length() * 0.5f;
        }

        // ── islands (faces connected through edges whose UVs match on both sides) ──
        public static List<List<int>> Islands(PolyData p)
        {
            var faces = Faces(p).ToList();
            var parent = Enumerable.Range(0, faces.Count).ToArray();
            int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
            if (p.UVs == null) return new List<List<int>> { Enumerable.Range(0, faces.Count).ToList() };
            var seen = new Dictionary<(int, int), (int face, float ua, float va, float ub, float vb)>();
            foreach (var (fi, st, n) in faces)
                for (int k = 0; k < n; k++)
                {
                    int ia = st + k, ib = st + (k + 1) % n;
                    int a = p.Indices[ia], b = p.Indices[ib];
                    var key = a < b ? (a, b) : (b, a);
                    (float ua, float va, float ub, float vb) = a < b
                        ? (p.UVs[ia * 2], p.UVs[ia * 2 + 1], p.UVs[ib * 2], p.UVs[ib * 2 + 1])
                        : (p.UVs[ib * 2], p.UVs[ib * 2 + 1], p.UVs[ia * 2], p.UVs[ia * 2 + 1]);
                    if (seen.TryGetValue(key, out var o))
                    {
                        const float eps = 1e-4f;
                        if (MathF.Abs(o.ua - ua) < eps && MathF.Abs(o.va - va) < eps && MathF.Abs(o.ub - ub) < eps && MathF.Abs(o.vb - vb) < eps)
                            parent[Find(fi)] = Find(o.face);
                    }
                    else seen[key] = (fi, ua, va, ub, vb);
                }
            return Enumerable.Range(0, faces.Count).GroupBy(Find).Select(g => g.ToList()).ToList();
        }

        public static void Pack(PolyData p) => Pack(p, Islands(p), 0.02f);

        // Shelf packing: islands keep their relative scale, sorted by height, laid in rows inside a square,
        // then everything is scaled to fit [margin, 1 - margin].
        public static void Pack(PolyData p, List<List<int>> islands, float margin)
        {
            if (p.UVs == null || islands.Count == 0) return;
            var uv = p.UVs;
            var faces = Faces(p).ToList();
            var boxes = new List<(List<int> faces, float x0, float y0, float w, float h)>();
            double totalArea = 0;
            foreach (var isl in islands)
            {
                float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
                foreach (int f in isl)
                    for (int k = 0; k < faces[f].n; k++)
                    {
                        int c = faces[f].start + k;
                        x0 = MathF.Min(x0, uv[c * 2]); x1 = MathF.Max(x1, uv[c * 2]);
                        y0 = MathF.Min(y0, uv[c * 2 + 1]); y1 = MathF.Max(y1, uv[c * 2 + 1]);
                    }
                if (x0 > x1) continue;
                boxes.Add((isl, x0, y0, MathF.Max(x1 - x0, 1e-6f), MathF.Max(y1 - y0, 1e-6f)));
                totalArea += (x1 - x0) * (y1 - y0);
            }
            if (boxes.Count == 0) return;
            float gap = (float)Math.Sqrt(totalArea) * margin * 2;
            float rowW = (float)Math.Sqrt(totalArea) * 1.15f + gap;
            rowW = MathF.Max(rowW, boxes.Max(b => b.w) + gap);
            float cx = 0, cy = 0, rowH = 0, usedW = 0;
            var place = new Dictionary<List<int>, (float dx, float dy)>();
            foreach (var b in boxes.OrderByDescending(b => b.h))
            {
                if (cx > 0 && cx + b.w > rowW) { cx = 0; cy += rowH + gap; rowH = 0; }
                place[b.faces] = (cx - b.x0, cy - b.y0);
                cx += b.w + gap;
                rowH = MathF.Max(rowH, b.h);
                usedW = MathF.Max(usedW, cx - gap);
            }
            float usedH = cy + rowH;
            float scale = (1 - 2 * margin) / MathF.Max(MathF.Max(usedW, usedH), 1e-6f);
            foreach (var b in boxes)
            {
                var (dx, dy) = place[b.faces];
                foreach (int f in b.faces)
                    for (int k = 0; k < faces[f].n; k++)
                    {
                        int c = faces[f].start + k;
                        uv[c * 2] = margin + (uv[c * 2] + dx) * scale;
                        uv[c * 2 + 1] = margin + (uv[c * 2 + 1] + dy) * scale;
                    }
            }
        }

        // Transforms the UVs of the given faces (an island) about their centre.
        public static void TransformFaces(PolyData p, IEnumerable<int> faceIds, float dx, float dy, float scale = 1, float rotDeg = 0)
        {
            if (p.UVs == null) return;
            var faces = Faces(p).ToList();
            var corners = faceIds.SelectMany(f => Enumerable.Range(faces[f].start, faces[f].n)).Distinct().ToList();
            if (corners.Count == 0) return;
            float cx = corners.Average(c => p.UVs[c * 2]), cy = corners.Average(c => p.UVs[c * 2 + 1]);
            float cs = MathF.Cos(rotDeg * MathF.PI / 180), sn = MathF.Sin(rotDeg * MathF.PI / 180);
            foreach (int c in corners)
            {
                float x = p.UVs[c * 2] - cx, y = p.UVs[c * 2 + 1] - cy;
                p.UVs[c * 2] = cx + (x * cs - y * sn) * scale + dx;
                p.UVs[c * 2 + 1] = cy + (x * sn + y * cs) * scale + dy;
            }
        }
    }
}
