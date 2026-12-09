using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Blender-style particle system on a mesh object: a fixed number of particles is born evenly over the
    // emission frame range from the object's faces / vertices / volume, then moves under velocity, gravity,
    // drag, turbulence, vortex and wind, bouncing off the ground. Everything is seeded, so frame N always
    // looks the same (scrubbing backwards re-simulates from the start).
    public sealed class ParticleSystemSettings
    {
        public bool Enabled { get; set; }
        public int Count { get; set; } = 1000;
        public int FrameStart { get; set; } = 1;
        public int FrameEnd { get; set; } = 200;
        public float Lifetime { get; set; } = 50;          // frames
        public float LifetimeRandom { get; set; } = 0.2f;  // 0..1
        public string EmitFrom { get; set; } = "Faces";    // Faces | Verts | Volume
        public float NormalVelocity { get; set; } = 1f;
        public float RandomVelocity { get; set; } = 0.3f;
        public float[] Velocity { get; set; } = { 0, 0, 0 };   // extra constant start velocity (world)
        public float GravityFactor { get; set; } = 1f;
        public float Drag { get; set; } = 0.05f;
        public float Turbulence { get; set; } = 0f;
        public float TurbulenceScale { get; set; } = 1.5f;
        public float Vortex { get; set; } = 0f;            // swirl around the emitter's Y axis
        public float Size { get; set; } = 0.05f;
        public float SizeRandom { get; set; } = 0.3f;
        public float SizeEnd { get; set; } = 1f;            // size multiplier at death
        public string ColorStart { get; set; } = "#FFD070FF";
        public string ColorEnd { get; set; } = "#FF300000";
        public bool Additive { get; set; } = true;
        public bool Collide { get; set; } = true;          // bounce on the ground plane
        public float Bounce { get; set; } = 0.3f;
        public bool UseWind { get; set; } = true;          // scene wind (PHYSICS card)
        public int Seed { get; set; } = 1;

        public ParticleSystemSettings Clone()
        {
            var c = (ParticleSystemSettings)MemberwiseClone();
            c.Velocity = (float[])Velocity.Clone();
            return c;
        }

        public static Vector4 ParseColor(string s, Vector4 fallback)
        {
            s = (s ?? "").Trim().TrimStart('#');
            if (s.Length is not (6 or 8) || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v)) return fallback;
            if (s.Length == 6) v = (v << 8) | 0xFF;
            return new Vector4((v >> 24 & 255) / 255f, (v >> 16 & 255) / 255f, (v >> 8 & 255) / 255f, (v & 255) / 255f);
        }
    }

    public sealed class ParticleSimulator
    {
        struct P { public Vector3 X, V; public float Born, Life, Size; public bool Alive; }

        readonly ParticleSystemSettings _s;
        readonly Func<float, float[]> _transformAt;   // emitter transform at a frame
        readonly EditableMesh _mesh;
        readonly PhysicsScene _scene;
        readonly float _fps;
        readonly P[] _p;
        readonly float[] _triCdf;
        float _frame;
        int _nextBorn;

        public string Key { get; }   // settings + inputs this state was built from
        public float Frame => _frame;

        public ParticleSimulator(ParticleSystemSettings s, EditableMesh mesh, Func<float, float[]> transformAt, PhysicsScene scene, float fps, string key)
        {
            _s = s.Clone(); _mesh = mesh; _transformAt = transformAt; _scene = scene.Clone(); _fps = MathF.Max(fps, 1); Key = key;
            _p = new P[Math.Clamp(s.Count, 0, 100000)];
            // cumulative triangle areas for area-weighted emission
            int tc = mesh.FaceCount;
            _triCdf = new float[tc];
            float acc = 0;
            for (int t = 0; t < tc; t++)
            {
                var (a, b, c) = Tri(t);
                acc += Vector3.Cross(b - a, c - a).Length() * 0.5f;
                _triCdf[t] = acc;
            }
            Reset();
        }

        Vector3 V(int i) => new(_mesh.Verts[i * 3], _mesh.Verts[i * 3 + 1], _mesh.Verts[i * 3 + 2]);
        (Vector3, Vector3, Vector3) Tri(int t) => (V(_mesh.Faces[t * 3]), V(_mesh.Faces[t * 3 + 1]), V(_mesh.Faces[t * 3 + 2]));

        void Reset()
        {
            for (int i = 0; i < _p.Length; i++) _p[i] = default;
            _nextBorn = 0;
            _frame = _s.FrameStart - 1;
        }

        // deterministic per-particle random numbers
        static float Hash(int i, int k, int seed)
        {
            uint h = (uint)(i * 73856093) ^ (uint)(k * 19349663) ^ (uint)(seed * 83492791) ^ 0x9E3779B9u;
            h ^= h >> 16; h *= 0x7FEB352Du; h ^= h >> 15; h *= 0x846CA68Bu; h ^= h >> 16;
            return (h >> 8) * (1f / 16777216f);
        }

        float BirthFrame(int i)
        {
            float span = MathF.Max(0, _s.FrameEnd - _s.FrameStart);
            return _p.Length <= 1 ? _s.FrameStart : _s.FrameStart + span * i / (_p.Length - 1f);
        }

        void Emit(int i, float frame)
        {
            var t = _transformAt(frame);
            var q = PhysicsMath.FromEuler(t[3], t[4], t[5]);
            var pos = new Vector3(t[0], t[1], t[2]);
            var scale = new Vector3(t[6], t[7], t[8]) * 0.5f;   // viewport half scale
            Vector3 local, normal;
            int seed = _s.Seed;
            if (_triCdf.Length == 0) { local = Vector3.Zero; normal = Vector3.UnitY; }
            else if (_s.EmitFrom == "Verts")
            {
                int vi = Math.Min((int)(Hash(i, 1, seed) * _mesh.VertCount), _mesh.VertCount - 1);
                local = V(vi);
                normal = local.LengthSquared() > 1e-8f ? Vector3.Normalize(local) : Vector3.UnitY;
            }
            else
            {
                float r = Hash(i, 1, seed) * _triCdf[^1];
                int tri = Array.BinarySearch(_triCdf, r);
                if (tri < 0) tri = ~tri;
                tri = Math.Min(tri, _triCdf.Length - 1);
                var (a, b, c) = Tri(tri);
                float u = Hash(i, 2, seed), v = Hash(i, 3, seed);
                if (u + v > 1) { u = 1 - u; v = 1 - v; }
                local = a + (b - a) * u + (c - a) * v;
                var n = Vector3.Cross(b - a, c - a);
                normal = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitY;
                if (_s.EmitFrom == "Volume") { local *= Hash(i, 4, seed); }
            }
            var wn = Vector3.Transform(normal / Vector3.Max(scale, new Vector3(1e-4f)), q);
            wn = wn.LengthSquared() > 1e-12f ? Vector3.Normalize(wn) : Vector3.UnitY;
            var rnd = new Vector3(Hash(i, 5, seed) * 2 - 1, Hash(i, 6, seed) * 2 - 1, Hash(i, 7, seed) * 2 - 1);
            ref var p = ref _p[i];
            p.X = pos + Vector3.Transform(local * scale, q);
            p.V = wn * _s.NormalVelocity + rnd * _s.RandomVelocity + new Vector3(_s.Velocity[0], _s.Velocity[1], _s.Velocity[2]);
            p.Born = BirthFrame(i);
            p.Life = MathF.Max(1, _s.Lifetime * (1 - _s.LifetimeRandom * Hash(i, 8, seed)));
            p.Size = _s.Size * (1 - _s.SizeRandom * Hash(i, 9, seed));
            p.Alive = true;
        }

        // Advances to `frame` (restarting when it's earlier than the current state).
        public void SimulateTo(float frame)
        {
            frame = MathF.Round(frame);
            if (frame < _frame) Reset();
            const int sub = 2;
            float dt = 1f / _fps / sub;
            var g = new Vector3(0, _scene.Gravity * _s.GravityFactor, 0);
            var wind = _s.UseWind ? _scene.Wind : Vector3.Zero;
            while (_frame < frame)
            {
                float f0 = _frame;
                _frame += 1;
                // births during this frame (they start partway through it, so emission is smooth)
                while (_nextBorn < _p.Length && BirthFrame(_nextBorn) <= _frame)
                {
                    Emit(_nextBorn, MathF.Max(f0, BirthFrame(_nextBorn)));
                    _nextBorn++;
                }
                var center = _transformAt(_frame);
                var c = new Vector3(center[0], center[1], center[2]);
                for (int s = 0; s < sub; s++)
                {
                    float tNow = (f0 + (s + 1f) / sub) / _fps;
                    for (int i = 0; i < _nextBorn; i++)
                    {
                        ref var p = ref _p[i];
                        if (!p.Alive) continue;
                        if (f0 + (s + 1f) / sub - p.Born > p.Life) { p.Alive = false; continue; }
                        var a = g;
                        if (_s.Turbulence != 0)
                        {
                            float k = _s.TurbulenceScale;
                            var x = p.X * k;
                            a += new Vector3(MathF.Sin(x.Y * 1.7f + tNow * 1.3f) + MathF.Cos(x.Z * 2.3f),
                                             MathF.Sin(x.Z * 1.9f + tNow * 1.1f) + MathF.Cos(x.X * 2.1f),
                                             MathF.Sin(x.X * 1.5f + tNow * 0.9f) + MathF.Cos(x.Y * 2.7f)) * _s.Turbulence;
                        }
                        if (_s.Vortex != 0)
                        {
                            var r = new Vector3(p.X.X - c.X, 0, p.X.Z - c.Z);
                            a += new Vector3(-r.Z, 0, r.X) * _s.Vortex;
                        }
                        a += (wind - p.V) * _s.Drag;
                        p.V += a * dt;
                        p.X += p.V * dt;
                        if (_s.Collide && _scene.GroundPlane && p.X.Y < _scene.GroundHeight + p.Size * 0.5f)
                        {
                            p.X.Y = _scene.GroundHeight + p.Size * 0.5f;
                            if (p.V.Y < 0) p.V.Y = -p.V.Y * _s.Bounce;
                            p.V.X *= 0.9f; p.V.Z *= 0.9f;   // ground friction
                        }
                    }
                }
            }
        }

        // x y z size r g b a for every live particle
        public float[] Buffer()
        {
            var c0 = ParticleSystemSettings.ParseColor(_s.ColorStart, new Vector4(1, 0.8f, 0.4f, 1));
            var c1 = ParticleSystemSettings.ParseColor(_s.ColorEnd, new Vector4(1, 0.2f, 0, 0));
            var list = new List<float>(_nextBorn * 8);
            for (int i = 0; i < _nextBorn; i++)
            {
                var p = _p[i];
                if (!p.Alive) continue;
                float t = Math.Clamp((_frame - p.Born) / p.Life, 0, 1);
                var col = Vector4.Lerp(c0, c1, t);
                float size = p.Size * (1 + (_s.SizeEnd - 1) * t);
                list.Add(p.X.X); list.Add(p.X.Y); list.Add(p.X.Z); list.Add(size);
                list.Add(col.X); list.Add(col.Y); list.Add(col.Z); list.Add(col.W);
            }
            return list.ToArray();
        }
    }
}
