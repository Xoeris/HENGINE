using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // One editable mesh object in the 3D editor's scene. The editor keeps the SELECTED object's state in its
    // inspector controls and fields (the working copy) and writes it back here when the selection moves on;
    // every other object's state lives only here.
    //
    // Geometry: the object's BASE mesh is BasePoly (after Edit Mode) or its primitive; the geometry settings
    // (subdivide / smooth / boolean / remesh) are applied on top of it like a modifier stack, giving Mesh.
    // IsSculpted means Mesh was sculpted directly and overrides the stack.
    public sealed class SceneObject
    {
        public string Id = "";            // engine entity id (stable; scripts and transforms are keyed by it)
        public string Name = "";          // shown in the hierarchy
        public string Primitive = "cube"; // base shape when there's no BasePoly (see Primitives)
        public float[] Color = { 0.8f, 0.8f, 0.8f };
        public EditorProject.GeometrySettings Geometry = new();
        public PolyData? BasePoly;        // edited polygon mesh (Edit Mode), null = the primitive
        public RigData? Rig;              // armature + vertex weights (Bridge/Rigging.cs), null = none
        public PhysicsSettings Physics = new();   // Bridge/Physics.cs
        public ParticleSystemSettings Particles = new();   // Bridge/Particles.cs
        public List<ShapeKeyData> ShapeKeys = new();       // Bridge/ShapeKeys.cs
        public bool ShapeEditing;                          // a key is being edited in Edit Mode: show the raw cage
        public EditableMesh Mesh = Primitives.Make("cube");  // evaluated mesh (triangles)
        public bool IsSculpted;
        public ShaderGraph MaterialGraph = ShaderGraph.CreateDefault();
        public string MaterialGlsl = "";  // "" = plain colour
        public string? ParentId;          // parent entity id in the scene hierarchy (null = root)

        public const string DefaultCubeId = "CubeNode";
        public static readonly float[] DefaultCubeColor = { 0.42f, 0.28f, 0.13f };  // the viewport's built-in cube

        public static SceneObject CreateDefaultCube() => new()
        {
            Id = DefaultCubeId, Name = "Cube", Primitive = "cube", Color = (float[])DefaultCubeColor.Clone(),
        };

        // The polygon mesh the stack starts from.
        public PolyData BaseCage => BasePoly ?? Primitives.MakePoly(Primitive);
        public EditableMesh BaseMesh => BasePoly?.ToMesh() ?? Primitives.Make(Primitive);
        // the cage with its shape keys mixed in (what the modifier stack and the viewport start from)
        public PolyData ShapedCage => ShapeEditing || ShapeKeys.Count == 0 ? BaseCage : ShapeKeyMath.Apply(BaseCage, ShapeKeys);

        // true when the geometry settings change nothing, so Mesh is just the base cage
        public static bool IsIdentity(EditorProject.GeometrySettings g) =>
            g.Subdivision == 0 && g.SmoothPasses == 0 && g.BooleanOp == nameof(BooleanOp.None) && !g.Remesh
            && ModifierStack.IsEmpty(g.Modifiers);

        // Deep copy under a new id/name (Duplicate).
        public SceneObject Clone(string id, string name) => new()
        {
            Id = id, Name = name, Primitive = Primitive, Color = (float[])Color.Clone(), ParentId = ParentId,
            Geometry = new EditorProject.GeometrySettings
            {
                Subdivision = Geometry.Subdivision, SmoothPasses = Geometry.SmoothPasses, BooleanOp = Geometry.BooleanOp,
                CutterRadius = Geometry.CutterRadius, CutterCenter = (float[])Geometry.CutterCenter.Clone(),
                Remesh = Geometry.Remesh, RemeshEdge = Geometry.RemeshEdge,
                Modifiers = Geometry.Modifiers.Select(m => m.Clone()).ToList(),
            },
            BasePoly = BasePoly?.Clone(),
            Rig = Rig?.Clone(),
            Physics = Physics.Clone(),
            Particles = Particles.Clone(),
            ShapeKeys = ShapeKeys.Select(k => k.Clone()).ToList(),
            Mesh = new EditableMesh((float[])Mesh.Verts.Clone(), (int[])Mesh.Faces.Clone()),
            IsSculpted = IsSculpted,
            MaterialGraph = ShaderGraph.FromJson(MaterialGraph.ToJson()),
            MaterialGlsl = MaterialGlsl,
        };

        // "Sphere", then "Sphere.001", "Sphere.002"... (Blender-style), unique among `taken`.
        public static string UniqueName(string baseName, IEnumerable<string> taken)
        {
            var set = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);
            int dot = baseName.LastIndexOf('.');
            if (dot > 0 && baseName.Length - dot == 4 && baseName[(dot + 1)..].All(char.IsDigit)) baseName = baseName[..dot];
            if (!set.Contains(baseName)) return baseName;
            for (int i = 1; ; i++)
            {
                var n = $"{baseName}.{i:D3}";
                if (!set.Contains(n)) return n;
            }
        }
    }

    // A polygon mesh as the viewport's Edit Mode stores it: vertices, per-face vertex counts (2 = loose
    // edge) and the concatenated vertex indices, plus an optional vertex selection.
    public sealed class PolyData
    {
        public float[] Verts = Array.Empty<float>();
        public int[] FaceSizes = Array.Empty<int>();
        public int[] Indices = Array.Empty<int>();
        public byte[]? Selection;
        public float[]? UVs;   // 2 per face corner (parallel to Indices), null = no UV map

        public int VertCount => Verts.Length / 3;
        public int FaceCount => FaceSizes.Count(n => n >= 3);

        public PolyData Clone() => new()
        {
            Verts = (float[])Verts.Clone(), FaceSizes = (int[])FaceSizes.Clone(), Indices = (int[])Indices.Clone(),
            Selection = (byte[]?)Selection?.Clone(), UVs = (float[]?)UVs?.Clone(),
        };

        public bool SameGeometry(PolyData? o) =>
            o != null && Verts.AsSpan().SequenceEqual(o.Verts) && FaceSizes.AsSpan().SequenceEqual(o.FaceSizes) && Indices.AsSpan().SequenceEqual(o.Indices);

        // Checks shape and index ranges; throws FormatException.
        public void Validate()
        {
            if (Verts.Length % 3 != 0) throw new FormatException("polygon mesh vertex data has the wrong size");
            if (Verts.Any(v => !float.IsFinite(v))) throw new FormatException("polygon mesh has non-finite vertices");
            long total = 0;
            foreach (int n in FaceSizes) { if (n < 2) throw new FormatException("polygon mesh has a face with fewer than 2 vertices"); total += n; }
            if (total != Indices.Length) throw new FormatException("polygon mesh face sizes don't match its indices");
            int vc = VertCount;
            if (Indices.Any(i => i < 0 || i >= vc)) throw new FormatException("polygon mesh has out-of-range indices");
            if (Selection != null && Selection.Length != vc) throw new FormatException("polygon mesh selection has the wrong size");
            if (UVs != null && (UVs.Length != Indices.Length * 2 || UVs.Any(v => !float.IsFinite(v)))) throw new FormatException("polygon mesh UVs have the wrong size");
        }

        [DllImport("HENGINEViewport.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int HzPoly_Triangulate(float[] verts, int vcount, int[] faceSizes, int fcount, int[] indices, int[]? outTris, int maxTris);

        // Triangles for rendering / the geometry stack. Uses the viewport DLL's ear clipping (concave n-gons
        // come out right); falls back to fans when the DLL isn't there (tests without native binaries).
        public EditableMesh ToMesh()
        {
            try
            {
                int n = HzPoly_Triangulate(Verts, VertCount, FaceSizes, FaceSizes.Length, Indices, null, 0);
                if (n >= 0)
                {
                    var tris = new int[n * 3];
                    if (HzPoly_Triangulate(Verts, VertCount, FaceSizes, FaceSizes.Length, Indices, tris, n) == n)
                        return new EditableMesh((float[])Verts.Clone(), tris) { CornerUV = CornerUVFor(tris) };
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            var f = new List<int>();
            int k = 0;
            foreach (int size in FaceSizes)
            {
                for (int i = 1; i + 1 < size; i++) f.AddRange(new[] { Indices[k], Indices[k + i], Indices[k + i + 1] });
                k += size;
            }
            var fa = f.ToArray();
            return new EditableMesh((float[])Verts.Clone(), fa) { CornerUV = CornerUVFor(fa) };
        }

        // Triangle-corner UVs for a triangulation that emits each face's (n - 2) triangles in face order
        // (both the DLL's ear clipping and the fan fallback do). Null without UVs or on a count mismatch.
        public float[]? CornerUVFor(int[] tris)
        {
            if (UVs == null || UVs.Length != Indices.Length * 2) return null;
            int expect = FaceSizes.Where(n => n >= 3).Sum(n => n - 2);
            if (tris.Length != expect * 3) return null;
            var cu = new float[tris.Length * 2];
            int t = 0, k = 0;
            foreach (int n in FaceSizes)
            {
                if (n >= 3)
                    for (int j = 0; j < n - 2; j++, t++)
                        for (int c = 0; c < 3; c++)
                        {
                            int v = tris[t * 3 + c], m = 0;
                            while (m < n && Indices[k + m] != v) m++;
                            if (m == n) return null;
                            cu[(t * 3 + c) * 2] = UVs[(k + m) * 2];
                            cu[(t * 3 + c) * 2 + 1] = UVs[(k + m) * 2 + 1];
                        }
                k += n;
            }
            return cu;
        }

        public static PolyData FromFaces(IList<float> verts, IEnumerable<IList<int>> faces)
        {
            var sizes = new List<int>();
            var idx = new List<int>();
            foreach (var f in faces) { sizes.Add(f.Count); idx.AddRange(f); }
            return new PolyData { Verts = verts.ToArray(), FaceSizes = sizes.ToArray(), Indices = idx.ToArray() };
        }
    }

    // Base meshes for new objects, in the same convention as EditableMesh.MakeUnitCube: extents -1..1
    // (the viewport shows mesh space at half scale), faces counter-clockwise seen from outside. They're
    // polygon meshes like Blender's: a quad cube, a quad UV sphere with triangle fans at the poles,
    // cylinder and cone with n-gon caps. All but the plane are closed.
    public static class Primitives
    {
        public static readonly string[] Kinds = { "cube", "sphere", "cylinder", "cone", "plane", "empty" };

        // An Empty has no surface (only an axes cross of loose edges): it never renders, it only groups and parents other objects.
        public static bool IsEmpty(string kind) => kind == "empty";

        public static string Title(string kind) => kind switch
        {
            "sphere" => "Sphere", "cylinder" => "Cylinder", "cone" => "Cone", "plane" => "Plane", "empty" => "Empty", _ => "Cube",
        };

        public static EditableMesh Make(string kind) => MakePoly(kind).ToMesh();

        public static PolyData MakePoly(string kind) => kind switch
        {
            "sphere" => Sphere(32, 16),
            "cylinder" => Cylinder(32),
            "cone" => Cone(32),
            "empty" => PolyData.FromFaces(new float[] { -1, 0, 0, 1, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, -1, 0, 0, 1 }, new[] { new[] { 0, 1 }, new[] { 2, 3 }, new[] { 4, 5 } }),
            "plane" => WithUV(PolyData.FromFaces(new float[] { -1, 0, -1, 1, 0, -1, 1, 0, 1, -1, 0, 1 }, new[] { new[] { 0, 3, 2, 1 } }),
                              new[] { new float[] { 0, 1, 0, 0, 1, 0, 1, 1 } }),
            _ => Cube(),
        };

        static PolyData WithUV(PolyData p, IEnumerable<float[]> perFace)
        {
            p.UVs = perFace.SelectMany(u => u).ToArray();
            return p;
        }

        // Cube: Blender-style cross layout (4 x 3 tiles). Each face is projected onto its own plane with a
        // right-handed tangent frame, so the UVs keep the faces' counter-clockwise winding.
        static PolyData Cube()
        {
            float[] v = { -1, -1, -1, 1, -1, -1, 1, 1, -1, -1, 1, -1, -1, -1, 1, 1, -1, 1, 1, 1, 1, -1, 1, 1 };
            int[][] f = { new[] { 0, 3, 2, 1 }, new[] { 4, 5, 6, 7 }, new[] { 0, 1, 5, 4 }, new[] { 3, 7, 6, 2 }, new[] { 0, 4, 7, 3 }, new[] { 1, 2, 6, 5 } };
            // tile (column, row) per face: back, front, bottom, top, left, right
            (int c, int r)[] tile = { (3, 1), (1, 1), (1, 0), (1, 2), (0, 1), (2, 1) };
            var uvs = new List<float[]>();
            for (int fi = 0; fi < f.Length; fi++)
            {
                var P = f[fi].Select(i => new System.Numerics.Vector3(v[i * 3], v[i * 3 + 1], v[i * 3 + 2])).ToArray();
                var n = System.Numerics.Vector3.Normalize(System.Numerics.Vector3.Cross(P[1] - P[0], P[2] - P[0]));
                var up = MathF.Abs(n.Y) > 0.9f ? new System.Numerics.Vector3(0, 0, -MathF.Sign(n.Y)) : System.Numerics.Vector3.UnitY;
                var t = System.Numerics.Vector3.Normalize(System.Numerics.Vector3.Cross(up, n));
                var b = System.Numerics.Vector3.Cross(n, t);
                var uv = new float[P.Length * 2];
                for (int k = 0; k < P.Length; k++)
                {
                    float a = System.Numerics.Vector3.Dot(P[k], t), bb = System.Numerics.Vector3.Dot(P[k], b);
                    uv[k * 2] = (tile[fi].c + (a + 1) * 0.5f) / 4f;
                    uv[k * 2 + 1] = (tile[fi].r + (bb + 1) * 0.5f) / 3f;
                }
                uvs.Add(uv);
            }
            return WithUV(PolyData.FromFaces(v, f), uvs);
        }

        // UV sphere: u around (seam at u = 1), v from the south pole (0) to the north pole (1).
        static PolyData Sphere(int segs, int rings)
        {
            var v = new List<float> { 0, 1, 0 };
            for (int r = 1; r < rings; r++)
            {
                double phi = Math.PI * r / rings;
                for (int s = 0; s < segs; s++)
                {
                    double th = 2 * Math.PI * s / segs;
                    v.AddRange(new[] { (float)(Math.Sin(phi) * Math.Cos(th)), (float)Math.Cos(phi), (float)(Math.Sin(phi) * Math.Sin(th)) });
                }
            }
            v.AddRange(new float[] { 0, -1, 0 });
            int south = v.Count / 3 - 1;
            int Ring(int r, int s) => 1 + (r - 1) * segs + ((s % segs) + segs) % segs;
            float U(int s) => 1f - (float)s / segs;       // CCW seen from outside -> u decreases with s
            float V(int r) => 1f - (float)r / rings;
            var f = new List<int[]>();
            var uv = new List<float[]>();
            for (int s = 0; s < segs; s++)
            {
                f.Add(new[] { 0, Ring(1, s + 1), Ring(1, s) });
                uv.Add(new[] { U(s) - 0.5f / segs, 1f, U(s + 1), V(1), U(s), V(1) });
            }
            for (int r = 1; r < rings - 1; r++)
                for (int s = 0; s < segs; s++)
                {
                    f.Add(new[] { Ring(r, s), Ring(r, s + 1), Ring(r + 1, s + 1), Ring(r + 1, s) });
                    uv.Add(new[] { U(s), V(r), U(s + 1), V(r), U(s + 1), V(r + 1), U(s), V(r + 1) });
                }
            for (int s = 0; s < segs; s++)
            {
                f.Add(new[] { south, Ring(rings - 1, s), Ring(rings - 1, s + 1) });
                uv.Add(new[] { U(s) - 0.5f / segs, 0f, U(s), V(rings - 1), U(s + 1), V(rings - 1) });
            }
            return WithUV(PolyData.FromFaces(v, f), uv);
        }

        // Cylinder: sides in the top half of UV space, the two caps as discs below.
        static PolyData Cylinder(int segs)
        {
            var v = new List<float>();
            for (int s = 0; s < segs; s++) { double th = 2 * Math.PI * s / segs; v.AddRange(new[] { (float)Math.Cos(th), 1f, (float)Math.Sin(th) }); }
            for (int s = 0; s < segs; s++) { double th = 2 * Math.PI * s / segs; v.AddRange(new[] { (float)Math.Cos(th), -1f, (float)Math.Sin(th) }); }
            var f = new List<int[]>();
            var uv = new List<float[]>();
            for (int s = 0; s < segs; s++)
            {
                int t0 = s, t1 = (s + 1) % segs, b0 = segs + s, b1 = segs + (s + 1) % segs;
                f.Add(new[] { t0, t1, b1, b0 });
                float u0 = 1f - (float)s / segs, u1 = 1f - (float)(s + 1) / segs;
                uv.Add(new[] { u0, 1f, u1, 1f, u1, 0.5f, u0, 0.5f });
            }
            float[] Disc(IEnumerable<int> ring, float cx, bool flip)
            {
                var r = new List<float>();
                foreach (int i in ring)
                {
                    float x = v[i * 3], z = v[i * 3 + 2];
                    r.Add(cx + (flip ? -x : x) * 0.23f); r.Add(0.25f + z * 0.23f);
                }
                return r.ToArray();
            }
            var top = Enumerable.Range(0, segs).Reverse().ToArray();
            var bottom = Enumerable.Range(0, segs).Select(i => segs + i).ToArray();
            f.Add(top); uv.Add(Disc(top, 0.25f, true));           // top cap, facing +y
            f.Add(bottom); uv.Add(Disc(bottom, 0.75f, false));    // bottom cap, facing -y
            return WithUV(PolyData.FromFaces(v, f), uv);
        }

        static PolyData Cone(int segs)
        {
            var v = new List<float>();
            for (int s = 0; s < segs; s++) { double th = 2 * Math.PI * s / segs; v.AddRange(new[] { (float)Math.Cos(th), -1f, (float)Math.Sin(th) }); }
            v.AddRange(new float[] { 0, 1, 0 });
            int apex = segs;
            var f = new List<int[]>();
            var uv = new List<float[]>();
            for (int s = 0; s < segs; s++)
            {
                f.Add(new[] { apex, (s + 1) % segs, s });
                float u0 = 1f - (float)s / segs, u1 = 1f - (float)(s + 1) / segs;
                uv.Add(new[] { (u0 + u1) * 0.5f, 1f, u1, 0.5f, u0, 0.5f });
            }
            var baseRing = Enumerable.Range(0, segs).ToArray();
            f.Add(baseRing);                                        // base, facing -y
            uv.Add(baseRing.SelectMany(i => new[] { 0.5f + v[i * 3] * 0.23f, 0.25f + v[i * 3 + 2] * 0.23f }).ToArray());
            return WithUV(PolyData.FromFaces(v, f), uv);
        }
    }
}
