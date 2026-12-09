// Real libigl-backed implementation of the modeling bridge functions that the
// C# side actually calls (see UiBridgeModelingViewModel.cs in both
// engine/app/ui and engine/app/ui-avalonia). Builds into a separate
// HENGINEBridgeModeling.dll rather than touching the existing prebuilt
// HENGINEBridge.dll, since that DLL's other exports (BridgeViewport_*, shading
// network, etc.) have no corresponding buildable project checked into the repo
// and must not be clobbered.
//
// BridgeModel_LibiglSmooth is real: it runs uniform-weight Laplacian smoothing
// using libigl's adjacency_list over the caller-owned vertex/face buffers, in
// place. BridgeModel_OpenSubdivLevel is real: it runs libigl's loop
// subdivision. Booleans and convex hulls live in
// ui_bridge_modeling_manifold.cpp (Manifold). BridgeModel_QuadriFlow is still a
// documented no-op: QuadriFlow isn't vendored yet, so calling it is safe but
// does no geometry work.
#include <Eigen/Dense>
#include <cstring>
#include <igl/adjacency_list.h>
#include <igl/upsample.h>
#include <vector>


extern "C" {

__declspec(dllexport) void BridgeModel_LibiglSmooth(float *verts, int vcount,
                                                    int *faces, int fcount,
                                                    int iterations) {
  if (!verts || !faces || vcount <= 0 || fcount <= 0 || iterations <= 0)
    return;

  Eigen::MatrixXd V(vcount, 3);
  for (int i = 0; i < vcount; ++i) {
    V(i, 0) = verts[i * 3 + 0];
    V(i, 1) = verts[i * 3 + 1];
    V(i, 2) = verts[i * 3 + 2];
  }

  Eigen::MatrixXi F(fcount, 3);
  for (int i = 0; i < fcount; ++i) {
    F(i, 0) = faces[i * 3 + 0];
    F(i, 1) = faces[i * 3 + 1];
    F(i, 2) = faces[i * 3 + 2];
  }

  std::vector<std::vector<int>> adjacency;
  igl::adjacency_list(F, adjacency);

  for (int pass = 0; pass < iterations; ++pass) {
    Eigen::MatrixXd next = V;
    for (int i = 0; i < vcount; ++i) {
      const auto &neighbors = adjacency[i];
      if (neighbors.empty())
        continue;
      Eigen::RowVector3d avg(0, 0, 0);
      for (int n : neighbors)
        avg += V.row(n);
      avg /= static_cast<double>(neighbors.size());
      // Blend toward the neighbor average rather than snapping to it, so the
      // mesh relaxes gradually instead of collapsing after one pass.
      next.row(i) = 0.5 * V.row(i) + 0.5 * avg;
    }
    V = next;
  }

  for (int i = 0; i < vcount; ++i) {
    verts[i * 3 + 0] = static_cast<float>(V(i, 0));
    verts[i * 3 + 1] = static_cast<float>(V(i, 1));
    verts[i * 3 + 2] = static_cast<float>(V(i, 2));
  }
}

__declspec(dllexport) void BridgeModel_OpenSubdivLevel(
    const float *in_verts, int in_vcount, const int *in_faces, int in_fcount,
    float **out_verts, int *out_vcount, int **out_faces, int *out_fcount) {
  if (out_verts)
    *out_verts = nullptr;
  if (out_vcount)
    *out_vcount = 0;
  if (out_faces)
    *out_faces = nullptr;
  if (out_fcount)
    *out_fcount = 0;
  if (!in_verts || !in_faces || in_vcount <= 0 || in_fcount <= 0)
    return;

  Eigen::MatrixXd V(in_vcount, 3);
  for (int i = 0; i < in_vcount; ++i) {
    V(i, 0) = in_verts[i * 3 + 0];
    V(i, 1) = in_verts[i * 3 + 1];
    V(i, 2) = in_verts[i * 3 + 2];
  }
  Eigen::MatrixXi F(in_fcount, 3);
  for (int i = 0; i < in_fcount; ++i) {
    F(i, 0) = in_faces[i * 3 + 0];
    F(i, 1) = in_faces[i * 3 + 1];
    F(i, 2) = in_faces[i * 3 + 2];
  }

  Eigen::MatrixXd Vout;
  Eigen::MatrixXi Fout;
  igl::upsample(V, F, Vout, Fout);

  int vcount = static_cast<int>(Vout.rows());
  int fcount = static_cast<int>(Fout.rows());
  float *vbuf = new float[vcount * 3];
  int *fbuf = new int[fcount * 3];
  for (int i = 0; i < vcount; ++i) {
    vbuf[i * 3 + 0] = static_cast<float>(Vout(i, 0));
    vbuf[i * 3 + 1] = static_cast<float>(Vout(i, 1));
    vbuf[i * 3 + 2] = static_cast<float>(Vout(i, 2));
  }
  for (int i = 0; i < fcount; ++i) {
    fbuf[i * 3 + 0] = Fout(i, 0);
    fbuf[i * 3 + 1] = Fout(i, 1);
    fbuf[i * 3 + 2] = Fout(i, 2);
  }

  if (out_verts)
    *out_verts = vbuf;
  else
    delete[] vbuf;
  if (out_vcount)
    *out_vcount = vcount;
  if (out_faces)
    *out_faces = fbuf;
  else
    delete[] fbuf;
  if (out_fcount)
    *out_fcount = fcount;
}

// Frees buffers allocated by BridgeModel_OpenSubdivLevel (new[] on this side
// must be delete[] on this side - the CLR cannot free memory it didn't
// allocate).
__declspec(dllexport) void BridgeModel_FreeFloatBuffer(float *buf) {
  delete[] buf;
}
__declspec(dllexport) void BridgeModel_FreeIntBuffer(int *buf) { delete[] buf; }

// Not yet backed by a real library (QuadriFlow isn't vendored) - a safe no-op
// matching the previous stub behavior in ui_bridge_modeling_sculpt.cpp.
__declspec(dllexport) void BridgeModel_QuadriFlow(float *verts, int vcount,
                                                  int *faces, int fcount,
                                                  float *out_verts,
                                                  int *out_quads) {}
}
