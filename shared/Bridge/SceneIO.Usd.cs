using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Universal Scene Description import: .usda (text), .usdc (binary "crate"), .usd (either) and .usdz (a zip of them with
    // their textures). Layers are read into a prim tree, composed (sublayers and references, the strongest opinion wins), and
    // meshes / basic shapes with their transforms and UsdPreviewSurface materials come out as IOScene objects.
    // Not read: variants, instancing / point instancers, skeletons, time samples (the default value is used), and the references
    // inside a binary .usdc (flatten the file first).
    public static partial class SceneIO
    {
        sealed record UsdAsset(string Path);

        sealed class UsdProp
        {
            public string Type = "";
            public object? Value;                       // double[] | string | string[] | UsdAsset | UsdAsset[] | null
            public List<string> Conns = new(), Targets = new();
            public string? Interp;
        }

        sealed class UsdPrim
        {
            public string Name = "", Path = "", Type = "";
            public UsdPrim? Parent;
            public UsdLayer Layer = null!;
            public List<UsdPrim> Kids = new();
            public Dictionary<string, UsdProp> Props = new();
            public Dictionary<string, object?> Meta = new();
            public List<(string asset, string prim)> Refs = new();
        }

        sealed class UsdLayer
        {
            public string File = "", Dir = "";
            public UsdPrim Root = new();
            public Dictionary<string, object?> Meta = new();
            public Dictionary<string, UsdPrim> Index = new();
            public List<string> SubLayers = new();
            public string? DefaultPrim => Meta.TryGetValue("defaultPrim", out var d) ? d as string : null;
        }

        static class Usd
        {
            // ════════════ entry ════════════
            public static IOScene Read(string path)
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                string file = path;
                if (ext == ".usdz") file = ExtractUsdz(path);
                var scene = new IOScene();
                var stage = new Stage(scene, file);
                stage.Load();
                stage.Convert();
                if (scene.Objects.Count == 0) scene.Warnings.Add("no meshes were found in the USD file");
                return scene;
            }

            static string ExtractUsdz(string path)
            {
                var fi = new FileInfo(path);
                string key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(fi.FullName.ToLowerInvariant() + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks)))[..16];
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HENGINE", "usdz-cache", key);
                using var zip = ZipFile.OpenRead(path);
                string? root = null;
                foreach (var e in zip.Entries)
                {
                    if (e.FullName.EndsWith("/") || e.Length == 0 && e.Name.Length == 0) continue;
                    string dest = Path.GetFullPath(Path.Combine(dir, e.FullName.Replace('/', Path.DirectorySeparatorChar)));
                    if (!dest.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;   // never write outside the cache
                    if (!File.Exists(dest) || new FileInfo(dest).Length != e.Length)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        e.ExtractToFile(dest, true);
                    }
                    string x = Path.GetExtension(e.Name).ToLowerInvariant();
                    if (root == null && x is ".usd" or ".usda" or ".usdc") root = dest;
                }
                return root ?? throw new InvalidDataException("the USDZ archive has no USD layer");
            }

            // ════════════ stage: layers + composition + conversion ════════════
            sealed class Stage
            {
                readonly IOScene scene;
                readonly string rootFile;
                readonly Dictionary<string, UsdLayer> layers = new(StringComparer.OrdinalIgnoreCase);
                UsdLayer root = null!;
                readonly List<UsdLayer> stackLayers = new();   // root first, then sublayers (strong -> weak)
                readonly HashSet<string> used = new();
                readonly Dictionary<string, IOMaterial> matCache = new();
                float meters = 1f; bool zUp;

                public Stage(IOScene s, string file) { scene = s; rootFile = file; }

                UsdLayer? LoadLayer(string file)
                {
                    file = Path.GetFullPath(file);
                    if (layers.TryGetValue(file, out var have)) return have;
                    if (!File.Exists(file)) { scene.Warnings.Add("USD layer not found: " + Path.GetFileName(file)); return null; }
                    UsdLayer l;
                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    try
                    {
                        if (ext == ".usdz") l = LoadLayer(ExtractUsdz(file))!;
                        else
                        {
                            byte[] head = new byte[8];
                            using (var fs = File.OpenRead(file)) fs.Read(head, 0, 8);
                            l = Encoding.ASCII.GetString(head) == "PXR-USDC" ? new Crate(File.ReadAllBytes(file), scene).Read() : new Usda(File.ReadAllText(file)).Read();
                        }
                    }
                    catch (Exception ex) { scene.Warnings.Add($"USD layer {Path.GetFileName(file)}: {ex.Message}"); return null; }
                    l.File = file; l.Dir = Path.GetDirectoryName(file)!;
                    layers[file] = l;
                    void Tag(UsdPrim p) { p.Layer = l; l.Index[p.Path] = p; foreach (var k in p.Kids) Tag(k); }
                    Tag(l.Root);
                    return l;
                }

                public void Load()
                {
                    root = LoadLayer(rootFile) ?? throw new InvalidDataException("cannot read the USD file");
                    stackLayers.Add(root);
                    void Subs(UsdLayer l, int depth)
                    {
                        if (depth > 8) return;
                        foreach (var s in l.SubLayers)
                            if (LoadLayer(Path.Combine(l.Dir, s.Replace('/', Path.DirectorySeparatorChar))) is { } sl && !stackLayers.Contains(sl)) { stackLayers.Add(sl); Subs(sl, depth + 1); }
                    }
                    Subs(root, 0);
                    foreach (var l in stackLayers)
                    {
                        if (l.Meta.TryGetValue("metersPerUnit", out var m) && m is double[] md && md.Length > 0 && md[0] > 0) { meters = (float)md[0]; break; }
                    }
                    foreach (var l in stackLayers)
                        if (l.Meta.TryGetValue("upAxis", out var u) && u is string us) { zUp = us.StartsWith("Z", StringComparison.OrdinalIgnoreCase); break; }
                }

                // ── composition: a prim is a stack of opinions (own first, then what it references) ──
                List<UsdPrim> Expand(UsdPrim p, int depth = 0)
                {
                    var r = new List<UsdPrim> { p };
                    if (depth > 12) return r;
                    foreach (var (asset, prim) in p.Refs)
                    {
                        UsdLayer? l = asset.Length == 0 ? p.Layer : LoadLayer(Path.Combine(p.Layer.Dir, asset.Replace('/', Path.DirectorySeparatorChar)));
                        if (l == null) continue;
                        string target = prim.Length > 0 ? prim : (l.DefaultPrim is { Length: > 0 } d ? "/" + d : "");
                        if (target.Length == 0 && l.Root.Kids.Count > 0) target = l.Root.Kids[0].Path;
                        if (l.Index.TryGetValue(target, out var tp) && tp != p) r.AddRange(Expand(tp, depth + 1));
                    }
                    return r;
                }

                static UsdProp? Prop(List<UsdPrim> s, string name)
                {
                    foreach (var p in s) if (p.Props.TryGetValue(name, out var v)) return v;
                    return null;
                }
                static UsdProp? PropWithValue(List<UsdPrim> s, string name)
                {
                    foreach (var p in s) if (p.Props.TryGetValue(name, out var v) && (v.Value != null || v.Conns.Count > 0 || v.Targets.Count > 0)) return v;
                    return null;
                }
                static string TypeOf(List<UsdPrim> s) => s.Select(p => p.Type).FirstOrDefault(t => t.Length > 0) ?? "";

                List<List<UsdPrim>> ChildStacks(List<UsdPrim> s)
                {
                    var names = new List<string>();
                    foreach (var p in s) foreach (var k in p.Kids) if (!names.Contains(k.Name)) names.Add(k.Name);
                    var res = new List<List<UsdPrim>>();
                    foreach (var n in names)
                    {
                        var cs = new List<UsdPrim>();
                        foreach (var p in s) foreach (var k in p.Kids) if (k.Name == n) cs.AddRange(Expand(k));
                        res.Add(cs);
                    }
                    return res;
                }

                // ── conversion ──
                public void Convert()
                {
                    var rootStack = new List<UsdPrim>();
                    foreach (var l in stackLayers) rootStack.Add(l.Root);
                    var rootM = Matrix4x4.CreateScale(meters) * (zUp ? ZUpMatrix : Matrix4x4.Identity);
                    foreach (var cs in ChildStacks(rootStack)) Walk(cs, rootM, null, null, 0);
                }

                static double[] D(UsdProp? p) => p?.Value as double[] ?? Array.Empty<double>();

                Matrix4x4 LocalMatrix(List<UsdPrim> s)
                {
                    var order = PropWithValue(s, "xformOpOrder")?.Value as string[];
                    if (order == null) return Matrix4x4.Identity;
                    var local = Matrix4x4.Identity;
                    foreach (var raw in order)
                    {
                        bool inv = raw.StartsWith("!invert!");
                        string name = inv ? raw.Substring(8) : raw;
                        if (name.Contains("resetXformStack")) continue;
                        var v = D(PropWithValue(s, name));
                        string[] parts = name.Split(':');
                        string op = parts.Length > 1 ? parts[1] : "";
                        Matrix4x4 n;
                        static Matrix4x4 Rot(char axis, double deg) { float a = (float)(deg * Math.PI / 180); return axis == 'X' ? Matrix4x4.CreateRotationX(a) : axis == 'Y' ? Matrix4x4.CreateRotationY(a) : Matrix4x4.CreateRotationZ(a); }
                        if (op == "translate" && v.Length >= 3) n = Matrix4x4.CreateTranslation((float)v[0], (float)v[1], (float)v[2]);
                        else if (op == "scale" && v.Length >= 3) n = Matrix4x4.CreateScale((float)v[0], (float)v[1], (float)v[2]);
                        else if (op == "scale" && v.Length == 1) n = Matrix4x4.CreateScale((float)v[0]);
                        else if (op is "rotateX" or "rotateY" or "rotateZ" && v.Length >= 1) n = Rot(op[6], v[0]);
                        else if (op.StartsWith("rotate") && op.Length == 9 && v.Length >= 3)
                        {
                            // rotateXYZ: X first, then Y, then Z (row vectors: Rx * Ry * Rz)
                            var idx = new Dictionary<char, int> { ['X'] = 0, ['Y'] = 1, ['Z'] = 2 };
                            n = Matrix4x4.Identity;
                            foreach (char c in op.Substring(6)) n = n * Rot(c, v[idx[c]]);
                        }
                        else if (op == "orient" && v.Length >= 4) n = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(new Quaternion((float)v[1], (float)v[2], (float)v[3], (float)v[0])));
                        else if (op == "transform" && v.Length >= 16) n = new Matrix4x4((float)v[0], (float)v[1], (float)v[2], (float)v[3], (float)v[4], (float)v[5], (float)v[6], (float)v[7], (float)v[8], (float)v[9], (float)v[10], (float)v[11], (float)v[12], (float)v[13], (float)v[14], (float)v[15]);
                        else continue;
                        if (inv && Matrix4x4.Invert(n, out var ni)) n = ni;
                        local = n * local;
                    }
                    return local;
                }

                void Walk(List<UsdPrim> s, Matrix4x4 parent, string? binding, UsdLayer? bindingLayer, int depth)
                {
                    if (depth > 64) return;
                    if (PropMeta(s, "active") is false) return;
                    string type = TypeOf(s);
                    if (type is "Material" or "Shader" or "NodeGraph" or "GeomSubset" or "Skeleton" or "SkelAnimation" or "Light" or "DistantLight" or "DomeLight" or "RectLight" or "SphereLight" or "DiskLight" or "CylinderLight" or "Camera") return;
                    if (PropWithValue(s, "purpose")?.Value is string pur && pur is "guide" or "proxy") return;
                    if (PropWithValue(s, "visibility")?.Value is string vis && vis == "invisible") return;
                    var world = LocalMatrix(s) * parent;
                    // material binding is inherited by everything below
                    var bp = PropWithValue(s, "material:binding");
                    if (bp != null && bp.Targets.Count > 0)
                    {
                        binding = bp.Targets[0];
                        bindingLayer = s.First(p => p.Props.ContainsKey("material:binding")).Layer;
                    }
                    if (type is "Mesh") Mesh(s, world, binding, bindingLayer);
                    else if (type is "Cube" or "Sphere" or "Cylinder" or "Cone" or "Capsule") Shape(s, type, world, binding, bindingLayer);
                    else if (type == "PointInstancer") scene.Warnings.Add($"{s[0].Name}: point instancers are not read");
                    foreach (var cs in ChildStacks(s)) Walk(cs, world, binding, bindingLayer, depth + 1);
                }

                static object? PropMeta(List<UsdPrim> s, string key)
                {
                    foreach (var p in s) if (p.Meta.TryGetValue(key, out var v)) return v is bool b ? b : v is double[] d && d.Length > 0 ? d[0] != 0 : v is string str ? str is "true" or "1" : v;
                    return null;
                }

                // ── materials ──
                IOMaterial? MaterialFor(string? binding, UsdLayer? layer)
                {
                    if (binding == null) return null;
                    string key = (layer?.File ?? "") + "|" + binding;
                    if (matCache.TryGetValue(key, out var have)) return have;
                    UsdPrim? mp = null; UsdLayer? ml = null;
                    if (layer != null && layer.Index.TryGetValue(binding, out var a)) { mp = a; ml = layer; }
                    else foreach (var l in layers.Values) if (l.Index.TryGetValue(binding, out var b) && b.Type == "Material") { mp = b; ml = l; break; }
                    if (mp == null || ml == null) return null;
                    return matCache[key] = ReadMaterial(mp, ml);
                }

                IOMaterial ReadMaterial(UsdPrim mat, UsdLayer layer)
                {
                    var m = new IOMaterial { Name = mat.Name };
                    UsdPrim? sh = null;
                    if (mat.Props.TryGetValue("outputs:surface", out var os) && os.Conns.Count > 0)
                    {
                        string t = os.Conns[0]; int dot = t.LastIndexOf('.');
                        if (layer.Index.TryGetValue(dot > 0 ? t.Substring(0, dot) : t, out var sp)) sh = sp;
                    }
                    sh ??= mat.Kids.FirstOrDefault(k => k.Type == "Shader" && IdOf(k) == "UsdPreviewSurface");
                    if (sh == null) { m.Notes.Add("no UsdPreviewSurface shader (other shading networks are not read)"); return m; }
                    string id = IdOf(sh);
                    if (id != "UsdPreviewSurface") { m.Notes.Add($"shader {id} is not UsdPreviewSurface (only that is read)"); return m; }

                    (double[]? val, string? tex, string? ch, double[]? scale) In(string name)
                    {
                        if (!sh.Props.TryGetValue("inputs:" + name, out var p)) return (null, null, null, null);
                        if (p.Conns.Count > 0)
                        {
                            string t = p.Conns[0]; int dot = t.LastIndexOf('.');
                            string ppath = dot > 0 ? t.Substring(0, dot) : t, outName = dot > 0 ? t.Substring(dot + 1).Replace("outputs:", "") : "rgb";
                            if (layer.Index.TryGetValue(ppath, out var tp) && IdOf(tp) == "UsdUVTexture" && tp.Props.TryGetValue("inputs:file", out var fp) && (fp.Value is UsdAsset fa))
                            {
                                string? full = FindTexture(tp.Layer.Dir, fa.Path);
                                if (full == null) { m.Notes.Add($"texture not found: {Path.GetFileName(fa.Path)}"); return (null, null, null, null); }
                                tp.Props.TryGetValue("inputs:scale", out var sc);
                                return (null, full, outName, sc?.Value as double[]);
                            }
                            return (null, null, null, null);   // another node type: not read
                        }
                        return (p.Value as double[], null, null, null);
                    }

                    var (dv, dt, _, dscale) = In("diffuseColor");
                    if (dt != null) { m.BaseTex = dt; m.Base = dscale is { Length: >= 3 } ? new[] { (float)dscale[0], (float)dscale[1], (float)dscale[2] } : new[] { 1f, 1f, 1f }; }
                    else if (dv is { Length: >= 3 }) m.Base = new[] { (float)dv[0], (float)dv[1], (float)dv[2] };
                    var (ev, et, _, _) = In("emissiveColor");
                    if (et != null) { m.EmissiveTex = et; m.Emissive = new[] { 1f, 1f, 1f }; }
                    else if (ev is { Length: >= 3 }) m.Emissive = new[] { (float)ev[0], (float)ev[1], (float)ev[2] };
                    var (mv, mt, mch, _) = In("metallic");
                    if (mt != null) { m.MetalTex = mt; m.Metallic = 1f; if (mch != "r") m.Notes.Add("the metallic map channel " + mch + " is used as a grey map"); }
                    else if (mv is { Length: >= 1 }) m.Metallic = (float)mv[0];
                    var (rv, rt, rch, _) = In("roughness");
                    if (rt != null) { m.RoughTex = rt; m.Roughness = 1f; if (rch != "r") m.Notes.Add("the roughness map channel " + rch + " is used as a grey map"); }
                    else if (rv is { Length: >= 1 }) m.Roughness = (float)rv[0];
                    var (_, nt, _, _) = In("normal"); if (nt != null) m.NormalTex = nt;
                    var (_, ot, _, _) = In("occlusion"); if (ot != null) m.OcclusionTex = ot;
                    var (ov, otx, och, _) = In("opacity");
                    if (otx != null) { m.AlphaMode = "BLEND"; if (otx != m.BaseTex) m.Notes.Add("a separate opacity map is not used (only the colour map's alpha channel)"); }
                    else if (ov is { Length: >= 1 } && ov[0] < 0.999) { m.Alpha = (float)ov[0]; m.AlphaMode = "BLEND"; }
                    var (thr, _, _, _) = In("opacityThreshold");
                    if (thr is { Length: >= 1 } && thr[0] > 0) { m.AlphaMode = "MASK"; m.AlphaCutoff = (float)thr[0]; }
                    var (cc, _, _, _) = In("clearcoat"); if (cc is { Length: >= 1 }) m.Clearcoat = (float)cc[0];
                    var (ccr, _, _, _) = In("clearcoatRoughness"); if (ccr is { Length: >= 1 }) m.ClearcoatRough = (float)ccr[0];
                    var (ior, _, _, _) = In("ior"); if (ior is { Length: >= 1 } && ior[0] > 1) m.Ior = (float)ior[0];
                    return m;
                }

                static string IdOf(UsdPrim p) => p.Props.TryGetValue("info:id", out var v) && v.Value is string s ? s : "";

                // ── meshes ──
                void Mesh(List<UsdPrim> s, Matrix4x4 world, string? binding, UsdLayer? bindingLayer)
                {
                    var pts = D(PropWithValue(s, "points"));
                    var counts = D(PropWithValue(s, "faceVertexCounts"));
                    var idx = D(PropWithValue(s, "faceVertexIndices"));
                    if (pts.Length < 3 || counts.Length == 0 || idx.Length == 0) return;
                    bool flip = FlipsWinding(world) ^ (PropWithValue(s, "orientation")?.Value is string o && o == "leftHanded");

                    // texture coordinates: the "st" primvar, else the first texCoord2f one
                    UsdProp? uvp = Prop(s, "primvars:st");
                    string uvName = "primvars:st";
                    if (uvp?.Value is not double[])
                    {
                        uvp = null;
                        foreach (var p in s) foreach (var kv in p.Props) if (kv.Key.StartsWith("primvars:") && !kv.Key.EndsWith(":indices") && kv.Value.Type.StartsWith("texCoord2") && kv.Value.Value is double[]) { uvp = kv.Value; uvName = kv.Key; break; }
                    }
                    double[] uv = uvp?.Value as double[] ?? Array.Empty<double>();
                    double[] uvIdx = uvp != null ? D(PropWithValue(s, uvName + ":indices")) : Array.Empty<double>();
                    string interp = uvp?.Interp ?? "vertex";

                    // GeomSubsets: faces with their own material
                    var faceGroup = new int[counts.Length];   // 0 = the mesh's own binding, k = subset k
                    var groups = new List<(string? binding, UsdLayer? layer)> { (binding, bindingLayer) };
                    foreach (var cs in ChildStacks(s))
                    {
                        if (TypeOf(cs) != "GeomSubset") continue;
                        var fi = D(PropWithValue(cs, "indices"));
                        var bp = PropWithValue(cs, "material:binding");
                        if (fi.Length == 0 || bp == null || bp.Targets.Count == 0) continue;
                        groups.Add((bp.Targets[0], cs.First(p => p.Props.ContainsKey("material:binding")).Layer));
                        foreach (double f in fi) if (f >= 0 && f < faceGroup.Length) faceGroup[(int)f] = groups.Count - 1;
                    }

                    var dispColor = Prop(s, "primvars:displayColor")?.Value as double[];
                    string name = s[0].Name;
                    for (int g = 0; g < groups.Count; g++)
                    {
                        var acc = new MeshAcc();
                        for (int i = 0; i + 2 < pts.Length; i += 3) acc.P.Add(Vector3.Transform(new Vector3((float)pts[i], (float)pts[i + 1], (float)pts[i + 2]), world));
                        int c = 0;
                        for (int f = 0; f < counts.Length; f++)
                        {
                            int n = (int)counts[f];
                            if (c + n > idx.Length) break;
                            if (faceGroup[f] == g && n >= 3)
                            {
                                var fv = new int[n]; Vector2[]? fuv = uv.Length > 0 && interp is "faceVarying" or "vertex" ? new Vector2[n] : null;
                                for (int k = 0; k < n; k++)
                                {
                                    fv[k] = (int)idx[c + k];
                                    if (fuv != null)
                                    {
                                        int t = interp == "faceVarying" ? (uvIdx.Length > 0 ? (int)uvIdx[c + k] : c + k) : (uvIdx.Length > 0 ? (int)uvIdx[fv[k]] : fv[k]);
                                        fuv[k] = t >= 0 && t * 2 + 1 < uv.Length ? new Vector2((float)uv[t * 2], (float)uv[t * 2 + 1]) : Vector2.Zero;
                                    }
                                }
                                acc.Face(fv, fuv, flip);
                            }
                            c += n;
                        }
                        if (acc.F.Count == 0) continue;
                        acc.Mat = MaterialFor(groups[g].binding, groups[g].layer);
                        if (acc.Mat == null && dispColor is { Length: >= 3 }) acc.Mat = new IOMaterial { Base = new[] { (float)dispColor[0], (float)dispColor[1], (float)dispColor[2] } };
                        string nm = groups.Count > 1 && acc.Mat != null && acc.Mat.Name.Length > 0 ? name + "_" + acc.Mat.Name : name;
                        var obj = acc.Build(nm, used);
                        if (obj != null) scene.Objects.Add(obj);
                    }
                }

                // ── shapes (Cube / Sphere / Cylinder / Cone) ──
                void Shape(List<UsdPrim> s, string type, Matrix4x4 world, string? binding, UsdLayer? bindingLayer)
                {
                    double Num(string n, double def) => D(PropWithValue(s, n)) is { Length: > 0 } d ? d[0] : def;
                    var acc = new MeshAcc();
                    bool flip = FlipsWinding(world);
                    void P(float x, float y, float z) => acc.P.Add(Vector3.Transform(new Vector3(x, y, z), world));
                    switch (type)
                    {
                        case "Cube":
                        {
                            float h = (float)Num("size", 2) / 2;
                            foreach (var p in new[] { (-h, -h, -h), (h, -h, -h), (h, h, -h), (-h, h, -h), (-h, -h, h), (h, -h, h), (h, h, h), (-h, h, h) }) P(p.Item1, p.Item2, p.Item3);
                            foreach (var f in new[] { new[] { 0, 3, 2, 1 }, new[] { 4, 5, 6, 7 }, new[] { 0, 1, 5, 4 }, new[] { 2, 3, 7, 6 }, new[] { 1, 2, 6, 5 }, new[] { 0, 4, 7, 3 } }) acc.Face(f, null, flip);
                            break;
                        }
                        case "Sphere":
                        {
                            float r = (float)Num("radius", 1); const int seg = 32, ring = 16;
                            for (int j = 0; j <= ring; j++) for (int i = 0; i < seg; i++) { float a = j * MathF.PI / ring, b = i * 2 * MathF.PI / seg; P(r * MathF.Sin(a) * MathF.Cos(b), r * MathF.Sin(a) * MathF.Sin(b), r * MathF.Cos(a)); }
                            for (int j = 0; j < ring; j++) for (int i = 0; i < seg; i++) { int a = j * seg + i, b = j * seg + (i + 1) % seg, c = (j + 1) * seg + (i + 1) % seg, d = (j + 1) * seg + i; acc.Face(new[] { a, b, c, d }, null, flip); }
                            break;
                        }
                        default:   // Cylinder / Cone / Capsule (as a cylinder): axis Z unless "axis" says otherwise
                        {
                            float r = (float)Num("radius", 1), h = (float)Num("height", 2); const int seg = 32;
                            string axis = PropWithValue(s, "axis")?.Value as string ?? "Z";
                            float rt = type == "Cone" ? 0f : r;
                            void Q(float a, float b, float z) { if (axis == "X") P(z, a, b); else if (axis == "Y") P(a, z, b); else P(a, b, z); }
                            for (int i = 0; i < seg; i++) { float b = i * 2 * MathF.PI / seg; Q(rt * MathF.Cos(b), rt * MathF.Sin(b), h / 2); }
                            for (int i = 0; i < seg; i++) { float b = i * 2 * MathF.PI / seg; Q(r * MathF.Cos(b), r * MathF.Sin(b), -h / 2); }
                            for (int i = 0; i < seg; i++) acc.Face(new[] { i, (i + 1) % seg, seg + (i + 1) % seg, seg + i }, null, flip);
                            acc.Face(Enumerable.Range(0, seg).ToArray(), null, flip);
                            acc.Face(Enumerable.Range(seg, seg).Reverse().ToArray(), null, flip);
                            if (type == "Capsule") scene.Warnings.Add($"{s[0].Name}: a Capsule is imported as a cylinder");
                            break;
                        }
                    }
                    acc.Mat = MaterialFor(binding, bindingLayer);
                    if (acc.Mat == null && Prop(s, "primvars:displayColor")?.Value is double[] { Length: >= 3 } dc) acc.Mat = new IOMaterial { Base = new[] { (float)dc[0], (float)dc[1], (float)dc[2] } };
                    var o = acc.Build(s[0].Name, used);
                    if (o != null) scene.Objects.Add(o);
                }
            }

            // ════════════ USDA text parser ════════════
            sealed class Usda
            {
                readonly string t; int p;
                public Usda(string text) { t = text; }

                void Ws()
                {
                    while (p < t.Length)
                    {
                        char c = t[p];
                        if (c == '#') { while (p < t.Length && t[p] != '\n') p++; }
                        else if (char.IsWhiteSpace(c) || c == ';') p++;
                        else break;
                    }
                }
                bool Eof { get { Ws(); return p >= t.Length; } }
                char Peek { get { Ws(); return p < t.Length ? t[p] : '\0'; } }
                void Expect(char c) { if (Peek != c) throw new FormatException($"expected '{c}' near \"{Near()}\""); p++; }
                string Near() => t.Substring(Math.Min(p, t.Length), Math.Min(30, Math.Max(0, t.Length - p))).Replace('\n', ' ');

                static bool WordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == ':' || c == '.' || c == '-' || c == '+' || c == '*' || c == '!';
                string Word()
                {
                    Ws();
                    int s = p;
                    while (p < t.Length && WordChar(t[p])) p++;
                    return t.Substring(s, p - s);
                }

                string Str()
                {
                    char q = t[p];
                    if (p + 2 < t.Length && t[p + 1] == q && t[p + 2] == q)   // triple quoted
                    {
                        p += 3; int e = t.IndexOf(new string(q, 3), p, StringComparison.Ordinal); if (e < 0) e = t.Length;
                        string r = t.Substring(p, e - p); p = Math.Min(t.Length, e + 3); return r;
                    }
                    p++;
                    var sb = new StringBuilder();
                    while (p < t.Length && t[p] != q)
                    {
                        if (t[p] == '\\' && p + 1 < t.Length) { p++; sb.Append(t[p] switch { 'n' => '\n', 't' => '\t', _ => t[p] }); }
                        else sb.Append(t[p]);
                        p++;
                    }
                    p++;
                    return sb.ToString();
                }

                string Asset()
                {
                    if (p + 2 < t.Length && t[p + 1] == '@' && t[p + 2] == '@')
                    {
                        p += 3; int e = t.IndexOf("@@@", p, StringComparison.Ordinal); if (e < 0) e = t.Length;
                        string r = t.Substring(p, e - p); p = Math.Min(t.Length, e + 3); return r;
                    }
                    p++; int s = p;
                    while (p < t.Length && t[p] != '@') p++;
                    string a = t.Substring(s, p - s); p++;
                    return a;
                }

                string PathRef()
                {
                    p++; int s = p;
                    while (p < t.Length && t[p] != '>') p++;
                    string r = t.Substring(s, p - s); p++;
                    return r;
                }

                // any value -> double[] | string | string[] | UsdAsset | UsdAsset[] | List<string> (paths) | null
                object? Value()
                {
                    char c = Peek;
                    switch (c)
                    {
                        case '"': case '\'': return Str();
                        case '@': return new UsdAsset(Asset());
                        case '<': return new List<string> { PathRef() };
                        case '(': case '[': return ListValue();
                        case '{': SkipBalanced(); return null;
                        default:
                        {
                            string w = Word();
                            if (w.Length == 0) { p++; return null; }
                            if (double.TryParse(w, NumberStyles.Float, CI, out double d)) return new[] { d };
                            if (w is "inf" or "+inf") return new[] { double.PositiveInfinity };
                            if (w == "-inf") return new[] { double.NegativeInfinity };
                            if (w is "nan" or "-nan") return new[] { double.NaN };
                            if (w == "true") return new[] { 1.0 };
                            if (w == "false") return new[] { 0.0 };
                            if (w == "None") return null;
                            // a typed value like "dictionary" or a bare token
                            return w;
                        }
                    }
                }

                object? ListValue()
                {
                    char close = t[p] == '(' ? ')' : ']';
                    p++;
                    var nums = new List<double>(); var items = new List<object?>();
                    bool numeric = true;
                    while (Peek != close)
                    {
                        if (p >= t.Length) throw new FormatException("unterminated list");
                        if (Peek == ',') { p++; continue; }
                        var v = Value();
                        if (v is double[] d && numeric) nums.AddRange(d);
                        else
                        {
                            if (numeric) { numeric = false; items.AddRange(nums.Select(x => (object?)new[] { x })); }
                            items.Add(v);
                        }
                    }
                    p++;
                    if (numeric) return nums.ToArray();
                    // lists of strings / assets / paths
                    if (items.All(i => i is string)) return items.Cast<string>().ToArray();
                    if (items.All(i => i is UsdAsset)) return items.Cast<UsdAsset>().ToArray();
                    if (items.All(i => i is List<string>)) return items.SelectMany(i => (List<string>)i!).ToList();
                    return items;
                }

                void SkipBalanced()
                {
                    char open = t[p], close = open == '{' ? '}' : open == '(' ? ')' : ']';
                    int depth = 0;
                    while (p < t.Length)
                    {
                        char c = t[p];
                        if (c == '"' || c == '\'') { Str(); continue; }
                        if (c == '@') { Asset(); continue; }
                        if (c == '#') { while (p < t.Length && t[p] != '\n') p++; continue; }
                        if (c == open) depth++;
                        else if (c == close) { depth--; if (depth == 0) { p++; return; } }
                        p++;
                    }
                }

                // ( key = value  prepend key = value  "doc" ... )
                Dictionary<string, object?> Metadata(List<(string asset, string prim)>? refs, List<string>? subs)
                {
                    var meta = new Dictionary<string, object?>();
                    Expect('(');
                    while (Peek != ')')
                    {
                        if (p >= t.Length) throw new FormatException("unterminated metadata");
                        if (Peek == '"' || Peek == '\'') { Str(); continue; }
                        string key = Word();
                        if (key is "prepend" or "append" or "add" or "delete" or "reorder") key = Word();
                        if (key.Length == 0) { p++; continue; }
                        if (Peek != '=') continue;
                        p++;
                        bool isRef = key is "references" or "payload" && refs != null;
                        bool isSub = key == "subLayers" && subs != null;
                        if (isRef || isSub) { ParseRefs(key, refs, subs); continue; }
                        var v = Value();
                        meta[key] = v;
                    }
                    p++;
                    return meta;
                }

                // references = @a.usd@</P>  |  [@a.usd@, @b.usd@</Q>]  |  </Local>
                void ParseRefs(string key, List<(string asset, string prim)>? refs, List<string>? subs)
                {
                    void One()
                    {
                        string asset = ""; string prim = "";
                        if (Peek == '@') { asset = Asset(); }
                        if (Peek == '<') prim = PathRef();
                        if (Peek == '(') SkipBalanced();   // layer offset
                        if (key == "subLayers") { if (asset.Length > 0) subs!.Add(asset); }
                        else refs!.Add((asset, prim));
                    }
                    if (Peek == '[') { p++; while (Peek != ']') { if (p >= t.Length) throw new FormatException("unterminated references"); if (Peek == ',') { p++; continue; } One(); } p++; }
                    else if (Peek == 'N') Word();
                    else One();
                }

                public UsdLayer Read()
                {
                    var layer = new UsdLayer();
                    // "#usda 1.0" header is a comment to Ws()
                    if (Peek == '(')
                    {
                        var subs = new List<string>();
                        layer.Meta = Metadata(null, subs);
                        layer.SubLayers = subs;
                    }
                    // sublayers can also be written with a list-op keyword inside the same block; Metadata() handles that via ParseRefs
                    layer.Root = new UsdPrim { Path = "/", Name = "" };
                    while (!Eof)
                    {
                        string spec = Word();
                        if (spec is "def" or "over" or "class") layer.Root.Kids.Add(Prim(layer.Root, "", spec));
                        else if (spec.Length == 0) p++;
                        else if (spec == "variantSet") SkipStatement();
                    }
                    return layer;
                }

                void SkipStatement()
                {
                    while (Peek != '{' && p < t.Length) { if (Peek == '"') Str(); else p++; }
                    if (p < t.Length) SkipBalanced();
                }

                UsdPrim Prim(UsdPrim parent, string parentPath, string specifier)
                {
                    var prim = new UsdPrim { Parent = parent };
                    string w = Peek is '"' or '\'' ? "" : Word();
                    prim.Type = w;
                    prim.Name = Str2();
                    prim.Path = parent.Path == "/" ? "/" + prim.Name : parent.Path + "/" + prim.Name;
                    if (Peek == '(')
                    {
                        var refs = new List<(string, string)>();
                        prim.Meta = Metadata(refs, null);
                        prim.Refs = refs;
                    }
                    if (Peek != '{') return prim;
                    p++;
                    while (Peek != '}')
                    {
                        if (p >= t.Length) throw new FormatException("unterminated prim " + prim.Name);
                        string first = Word();
                        if (first is "def" or "over" or "class")
                        {
                            var kid = Prim(prim, prim.Path, first);
                            var existing = prim.Kids.FirstOrDefault(k => k.Name == kid.Name);
                            if (existing != null && first == "over") MergeOver(existing, kid);
                            else prim.Kids.Add(kid);
                        }
                        else if (first == "variantSet") SkipStatement();
                        else if (first is "reorder") { Word(); if (Peek == '=') { p++; Value(); } }
                        else Property(prim, first);
                    }
                    p++;
                    return prim;
                }

                static void MergeOver(UsdPrim into, UsdPrim over)
                {
                    foreach (var kv in over.Props) into.Props[kv.Key] = kv.Value;
                    foreach (var k in over.Kids) { k.Parent = into; into.Kids.Add(k); }
                    if (into.Type.Length == 0) into.Type = over.Type;
                    into.Refs.AddRange(over.Refs);
                }

                string Str2()
                {
                    if (Peek is not ('"' or '\'')) throw new FormatException("expected a prim name near \"" + Near() + "\"");
                    return Str();
                }

                // [custom] [uniform|varying|config] type[] name[.suffix] [= value] [( metadata )]      rel name [= targets]
                void Property(UsdPrim prim, string first)
                {
                    string w = first;
                    if (w is "prepend" or "append" or "add" or "delete") w = Word();
                    bool custom = false;
                    while (w is "custom" or "uniform" or "varying" or "config") { custom |= w == "custom"; w = Word(); }
                    string type = w;
                    Ws();
                    if (p + 1 < t.Length && t[p] == '[' && t[p + 1] == ']') { p += 2; type += "[]"; }
                    string name = Word();
                    if (name.Length == 0) { p++; return; }
                    string suffix = "";
                    foreach (var sfx in new[] { ".connect", ".timeSamples", ".default" })
                        if (name.EndsWith(sfx)) { suffix = sfx; name = name.Substring(0, name.Length - sfx.Length); break; }
                    if (!prim.Props.TryGetValue(name, out var prop)) { prop = new UsdProp { Type = type }; prim.Props[name] = prop; }
                    else if (type.Length > 0 && prop.Type.Length == 0) prop.Type = type;
                    object? val = null; bool has = false;
                    if (Peek == '=')
                    {
                        p++; has = true;
                        if (suffix == ".timeSamples") val = FirstTimeSample();
                        else val = Value();
                    }
                    if (Peek == '(') { var meta = Metadata(null, null); if (meta.TryGetValue("interpolation", out var ip) && ip is string ips) prop.Interp = ips; }
                    if (!has) return;
                    if (type == "rel" || type.StartsWith("rel"))
                    {
                        if (val is List<string> paths) prop.Targets.AddRange(paths);
                        return;
                    }
                    if (suffix == ".connect")
                    {
                        if (val is List<string> cp) prop.Conns.AddRange(cp);
                        return;
                    }
                    if (suffix == ".timeSamples") { if (prop.Value == null) prop.Value = val; return; }
                    prop.Value = Normalize(val);
                }

                static object? Normalize(object? v)
                {
                    if (v is List<string> l && l.Count == 1) return l[0];
                    return v;
                }

                // { 0: value, 24: value }  ->  the first sample's value
                object? FirstTimeSample()
                {
                    if (Peek != '{') return Value();
                    int start = p;
                    p++;
                    object? first = null; bool got = false;
                    while (Peek != '}')
                    {
                        if (p >= t.Length) break;
                        if (Peek == ',') { p++; continue; }
                        Word();             // the time
                        if (Peek == ':') p++;
                        var v = Value();
                        if (!got) { first = v; got = true; }
                    }
                    p++;
                    return first;
                }
            }

            // ════════════ USDC binary (crate) reader ════════════
            sealed class Crate
            {
                readonly byte[] d;
                readonly IOScene scene;
                string[] tokens = Array.Empty<string>();
                uint[] strings = Array.Empty<uint>();
                (uint token, ulong rep)[] fields = Array.Empty<(uint, ulong)>();
                int[] fieldSetsFlat = Array.Empty<int>();
                string[] paths = Array.Empty<string>();
                int verMinor;

                public Crate(byte[] data, IOScene s) { d = data; scene = s; }

                ulong U64(long o) => BitConverter.ToUInt64(d, (int)o);
                uint U32(long o) => BitConverter.ToUInt32(d, (int)o);
                int I32(long o) => BitConverter.ToInt32(d, (int)o);

                // LZ4 block
                static byte[] Lz4(byte[] src, int off, int len, int maxOut)
                {
                    var dst = new byte[maxOut]; int s = off, e = off + len, dp = 0;
                    while (s < e)
                    {
                        int token = src[s++]; int lit = token >> 4;
                        if (lit == 15) { int b; do { b = src[s++]; lit += b; } while (b == 255); }
                        if (dp + lit > maxOut) lit = maxOut - dp;
                        Buffer.BlockCopy(src, s, dst, dp, lit); s += lit; dp += lit;
                        if (s >= e) break;
                        int offset = src[s] | src[s + 1] << 8; s += 2;
                        int ml = token & 15;
                        if (ml == 15) { int b; do { b = src[s++]; ml += b; } while (b == 255); }
                        ml += 4;
                        if (offset == 0 || offset > dp) throw new InvalidDataException("bad LZ4 stream");
                        for (int i = 0; i < ml && dp < maxOut; i++) { dst[dp] = dst[dp - offset]; dp++; }
                    }
                    if (dp != maxOut) Array.Resize(ref dst, dp);
                    return dst;
                }

                // Pixar's TfFastCompression: a chunk count byte, then (when 0) one LZ4 block
                static byte[] Decompress(byte[] src, int off, int len, int maxOut)
                {
                    int chunks = src[off];
                    if (chunks == 0) return Lz4(src, off + 1, len - 1, maxOut);
                    var ms = new MemoryStream(); int pos = off + 1;
                    for (int c = 0; c < chunks; c++)
                    {
                        int csize = BitConverter.ToInt32(src, pos); pos += 4;
                        var part = Lz4(src, pos, csize, maxOut); pos += csize;
                        ms.Write(part, 0, part.Length);
                    }
                    return ms.ToArray();
                }

                // Usd_IntegerCompression (32 bit): common value, 2-bit codes, then variable width deltas
                static int[] DecodeInts(byte[] b, int n)
                {
                    var res = new int[n];
                    if (n == 0) return res;
                    int common = BitConverter.ToInt32(b, 0);
                    int codesAt = 4, dataAt = 4 + (n * 2 + 7) / 8;
                    int prev = 0;
                    for (int i = 0; i < n; i++)
                    {
                        int code = (b[codesAt + i / 4] >> (2 * (i % 4))) & 3;
                        int delta;
                        switch (code)
                        {
                            case 0: delta = common; break;
                            case 1: delta = (sbyte)b[dataAt]; dataAt += 1; break;
                            case 2: delta = BitConverter.ToInt16(b, dataAt); dataAt += 2; break;
                            default: delta = BitConverter.ToInt32(b, dataAt); dataAt += 4; break;
                        }
                        prev = unchecked(prev + delta);
                        res[i] = prev;
                    }
                    return res;
                }

                static int MaxIntBuf(int n) => 4 + (n * 2 + 7) / 8 + n * 4 + 16;

                // reads "compressedSize, bytes" at pos (advancing it) and returns n decoded ints
                int[] CompressedInts(ref long pos, int n)
                {
                    long csize = (long)U64(pos); pos += 8;
                    var raw = Decompress(d, (int)pos, (int)csize, MaxIntBuf(n));
                    pos += csize;
                    return DecodeInts(raw, n);
                }

                public UsdLayer Read()
                {
                    if (d.Length < 88) throw new InvalidDataException("USDC file too short");
                    verMinor = d[9];
                    if (d[8] != 0 || verMinor < 4) throw new NotSupportedException($"USDC version 0.{verMinor} is not supported (re-export the file)");
                    long toc = (long)U64(16);
                    long nsec = (long)U64(toc);
                    var secs = new Dictionary<string, (long start, long size)>();
                    for (int i = 0; i < nsec; i++)
                    {
                        long o = toc + 8 + i * 32;
                        string name = Encoding.ASCII.GetString(d, (int)o, 16).TrimEnd('\0');
                        secs[name] = ((long)U64(o + 16), (long)U64(o + 24));
                    }

                    // TOKENS
                    {
                        long o = secs["TOKENS"].start;
                        long n = (long)U64(o); long usize = (long)U64(o + 8), csize = (long)U64(o + 16);
                        var raw = Decompress(d, (int)(o + 24), (int)csize, (int)usize);
                        tokens = new string[n];
                        int pos = 0;
                        for (int i = 0; i < n; i++)
                        {
                            int e = pos; while (e < raw.Length && raw[e] != 0) e++;
                            tokens[i] = Encoding.UTF8.GetString(raw, pos, e - pos); pos = e + 1;
                        }
                    }
                    // STRINGS
                    {
                        long o = secs["STRINGS"].start; long n = (long)U64(o);
                        strings = new uint[n];
                        for (int i = 0; i < n; i++) strings[i] = U32(o + 8 + i * 4);
                    }
                    // FIELDS
                    {
                        long o = secs["FIELDS"].start; int n = (int)U64(o); long pos = o + 8;
                        var tk = CompressedInts(ref pos, n);
                        long csize = (long)U64(pos); pos += 8;
                        var reps = Decompress(d, (int)pos, (int)csize, n * 8);
                        fields = new (uint, ulong)[n];
                        for (int i = 0; i < n; i++) fields[i] = ((uint)tk[i], BitConverter.ToUInt64(reps, i * 8));
                    }
                    // FIELDSETS
                    {
                        long o = secs["FIELDSETS"].start; int n = (int)U64(o); long pos = o + 8;
                        fieldSetsFlat = CompressedInts(ref pos, n);
                    }
                    // PATHS
                    {
                        long o = secs["PATHS"].start; int total = (int)U64(o); int enc = (int)U64(o + 8); long pos = o + 16;
                        var pathIdx = CompressedInts(ref pos, enc);
                        var elemTok = CompressedInts(ref pos, enc);
                        var jumps = CompressedInts(ref pos, enc);
                        paths = new string[total];
                        Build(pathIdx, elemTok, jumps, 0, "");
                    }
                    // SPECS
                    int nspec; int[] sPath, sFieldSet, sType;
                    {
                        long o = secs["SPECS"].start; nspec = (int)U64(o); long pos = o + 8;
                        sPath = CompressedInts(ref pos, nspec); sFieldSet = CompressedInts(ref pos, nspec); sType = CompressedInts(ref pos, nspec);
                    }

                    var layer = new UsdLayer { Root = new UsdPrim { Path = "/" } };
                    var prims = new Dictionary<string, UsdPrim> { ["/"] = layer.Root };
                    // pass 1: prims
                    for (int i = 0; i < nspec; i++)
                    {
                        string path = paths[sPath[i]];
                        if (sType[i] == 7) { foreach (var (k, v) in FieldsOf(sFieldSet[i])) layer.Meta[k] = v; }
                        else if (sType[i] == 6 && !prims.ContainsKey(path))
                        {
                            int slash = path.LastIndexOf('/');
                            string parentPath = slash <= 0 ? "/" : path.Substring(0, slash);
                            if (!prims.TryGetValue(parentPath, out var parent)) continue;   // variant selection paths etc.
                            var prim = new UsdPrim { Path = path, Name = path.Substring(slash + 1), Parent = parent };
                            foreach (var (k, v) in FieldsOf(sFieldSet[i]))
                            {
                                if (k == "typeName" && v is string tn) prim.Type = tn;
                                else if (k == "active") prim.Meta["active"] = v;
                                else if (k == "references" && v is not null) scene.Warnings.Add($"{prim.Name}: references inside a binary USD file are not read (flatten it first)");
                            }
                            parent.Kids.Add(prim); prims[path] = prim;
                        }
                    }
                    // pass 2: properties
                    for (int i = 0; i < nspec; i++)
                    {
                        if (sType[i] != 1 && sType[i] != 8) continue;
                        string path = paths[sPath[i]];
                        int dot = path.IndexOf('.');
                        if (dot < 0 || !prims.TryGetValue(dot == 0 ? "/" : path.Substring(0, dot), out var owner)) continue;
                        string name = path.Substring(dot + 1);
                        var prop = new UsdProp();
                        foreach (var (k, v) in FieldsOf(sFieldSet[i]))
                        {
                            switch (k)
                            {
                                case "typeName": prop.Type = v as string ?? ""; break;
                                case "default": prop.Value = v; break;
                                case "interpolation": prop.Interp = v as string; break;
                                case "connectionPaths": if (v is List<string> cl) prop.Conns.AddRange(cl); break;
                                case "targetPaths": if (v is List<string> tl) prop.Targets.AddRange(tl); break;
                            }
                        }
                        if (sType[i] == 8 && prop.Type.Length == 0) prop.Type = "rel";
                        owner.Props[name] = prop;
                    }
                    return layer;
                }

                void Build(int[] pathIdx, int[] elemTok, int[] jumps, int cur, string parent)
                {
                    bool hasChild = true, hasSibling = true;
                    while (hasChild || hasSibling)
                    {
                        int thisIndex = cur++;
                        string me;
                        if (parent.Length == 0) { parent = "/"; me = "/"; }
                        else
                        {
                            int tk = elemTok[thisIndex]; bool isProp = tk < 0; tk = Math.Abs(tk);
                            string el = tokens[tk];
                            me = isProp ? parent + "." + el : parent == "/" ? "/" + el : parent + "/" + el;
                        }
                        paths[pathIdx[thisIndex]] = me;
                        hasChild = jumps[thisIndex] > 0 || jumps[thisIndex] == -1;
                        hasSibling = jumps[thisIndex] >= 0;
                        if (hasChild)
                        {
                            if (hasSibling) Build(pathIdx, elemTok, jumps, thisIndex + jumps[thisIndex], parent);
                            parent = me;
                        }
                    }
                }

                IEnumerable<(string, object?)> FieldsOf(int fieldSet)
                {
                    for (int i = fieldSet; i < fieldSetsFlat.Length && fieldSetsFlat[i] != -1; i++)
                    {
                        var (tk, rep) = fields[fieldSetsFlat[i]];
                        object? v = null;
                        try { v = Decode(rep); } catch { }
                        yield return (tokens[tk], v);
                    }
                }

                // ValueRep: bit 63 array, 62 inline, 61 compressed, bits 48..55 type, low 48 bits payload
                object? Decode(ulong rep)
                {
                    bool arr = (rep >> 63 & 1) != 0, inl = (rep >> 62 & 1) != 0, comp = (rep >> 61 & 1) != 0;
                    int type = (int)(rep >> 48 & 0xFF);
                    ulong pay = rep & 0xFFFFFFFFFFFFUL;
                    if (arr)
                    {
                        if (inl) return Array.Empty<double>();   // inline arrays are empty
                        return DecodeArray(type, (long)pay, comp);
                    }
                    if (inl)
                    {
                        switch (type)
                        {
                            case 1: case 2: case 3: return new[] { (double)(int)(uint)pay };
                            case 4: case 5: case 6: return new[] { (double)pay };
                            case 7: return new[] { (double)(float)BitConverter.UInt16BitsToHalf((ushort)pay) };
                            case 8: return new[] { (double)BitConverter.Int32BitsToSingle((int)(uint)pay) };
                            case 9: return new[] { (double)BitConverter.Int32BitsToSingle((int)(uint)pay) };
                            case 10: return tokens[strings[(int)pay]];
                            case 11: return tokens[(int)pay];
                            case 12: return new UsdAsset(tokens[(int)pay]);
                            case 19: case 20: case 21: case 22: return Enumerable.Range(0, 2).Select(i => (double)(sbyte)(pay >> (8 * i))).ToArray();
                            case 23: case 24: case 25: case 26: return Enumerable.Range(0, 3).Select(i => (double)(sbyte)(pay >> (8 * i))).ToArray();
                            case 27: case 28: case 29: case 30: return Enumerable.Range(0, 4).Select(i => (double)(sbyte)(pay >> (8 * i))).ToArray();
                            case 13: case 14: case 15:   // matrices: the diagonal, one byte each
                            {
                                int dim = type == 13 ? 2 : type == 14 ? 3 : 4;
                                var m = new double[dim * dim];
                                for (int i = 0; i < dim; i++) m[i * dim + i] = (sbyte)(pay >> (8 * i));
                                return m;
                            }
                            case 42: case 43: case 44: return new[] { (double)pay };
                            case 31: return null;
                            default: return null;
                        }
                    }
                    long o = (long)pay;
                    switch (type)
                    {
                        case 3: return new[] { (double)I32(o) };
                        case 4: return new[] { (double)U32(o) };
                        case 5: return new[] { (double)BitConverter.ToInt64(d, (int)o) };
                        case 6: return new[] { (double)U64(o) };
                        case 7: return new[] { (double)(float)BitConverter.ToHalf(d, (int)o) };
                        case 8: return new[] { (double)BitConverter.ToSingle(d, (int)o) };
                        case 9: return new[] { BitConverter.ToDouble(d, (int)o) };
                        case 10: return tokens[strings[(int)U32(o)]];
                        case 11: return tokens[(int)U32(o)];
                        case 12: return new UsdAsset(tokens[(int)U32(o)]);
                        case 13: return Doubles(o, 4); case 14: return Doubles(o, 9); case 15: return Doubles(o, 16);
                        case 16: return Doubles(o, 4);
                        case 17: return Floats32(o, 4);
                        case 19: return Doubles(o, 2); case 23: return Doubles(o, 3); case 27: return Doubles(o, 4);
                        case 20: return Floats32(o, 2); case 24: return Floats32(o, 3); case 28: return Floats32(o, 4);
                        case 22: return Ints32(o, 2); case 26: return Ints32(o, 3); case 30: return Ints32(o, 4);
                        case 32:   // TokenListOp
                            return ListOp(o, 4).Select(i => tokens[i]).ToList();
                        case 34:   // PathListOp
                            return ListOp(o, 4).Select(i => paths[i]).ToList();
                        case 41:   // TokenVector
                        {
                            long n = (long)U64(o);
                            var r = new string[n];
                            for (int i = 0; i < n; i++) r[i] = tokens[(int)U32(o + 8 + i * 4)];
                            return r;
                        }
                        case 40:   // PathVector
                        {
                            long n = (long)U64(o);
                            var r = new List<string>();
                            for (int i = 0; i < n; i++) r.Add(paths[(int)U32(o + 8 + i * 4)]);
                            return r;
                        }
                        case 50:   // StringVector
                        {
                            long n = (long)U64(o);
                            var r = new string[n];
                            for (int i = 0; i < n; i++) r[i] = tokens[strings[(int)U32(o + 8 + i * 4)]];
                            return r;
                        }
                        default: return null;   // dictionaries, time samples, other list ops
                    }
                }

                double[] Doubles(long o, int n) { var r = new double[n]; for (int i = 0; i < n; i++) r[i] = BitConverter.ToDouble(d, (int)o + i * 8); return r; }
                double[] Floats32(long o, int n) { var r = new double[n]; for (int i = 0; i < n; i++) r[i] = BitConverter.ToSingle(d, (int)o + i * 4); return r; }
                double[] Ints32(long o, int n) { var r = new double[n]; for (int i = 0; i < n; i++) r[i] = BitConverter.ToInt32(d, (int)o + i * 4); return r; }

                // a list op: flags, then (explicit, added, prepended, appended) item lists; deleted / ordered are skipped. items are uint32 indices
                List<int> ListOp(long o, int itemSize)
                {
                    int flags = d[o]; o++;
                    var res = new List<int>();
                    foreach (int bit in new[] { 1 << 1, 1 << 2, 1 << 3, 1 << 4, 1 << 5, 1 << 6 })
                    {
                        if ((flags & bit) == 0) continue;
                        long n = (long)U64(o); o += 8;
                        for (long i = 0; i < n; i++) { if (bit <= (1 << 4)) res.Add((int)U32(o)); o += itemSize; }
                    }
                    return res;
                }

                object? DecodeArray(int type, long o, bool compressed)
                {
                    long n = (long)U64(o); o += 8;
                    if (n == 0) return Array.Empty<double>();
                    switch (type)
                    {
                        case 3: case 4:   // int / uint
                        {
                            if (compressed && n >= 16)
                            {
                                long pos = o; var ints = CompressedInts(ref pos, (int)n);
                                return ints.Select(x => type == 4 ? (double)(uint)x : x).ToArray();
                            }
                            var r = new double[n];
                            for (long i = 0; i < n; i++) r[i] = type == 3 ? I32(o + i * 4) : U32(o + i * 4);
                            return r;
                        }
                        case 8: case 9: case 7:   // float / double / half
                        {
                            if (compressed && n >= 16)
                            {
                                char code = (char)d[o]; o++;
                                long pos = o;
                                if (code == 'i') return CompressedInts(ref pos, (int)n).Select(x => (double)x).ToArray();
                                if (code == 't')
                                {
                                    uint lutSize = U32(pos); pos += 4;
                                    var lut = new double[lutSize];
                                    for (int i = 0; i < lutSize; i++) { lut[i] = type == 9 ? BitConverter.ToDouble(d, (int)pos + i * 8) : BitConverter.ToSingle(d, (int)pos + i * 4); }
                                    pos += lutSize * (type == 9 ? 8 : 4);
                                    var idx = CompressedInts(ref pos, (int)n);
                                    return idx.Select(i => lut[(uint)i]).ToArray();
                                }
                                throw new InvalidDataException("unknown float array coding");
                            }
                            var r = new double[n];
                            for (long i = 0; i < n; i++) r[i] = type == 8 ? BitConverter.ToSingle(d, (int)(o + i * 4)) : type == 9 ? BitConverter.ToDouble(d, (int)(o + i * 8)) : (double)BitConverter.ToHalf(d, (int)(o + i * 2));
                            return r;
                        }
                        case 20: case 24: case 28:   // vec2f / vec3f / vec4f
                        {
                            int c = type == 20 ? 2 : type == 24 ? 3 : 4;
                            var r = new double[n * c];
                            for (long i = 0; i < n * c; i++) r[i] = BitConverter.ToSingle(d, (int)(o + i * 4));
                            return r;
                        }
                        case 19: case 23: case 27:   // vec2d / vec3d / vec4d
                        {
                            int c = type == 19 ? 2 : type == 23 ? 3 : 4;
                            var r = new double[n * c];
                            for (long i = 0; i < n * c; i++) r[i] = BitConverter.ToDouble(d, (int)(o + i * 8));
                            return r;
                        }
                        case 11:   // token[]
                        {
                            var r = new string[n];
                            for (long i = 0; i < n; i++) r[i] = tokens[(int)U32(o + i * 4)];
                            return r;
                        }
                        case 10:   // string[]
                        {
                            var r = new string[n];
                            for (long i = 0; i < n; i++) r[i] = tokens[strings[(int)U32(o + i * 4)]];
                            return r;
                        }
                        case 12:   // asset[]
                        {
                            var r = new UsdAsset[n];
                            for (long i = 0; i < n; i++) r[i] = new UsdAsset(tokens[(int)U32(o + i * 4)]);
                            return r;
                        }
                        default: return null;
                    }
                }
            }
        }
    }
}
