using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Scene import / export: glTF 2.0 (.gltf / .glb), FBX (binary 7.x), Wavefront OBJ (+ .mtl), STL (binary / ASCII)
    // and PLY (ASCII / binary). Everything goes through IOScene, a format-neutral list of mesh objects.
    //
    // Units: files are in metres with Y up (glTF's convention). The editor stores meshes at twice the viewport
    // scale (a vertex v shows at 0.5 v), so meshes are halved on export and doubled on import; object transforms
    // (position / Euler XYZ degrees applied as Rz*Ry*Rx / scale) are the viewport's own.
    // Everything an imported file says about a surface, in one format-neutral place. AureonConvert turns it into an Aureon USR graph.
    // Colours are display (sRGB) values like the rest of the editor; maps are file paths (embedded images are extracted by the reader).
    public sealed class IOMaterial
    {
        public string Name = "";
        public float[] Base = { 0.8f, 0.8f, 0.8f };      // base colour factor
        public float Alpha = 1f;
        public string? BaseTex;                           // colour (its alpha channel is the opacity when AlphaMode is MASK / BLEND)
        public string? MetalRoughTex;                     // packed like glTF: G = roughness, B = metal (R = occlusion when OcclusionTex is the same file)
        public string? MetalTex, RoughTex;                // separate grey maps (OBJ / FBX)
        public string? NormalTex, BumpTex;                // tangent-space normal map / height (bump) map
        public string? OcclusionTex, EmissiveTex;
        public float Metallic, Roughness = 0.5f;
        public float NormalScale = 1f, BumpScale = 1f, OcclusionStrength = 1f;
        public float[] Emissive = { 0, 0, 0 };
        public float EmissiveStrength = 1f;
        public string AlphaMode = "OPAQUE";               // OPAQUE | MASK | BLEND
        public float AlphaCutoff = 0.5f;
        public float Transmission, Ior = 1.5f, SpecularLevel = 1f, Clearcoat, ClearcoatRough = 0.1f, Sheen, Anisotropy;   // SpecularLevel: x the default 4% reflectance
        public bool DoubleSided, Unlit;
        public List<string> Notes = new();                // what the file asked for that Aureon cannot represent
        public string? AureonJson;                        // a complete Aureon USR graph (.hetrd): used as it is, nothing is converted
        public IOMaterial Clone()
        {
            var c = (IOMaterial)MemberwiseClone();
            c.Base = (float[])Base.Clone(); c.Emissive = (float[])Emissive.Clone(); c.Notes = new List<string>(Notes);
            return c;
        }
    }

    public sealed class IOObject
    {
        public IOMaterial? Material;                          // the file's material (null: none - STL, bare PLY)
        public string Name = "Object";
        public PolyData Poly = new();                         // editor units (2x metres), UVs per face corner
        public float[] Transform = { 0, 0, 0, 0, 0, 0, 1, 1, 1 };
        public float[] Color = { 0.8f, 0.8f, 0.8f };          // display (sRGB) colour
        public float Metallic, Roughness = 0.5f;
        public string? TexturePath;                           // base colour image
        public string? AureonJson;                            // the object's own Aureon USR graph, when it has one (exported to .hetrd whole)
        // per-frame transforms for animation export (glTF), index 0 = FrameStart
        public List<float[]>? Frames;
    }

    public sealed class IOScene
    {
        public List<IOObject> Objects = new();
        public List<string> Warnings = new();
        public float Fps = 24;
    }

    public static partial class SceneIO
    {
        public static readonly string[] ImportExtensions = { ".gltf", ".glb", ".fbx", ".obj", ".stl", ".ply", ".dae", ".x3d", ".usd", ".usda", ".usdc", ".usdz", ".abc", ".step", ".stp", ".hetrd" };
        public static readonly string[] ExportExtensions = { ".hetrd", ".glb", ".gltf", ".fbx", ".obj", ".stl", ".ply" };
        static readonly CultureInfo CI = CultureInfo.InvariantCulture;

        public static IOScene Import(string path)
        {
            var scene = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".gltf" or ".glb" => Gltf.Read(path),
                ".fbx" => Fbx.Read(path),
                ".obj" => Obj.Read(path),
                ".stl" => Stl.Read(path),
                ".ply" => Ply.Read(path),
                ".dae" => Dae.Read(path),
                ".x3d" => X3d.Read(path),
                ".abc" => Abc.Read(path),
                ".step" or ".stp" => Step.Read(path),
                ".hetrd" => Hetrd.Read(path),
                ".usd" or ".usda" or ".usdc" or ".usdz" => Usd.Read(path),
                _ => throw new NotSupportedException("unsupported file type " + Path.GetExtension(path)),
            };
            foreach (var o in scene.Objects) o.Poly.Validate();
            return scene;
        }

        public static void Export(IOScene scene, string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".glb": Gltf.Write(scene, path, binary: true); break;
                case ".gltf": Gltf.Write(scene, path, binary: false); break;
                case ".fbx": Fbx.Write(scene, path); break;
                case ".obj": Obj.Write(scene, path); break;
                case ".stl": Stl.Write(scene, path); break;
                case ".ply": Ply.Write(scene, path); break;
                case ".hetrd": Hetrd.Write(scene, path); break;
                default: throw new NotSupportedException("unsupported file type " + Path.GetExtension(path));
            }
        }

        // ── shared helpers ──
        static float SrgbToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        static float LinearToSrgb(float c) => c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(Math.Clamp(c, 0, 1), 1 / 2.4f) - 0.055f;

        // object transform -> world matrix (row-vector System.Numerics convention: p' = p * M), mesh already halved
        static Matrix4x4 WorldMatrix(float[] t)
        {
            var q = PhysicsMath.FromEuler(t[3], t[4], t[5]);
            return Matrix4x4.CreateScale(t[6], t[7], t[8]) * Matrix4x4.CreateFromQuaternion(q) * Matrix4x4.CreateTranslation(t[0], t[1], t[2]);
        }

        // world matrix -> object transform (drops shear)
        static float[] FromMatrix(Matrix4x4 m)
        {
            if (!Matrix4x4.Decompose(m, out var s, out var q, out var tr))
            {
                s = new Vector3(new Vector3(m.M11, m.M12, m.M13).Length(), new Vector3(m.M21, m.M22, m.M23).Length(), new Vector3(m.M31, m.M32, m.M33).Length());
                q = Quaternion.Identity; tr = m.Translation;
            }
            var e = PhysicsMath.ToEuler(q);
            return new[] { tr.X, tr.Y, tr.Z, e.X, e.Y, e.Z, s.X, s.Y, s.Z };
        }

        // world-space triangle soup of an object (metres), with per-corner UVs
        static (List<Vector3> pos, List<Vector2>? uv) WorldTriangles(IOObject o)
        {
            var m = WorldMatrix(o.Transform);
            var p = o.Poly;
            var pos = new List<Vector3>();
            var uv = p.UVs != null ? new List<Vector2>() : null;
            int k = 0;
            foreach (int n in p.FaceSizes)
            {
                if (n >= 3)
                    for (int i = 1; i + 1 < n; i++)
                        foreach (int c in new[] { k, k + i, k + i + 1 })
                        {
                            int vi = p.Indices[c];
                            pos.Add(Vector3.Transform(new Vector3(p.Verts[vi * 3], p.Verts[vi * 3 + 1], p.Verts[vi * 3 + 2]) * 0.5f, m));
                            uv?.Add(new Vector2(p.UVs![c * 2], p.UVs[c * 2 + 1]));
                        }
                k += n;
            }
            return (pos, uv);
        }

        // welds a triangle soup (metres) into a PolyData (editor units)
        static PolyData Weld(IReadOnlyList<Vector3> tris, IReadOnlyList<Vector2>? uvs = null)
        {
            var map = new Dictionary<(int, int, int), int>();
            var verts = new List<float>();
            var faces = new List<int[]>();
            for (int t = 0; t + 2 < tris.Count; t += 3)
            {
                var f = new int[3];
                for (int c = 0; c < 3; c++)
                {
                    var v = tris[t + c];
                    var key = ((int)MathF.Round(v.X * 1e5f), (int)MathF.Round(v.Y * 1e5f), (int)MathF.Round(v.Z * 1e5f));
                    if (!map.TryGetValue(key, out int id)) { id = verts.Count / 3; verts.Add(v.X * 2); verts.Add(v.Y * 2); verts.Add(v.Z * 2); map[key] = id; }
                    f[c] = id;
                }
                if (f[0] != f[1] && f[1] != f[2] && f[0] != f[2]) faces.Add(f);
            }
            var p = PolyData.FromFaces(verts, faces);
            if (uvs != null && uvs.Count == tris.Count) p.UVs = uvs.SelectMany(u => new[] { u.X, u.Y }).ToArray();
            return p;
        }

        // Z-up (STL, most CAD) -> Y-up
        static Vector3 ZUp(Vector3 v) => new(v.X, v.Z, -v.Y);

        sealed class GltfBucket
        {
            public List<float> Verts = new(); public List<int[]> Faces = new(); public List<float> Uvs = new();
            public bool AnyUv; public float[] ColSum = new float[3]; public int ColN;
        }

        // the older single-value fields (exporters, the plain-colour fallback) follow the rich material
        static void SyncLegacy(IOObject o)
        {
            if (o.Material is not { } m) return;
            o.Color = (float[])m.Base.Clone(); o.Metallic = m.Metallic; o.Roughness = m.Roughness; o.TexturePath = m.BaseTex;
        }

        static string Unique(string name, HashSet<string> used)
        {
            name = string.IsNullOrWhiteSpace(name) ? "Object" : name.Trim();
            string n = name;
            for (int i = 1; used.Contains(n); i++) n = $"{name}.{i:D3}";
            used.Add(n);
            return n;
        }

        // ════════════════════════════════════════ glTF 2.0 ════════════════════════════════════════
        static class Gltf
        {
            public static IOScene Read(string path)
            {
                var scene = new IOScene();
                byte[] file = File.ReadAllBytes(path);
                JsonNode root;
                byte[]? glbBin = null;
                if (file.Length >= 12 && BitConverter.ToUInt32(file, 0) == 0x46546C67)   // "glTF"
                {
                    int off = 12;
                    root = null!;
                    while (off + 8 <= file.Length)
                    {
                        int len = BitConverter.ToInt32(file, off); uint type = BitConverter.ToUInt32(file, off + 4);
                        if (type == 0x4E4F534A) root = JsonNode.Parse(Encoding.UTF8.GetString(file, off + 8, len))!;
                        else if (type == 0x004E4942) glbBin = file.AsSpan(off + 8, len).ToArray();
                        off += 8 + len;
                    }
                    if (root == null) throw new InvalidDataException("GLB has no JSON chunk");
                }
                else root = JsonNode.Parse(file)!;

                string dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
                var buffers = new List<byte[]>();
                foreach (var b in root["buffers"]?.AsArray() ?? new JsonArray())
                {
                    string? uri = b!["uri"]?.GetValue<string>();
                    if (uri == null) buffers.Add(glbBin ?? Array.Empty<byte>());
                    else if (uri.StartsWith("data:")) buffers.Add(Convert.FromBase64String(uri[(uri.IndexOf(',') + 1)..]));
                    else buffers.Add(File.ReadAllBytes(Path.Combine(dir, Uri.UnescapeDataString(uri))));
                }
                var views = root["bufferViews"]?.AsArray() ?? new JsonArray();
                var accessors = root["accessors"]?.AsArray() ?? new JsonArray();

                float[] ReadAccessor(int index, out int comps)
                {
                    var a = accessors[index]!;
                    int count = a["count"]!.GetValue<int>();
                    comps = a["type"]!.GetValue<string>() switch { "SCALAR" => 1, "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, "MAT4" => 16, _ => 1 };
                    int ct = a["componentType"]!.GetValue<int>();
                    int csize = ct switch { 5120 or 5121 => 1, 5122 or 5123 => 2, _ => 4 };
                    bool normalized = a["normalized"]?.GetValue<bool>() ?? false;
                    var outv = new float[count * comps];
                    if (a["bufferView"] == null) return outv;   // sparse-only / zero accessor
                    var v = views[a["bufferView"]!.GetValue<int>()]!;
                    byte[] buf = buffers[v["buffer"]!.GetValue<int>()];
                    int start = (v["byteOffset"]?.GetValue<int>() ?? 0) + (a["byteOffset"]?.GetValue<int>() ?? 0);
                    int stride = v["byteStride"]?.GetValue<int>() ?? comps * csize;
                    for (int i = 0; i < count; i++)
                        for (int c = 0; c < comps; c++)
                        {
                            int o = start + i * stride + c * csize;
                            float val = ct switch
                            {
                                5126 => BitConverter.ToSingle(buf, o),
                                5125 => BitConverter.ToUInt32(buf, o),
                                5123 => normalized ? BitConverter.ToUInt16(buf, o) / 65535f : BitConverter.ToUInt16(buf, o),
                                5122 => normalized ? Math.Max(BitConverter.ToInt16(buf, o) / 32767f, -1) : BitConverter.ToInt16(buf, o),
                                5121 => normalized ? buf[o] / 255f : buf[o],
                                5120 => normalized ? Math.Max((sbyte)buf[o] / 127f, -1) : (sbyte)buf[o],
                                _ => 0,
                            };
                            outv[i * comps + c] = val;
                        }
                    return outv;
                }

                // images: extracted to files so the shader graph's Image Texture can load them
                string ImagePath(int texIndex)
                {
                    var tex = root["textures"]?[texIndex];
                    if (tex?["source"] == null) return "";
                    var img = root["images"]![tex["source"]!.GetValue<int>()]!;
                    string? uri = img["uri"]?.GetValue<string>();
                    if (uri != null && !uri.StartsWith("data:")) return Path.Combine(dir, Uri.UnescapeDataString(uri));
                    byte[] data;
                    string mime = img["mimeType"]?.GetValue<string>() ?? "image/png";
                    if (uri != null) { data = Convert.FromBase64String(uri[(uri.IndexOf(',') + 1)..]); if (uri.StartsWith("data:image/jpeg")) mime = "image/jpeg"; }
                    else
                    {
                        var v = views[img["bufferView"]!.GetValue<int>()]!;
                        data = buffers[v["buffer"]!.GetValue<int>()].AsSpan(v["byteOffset"]?.GetValue<int>() ?? 0, v["byteLength"]!.GetValue<int>()).ToArray();
                    }
                    string outDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HENGINE", "imported");
                    Directory.CreateDirectory(outDir);
                    string hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(data))[..16];
                    string outPath = Path.Combine(outDir, hash + (mime.Contains("jpeg") ? ".jpg" : ".png"));
                    if (!File.Exists(outPath)) File.WriteAllBytes(outPath, data);
                    return outPath;
                }

                var nodes = root["nodes"]?.AsArray() ?? new JsonArray();
                var meshes = root["meshes"]?.AsArray() ?? new JsonArray();
                var materials = root["materials"]?.AsArray() ?? new JsonArray();
                var used = new HashSet<string>();
                var matCache = new Dictionary<int, IOMaterial>();

                // glTF material -> IOMaterial: metallic-roughness core plus the KHR_materials_* extensions Aureon has a place for
                IOMaterial ReadMaterial(int mi)
                {
                    if (matCache.TryGetValue(mi, out var cached)) return cached;
                    var mat = materials[mi]!;
                    var m = new IOMaterial { Name = mat["name"]?.GetValue<string>() ?? "" };
                    string? Tex(JsonNode? tn)
                    {
                        if (tn?["index"] is not JsonNode ti) return null;
                        try { var p = ImagePath(ti.GetValue<int>()); return string.IsNullOrEmpty(p) ? null : p; }
                        catch (Exception ex) { scene.Warnings.Add("texture: " + ex.Message); return null; }
                    }
                    float Num(JsonNode? n, float d) => n != null ? n.GetValue<float>() : d;
                    var pbr = mat["pbrMetallicRoughness"];
                    if (pbr?["baseColorFactor"]?.AsArray() is { Count: >= 3 } bc)
                    {
                        m.Base = new[] { LinearToSrgb(bc[0]!.GetValue<float>()), LinearToSrgb(bc[1]!.GetValue<float>()), LinearToSrgb(bc[2]!.GetValue<float>()) };
                        if (bc.Count > 3) m.Alpha = bc[3]!.GetValue<float>();
                    }
                    else m.Base = new[] { 1f, 1f, 1f };
                    m.Metallic = Num(pbr?["metallicFactor"], 1f);
                    m.Roughness = Num(pbr?["roughnessFactor"], 1f);
                    m.BaseTex = Tex(pbr?["baseColorTexture"]);
                    m.MetalRoughTex = Tex(pbr?["metallicRoughnessTexture"]);
                    m.NormalTex = Tex(mat["normalTexture"]); m.NormalScale = Num(mat["normalTexture"]?["scale"], 1f);
                    m.OcclusionTex = Tex(mat["occlusionTexture"]); m.OcclusionStrength = Num(mat["occlusionTexture"]?["strength"], 1f);
                    m.EmissiveTex = Tex(mat["emissiveTexture"]);
                    if (mat["emissiveFactor"]?.AsArray() is { Count: >= 3 } ef)
                        m.Emissive = new[] { LinearToSrgb(ef[0]!.GetValue<float>()), LinearToSrgb(ef[1]!.GetValue<float>()), LinearToSrgb(ef[2]!.GetValue<float>()) };
                    m.AlphaMode = mat["alphaMode"]?.GetValue<string>() ?? "OPAQUE";
                    m.AlphaCutoff = Num(mat["alphaCutoff"], 0.5f);
                    m.DoubleSided = mat["doubleSided"]?.GetValue<bool>() ?? false;
                    var ext = mat["extensions"];
                    if (ext != null)
                    {
                        if (ext["KHR_materials_emissive_strength"] is JsonNode es) m.EmissiveStrength = Num(es["emissiveStrength"], 1f);
                        if (ext["KHR_materials_ior"] is JsonNode ior) m.Ior = Num(ior["ior"], 1.5f);
                        if (ext["KHR_materials_transmission"] is JsonNode tr) m.Transmission = Num(tr["transmissionFactor"], 0f);
                        if (ext["KHR_materials_clearcoat"] is JsonNode cc) { m.Clearcoat = Num(cc["clearcoatFactor"], 0f); m.ClearcoatRough = Num(cc["clearcoatRoughnessFactor"], 0f); }
                        if (ext["KHR_materials_sheen"] is JsonNode sh && sh["sheenColorFactor"]?.AsArray() is { Count: >= 3 } sc)
                            m.Sheen = Math.Clamp((sc[0]!.GetValue<float>() + sc[1]!.GetValue<float>() + sc[2]!.GetValue<float>()) / 3f, 0f, 1f);
                        if (ext["KHR_materials_specular"] is JsonNode sp) m.SpecularLevel = Num(sp["specularFactor"], 1f);
                        if (ext["KHR_materials_anisotropy"] is JsonNode an) m.Anisotropy = Math.Clamp(Num(an["anisotropyStrength"], 0f), 0f, 0.95f);
                        if (ext["KHR_materials_unlit"] != null) m.Unlit = true;
                        if (ext["KHR_materials_volume"] != null) m.Notes.Add("volume (thickness / attenuation) is not represented: the material stays a thin surface");
                        if (ext["KHR_materials_iridescence"] != null) m.Notes.Add("iridescence is not represented");
                        if (ext["KHR_texture_transform"] != null || pbr?["baseColorTexture"]?["extensions"]?["KHR_texture_transform"] != null) m.Notes.Add("texture transforms (offset / scale / rotation) are ignored");
                    }
                    return matCache[mi] = m;
                }

                Matrix4x4 Local(JsonNode n)
                {
                    if (n["matrix"] is JsonArray ma)
                    {
                        var m = ma.Select(x => x!.GetValue<float>()).ToArray();   // column-major = row-vector layout
                        return new Matrix4x4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
                    }
                    var t = n["translation"]?.AsArray().Select(x => x!.GetValue<float>()).ToArray() ?? new float[] { 0, 0, 0 };
                    var r = n["rotation"]?.AsArray().Select(x => x!.GetValue<float>()).ToArray() ?? new float[] { 0, 0, 0, 1 };
                    var s = n["scale"]?.AsArray().Select(x => x!.GetValue<float>()).ToArray() ?? new float[] { 1, 1, 1 };
                    return Matrix4x4.CreateScale(s[0], s[1], s[2]) * Matrix4x4.CreateFromQuaternion(new Quaternion(r[0], r[1], r[2], r[3]))
                           * Matrix4x4.CreateTranslation(t[0], t[1], t[2]);
                }

                void Visit(int ni, Matrix4x4 parent)
                {
                    var n = nodes[ni]!;
                    var world = Local(n) * parent;
                    if (n["mesh"] != null)
                    {
                        var mesh = meshes[n["mesh"]!.GetValue<int>()]!;
                        // one object per material: a mesh with several materials is split, so each part keeps its own look
                        var buckets = new Dictionary<int, GltfBucket>();
                        foreach (var prim in mesh["primitives"]!.AsArray())
                        {
                            int mode = prim!["mode"]?.GetValue<int>() ?? 4;
                            if (mode != 4) { scene.Warnings.Add($"{mesh["name"]}: non-triangle primitive skipped"); continue; }
                            var attr = prim["attributes"]!;
                            if (attr["POSITION"] == null) continue;
                            int mi = prim["material"] != null ? prim["material"]!.GetValue<int>() : -1;
                            if (!buckets.TryGetValue(mi, out var bk)) buckets[mi] = bk = new GltfBucket();
                            var pos = ReadAccessor(attr["POSITION"]!.GetValue<int>(), out _);
                            float[]? tc = attr["TEXCOORD_0"] != null ? ReadAccessor(attr["TEXCOORD_0"]!.GetValue<int>(), out _) : null;
                            int ccomps = 3;
                            float[]? col = attr["COLOR_0"] != null ? ReadAccessor(attr["COLOR_0"]!.GetValue<int>(), out ccomps) : null;
                            int baseV = bk.Verts.Count / 3, vc = pos.Length / 3;
                            foreach (var p in pos) bk.Verts.Add(p * 2);
                            int[] idx = prim["indices"] != null ? ReadAccessor(prim["indices"]!.GetValue<int>(), out _).Select(x => (int)x).ToArray() : Enumerable.Range(0, vc).ToArray();
                            for (int i = 0; i + 2 < idx.Length; i += 3)
                            {
                                bk.Faces.Add(new[] { baseV + idx[i], baseV + idx[i + 1], baseV + idx[i + 2] });
                                for (int c = 0; c < 3; c++)
                                {
                                    int vi = idx[i + c];
                                    if (tc != null) { bk.Uvs.Add(tc[vi * 2]); bk.Uvs.Add(1 - tc[vi * 2 + 1]); bk.AnyUv = true; }   // glTF v runs down
                                    else { bk.Uvs.Add(0); bk.Uvs.Add(0); }
                                }
                            }
                            if (col != null) for (int i = 0; i < vc; i++) { bk.ColSum[0] += col[i * ccomps]; bk.ColSum[1] += col[i * ccomps + 1]; bk.ColSum[2] += col[i * ccomps + 2]; bk.ColN++; }
                        }
                        string baseName = n["name"]?.GetValue<string>() ?? mesh["name"]?.GetValue<string>() ?? "Mesh";
                        foreach (var (mi, bk) in buckets)
                        {
                            if (bk.Faces.Count == 0) continue;
                            var poly = PolyData.FromFaces(bk.Verts, bk.Faces);
                            if (bk.AnyUv) poly.UVs = bk.Uvs.ToArray();
                            IOMaterial? im = mi >= 0 ? ReadMaterial(mi).Clone() : null;
                            string nm = buckets.Count > 1 && im != null && im.Name.Length > 0 ? baseName + " " + im.Name : baseName;
                            var o = new IOObject { Name = Unique(nm, used), Poly = poly, Transform = FromMatrix(world), Material = im };
                            if (bk.ColN > 0)
                            {
                                // the viewport has no per-vertex colour channel: the average multiplies the base colour (when no colour map covers it)
                                im ??= o.Material = new IOMaterial { Base = new[] { 1f, 1f, 1f }, Roughness = 1f };
                                if (im.BaseTex == null)
                                    for (int k = 0; k < 3; k++) im.Base[k] = Math.Clamp(im.Base[k] * LinearToSrgb(bk.ColSum[k] / bk.ColN), 0f, 1f);
                                im.Notes.Add("vertex colours are averaged into the base colour (the viewport has no per-vertex colour channel)");
                            }
                            if (im != null) SyncLegacy(o);
                            scene.Objects.Add(o);
                        }
                    }
                    foreach (var c in n["children"]?.AsArray() ?? new JsonArray()) Visit(c!.GetValue<int>(), world);
                }

                int sceneIndex = root["scene"]?.GetValue<int>() ?? 0;
                var roots = root["scenes"]?[sceneIndex]?["nodes"]?.AsArray().Select(x => x!.GetValue<int>()).ToList()
                            ?? Enumerable.Range(0, nodes.Count).ToList();
                foreach (int r in roots) Visit(r, Matrix4x4.Identity);
                return scene;
            }

            public static void Write(IOScene scene, string path, bool binary)
            {
                var bin = new MemoryStream();
                var views = new JsonArray(); var accessors = new JsonArray();
                int AddView(byte[] data, int? target)
                {
                    while (bin.Length % 4 != 0) bin.WriteByte(0);
                    var v = new JsonObject { ["buffer"] = 0, ["byteOffset"] = bin.Length, ["byteLength"] = data.Length };
                    if (target is int t) v["target"] = t;
                    bin.Write(data);
                    views.Add(v);
                    return views.Count - 1;
                }
                int AddAccessor(float[] data, int comps, string type, bool minMax, int? target = 34962)
                {
                    var bytes = new byte[data.Length * 4];
                    Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
                    var a = new JsonObject { ["bufferView"] = AddView(bytes, target), ["componentType"] = 5126, ["count"] = data.Length / comps, ["type"] = type };
                    if (minMax && data.Length >= comps)
                    {
                        var mn = new JsonArray(); var mx = new JsonArray();
                        for (int c = 0; c < comps; c++)
                        {
                            float lo = float.MaxValue, hi = float.MinValue;
                            for (int i = c; i < data.Length; i += comps) { lo = Math.Min(lo, data[i]); hi = Math.Max(hi, data[i]); }
                            mn.Add(lo); mx.Add(hi);
                        }
                        a["min"] = mn; a["max"] = mx;
                    }
                    accessors.Add(a);
                    return accessors.Count - 1;
                }

                var nodes = new JsonArray(); var meshes = new JsonArray(); var materials = new JsonArray();
                var images = new JsonArray(); var textures = new JsonArray(); var animChannels = new JsonArray(); var animSamplers = new JsonArray();
                foreach (var o in scene.Objects)
                {
                    // un-indexed triangles: every corner has its own normal and UV (keeps hard edges and UV seams)
                    var p = o.Poly;
                    var pos = new List<float>(); var nrm = new List<float>(); var uv = new List<float>();
                    int k = 0;
                    foreach (int n in p.FaceSizes)
                    {
                        if (n >= 3)
                        {
                            Vector3 V(int c) { int vi = p.Indices[c]; return new Vector3(p.Verts[vi * 3], p.Verts[vi * 3 + 1], p.Verts[vi * 3 + 2]) * 0.5f; }
                            var fn = Vector3.Zero;   // Newell normal of the polygon
                            for (int i = 0; i < n; i++) { var a = V(k + i); var b = V(k + (i + 1) % n); fn += new Vector3((a.Y - b.Y) * (a.Z + b.Z), (a.Z - b.Z) * (a.X + b.X), (a.X - b.X) * (a.Y + b.Y)); }
                            fn = fn.LengthSquared() > 1e-20f ? Vector3.Normalize(fn) : Vector3.UnitY;
                            for (int i = 1; i + 1 < n; i++)
                                foreach (int c in new[] { k, k + i, k + i + 1 })
                                {
                                    var v = V(c);
                                    pos.AddRange(new[] { v.X, v.Y, v.Z });
                                    nrm.AddRange(new[] { fn.X, fn.Y, fn.Z });
                                    if (p.UVs != null) { uv.Add(p.UVs[c * 2]); uv.Add(1 - p.UVs[c * 2 + 1]); }
                                }
                        }
                        k += n;
                    }
                    if (pos.Count == 0) continue;
                    var attrs = new JsonObject
                    {
                        ["POSITION"] = AddAccessor(pos.ToArray(), 3, "VEC3", true),
                        ["NORMAL"] = AddAccessor(nrm.ToArray(), 3, "VEC3", false),
                    };
                    if (uv.Count > 0) attrs["TEXCOORD_0"] = AddAccessor(uv.ToArray(), 2, "VEC2", false);
                    var pbr = new JsonObject
                    {
                        ["baseColorFactor"] = new JsonArray(SrgbToLinear(o.Color[0]), SrgbToLinear(o.Color[1]), SrgbToLinear(o.Color[2]), 1f),
                        ["metallicFactor"] = o.Metallic, ["roughnessFactor"] = o.Roughness,
                    };
                    if (o.TexturePath != null && File.Exists(o.TexturePath))
                    {
                        byte[] img = File.ReadAllBytes(o.TexturePath);
                        string mime = Path.GetExtension(o.TexturePath).ToLowerInvariant() is ".jpg" or ".jpeg" ? "image/jpeg" : "image/png";
                        if (mime == "image/png" || mime == "image/jpeg")
                        {
                            images.Add(new JsonObject { ["bufferView"] = AddView(img, null), ["mimeType"] = mime });
                            textures.Add(new JsonObject { ["source"] = images.Count - 1 });
                            pbr["baseColorTexture"] = new JsonObject { ["index"] = textures.Count - 1 };
                            pbr["baseColorFactor"] = new JsonArray(1f, 1f, 1f, 1f);
                        }
                    }
                    materials.Add(new JsonObject { ["name"] = o.Name, ["pbrMetallicRoughness"] = pbr });
                    meshes.Add(new JsonObject { ["name"] = o.Name, ["primitives"] = new JsonArray(new JsonObject { ["attributes"] = attrs, ["material"] = materials.Count - 1 }) });
                    var t = o.Transform;
                    var q = PhysicsMath.FromEuler(t[3], t[4], t[5]);
                    nodes.Add(new JsonObject
                    {
                        ["name"] = o.Name, ["mesh"] = meshes.Count - 1,
                        ["translation"] = new JsonArray(t[0], t[1], t[2]), ["rotation"] = new JsonArray(q.X, q.Y, q.Z, q.W), ["scale"] = new JsonArray(t[6], t[7], t[8]),
                    });
                    int nodeIndex = nodes.Count - 1;

                    // animation: sampled every frame (linear), from the evaluated keyframes / simulation
                    if (o.Frames is { Count: > 1 } frames)
                    {
                        var times = frames.Select((_, i) => i / Math.Max(scene.Fps, 1)).ToArray();
                        int input = AddAccessor(times, 1, "SCALAR", true, null);
                        var tr = frames.SelectMany(f => new[] { f[0], f[1], f[2] }).ToArray();
                        var ro = frames.SelectMany(f => { var r = PhysicsMath.FromEuler(f[3], f[4], f[5]); return new[] { r.X, r.Y, r.Z, r.W }; }).ToArray();
                        var sc = frames.SelectMany(f => new[] { f[6], f[7], f[8] }).ToArray();
                        foreach (var (prop, data, comps, type) in new[] { ("translation", tr, 3, "VEC3"), ("rotation", ro, 4, "VEC4"), ("scale", sc, 3, "VEC3") })
                        {
                            animSamplers.Add(new JsonObject { ["input"] = input, ["output"] = AddAccessor(data, comps, type, false, null), ["interpolation"] = "LINEAR" });
                            animChannels.Add(new JsonObject { ["sampler"] = animSamplers.Count - 1, ["target"] = new JsonObject { ["node"] = nodeIndex, ["path"] = prop } });
                        }
                    }
                }
                while (bin.Length % 4 != 0) bin.WriteByte(0);
                var root = new JsonObject
                {
                    ["asset"] = new JsonObject { ["version"] = "2.0", ["generator"] = "HENGINE" },
                    ["scene"] = 0,
                    ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(Enumerable.Range(0, nodes.Count).Select(i => (JsonNode)i).ToArray()) }),
                    ["nodes"] = nodes, ["meshes"] = meshes, ["materials"] = materials, ["accessors"] = accessors, ["bufferViews"] = views,
                };
                if (images.Count > 0) { root["images"] = images; root["textures"] = textures; }
                if (animChannels.Count > 0) root["animations"] = new JsonArray(new JsonObject { ["name"] = "Scene", ["channels"] = animChannels, ["samplers"] = animSamplers });
                byte[] binData = bin.ToArray();
                if (binary)
                {
                    root["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = binData.Length });
                    byte[] json = Encoding.UTF8.GetBytes(root.ToJsonString());
                    int jsonPad = (4 - json.Length % 4) % 4;
                    using var f = File.Create(path);
                    using var w = new BinaryWriter(f);
                    w.Write(0x46546C67u); w.Write(2u); w.Write((uint)(12 + 8 + json.Length + jsonPad + 8 + binData.Length));
                    w.Write((uint)(json.Length + jsonPad)); w.Write(0x4E4F534Au); w.Write(json); for (int i = 0; i < jsonPad; i++) w.Write((byte)0x20);
                    w.Write((uint)binData.Length); w.Write(0x004E4942u); w.Write(binData);
                }
                else
                {
                    root["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = binData.Length, ["uri"] = "data:application/octet-stream;base64," + Convert.ToBase64String(binData) });
                    File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                }
            }
        }

        // ════════════════════════════════════════ Wavefront OBJ ════════════════════════════════════════
        static class Obj
        {
            public static IOScene Read(string path)
            {
                var scene = new IOScene();
                var v = new List<Vector3>(); var vt = new List<Vector2>();
                var mtl = new Dictionary<string, IOMaterial>(StringComparer.Ordinal);
                string dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
                var used = new HashSet<string>();
                string curName = Path.GetFileNameWithoutExtension(path), curMat = "";
                var faces = new List<(int[] v, int[] t)>();
                string matOfObj = "";

                void Flush()
                {
                    if (faces.Count == 0) return;
                    // compact: only the vertices this object uses
                    var remap = new Dictionary<int, int>();
                    var verts = new List<float>();
                    var polys = new List<int[]>();
                    var uvs = new List<float>();
                    bool anyUv = faces.Any(f => f.t.Any(x => x >= 0));
                    foreach (var (fv, ft) in faces)
                    {
                        var poly = new int[fv.Length];
                        for (int i = 0; i < fv.Length; i++)
                        {
                            if (!remap.TryGetValue(fv[i], out int id))
                            {
                                id = verts.Count / 3; remap[fv[i]] = id;
                                var p = v[fv[i]]; verts.Add(p.X * 2); verts.Add(p.Y * 2); verts.Add(p.Z * 2);
                            }
                            poly[i] = id;
                            var uv = ft[i] >= 0 && ft[i] < vt.Count ? vt[ft[i]] : Vector2.Zero;
                            uvs.Add(uv.X); uvs.Add(uv.Y);
                        }
                        polys.Add(poly);
                    }
                    var pd = PolyData.FromFaces(verts, polys);
                    if (anyUv) pd.UVs = uvs.ToArray();
                    var o = new IOObject { Name = Unique(curName, used), Poly = pd };
                    if (mtl.TryGetValue(matOfObj, out var m)) { o.Material = m.Clone(); SyncLegacy(o); }
                    scene.Objects.Add(o);
                    faces.Clear();
                }

                foreach (var raw in File.ReadLines(path))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    float F(int i) => i < parts.Length ? float.Parse(parts[i], CI) : 0;
                    switch (parts[0])
                    {
                        case "v": v.Add(new Vector3(F(1), F(2), F(3))); break;
                        case "vt": vt.Add(new Vector2(F(1), F(2))); break;
                        case "o" or "g":
                            Flush();
                            if (parts.Length > 1) curName = string.Join(' ', parts.Skip(1));
                            break;
                        case "usemtl":
                        {
                            string nm = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "";
                            if (faces.Count > 0 && nm != curMat) Flush();   // a new material starts a new object: every part keeps its own look
                            curMat = nm; matOfObj = nm;
                            break;
                        }
                        case "mtllib":
                            try { ReadMtl(Path.Combine(dir, string.Join(' ', parts.Skip(1))), mtl); } catch (Exception ex) { scene.Warnings.Add("mtl: " + ex.Message); }
                            break;
                        case "f":
                            if (faces.Count == 0) matOfObj = curMat;
                            int n = parts.Length - 1;
                            if (n < 3) break;
                            var fv = new int[n]; var ft = new int[n];
                            for (int i = 0; i < n; i++)
                            {
                                var s = parts[i + 1].Split('/');
                                int vi = int.Parse(s[0], CI); fv[i] = vi < 0 ? v.Count + vi : vi - 1;
                                if (s.Length > 1 && s[1].Length > 0) { int ti = int.Parse(s[1], CI); ft[i] = ti < 0 ? vt.Count + ti : ti - 1; } else ft[i] = -1;
                            }
                            faces.Add((fv, ft));
                            break;
                    }
                }
                Flush();
                return scene;
            }

            // MTL: the classic Phong keys and the PBR extension (Pr / Pm / Ps / Pc / Pcr / aniso), with their texture maps
            static void ReadMtl(string path, Dictionary<string, IOMaterial> mtl)
            {
                IOMaterial? cur = null;
                string dir = Path.GetDirectoryName(path)!;
                float ks = 0.5f, ns = -1f;   // specular strength and exponent: finished into roughness / lustre at the end of a material
                float tr = -1f; int illum = -1;
                void Finish()
                {
                    if (cur == null) return;
                    if (ns >= 0 && cur.Roughness == 0.5f) cur.Roughness = Math.Clamp(1f - MathF.Sqrt(Math.Clamp(ns, 0f, 1000f) / 1000f), 0.04f, 1f);   // Blinn-Phong exponent -> GGX roughness
                    cur.SpecularLevel = Math.Clamp(ks / 0.5f, 0f, 2f);
                    if (illum == 3 && cur.Metallic == 0f) cur.Metallic = 0.5f;   // "reflection on, ray trace": a mirror-ish surface
                    if (tr >= 0 && cur.Alpha >= 1f) cur.Alpha = 1f - tr;
                    if (cur.Alpha < 0.999f && cur.AlphaMode == "OPAQUE") cur.AlphaMode = "BLEND";
                    if (cur.EmissiveTex != null && cur.Emissive.All(x => x <= 0.001f)) cur.Emissive = new[] { 1f, 1f, 1f };   // a map but no Ke: the map is the emission
                }
                string? MapPath(string[] p, out float scale)
                {
                    scale = 1f;
                    int i = 1;
                    while (i < p.Length && p[i].StartsWith('-'))
                    {
                        string opt = p[i].ToLowerInvariant();
                        if (opt == "-bm" && i + 1 < p.Length) { float.TryParse(p[i + 1], NumberStyles.Float, CI, out scale); i += 2; }
                        else if (opt is "-s" or "-o" or "-t") { i++; for (int k = 0; k < 3 && i < p.Length && float.TryParse(p[i], NumberStyles.Float, CI, out _); k++) i++; }
                        else if (opt == "-mm") i += 3;
                        else i += 2;
                    }
                    if (i >= p.Length) return null;
                    string rel = string.Join(' ', p.Skip(i)).Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                    string full = Path.Combine(dir, rel);
                    return File.Exists(full) ? full : Path.Combine(dir, Path.GetFileName(rel));
                }
                foreach (var raw in File.ReadLines(path))
                {
                    var p = raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length < 2) continue;
                    string key = p[0].ToLowerInvariant();
                    float F(int i) => i < p.Length && float.TryParse(p[i], NumberStyles.Float, CI, out var x) ? x : 0f;
                    if (key == "newmtl") { Finish(); cur = new IOMaterial { Name = string.Join(' ', p.Skip(1)) }; mtl[cur.Name] = cur; ks = 0.5f; ns = -1f; tr = -1f; illum = -1; continue; }
                    if (cur == null) continue;
                    switch (key)
                    {
                        case "kd": cur.Base = new[] { F(1), F(2), F(3) }; break;
                        case "ks": ks = (F(1) + F(2) + F(3)) / 3f; break;
                        case "ke": cur.Emissive = new[] { F(1), F(2), F(3) }; break;
                        case "ns": ns = F(1); break;
                        case "d": cur.Alpha = F(1); break;
                        case "tr": tr = F(1); break;
                        case "ni": cur.Ior = F(1) > 1f ? F(1) : 1.5f; break;
                        case "illum": illum = (int)F(1); break;
                        case "pr": cur.Roughness = F(1); break;
                        case "pm": cur.Metallic = F(1); break;
                        case "ps": cur.Sheen = F(1); break;
                        case "pc": cur.Clearcoat = F(1); break;
                        case "pcr": cur.ClearcoatRough = F(1); break;
                        case "aniso": cur.Anisotropy = Math.Clamp(F(1), 0f, 0.95f); break;
                        case "tf": cur.Transmission = Math.Clamp(1f - (F(1) + F(2) + F(3)) / 3f, 0f, 1f); break;   // transmission filter: 1 = clear glass
                        case "map_kd": cur.BaseTex = MapPath(p, out _); break;
                        case "map_ke": cur.EmissiveTex = MapPath(p, out _); break;
                        case "map_pr": cur.RoughTex = MapPath(p, out _); break;
                        case "map_pm": cur.MetalTex = MapPath(p, out _); break;
                        case "map_ns": cur.RoughTex ??= MapPath(p, out _); cur.Notes.Add("map_Ns (shininess map) is used as a roughness map without inverting it"); break;
                        case "norm": cur.NormalTex = MapPath(p, out float nsc); cur.NormalScale = nsc; break;
                        case "map_bump" or "bump": { var bp = MapPath(p, out float bsc); if (cur.NormalTex == null) { cur.BumpTex = bp; cur.BumpScale = bsc; } break; }
                        case "map_d": cur.AlphaMode = "BLEND"; if (cur.BaseTex == null) cur.Notes.Add("map_d (opacity map) without a colour map is not used"); break;
                        case "map_disp" or "disp": cur.Notes.Add("displacement maps are not used (bump / normal maps are)"); break;
                    }
                }
                Finish();
            }

            public static void Write(IOScene scene, string path)
            {
                string mtlName = Path.GetFileNameWithoutExtension(path) + ".mtl";
                var sb = new StringBuilder("# HENGINE\nmtllib " + mtlName + "\n");
                var mt = new StringBuilder("# HENGINE\n");
                int vBase = 1, tBase = 1;
                foreach (var o in scene.Objects)
                {
                    var m = WorldMatrix(o.Transform);
                    var p = o.Poly;
                    sb.Append("o ").Append(o.Name).Append('\n');
                    for (int i = 0; i < p.VertCount; i++)
                    {
                        var w = Vector3.Transform(new Vector3(p.Verts[i * 3], p.Verts[i * 3 + 1], p.Verts[i * 3 + 2]) * 0.5f, m);
                        sb.Append(CI, $"v {w.X:0.######} {w.Y:0.######} {w.Z:0.######}\n");
                    }
                    if (p.UVs != null) for (int c = 0; c < p.Indices.Length; c++) sb.Append(CI, $"vt {p.UVs[c * 2]:0.######} {p.UVs[c * 2 + 1]:0.######}\n");
                    string mat = "mat_" + o.Name.Replace(' ', '_');
                    sb.Append("usemtl ").Append(mat).Append('\n');
                    mt.Append("newmtl ").Append(mat).Append('\n').Append(CI, $"Kd {o.Color[0]:0.####} {o.Color[1]:0.####} {o.Color[2]:0.####}\n");
                    if (o.TexturePath != null) mt.Append("map_Kd ").Append(o.TexturePath).Append('\n');
                    int k = 0;
                    foreach (int n in p.FaceSizes)
                    {
                        if (n >= 3)
                        {
                            sb.Append('f');
                            for (int i = 0; i < n; i++)
                                sb.Append(' ').Append(p.Indices[k + i] + vBase).Append(p.UVs != null ? "/" + (k + i + tBase) : "");
                            sb.Append('\n');
                        }
                        k += n;
                    }
                    vBase += p.VertCount;
                    if (p.UVs != null) tBase += p.Indices.Length;
                }
                File.WriteAllText(path, sb.ToString());
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, mtlName), mt.ToString());
            }
        }

        // ════════════════════════════════════════ STL ════════════════════════════════════════
        static class Stl
        {
            public static IOScene Read(string path)
            {
                byte[] d = File.ReadAllBytes(path);
                var tris = new List<Vector3>();
                bool binary = d.Length >= 84 && 84 + (long)BitConverter.ToUInt32(d, 80) * 50 == d.Length;
                if (binary)
                {
                    uint n = BitConverter.ToUInt32(d, 80);
                    for (int t = 0; t < n; t++)
                        for (int c = 0; c < 3; c++)
                        {
                            int o = 84 + t * 50 + 12 + c * 12;
                            tris.Add(ZUp(new Vector3(BitConverter.ToSingle(d, o), BitConverter.ToSingle(d, o + 4), BitConverter.ToSingle(d, o + 8))));
                        }
                }
                else
                    foreach (var raw in Encoding.ASCII.GetString(d).Split('\n'))
                    {
                        var p = raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (p.Length == 4 && p[0] == "vertex") tris.Add(ZUp(new Vector3(float.Parse(p[1], CI), float.Parse(p[2], CI), float.Parse(p[3], CI))));
                    }
                var s = new IOScene();
                s.Objects.Add(new IOObject { Name = Path.GetFileNameWithoutExtension(path), Poly = Weld(tris) });
                return s;
            }

            public static void Write(IOScene scene, string path)
            {
                var all = new List<Vector3>();
                foreach (var o in scene.Objects) all.AddRange(WorldTriangles(o).pos);
                using var w = new BinaryWriter(File.Create(path));
                var header = new byte[80];
                Encoding.ASCII.GetBytes("HENGINE STL (Z up, metres)").CopyTo(header, 0);
                w.Write(header); w.Write((uint)(all.Count / 3));
                for (int t = 0; t + 2 < all.Count; t += 3)
                {
                    Vector3 a = all[t], b = all[t + 1], c = all[t + 2];
                    var nrm = Vector3.Cross(b - a, c - a);
                    nrm = nrm.LengthSquared() > 0 ? Vector3.Normalize(nrm) : Vector3.Zero;
                    foreach (var v in new[] { nrm, a, b, c }) { w.Write(v.X); w.Write(-v.Z); w.Write(v.Y); }   // Y-up -> Z-up
                    w.Write((ushort)0);
                }
            }
        }

        // ════════════════════════════════════════ PLY ════════════════════════════════════════
        static class Ply
        {
            public static IOScene Read(string path)
            {
                byte[] d = File.ReadAllBytes(path);
                int headerEnd = IndexOf(d, Encoding.ASCII.GetBytes("end_header"));
                if (headerEnd < 0) throw new InvalidDataException("not a PLY file");
                int body = headerEnd + "end_header".Length;
                while (body < d.Length && d[body] != '\n') body++;
                body++;
                var header = Encoding.ASCII.GetString(d, 0, headerEnd).Split('\n').Select(l => l.Trim()).ToList();
                string format = header.First(l => l.StartsWith("format")).Split(' ')[1];
                // elements with their properties
                var elements = new List<(string name, int count, List<(string type, string name, string? countType)> props)>();
                foreach (var l in header)
                {
                    var p = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length == 0) continue;
                    if (p[0] == "element") elements.Add((p[1], int.Parse(p[2], CI), new()));
                    else if (p[0] == "property" && elements.Count > 0)
                        elements[^1].props.Add(p[1] == "list" ? (p[3], p[4], p[2]) : (p[1], p[2], null));
                }
                var verts = new List<float>(); var cols = new List<Vector3>();
                var faces = new List<int[]>();
                int pos = body;
                string[]? tokens = format == "ascii" ? Encoding.ASCII.GetString(d, body, d.Length - body).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) : null;
                int tk = 0;
                bool be = format == "binary_big_endian";
                double ReadVal(string type)
                {
                    if (tokens != null) return double.Parse(tokens[tk++], CI);
                    int size = type switch { "char" or "uchar" or "int8" or "uint8" => 1, "short" or "ushort" or "int16" or "uint16" => 2, "double" or "float64" => 8, _ => 4 };
                    var span = d.AsSpan(pos, size).ToArray();
                    if (be) Array.Reverse(span);
                    pos += size;
                    return type switch
                    {
                        "char" or "int8" => (sbyte)span[0], "uchar" or "uint8" => span[0],
                        "short" or "int16" => BitConverter.ToInt16(span), "ushort" or "uint16" => BitConverter.ToUInt16(span),
                        "int" or "int32" => BitConverter.ToInt32(span), "uint" or "uint32" => BitConverter.ToUInt32(span),
                        "float" or "float32" => BitConverter.ToSingle(span), _ => BitConverter.ToDouble(span),
                    };
                }
                foreach (var (name, count, props) in elements)
                    for (int i = 0; i < count; i++)
                    {
                        float x = 0, y = 0, z = 0, r = -1, g = -1, b = -1;
                        foreach (var (type, pname, countType) in props)
                        {
                            if (countType != null)
                            {
                                int n = (int)ReadVal(countType);
                                var f = new int[n];
                                for (int k = 0; k < n; k++) f[k] = (int)ReadVal(type);
                                if (name == "face" && n >= 3) faces.Add(f);
                                continue;
                            }
                            double val = ReadVal(type);
                            if (name != "vertex") continue;
                            switch (pname)
                            {
                                case "x": x = (float)val; break;
                                case "y": y = (float)val; break;
                                case "z": z = (float)val; break;
                                case "red": r = (float)(type.Contains("char") || type.Contains("8") ? val / 255 : val); break;
                                case "green": g = (float)(type.Contains("char") || type.Contains("8") ? val / 255 : val); break;
                                case "blue": b = (float)(type.Contains("char") || type.Contains("8") ? val / 255 : val); break;
                            }
                        }
                        if (name == "vertex") { verts.Add(x * 2); verts.Add(y * 2); verts.Add(z * 2); if (r >= 0) cols.Add(new Vector3(r, g, b)); }
                    }
                var o = new IOObject { Name = Path.GetFileNameWithoutExtension(path), Poly = PolyData.FromFaces(verts, faces) };
                if (cols.Count > 0) { var avg = cols.Aggregate(Vector3.Zero, (a, c) => a + c) / cols.Count; o.Color = new[] { avg.X, avg.Y, avg.Z }; }
                var s = new IOScene();
                s.Objects.Add(o);
                if (cols.Count > 0) s.Warnings.Add("vertex colours were averaged into the object colour");
                return s;
            }

            static int IndexOf(byte[] d, byte[] pat)
            {
                for (int i = 0; i + pat.Length <= Math.Min(d.Length, 1 << 16); i++)
                {
                    int j = 0;
                    while (j < pat.Length && d[i + j] == pat[j]) j++;
                    if (j == pat.Length) return i;
                }
                return -1;
            }

            public static void Write(IOScene scene, string path)
            {
                var verts = new List<Vector3>(); var faces = new List<int[]>();
                foreach (var o in scene.Objects)
                {
                    var m = WorldMatrix(o.Transform);
                    int b = verts.Count;
                    var p = o.Poly;
                    for (int i = 0; i < p.VertCount; i++) verts.Add(Vector3.Transform(new Vector3(p.Verts[i * 3], p.Verts[i * 3 + 1], p.Verts[i * 3 + 2]) * 0.5f, m));
                    int k = 0;
                    foreach (int n in p.FaceSizes) { if (n >= 3) faces.Add(p.Indices.Skip(k).Take(n).Select(i => i + b).ToArray()); k += n; }
                }
                using var f = File.Create(path);
                var head = Encoding.ASCII.GetBytes($"ply\nformat binary_little_endian 1.0\ncomment HENGINE\nelement vertex {verts.Count}\n" +
                    "property float x\nproperty float y\nproperty float z\n" + $"element face {faces.Count}\nproperty list uchar int vertex_indices\nend_header\n");
                f.Write(head);
                using var w = new BinaryWriter(f);
                foreach (var v in verts) { w.Write(v.X); w.Write(v.Y); w.Write(v.Z); }
                foreach (var fc in faces) { w.Write((byte)Math.Min(fc.Length, 255)); foreach (int i in fc.Take(255)) w.Write(i); }
            }
        }

        // ════════════════════════════════════════ FBX (binary) ════════════════════════════════════════
        static class Fbx
        {
            sealed class Node
            {
                public string Name = "";
                public List<object> Props = new();
                public List<Node> Children = new();
                public Node? Child(string n) => Children.FirstOrDefault(c => c.Name == n);
                public IEnumerable<Node> All(string n) => Children.Where(c => c.Name == n);
            }

            // ── reader ──
            public static IOScene Read(string path)
            {
                byte[] d = File.ReadAllBytes(path);
                if (d.Length < 27 || Encoding.ASCII.GetString(d, 0, 18) != "Kaydara FBX Binary")
                    throw new InvalidDataException("only binary FBX is supported (ASCII FBX: re-export as binary)");
                uint version = BitConverter.ToUInt32(d, 23);
                bool wide = version >= 7500;
                var top = new Node();
                int pos = 27;
                while (pos < d.Length)
                {
                    var n = ReadNode(d, ref pos, wide);
                    if (n == null) break;
                    top.Children.Add(n);
                }
                return Convert(top, Path.GetDirectoryName(Path.GetFullPath(path)) ?? "");
            }

            static Node? ReadNode(byte[] d, ref int pos, bool wide)
            {
                long end = wide ? BitConverter.ToInt64(d, pos) : BitConverter.ToUInt32(d, pos);
                long numProps = wide ? BitConverter.ToInt64(d, pos + 8) : BitConverter.ToUInt32(d, pos + 4);
                int headerSize = wide ? 25 : 13;
                int nameLen = d[pos + headerSize - 1];
                if (end == 0) { pos += headerSize; return null; }
                var n = new Node { Name = Encoding.ASCII.GetString(d, pos + headerSize, nameLen) };
                pos += headerSize + nameLen;
                for (long i = 0; i < numProps; i++) n.Props.Add(ReadProp(d, ref pos));
                while (pos < end)
                {
                    var c = ReadNode(d, ref pos, wide);
                    if (c == null) break;
                    n.Children.Add(c);
                }
                pos = (int)end;
                return n;
            }

            static object ReadProp(byte[] d, ref int pos)
            {
                char t = (char)d[pos++];
                switch (t)
                {
                    case 'Y': pos += 2; return (long)BitConverter.ToInt16(d, pos - 2);
                    case 'C': pos += 1; return (long)d[pos - 1];
                    case 'I': pos += 4; return (long)BitConverter.ToInt32(d, pos - 4);
                    case 'F': pos += 4; return (double)BitConverter.ToSingle(d, pos - 4);
                    case 'D': pos += 8; return BitConverter.ToDouble(d, pos - 8);
                    case 'L': pos += 8; return BitConverter.ToInt64(d, pos - 8);
                    case 'S': case 'R':
                    {
                        int len = BitConverter.ToInt32(d, pos); pos += 4;
                        object r = t == 'S' ? Encoding.UTF8.GetString(d, pos, len) : d.AsSpan(pos, len).ToArray();
                        pos += len; return r;
                    }
                    case 'f': case 'd': case 'l': case 'i': case 'b':
                    {
                        int count = BitConverter.ToInt32(d, pos), enc = BitConverter.ToInt32(d, pos + 4), clen = BitConverter.ToInt32(d, pos + 8);
                        pos += 12;
                        byte[] raw = d.AsSpan(pos, clen).ToArray();
                        pos += clen;
                        if (enc == 1) using (var z = new ZLibStream(new MemoryStream(raw), CompressionMode.Decompress)) { var ms = new MemoryStream(); z.CopyTo(ms); raw = ms.ToArray(); }
                        return t switch
                        {
                            'f' => Enumerable.Range(0, count).Select(i => (double)BitConverter.ToSingle(raw, i * 4)).ToArray(),
                            'd' => Enumerable.Range(0, count).Select(i => BitConverter.ToDouble(raw, i * 8)).ToArray(),
                            'l' => Enumerable.Range(0, count).Select(i => (double)BitConverter.ToInt64(raw, i * 8)).ToArray(),
                            'i' => Enumerable.Range(0, count).Select(i => (double)BitConverter.ToInt32(raw, i * 4)).ToArray(),
                            _ => raw.Select(b => (double)b).ToArray(),
                        };
                    }
                    default: throw new InvalidDataException($"FBX property type '{t}'");
                }
            }

            static double[] P70(Node n, string name, double[] fallback)
            {
                var p = n.Child("Properties70")?.All("P").FirstOrDefault(x => x.Props.Count > 0 && (x.Props[0] as string) == name);
                if (p == null) return fallback;
                return p.Props.Skip(4).Select(x => x is double dv ? dv : x is long lv ? lv : 0).ToArray();
            }

            static IOScene Convert(Node top, string fbxDir = "")
            {
                var scene = new IOScene();
                var objects = top.Child("Objects") ?? new Node();
                var geoms = objects.All("Geometry").Where(g => g.Props.Count > 2 && (g.Props[2] as string) == "Mesh").ToDictionary(g => (long)g.Props[0]);
                var models = objects.All("Model").ToDictionary(m => (long)m.Props[0]);
                var mats = objects.All("Material").ToDictionary(m => (long)m.Props[0]);
                var parentOf = new Dictionary<long, long>();
                var geomOf = new Dictionary<long, long>();
                var matsOf = new Dictionary<long, List<long>>();   // model -> its materials in slot order (Blender: material indices)
                var texs = new Dictionary<long, string[]>();   // texture object -> candidate file names (absolute first, then relative; looked up beside the .fbx)
                var videos = objects.All("Video").Where(v => v.Props.Count > 0 && v.Props[0] is long).ToDictionary(v => (long)v.Props[0]);
                foreach (var tn in objects.All("Texture"))
                    if (tn.Props.Count > 0 && tn.Props[0] is long tid)
                    {
                        var names = new List<string>();
                        foreach (var key in new[] { "FileName", "RelativeFilename" })
                            if (tn.Child(key)?.Props.FirstOrDefault() is string f && !string.IsNullOrEmpty(f)) names.Add(f);
                        foreach (var vn in new[] { tn.Child("Media")?.Props.FirstOrDefault() as string }) { if (!string.IsNullOrEmpty(vn)) names.Add(vn!.Split('\0')[0]); }
                        if (names.Count > 0) texs[tid] = names.ToArray();
                    }
                var videoOfTex = new Dictionary<long, long>();   // texture -> its Video object (may carry the embedded image)
                var matTex = new Dictionary<(long mat, string prop), long>();
                foreach (var c in top.Child("Connections")?.All("C") ?? Enumerable.Empty<Node>())
                {
                    if (c.Props.Count >= 4 && (c.Props[0] as string) == "OP" && c.Props[1] is long tc && c.Props[2] is long mp && c.Props[3] is string prop && objects.All("Texture").Any(x => x.Props.Count > 0 && x.Props[0] is long xid && xid == tc) && mats.ContainsKey(mp))
                    { matTex[(mp, prop)] = tc; continue; }
                    if (c.Props.Count < 3 || (c.Props[0] as string) != "OO") continue;
                    long child = (long)c.Props[1], parent = (long)c.Props[2];
                    if (videos.ContainsKey(child)) { videoOfTex[parent] = child; continue; }
                    if (geoms.ContainsKey(child) && models.ContainsKey(parent)) geomOf[parent] = child;
                    else if (mats.ContainsKey(child) && models.ContainsKey(parent)) { if (!matsOf.TryGetValue(parent, out var ml)) matsOf[parent] = ml = new List<long>(); if (!ml.Contains(child)) ml.Add(child); }
                    else if (models.ContainsKey(child)) parentOf[child] = parent;
                }

                // global axes / units -> metres, Y up
                var gs = top.Child("GlobalSettings");
                int P(string n, int def) => gs == null ? def : (int)P70(gs, n, new double[] { def })[0];
                int up = P("UpAxis", 1), upSign = P("UpAxisSign", 1), front = P("FrontAxis", 2), frontSign = P("FrontAxisSign", 1), coord = P("CoordAxis", 0), coordSign = P("CoordAxisSign", 1);
                double unit = gs == null ? 1 : P70(gs, "UnitScaleFactor", new double[] { 1 })[0];
                // only the up axis is converted (to +Y), keeping the basis right-handed; front / coord signs in files
                // disagree between exporters and applying them literally can mirror the model
                var conv = up switch
                {
                    2 => new Matrix4x4(1, 0, 0, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, 0, 0, 1),    // Z up: file Z -> Y, file Y -> -Z
                    0 => new Matrix4x4(0, 1, 0, 0, -1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1),    // X up: file X -> Y
                    _ => Matrix4x4.Identity,
                };
                if (upSign < 0) conv *= Matrix4x4.CreateRotationX(MathF.PI);
                _ = front; _ = frontSign; _ = coord; _ = coordSign;
                float toMetres = (float)(unit / 100.0);
                var global = conv * Matrix4x4.CreateScale(toMetres);

                Matrix4x4 LocalOf(Node m)
                {
                    var t = P70(m, "Lcl Translation", new double[] { 0, 0, 0 });
                    var r = P70(m, "Lcl Rotation", new double[] { 0, 0, 0 });
                    var s = P70(m, "Lcl Scaling", new double[] { 1, 1, 1 });
                    var pre = P70(m, "PreRotation", new double[] { 0, 0, 0 });
                    Matrix4x4 Rot(double[] e) => Matrix4x4.CreateFromQuaternion(PhysicsMath.FromEuler((float)e[0], (float)e[1], (float)e[2]));
                    return Matrix4x4.CreateScale((float)s[0], (float)s[1], (float)s[2]) * Rot(r) * Rot(pre) * Matrix4x4.CreateTranslation((float)t[0], (float)t[1], (float)t[2]);
                }
                Matrix4x4 WorldOf(long id)
                {
                    var m = LocalOf(models[id]);
                    for (long p = parentOf.GetValueOrDefault(id); p != 0 && models.ContainsKey(p); p = parentOf.GetValueOrDefault(p)) m *= LocalOf(models[p]);
                    return m;
                }

                var used = new HashSet<string>();
                foreach (var (mid, gid) in geomOf)
                {
                    var g = geoms[gid];
                    var vd = g.Child("Vertices")?.Props.FirstOrDefault() as double[];
                    var pvi = g.Child("PolygonVertexIndex")?.Props.FirstOrDefault() as double[];
                    if (vd == null || pvi == null) continue;
                    var world = WorldOf(mid) * global;
                    // geometric transform (pivot offsets baked into the geometry)
                    var model = models[mid];
                    var gt = P70(model, "GeometricTranslation", new double[] { 0, 0, 0 });
                    var geo = Matrix4x4.CreateTranslation((float)gt[0], (float)gt[1], (float)gt[2]);
                    // the object keeps rotation / position; its scale is baked into the mesh with the unit conversion
                    var tf = FromMatrix(world);
                    var noScale = Matrix4x4.CreateFromQuaternion(PhysicsMath.FromEuler(tf[3], tf[4], tf[5])) * Matrix4x4.CreateTranslation(tf[0], tf[1], tf[2]);
                    Matrix4x4.Invert(noScale, out var inv);
                    var bake = geo * world * inv;
                    var verts = new List<float>();
                    for (int i = 0; i + 2 < vd.Length; i += 3)
                    {
                        var p = Vector3.Transform(new Vector3((float)vd[i], (float)vd[i + 1], (float)vd[i + 2]), bake);
                        verts.Add(p.X * 2); verts.Add(p.Y * 2); verts.Add(p.Z * 2);
                    }
                    var faces = new List<int[]>(); var facePv = new List<int[]>(); var faceOrig = new List<int>();
                    {
                        var cur = new List<int>(); var curPv = new List<int>(); int pvCounter = 0, polyIndex = 0;
                        foreach (double x in pvi)
                        {
                            int i = (int)x;
                            curPv.Add(pvCounter++);
                            cur.Add(i < 0 ? ~i : i);
                            if (i < 0)
                            {
                                if (cur.Count >= 3) { faces.Add(cur.ToArray()); facePv.Add(curPv.ToArray()); faceOrig.Add(polyIndex); }
                                cur.Clear(); curPv.Clear(); polyIndex++;
                            }
                        }
                    }
                    // UVs per face corner (ByPolygonVertex / ByVertice / ByPolygon / AllSame, Direct or IndexToDirect)
                    float[]? cornerUv = null;
                    var uvEl = g.Child("LayerElementUV");
                    if (uvEl != null && uvEl.Child("UV")?.Props.FirstOrDefault() is double[] uv)
                    {
                        var uvIdx = uvEl.Child("UVIndex")?.Props.FirstOrDefault() as double[];
                        string mapping = uvEl.Child("MappingInformationType")?.Props.FirstOrDefault() as string ?? "";
                        int total = faces.Sum(f => f.Length);
                        cornerUv = new float[total * 2];
                        int c = 0;
                        for (int f = 0; f < faces.Count; f++)
                            for (int k = 0; k < faces[f].Length; k++, c++)
                            {
                                int src = mapping switch { "ByPolygonVertex" => facePv[f][k], "ByVertice" or "ByVertex" or "ByControlPoint" => faces[f][k], "ByPolygon" => faceOrig[f], _ => 0 };
                                int ui = uvIdx != null ? (src < uvIdx.Length ? (int)uvIdx[src] : 0) : src;
                                if (ui >= 0 && ui * 2 + 1 < uv.Length) { cornerUv[c * 2] = (float)uv[ui * 2]; cornerUv[c * 2 + 1] = (float)uv[ui * 2 + 1]; }
                            }
                    }
                    // material slot per face (Blender-style material indices)
                    var slotsOfModel = matsOf.TryGetValue(mid, out var sl) ? sl : new List<long>();
                    var faceSlot = new int[faces.Count];
                    var matEl = g.Child("LayerElementMaterial");
                    if (matEl != null && slotsOfModel.Count > 1)
                    {
                        string mmap = matEl.Child("MappingInformationType")?.Props.FirstOrDefault() as string ?? "";
                        var mi = matEl.Child("Materials")?.Props.FirstOrDefault() as double[];
                        if (mi != null && mmap == "ByPolygon")
                            for (int f = 0; f < faces.Count; f++) faceSlot[f] = faceOrig[f] < mi.Length ? Math.Clamp((int)mi[faceOrig[f]], 0, slotsOfModel.Count - 1) : 0;
                        else if (mi != null && mi.Length > 0 && mmap == "AllSame") Array.Fill(faceSlot, Math.Clamp((int)mi[0], 0, slotsOfModel.Count - 1));
                    }
                    string name = (model.Props.Count > 1 ? model.Props[1] as string : null)?.Split('\0')[0] ?? "Mesh";
                    var transform = new[] { tf[0], tf[1], tf[2], tf[3], tf[4], tf[5], 1, 1, 1 };

                    // a texture file: as written, beside the .fbx, in the usual texture folders, or extracted from the file when it is embedded
                    string? ResolveTexture(long texId, IOMaterial im)
                    {
                        if (!texs.TryGetValue(texId, out var names)) return null;
                        foreach (var f0 in names)
                        {
                            string f = f0.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                            if (Path.IsPathRooted(f) && File.Exists(f)) return f;
                            string full = Path.Combine(fbxDir, f);
                            if (File.Exists(full)) return full;
                            string leaf = Path.GetFileName(f);
                            if (leaf.Length == 0) continue;
                            string near = Path.Combine(fbxDir, leaf);
                            if (File.Exists(near)) return near;
                            foreach (var sub in new[] { "textures", "Textures", "tex", "Tex", "images", "Images", "maps", Path.GetFileNameWithoutExtension(fbxDir) + ".fbm" })
                            {
                                string cand = Path.Combine(fbxDir, sub, leaf);
                                if (File.Exists(cand)) return cand;
                            }
                            try
                            {
                                var hit = Directory.EnumerateFiles(fbxDir, leaf, new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true }).FirstOrDefault();
                                if (hit != null) return hit;
                            }
                            catch { }
                        }
                        // embedded image (a Video object with its bytes)
                        if (videoOfTex.TryGetValue(texId, out long vid) && videos.TryGetValue(vid, out var vn) && vn.Child("Content")?.Props.FirstOrDefault() is byte[] bytes && bytes.Length > 16)
                        {
                            string leaf = Path.GetFileName(names[0].Replace('\\', '/'));
                            if (leaf.Length == 0) leaf = "embedded_" + texId + ".png";
                            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HENGINE", "fbx-embedded", System.Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes))[..12]);
                            string dest = Path.Combine(dir, leaf);
                            try { Directory.CreateDirectory(dir); if (!File.Exists(dest)) File.WriteAllBytes(dest, bytes); return dest; } catch { }
                        }
                        im.Notes.Add("texture not found: " + Path.GetFileName(names[0].Replace('\\', '/')));
                        return null;
                    }

                    IOMaterial MakeMaterial(long matId)
                    {
                        var mn = mats[matId];
                        var im = new IOMaterial { Name = (mn.Props.Count > 1 ? mn.Props[1] as string : null)?.Split('\0')[0] ?? "" };
                        var col = P70(mn, "DiffuseColor", P70(mn, "Diffuse", new double[] { 0.8, 0.8, 0.8 }));
                        double dfac = P70(mn, "DiffuseFactor", new double[] { 1 })[0];
                        if (col.Length >= 3) im.Base = new[] { (float)Math.Clamp(col[0] * dfac, 0, 1), (float)Math.Clamp(col[1] * dfac, 0, 1), (float)Math.Clamp(col[2] * dfac, 0, 1) };
                        var em = P70(mn, "EmissiveColor", P70(mn, "Emissive", new double[] { 0, 0, 0 }));
                        double efac = P70(mn, "EmissiveFactor", new double[] { 1 })[0];
                        if (em.Length >= 3) im.Emissive = new[] { (float)Math.Clamp(em[0] * efac, 0, 1), (float)Math.Clamp(em[1] * efac, 0, 1), (float)Math.Clamp(em[2] * efac, 0, 1) };
                        var sp = P70(mn, "SpecularColor", P70(mn, "Specular", new double[] { 0.5, 0.5, 0.5 }));
                        double sfac = P70(mn, "SpecularFactor", new double[] { 1 })[0];
                        if (sp.Length >= 3) im.SpecularLevel = (float)Math.Clamp((sp[0] + sp[1] + sp[2]) / 3.0 * sfac / 0.5, 0, 2);
                        double shin = P70(mn, "ShininessExponent", P70(mn, "Shininess", new double[] { -1 }))[0];
                        if (shin >= 0) im.Roughness = (float)Math.Clamp(1.0 - Math.Sqrt(Math.Clamp(shin, 0, 1000) / 1000.0), 0.04, 1.0);
                        double metal = P70(mn, "Maya|metallic", P70(mn, "Metallic", new double[] { 0 }))[0]; im.Metallic = (float)Math.Clamp(metal, 0, 1);
                        double rough = P70(mn, "Maya|roughness", new double[] { -1 })[0]; if (rough >= 0) im.Roughness = (float)Math.Clamp(rough, 0, 1);
                        double opacity = P70(mn, "Opacity", new double[] { -1 })[0], transp = P70(mn, "TransparencyFactor", new double[] { 0 })[0];
                        im.Alpha = (float)Math.Clamp(opacity >= 0 ? opacity : 1.0 - transp, 0, 1);
                        if (im.Alpha < 0.999f) im.AlphaMode = "BLEND";
                        string? TexOf(params string[] props)
                        {
                            foreach (var pr in props)
                                if (matTex.TryGetValue((matId, pr), out long tid) && ResolveTexture(tid, im) is { } file) return file;
                            return null;
                        }
                        im.BaseTex = TexOf("DiffuseColor", "Maya|baseColor", "3dsMax|base_color_map", "BaseColor", "Maya|TEX_color_map");
                        im.NormalTex = TexOf("NormalMap", "Maya|normalCamera", "3dsMax|bump_map", "Maya|TEX_normal_map");
                        im.BumpTex = im.NormalTex == null ? TexOf("Bump", "BumpMap") : null;
                        im.EmissiveTex = TexOf("EmissiveColor", "Maya|emissive", "Maya|TEX_emissive_map");
                        im.MetalTex = TexOf("Maya|metallic", "Metallic", "Maya|TEX_metallic_map");
                        im.RoughTex = TexOf("Maya|roughness", "Roughness", "Maya|TEX_roughness_map");
                        // Blender exports roughness through the specular slot / shininess: a ShininessExponent or SpecularColor map is the roughness (inverted)
                        if (im.RoughTex == null && TexOf("ShininessExponent") is { } shinTex) { im.RoughTex = shinTex; im.Notes.Add("the shininess map is used as a roughness map without inverting it"); }
                        if (im.BaseTex != null && im.Base.All(x => x < 0.02f)) im.Base = new[] { 1f, 1f, 1f };   // a black factor beside a colour map would hide the map
                        if (im.EmissiveTex != null && im.Emissive.All(x => x <= 0.001f)) im.Emissive = new[] { 1f, 1f, 1f };
                        if (matTex.Keys.Any(k => k.mat == matId && k.prop is "DisplacementColor" or "VectorDisplacementColor")) im.Notes.Add("displacement maps are not used");
                        return im;
                    }

                    int slotCount = Math.Max(1, slotsOfModel.Count);
                    for (int slot = 0; slot < slotCount; slot++)
                    {
                        // this slot's faces, with only the vertices they use
                        var remap = new Dictionary<int, int>(); var sv = new List<float>(); var sf = new List<int[]>(); var suv = new List<float>();
                        for (int f = 0; f < faces.Count; f++)
                        {
                            if (faceSlot[f] != slot) continue;
                            var nf = new int[faces[f].Length];
                            for (int k = 0; k < nf.Length; k++)
                            {
                                int vi = faces[f][k];
                                if (!remap.TryGetValue(vi, out int id)) { id = sv.Count / 3; remap[vi] = id; sv.Add(verts[vi * 3]); sv.Add(verts[vi * 3 + 1]); sv.Add(verts[vi * 3 + 2]); }
                                nf[k] = id;
                            }
                            sf.Add(nf);
                        }
                        if (sf.Count == 0) continue;
                        var poly = PolyData.FromFaces(sv, sf);
                        if (cornerUv != null)
                        {
                            int c = 0;
                            for (int f = 0; f < faces.Count; f++)
                            {
                                if (faceSlot[f] == slot) for (int k = 0; k < faces[f].Length; k++) { suv.Add(cornerUv[(c + k) * 2]); suv.Add(cornerUv[(c + k) * 2 + 1]); }
                                c += faces[f].Length;
                            }
                            poly.UVs = suv.ToArray();
                        }
                        string oname = slotsOfModel.Count > 1 ? name + "_" + ((mats[slotsOfModel[slot]].Props.Count > 1 ? mats[slotsOfModel[slot]].Props[1] as string : null)?.Split('\0')[0] ?? "mat" + slot) : name;
                        var o = new IOObject { Name = Unique(oname, used), Poly = poly, Transform = (float[])transform.Clone() };
                        if (slot < slotsOfModel.Count) { o.Material = MakeMaterial(slotsOfModel[slot]); SyncLegacy(o); }
                        scene.Objects.Add(o);
                    }
                }
                if (scene.Objects.Count == 0) scene.Warnings.Add("no mesh geometry found");
                return scene;
            }

            // ── writer (binary 7.4, what Blender / Maya / Unity read) ──
            public static void Write(IOScene scene, string path)
            {
                long nextId = 1000000;
                var top = new List<Node>();
                Node N(string name, params object[] props) => new() { Name = name, Props = props.ToList() };
                Node P(string name, string type, string label, string flags, params object[] vals) => N("P", new object[] { name, type, label, flags }.Concat(vals).ToArray());
                Node Props70(params Node[] ps) { var n = N("Properties70"); n.Children.AddRange(ps); return n; }

                var header = N("FBXHeaderExtension");
                header.Children.Add(N("FBXHeaderVersion", 1003));
                header.Children.Add(N("FBXVersion", 7400));
                header.Children.Add(N("Creator", "HENGINE"));
                top.Add(header);
                var gs = N("GlobalSettings");
                gs.Children.Add(N("Version", 1000));
                gs.Children.Add(Props70(P("UpAxis", "int", "Integer", "", 1), P("UpAxisSign", "int", "Integer", "", 1), P("FrontAxis", "int", "Integer", "", 2),
                    P("FrontAxisSign", "int", "Integer", "", 1), P("CoordAxis", "int", "Integer", "", 0), P("CoordAxisSign", "int", "Integer", "", 1),
                    P("OriginalUpAxis", "int", "Integer", "", 1), P("OriginalUpAxisSign", "int", "Integer", "", 1),
                    P("UnitScaleFactor", "double", "Number", "", 100.0), P("OriginalUnitScaleFactor", "double", "Number", "", 100.0)));
                top.Add(gs);

                var objects = N("Objects");
                var conns = N("Connections");
                int nModels = 0, nGeoms = 0, nMats = 0;
                foreach (var o in scene.Objects)
                {
                    var p = o.Poly;
                    if (p.FaceCount == 0) continue;
                    long gid = nextId++, mid = nextId++, matId = nextId++;
                    var geom = N("Geometry", gid, o.Name + "\0\u0001Geometry", "Mesh");
                    geom.Children.Add(N("Vertices", p.Verts.Select(v => (double)v * 0.5).ToArray()));
                    var pvi = new List<int>();
                    var uvs = new List<double>();
                    int k = 0;
                    foreach (int n in p.FaceSizes)
                    {
                        if (n >= 3)
                            for (int i = 0; i < n; i++)
                            {
                                int vi = p.Indices[k + i];
                                pvi.Add(i == n - 1 ? ~vi : vi);
                                if (p.UVs != null) { uvs.Add(p.UVs[(k + i) * 2]); uvs.Add(p.UVs[(k + i) * 2 + 1]); }
                            }
                        k += n;
                    }
                    geom.Children.Add(N("PolygonVertexIndex", pvi.ToArray()));
                    geom.Children.Add(N("GeometryVersion", 124));
                    var layer = N("Layer", 0);
                    layer.Children.Add(N("Version", 100));
                    if (uvs.Count > 0)
                    {
                        var le = N("LayerElementUV", 0);
                        le.Children.Add(N("Version", 101));
                        le.Children.Add(N("Name", "UVMap"));
                        le.Children.Add(N("MappingInformationType", "ByPolygonVertex"));
                        le.Children.Add(N("ReferenceInformationType", "IndexToDirect"));
                        le.Children.Add(N("UV", uvs.ToArray()));
                        le.Children.Add(N("UVIndex", Enumerable.Range(0, uvs.Count / 2).ToArray()));
                        geom.Children.Add(le);
                        var lr = N("LayerElement"); lr.Children.Add(N("Type", "LayerElementUV")); lr.Children.Add(N("TypedIndex", 0));
                        layer.Children.Add(lr);
                    }
                    var lm = N("LayerElementMaterial", 0);
                    lm.Children.Add(N("Version", 101));
                    lm.Children.Add(N("Name", ""));
                    lm.Children.Add(N("MappingInformationType", "AllSame"));
                    lm.Children.Add(N("ReferenceInformationType", "IndexToDirect"));
                    lm.Children.Add(N("Materials", new[] { 0 }));
                    geom.Children.Add(lm);
                    var lrm = N("LayerElement"); lrm.Children.Add(N("Type", "LayerElementMaterial")); lrm.Children.Add(N("TypedIndex", 0));
                    layer.Children.Add(lrm);
                    geom.Children.Add(layer);
                    objects.Children.Add(geom);

                    var t = o.Transform;
                    var model = N("Model", mid, o.Name + "\0\u0001Model", "Mesh");
                    model.Children.Add(N("Version", 232));
                    model.Children.Add(Props70(
                        P("Lcl Translation", "Lcl Translation", "", "A", (double)t[0], (double)t[1], (double)t[2]),
                        P("Lcl Rotation", "Lcl Rotation", "", "A", (double)t[3], (double)t[4], (double)t[5]),
                        P("Lcl Scaling", "Lcl Scaling", "", "A", (double)t[6], (double)t[7], (double)t[8])));
                    model.Children.Add(N("Culling", "CullingOff"));
                    objects.Children.Add(model);

                    var mat = N("Material", matId, o.Name + "\0\u0001Material", "");
                    mat.Children.Add(N("Version", 102));
                    mat.Children.Add(N("ShadingModel", "Phong"));
                    mat.Children.Add(Props70(P("DiffuseColor", "Color", "", "A", (double)o.Color[0], (double)o.Color[1], (double)o.Color[2]),
                                             P("Diffuse", "Vector3D", "Vector", "", (double)o.Color[0], (double)o.Color[1], (double)o.Color[2])));
                    objects.Children.Add(mat);

                    conns.Children.Add(N("C", "OO", mid, 0L));
                    conns.Children.Add(N("C", "OO", gid, mid));
                    conns.Children.Add(N("C", "OO", matId, mid));
                    nModels++; nGeoms++; nMats++;
                }
                // units: UnitScaleFactor 100 (one file unit = 100 cm), so positions and vertices are plain metres
                var defs = N("Definitions");
                defs.Children.Add(N("Version", 100));
                defs.Children.Add(N("Count", nModels + nGeoms + nMats));
                foreach (var (type, count) in new[] { ("Model", nModels), ("Geometry", nGeoms), ("Material", nMats) })
                {
                    var ot = N("ObjectType", type); ot.Children.Add(N("Count", count)); defs.Children.Add(ot);
                }
                top.Add(defs);
                top.Add(objects);
                top.Add(conns);

                using var f = File.Create(path);
                using var w = new BinaryWriter(f);
                w.Write(Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0"));
                w.Write((byte)0x1A); w.Write((byte)0x00);
                w.Write(7400u);
                foreach (var n in top) WriteNode(w, n);
                w.Write(new byte[13]);   // top-level null record
                // footer
                w.Write(new byte[] { 0xfa, 0xbc, 0xab, 0x09, 0xd0, 0xc8, 0xd4, 0x66, 0xb1, 0x76, 0xfb, 0x83, 0x1c, 0xf7, 0x26, 0x7e });
                w.Write(new byte[4]);
                long padTo = (f.Position + 15) & ~15L;
                if (padTo == f.Position) padTo += 16;
                w.Write(new byte[padTo - f.Position]);
                w.Write(7400u);
                w.Write(new byte[120]);
                w.Write(new byte[] { 0xf8, 0x5a, 0x8c, 0x6a, 0xde, 0xf5, 0xd9, 0x7e, 0xec, 0xe9, 0x0c, 0xe3, 0x75, 0x8f, 0x29, 0x0b });
            }

            static void WriteNode(BinaryWriter w, Node n)
            {
                long start = w.BaseStream.Position;
                w.Write(0u); w.Write((uint)n.Props.Count); w.Write(0u);
                var name = Encoding.ASCII.GetBytes(n.Name);
                w.Write((byte)name.Length); w.Write(name);
                long propStart = w.BaseStream.Position;
                foreach (var p in n.Props) WriteProp(w, p);
                long propLen = w.BaseStream.Position - propStart;
                if (n.Children.Count > 0 || n.Props.Count == 0)
                {
                    foreach (var c in n.Children) WriteNode(w, c);
                    w.Write(new byte[13]);
                }
                long end = w.BaseStream.Position;
                w.BaseStream.Position = start;
                w.Write((uint)end); w.Write((uint)n.Props.Count); w.Write((uint)propLen);
                w.BaseStream.Position = end;
            }

            static void WriteProp(BinaryWriter w, object p)
            {
                switch (p)
                {
                    case int i: w.Write((byte)'I'); w.Write(i); break;
                    case long l: w.Write((byte)'L'); w.Write(l); break;
                    case double dv: w.Write((byte)'D'); w.Write(dv); break;
                    case float fv: w.Write((byte)'D'); w.Write((double)fv); break;
                    case string s: { var b = Encoding.UTF8.GetBytes(s); w.Write((byte)'S'); w.Write(b.Length); w.Write(b); break; }
                    case double[] da: WriteArray(w, 'd', da.Length, bw => { foreach (var x in da) bw.Write(x); }); break;
                    case int[] ia: WriteArray(w, 'i', ia.Length, bw => { foreach (var x in ia) bw.Write(x); }); break;
                    default: throw new InvalidOperationException("FBX property " + p.GetType().Name);
                }
            }

            static void WriteArray(BinaryWriter w, char type, int count, Action<BinaryWriter> body)
            {
                var raw = new MemoryStream();
                using (var bw = new BinaryWriter(raw, Encoding.UTF8, true)) body(bw);
                var z = new MemoryStream();
                using (var zs = new ZLibStream(z, CompressionLevel.Optimal, true)) zs.Write(raw.ToArray());
                byte[] data = z.ToArray();
                w.Write((byte)type); w.Write(count); w.Write(1); w.Write(data.Length); w.Write(data);
            }
        }
    }
}
