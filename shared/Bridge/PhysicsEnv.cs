using System;
using System.Collections.Generic;
using System.Numerics;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // What the scene's World and Weather objects do to physics: the Ocean tiles (things float, water slows them), the Tornado (pulls light
    // objects in and up), and rain / snow (slippery ground). The timeline bake (PhysicsSolver.Bake) uses this class; GAME play's own
    // solver (the engine's hz_physics.cpp) asks the viewport for the same things (Aetheris_Viewport_QueryWater / GetTornado), whose
    // wave and tornado formulas are the ones below.
    public sealed class WaterTile
    {
        public float X, Y, Z, Size = 1000f, Level = 1.5f, Height = 1.6f, Scale = 45f, Rough = 0.5f, Speed = 1f;
        public int Seed = 3;
    }

    public sealed class TornadoEnv
    {
        public bool On, Follow;
        public float X, Z, Radius = 30f, Height = 1500f, Power = 1f, Speed = 1f, Travel = 1f, WindX, WindZ;
    }

    public sealed class PhysicsEnv
    {
        public List<WaterTile> Water = new();
        public TornadoEnv Tornado = new();
        public float FrictionScale = 1f;     // rain / snow: the ground is slippery
        public bool Any => Water.Count > 0 || Tornado.On || FrictionScale != 1f;

        // ── the sea (the same waves as viewport_world.inc) ──
        static uint WU(uint h) { h ^= h >> 16; h *= 0x7feb352du; h ^= h >> 15; h *= 0x846ca68bu; h ^= h >> 16; return h; }

        public static float WaveH(WaterTile w, float x, float z, float t)
        {
            float px = x + 4f * MathF.Sin(z * 0.043f + t * 0.21f), pz = z + 4f * MathF.Cos(x * 0.037f - t * 0.17f);
            float h = 0f;
            for (int i = 0; i < 6; i++)
            {
                float n = w.Seed + i * 1.7f;
                uint u = BitConverter.SingleToUInt32Bits(n);
                float r = (WU(u) & 0xffffffu) / 16777216f;
                float a = 0.9f + (r - 0.5f) * 2f + i * 0.12f;
                float k = 6.2832f / (w.Scale * MathF.Pow(0.62f, i));
                float ph = (MathF.Cos(a) * px + MathF.Sin(a) * pz) * k - MathF.Sqrt(9.81f * k) * t * w.Speed;
                float s = MathF.Sin(ph) * 0.5f + 0.5f;
                h += w.Height * 0.5f * MathF.Pow(0.58f, i) * (MathF.Pow(s, 1f + w.Rough * 1.6f) * 2f - 1f);
            }
            return h;
        }

        public bool SurfaceAt(float x, float z, float t, out float y)
        {
            y = 0; bool hit = false;
            foreach (var w in Water)
            {
                if (MathF.Abs(x - w.X) > w.Size * 0.5f || MathF.Abs(z - w.Z) > w.Size * 0.5f) continue;
                float s = w.Y + w.Level + WaveH(w, x, z, t);
                if (!hit || s > y) { y = s; hit = true; }
            }
            return hit;
        }

        // ── the tornado (the same as viewport_storm.inc TornadoCenterAt); t = seconds since the scene started ──
        public void TornadoAt(float t, out float x, out float z, out float fade)
        {
            var o = Tornado;
            x = o.X; z = o.Z; fade = 1f;
            if (!o.Follow) return;
            float wl = MathF.Sqrt(o.WindX * o.WindX + o.WindZ * o.WindZ);
            if (wl < 0.05f) return;
            float dx = o.WindX / wl, dz = o.WindZ / wl;
            const double range = 1500.0;
            double dist = wl * 0.5 * o.Travel * Math.Max(t, 0f);
            double life = (dist % range) / range;
            static double Sm(double a, double b, double v) { double k = Math.Clamp((v - a) / (b - a), 0.0, 1.0); return k * k * (3.0 - 2.0 * k); }
            fade = (float)(Sm(0, 0.03, life) * (1.0 - Sm(0.95, 1.0, life)));
            double mea = Math.Sin(t * 0.09 + 1.3) * o.Radius * 1.2 + Math.Sin(t * 0.23) * o.Radius * 0.5;
            x += (float)(dx * life * range - dz * mea); z += (float)(dz * life * range + dx * mea);
        }

        // acceleration (m/s^2) the tornado gives something of this mass at pos: in toward the axis, round it, and up. Light things go
        // (a mass under about 6 x Power kg is lifted), heavy ones barely feel it.
        public static Vector3 TornadoAccel(float cx, float cz, float fade, TornadoEnv o, Vector3 pos, float mass)
        {
            if (fade < 0.01f || pos.Y > o.Height) return Vector3.Zero;
            float dx = pos.X - cx, dz = pos.Z - cz, dist = MathF.Sqrt(dx * dx + dz * dz);
            float reach = o.Radius * 3f + 8f;
            if (dist >= reach) return Vector3.Zero;
            static float Sm(float a, float b, float v) { float k = Math.Clamp((v - a) / (b - a), 0f, 1f); return k * k * (3f - 2f * k); }
            float infl = 1f - Sm(0f, reach, dist);
            float hf = 1f - Sm(0.6f * o.Height, o.Height, pos.Y);
            float liftMass = 6f * MathF.Max(o.Power, 0.01f) * MathF.Sqrt(MathF.Max(o.Radius, 1f) / 30f);
            float q = mass / liftMass;
            float lw = 1f / (1f + q * q);
            float k = infl * hf * lw * fade * (0.5f + 0.5f * o.Power);
            Vector3 inward = dist > 1e-3f ? new Vector3(-dx, 0, -dz) / dist : Vector3.Zero;
            Vector3 tang = dist > 1e-3f ? new Vector3(-dz, 0, dx) / dist : Vector3.Zero;
            return inward * (14f * k) + tang * (22f * k * o.Speed) + new Vector3(0, 20f * k * MathF.Sqrt(infl), 0);
        }
    }
}
