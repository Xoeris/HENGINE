using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // .hetrd ("HENGINE Three D"): the engine's own 3D model file. A zip holding
    //   hetrd.json            the header, the materials and the object list
    //   meshes/N.bin          one mesh per object: the polygon cage (n-gons kept) with its per-corner UVs, in the editor's units
    //   textures/<name>       every image the materials use
    // Every material in it is an Aureon USR graph (the full node graph, not a flattened colour), so a model keeps its look, its images
    // and its edits when it goes from one project to another. Meshes are stored as the editor holds them (2x metres, Y up); object
    // transforms are the viewport's own.
    public static partial class SceneIO
    {
        static class Hetrd
        {
            const string Magic = "HZM1";

            // ── write ──
            public static void Write(IOScene scene, string path)
            {
                using var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
                var texOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // source file -> name inside the archive
                var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string Texture(string file)
                {
                    if (texOf.TryGetValue(file, out var have)) return have;
                    string leaf = Path.GetFileName(file), name = leaf; int i = 1;
                    while (!usedNames.Add(name)) name = Path.GetFileNameWithoutExtension(leaf) + "_" + (i++) + Path.GetExtension(leaf);
                    var e = zip.CreateEntry("textures/" + name, CompressionLevel.Optimal);
                    using (var es = e.Open()) using (var fs = File.OpenRead(file)) fs.CopyTo(es);
                    return texOf[file] = "textures/" + name;
                }

                var materials = new JsonArray();
                var matIndex = new Dictionary<string, int>();   // graph JSON -> material index (objects sharing a look share an entry)
                var objects = new JsonArray();
                for (int oi = 0; oi < scene.Objects.Count; oi++)
                {
                    var o = scene.Objects[oi];
                    string graphJson = o.AureonJson ?? AureonConvert.From(o.Material ?? new IOMaterial { Name = o.Name, Base = (float[])o.Color.Clone(), Metallic = o.Metallic, Roughness = o.Roughness, BaseTex = o.TexturePath }).ToJson();
                    var graph = ShaderGraph.FromJson(graphJson);
                    foreach (var n in graph.Nodes)
                        foreach (var key in n.Strings.Keys.ToList())
                            if (key == "Image" && n.Strings[key] is { Length: > 0 } f && File.Exists(f)) n.Strings[key] = Texture(f);   // images travel inside the file
                    string stored = graph.ToJson();
                    if (!matIndex.TryGetValue(stored, out int mi))
                    {
                        mi = materials.Count; matIndex[stored] = mi;
                        materials.Add(new JsonObject { ["name"] = o.Material?.Name is { Length: > 0 } mn ? mn : o.Name, ["aureon"] = stored });
                    }
                    // the mesh
                    var p = o.Poly;
                    var e = zip.CreateEntry($"meshes/{oi}.bin", CompressionLevel.Optimal);
                    using (var ms = e.Open()) using (var w = new BinaryWriter(ms))
                    {
                        w.Write(Encoding.ASCII.GetBytes(Magic));
                        w.Write(p.Verts.Length / 3); w.Write(p.Indices.Length); w.Write(p.FaceSizes.Length); w.Write(p.UVs != null ? 1 : 0);
                        foreach (float v in p.Verts) w.Write(v);
                        foreach (int i in p.Indices) w.Write(i);
                        foreach (int s in p.FaceSizes) w.Write(s);
                        if (p.UVs != null) foreach (float u in p.UVs) w.Write(u);
                    }
                    objects.Add(new JsonObject
                    {
                        ["name"] = o.Name, ["mesh"] = $"meshes/{oi}.bin", ["material"] = mi,
                        ["transform"] = new JsonArray(o.Transform.Select(x => (JsonNode)x).ToArray()),
                        ["color"] = new JsonArray(o.Color.Select(x => (JsonNode)x).ToArray()),
                    });
                }
                var root = new JsonObject
                {
                    ["format"] = "hetrd", ["version"] = 1, ["generator"] = "HENGINE", ["units"] = "m", ["up"] = "Y", ["fps"] = scene.Fps,
                    ["materials"] = materials, ["objects"] = objects,
                };
                var he = zip.CreateEntry("hetrd.json", CompressionLevel.Optimal);
                using var hs = new StreamWriter(he.Open(), new UTF8Encoding(false));
                hs.Write(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }

            // ── read ──
            public static IOScene Read(string path)
            {
                var fi = new FileInfo(path);
                string key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(fi.FullName.ToLowerInvariant() + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks)))[..16];
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HENGINE", "hetrd-cache", key);
                using var zip = ZipFile.OpenRead(path);
                var head = zip.GetEntry("hetrd.json") ?? throw new InvalidDataException("not a .hetrd file (no hetrd.json)");
                JsonNode root;
                using (var s = head.Open()) root = JsonNode.Parse(s) ?? throw new InvalidDataException("empty .hetrd header");
                if ((string?)root["format"] != "hetrd") throw new InvalidDataException("not a .hetrd file");
                // images are unpacked beside a cache folder so the material graphs can point at real files
                foreach (var e in zip.Entries.Where(e => e.FullName.StartsWith("textures/") && e.Length > 0))
                {
                    string dest = Path.GetFullPath(Path.Combine(dir, e.FullName.Replace('/', Path.DirectorySeparatorChar)));
                    if (!dest.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!File.Exists(dest) || new FileInfo(dest).Length != e.Length) { Directory.CreateDirectory(Path.GetDirectoryName(dest)!); e.ExtractToFile(dest, true); }
                }
                var scene = new IOScene { Fps = (float?)root["fps"] ?? 24f };
                var mats = (root["materials"] as JsonArray)?.Select(m => (name: (string?)m?["name"] ?? "", json: (string?)m?["aureon"] ?? "")).ToList() ?? new();
                var used = new HashSet<string>();
                foreach (var on in root["objects"] as JsonArray ?? new JsonArray())
                {
                    if (on == null) continue;
                    var entry = zip.GetEntry((string?)on["mesh"] ?? "");
                    if (entry == null) { scene.Warnings.Add($"{(string?)on["name"]}: mesh missing"); continue; }
                    PolyData poly;
                    using (var ms = entry.Open()) using (var r = new BinaryReader(ms))
                    {
                        if (Encoding.ASCII.GetString(r.ReadBytes(4)) != Magic) { scene.Warnings.Add($"{(string?)on["name"]}: unknown mesh layout"); continue; }
                        int nv = r.ReadInt32(), nc = r.ReadInt32(), nf = r.ReadInt32(); bool uv = r.ReadInt32() != 0;
                        var verts = new float[nv * 3]; for (int i = 0; i < verts.Length; i++) verts[i] = r.ReadSingle();
                        var idx = new int[nc]; for (int i = 0; i < nc; i++) idx[i] = r.ReadInt32();
                        var sizes = new int[nf]; for (int i = 0; i < nf; i++) sizes[i] = r.ReadInt32();
                        var faces = new List<int[]>(); int k = 0;
                        foreach (int s in sizes) { faces.Add(idx.AsSpan(k, s).ToArray()); k += s; }
                        poly = PolyData.FromFaces(verts.ToList(), faces);
                        if (uv) { var uvs = new float[nc * 2]; for (int i = 0; i < uvs.Length; i++) uvs[i] = r.ReadSingle(); poly.UVs = uvs; }
                    }
                    var obj = new IOObject { Name = Unique((string?)on["name"] ?? "Object", used), Poly = poly };
                    if (on["transform"] is JsonArray ta && ta.Count >= 9) obj.Transform = ta.Select(x => (float)x!).ToArray();
                    if (on["color"] is JsonArray ca && ca.Count >= 3) obj.Color = ca.Select(x => (float)x!).Take(3).ToArray();
                    int mi = (int?)on["material"] ?? -1;
                    if (mi >= 0 && mi < mats.Count && mats[mi].json.Length > 0)
                    {
                        // the graph's images were stored as textures/<name>: point them at the unpacked files
                        var g = ShaderGraph.FromJson(mats[mi].json);
                        foreach (var n in g.Nodes)
                            foreach (var kk in n.Strings.Keys.ToList())
                                if (kk == "Image" && n.Strings[kk] is { } f && f.StartsWith("textures/")) n.Strings[kk] = Path.Combine(dir, f.Replace('/', Path.DirectorySeparatorChar));
                        obj.Material = new IOMaterial { Name = mats[mi].name, Base = (float[])obj.Color.Clone(), AureonJson = g.ToJson() };
                    }
                    scene.Objects.Add(obj);
                }
                return scene;
            }
        }
    }
}
