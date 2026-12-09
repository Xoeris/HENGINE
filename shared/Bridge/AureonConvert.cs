using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Any imported model's material -> an Aureon USR graph. Every import goes through here (glTF / GLB, FBX, OBJ + MTL), so a model
    // arrives with Aureon USR on it - never a bare colour - and what the file carries is wired the way the Material panel and the
    // Shader Graph already understand:
    //   base colour map (x factor)     Image -> [Multiply] -> Base            alpha channel -> Alpha (+ Clip for MASK)
    //   metal / roughness              packed map: Image -> Separate (G -> Spread, B -> Metal); or separate grey maps
    //   normal map / bump (height) map Image -> Normal Map / Bump -> Relief
    //   occlusion                      R of the packed map (ORM) or its own map -> Occlusion (ambient light only)
    //   emission                       Image or colour -> Emission, Emission Strength
    //   clearcoat, sheen, anisotropy, transmission, specular level / IOR (-> Lustre)
    // A material samples at most four images; when a file has more, the least visible ones are dropped (and reported).
    // What Aureon cannot hold is returned as notes instead of being lost silently.
    public static class AureonConvert
    {
        public const int MaxImages = 4;

        public static ShaderGraph From(IOMaterial m, List<string>? notes = null)
        {
            if (m.AureonJson != null) return ShaderGraph.FromJson(m.AureonJson);   // a .hetrd material is already Aureon USR
            string tag = m.Name.Length > 0 ? m.Name + ": " : "";
            foreach (var n in m.Notes) notes?.Add(tag + n);
            var g = new ShaderGraph();
            var aureon = g.AddNode("aureon", 600, 140);
            var output = g.AddNode("output", 880, 160);
            g.Connect(aureon.Id, "Aureon", output.Id, "Surface");

            int slots = 0;
            var byPath = new Dictionary<string, GraphNode>(StringComparer.OrdinalIgnoreCase);
            // an Image / Video Texture node for a file (one node per file: an ORM map serves several inputs)
            GraphNode? Img(string? path, string what)
            {
                if (string.IsNullOrEmpty(path)) return null;
                if (byPath.TryGetValue(path, out var have)) return have;
                if (!File.Exists(path)) { notes?.Add($"{tag}{what} map not found: {Path.GetFileName(path)}"); return null; }
                if (slots >= MaxImages) { notes?.Add($"{tag}{what} map dropped: a material samples at most {MaxImages} images ({Path.GetFileName(path)})"); return null; }
                var n = g.AddNode(ShaderNodeLibrary.IsVideoFile(path) ? "video" : "image", 40, 40 + 170 * slots);
                n.Strings["Image"] = path;
                slots++;
                return byPath[path] = n;
            }
            static bool NotOne(float f) => Math.Abs(f - 1f) > 0.01f;
            static bool NotWhite(float[] c) => c.Any(x => Math.Abs(x - 1f) > 0.01f);

            // a float from a node's output, scaled by a factor when it is not 1
            int mulRow = 0;
            void Scalar(GraphNode from, string fromPort, string toPort, float factor)
            {
                if (!NotOne(factor)) { g.Connect(from.Id, fromPort, aureon.Id, toPort); return; }
                var mul = g.AddNode("math_mul", 420, 300 + 90 * mulRow++);
                mul.Values["B"] = new[] { factor };
                g.Connect(from.Id, fromPort, mul.Id, "A");
                g.Connect(mul.Id, "Value", aureon.Id, toPort);
            }

            // ── Essence: base colour (and its opacity) ──
            var baseImg = Img(m.BaseTex, "Base colour");
            if (baseImg != null)
            {
                if (NotWhite(m.Base))
                {
                    var tint = g.AddNode("color", 160, 300); tint.Values["Color"] = (float[])m.Base.Clone();
                    var mul = g.AddNode("multiply", 360, 80);
                    g.Connect(baseImg.Id, "Color", mul.Id, "A"); g.Connect(tint.Id, "Color", mul.Id, "B");
                    g.Connect(mul.Id, "Color", aureon.Id, "Base");
                }
                else g.Connect(baseImg.Id, "Color", aureon.Id, "Base");
            }
            else
            {
                var c = g.AddNode("color", 40, 40); c.Values["Color"] = (float[])m.Base.Clone();
                g.Connect(c.Id, "Color", aureon.Id, "Base");
            }
            // opacity: the colour map's alpha channel when the file says it is a cut-out / blended surface, else the constant
            if (m.AlphaMode != "OPAQUE" && baseImg != null) Scalar(baseImg, "Alpha", "Alpha", m.Alpha);
            else if (m.Alpha < 0.999f) aureon.Values["Alpha"] = new[] { Math.Clamp(m.Alpha, 0f, 1f) };
            if (m.AlphaMode == "MASK") aureon.Values["Clip"] = new[] { Math.Clamp(m.AlphaCutoff, 0.01f, 1f) };

            // ── Reflectance / Surface: metal and roughness ──
            var mrImg = Img(m.MetalRoughTex, "Metal / roughness");
            if (mrImg != null)
            {
                var sep = g.AddNode("separate", 300, 440);
                g.Connect(mrImg.Id, "Color", sep.Id, "Vector");
                Scalar(sep, "Y", "Spread", m.Roughness);   // glTF: G = roughness
                Scalar(sep, "Z", "Metal", m.Metallic);     //       B = metal
                if (m.OcclusionTex != null && string.Equals(m.OcclusionTex, m.MetalRoughTex, StringComparison.OrdinalIgnoreCase))
                    Occlusion(g, aureon, sep, "X", m.OcclusionStrength);   // ORM: R = occlusion
            }
            else
            {
                var roughImg = Img(m.RoughTex, "Roughness");
                if (roughImg != null) Scalar(roughImg, "Color", "Spread", 1f); else aureon.Values["Spread"] = new[] { Math.Clamp(m.Roughness, 0f, 1f) };
                var metalImg = Img(m.MetalTex, "Metal");
                if (metalImg != null) Scalar(metalImg, "Color", "Metal", 1f); else aureon.Values["Metal"] = new[] { Math.Clamp(m.Metallic, 0f, 1f) };
            }

            // ── Relief: a normal map, or a height map as a bump ──
            var nImg = Img(m.NormalTex, "Normal");
            if (nImg != null)
            {
                var nm = g.AddNode("normal_map", 380, 440);
                nm.Values["Strength"] = new[] { Math.Clamp(m.NormalScale, 0f, 3f) };
                g.Connect(nImg.Id, "Color", nm.Id, "Color");
                g.Connect(nm.Id, "Normal", aureon.Id, "Relief");
            }
            else if (m.BumpTex != null)
            {
                var bImg = Img(m.BumpTex, "Bump");
                if (bImg != null)
                {
                    var bump = g.AddNode("bump", 380, 440);
                    bump.Values["Strength"] = new[] { Math.Clamp(m.BumpScale, 0f, 5f) };
                    g.Connect(bImg.Id, "Color", bump.Id, "Height");
                    g.Connect(bump.Id, "Normal", aureon.Id, "Relief");
                }
            }

            // ── Radiance: emission ──
            bool emissive = m.Emissive.Any(x => x > 0.001f);
            if (m.Unlit)
            {
                // unlit: the surface is its own colour - shown as emission with no base reflectance
                if (baseImg != null) g.Connect(baseImg.Id, "Color", aureon.Id, "Emission");
                else aureon.Values["Emission"] = (float[])m.Base.Clone();
                aureon.Values["Emission Strength"] = new[] { 1f };
                g.Links.RemoveAll(l => l.ToNode == aureon.Id && l.ToPort == "Base");
                aureon.Values["Base"] = new[] { 0f, 0f, 0f };
                notes?.Add(tag + "unlit material shown as pure emission");
            }
            else if (emissive)
            {
                var eImg = Img(m.EmissiveTex, "Emissive");
                if (eImg != null)
                {
                    if (NotWhite(m.Emissive))
                    {
                        var tint = g.AddNode("color", 160, 560); tint.Values["Color"] = (float[])m.Emissive.Clone();
                        var mul = g.AddNode("multiply", 360, 560);
                        g.Connect(eImg.Id, "Color", mul.Id, "A"); g.Connect(tint.Id, "Color", mul.Id, "B");
                        g.Connect(mul.Id, "Color", aureon.Id, "Emission");
                    }
                    else g.Connect(eImg.Id, "Color", aureon.Id, "Emission");
                }
                else aureon.Values["Emission"] = (float[])m.Emissive.Clone();
                aureon.Values["Emission Strength"] = new[] { Math.Clamp(m.EmissiveStrength, 0f, 20f) };
            }
            else if (m.EmissiveTex != null) notes?.Add(tag + "emissive map ignored (the emissive factor is black)");

            // ── Occlusion on its own map ──
            if (m.OcclusionTex != null && !string.Equals(m.OcclusionTex, m.MetalRoughTex, StringComparison.OrdinalIgnoreCase))
            {
                var oImg = Img(m.OcclusionTex, "Occlusion");
                if (oImg != null) Occlusion(g, aureon, oImg, "Color", m.OcclusionStrength);
            }

            // ── the rest: scalars Aureon has an input for ──
            if (m.Transmission > 0.001f) aureon.Values["Transmission"] = new[] { Math.Clamp(m.Transmission, 0f, 1f) };
            if (m.Clearcoat > 0.001f) { aureon.Values["Clearcoat"] = new[] { Math.Clamp(m.Clearcoat, 0f, 1f) }; aureon.Values["Coat Spread"] = new[] { Math.Clamp(m.ClearcoatRough, 0f, 1f) }; }
            if (m.Sheen > 0.001f) aureon.Values["Sheen"] = new[] { Math.Clamp(m.Sheen, 0f, 1f) };
            if (m.Anisotropy > 0.001f) aureon.Values["Anisotropy"] = new[] { Math.Clamp(m.Anisotropy, 0f, 0.95f) };
            // Lustre is the specular level: 0.5 = the 4% reflectance of IOR 1.5. Any IOR / specular factor maps onto it.
            float f0 = MathF.Pow((m.Ior - 1f) / (m.Ior + 1f), 2f);
            float lustre = Math.Clamp(f0 / 0.08f * m.SpecularLevel, 0f, 1f);
            if (Math.Abs(lustre - 0.5f) > 0.01f) aureon.Values["Lustre"] = new[] { lustre };
            return g;
        }

        // occlusion into the Occlusion input; strength s < 1 lifts the map toward white (glTF: 1 + s * (ao - 1))
        static void Occlusion(ShaderGraph g, GraphNode aureon, GraphNode from, string fromPort, float strength)
        {
            if (strength < 0.99f)
            {
                var map = g.AddNode("maprange", 380, 620);
                map.Values["From Min"] = new[] { 0f }; map.Values["From Max"] = new[] { 1f };
                map.Values["To Min"] = new[] { 1f - Math.Clamp(strength, 0f, 1f) }; map.Values["To Max"] = new[] { 1f };
                g.Connect(from.Id, fromPort, map.Id, "Value");
                g.Connect(map.Id, "Result", aureon.Id, "Occlusion");
            }
            else g.Connect(from.Id, fromPort, aureon.Id, "Occlusion");
        }
    }
}
