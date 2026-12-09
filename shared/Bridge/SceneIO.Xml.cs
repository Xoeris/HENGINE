using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Xml.Linq;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Collada (.dae) and X3D (.x3d) import. Both are node trees of meshes with transforms and materials, so both bake
    // every node's world matrix into the mesh (one object per mesh part / material) and hand the surface over as an
    // IOMaterial for AureonConvert, like every other importer.
    public static partial class SceneIO
    {
        // ── shared by the new importers ──

        // Y-up in metres is the editor's convention; this turns a Z-up file into it (x, y, z) -> (x, z, -y), row-vector convention
        static readonly Matrix4x4 ZUpMatrix = new(1, 0, 0, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, 0, 0, 1);

        // collects one object's world-space geometry (metres, Y up): faces index into P, UVs are per face corner
        sealed class MeshAcc
        {
            public readonly List<Vector3> P = new();
            public readonly List<int[]> F = new();
            readonly List<float[]> uvs = new();
            public bool AnyUv;
            public IOMaterial? Mat;

            public void Face(int[] idx, Vector2[]? uv, bool flip)
            {
                if (idx.Length < 3 || idx.Any(i => i < 0 || i >= P.Count)) return;
                if (flip) { idx = idx.Reverse().ToArray(); if (uv != null) uv = uv.Reverse().ToArray(); }
                F.Add(idx);
                if (uv != null) { AnyUv = true; uvs.Add(uv.SelectMany(u => new[] { u.X, u.Y }).ToArray()); }
                else uvs.Add(new float[idx.Length * 2]);
            }

            public IOObject? Build(string name, HashSet<string> used)
            {
                if (F.Count == 0) return null;
                var remap = new Dictionary<int, int>();
                var verts = new List<float>();
                var faces = new List<int[]>();
                var uv = new List<float>();
                for (int f = 0; f < F.Count; f++)
                {
                    var face = new int[F[f].Length];
                    for (int c = 0; c < face.Length; c++)
                    {
                        int src = F[f][c];
                        if (!remap.TryGetValue(src, out int id))
                        {
                            id = verts.Count / 3; remap[src] = id;
                            verts.Add(P[src].X * 2); verts.Add(P[src].Y * 2); verts.Add(P[src].Z * 2);
                        }
                        face[c] = id;
                    }
                    faces.Add(face);
                    uv.AddRange(uvs[f]);
                }
                var pd = PolyData.FromFaces(verts, faces);
                if (AnyUv) pd.UVs = uv.ToArray();
                var o = new IOObject { Name = Unique(name, used), Poly = pd };
                if (Mat != null) { o.Material = Mat.Clone(); SyncLegacy(o); }
                return o;
            }
        }

        static bool FlipsWinding(Matrix4x4 m) => m.GetDeterminant() < 0;

        static float[] Floats(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return Array.Empty<float>();
            var p = s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var r = new float[p.Length];
            for (int i = 0; i < p.Length; i++) float.TryParse(p[i], NumberStyles.Float, CI, out r[i]);
            return r;
        }

        static int[] Ints(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return Array.Empty<int>();
            var p = s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var r = new int[p.Length];
            for (int i = 0; i < p.Length; i++) int.TryParse(p[i], NumberStyles.Integer, CI, out r[i]);
            return r;
        }

        static string UnUri(string s)
        {
            s = s.Trim();
            if (s.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) s = s.Substring(8);
            else if (s.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) s = s.Substring(7);
            try { s = Uri.UnescapeDataString(s); } catch { }
            return s;
        }

        // a texture path as written in a file -> an existing file (beside the model, or just the file name beside it), else null
        static string? FindTexture(string dir, string? rel)
        {
            if (string.IsNullOrWhiteSpace(rel)) return null;
            rel = UnUri(rel).Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            string full = Path.IsPathRooted(rel) ? rel : Path.Combine(dir, rel);
            if (File.Exists(full)) return full;
            string flat = Path.Combine(dir, Path.GetFileName(rel));
            return File.Exists(flat) ? flat : null;
        }

        static IEnumerable<XElement> Kids(XElement? e, string name) => e == null ? Enumerable.Empty<XElement>() : e.Elements().Where(x => x.Name.LocalName == name);
        static XElement? Kid(XElement? e, string name) => Kids(e, name).FirstOrDefault();
        static IEnumerable<XElement> Deep(XElement? e, string name) => e == null ? Enumerable.Empty<XElement>() : e.Descendants().Where(x => x.Name.LocalName == name);

        // ════════════════════════════════════════ Collada ════════════════════════════════════════
        static class Dae
        {
            sealed class Prim { public string Symbol = ""; public float[] Pos = Array.Empty<float>(); public float[] Uv = Array.Empty<float>(); public int[] Counts = Array.Empty<int>(), PI = Array.Empty<int>(), TI = Array.Empty<int>(); }
            sealed class Geo { public string Name = ""; public List<Prim> Prims = new(); }

            public static IOScene Read(string path)
            {
                var doc = XDocument.Load(path);
                var root = doc.Root ?? throw new InvalidDataException("empty Collada file");
                string dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
                var scene = new IOScene();
                var used = new HashSet<string>();

                // units and axis
                float unit = 1f; bool zUp = false;
                var asset = Kid(root, "asset");
                if (Kid(asset, "unit")?.Attribute("meter") is { } mu && float.TryParse(mu.Value, NumberStyles.Float, CI, out float u) && u > 0) unit = u;
                if (Kid(asset, "up_axis")?.Value.Trim().StartsWith("Z", StringComparison.OrdinalIgnoreCase) == true) zUp = true;
                var rootM = Matrix4x4.CreateScale(unit) * (zUp ? ZUpMatrix : Matrix4x4.Identity);

                string Id(XElement e) => e.Attribute("id")?.Value ?? "";
                string Url(XAttribute? a) => a == null ? "" : a.Value.TrimStart('#');
                var byId = new Dictionary<string, XElement>();
                foreach (var e in root.Descendants()) if (e.Attribute("id") is { } ia && !byId.ContainsKey(ia.Value)) byId[ia.Value] = e;

                // images, effects, materials
                var images = new Dictionary<string, string>();
                foreach (var im in Deep(root, "image"))
                {
                    string? file = Kid(im, "init_from") is { } inf ? (Kid(inf, "ref")?.Value ?? inf.Value) : null;
                    if (file != null) images[Id(im)] = file.Trim();
                }
                var effectCache = new Dictionary<string, IOMaterial>();
                IOMaterial Effect(string effectId, string name)
                {
                    if (effectCache.TryGetValue(effectId, out var have)) return have;
                    var m = new IOMaterial { Name = name };
                    effectCache[effectId] = m;
                    if (!byId.TryGetValue(effectId, out var eff)) return m;
                    var prof = Kid(eff, "profile_COMMON");
                    if (prof == null) { m.Notes.Add("only the COMMON profile of the Collada effect is read"); return m; }
                    // sampler -> surface -> image
                    var samplers = new Dictionary<string, string>();   // sampler sid -> surface sid
                    var surfaces = new Dictionary<string, string>();   // surface sid -> image id
                    foreach (var np in Deep(prof, "newparam"))
                    {
                        string sid = np.Attribute("sid")?.Value ?? "";
                        if (Kid(np, "sampler2D") is { } s2) samplers[sid] = Kid(s2, "source")?.Value.Trim() ?? "";
                        if (Kid(np, "surface") is { } sf) surfaces[sid] = Kid(sf, "init_from")?.Value.Trim() ?? "";
                    }
                    string? TexOf(XElement? slot)
                    {
                        var t = Kid(slot, "texture");
                        if (t == null) return null;
                        string tx = t.Attribute("texture")?.Value ?? "";
                        string img = tx;
                        if (samplers.TryGetValue(tx, out var surf)) img = surfaces.TryGetValue(surf, out var si) ? si : surf;
                        if (!images.TryGetValue(img, out var file)) return null;
                        return FindTexture(dir, file);
                    }
                    float[]? Col(XElement? slot) => Kid(slot, "color") is { } c ? Floats(c.Value) : null;
                    float Flt(XElement? slot) => Kid(slot, "float") is { } f && float.TryParse(f.Value.Trim(), NumberStyles.Float, CI, out float x) ? x : float.NaN;

                    var tech = Kid(Kid(prof, "technique"), "phong") ?? Kid(Kid(prof, "technique"), "blinn") ?? Kid(Kid(prof, "technique"), "lambert") ?? Kid(Kid(prof, "technique"), "constant");
                    if (tech == null) return m;
                    var diffuse = Kid(tech, "diffuse");
                    if (Col(diffuse) is { Length: >= 3 } dc) m.Base = new[] { dc[0], dc[1], dc[2] };
                    m.BaseTex = TexOf(diffuse);
                    if (m.BaseTex != null && Col(diffuse) == null) m.Base = new[] { 1f, 1f, 1f };
                    var emission = Kid(tech, "emission");
                    if (Col(emission) is { Length: >= 3 } ec) m.Emissive = new[] { ec[0], ec[1], ec[2] };
                    m.EmissiveTex = TexOf(emission);
                    if (m.EmissiveTex != null && m.Emissive.All(x => x <= 0.001f)) m.Emissive = new[] { 1f, 1f, 1f };
                    float sh = Flt(Kid(tech, "shininess"));
                    if (!float.IsNaN(sh)) m.Roughness = sh > 1f ? Math.Clamp(1f - MathF.Sqrt(Math.Min(sh, 1000f) / 1000f), 0.04f, 1f) : Math.Clamp(1f - sh, 0.04f, 1f);
                    if (Col(Kid(tech, "specular")) is { Length: >= 3 } sc) m.SpecularLevel = Math.Clamp((sc[0] + sc[1] + sc[2]) / 3f / 0.5f, 0f, 2f);
                    float refl = Flt(Kid(tech, "reflectivity"));
                    if (!float.IsNaN(refl) && refl > 0.5f) m.Metallic = Math.Clamp(refl - 0.5f, 0f, 1f);
                    float ior = Flt(Kid(tech, "index_of_refraction"));
                    if (!float.IsNaN(ior) && ior > 1f) m.Ior = ior;
                    // transparency
                    var tr = Kid(tech, "transparent");
                    float amount = Flt(Kid(tech, "transparency"));
                    if (tr != null)
                    {
                        var c = Col(tr);
                        bool rgbZero = string.Equals(tr.Attribute("opaque")?.Value, "RGB_ZERO", StringComparison.OrdinalIgnoreCase);
                        if (c != null && c.Length >= 4)
                        {
                            float k = float.IsNaN(amount) ? 1f : amount;
                            m.Alpha = Math.Clamp(rgbZero ? 1f - (c[0] + c[1] + c[2]) / 3f * k : c[3] * k, 0f, 1f);
                        }
                    }
                    else if (!float.IsNaN(amount) && amount < 1f && amount >= 0f) m.Alpha = amount;
                    if (m.Alpha < 0.999f) m.AlphaMode = "BLEND";
                    // bump / normal maps live in the technique extras
                    foreach (var bump in Deep(eff, "bump"))
                        if (TexOf(bump) is { } bt) { m.BumpTex = bt; break; }
                    return m;
                }
                var materialOf = new Dictionary<string, IOMaterial>();   // material id -> IOMaterial
                foreach (var mat in Deep(root, "material"))
                {
                    var ie = Kid(mat, "instance_effect");
                    string name = mat.Attribute("name")?.Value ?? Id(mat);
                    if (ie != null) materialOf[Id(mat)] = Effect(Url(ie.Attribute("url")), name);
                }

                // geometries
                var geos = new Dictionary<string, Geo>();
                Geo? GeoOf(string id)
                {
                    if (geos.TryGetValue(id, out var g)) return g;
                    if (!byId.TryGetValue(id, out var ge)) return null;
                    if (ge.Name.LocalName == "controller")   // skin / morph: the bind-pose mesh
                    {
                        var skin = Kid(ge, "skin") ?? Kid(ge, "morph");
                        string src = Url(skin?.Attribute("source"));
                        return geos[id] = GeoOf(src) ?? new Geo();
                    }
                    var geo = new Geo { Name = ge.Attribute("name")?.Value ?? id };
                    geos[id] = geo;
                    var mesh = Kid(ge, "mesh");
                    if (mesh == null) { scene.Warnings.Add($"geometry {geo.Name}: only polygon meshes are read (no splines / convex hulls)"); return geo; }
                    var sources = new Dictionary<string, (float[] data, int stride)>();
                    foreach (var s in Kids(mesh, "source"))
                    {
                        var fa = Kid(s, "float_array");
                        if (fa == null) continue;
                        int stride = 0;
                        if (Kid(Kid(s, "technique_common"), "accessor")?.Attribute("stride") is { } sa) int.TryParse(sa.Value, out stride);
                        if (stride <= 0) stride = 3;
                        sources[Id(s)] = (Floats(fa.Value), stride);
                    }
                    string vertSrc = "";
                    var vert = Kid(mesh, "vertices");
                    var posInput = Kids(vert, "input").FirstOrDefault(i => i.Attribute("semantic")?.Value == "POSITION");
                    vertSrc = Url(posInput?.Attribute("source"));
                    string vertsId = Id(vert!);
                    foreach (var prim in mesh.Elements().Where(e => e.Name.LocalName is "triangles" or "polylist" or "polygons" or "trifans" or "tristrips"))
                    {
                        string kind = prim.Name.LocalName;
                        if (kind is "trifans" or "tristrips") { scene.Warnings.Add($"geometry {geo.Name}: {kind} are not read"); continue; }
                        var inputs = Kids(prim, "input").ToList();
                        int stride = inputs.Count == 0 ? 1 : inputs.Max(i => int.TryParse(i.Attribute("offset")?.Value, out int o) ? o : 0) + 1;
                        int Off(XElement i) => int.TryParse(i.Attribute("offset")?.Value, out int o) ? o : 0;
                        var vi = inputs.FirstOrDefault(i => i.Attribute("semantic")?.Value == "VERTEX");
                        var ti = inputs.Where(i => i.Attribute("semantic")?.Value == "TEXCOORD").OrderBy(i => int.TryParse(i.Attribute("set")?.Value, out int s) ? s : 0).FirstOrDefault();
                        if (vi == null || !sources.TryGetValue(vertSrc, out var pos)) continue;
                        // all <p> blocks (polygons has one per face), concatenated
                        var pblocks = Kids(prim, "p").Select(p => Ints(p.Value)).ToList();
                        var counts = new List<int>(); var flat = new List<int>();
                        if (kind == "triangles") { var p = pblocks.FirstOrDefault() ?? Array.Empty<int>(); int n = p.Length / (stride * 3); for (int i = 0; i < n; i++) counts.Add(3); flat.AddRange(p); }
                        else if (kind == "polylist") { counts.AddRange(Ints(Kid(prim, "vcount")?.Value)); flat.AddRange(pblocks.FirstOrDefault() ?? Array.Empty<int>()); }
                        else foreach (var p in pblocks) { counts.Add(p.Length / stride); flat.AddRange(p); }
                        var pr = new Prim { Symbol = prim.Attribute("material")?.Value ?? "", Pos = pos.data, Counts = counts.ToArray() };
                        int corners = counts.Sum();
                        pr.PI = new int[corners]; pr.TI = new int[corners];
                        int vo = Off(vi), to = ti != null ? Off(ti) : -1;
                        for (int c = 0; c < corners && (c + 1) * stride <= flat.Count; c++)
                        {
                            pr.PI[c] = flat[c * stride + vo];
                            pr.TI[c] = to >= 0 ? flat[c * stride + to] : -1;
                        }
                        if (ti != null && sources.TryGetValue(Url(ti.Attribute("source")), out var uv))
                        {
                            // pad to two floats per texel whatever the stride
                            int n = uv.data.Length / uv.stride; var f2 = new float[n * 2];
                            for (int i = 0; i < n; i++) { f2[i * 2] = uv.data[i * uv.stride]; f2[i * 2 + 1] = uv.stride > 1 ? uv.data[i * uv.stride + 1] : 0; }
                            pr.Uv = f2;
                        }
                        geo.Prims.Add(pr);
                    }
                    return geo;
                }

                // visual scene
                void Emit(Geo geo, Matrix4x4 world, Dictionary<string, string> bind, string nodeName)
                {
                    bool flip = FlipsWinding(world);
                    foreach (var pr in geo.Prims)
                    {
                        var acc = new MeshAcc();
                        for (int i = 0; i + 2 < pr.Pos.Length; i += 3) acc.P.Add(Vector3.Transform(new Vector3(pr.Pos[i], pr.Pos[i + 1], pr.Pos[i + 2]), world));
                        int c = 0;
                        foreach (int n in pr.Counts)
                        {
                            var idx = new int[n]; Vector2[]? uv = pr.Uv.Length > 0 ? new Vector2[n] : null;
                            for (int k = 0; k < n; k++)
                            {
                                idx[k] = pr.PI[c + k];
                                if (uv != null) { int t = pr.TI[c + k]; uv[k] = t >= 0 && t * 2 + 1 < pr.Uv.Length ? new Vector2(pr.Uv[t * 2], pr.Uv[t * 2 + 1]) : Vector2.Zero; }
                            }
                            acc.Face(idx, uv, flip);
                            c += n;
                        }
                        if (bind.TryGetValue(pr.Symbol, out var mid) && materialOf.TryGetValue(mid, out var mat)) acc.Mat = mat;
                        string nm = geo.Prims.Count > 1 && acc.Mat != null && acc.Mat.Name.Length > 0 ? nodeName + "_" + acc.Mat.Name : nodeName;
                        var o = acc.Build(nm, used);
                        if (o != null) scene.Objects.Add(o);
                    }
                }

                void Node(XElement node, Matrix4x4 parent, int depth)
                {
                    if (depth > 64) return;
                    var local = Matrix4x4.Identity;
                    foreach (var t in node.Elements())
                    {
                        var v = Floats(t.Value);
                        Matrix4x4 n;
                        switch (t.Name.LocalName)
                        {
                            case "matrix" when v.Length >= 16:
                                n = new Matrix4x4(v[0], v[4], v[8], v[12], v[1], v[5], v[9], v[13], v[2], v[6], v[10], v[14], v[3], v[7], v[11], v[15]); break;   // column-vector listing -> row-vector
                            case "translate" when v.Length >= 3: n = Matrix4x4.CreateTranslation(v[0], v[1], v[2]); break;
                            case "scale" when v.Length >= 3: n = Matrix4x4.CreateScale(v[0], v[1], v[2]); break;
                            case "rotate" when v.Length >= 4:
                            {
                                var ax = new Vector3(v[0], v[1], v[2]);
                                n = ax.LengthSquared() > 0 ? Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(ax), v[3] * MathF.PI / 180f) : Matrix4x4.Identity; break;
                            }
                            default: continue;
                        }
                        local = n * local;   // column-vector C1*C2*... is N_k*...*N_1 here
                    }
                    var world = local * parent;
                    string nodeName = node.Attribute("name")?.Value ?? Id(node);
                    foreach (var ig in Kids(node, "instance_geometry").Concat(Kids(node, "instance_controller")))
                    {
                        var geo = GeoOf(Url(ig.Attribute("url")));
                        if (geo == null) continue;
                        var bind = new Dictionary<string, string>();
                        foreach (var im in Deep(Kid(ig, "bind_material"), "instance_material"))
                            bind[im.Attribute("symbol")?.Value ?? ""] = Url(im.Attribute("target"));
                        Emit(geo, world, bind, nodeName.Length > 0 ? nodeName : geo.Name);
                    }
                    foreach (var inode in Kids(node, "instance_node"))
                        if (byId.TryGetValue(Url(inode.Attribute("url")), out var target)) Node(target, world, depth + 1);
                    foreach (var child in Kids(node, "node")) Node(child, world, depth + 1);
                }

                var vs = Kid(Kid(root, "scene"), "instance_visual_scene") is { } ivs && byId.TryGetValue(Url(ivs.Attribute("url")), out var vsEl) ? vsEl : Deep(root, "visual_scene").FirstOrDefault();
                if (vs != null) foreach (var n in Kids(vs, "node")) Node(n, rootM, 0);
                else
                {
                    // no scene: every geometry at the origin
                    foreach (var ge in Deep(root, "geometry")) if (GeoOf(Id(ge)) is { } g) Emit(g, rootM, new Dictionary<string, string>(), g.Name);
                }
                if (scene.Objects.Count == 0) scene.Warnings.Add("the Collada file has no polygon meshes");
                return scene;
            }
        }

        // ════════════════════════════════════════ X3D ════════════════════════════════════════
        static class X3d
        {
            sealed class Appearance { public IOMaterial Mat = new(); }

            public static IOScene Read(string path)
            {
                var doc = XDocument.Load(path);
                var root = doc.Root ?? throw new InvalidDataException("empty X3D file");
                string dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
                var scene = new IOScene();
                var used = new HashSet<string>();
                var defs = new Dictionary<string, XElement>();
                foreach (var e in root.Descendants()) if (e.Attribute("DEF") is { } d && !defs.ContainsKey(d.Value)) defs[d.Value] = e;
                XElement Resolve(XElement e) => e.Attribute("USE") is { } u && defs.TryGetValue(u.Value, out var t) ? t : e;

                Matrix4x4 TransformOf(XElement t)
                {
                    Vector3 V3(string attr, Vector3 def) { var f = Floats(t.Attribute(attr)?.Value); return f.Length >= 3 ? new Vector3(f[0], f[1], f[2]) : def; }
                    var tr = V3("translation", Vector3.Zero); var sc = V3("scale", Vector3.One); var ctr = V3("center", Vector3.Zero);
                    Matrix4x4 Rot(string attr)
                    {
                        var f = Floats(t.Attribute(attr)?.Value);
                        if (f.Length < 4) return Matrix4x4.Identity;
                        var ax = new Vector3(f[0], f[1], f[2]);
                        return ax.LengthSquared() > 0 ? Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(ax), f[3]) : Matrix4x4.Identity;   // X3D rotation angles are radians
                    }
                    var so = Rot("scaleOrientation");
                    // P' = T * C * R * SR * S * -SR * -C * P (column vectors) -> row-vector product in reverse
                    Matrix4x4.Invert(so, out var soInv);
                    return Matrix4x4.CreateTranslation(-ctr) * soInv * Matrix4x4.CreateScale(sc) * so * Rot("rotation") * Matrix4x4.CreateTranslation(ctr) * Matrix4x4.CreateTranslation(tr);
                }

                IOMaterial MaterialOf(XElement? app)
                {
                    var m = new IOMaterial();
                    if (app == null) return m;
                    app = Resolve(app);
                    var mat = Kid(app, "Material"); if (mat != null) mat = Resolve(mat);
                    if (mat != null)
                    {
                        var d = Floats(mat.Attribute("diffuseColor")?.Value); m.Base = d.Length >= 3 ? new[] { d[0], d[1], d[2] } : new[] { 0.8f, 0.8f, 0.8f };
                        var e = Floats(mat.Attribute("emissiveColor")?.Value); if (e.Length >= 3) m.Emissive = new[] { e[0], e[1], e[2] };
                        if (float.TryParse(mat.Attribute("transparency")?.Value, NumberStyles.Float, CI, out float tr) && tr > 0.001f) { m.Alpha = 1f - tr; m.AlphaMode = "BLEND"; }
                        if (float.TryParse(mat.Attribute("shininess")?.Value, NumberStyles.Float, CI, out float sh)) m.Roughness = Math.Clamp(1f - MathF.Sqrt(Math.Clamp(sh, 0f, 1f)), 0.04f, 1f);
                        var s = Floats(mat.Attribute("specularColor")?.Value); if (s.Length >= 3) m.SpecularLevel = Math.Clamp((s[0] + s[1] + s[2]) / 3f / 0.5f, 0f, 2f);
                    }
                    var it = Kid(app, "ImageTexture"); if (it != null) it = Resolve(it);
                    if (it?.Attribute("url")?.Value is { } url)
                    {
                        // MFString: "a.png" "b.png"
                        foreach (var cand in url.Split('"', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0))
                            if (FindTexture(dir, cand) is { } tex) { m.BaseTex = tex; if (mat == null || Floats(mat.Attribute("diffuseColor")?.Value).Length < 3) m.Base = new[] { 1f, 1f, 1f }; break; }
                    }
                    return m;
                }

                void Shape(XElement shape, Matrix4x4 world)
                {
                    var geomEl = shape.Elements().FirstOrDefault(e => e.Name.LocalName.EndsWith("Set") || e.Name.LocalName is "Box" or "Sphere" or "Cylinder" or "Cone" || e.Name.LocalName == "IndexedFaceSet" || e.Name.LocalName == "ElevationGrid" || (e.Attribute("USE") != null && e.Name.LocalName != "Appearance"));
                    if (geomEl == null) return;
                    geomEl = Resolve(geomEl);
                    var acc = new MeshAcc { Mat = MaterialOf(Kid(shape, "Appearance")) };
                    bool flip = FlipsWinding(world);
                    float[] Points(string child) => Kid(geomEl, child) is { } c ? Floats(Resolve(c).Attribute("point")?.Value) : Array.Empty<float>();
                    void AddPositions(float[] p) { for (int i = 0; i + 2 < p.Length; i += 3) acc.P.Add(Vector3.Transform(new Vector3(p[i], p[i + 1], p[i + 2]), world)); }
                    string kind = geomEl.Name.LocalName;
                    switch (kind)
                    {
                        case "IndexedFaceSet":
                        {
                            AddPositions(Points("Coordinate"));
                            var uvp = Points("TextureCoordinate");
                            var ci = Ints(geomEl.Attribute("coordIndex")?.Value);
                            var ti = Ints(geomEl.Attribute("texCoordIndex")?.Value);
                            bool hasT = uvp.Length > 0;
                            var cur = new List<int>(); var curT = new List<int>();
                            int tpos = 0; bool tIdx = ti.Length > 0;
                            for (int k = 0; k <= ci.Length; k++)
                            {
                                int v = k < ci.Length ? ci[k] : -1;
                                if (v >= 0)
                                {
                                    cur.Add(v);
                                    curT.Add(tIdx ? (tpos < ti.Length ? ti[tpos] : -1) : v);
                                    tpos++;
                                }
                                else if (cur.Count > 0)
                                {
                                    Vector2[]? uv = null;
                                    if (hasT) { uv = new Vector2[cur.Count]; for (int c = 0; c < cur.Count; c++) { int t = curT[c]; uv[c] = t >= 0 && t * 2 + 1 < uvp.Length ? new Vector2(uvp[t * 2], uvp[t * 2 + 1]) : Vector2.Zero; } }
                                    acc.Face(cur.ToArray(), uv, flip);
                                    cur.Clear(); curT.Clear();
                                    tpos++;   // the -1 separator in texCoordIndex
                                }
                            }
                            break;
                        }
                        case "IndexedTriangleSet" or "IndexedTriangleStripSet" or "IndexedTriangleFanSet":
                        {
                            AddPositions(Points("Coordinate"));
                            var idx = Ints(geomEl.Attribute("index")?.Value);
                            var uvp = Points("TextureCoordinate");
                            Vector2[]? UvOf(int[] f) => uvp.Length == 0 ? null : f.Select(t => t * 2 + 1 < uvp.Length ? new Vector2(uvp[t * 2], uvp[t * 2 + 1]) : Vector2.Zero).ToArray();
                            if (kind == "IndexedTriangleSet") for (int i = 0; i + 2 < idx.Length; i += 3) { var f = new[] { idx[i], idx[i + 1], idx[i + 2] }; acc.Face(f, UvOf(f), flip); }
                            else
                            {
                                var strip = new List<int>();
                                void FlushStrip()
                                {
                                    for (int i = 0; i + 2 < strip.Count; i++)
                                    {
                                        int[] f = kind == "IndexedTriangleStripSet" ? (i % 2 == 0 ? new[] { strip[i], strip[i + 1], strip[i + 2] } : new[] { strip[i + 1], strip[i], strip[i + 2] }) : new[] { strip[0], strip[i + 1], strip[i + 2] };
                                        acc.Face(f, UvOf(f), flip);
                                    }
                                    strip.Clear();
                                }
                                foreach (int v in idx) { if (v < 0) FlushStrip(); else strip.Add(v); }
                                FlushStrip();
                            }
                            break;
                        }
                        case "TriangleSet":
                        {
                            AddPositions(Points("Coordinate"));
                            var uvp = Points("TextureCoordinate");
                            for (int i = 0; i + 2 < acc.P.Count; i += 3)
                            {
                                Vector2[]? uv = uvp.Length >= (i + 3) * 2 ? new[] { new Vector2(uvp[i * 2], uvp[i * 2 + 1]), new Vector2(uvp[i * 2 + 2], uvp[i * 2 + 3]), new Vector2(uvp[i * 2 + 4], uvp[i * 2 + 5]) } : null;
                                acc.Face(new[] { i, i + 1, i + 2 }, uv, flip);
                            }
                            break;
                        }
                        case "Box":
                        {
                            var sz = Floats(geomEl.Attribute("size")?.Value); float x = sz.Length >= 3 ? sz[0] / 2 : 1, y = sz.Length >= 3 ? sz[1] / 2 : 1, z = sz.Length >= 3 ? sz[2] / 2 : 1;
                            foreach (var p in new[] { new Vector3(-x, -y, -z), new Vector3(x, -y, -z), new Vector3(x, y, -z), new Vector3(-x, y, -z), new Vector3(-x, -y, z), new Vector3(x, -y, z), new Vector3(x, y, z), new Vector3(-x, y, z) }) acc.P.Add(Vector3.Transform(p, world));
                            foreach (var f in new[] { new[] { 0, 3, 2, 1 }, new[] { 4, 5, 6, 7 }, new[] { 0, 1, 5, 4 }, new[] { 2, 3, 7, 6 }, new[] { 1, 2, 6, 5 }, new[] { 0, 4, 7, 3 } })
                                acc.Face(f, new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) }, flip);
                            break;
                        }
                        case "Sphere" or "Cylinder" or "Cone":
                        {
                            float r = float.TryParse(geomEl.Attribute("radius")?.Value, NumberStyles.Float, CI, out float rr) ? rr : 1f;
                            float h = float.TryParse(geomEl.Attribute("height")?.Value, NumberStyles.Float, CI, out float hh) ? hh : 2f;
                            const int seg = 32, ring = 16;
                            if (kind == "Sphere")
                            {
                                for (int j = 0; j <= ring; j++) for (int i = 0; i < seg; i++)
                                {
                                    float a = j * MathF.PI / ring, b = i * 2 * MathF.PI / seg;
                                    acc.P.Add(Vector3.Transform(new Vector3(r * MathF.Sin(a) * MathF.Cos(b), r * MathF.Cos(a), r * MathF.Sin(a) * MathF.Sin(b)), world));
                                }
                                for (int j = 0; j < ring; j++) for (int i = 0; i < seg; i++)
                                {
                                    int a = j * seg + i, b = j * seg + (i + 1) % seg, c = (j + 1) * seg + (i + 1) % seg, d = (j + 1) * seg + i;
                                    acc.Face(new[] { a, d, c, b }, null, flip);
                                }
                            }
                            else
                            {
                                float rt = kind == "Cone" ? 0f : r;
                                for (int i = 0; i < seg; i++) { float b = i * 2 * MathF.PI / seg; acc.P.Add(Vector3.Transform(new Vector3(rt * MathF.Cos(b), h / 2, rt * MathF.Sin(b)), world)); }
                                for (int i = 0; i < seg; i++) { float b = i * 2 * MathF.PI / seg; acc.P.Add(Vector3.Transform(new Vector3(r * MathF.Cos(b), -h / 2, r * MathF.Sin(b)), world)); }
                                for (int i = 0; i < seg; i++) acc.Face(new[] { i, seg + i, seg + (i + 1) % seg, (i + 1) % seg }, null, flip);
                                acc.Face(Enumerable.Range(0, seg).Reverse().ToArray(), null, flip);
                                acc.Face(Enumerable.Range(seg, seg).ToArray(), null, flip);
                            }
                            break;
                        }
                        default:
                            scene.Warnings.Add($"X3D node {kind} is not read");
                            return;
                    }
                    string nm = shape.Attribute("DEF")?.Value ?? geomEl.Attribute("DEF")?.Value ?? kind;
                    var o = acc.Build(nm, used);
                    if (o != null) scene.Objects.Add(o);
                }

                void Walk(XElement e, Matrix4x4 parent, int depth)
                {
                    if (depth > 64) return;
                    e = Resolve(e);
                    string n = e.Name.LocalName;
                    if (n == "Shape") { Shape(e, parent); return; }
                    var world = parent;
                    if (n == "Transform" || n == "MatrixTransform")
                    {
                        if (n == "Transform") world = TransformOf(e) * parent;
                        else { var f = Floats(e.Attribute("matrix")?.Value); if (f.Length >= 16) world = new Matrix4x4(f[0], f[4], f[8], f[12], f[1], f[5], f[9], f[13], f[2], f[6], f[10], f[14], f[3], f[7], f[11], f[15]) * parent; }
                    }
                    else if (n is "Appearance" or "Material" or "ImageTexture" or "Coordinate" or "TextureCoordinate" or "Normal" or "head" or "meta") return;
                    foreach (var c in e.Elements()) Walk(c, world, depth + 1);
                }

                var sceneEl = Kid(root, "Scene") ?? root;
                foreach (var c in sceneEl.Elements()) Walk(c, Matrix4x4.Identity, 0);
                if (scene.Objects.Count == 0) scene.Warnings.Add("the X3D file has no readable shapes");
                return scene;
            }
        }
    }
}
