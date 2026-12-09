using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Real geometry ops in HENGINEBridgeModeling.dll (built from Bridge/HENGINEBridgeModeling.vcxproj):
    // libigl (smoothing, subdivision) and Manifold (convex hull, booleans, volume), both vendored under
    // ui/Bridge/thirdparty. BridgeModel_QuadriFlow is still a no-op - QuadriFlow isn't vendored yet.
    // Status-returning calls return 0 on success, otherwise a Manifold::Error code (-1 = bad arguments).
    public class UiBridgeModelingViewModel
    {
        [DllImport("HENGINEBridgeModeling.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void BridgeModel_LibiglSmooth(float[] verts, int vcount, int[] faces, int fcount, int iterations);

        [DllImport("HENGINEBridgeModeling.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void BridgeModel_OpenSubdivLevel(float[] in_verts, int in_vcount, int[] in_faces, int in_fcount,
            out IntPtr out_verts, out int out_vcount, out IntPtr out_faces, out int out_fcount);

        [DllImport("HENGINEBridgeModeling.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void BridgeModel_FreeFloatBuffer(IntPtr buf);

        [DllImport("HENGINEBridgeModeling.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void BridgeModel_FreeIntBuffer(IntPtr buf);

        [DllImport("HENGINEBridgeModeling.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int BridgeModel_ConvexHull(float[] points, int count,
            out IntPtr out_verts, out int out_vcount, out IntPtr out_faces, out int out_fcount);

        [DllImport("HENGINEBridgeModeling.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int BridgeModel_Boolean(float[] a_verts, int a_vcount, int[] a_faces, int a_fcount,
            float[] b_verts, int b_vcount, int[] b_faces, int b_fcount, int op,
            out IntPtr out_verts, out int out_vcount, out IntPtr out_faces, out int out_fcount);

        [DllImport("HENGINEBridgeModeling.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int BridgeModel_Remesh(float[] verts, int vcount, int[] faces, int fcount,
            float target_len, int iterations,
            out IntPtr out_verts, out int out_vcount, out IntPtr out_faces, out int out_fcount);

        [DllImport("HENGINEBridgeModeling.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern double BridgeModel_Volume(float[] verts, int vcount, int[] faces, int fcount);

        // Copies a native-allocated result mesh into managed arrays and frees the native buffers.
        public static EditableMesh? TakeMesh(IntPtr verts, int vcount, IntPtr faces, int fcount)
        {
            if (verts == IntPtr.Zero || faces == IntPtr.Zero) return null;
            var v = new float[vcount * 3];
            var f = new int[fcount * 3];
            Marshal.Copy(verts, v, 0, v.Length);
            Marshal.Copy(faces, f, 0, f.Length);
            BridgeModel_FreeFloatBuffer(verts);
            BridgeModel_FreeIntBuffer(faces);
            return new EditableMesh(v, f);
        }

        [DllImport("HENGINEBridgeModeling.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void BridgeModel_QuadriFlow(IntPtr verts, int vcount, IntPtr faces, int fcount, IntPtr out_verts, IntPtr out_quads);
    }

    public class ModifierStackViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public ObservableCollection<ModifierViewModel> Modifiers { get; set; } = new ObservableCollection<ModifierViewModel>();
    }

    public class ModifierViewModel
    {
        public string? Name { get; set; }
        public string? LibrarySource { get; set; }
        public ObservableCollection<ParameterViewModel> Parameters { get; set; } = new ObservableCollection<ParameterViewModel>();
    }

    public class ParameterViewModel
    {
        public string? Key { get; set; }
        public float Value { get; set; }
    }

    // Flat vertex/index buffers matching the bridge's native layout (x,y,z per vertex,
    // 3 indices per triangle) - the shape every modeling tool panel will eventually edit.
    public class EditableMesh
    {
        public float[] Verts;
        public int[] Faces;
        public float[]? CornerUV;   // 2 per triangle corner (Faces order), null = none (viewport box-projects)
        public int VertCount => Verts.Length / 3;
        public int FaceCount => Faces.Length / 3;

        public EditableMesh(float[] verts, int[] faces)
        {
            Verts = verts;
            Faces = faces;
        }

        // A regular tetrahedron - the smallest closed mesh libigl's adjacency_list can smooth
        // meaningfully, used until a real editor viewport can hand this class actual scene data.
        public static EditableMesh MakeTestTetrahedron()
        {
            float[] verts =
            {
                 1f,  1f,  1f,
                -1f, -1f,  1f,
                -1f,  1f, -1f,
                 1f, -1f, -1f,
            };
            int[] faces = { 0, 1, 2, 0, 3, 1, 0, 2, 3, 1, 3, 2 };
            return new EditableMesh(verts, faces);
        }

        // The scene's DEFAULT_CUBE, as a real 8-vertex/12-triangle mesh - what the inspector's
        // "OPENSUBDIV GEOMETRY REFINER" panel actually refines via BridgeModel_OpenSubdivLevel.
        public static EditableMesh MakeUnitCube()
        {
            float[] verts =
            {
                -1f, -1f, -1f,   1f, -1f, -1f,   1f,  1f, -1f,  -1f,  1f, -1f, // back face  (0-3)
                -1f, -1f,  1f,   1f, -1f,  1f,   1f,  1f,  1f,  -1f,  1f,  1f, // front face (4-7)
            };
            // Counter-clockwise seen from outside (outward normals). BridgeModel_Volume on this mesh
            // must be +8; Manifold booleans silently give wrong results on inside-out input.
            int[] faces =
            {
                0,2,1, 0,3,2,   // back
                4,5,6, 4,6,7,   // front
                0,5,4, 0,1,5,   // bottom
                3,6,2, 3,7,6,   // top
                0,7,3, 0,4,7,   // left
                1,6,5, 1,2,6,   // right
            };
            return new EditableMesh(verts, faces);
        }

        // Icosphere: icosahedron refined `levels` times with igl::upsample, then projected onto the sphere.
        // Unlike a UV sphere it has no pole seams, so it is always a clean closed manifold (Manifold needs that).
        public static EditableMesh MakeIcosphere(float radius, float cx, float cy, float cz, int levels = 3)
        {
            float t = (1f + MathF.Sqrt(5f)) / 2f;
            float[] v =
            {
                -1, t, 0,   1, t, 0,   -1, -t, 0,   1, -t, 0,
                0, -1, t,   0, 1, t,   0, -1, -t,   0, 1, -t,
                t, 0, -1,   t, 0, 1,   -t, 0, -1,   -t, 0, 1,
            };
            int[] f =
            {
                0,11,5, 0,5,1, 0,1,7, 0,7,10, 0,10,11,
                1,5,9, 5,11,4, 11,10,2, 10,7,6, 7,1,8,
                3,9,4, 3,4,2, 3,2,6, 3,6,8, 3,8,9,
                4,9,5, 2,4,11, 6,2,10, 8,6,7, 9,8,1,
            };
            var mesh = new EditableMesh(v, f);
            var sub = new SubdivisionViewModel();
            for (int i = 0; i < levels; i++) { sub.Target = mesh; mesh = sub.ApplySubdivision() ?? mesh; }
            for (int i = 0; i < mesh.VertCount; i++)
            {
                float x = mesh.Verts[i * 3], y = mesh.Verts[i * 3 + 1], z = mesh.Verts[i * 3 + 2];
                float k = radius / MathF.Sqrt(x * x + y * y + z * z);
                mesh.Verts[i * 3] = cx + x * k; mesh.Verts[i * 3 + 1] = cy + y * k; mesh.Verts[i * 3 + 2] = cz + z * k;
            }
            return mesh;
        }
    }

    public class BrushViewModel
    {
        public float Radius { get; set; }
        public float Strength { get; set; }
        public string? Mode { get; set; }
        public EditableMesh? Target { get; set; }

        public void OnStroke()
        {
            var mesh = Target ?? EditableMesh.MakeTestTetrahedron();
            UiBridgeModelingViewModel.BridgeModel_LibiglSmooth(mesh.Verts, mesh.VertCount, mesh.Faces, mesh.FaceCount, 1);
        }
    }

    public class SubdivisionViewModel
    {
        public int Level { get; set; }
        public EditableMesh? Target { get; set; }

        public EditableMesh? ApplySubdivision()
        {
            var mesh = Target ?? EditableMesh.MakeTestTetrahedron();
            EditableMesh? result = null;

            IntPtr outVertsPtr, outFacesPtr;
            int outVcount, outFcount;
            UiBridgeModelingViewModel.BridgeModel_OpenSubdivLevel(mesh.Verts, mesh.VertCount, mesh.Faces, mesh.FaceCount,
                out outVertsPtr, out outVcount, out outFacesPtr, out outFcount);

            if (outVertsPtr != IntPtr.Zero && outFacesPtr != IntPtr.Zero)
            {
                float[] outVerts = new float[outVcount * 3];
                int[] outFaces = new int[outFcount * 3];
                Marshal.Copy(outVertsPtr, outVerts, 0, outVerts.Length);
                Marshal.Copy(outFacesPtr, outFaces, 0, outFaces.Length);
                UiBridgeModelingViewModel.BridgeModel_FreeFloatBuffer(outVertsPtr);
                UiBridgeModelingViewModel.BridgeModel_FreeIntBuffer(outFacesPtr);
                result = new EditableMesh(outVerts, outFaces);
            }

            return result;
        }
    }

    // DEFAULT_CUBE's modifier stack: igl::upsample `subdivLevel` times, then `smoothPasses` passes of
    // uniform Laplacian smoothing (BridgeModel_LibiglSmooth). Subdivision alone keeps the flat box shape -
    // it only adds vertices on the existing faces - so smoothing is what actually rounds it. Plain
    // Laplacian smoothing shrinks the mesh every pass (a bare 8-vertex cube collapses to a point), so the
    // result is rescaled about its centroid to the pre-smoothing volume, like Blender's "preserve volume".
    public static class CubeMeshPipeline
    {
        // Last stage: boolean with a sphere cutter centred at (cx,cy,cz), default DEFAULT_CUBE's (+1,+1,+1) corner.
        // Returns the pre-boolean mesh (booleanStatus != 0) if Manifold rejects the operation.
        public static EditableMesh Build(EditableMesh baseMesh, int subdivLevel, int smoothPasses,
                                         BooleanOp boolOp, float cutterRadius, out int booleanStatus,
                                         float cx = 1f, float cy = 1f, float cz = 1f, float remeshEdge = 0f)
        {
            // libigl / Manifold assume a consistently wound, edge-manifold mesh and can crash the process on
            // anything else - which Edit Mode can produce (flipped faces, fans of faces on one edge)
            if ((subdivLevel > 0 || smoothPasses > 0 || boolOp != BooleanOp.None || remeshEdge > 0) && !IsCleanForNative(baseMesh))
            {
                booleanStatus = UncleanMeshStatus;
                return baseMesh;
            }
            var mesh = BuildBoolean(baseMesh, subdivLevel, smoothPasses, boolOp, cutterRadius, out booleanStatus, cx, cy, cz);
            // Optional final stage: isotropic remesh evens out the slivers booleans leave behind.
            if (remeshEdge > 0) mesh = new RemeshViewModel { Target = mesh, EdgeLength = remeshEdge }.Apply() ?? mesh;
            return mesh;
        }

        private static EditableMesh BuildBoolean(EditableMesh baseMesh, int subdivLevel, int smoothPasses,
                                                 BooleanOp boolOp, float cutterRadius, out int booleanStatus,
                                                 float cx, float cy, float cz)
        {
            booleanStatus = 0;
            var mesh = Build(baseMesh, subdivLevel, smoothPasses);
            if (boolOp == BooleanOp.None || cutterRadius <= 0) return mesh;
            var vm = new BooleanViewModel
            {
                MeshA = mesh,
                MeshB = EditableMesh.MakeIcosphere(cutterRadius, cx, cy, cz),
                Operation = boolOp,
            };
            var result = vm.Apply();
            booleanStatus = vm.LastStatus;
            return result ?? mesh;
        }

        public const int UncleanMeshStatus = -1000;

        // Every edge used by at most two triangles, running opposite ways when there are two (open borders
        // are fine), and no triangle repeating a vertex.
        public static bool IsCleanForNative(EditableMesh m)
        {
            var dirs = new Dictionary<(int, int), int>();  // undirected edge -> +1/-1 for its first use, 2 = used twice
            for (int t = 0; t < m.FaceCount; t++)
            {
                int a0 = m.Faces[t * 3], a1 = m.Faces[t * 3 + 1], a2 = m.Faces[t * 3 + 2];
                if (a0 == a1 || a1 == a2 || a0 == a2) return false;
                foreach (var (a, b) in new[] { (a0, a1), (a1, a2), (a2, a0) })
                {
                    var key = a < b ? (a, b) : (b, a);
                    int d = a < b ? 1 : -1;
                    if (!dirs.TryGetValue(key, out int prev)) dirs[key] = d;
                    else if (prev == 2 || prev == d) return false;  // third use, or same direction twice
                    else dirs[key] = 2;
                }
            }
            return true;
        }

        public static EditableMesh Build(EditableMesh baseMesh, int subdivLevel, int smoothPasses)
        {
            var sub = new SubdivisionViewModel();
            var mesh = baseMesh;
            for (int i = 0; i < subdivLevel; i++)
            {
                sub.Target = mesh;
                var next = sub.ApplySubdivision();
                if (next == null) break;
                mesh = next;
            }
            if (smoothPasses > 0)
            {
                // smoothing edits vertices in place: never touch the caller's (possibly cached) base mesh
                var smoothed = new EditableMesh((float[])mesh.Verts.Clone(), mesh.Faces);
                UiBridgeModelingViewModel.BridgeModel_LibiglSmooth(smoothed.Verts, smoothed.VertCount, smoothed.Faces, smoothed.FaceCount, smoothPasses);
                double before = UiBridgeModelingViewModel.BridgeModel_Volume(mesh.Verts, mesh.VertCount, mesh.Faces, mesh.FaceCount);
                double after = UiBridgeModelingViewModel.BridgeModel_Volume(smoothed.Verts, smoothed.VertCount, smoothed.Faces, smoothed.FaceCount);
                // collapsed (or not a closed solid): rescaling would blow up noise, so keep the unsmoothed mesh
                if (!(before > 0) || !(after > before * 1e-3)) return mesh;
                PreserveVolume(smoothed, Math.Cbrt(before / after));
                mesh = smoothed;
            }
            return mesh;
        }

        private static void PreserveVolume(EditableMesh m, double factor)
        {
            double cx = 0, cy = 0, cz = 0;
            for (int i = 0; i < m.VertCount; i++) { cx += m.Verts[i * 3]; cy += m.Verts[i * 3 + 1]; cz += m.Verts[i * 3 + 2]; }
            cx /= m.VertCount; cy /= m.VertCount; cz /= m.VertCount;
            for (int i = 0; i < m.VertCount; i++)
            {
                m.Verts[i * 3]     = (float)(cx + (m.Verts[i * 3]     - cx) * factor);
                m.Verts[i * 3 + 1] = (float)(cy + (m.Verts[i * 3 + 1] - cy) * factor);
                m.Verts[i * 3 + 2] = (float)(cz + (m.Verts[i * 3 + 2] - cz) * factor);
            }
        }
    }

    public enum BooleanOp { None = -1, Union = 0, Difference = 1, Intersection = 2 }

    public class BooleanViewModel
    {
        public EditableMesh? MeshA { get; set; }
        public EditableMesh? MeshB { get; set; }
        public BooleanOp Operation { get; set; } = BooleanOp.Union;
        public int LastStatus { get; private set; }

        public EditableMesh? Apply()
        {
            if (MeshA == null || MeshB == null) return null;
            LastStatus = UiBridgeModelingViewModel.BridgeModel_Boolean(
                MeshA.Verts, MeshA.VertCount, MeshA.Faces, MeshA.FaceCount,
                MeshB.Verts, MeshB.VertCount, MeshB.Faces, MeshB.FaceCount, (int)Operation,
                out var v, out var vc, out var f, out var fc);
            return LastStatus == 0 ? UiBridgeModelingViewModel.TakeMesh(v, vc, f, fc) : null;
        }
    }

    // Isotropic triangle remesh (our BridgeModel_Remesh: split / collapse / flip / relax + project).
    // EdgeLength <= 0 keeps the input's mean edge length. Returns null if the native call rejects the mesh.
    public class RemeshViewModel
    {
        public EditableMesh? Target { get; set; }
        public float EdgeLength { get; set; }
        public int Iterations { get; set; } = 5;
        public int LastStatus { get; private set; }

        public EditableMesh? Apply()
        {
            if (Target == null) return null;
            LastStatus = UiBridgeModelingViewModel.BridgeModel_Remesh(Target.Verts, Target.VertCount, Target.Faces, Target.FaceCount,
                EdgeLength, Iterations, out var v, out var vc, out var f, out var fc);
            return LastStatus == 0 ? UiBridgeModelingViewModel.TakeMesh(v, vc, f, fc) : null;
        }
    }
}
