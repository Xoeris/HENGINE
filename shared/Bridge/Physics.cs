using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Physics simulation for the 3D editor, Blender style: objects get a physics type (Rigid Body active /
    // passive, Cloth, Collision), the scene has gravity / wind / an optional ground plane, and the whole frame
    // range is simulated ahead of time into a PhysicsCache ("Bake") that the timeline plays back.
    //
    // World space is the viewport's: Y up, entity rotation = XYZ Euler degrees applied as Rz*Ry*Rx, and a
    // mesh vertex v (editor units) lands at P + R * (S * 0.5v) (the viewport shows meshes at half scale).
    public sealed class PhysicsSettings
    {
        public const string None = "None", Active = "Active", Passive = "Passive", Cloth = "Cloth", Collision = "Collision";
        public static readonly string[] Types = { None, Active, Passive, Cloth, Collision };
        public static string Title(string t) => t switch
        {
            Active => "Rigid Body (Active)", Passive => "Rigid Body (Passive)", Cloth => "Cloth", Collision => "Collision", _ => "None",
        };

        public string Type { get; set; } = None;
        // rigid body
        public string Shape { get; set; } = "Box";        // Box | Sphere | Convex Hull
        public float Mass { get; set; } = 1f;
        public float Friction { get; set; } = 0.5f;
        public float Bounciness { get; set; } = 0.1f;
        public float LinearDamping { get; set; } = 0.04f;
        public float AngularDamping { get; set; } = 0.1f;
        public bool Animated { get; set; }                 // passive / collision: follows its keyframes
        // cloth
        public int Quality { get; set; } = 6;              // constraint iterations per step
        public float Stiffness { get; set; } = 0.9f;       // stretch (0..1)
        public float Bending { get; set; } = 0.15f;        // bend (0..1)
        public float AirDamping { get; set; } = 0.02f;
        public float Thickness { get; set; } = 0.02f;      // collision distance (world units)
        public string Pin { get; set; } = "None";          // None | Top | Top Corners | Selected
        public int Resolution { get; set; } = 900;         // cloth is subdivided up to about this many vertices

        public PhysicsSettings Clone() => (PhysicsSettings)MemberwiseClone();
        public bool IsRigid => Type is Active or Passive;
        public bool IsCollider => Type is Active or Passive or Collision;
    }

    public sealed class PhysicsScene
    {
        public float Gravity { get; set; } = -9.81f;
        public int Substeps { get; set; } = 10;             // simulation steps per frame
        public int SolverIterations { get; set; } = 10;
        public bool GroundPlane { get; set; } = true;       // an infinite floor at Y = GroundHeight
        public float GroundHeight { get; set; } = 0f;
        public float WindStrength { get; set; } = 0f;
        public float WindDirection { get; set; } = 0f;      // degrees around Y (0 = +X)
        public PhysicsEnv? Env { get; set; }                // the Ocean / Tornado / rain of the scene (shared by the clones: read only)
        public PhysicsScene Clone() => (PhysicsScene)MemberwiseClone();
        public Vector3 Wind
        {
            get { float a = WindDirection * MathF.PI / 180f; return new Vector3(MathF.Cos(a), 0, MathF.Sin(a)) * WindStrength; }
        }
    }

    // One object handed to the simulation (built on the UI thread, used on a worker).
    public sealed class PhysicsBodyInput
    {
        public string Id = "";
        public string Name = "";
        public PhysicsSettings S = new();
        public EditableMesh Mesh = null!;
        public float[] Transform = { 0, 0, 0, 0, 0, 0, 1, 1, 1 };
        public float[][]? Kinematic;          // per frame (index 0 = start frame) for animated passive / collision objects
        public byte[]? PinSelection;          // Edit Mode vertex selection of the cage (Pin = Selected)
        public float[]? CageVerts;
    }

    public sealed class ClothCache
    {
        public int[] Faces = Array.Empty<int>();
        public float[]? CornerUV;
        public List<float[]> Frames = new();  // mesh-space vertices (editor units) per frame
    }

    public sealed class PhysicsCache
    {
        public int Start, End;
        public Dictionary<string, List<float[]>> Transforms = new();   // rigid bodies: transform per frame
        public Dictionary<string, ClothCache> Cloth = new();
        public Dictionary<string, float[]> InitialTransforms = new();  // restored by Free Bake
        public int FrameCount => End - Start + 1;
        public int Index(float frame) => Math.Clamp((int)MathF.Round(frame) - Start, 0, FrameCount - 1);
    }

    public static class PhysicsMath
    {
        const float D2R = MathF.PI / 180f, R2D = 180f / MathF.PI;

        // Rz*Ry*Rx as a quaternion (qz ⊗ qy ⊗ qx: X is applied first)
        public static Quaternion FromEuler(float rx, float ry, float rz) =>
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, rz * D2R) * Quaternion.CreateFromAxisAngle(Vector3.UnitY, ry * D2R)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitX, rx * D2R);

        public static Vector3 ToEuler(Quaternion q)
        {
            q = Quaternion.Normalize(q);
            float r00 = 1 - 2 * (q.Y * q.Y + q.Z * q.Z), r10 = 2 * (q.X * q.Y + q.W * q.Z), r20 = 2 * (q.X * q.Z - q.W * q.Y);
            float r21 = 2 * (q.Y * q.Z + q.W * q.X), r22 = 1 - 2 * (q.X * q.X + q.Y * q.Y);
            float b = MathF.Asin(Math.Clamp(-r20, -1f, 1f));
            float a, c;
            if (MathF.Abs(r20) < 0.9999f) { a = MathF.Atan2(r21, r22); c = MathF.Atan2(r10, r00); }
            else
            {   // gimbal lock: put everything in X
                float r01 = 2 * (q.X * q.Y - q.W * q.Z), r11 = 1 - 2 * (q.X * q.X + q.Z * q.Z);
                a = MathF.Atan2(-r01 * MathF.Sign(-r20), r11); c = 0;
            }
            return new Vector3(a * R2D, b * R2D, c * R2D);
        }

        // Local mesh bounds (editor units) -> viewport-space half extents and centre offset under scale s.
        public static (Vector3 half, Vector3 center) Bounds(float[] verts, Vector3 scale)
        {
            if (verts.Length < 3) return (new Vector3(0.5f) * Abs(scale), Vector3.Zero);
            var mn = new Vector3(float.MaxValue); var mx = new Vector3(float.MinValue);
            for (int i = 0; i + 2 < verts.Length; i += 3)
            {
                var v = new Vector3(verts[i], verts[i + 1], verts[i + 2]);
                mn = Vector3.Min(mn, v); mx = Vector3.Max(mx, v);
            }
            var half = (mx - mn) * 0.25f * Abs(scale);                   // 0.5 (half) * 0.5 (viewport scale)
            half = Vector3.Max(half, new Vector3(0.01f));                // a plane still has some thickness
            return (half, (mx + mn) * 0.25f * scale);
        }
        static Vector3 Abs(Vector3 v) => new(MathF.Abs(v.X), MathF.Abs(v.Y), MathF.Abs(v.Z));
    }

    // The "Convex Hull" collision shape: the smallest convex solid around the mesh, so a rigid body follows the model instead of its box.
    // Points are in the object's frame at viewport scale (0.5 * mesh vertex) relative to the bounding-box centre, at scale 1: the solvers
    // multiply in the object's scale. The hull is built from the mesh's extreme vertices along evenly spread directions (at most ~240 points),
    // then an incremental 3D hull; faces are index triples into the points, wound outward.
    public static class PhysicsHull
    {
        public const string ShapeName = "Convex Hull";

        public static bool Build(float[] verts, Vector3 center, out Vector3[] pts, out int[] faces)
        {
            pts = Array.Empty<Vector3>(); faces = Array.Empty<int>();
            int n = verts.Length / 3;
            if (n < 4) return false;
            var cand = new List<Vector3>();
            var seen = new HashSet<int>();
            const int dirs = 240;
            float golden = MathF.PI * (3f - MathF.Sqrt(5f));
            for (int k = 0; k < dirs; k++)
            {
                float y = 1f - 2f * (k + 0.5f) / dirs, r = MathF.Sqrt(MathF.Max(0f, 1f - y * y)), th = golden * k;
                var d = new Vector3(MathF.Cos(th) * r, y, MathF.Sin(th) * r);
                int bi = 0; float bd = float.MinValue;
                for (int i = 0; i < n; i++)
                {
                    float dp = verts[3 * i] * d.X + verts[3 * i + 1] * d.Y + verts[3 * i + 2] * d.Z;
                    if (dp > bd) { bd = dp; bi = i; }
                }
                if (seen.Add(bi)) cand.Add(new Vector3(verts[3 * bi], verts[3 * bi + 1], verts[3 * bi + 2]) * 0.5f - center);
            }
            return Hull(cand, out pts, out faces);
        }

        static bool Hull(List<Vector3> P, out Vector3[] pts, out int[] outFaces)
        {
            pts = Array.Empty<Vector3>(); outFaces = Array.Empty<int>();
            int n = P.Count;
            if (n < 4) return false;
            const float eps = 1e-9f;
            int i0 = 0;
            for (int i = 1; i < n; i++) if (P[i].X < P[i0].X) i0 = i;
            int i1 = -1; float bd = 0;
            for (int i = 0; i < n; i++) { float d = (P[i] - P[i0]).LengthSquared(); if (d > bd) { bd = d; i1 = i; } }
            if (i1 < 0 || bd < eps) return false;
            int i2 = -1; bd = 0; var e = P[i1] - P[i0];
            for (int i = 0; i < n; i++) { float c = Vector3.Cross(e, P[i] - P[i0]).LengthSquared(); if (c > bd) { bd = c; i2 = i; } }
            if (i2 < 0 || bd < eps) return false;
            var nrm = Vector3.Cross(P[i1] - P[i0], P[i2] - P[i0]);
            int i3 = -1; bd = 0;
            for (int i = 0; i < n; i++) { float d = MathF.Abs(Vector3.Dot(nrm, P[i] - P[i0])); if (d > bd) { bd = d; i3 = i; } }
            if (i3 < 0 || bd < eps) return false;

            var faces = new List<(int a, int b, int c)>();
            var cen = (P[i0] + P[i1] + P[i2] + P[i3]) / 4f;
            void AddFace(int a, int b, int c)
            {
                var nn = Vector3.Cross(P[b] - P[a], P[c] - P[a]);
                if (Vector3.Dot(nn, cen - P[a]) > 0) (b, c) = (c, b);
                faces.Add((a, b, c));
            }
            AddFace(i0, i1, i2); AddFace(i0, i1, i3); AddFace(i0, i2, i3); AddFace(i1, i2, i3);
            for (int p = 0; p < n; p++)
            {
                if (p == i0 || p == i1 || p == i2 || p == i3) continue;
                var visible = new bool[faces.Count];
                bool any = false;
                for (int f = 0; f < faces.Count; f++)
                {
                    var (a, b, c) = faces[f];
                    var nn = Vector3.Cross(P[b] - P[a], P[c] - P[a]);
                    float len = nn.Length();
                    if (len < 1e-12f) continue;
                    if (Vector3.Dot(nn / len, P[p] - P[a]) > 1e-5f) { visible[f] = true; any = true; }
                }
                if (!any) continue;
                var directed = new HashSet<(int, int)>();
                for (int f = 0; f < faces.Count; f++)
                    if (visible[f]) { var (a, b, c) = faces[f]; directed.Add((a, b)); directed.Add((b, c)); directed.Add((c, a)); }
                var next = new List<(int a, int b, int c)>();
                for (int f = 0; f < faces.Count; f++) if (!visible[f]) next.Add(faces[f]);
                foreach (var (u, v) in directed)
                    if (!directed.Contains((v, u))) next.Add((u, v, p));
                faces = next;
            }
            // compact: only the points that ended up on the hull
            var map = new Dictionary<int, int>(); var used = new List<Vector3>(); var idx = new List<int>();
            foreach (var (a, b, c) in faces)
                foreach (int v in new[] { a, b, c })
                {
                    if (!map.TryGetValue(v, out int m)) { m = used.Count; map[v] = m; used.Add(P[v]); }
                    idx.Add(m);
                }
            if (used.Count < 4 || idx.Count < 12) return false;
            pts = used.ToArray(); outFaces = idx.ToArray();
            return true;
        }

        // Outward plane (n . p <= d) per face of a hull whose points were scaled by `scale`; wound outward whatever the scale's sign.
        public static void Planes(Vector3[] pts, int[] faces, Vector3 scale, out Vector3[] scaled, out Vector3[] normals, out float[] dist)
        {
            scaled = pts.Select(p => p * scale).ToArray();
            var cen = Vector3.Zero;
            foreach (var p in scaled) cen += p;
            cen /= Math.Max(scaled.Length, 1);
            var ns = new List<Vector3>(); var ds = new List<float>();
            for (int f = 0; f + 2 < faces.Length; f += 3)
            {
                var a = scaled[faces[f]]; var b = scaled[faces[f + 1]]; var c = scaled[faces[f + 2]];
                var n = Vector3.Cross(b - a, c - a); float len = n.Length();
                if (len < 1e-12f) continue;
                n /= len;
                if (Vector3.Dot(n, cen - a) > 0) n = -n;
                ns.Add(n); ds.Add(Vector3.Dot(n, a));
            }
            normals = ns.ToArray(); dist = ds.ToArray();
        }
    }

    public static class PhysicsSolver
    {
        // ── rigid bodies ──
        sealed class Body
        {
            public string Id = "";
            public PhysicsSettings S = null!;
            public bool Dynamic;
            public bool IsSphere;
            public bool IsHull;                // Convex Hull: HPts / HN / HD (object frame, scale applied, relative to the centre)
            public Vector3[] HPts = Array.Empty<Vector3>(), HN = Array.Empty<Vector3>();
            public float[] HD = Array.Empty<float>();
            public Vector3 Half, Offset;       // shape half extents / centre offset in the object's rotated frame
            public float Radius;               // sphere radius, or the bounding radius of the box
            public Vector3 X, V, W;            // centre of mass, linear / angular velocity
            public Quaternion Q = Quaternion.Identity;
            public Vector3 Scale;
            public float InvMass;
            public Vector3 InvInertia;         // body frame, diagonal
            public float[][]? Kinematic;

            public Vector3 ApplyInvInertia(Vector3 v)
            {
                if (!Dynamic) return Vector3.Zero;
                var local = Vector3.Transform(v, Quaternion.Conjugate(Q));
                return Vector3.Transform(local * InvInertia, Q);
            }
            public Vector3 VelAt(Vector3 p) => V + Vector3.Cross(W, p - X);

            public void SetFromTransform(float[] t)
            {
                Q = PhysicsMath.FromEuler(t[3], t[4], t[5]);
                X = new Vector3(t[0], t[1], t[2]) + Vector3.Transform(Offset, Q);
            }
            public float[] ToTransform()
            {
                var p = X - Vector3.Transform(Offset, Q);
                var e = PhysicsMath.ToEuler(Q);
                return new[] { p.X, p.Y, p.Z, e.X, e.Y, e.Z, Scale.X, Scale.Y, Scale.Z };
            }
            public IEnumerable<Vector3> Corners()
            {
                if (IsHull) { foreach (var p in HPts) yield return X + Vector3.Transform(p, Q); yield break; }
                for (int i = 0; i < 8; i++)
                    yield return X + Vector3.Transform(new Vector3((i & 1) != 0 ? Half.X : -Half.X, (i & 2) != 0 ? Half.Y : -Half.Y, (i & 4) != 0 ? Half.Z : -Half.Z), Q);
            }
        }

        struct Contact
        {
            public Body A; public Body? B;     // B null = ground
            public Vector3 P, N;               // N pushes A away from B
            public float Depth, Jn, Target;
            public Vector3 Ra, Rb;
        }

        // Signed-distance style test of a point against an oriented box: (inside, outward normal, depth)
        static bool PointInBox(Body b, Vector3 p, out Vector3 n, out float depth)
        {
            var d = Vector3.Transform(p - b.X, Quaternion.Conjugate(b.Q));
            float px = b.Half.X - MathF.Abs(d.X), py = b.Half.Y - MathF.Abs(d.Y), pz = b.Half.Z - MathF.Abs(d.Z);
            n = default; depth = 0;
            if (px <= 0 || py <= 0 || pz <= 0) return false;
            Vector3 ln;
            if (px <= py && px <= pz) { ln = new Vector3(MathF.Sign(d.X) is 0 ? 1 : MathF.Sign(d.X), 0, 0); depth = px; }
            else if (py <= pz) { ln = new Vector3(0, MathF.Sign(d.Y) is 0 ? 1 : MathF.Sign(d.Y), 0); depth = py; }
            else { ln = new Vector3(0, 0, MathF.Sign(d.Z) is 0 ? 1 : MathF.Sign(d.Z)); depth = pz; }
            n = Vector3.Transform(ln, b.Q);
            return true;
        }

        // Closest point on an oriented box to p (p itself when inside).
        static Vector3 ClosestOnBox(Body b, Vector3 p)
        {
            var d = Vector3.Transform(p - b.X, Quaternion.Conjugate(b.Q));
            d = Vector3.Clamp(d, -b.Half, b.Half);
            return b.X + Vector3.Transform(d, b.Q);
        }

        // the hull's face the point is deepest behind: (inside the slop, outward normal in the world, depth)
        static bool PointInHull(Body h, Vector3 p, float slop, out Vector3 n, out float depth)
        {
            var d = Vector3.Transform(p - h.X, Quaternion.Conjugate(h.Q));
            float best = float.MinValue; int bi = -1;
            for (int i = 0; i < h.HN.Length; i++)
            {
                float sd = Vector3.Dot(h.HN[i], d) - h.HD[i];
                if (sd > slop) { n = default; depth = 0; return false; }
                if (sd > best) { best = sd; bi = i; }
            }
            n = bi >= 0 ? Vector3.Transform(h.HN[bi], h.Q) : Vector3.UnitY; depth = MathF.Max(-best, 0f);
            return bi >= 0;
        }

        // any body's solid against a point: n points out of the body
        static bool PointInBody(Body b, Vector3 p, out Vector3 n, out float depth)
        {
            const float slop = 0.01f;
            if (b.IsHull) return PointInHull(b, p, slop, out n, out depth);
            if (b.IsSphere)
            {
                var dd = p - b.X; float len = dd.Length();
                n = len > 1e-6f ? dd / len : Vector3.UnitY; depth = MathF.Max(b.Radius - len, 0f);
                return len <= b.Radius + slop;
            }
            var d = Vector3.Transform(p - b.X, Quaternion.Conjugate(b.Q));
            float px = b.Half.X + slop - MathF.Abs(d.X), py = b.Half.Y + slop - MathF.Abs(d.Y), pz = b.Half.Z + slop - MathF.Abs(d.Z);
            n = default; depth = 0;
            if (px <= 0 || py <= 0 || pz <= 0) return false;
            Vector3 ln;
            if (px <= py && px <= pz) { ln = new Vector3(MathF.Sign(d.X) is 0 ? 1 : MathF.Sign(d.X), 0, 0); depth = px; }
            else if (py <= pz) { ln = new Vector3(0, MathF.Sign(d.Y) is 0 ? 1 : MathF.Sign(d.Y), 0); depth = py; }
            else { ln = new Vector3(0, 0, MathF.Sign(d.Z) is 0 ? 1 : MathF.Sign(d.Z)); depth = pz; }
            depth = MathF.Max(depth - slop, 0f);
            n = Vector3.Transform(ln, b.Q);
            return true;
        }

        // a Convex Hull against anything: each vertex (or box corner) of one body inside the other makes a contact; a sphere is tested
        // against the hull's faces. The normal pushes A away from B.
        static void HullCollide(Body a, Body b, List<Contact> cs)
        {
            if (a.IsSphere || b.IsSphere)
            {
                var s = a.IsSphere ? a : b; var h = a.IsSphere ? b : a;
                var d = Vector3.Transform(s.X - h.X, Quaternion.Conjugate(h.Q));
                float best = float.MinValue; int bi = -1;
                for (int i = 0; i < h.HN.Length; i++) { float sd = Vector3.Dot(h.HN[i], d) - h.HD[i]; if (sd > best) { best = sd; bi = i; } }
                if (bi < 0 || best >= s.Radius) return;
                var nw = Vector3.Transform(h.HN[bi], h.Q);      // out of the hull, towards the sphere
                var pt = s.X - nw * best;
                cs.Add(new Contact { A = a, B = b, N = a.IsSphere ? nw : -nw, P = pt, Depth = s.Radius - best });
                return;
            }
            foreach (var p in a.Corners())
                if (PointInBody(b, p, out var n, out float depth)) cs.Add(new Contact { A = a, B = b, N = n, P = p, Depth = depth });
            foreach (var p in b.Corners())
                if (PointInBody(a, p, out var n, out float depth)) cs.Add(new Contact { A = a, B = b, N = -n, P = p, Depth = depth });
        }

        static void Collide(Body a, Body b, List<Contact> cs)
        {
            if (Vector3.Distance(a.X, b.X) > a.Radius + b.Radius) return;
            if (a.IsHull || b.IsHull) { HullCollide(a, b, cs); return; }
            if (a.IsSphere && b.IsSphere)
            {
                var d = a.X - b.X; float len = d.Length();
                float pen = a.Radius + b.Radius - len;
                if (pen <= 0) return;
                var n = len > 1e-6f ? d / len : Vector3.UnitY;
                cs.Add(new Contact { A = a, B = b, N = n, P = b.X + n * b.Radius, Depth = pen });
            }
            else if (a.IsSphere || b.IsSphere)
            {
                var s = a.IsSphere ? a : b; var bx = a.IsSphere ? b : a;
                var q = ClosestOnBox(bx, s.X);
                var d = s.X - q; float len = d.Length();
                Vector3 n; float pen;
                if (len > 1e-6f) { n = d / len; pen = s.Radius - len; }
                else if (PointInBox(bx, s.X, out n, out float inner)) pen = s.Radius + inner;
                else return;
                if (pen <= 0) return;
                // n points from the box towards the sphere
                if (a.IsSphere) cs.Add(new Contact { A = a, B = b, N = n, P = q, Depth = pen });
                else cs.Add(new Contact { A = a, B = b, N = -n, P = q, Depth = pen });
            }
            else BoxBox(a, b, cs);
        }

        static Vector3[] Axes(Body b) => new[] { Vector3.Transform(Vector3.UnitX, b.Q), Vector3.Transform(Vector3.UnitY, b.Q), Vector3.Transform(Vector3.UnitZ, b.Q) };

        static float ProjectRadius(Body b, Vector3[] ax, Vector3 n) =>
            b.Half.X * MathF.Abs(Vector3.Dot(ax[0], n)) + b.Half.Y * MathF.Abs(Vector3.Dot(ax[1], n)) + b.Half.Z * MathF.Abs(Vector3.Dot(ax[2], n));

        // Oriented box vs box by separating axes (3 + 3 face normals, 9 edge crosses): the axis of least overlap gives the
        // contact normal and depth, and the contact points are the corners of each box lying in (or on) the other.
        // The old corner-only test missed boxes resting face to face: their corners sit exactly on the faces, not inside.
        static void BoxBox(Body a, Body b, List<Contact> cs)
        {
            var aa = Axes(a); var ba = Axes(b);
            var d = a.X - b.X;
            float best = float.MaxValue; Vector3 bestN = Vector3.UnitY;
            void Test(Vector3 n, bool face)
            {
                float len = n.Length();
                if (len < 1e-5f) return;                 // parallel edges: no axis
                n /= len;
                float overlap = ProjectRadius(a, aa, n) + ProjectRadius(b, ba, n) - MathF.Abs(Vector3.Dot(d, n));
                // prefer face axes over edge axes unless an edge axis is clearly better (stable resting contacts)
                if (overlap < (face ? best : best * 0.95f - 1e-4f)) { best = overlap; bestN = Vector3.Dot(d, n) < 0 ? -n : n; }
            }
            for (int i = 0; i < 3; i++) { Test(aa[i], true); Test(ba[i], true); }
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) Test(Vector3.Cross(aa[i], ba[j]), false);
            if (best <= 0) return;                        // separated along some axis
            const float slop = 0.01f;
            int before = cs.Count;
            foreach (var c in a.Corners())
                if (InsideBox(b, c, slop)) cs.Add(new Contact { A = a, B = b, N = bestN, P = c, Depth = best });
            foreach (var c in b.Corners())
                if (InsideBox(a, c, slop)) cs.Add(new Contact { A = a, B = b, N = bestN, P = c, Depth = best });
            if (cs.Count == before)                       // edge against edge: one point between the two boxes
            {
                var pa = ClosestOnBox(a, b.X); var pb = ClosestOnBox(b, pa);
                cs.Add(new Contact { A = a, B = b, N = bestN, P = (pa + pb) * 0.5f, Depth = best });
            }
        }

        static bool InsideBox(Body b, Vector3 p, float slop)
        {
            var d = Vector3.Transform(p - b.X, Quaternion.Conjugate(b.Q));
            return MathF.Abs(d.X) <= b.Half.X + slop && MathF.Abs(d.Y) <= b.Half.Y + slop && MathF.Abs(d.Z) <= b.Half.Z + slop;
        }

        static void CollideGround(Body a, float gy, List<Contact> cs)
        {
            if (a.X.Y - a.Radius > gy) return;
            if (a.IsSphere)
            {
                float pen = gy - (a.X.Y - a.Radius);
                if (pen > 0) cs.Add(new Contact { A = a, B = null, N = Vector3.UnitY, P = new Vector3(a.X.X, gy, a.X.Z), Depth = pen });
                return;
            }
            foreach (var c in a.Corners())
                if (c.Y < gy) cs.Add(new Contact { A = a, B = null, N = Vector3.UnitY, P = c, Depth = gy - c.Y });
        }

        static Body MakeBody(PhysicsBodyInput inp)
        {
            var t = inp.Transform;
            var scale = new Vector3(t[6], t[7], t[8]);
            var (half, center) = PhysicsMath.Bounds(inp.Mesh.Verts, scale);
            var b = new Body
            {
                Id = inp.Id, S = inp.S, Dynamic = inp.S.Type == PhysicsSettings.Active, IsSphere = inp.S.Shape == "Sphere",
                Half = half, Offset = center, Scale = scale, Kinematic = inp.Kinematic,
            };
            if (b.IsSphere) { b.Radius = MathF.Max(half.X, MathF.Max(half.Y, half.Z)); b.Half = new Vector3(b.Radius); }
            else b.Radius = half.Length();
            if (inp.S.Shape == PhysicsHull.ShapeName)
            {
                var (_, unitCenter) = PhysicsMath.Bounds(inp.Mesh.Verts, Vector3.One);
                if (PhysicsHull.Build(inp.Mesh.Verts, unitCenter, out var hp, out var hf))
                {
                    PhysicsHull.Planes(hp, hf, scale, out var sp, out b.HN, out b.HD);
                    if (b.HN.Length >= 4)
                    {
                        b.IsHull = true; b.HPts = sp;
                        b.Radius = sp.Max(p => p.Length());
                    }
                }
            }
            b.SetFromTransform(t);
            if (b.Dynamic)
            {
                float m = MathF.Max(inp.S.Mass, 1e-9f);
                b.InvMass = 1f / m;
                if (b.IsSphere) b.InvInertia = new Vector3(1f / (0.4f * m * b.Radius * b.Radius));
                else
                {
                    var s = half * 2; var s2 = s * s;
                    b.InvInertia = new Vector3(12f / (m * (s2.Y + s2.Z)), 12f / (m * (s2.X + s2.Z)), 12f / (m * (s2.X + s2.Y)));
                }
            }
            return b;
        }

        static void SolveContacts(List<Contact> cs, int iterations, float dt, float fricScale = 1f)
        {
            var arr = cs.ToArray();
            for (int i = 0; i < arr.Length; i++)
            {
                ref var c = ref arr[i];
                c.Ra = c.P - c.A.X;
                c.Rb = c.B != null ? c.P - c.B.X : Vector3.Zero;
                var vrel = c.A.VelAt(c.P) - (c.B?.VelAt(c.P) ?? Vector3.Zero);
                float vn = Vector3.Dot(vrel, c.N);
                float e = MathF.Max(c.A.S.Bounciness, c.B?.S.Bounciness ?? 0.3f);
                float bounce = vn < -1f ? -e * vn : 0f;
                float bias = 0.2f / dt * MathF.Max(c.Depth - 0.002f, 0f);
                c.Target = MathF.Max(bounce, MathF.Min(bias, 4f));
            }
            for (int it = 0; it < iterations; it++)
                for (int i = 0; i < arr.Length; i++)
                {
                    ref var c = ref arr[i];
                    var a = c.A; var b = c.B;
                    var vrel = a.VelAt(c.P) - (b?.VelAt(c.P) ?? Vector3.Zero);
                    float vn = Vector3.Dot(vrel, c.N);
                    float k = a.InvMass + Vector3.Dot(Vector3.Cross(a.ApplyInvInertia(Vector3.Cross(c.Ra, c.N)), c.Ra), c.N);
                    if (b != null && b.Dynamic) k += b.InvMass + Vector3.Dot(Vector3.Cross(b.ApplyInvInertia(Vector3.Cross(c.Rb, c.N)), c.Rb), c.N);
                    if (k <= 1e-9f) continue;
                    float dj = (c.Target - vn) / k;
                    float old = c.Jn;
                    c.Jn = MathF.Max(old + dj, 0f);
                    dj = c.Jn - old;
                    Apply(a, b, c.N * dj, c.Ra, c.Rb);

                    // Coulomb friction along the sliding direction
                    vrel = a.VelAt(c.P) - (b?.VelAt(c.P) ?? Vector3.Zero);
                    var vt = vrel - c.N * Vector3.Dot(vrel, c.N);
                    float vtl = vt.Length();
                    if (vtl < 1e-6f) continue;
                    var t = vt / vtl;
                    float kt = a.InvMass + Vector3.Dot(Vector3.Cross(a.ApplyInvInertia(Vector3.Cross(c.Ra, t)), c.Ra), t);
                    if (b != null && b.Dynamic) kt += b.InvMass + Vector3.Dot(Vector3.Cross(b.ApplyInvInertia(Vector3.Cross(c.Rb, t)), c.Rb), t);
                    if (kt <= 1e-9f) continue;
                    float mu = MathF.Sqrt(a.S.Friction * (b?.S.Friction ?? 0.6f)) * fricScale;
                    float jt = MathF.Min(vtl / kt, mu * c.Jn);
                    Apply(a, b, -t * jt, c.Ra, c.Rb);
                }
        }

        // the world's own forces on a body: the sea floats and slows it, the tornado pulls it (PhysicsEnv)
        static void ApplyEnv(Body b, PhysicsEnv env, float t, float dt, float gravity)
        {
            float mass = MathF.Max(b.S.Mass, 1e-9f);
            if (env.Water.Count > 0 && env.SurfaceAt(b.X.X, b.X.Z, t, out float surf))
            {
                float ext = b.IsSphere ? b.Radius : ProjectRadius(b, Axes(b), Vector3.UnitY);
                float sub = Math.Clamp((surf - (b.X.Y - ext)) / MathF.Max(2f * ext, 1e-3f), 0f, 1f);
                if (sub > 0f)
                {
                    float vol = b.IsSphere ? 4f / 3f * MathF.PI * b.Radius * b.Radius * b.Radius : 8f * b.Half.X * b.Half.Y * b.Half.Z;
                    float up = MathF.Min(1000f * vol * sub * MathF.Abs(gravity) / mass, 80f);   // Archimedes: the weight of the water it pushes aside
                    b.V += new Vector3(0, up, 0) * dt;
                    // the buoyancy is a stiff spring (about 50 rad/s for a 1 kg crate): without damping a floating body bobs and bounces for ever.
                    // Damp the vertical motion at 0.8 of critical, so it settles on the surface; drag slows the rest and the spin.
                    float omega = MathF.Sqrt(1000f * vol * MathF.Abs(gravity) / (mass * MathF.Max(2f * ext, 1e-3f)));
                    b.V = new Vector3(b.V.X, b.V.Y * (1f - MathF.Min(1.6f * omega * dt, 0.9f)), b.V.Z);
                    b.V *= 1f - Math.Clamp(2.5f * MathF.Max(sub, 0.3f) * dt, 0f, 0.9f);
                    b.W *= 1f - Math.Clamp(4.0f * MathF.Max(sub, 0.3f) * dt, 0f, 0.9f);
                }
            }
            if (env.Tornado.On)
            {
                env.TornadoAt(t, out float cx, out float cz, out float fade);
                b.V += PhysicsEnv.TornadoAccel(cx, cz, fade, env.Tornado, b.X, mass) * dt;
            }
        }

        static void Apply(Body a, Body? b, Vector3 j, Vector3 ra, Vector3 rb)
        {
            if (a.Dynamic) { a.V += j * a.InvMass; a.W += a.ApplyInvInertia(Vector3.Cross(ra, j)); }
            if (b != null && b.Dynamic) { b.V -= j * b.InvMass; b.W -= b.ApplyInvInertia(Vector3.Cross(rb, j)); }
        }

        // ── cloth (position based dynamics) ──
        sealed class Cloth
        {
            public string Id = "";
            public PhysicsSettings S = null!;
            public Vector3[] X = null!, Prev = null!, V = null!;
            public float[] W = null!;               // inverse mass (0 = pinned)
            public int[] E0 = null!, E1 = null!;    // stretch constraints
            public float[] L = null!;
            public int[] B0 = null!, B1 = null!;    // bend constraints (across shared edges)
            public float[] BL = null!;
            public Vector3 P, Scale;
            public Quaternion Q;
            public ClothCache Cache = new();
        }

        // Welds split vertices, subdivides (1 -> 4 triangles) up to the target resolution.
        static (List<Vector3> verts, List<int> tris, List<float>? uv) ClothMesh(EditableMesh mesh, int target)
        {
            var verts = new List<Vector3>();
            var weld = new Dictionary<(long, long, long), int>();
            var map = new int[mesh.VertCount];
            for (int i = 0; i < mesh.VertCount; i++)
            {
                var v = new Vector3(mesh.Verts[i * 3], mesh.Verts[i * 3 + 1], mesh.Verts[i * 3 + 2]);
                var key = ((long)MathF.Round(v.X * 1e4f), (long)MathF.Round(v.Y * 1e4f), (long)MathF.Round(v.Z * 1e4f));
                if (!weld.TryGetValue(key, out int id)) { id = verts.Count; verts.Add(v); weld[key] = id; }
                map[i] = id;
            }
            var tris = mesh.Faces.Select(f => map[f]).ToList();
            List<float>? uv = mesh.CornerUV != null && mesh.CornerUV.Length == mesh.Faces.Length * 2 ? mesh.CornerUV.ToList() : null;
            for (int level = 0; level < 6 && verts.Count * 4 <= target * 1.6f; level++)
            {
                var mid = new Dictionary<(int, int), int>();
                int Mid(int a, int b)
                {
                    var k = a < b ? (a, b) : (b, a);
                    if (!mid.TryGetValue(k, out int m)) { m = verts.Count; verts.Add((verts[a] + verts[b]) * 0.5f); mid[k] = m; }
                    return m;
                }
                var nt = new List<int>(tris.Count * 4);
                var nuv = uv != null ? new List<float>(uv.Count * 4) : null;
                for (int t = 0; t + 2 < tris.Count; t += 3)
                {
                    int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                    int ab = Mid(a, b), bc = Mid(b, c), ca = Mid(c, a);
                    nt.AddRange(new[] { a, ab, ca, ab, b, bc, ca, bc, c, ab, bc, ca });
                    if (uv != null && nuv != null)
                    {
                        var ua = new Vector2(uv[t * 2], uv[t * 2 + 1]); var ub = new Vector2(uv[t * 2 + 2], uv[t * 2 + 3]); var uc = new Vector2(uv[t * 2 + 4], uv[t * 2 + 5]);
                        Vector2 uab = (ua + ub) * 0.5f, ubc = (ub + uc) * 0.5f, uca = (uc + ua) * 0.5f;
                        foreach (var p in new[] { ua, uab, uca, uab, ub, ubc, uca, ubc, uc, uab, ubc, uca }) { nuv.Add(p.X); nuv.Add(p.Y); }
                    }
                }
                tris = nt; uv = nuv;
            }
            return (verts, tris, uv);
        }

        static Cloth MakeCloth(PhysicsBodyInput inp)
        {
            var t = inp.Transform;
            var c = new Cloth
            {
                Id = inp.Id, S = inp.S, P = new Vector3(t[0], t[1], t[2]), Q = PhysicsMath.FromEuler(t[3], t[4], t[5]), Scale = new Vector3(t[6], t[7], t[8]),
            };
            var (lv, tris, uv) = ClothMesh(inp.Mesh, Math.Clamp(inp.S.Resolution, 50, 20000));
            int n = lv.Count;
            c.X = new Vector3[n]; c.V = new Vector3[n]; c.W = new float[n];
            for (int i = 0; i < n; i++) { c.X[i] = c.P + Vector3.Transform(lv[i] * 0.5f * c.Scale, c.Q); c.W[i] = 1; }
            c.Prev = (Vector3[])c.X.Clone();
            c.Cache.Faces = tris.ToArray();
            c.Cache.CornerUV = uv?.ToArray();

            // constraints: every triangle edge, plus the far corners of the two triangles sharing an edge
            var edges = new Dictionary<(int, int), int>();   // edge -> opposite corner of its first triangle
            var bend = new HashSet<(int, int)>();
            for (int k = 0; k + 2 < tris.Count; k += 3)
                for (int e = 0; e < 3; e++)
                {
                    int a = tris[k + e], b = tris[k + (e + 1) % 3], o = tris[k + (e + 2) % 3];
                    var key = a < b ? (a, b) : (b, a);
                    if (edges.TryGetValue(key, out int o2)) { if (o2 != o) bend.Add(o < o2 ? (o, o2) : (o2, o)); }
                    else edges[key] = o;
                }
            c.E0 = edges.Keys.Select(k => k.Item1).ToArray(); c.E1 = edges.Keys.Select(k => k.Item2).ToArray();
            c.L = c.E0.Select((a, i) => Vector3.Distance(c.X[a], c.X[c.E1[i]])).ToArray();
            c.B0 = bend.Select(k => k.Item1).ToArray(); c.B1 = bend.Select(k => k.Item2).ToArray();
            c.BL = c.B0.Select((a, i) => Vector3.Distance(c.X[a], c.X[c.B1[i]])).ToArray();

            // pins
            if (inp.S.Pin != "None" && n > 0)
            {
                // "top" is the highest edge; for a sheet lying flat it's the far (-Z) edge
                float ySpan = c.X.Max(p => p.Y) - c.X.Min(p => p.Y);
                float xzSpan = MathF.Max(c.X.Max(p => p.X) - c.X.Min(p => p.X), c.X.Max(p => p.Z) - c.X.Min(p => p.Z));
                bool flat = ySpan < xzSpan * 0.05f;
                float H(Vector3 p) => flat ? -p.Z : p.Y;
                float maxY = c.X.Max(H), minY = c.X.Min(H);
                float eps = MathF.Max((maxY - minY) * 0.02f, 1e-3f);
                switch (inp.S.Pin)
                {
                    case "Top":
                        for (int i = 0; i < n; i++) if (H(c.X[i]) >= maxY - eps) c.W[i] = 0;
                        break;
                    case "Top Corners":
                    {
                        var top = Enumerable.Range(0, n).Where(i => H(c.X[i]) >= maxY - eps).ToList();
                        // the two top vertices furthest apart
                        int bi = -1, bj = -1; float best = -1;
                        foreach (int i in top) foreach (int j in top)
                            { float d = Vector3.DistanceSquared(c.X[i], c.X[j]); if (d > best) { best = d; bi = i; bj = j; } }
                        if (bi >= 0) { c.W[bi] = 0; c.W[bj] = 0; }
                        break;
                    }
                    case "Selected" when inp.PinSelection != null && inp.CageVerts != null:
                    {
                        float diag = 0;
                        for (int i = 0; i < n; i++) diag = MathF.Max(diag, lv[i].Length());
                        float tol = MathF.Max(diag * 0.02f, 1e-3f);
                        for (int s = 0; s < inp.PinSelection.Length; s++)
                        {
                            if (inp.PinSelection[s] == 0 || s * 3 + 2 >= inp.CageVerts.Length) continue;
                            var cv = new Vector3(inp.CageVerts[s * 3], inp.CageVerts[s * 3 + 1], inp.CageVerts[s * 3 + 2]);
                            for (int i = 0; i < n; i++) if (Vector3.Distance(lv[i], cv) <= tol) c.W[i] = 0;
                        }
                        break;
                    }
                }
            }
            return c;
        }

        static void ClothCollide(Cloth c, List<Body> colliders, PhysicsScene sc)
        {
            float th = MathF.Max(c.S.Thickness, 0.001f);
            float fr = Math.Clamp(c.S.Friction, 0, 1);
            for (int i = 0; i < c.X.Length; i++)
            {
                if (c.W[i] == 0) continue;
                ref var x = ref c.X[i];
                bool hit = false; Vector3 n = default;
                if (sc.GroundPlane && x.Y < sc.GroundHeight + th) { x.Y = sc.GroundHeight + th; hit = true; n = Vector3.UnitY; }
                foreach (var b in colliders)
                {
                    if (Vector3.DistanceSquared(x, b.X) > (b.Radius + th) * (b.Radius + th)) continue;
                    if (b.IsSphere)
                    {
                        var d = x - b.X; float len = d.Length();
                        if (len < b.Radius + th && len > 1e-6f) { n = d / len; x = b.X + n * (b.Radius + th); hit = true; }
                    }
                    else
                    {
                        var q = ClosestOnBox(b, x);
                        var d = x - q; float len = d.Length();
                        if (len > 1e-6f) { if (len < th) { n = d / len; x = q + n * th; hit = true; } }
                        else if (PointInBox(b, x, out n, out float depth)) { x += n * (depth + th); hit = true; }
                    }
                }
                if (hit && fr > 0)
                {
                    // friction: remove part of the tangential motion this step
                    var mv = x - c.Prev[i];
                    var tan = mv - n * Vector3.Dot(mv, n);
                    x -= tan * fr;
                }
            }
        }

        static void ClothStep(Cloth c, List<Body> colliders, PhysicsScene sc, float dt)
        {
            var g = new Vector3(0, sc.Gravity, 0);
            var wind = sc.Wind;
            float drag = Math.Clamp(c.S.AirDamping, 0, 1);
            int n = c.X.Length;
            for (int i = 0; i < n; i++)
            {
                c.Prev[i] = c.X[i];
                if (c.W[i] == 0) continue;
                var v = c.V[i] + g * dt;
                if (wind != Vector3.Zero) v += (wind - v) * MathF.Min(1f, 0.6f * dt * 4f);   // pushed towards the wind speed
                v *= 1f - drag;
                c.V[i] = v;
                c.X[i] += v * dt;
            }
            int iters = Math.Clamp(c.S.Quality, 1, 50);
            float ks = 1 - MathF.Pow(1 - Math.Clamp(c.S.Stiffness, 0.01f, 1f), 1f / iters);
            float kb = 1 - MathF.Pow(1 - Math.Clamp(c.S.Bending, 0f, 0.999f), 1f / iters);
            for (int it = 0; it < iters; it++)
            {
                Project(c, c.E0, c.E1, c.L, ks);
                if (kb > 0) Project(c, c.B0, c.B1, c.BL, kb);
                ClothCollide(c, colliders, sc);
            }
            float inv = 1f / dt;
            for (int i = 0; i < n; i++) c.V[i] = c.W[i] == 0 ? Vector3.Zero : (c.X[i] - c.Prev[i]) * inv;
        }

        static void Project(Cloth c, int[] e0, int[] e1, float[] rest, float k)
        {
            var x = c.X; var w = c.W;
            for (int i = 0; i < e0.Length; i++)
            {
                int a = e0[i], b = e1[i];
                float ws = w[a] + w[b];
                if (ws == 0) continue;
                var d = x[b] - x[a];
                float len = d.Length();
                if (len < 1e-9f) continue;
                var corr = d * ((len - rest[i]) / (len * ws) * k);
                x[a] += corr * w[a];
                x[b] -= corr * w[b];
            }
        }

        static float[] ClothLocal(Cloth c)
        {
            var inv = Quaternion.Conjugate(c.Q);
            var s = new Vector3(c.Scale.X == 0 ? 1 : 2f / c.Scale.X, c.Scale.Y == 0 ? 1 : 2f / c.Scale.Y, c.Scale.Z == 0 ? 1 : 2f / c.Scale.Z);
            var r = new float[c.X.Length * 3];
            for (int i = 0; i < c.X.Length; i++)
            {
                var l = Vector3.Transform(c.X[i] - c.P, inv) * s;
                r[i * 3] = l.X; r[i * 3 + 1] = l.Y; r[i * 3 + 2] = l.Z;
            }
            return r;
        }

        // ── bake ──
        public static PhysicsCache Bake(IList<PhysicsBodyInput> inputs, PhysicsScene sc, int start, int end, float fps,
                                        Action<float>? progress = null, CancellationToken ct = default)
        {
            var cache = new PhysicsCache { Start = start, End = Math.Max(start, end) };
            var bodies = new List<Body>();
            var cloths = new List<Cloth>();
            foreach (var inp in inputs)
            {
                cache.InitialTransforms[inp.Id] = (float[])inp.Transform.Clone();
                if (inp.S.Type == PhysicsSettings.Cloth) cloths.Add(MakeCloth(inp));
                else if (inp.S.IsCollider)
                {
                    var b = MakeBody(inp);
                    if (inp.S.Type == PhysicsSettings.Collision) b.S = inp.S;
                    bodies.Add(b);
                }
            }
            var dynamic = bodies.Where(b => b.Dynamic).ToList();
            foreach (var b in dynamic) cache.Transforms[b.Id] = new List<float[]> { b.ToTransform() };
            foreach (var c in cloths) { c.Cache.Frames.Add(ClothLocal(c)); cache.Cloth[c.Id] = c.Cache; }

            int steps = Math.Clamp(sc.Substeps, 1, 100);
            float dt = 1f / MathF.Max(fps, 1f) / steps;
            int clothSteps = Math.Max(1, steps / 2);
            float clothDt = 1f / MathF.Max(fps, 1f) / clothSteps;
            var g = new Vector3(0, sc.Gravity, 0);
            var env = sc.Env is { Any: true } ? sc.Env : null;
            var contacts = new List<Contact>();
            int frames = cache.FrameCount;
            for (int f = 1; f < frames; f++)
            {
                ct.ThrowIfCancellationRequested();
                // kinematic (animated) colliders move to this frame, with the velocity that implies
                foreach (var b in bodies)
                {
                    if (b.Dynamic || b.Kinematic == null || !b.S.Animated) continue;
                    var t = b.Kinematic[Math.Min(f, b.Kinematic.Length - 1)];
                    var before = b.X;
                    b.SetFromTransform(t);
                    b.V = (b.X - before) * MathF.Max(fps, 1f);
                }
                for (int s = 0; s < steps; s++)
                {
                    foreach (var b in dynamic)
                    {
                        b.V += g * dt;
                        b.V *= 1f - Math.Clamp(b.S.LinearDamping, 0, 1) * dt;
                        b.W *= 1f - Math.Clamp(b.S.AngularDamping, 0, 1) * dt;
                        if (env != null) ApplyEnv(b, env, ((f - 1) * steps + s) * dt, dt, sc.Gravity);
                    }
                    contacts.Clear();
                    for (int i = 0; i < dynamic.Count; i++)
                    {
                        var a = dynamic[i];
                        if (sc.GroundPlane) CollideGround(a, sc.GroundHeight, contacts);
                        foreach (var b in bodies)
                        {
                            if (b == a || (b.Dynamic && bodies.IndexOf(b) < bodies.IndexOf(a))) continue;   // each dynamic pair once
                            Collide(a, b, contacts);
                        }
                    }
                    if (contacts.Count > 0) SolveContacts(contacts, Math.Clamp(sc.SolverIterations, 1, 100), dt, env?.FrictionScale ?? 1f);
                    foreach (var b in dynamic)
                    {
                        b.X += b.V * dt;
                        var w = b.W;
                        if (w.LengthSquared() > 1e-12f)
                        {
                            var dq = new Quaternion(w * (0.5f * dt), 0) * b.Q;
                            b.Q = Quaternion.Normalize(new Quaternion(b.Q.X + dq.X, b.Q.Y + dq.Y, b.Q.Z + dq.Z, b.Q.W + dq.W));
                        }
                    }
                    // cloth runs at a coarser step (about half the rigid steps) to stay fast
                    if (cloths.Count > 0 && (s + 1) * clothSteps / steps != s * clothSteps / steps)
                        foreach (var c in cloths) ClothStep(c, bodies, sc, clothDt);
                }
                foreach (var b in dynamic) cache.Transforms[b.Id].Add(b.ToTransform());
                foreach (var c in cloths) c.Cache.Frames.Add(ClothLocal(c));
                progress?.Invoke(f / (float)(frames - 1));
            }
            return cache;
        }
    }
}
