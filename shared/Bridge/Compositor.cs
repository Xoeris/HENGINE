using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Compositor: post-processing applied to rendered images (F12 and Render Animation), as an ordered effect
    // stack - Blender's compositor nodes most used after a render: Denoise, Glare, Color Correction, White Balance,
    // Lens Distortion, Blur, Sharpen, Vignette, Film Grain. Works on RGBA8 in linear light where it matters.
    public sealed class CompEffect
    {
        public string Type { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public Dictionary<string, float> P { get; set; } = new();
        public float Get(string k) => P.TryGetValue(k, out var v) ? v : CompDefs.Default(Type, k);
        public CompEffect Clone() => new() { Type = Type, Enabled = Enabled, P = new(P) };
    }

    public sealed class CompositorSettings
    {
        public bool Enabled { get; set; } = true;
        public List<CompEffect> Effects { get; set; } = new();
        public bool UseNodes { get; set; }             // evaluate the node tree (Graph) instead of the effect stack
        public string? Graph { get; set; }             // GeoGraph JSON over CompNodeLibrary
        public CompositorSettings Clone() => new() { Enabled = Enabled, Effects = Effects.Select(e => e.Clone()).ToList(), UseNodes = UseNodes, Graph = Graph };
        public bool Active => Enabled && (UseNodes ? Graph != null : Effects.Any(e => e.Enabled));
    }

    public sealed record CompParam(string Key, string Label, float Min, float Max, float Default, string[]? Options = null);
    public sealed record CompDef(string Type, string Title, CompParam[] Params);

    public static class CompDefs
    {
        public static readonly CompDef[] All =
        {
            new("denoise", "Denoise", new CompParam[] { new("strength", "Strength", 0, 1, 0.7f), new("radius", "Radius", 1, 6, 3) }),
            new("glare", "Glare", new CompParam[]
            {
                new("type", "Type", 0, 2, 0, new[] { "Bloom", "Fog Glow", "Streaks" }), new("threshold", "Threshold", 0, 1, 0.75f),
                new("intensity", "Intensity", 0, 3, 0.8f), new("size", "Size", 0.002f, 0.2f, 0.03f),
            }),
            new("color", "Color Correction", new CompParam[]
            {
                new("exposure", "Exposure", -3, 3, 0), new("contrast", "Contrast", -1, 1, 0), new("saturation", "Saturation", 0, 2, 1), new("gamma", "Gamma", 0.2f, 3, 1),
            }),
            new("balance", "White Balance", new CompParam[] { new("temperature", "Temperature", -1, 1, 0), new("tint", "Tint", -1, 1, 0) }),
            new("lens", "Lens Distortion", new CompParam[] { new("distortion", "Distortion", -0.5f, 0.5f, 0.05f), new("dispersion", "Dispersion", 0, 0.05f, 0.01f) }),
            new("blur", "Blur", new CompParam[] { new("radius", "Radius (px)", 0, 40, 4) }),
            new("sharpen", "Sharpen", new CompParam[] { new("amount", "Amount", 0, 2, 0.5f) }),
            new("vignette", "Vignette", new CompParam[] { new("amount", "Amount", 0, 1, 0.35f), new("softness", "Softness", 0.05f, 1, 0.5f) }),
            new("grain", "Film Grain", new CompParam[] { new("amount", "Amount", 0, 0.3f, 0.05f), new("seed", "Seed", 0, 100, 0) }),
        };
        public static CompDef? Find(string t) => All.FirstOrDefault(d => d.Type == t);
        public static float Default(string type, string key) => Find(type)?.Params.FirstOrDefault(p => p.Key == key)?.Default ?? 0;
    }

    public static partial class Compositor
    {
        static float ToLin(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        static float ToSrgb(float c) { c = Math.Max(c, 0); return c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1 / 2.4f) - 0.055f; }

        // rgba: RGBA8 rows, top first. frame: for animated grain.
        public static byte[] Apply(byte[] rgba, int w, int h, CompositorSettings s, int frame = 0)
        {
            if (!s.Active) return rgba;
            if (s.UseNodes) return ApplyNodes(rgba, w, h, s.Graph!, frame);
            int n = w * h;
            var img = new float[n * 3];
            Parallel.For(0, n, i => { img[i * 3] = ToLin(rgba[i * 4] / 255f); img[i * 3 + 1] = ToLin(rgba[i * 4 + 1] / 255f); img[i * 3 + 2] = ToLin(rgba[i * 4 + 2] / 255f); });
            foreach (var e in s.Effects.Where(e => e.Enabled))
                img = e.Type switch
                {
                    "denoise" => Denoise(img, w, h, e.Get("strength"), (int)e.Get("radius")),
                    "glare" => Glare(img, w, h, (int)MathF.Round(e.Get("type")), e.Get("threshold"), e.Get("intensity"), e.Get("size")),
                    "color" => ColorCorrect(img, e.Get("exposure"), e.Get("contrast"), e.Get("saturation"), e.Get("gamma")),
                    "balance" => WhiteBalance(img, e.Get("temperature"), e.Get("tint")),
                    "lens" => Lens(img, w, h, e.Get("distortion"), e.Get("dispersion")),
                    "blur" => Blur(img, w, h, e.Get("radius")),
                    "sharpen" => Sharpen(img, w, h, e.Get("amount")),
                    "vignette" => Vignette(img, w, h, e.Get("amount"), e.Get("softness")),
                    "grain" => Grain(img, w, h, e.Get("amount"), (int)e.Get("seed") + frame * 7919),
                    _ => img,
                };
            var outp = new byte[rgba.Length];
            Parallel.For(0, n, i =>
            {
                for (int c = 0; c < 3; c++) outp[i * 4 + c] = (byte)Math.Clamp((int)MathF.Round(ToSrgb(img[i * 3 + c]) * 255), 0, 255);
                outp[i * 4 + 3] = rgba[i * 4 + 3];
            });
            return outp;
        }

        static float Lum(float[] a, int i) => 0.2126f * a[i * 3] + 0.7152f * a[i * 3 + 1] + 0.0722f * a[i * 3 + 2];

        // separable box blur x3 ~ gaussian
        static float[] Blur(float[] src, int w, int h, float radius)
        {
            int r = (int)MathF.Round(radius);
            if (r <= 0) return src;
            var a = (float[])src.Clone();
            var tmp = new float[a.Length];
            for (int pass = 0; pass < 3; pass++)
            {
                int rr = Math.Max(1, r / 2);
                Parallel.For(0, h, y =>
                {
                    for (int c = 0; c < 3; c++)
                    {
                        float acc = 0; int cnt = 0;
                        for (int x = -rr; x <= rr; x++) { int xx = Math.Clamp(x, 0, w - 1); acc += a[(y * w + xx) * 3 + c]; cnt++; }
                        for (int x = 0; x < w; x++)
                        {
                            tmp[(y * w + x) * 3 + c] = acc / cnt;
                            int add = Math.Min(x + rr + 1, w - 1), rem = Math.Max(x - rr, 0);
                            acc += a[(y * w + add) * 3 + c] - a[(y * w + rem) * 3 + c];
                        }
                    }
                });
                Parallel.For(0, w, x =>
                {
                    for (int c = 0; c < 3; c++)
                    {
                        float acc = 0; int cnt = 0;
                        for (int y = -rr; y <= rr; y++) { int yy = Math.Clamp(y, 0, h - 1); acc += tmp[(yy * w + x) * 3 + c]; cnt++; }
                        for (int y = 0; y < h; y++)
                        {
                            a[(y * w + x) * 3 + c] = acc / cnt;
                            int add = Math.Min(y + rr + 1, h - 1), rem = Math.Max(y - rr, 0);
                            acc += tmp[(add * w + x) * 3 + c] - tmp[(rem * w + x) * 3 + c];
                        }
                    }
                });
            }
            return a;
        }

        // edge-preserving (bilateral on luminance)
        static float[] Denoise(float[] a, int w, int h, float strength, int radius)
        {
            radius = Math.Clamp(radius, 1, 6);
            var o = new float[a.Length];
            float sr = 0.05f + 0.25f * strength;
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    float l0 = Lum(a, i), r = 0, g = 0, b = 0, ws = 0;
                    for (int dy = -radius; dy <= radius; dy++)
                        for (int dx = -radius; dx <= radius; dx++)
                        {
                            int xx = Math.Clamp(x + dx, 0, w - 1), yy = Math.Clamp(y + dy, 0, h - 1), j = yy * w + xx;
                            float dl = (Lum(a, j) - l0) / (sr * (l0 + 0.05f));
                            float wt = MathF.Exp(-(dx * dx + dy * dy) / (float)(radius * radius) - dl * dl);
                            r += a[j * 3] * wt; g += a[j * 3 + 1] * wt; b += a[j * 3 + 2] * wt; ws += wt;
                        }
                    o[i * 3] = a[i * 3] + (r / ws - a[i * 3]) * strength;
                    o[i * 3 + 1] = a[i * 3 + 1] + (g / ws - a[i * 3 + 1]) * strength;
                    o[i * 3 + 2] = a[i * 3 + 2] + (b / ws - a[i * 3 + 2]) * strength;
                }
            });
            return o;
        }

        static float[] Glare(float[] a, int w, int h, int type, float threshold, float intensity, float size)
        {
            // bright pass (in display terms: threshold on the sRGB value)
            var bright = new float[a.Length];
            float t = ToLin(threshold);
            for (int i = 0; i < w * h; i++)
            {
                float l = Lum(a, i);
                float k = l > t ? (l - t) / Math.Max(l, 1e-4f) : 0;
                bright[i * 3] = a[i * 3] * k; bright[i * 3 + 1] = a[i * 3 + 1] * k; bright[i * 3 + 2] = a[i * 3 + 2] * k;
            }
            float[] glow;
            float rad = size * Math.Max(w, h);
            if (type == 2)
            {   // streaks: 4 directional smears
                glow = new float[a.Length];
                int len = Math.Max(2, (int)rad * 2);
                foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
                    Parallel.For(0, h, y =>
                    {
                        for (int x = 0; x < w; x++)
                        {
                            float r = 0, g = 0, b = 0;
                            for (int s = 1; s < len; s += 2)
                            {
                                int xx = x - dx * s, yy = y - dy * s;
                                if (xx < 0 || yy < 0 || xx >= w || yy >= h) break;
                                float f = MathF.Pow(0.93f, s) / 4;
                                int j = yy * w + xx;
                                r += bright[j * 3] * f; g += bright[j * 3 + 1] * f; b += bright[j * 3 + 2] * f;
                            }
                            int i = y * w + x;
                            glow[i * 3] += r; glow[i * 3 + 1] += g; glow[i * 3 + 2] += b;
                        }
                    });
            }
            else
            {
                glow = Blur(bright, w, h, rad);
                if (type == 1) { var wide = Blur(bright, w, h, rad * 4); for (int i = 0; i < glow.Length; i++) glow[i] = glow[i] * 0.5f + wide[i]; }
            }
            var o = (float[])a.Clone();
            for (int i = 0; i < o.Length; i++) o[i] += glow[i] * intensity * 2;
            return o;
        }

        static float[] ColorCorrect(float[] a, float exposure, float contrast, float saturation, float gamma)
        {
            float ex = MathF.Pow(2, exposure);
            var o = new float[a.Length];
            Parallel.For(0, a.Length / 3, i =>
            {
                float r = a[i * 3] * ex, g = a[i * 3 + 1] * ex, b = a[i * 3 + 2] * ex;
                float l = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                r = l + (r - l) * saturation; g = l + (g - l) * saturation; b = l + (b - l) * saturation;
                // contrast around mid grey in display space
                float C(float v) { float s = ToSrgb(v); s = (s - 0.5f) * (1 + contrast) + 0.5f; s = MathF.Pow(Math.Max(s, 0), 1 / gamma); return ToLin(Math.Clamp(s, 0, 4)); }
                o[i * 3] = C(r); o[i * 3 + 1] = C(g); o[i * 3 + 2] = C(b);
            });
            return o;
        }

        static float[] WhiteBalance(float[] a, float temp, float tint)
        {
            float r = 1 + temp * 0.3f - tint * 0.1f, g = 1 + tint * 0.2f, b = 1 - temp * 0.3f - tint * 0.1f;
            var o = new float[a.Length];
            for (int i = 0; i < a.Length; i += 3) { o[i] = a[i] * r; o[i + 1] = a[i + 1] * g; o[i + 2] = a[i + 2] * b; }
            return o;
        }

        static float Sample(float[] a, int w, int h, float x, float y, int c)
        {
            x = Math.Clamp(x, 0, w - 1.001f); y = Math.Clamp(y, 0, h - 1.001f);
            int x0 = (int)x, y0 = (int)y; float fx = x - x0, fy = y - y0;
            float v00 = a[(y0 * w + x0) * 3 + c], v10 = a[(y0 * w + x0 + 1) * 3 + c], v01 = a[((y0 + 1) * w + x0) * 3 + c], v11 = a[((y0 + 1) * w + x0 + 1) * 3 + c];
            return (v00 * (1 - fx) + v10 * fx) * (1 - fy) + (v01 * (1 - fx) + v11 * fx) * fy;
        }

        static float[] Lens(float[] a, int w, int h, float k, float disp)
        {
            var o = new float[a.Length];
            float cx = w / 2f, cy = h / 2f, norm = MathF.Sqrt(cx * cx + cy * cy);
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    float nx = (x - cx) / norm, ny = (y - cy) / norm, r2 = nx * nx + ny * ny;
                    for (int c = 0; c < 3; c++)
                    {
                        float kk = k + (c - 1) * disp;   // red / blue split = dispersion
                        float f = 1 + kk * r2;
                        o[(y * w + x) * 3 + c] = Sample(a, w, h, cx + nx * f * norm, cy + ny * f * norm, c);
                    }
                }
            });
            return o;
        }

        static float[] Sharpen(float[] a, int w, int h, float amount)
        {
            var blur = Blur(a, w, h, 2);
            var o = new float[a.Length];
            for (int i = 0; i < a.Length; i++) o[i] = Math.Max(0, a[i] + (a[i] - blur[i]) * amount);
            return o;
        }

        static float[] Vignette(float[] a, int w, int h, float amount, float softness)
        {
            var o = new float[a.Length];
            float cx = w / 2f, cy = h / 2f;
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    float nx = (x - cx) / cx, ny = (y - cy) / cy, d = MathF.Sqrt(nx * nx + ny * ny) / 1.4142f;
                    float t = Math.Clamp((d - (1 - softness)) / Math.Max(softness, 1e-3f), 0, 1);
                    float v = 1 - amount * t * t * (3 - 2 * t);
                    int i = y * w + x;
                    o[i * 3] = a[i * 3] * v; o[i * 3 + 1] = a[i * 3 + 1] * v; o[i * 3 + 2] = a[i * 3 + 2] * v;
                }
            });
            return o;
        }

        static float[] Grain(float[] a, int w, int h, float amount, int seed)
        {
            var o = new float[a.Length];
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    uint s = (uint)(x * 73856093) ^ (uint)(y * 19349663) ^ (uint)(seed * 83492791);
                    s ^= s >> 16; s *= 0x7FEB352Du; s ^= s >> 15; s *= 0x846CA68Bu; s ^= s >> 16;
                    float n = ((s >> 8) * (1f / 16777216f) - 0.5f) * 2 * amount;
                    int i = y * w + x;
                    float l = Math.Max(Lum(a, i), 1e-4f), k = 1 + n / MathF.Sqrt(l + 0.05f) * 0.3f;
                    o[i * 3] = a[i * 3] * k; o[i * 3 + 1] = a[i * 3 + 1] * k; o[i * 3 + 2] = a[i * 3 + 2] * k;
                }
            });
            return o;
        }
    }
}
