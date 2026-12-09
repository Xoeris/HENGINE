using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Armature for a mesh object (Blender's armature + Armature modifier, folded into the object):
    //  * bones with a rest head / tail in object space (the mesh's cage units), parented into a tree;
    //    like Blender, a bone's local Y axis runs from head to tail
    //  * a pose: per bone location / rotation (XYZ Euler, degrees) / scale in the bone's own rest frame,
    //    plus an optional IK constraint (target point + chain length), solved with CCD
    //  * vertex groups: one weight per cage vertex per bone ("Automatic Weights" or painted)
    // Skinning is linear blend skinning with the 4 strongest influences, done in the viewport DLL.

    public sealed class Bone
    {
        public string Name { get; set; } = "Bone";
        public int Parent { get; set; } = -1;
        public float[] Head { get; set; } = { 0, 0, 0 };
        public float[] Tail { get; set; } = { 0, 1, 0 };
        public bool IK { get; set; }
        public int IKChain { get; set; } = 2;
        public float[] IKTarget { get; set; } = { 0, 0, 0 };   // object space

        public Vector3 H => new(Head[0], Head[1], Head[2]);
        public Vector3 T => new(Tail[0], Tail[1], Tail[2]);
        public Bone Clone() => new() { Name = Name, Parent = Parent, Head = (float[])Head.Clone(), Tail = (float[])Tail.Clone(), IK = IK, IKChain = IKChain, IKTarget = (float[])IKTarget.Clone() };
    }

    public sealed class BonePose
    {
        public float[] Loc { get; set; } = { 0, 0, 0 };
        public float[] Rot { get; set; } = { 0, 0, 0 };     // degrees, XYZ Euler
        public float[] Scale { get; set; } = { 1, 1, 1 };
        public BonePose Clone() => new() { Loc = (float[])Loc.Clone(), Rot = (float[])Rot.Clone(), Scale = (float[])Scale.Clone() };
    }

    public sealed class RigData
    {
        public List<Bone> Bones { get; set; } = new();
        public Dictionary<string, BonePose> Pose { get; set; } = new();
        public Dictionary<string, float[]> Weights { get; set; } = new();   // bone name -> weight per cage vertex
        public int Active { get; set; }

        public RigData Clone() => new()
        {
            Bones = Bones.Select(b => b.Clone()).ToList(),
            Pose = Pose.ToDictionary(kv => kv.Key, kv => kv.Value.Clone()),
            Weights = Weights.ToDictionary(kv => kv.Key, kv => (float[])kv.Value.Clone()),
            Active = Active,
        };

        public BonePose PoseOf(string bone) => Pose.TryGetValue(bone, out var p) ? p : Pose[bone] = new BonePose();
        public Bone? ActiveBone => Active >= 0 && Active < Bones.Count ? Bones[Active] : null;

        public string UniqueBoneName(string baseName)
        {
            var taken = new HashSet<string>(Bones.Select(b => b.Name));
            return SceneObject.UniqueName(baseName, taken);
        }

        public void Validate(int cageVerts)
        {
            for (int i = 0; i < Bones.Count; i++)
            {
                var b = Bones[i];
                if (b.Parent >= i) throw new FormatException($"bone '{b.Name}': parent must come before the bone");
                if (b.Head is not { Length: 3 } || b.Tail is not { Length: 3 } || b.IKTarget is not { Length: 3 }) throw new FormatException($"bone '{b.Name}': bad head / tail");
            }
            if (Bones.Select(b => b.Name).Distinct().Count() != Bones.Count) throw new FormatException("duplicate bone names");
            foreach (var (name, w) in Weights.ToList())
                if (w.Length != cageVerts) Weights.Remove(name);   // the mesh changed since: re-weight
        }

        // ── rest frames ──
        // Row-vector matrices (p' = p * M), like System.Numerics.
        public static Matrix4x4 RestFrame(Bone b)
        {
            Vector3 y = b.T - b.H;
            float len = y.Length();
            y = len > 1e-6f ? y / len : Vector3.UnitY;
            Vector3 up = MathF.Abs(y.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitZ;
            Vector3 x = Vector3.Normalize(Vector3.Cross(y, up));
            Vector3 z = Vector3.Cross(x, y);
            return new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, b.H.X, b.H.Y, b.H.Z, 1);
        }

        static Matrix4x4 Delta(BonePose p)
        {
            var r = Matrix4x4.CreateRotationX(p.Rot[0] * MathF.PI / 180) * Matrix4x4.CreateRotationY(p.Rot[1] * MathF.PI / 180) * Matrix4x4.CreateRotationZ(p.Rot[2] * MathF.PI / 180);
            return Matrix4x4.CreateScale(p.Scale[0], p.Scale[1], p.Scale[2]) * r * Matrix4x4.CreateTranslation(p.Loc[0], p.Loc[1], p.Loc[2]);
        }

        // World (object space) matrix of every bone for the current pose, IK applied.
        public Matrix4x4[] PoseMatrices()
        {
            int n = Bones.Count;
            var rest = Bones.Select(RestFrame).ToArray();
            var restLocal = new Matrix4x4[n];
            for (int i = 0; i < n; i++)
            {
                int p = Bones[i].Parent;
                restLocal[i] = p >= 0 && Matrix4x4.Invert(rest[p], out var ip) ? rest[i] * ip : rest[i];
            }
            var delta = Bones.Select(b => Delta(PoseOf(b.Name))).ToArray();
            Matrix4x4[] Fk()
            {
                var w = new Matrix4x4[n];
                for (int i = 0; i < n; i++)
                {
                    int p = Bones[i].Parent;
                    w[i] = p >= 0 ? delta[i] * restLocal[i] * w[p] : delta[i] * restLocal[i];
                }
                return w;
            }
            var world = Fk();

            // IK (CCD): rotate each joint of the chain so the IK bone's tail reaches the target
            for (int ik = 0; ik < n; ik++)
            {
                var b = Bones[ik];
                if (!b.IK) continue;
                var target = new Vector3(b.IKTarget[0], b.IKTarget[1], b.IKTarget[2]);
                var chain = new List<int>();
                for (int j = ik; j >= 0 && chain.Count < Math.Max(1, b.IKChain); j = Bones[j].Parent) chain.Add(j);
                float boneLen = (b.T - b.H).Length();
                for (int iter = 0; iter < 16; iter++)
                {
                    foreach (int j in chain)
                    {
                        Vector3 tip = Vector3.Transform(new Vector3(0, boneLen, 0), world[ik]);
                        if ((tip - target).LengthSquared() < 1e-8f) break;
                        Vector3 joint = world[j].Translation;
                        Vector3 a = tip - joint, c = target - joint;
                        if (a.LengthSquared() < 1e-10f || c.LengthSquared() < 1e-10f) continue;
                        a = Vector3.Normalize(a); c = Vector3.Normalize(c);
                        float cos = Math.Clamp(Vector3.Dot(a, c), -1, 1);
                        if (cos > 0.99999f) continue;
                        Vector3 axis = Vector3.Cross(a, c);
                        if (axis.LengthSquared() < 1e-12f) continue;
                        var q = Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(cos));
                        // rotate joint j about its head in world space, expressed as a change of its local delta
                        var about = Matrix4x4.CreateTranslation(-joint) * q * Matrix4x4.CreateTranslation(joint);
                        int p = Bones[j].Parent;
                        var parentPart = p >= 0 ? restLocal[j] * world[p] : restLocal[j];
                        if (Matrix4x4.Invert(parentPart, out var inv)) delta[j] = delta[j] * parentPart * about * inv;
                        world = Fk();
                    }
                }
            }
            return world;
        }

        // Skin matrices (rest -> posed) per bone, in the viewport's half-scale local space.
        public float[] SkinMatrices()
        {
            var world = PoseMatrices();
            var outM = new float[Bones.Count * 16];
            var s2 = Matrix4x4.CreateScale(2f); var s05 = Matrix4x4.CreateScale(0.5f);
            for (int i = 0; i < Bones.Count; i++)
            {
                Matrix4x4.Invert(RestFrame(Bones[i]), out var invRest);
                var m = s2 * invRest * world[i] * s05;
                float[] a = { m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44 };
                Array.Copy(a, 0, outM, i * 16, 16);
            }
            return outM;
        }

        // Posed bone segments for the overlay (half-scale local space).
        public float[] BoneSegments(bool posed)
        {
            var world = posed ? PoseMatrices() : Bones.Select(RestFrame).ToArray();
            var s = new float[Bones.Count * 6];
            for (int i = 0; i < Bones.Count; i++)
            {
                float len = (Bones[i].T - Bones[i].H).Length();
                var h = Vector3.Transform(Vector3.Zero, world[i]) * 0.5f;
                var t = Vector3.Transform(new Vector3(0, len, 0), world[i]) * 0.5f;
                s[i * 6] = h.X; s[i * 6 + 1] = h.Y; s[i * 6 + 2] = h.Z; s[i * 6 + 3] = t.X; s[i * 6 + 4] = t.Y; s[i * 6 + 5] = t.Z;
            }
            return s;
        }

        // ── weights ──
        static float DistToSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float t = ab.LengthSquared() > 1e-12f ? Math.Clamp(Vector3.Dot(p - a, ab) / ab.LengthSquared(), 0, 1) : 0;
            return Vector3.Distance(p, a + ab * t);
        }

        // "With Automatic Weights" (distance based): each vertex follows its nearest bones, falling off with
        // distance, at most 4 bones, normalized.
        public void AutomaticWeights(PolyData cage)
        {
            int vc = cage.VertCount;
            Weights = Bones.ToDictionary(b => b.Name, _ => new float[vc]);
            for (int v = 0; v < vc; v++)
            {
                var p = new Vector3(cage.Verts[v * 3], cage.Verts[v * 3 + 1], cage.Verts[v * 3 + 2]);
                var d = Bones.Select((b, i) => (i, dist: DistToSegment(p, b.H, b.T))).OrderBy(x => x.dist).Take(4).ToList();
                float dmin = d[0].dist + 1e-4f;
                var w = d.Select(x => (x.i, w: 1f / MathF.Pow((x.dist + 1e-4f) / dmin, 4))).Where(x => x.w > 0.02f).ToList();
                float sum = w.Sum(x => x.w);
                foreach (var (i, wi) in w) Weights[Bones[i].Name][v] = wi / sum;
            }
        }

        public void NormalizeWeights(int vc)
        {
            foreach (var b in Bones) if (!Weights.ContainsKey(b.Name)) Weights[b.Name] = new float[vc];
            for (int v = 0; v < vc; v++)
            {
                float sum = Bones.Sum(b => Weights[b.Name][v]);
                if (sum > 1e-6f) foreach (var b in Bones) Weights[b.Name][v] /= sum;
            }
        }

        // 4 strongest influences per vertex of `mesh` (cage-space positions). When the mesh isn't the cage
        // (modifiers), each vertex takes the influences of the nearest cage vertex.
        public (int[] idx, float[] w) SkinBuffers(PolyData cage, float[] meshVerts)
        {
            int cv = cage.VertCount, mv = meshVerts.Length / 3;
            var boneW = Bones.Select(b => Weights.TryGetValue(b.Name, out var w) && w.Length == cv ? w : new float[cv]).ToArray();
            int[] map;
            if (mv == cv && Enumerable.Range(0, Math.Min(cv * 3, 30)).All(i => MathF.Abs(meshVerts[i] - cage.Verts[i]) < 1e-5f)) map = Enumerable.Range(0, cv).ToArray();
            else map = NearestCageVertex(cage, meshVerts);
            var idx = new int[mv * 4]; var wts = new float[mv * 4];
            Array.Fill(idx, -1);
            for (int v = 0; v < mv; v++)
            {
                int c = map[v];
                var best = Enumerable.Range(0, Bones.Count).Select(b => (b, w: c >= 0 ? boneW[b][c] : 0)).Where(x => x.w > 1e-4f).OrderByDescending(x => x.w).Take(4).ToList();
                float sum = best.Sum(x => x.w);
                for (int k = 0; k < best.Count; k++) { idx[v * 4 + k] = best[k].b; wts[v * 4 + k] = best[k].w / sum; }
            }
            return (idx, wts);
        }

        static int[] NearestCageVertex(PolyData cage, float[] meshVerts)
        {
            int cv = cage.VertCount, mv = meshVerts.Length / 3;
            var (lo, hi) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
            for (int i = 0; i < cv; i++) { var p = new Vector3(cage.Verts[i * 3], cage.Verts[i * 3 + 1], cage.Verts[i * 3 + 2]); lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p); }
            float cell = MathF.Max(MathF.Max(hi.X - lo.X, hi.Y - lo.Y), MathF.Max(hi.Z - lo.Z, 1e-3f)) / MathF.Max(1, MathF.Cbrt(cv));
            var grid = new Dictionary<(int, int, int), List<int>>();
            (int, int, int) Key(Vector3 p) => ((int)MathF.Floor((p.X - lo.X) / cell), (int)MathF.Floor((p.Y - lo.Y) / cell), (int)MathF.Floor((p.Z - lo.Z) / cell));
            for (int i = 0; i < cv; i++)
            {
                var k = Key(new Vector3(cage.Verts[i * 3], cage.Verts[i * 3 + 1], cage.Verts[i * 3 + 2]));
                if (!grid.TryGetValue(k, out var l)) grid[k] = l = new List<int>();
                l.Add(i);
            }
            var map = new int[mv];
            for (int v = 0; v < mv; v++)
            {
                var p = new Vector3(meshVerts[v * 3], meshVerts[v * 3 + 1], meshVerts[v * 3 + 2]);
                var (kx, ky, kz) = Key(p);
                int best = -1; float bd = float.MaxValue;
                for (int r = 0; r < 64 && best < 0; r++)
                {
                    for (int dx = -r; dx <= r; dx++)
                        for (int dy = -r; dy <= r; dy++)
                            for (int dz = -r; dz <= r; dz++)
                            {
                                if (Math.Max(Math.Abs(dx), Math.Max(Math.Abs(dy), Math.Abs(dz))) != r) continue;
                                if (!grid.TryGetValue((kx + dx, ky + dy, kz + dz), out var l)) continue;
                                foreach (int i in l)
                                {
                                    float d = Vector3.DistanceSquared(p, new Vector3(cage.Verts[i * 3], cage.Verts[i * 3 + 1], cage.Verts[i * 3 + 2]));
                                    if (d < bd) { bd = d; best = i; }
                                }
                            }
                }
                map[v] = best;
            }
            return map;
        }
    }
}
