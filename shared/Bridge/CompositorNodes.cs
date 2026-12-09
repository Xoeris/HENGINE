using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Compositor nodes (Blender's compositing node tree): Render Layers -> ... -> Composite. The graph is a
    // GeoGraph over this node set (the node editor is shared with Geometry Nodes). Images flow as linear RGB
    // float buffers; unlinked image inputs are a flat colour; Value / RGB nodes feed constants.
    public static class CompNodeLibrary
    {
        static GeoPortDef Img(string n) => new(n, GeoPort.Image);
        static GeoPortDef ImgC(string n, float r, float g, float b) => new(n, GeoPort.Image, new[] { r, g, b });
        static GeoPortDef F(string n, float d, float min = float.NegativeInfinity, float max = float.PositiveInfinity) => new(n, GeoPort.Float, new[] { d }, null, min, max);
        static GeoPortDef C(string n, float r, float g, float b) => new(n, GeoPort.Color, new[] { r, g, b });
        static GeoPortDef E(string n, params string[] o) => new(n, GeoPort.Float, new float[] { 0 }, o);

        public static readonly string[] MixModes = { "Mix", "Add", "Subtract", "Multiply", "Screen", "Overlay", "Darken", "Lighten", "Difference", "Color Dodge", "Divide" };

        public static readonly GeoNodeDef[] All =
        {
            new() { Type = "render", Title = "Render Layers", Category = "Input", Outputs = new[] { Img("Image"), Img("Luminance") } },
            new() { Type = "composite", Title = "Composite", Category = "Output", Inputs = new[] { Img("Image") } },
            new() { Type = "rgb", Title = "RGB", Category = "Input", Inputs = new[] { C("Color", 0.8f, 0.8f, 0.8f) }, Outputs = new[] { C("Color", 0, 0, 0) } },
            new() { Type = "value", Title = "Value", Category = "Input", Inputs = new[] { F("Value", 0.5f) }, Outputs = new[] { F("Value", 0) } },
            // colour
            new() { Type = "mix", Title = "Mix", Category = "Color", Inputs = new[] { E("Blend", MixModes), F("Fac", 1, 0, 1), ImgC("Image", 0.8f, 0.8f, 0.8f), ImgC("Image 2", 0.8f, 0.8f, 0.8f) }, Outputs = new[] { Img("Image") } },
            new() { Type = "brightcontrast", Title = "Bright/Contrast", Category = "Color", Inputs = new[] { Img("Image"), F("Bright", 0, -1, 1), F("Contrast", 0, -1, 1) }, Outputs = new[] { Img("Image") } },
            new() { Type = "huesat", Title = "Hue/Saturation/Value", Category = "Color", Inputs = new[] { Img("Image"), F("Hue", 0.5f, 0, 1), F("Saturation", 1, 0, 2), F("Value", 1, 0, 2), F("Fac", 1, 0, 1) }, Outputs = new[] { Img("Image") } },
            new() { Type = "colorcorrect", Title = "Color Correction", Category = "Color", Inputs = new[] { Img("Image"), F("Exposure", 0, -3, 3), F("Contrast", 0, -1, 1), F("Saturation", 1, 0, 2), F("Gamma", 1, 0.2f, 3) }, Outputs = new[] { Img("Image") } },
            new() { Type = "balance", Title = "White Balance", Category = "Color", Inputs = new[] { Img("Image"), F("Temperature", 0, -1, 1), F("Tint", 0, -1, 1) }, Outputs = new[] { Img("Image") } },
            new() { Type = "gamma", Title = "Gamma", Category = "Color", Inputs = new[] { Img("Image"), F("Gamma", 1, 0.1f, 5) }, Outputs = new[] { Img("Image") } },
            new() { Type = "invert", Title = "Invert Color", Category = "Color", Inputs = new[] { F("Fac", 1, 0, 1), Img("Color") }, Outputs = new[] { Img("Color") } },
            new() { Type = "tint", Title = "Color Balance (Tint)", Category = "Color", Inputs = new[] { Img("Image"), C("Lift", 1, 1, 1), C("Gamma", 1, 1, 1), C("Gain", 1, 1, 1) }, Outputs = new[] { Img("Image") } },
            new() { Type = "exposure", Title = "Exposure", Category = "Color", Inputs = new[] { Img("Image"), F("Exposure", 0, -10, 10) }, Outputs = new[] { Img("Image") } },
            // filter
            new() { Type = "blur", Title = "Blur", Category = "Filter", Inputs = new[] { Img("Image"), F("Size", 4, 0, 200) }, Outputs = new[] { Img("Image") } },
            new() { Type = "denoise", Title = "Denoise", Category = "Filter", Inputs = new[] { Img("Image"), F("Strength", 0.7f, 0, 1), F("Radius", 3, 1, 6) }, Outputs = new[] { Img("Image") } },
            new() { Type = "glare", Title = "Glare", Category = "Filter", Inputs = new[] { Img("Image"), E("Type", "Bloom", "Fog Glow", "Streaks"), F("Threshold", 0.75f, 0, 10), F("Intensity", 0.8f, 0, 5), F("Size", 0.03f, 0.002f, 0.2f) }, Outputs = new[] { Img("Image") } },
            new() { Type = "sharpen", Title = "Sharpen", Category = "Filter", Inputs = new[] { Img("Image"), F("Amount", 0.5f, 0, 3) }, Outputs = new[] { Img("Image") } },
            new() { Type = "vignette", Title = "Vignette", Category = "Filter", Inputs = new[] { Img("Image"), F("Amount", 0.35f, 0, 1), F("Softness", 0.5f, 0.05f, 1) }, Outputs = new[] { Img("Image") } },
            new() { Type = "grain", Title = "Film Grain", Category = "Filter", Inputs = new[] { Img("Image"), F("Amount", 0.05f, 0, 0.5f), F("Seed", 0, 0, 1000) }, Outputs = new[] { Img("Image") } },
            // distort
            new() { Type = "lens", Title = "Lens Distortion", Category = "Distort", Inputs = new[] { Img("Image"), F("Distortion", 0.05f, -0.5f, 0.5f), F("Dispersion", 0.01f, 0, 0.05f) }, Outputs = new[] { Img("Image") } },
            new() { Type = "transform", Title = "Transform", Category = "Distort", Inputs = new[] { Img("Image"), F("X", 0), F("Y", 0), F("Angle", 0, -360, 360), F("Scale", 1, 0.01f, 20) }, Outputs = new[] { Img("Image") } },
            new() { Type = "flip", Title = "Flip", Category = "Distort", Inputs = new[] { Img("Image"), E("Axis", "X", "Y", "X & Y") }, Outputs = new[] { Img("Image") } },
            // converter
            new() { Type = "rgb2bw", Title = "RGB to BW", Category = "Converter", Inputs = new[] { Img("Image") }, Outputs = new[] { Img("Val") } },
            new() { Type = "math", Title = "Math", Category = "Converter", Inputs = new[] { E("Operation", "Add", "Subtract", "Multiply", "Divide", "Power", "Minimum", "Maximum"), F("A", 0.5f), F("B", 0.5f) }, Outputs = new[] { F("Value", 0) } },
        };

        public static GeoNodeDef Get(string type) => All.FirstOrDefault(d => d.Type == type) ?? throw new ArgumentException($"unknown compositor node '{type}'");

        public static GeoGraph Load(string? json)
        {
            GeoGraph g;
            try { g = string.IsNullOrWhiteSpace(json) ? CreateDefault() : System.Text.Json.JsonSerializer.Deserialize<GeoGraph>(json) ?? CreateDefault(); }
            catch { g = CreateDefault(); }
            g.Lib = Get;
            g.Nodes.RemoveAll(n => All.All(d => d.Type != n.Type));
            return g;
        }

        // Render Layers -> Composite, like enabling "Use Nodes" in Blender
        public static GeoGraph CreateDefault()
        {
            var g = new GeoGraph { Lib = Get };
            var i = g.Add("render", 40, 140);
            var o = g.Add("composite", 560, 140);
            g.Connect(i.Id, "Image", o.Id, "Image");
            return g;
        }
    }

    public static partial class Compositor
    {
        // The node tree applied to an RGBA8 image (rows top first).
        public static byte[] ApplyNodes(byte[] rgba, int w, int h, string graphJson, int frame)
        {
            var g = CompNodeLibrary.Load(graphJson);
            int n = w * h;
            var src = new float[n * 3];
            Parallel.For(0, n, i => { src[i * 3] = ToLin(rgba[i * 4] / 255f); src[i * 3 + 1] = ToLin(rgba[i * 4 + 1] / 255f); src[i * 3 + 2] = ToLin(rgba[i * 4 + 2] / 255f); });
            var ev = new NodeEval(g, src, w, h, frame);
            var outNode = g.Nodes.FirstOrDefault(x => x.Type == "composite");
            float[] img = outNode == null ? src : ev.InputImage(outNode, "Image");
            var outp = new byte[rgba.Length];
            Parallel.For(0, n, i =>
            {
                for (int c = 0; c < 3; c++) outp[i * 4 + c] = (byte)Math.Clamp((int)MathF.Round(ToSrgb(img[i * 3 + c]) * 255), 0, 255);
                outp[i * 4 + 3] = rgba[i * 4 + 3];
            });
            return outp;
        }

        sealed class NodeEval
        {
            readonly GeoGraph _g;
            readonly float[] _src;
            readonly int _w, _h, _frame;
            readonly Dictionary<(int, string), object> _memo = new();
            readonly HashSet<int> _busy = new();

            public NodeEval(GeoGraph g, float[] src, int w, int h, int frame) { _g = g; _src = src; _w = w; _h = h; _frame = frame; }

            float[] Flat(float r, float gg, float b)
            {
                var a = new float[_w * _h * 3];
                for (int i = 0; i < _w * _h; i++) { a[i * 3] = r; a[i * 3 + 1] = gg; a[i * 3 + 2] = b; }
                return a;
            }

            // an input as an image (linked output, or its constant colour)
            public float[] InputImage(GeoNode node, string port)
            {
                if (_g.LinkInto(node.Id, port) is GeoLink l)
                {
                    var v = Output(l.FromNode, l.FromPort);
                    if (v is float[] img && img.Length == _w * _h * 3) return img;
                    if (v is float[] c && c.Length == 3) return Flat(c[0], c[1], c[2]);
                    if (v is float[] f && f.Length == 1) return Flat(f[0], f[0], f[0]);
                }
                var def = _g.Lib(node.Type).Inputs.First(p => p.Name == port);
                var val = node.ValueOf(def);
                return val.Length >= 3 ? Flat(ToLin(val[0]), ToLin(val[1]), ToLin(val[2])) : Flat(val[0], val[0], val[0]);
            }

            // an input as numbers (a linked image gives its average)
            float[] InputValue(GeoNode node, string port)
            {
                if (_g.LinkInto(node.Id, port) is GeoLink l)
                {
                    var v = Output(l.FromNode, l.FromPort);
                    if (v is float[] a && a.Length <= 3) return a;
                    if (v is float[] img)
                    {
                        double s = 0;
                        for (int i = 0; i < img.Length; i++) s += img[i];
                        return new[] { (float)(s / Math.Max(img.Length, 1)) };
                    }
                }
                return node.ValueOf(_g.Lib(node.Type).Inputs.First(p => p.Name == port));
            }

            float V(GeoNode n, string port) => InputValue(n, port)[0];

            object Output(int nodeId, string port)
            {
                if (_memo.TryGetValue((nodeId, port), out var m)) return m;
                if (_g.Find(nodeId) is not GeoNode n || !_busy.Add(nodeId)) return Flat(0, 0, 0);
                object r;
                try { r = Eval(n, port); }
                finally { _busy.Remove(nodeId); }
                _memo[(nodeId, port)] = r;
                return r;
            }

            object Eval(GeoNode n, string port)
            {
                int w = _w, h = _h;
                switch (n.Type)
                {
                    case "render":
                        if (port == "Image") return _src;
                        { var a = new float[_src.Length]; for (int i = 0; i < w * h; i++) { float l = Lum(_src, i); a[i * 3] = a[i * 3 + 1] = a[i * 3 + 2] = l; } return a; }
                    case "rgb": { var c = InputValue(n, "Color"); return new[] { ToLin(c[0]), ToLin(c[1]), ToLin(c[2]) }; }
                    case "value": return new[] { V(n, "Value") };
                    case "math":
                    {
                        float a = V(n, "A"), b = V(n, "B");
                        return new[] { (int)V(n, "Operation") switch { 0 => a + b, 1 => a - b, 2 => a * b, 3 => b == 0 ? 0 : a / b, 4 => MathF.Pow(a, b), 5 => Math.Min(a, b), 6 => Math.Max(a, b), _ => a } };
                    }
                    case "mix":
                    {
                        var A = InputImage(n, "Image"); var B = InputImage(n, "Image 2");
                        float fac = Math.Clamp(V(n, "Fac"), 0, 1);
                        int mode = (int)MathF.Round(V(n, "Blend"));
                        string name = CompNodeLibrary.MixModes[Math.Clamp(mode, 0, CompNodeLibrary.MixModes.Length - 1)];
                        var o = new float[A.Length];
                        Parallel.For(0, A.Length, i =>
                        {
                            float a = A[i], b = B[i];
                            float r = name switch
                            {
                                "Add" => a + b, "Subtract" => a - b, "Multiply" => a * b, "Screen" => 1 - (1 - a) * (1 - b),
                                "Overlay" => a < 0.5f ? 2 * a * b : 1 - 2 * (1 - a) * (1 - b), "Darken" => Math.Min(a, b), "Lighten" => Math.Max(a, b),
                                "Difference" => Math.Abs(a - b), "Color Dodge" => b >= 1 ? a : a / (1 - b), "Divide" => b == 0 ? a : a / b, _ => b,
                            };
                            o[i] = a + (r - a) * fac;
                        });
                        return o;
                    }
                    case "brightcontrast":
                    {
                        var a = InputImage(n, "Image"); float br = V(n, "Bright"), ct = V(n, "Contrast");
                        float k = ct >= 0 ? 1 + ct * 3 : 1 + ct;   // Blender-like response
                        var o = new float[a.Length];
                        Parallel.For(0, a.Length, i => o[i] = Math.Max(0, (a[i] - 0.18f) * k + 0.18f + br * 0.5f));
                        return o;
                    }
                    case "huesat":
                    {
                        var a = InputImage(n, "Image"); float hs = V(n, "Hue") - 0.5f, sat = V(n, "Saturation"), val = V(n, "Value"), fac = Math.Clamp(V(n, "Fac"), 0, 1);
                        var o = new float[a.Length];
                        Parallel.For(0, w * h, i =>
                        {
                            RgbToHsv(a[i * 3], a[i * 3 + 1], a[i * 3 + 2], out float hh, out float ss, out float vv);
                            hh = (hh + hs + 1) % 1; ss = Math.Clamp(ss * sat, 0, 1); vv *= val;
                            HsvToRgb(hh, ss, vv, out float r, out float g, out float b);
                            o[i * 3] = a[i * 3] + (r - a[i * 3]) * fac; o[i * 3 + 1] = a[i * 3 + 1] + (g - a[i * 3 + 1]) * fac; o[i * 3 + 2] = a[i * 3 + 2] + (b - a[i * 3 + 2]) * fac;
                        });
                        return o;
                    }
                    case "colorcorrect": return ColorCorrect(InputImage(n, "Image"), V(n, "Exposure"), V(n, "Contrast"), V(n, "Saturation"), V(n, "Gamma"));
                    case "balance": return WhiteBalance(InputImage(n, "Image"), V(n, "Temperature"), V(n, "Tint"));
                    case "gamma":
                    {
                        var a = InputImage(n, "Image"); float gm = Math.Max(V(n, "Gamma"), 0.01f);
                        var o = new float[a.Length];
                        Parallel.For(0, a.Length, i => o[i] = MathF.Pow(Math.Max(a[i], 0), gm));
                        return o;
                    }
                    case "exposure":
                    {
                        var a = InputImage(n, "Image"); float k = MathF.Pow(2, V(n, "Exposure"));
                        var o = new float[a.Length];
                        Parallel.For(0, a.Length, i => o[i] = a[i] * k);
                        return o;
                    }
                    case "invert":
                    {
                        var a = InputImage(n, "Color"); float fac = Math.Clamp(V(n, "Fac"), 0, 1);
                        var o = new float[a.Length];
                        Parallel.For(0, a.Length, i => { float s = ToSrgb(a[i]); o[i] = ToLin(s + ((1 - Math.Clamp(s, 0, 1)) - s) * fac); });
                        return o;
                    }
                    case "tint":
                    {
                        var a = InputImage(n, "Image"); var lift = InputValue(n, "Lift"); var gam = InputValue(n, "Gamma"); var gain = InputValue(n, "Gain");
                        var o = new float[a.Length];
                        Parallel.For(0, w * h, i =>
                        {
                            for (int c = 0; c < 3; c++)
                            {
                                float x = ToSrgb(a[i * 3 + c]);
                                x = (x + (lift[c] - 1) * (1 - x)) * gain[c];
                                x = MathF.Pow(Math.Max(x, 0), 1 / Math.Max(gam[c], 0.01f));
                                o[i * 3 + c] = ToLin(x);
                            }
                        });
                        return o;
                    }
                    case "blur": return Blur(InputImage(n, "Image"), w, h, V(n, "Size"));
                    case "denoise": return Denoise(InputImage(n, "Image"), w, h, V(n, "Strength"), (int)V(n, "Radius"));
                    case "glare": return Glare(InputImage(n, "Image"), w, h, (int)MathF.Round(V(n, "Type")), V(n, "Threshold"), V(n, "Intensity"), V(n, "Size"));
                    case "sharpen": return Sharpen(InputImage(n, "Image"), w, h, V(n, "Amount"));
                    case "vignette": return Vignette(InputImage(n, "Image"), w, h, V(n, "Amount"), V(n, "Softness"));
                    case "grain": return Grain(InputImage(n, "Image"), w, h, V(n, "Amount"), (int)V(n, "Seed") + _frame * 7919);
                    case "lens": return Lens(InputImage(n, "Image"), w, h, V(n, "Distortion"), V(n, "Dispersion"));
                    case "transform":
                    {
                        var a = InputImage(n, "Image");
                        float tx = V(n, "X"), ty = V(n, "Y"), ang = V(n, "Angle") * MathF.PI / 180, sc = Math.Max(V(n, "Scale"), 0.01f);
                        float cs = MathF.Cos(-ang), sn = MathF.Sin(-ang), cx = w * 0.5f, cy = h * 0.5f;
                        var o = new float[a.Length];
                        Parallel.For(0, h, y =>
                        {
                            for (int x = 0; x < w; x++)
                            {
                                float dx = (x + 0.5f - cx - tx) / sc, dy = (y + 0.5f - cy + ty) / sc;
                                float sx = dx * cs - dy * sn + cx, sy = dx * sn + dy * cs + cy;
                                int i = y * w + x;
                                if (sx < 0 || sy < 0 || sx >= w || sy >= h) { o[i * 3] = o[i * 3 + 1] = o[i * 3 + 2] = 0; continue; }
                                for (int c = 0; c < 3; c++) o[i * 3 + c] = Sample(a, w, h, sx - 0.5f, sy - 0.5f, c);
                            }
                        });
                        return o;
                    }
                    case "flip":
                    {
                        var a = InputImage(n, "Image"); int axis = (int)MathF.Round(V(n, "Axis"));
                        var o = new float[a.Length];
                        Parallel.For(0, h, y =>
                        {
                            for (int x = 0; x < w; x++)
                            {
                                int sx = axis is 0 or 2 ? w - 1 - x : x, sy = axis is 1 or 2 ? h - 1 - y : y;
                                int i = y * w + x, j = sy * w + sx;
                                o[i * 3] = a[j * 3]; o[i * 3 + 1] = a[j * 3 + 1]; o[i * 3 + 2] = a[j * 3 + 2];
                            }
                        });
                        return o;
                    }
                    case "rgb2bw":
                    {
                        var a = InputImage(n, "Image");
                        var o = new float[a.Length];
                        Parallel.For(0, w * h, i => { float l = Lum(a, i); o[i * 3] = o[i * 3 + 1] = o[i * 3 + 2] = l; });
                        return o;
                    }
                }
                return Flat(0, 0, 0);
            }

            static void RgbToHsv(float r, float g, float b, out float h, out float s, out float v)
            {
                float mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b)), d = mx - mn;
                v = mx; s = mx > 1e-6f ? d / mx : 0;
                if (d < 1e-6f) { h = 0; return; }
                if (mx == r) h = ((g - b) / d + 6) % 6;
                else if (mx == g) h = (b - r) / d + 2;
                else h = (r - g) / d + 4;
                h /= 6;
            }

            static void HsvToRgb(float h, float s, float v, out float r, out float g, out float b)
            {
                float hh = h * 6, c = v * s, x = c * (1 - Math.Abs(hh % 2 - 1)), m = v - c;
                (r, g, b) = (int)hh switch { 0 => (c, x, 0f), 1 => (x, c, 0f), 2 => (0f, c, x), 3 => (0f, x, c), 4 => (x, 0f, c), _ => (c, 0f, x) };
                r += m; g += m; b += m;
            }
        }
    }
}
