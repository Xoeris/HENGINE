using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Motion tracking (Blender's Movie Clip Editor, simplified): an image-sequence clip, 2D point tracks
    // followed frame to frame by normalized cross-correlation, Shi-Tomasi feature detection, and a tripod
    // (rotation-only) camera solve. Pixel coordinates: x right, y down, origin at the top-left corner.
    public sealed class TrackingData
    {
        public List<string> Frames { get; set; } = new();   // image files, one per clip frame
        public int SceneStartFrame { get; set; } = 1;        // scene frame of clip frame 0
        public float FocalMm { get; set; } = 35f;
        public float SensorMm { get; set; } = 36f;
        public List<Track> Tracks { get; set; } = new();

        public TrackingData Clone() => new()
        {
            Frames = Frames.ToList(), SceneStartFrame = SceneStartFrame, FocalMm = FocalMm, SensorMm = SensorMm,
            Tracks = Tracks.Select(t => t.Clone()).ToList(),
        };
    }

    public sealed class Track
    {
        public string Name { get; set; } = "Track";
        public int Pattern { get; set; } = 10;     // half size of the pattern square (px)
        public int Search { get; set; } = 40;      // how far it may move per frame (px)
        public float MinCorrelation { get; set; } = 0.75f;
        public Dictionary<int, float[]> Markers { get; set; } = new();   // clip frame -> x, y

        public Track Clone() => new()
        {
            Name = Name, Pattern = Pattern, Search = Search, MinCorrelation = MinCorrelation,
            Markers = Markers.ToDictionary(kv => kv.Key, kv => (float[])kv.Value.Clone()),
        };
        public bool Has(int f) => Markers.ContainsKey(f);
        public Vector2? At(int f) => Markers.TryGetValue(f, out var m) ? new Vector2(m[0], m[1]) : null;
    }

    public sealed class GrayImage
    {
        public readonly int W, H;
        public readonly float[] Px;
        public GrayImage(int w, int h, float[] px) { W = w; H = h; Px = px; }

        // from BGRA bytes
        public static GrayImage FromBgra(byte[] bgra, int w, int h, int stride)
        {
            var g = new float[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * stride + x * 4;
                    g[y * w + x] = (bgra[i] * 0.114f + bgra[i + 1] * 0.587f + bgra[i + 2] * 0.299f) / 255f;
                }
            return new GrayImage(w, h, g);
        }

        public float At(int x, int y) => Px[Math.Clamp(y, 0, H - 1) * W + Math.Clamp(x, 0, W - 1)];
        public float Sample(float x, float y)
        {
            int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
            float fx = x - x0, fy = y - y0;
            return (At(x0, y0) * (1 - fx) + At(x0 + 1, y0) * fx) * (1 - fy) + (At(x0, y0 + 1) * (1 - fx) + At(x0 + 1, y0 + 1) * fx) * fy;
        }
    }

    public static class Tracker
    {
        public static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".webp" };

        public static List<string> SequenceIn(string folder) =>
            Directory.EnumerateFiles(folder).Where(f => ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();

        // Finds the marker of `from` (at p) in `to`. Returns the new position and the correlation (0..1).
        public static (Vector2 pos, float score) Match(GrayImage from, GrayImage to, Vector2 p, Vector2 predicted, int ph, int search)
        {
            int n = (2 * ph + 1) * (2 * ph + 1);
            var tpl = new float[n];
            int k = 0;
            float mean = 0;
            for (int dy = -ph; dy <= ph; dy++)
                for (int dx = -ph; dx <= ph; dx++) { float v = from.Sample(p.X + dx, p.Y + dy); tpl[k++] = v; mean += v; }
            mean /= n;
            float var = 0;
            for (int i = 0; i < n; i++) { tpl[i] -= mean; var += tpl[i] * tpl[i]; }
            if (var < 1e-6f) return (predicted, 0);   // flat pattern: nothing to follow
            float tnorm = MathF.Sqrt(var);

            float Score(float cx, float cy)
            {
                float m = 0; int j = 0;
                Span<float> win = n <= 4096 ? stackalloc float[n] : new float[n];
                for (int dy = -ph; dy <= ph; dy++)
                    for (int dx = -ph; dx <= ph; dx++) { float v = to.Sample(cx + dx, cy + dy); win[j++] = v; m += v; }
                m /= n;
                float num = 0, den = 0;
                for (int i = 0; i < n; i++) { float d = win[i] - m; num += d * tpl[i]; den += d * d; }
                return den < 1e-9f ? 0 : num / (MathF.Sqrt(den) * tnorm);
            }

            // coarse grid (every 2 px), then refine around the best
            float best = -2; int bx = 0, by = 0;
            int step = search > 12 ? 2 : 1;
            for (int oy = -search; oy <= search; oy += step)
                for (int ox = -search; ox <= search; ox += step)
                {
                    float s = Score(predicted.X + ox, predicted.Y + oy);
                    if (s > best) { best = s; bx = ox; by = oy; }
                }
            if (step > 1)
            {
                int cx = bx, cy = by;
                for (int oy = cy - 1; oy <= cy + 1; oy++)
                    for (int ox = cx - 1; ox <= cx + 1; ox++)
                    {
                        float s = Score(predicted.X + ox, predicted.Y + oy);
                        if (s > best) { best = s; bx = ox; by = oy; }
                    }
            }
            // sub-pixel: parabola through the neighbours on each axis
            float c0 = best;
            float l = Score(predicted.X + bx - 1, predicted.Y + by), r = Score(predicted.X + bx + 1, predicted.Y + by);
            float u = Score(predicted.X + bx, predicted.Y + by - 1), d2 = Score(predicted.X + bx, predicted.Y + by + 1);
            float sx = (l - 2 * c0 + r) is float ax && MathF.Abs(ax) > 1e-6f ? Math.Clamp(0.5f * (l - r) / ax, -0.5f, 0.5f) : 0;
            float sy = (u - 2 * c0 + d2) is float ay && MathF.Abs(ay) > 1e-6f ? Math.Clamp(0.5f * (u - d2) / ay, -0.5f, 0.5f) : 0;
            return (new Vector2(predicted.X + bx + sx, predicted.Y + by + sy), best);
        }

        // Shi-Tomasi corners: strongest `count` points at least `minDist` apart and `margin` from the edges.
        public static List<Vector2> DetectFeatures(GrayImage img, int count, float minDist, int margin)
        {
            int w = img.W, h = img.H;
            int s = Math.Max(1, Math.Max(w, h) / 640);   // work at about 640 px
            int sw = w / s, sh = h / s;
            var g = new float[sw * sh];
            for (int y = 0; y < sh; y++) for (int x = 0; x < sw; x++) g[y * sw + x] = img.At(x * s, y * s);
            var ix = new float[sw * sh]; var iy = new float[sw * sh];
            for (int y = 1; y < sh - 1; y++)
                for (int x = 1; x < sw - 1; x++)
                {
                    ix[y * sw + x] = (g[y * sw + x + 1] - g[y * sw + x - 1]) * 0.5f;
                    iy[y * sw + x] = (g[(y + 1) * sw + x] - g[(y - 1) * sw + x]) * 0.5f;
                }
            var cand = new List<(float score, int x, int y)>();
            int r = 3, m = Math.Max(r + 1, margin / s);
            for (int y = m; y < sh - m; y += 2)
                for (int x = m; x < sw - m; x += 2)
                {
                    float a = 0, b = 0, c = 0;
                    for (int dy = -r; dy <= r; dy++)
                        for (int dx = -r; dx <= r; dx++)
                        {
                            int i = (y + dy) * sw + x + dx;
                            a += ix[i] * ix[i]; b += ix[i] * iy[i]; c += iy[i] * iy[i];
                        }
                    float tr = a + c, det = a * c - b * b;
                    float minEig = tr * 0.5f - MathF.Sqrt(MathF.Max(0, tr * tr * 0.25f - det));
                    if (minEig > 1e-4f) cand.Add((minEig, x, y));
                }
            var result = new List<Vector2>();
            float md2 = minDist * minDist;
            foreach (var (_, x, y) in cand.OrderByDescending(c => c.score))
            {
                var p = new Vector2(x * s, y * s);
                if (result.Any(q => Vector2.DistanceSquared(q, p) < md2)) continue;
                result.Add(p);
                if (result.Count >= count) break;
            }
            return result;
        }

        // ── tripod camera solve ──
        public static Vector3 Bearing(Vector2 px, int w, int h, float fpx) =>
            Vector3.Normalize(new Vector3(px.X - w * 0.5f, -(px.Y - h * 0.5f), -fpx));

        // Rotation q with q * a[i] ≈ b[i] (Horn's quaternion method).
        public static Quaternion AlignRotation(IList<Vector3> a, IList<Vector3> b)
        {
            float sxx = 0, sxy = 0, sxz = 0, syx = 0, syy = 0, syz = 0, szx = 0, szy = 0, szz = 0;
            for (int i = 0; i < a.Count; i++)
            {
                sxx += a[i].X * b[i].X; sxy += a[i].X * b[i].Y; sxz += a[i].X * b[i].Z;
                syx += a[i].Y * b[i].X; syy += a[i].Y * b[i].Y; syz += a[i].Y * b[i].Z;
                szx += a[i].Z * b[i].X; szy += a[i].Z * b[i].Y; szz += a[i].Z * b[i].Z;
            }
            var n = new double[4, 4]
            {
                { sxx + syy + szz, syz - szy, szx - sxz, sxy - syx },
                { syz - szy, sxx - syy - szz, sxy + syx, szx + sxz },
                { szx - sxz, sxy + syx, -sxx + syy - szz, syz + szy },
                { sxy - syx, szx + sxz, syz + szy, -sxx - syy + szz },
            };
            var v = LargestEigenvector(n);
            return Quaternion.Normalize(new Quaternion((float)v[1], (float)v[2], (float)v[3], (float)v[0]));
        }

        // Jacobi eigen decomposition of a symmetric 4x4; returns the eigenvector of the largest eigenvalue.
        static double[] LargestEigenvector(double[,] a)
        {
            var v = new double[4, 4];
            for (int i = 0; i < 4; i++) v[i, i] = 1;
            for (int sweep = 0; sweep < 50; sweep++)
            {
                double off = 0;
                for (int p = 0; p < 4; p++) for (int q = p + 1; q < 4; q++) off += a[p, q] * a[p, q];
                if (off < 1e-18) break;
                for (int p = 0; p < 4; p++)
                    for (int q = p + 1; q < 4; q++)
                    {
                        if (Math.Abs(a[p, q]) < 1e-15) continue;
                        double theta = (a[q, q] - a[p, p]) / (2 * a[p, q]);
                        double t = Math.Sign(theta) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1));
                        if (theta == 0) t = 1;
                        double c = 1 / Math.Sqrt(t * t + 1), s = t * c;
                        for (int k = 0; k < 4; k++)
                        {
                            double akp = a[k, p], akq = a[k, q];
                            a[k, p] = c * akp - s * akq; a[k, q] = s * akp + c * akq;
                        }
                        for (int k = 0; k < 4; k++)
                        {
                            double apk = a[p, k], aqk = a[q, k];
                            a[p, k] = c * apk - s * aqk; a[q, k] = s * apk + c * aqk;
                        }
                        for (int k = 0; k < 4; k++)
                        {
                            double vkp = v[k, p], vkq = v[k, q];
                            v[k, p] = c * vkp - s * vkq; v[k, q] = s * vkp + c * vkq;
                        }
                    }
            }
            int best = 0;
            for (int i = 1; i < 4; i++) if (a[i, i] > a[best, best]) best = i;
            return new[] { v[0, best], v[1, best], v[2, best], v[3, best] };
        }

        // Camera orientation per clip frame relative to frame `first` (identity there), from the tracks.
        // Returns null for frames that couldn't be solved (fewer than 3 shared tracks), and the mean
        // reprojection error in pixels.
        public static (Quaternion?[] orient, float errorPx, int solved) SolveTripod(TrackingData d, int w, int h)
        {
            int frames = d.Frames.Count;
            float fpx = d.FocalMm / MathF.Max(d.SensorMm, 1e-3f) * w;
            var orient = new Quaternion?[frames];
            int first = Enumerable.Range(0, frames).FirstOrDefault(f => d.Tracks.Count(t => t.Has(f)) >= 3, -1);
            if (first < 0) return (orient, 0, 0);
            orient[first] = Quaternion.Identity;
            int solved = 1;
            for (int f = first + 1; f < frames; f++)
            {
                int prev = f - 1;
                if (orient[prev] is not Quaternion qp) break;
                var a = new List<Vector3>(); var b = new List<Vector3>();
                foreach (var t in d.Tracks)
                    if (t.At(f) is Vector2 pf && t.At(prev) is Vector2 pp) { a.Add(Bearing(pf, w, h, fpx)); b.Add(Bearing(pp, w, h, fpx)); }
                if (a.Count < 3) break;
                orient[f] = Quaternion.Normalize(qp * AlignRotation(a, b));   // camera f -> camera prev -> reference
                solved++;
            }
            // backwards from the first solved frame as well
            for (int f = first - 1; f >= 0; f--)
            {
                int next = f + 1;
                if (orient[next] is not Quaternion qn) break;
                var a = new List<Vector3>(); var b = new List<Vector3>();
                foreach (var t in d.Tracks)
                    if (t.At(f) is Vector2 pf && t.At(next) is Vector2 pn) { a.Add(Bearing(pf, w, h, fpx)); b.Add(Bearing(pn, w, h, fpx)); }
                if (a.Count < 3) break;
                orient[f] = Quaternion.Normalize(qn * AlignRotation(a, b));
                solved++;
            }
            // reprojection error: each track's world direction (average), projected back into every frame
            double err = 0; int cnt = 0;
            foreach (var t in d.Tracks)
            {
                var dir = Vector3.Zero;
                foreach (var (f, m) in t.Markers)
                    if (f < frames && orient[f] is Quaternion q) dir += Vector3.Transform(Bearing(new Vector2(m[0], m[1]), w, h, fpx), q);
                if (dir == Vector3.Zero) continue;
                dir = Vector3.Normalize(dir);
                foreach (var (f, m) in t.Markers)
                {
                    if (f >= frames || orient[f] is not Quaternion q) continue;
                    var c = Vector3.Transform(dir, Quaternion.Conjugate(q));
                    if (c.Z > -1e-4f) continue;
                    var px = new Vector2(w * 0.5f + c.X / -c.Z * fpx, h * 0.5f - c.Y / -c.Z * fpx);
                    err += Vector2.Distance(px, new Vector2(m[0], m[1])); cnt++;
                }
            }
            return (orient, cnt > 0 ? (float)(err / cnt) : 0, solved);
        }
    }
}
