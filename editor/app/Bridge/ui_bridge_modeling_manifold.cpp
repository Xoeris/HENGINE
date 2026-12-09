// Real Manifold-backed modeling ops (convex hull + mesh booleans), in HENGINEBridgeModeling.dll.
// Manifold is compiled from source (thirdparty/manifold/src/*.cpp) in serial mode (MANIFOLD_PAR=-1),
// so there is no TBB dependency. Kept in its own translation unit: Manifold's linalg vec types and
// libigl/Eigen don't need to share a TU.
//
// Mesh buffers use the same flat layout as the libigl exports: x,y,z per vertex, 3 indices per
// triangle, counter-clockwise winding seen from outside. Output buffers are new[]-allocated here and
// must be released with BridgeModel_FreeFloatBuffer / BridgeModel_FreeIntBuffer.
#include <manifold/manifold.h>
#include <vector>
#include <cstdint>
#include <limits>

using manifold::Manifold;
using manifold::MeshGL;
using manifold::OpType;

namespace {

Manifold FromBuffers(const float* verts, int vcount, const int* faces, int fcount) {
    MeshGL mesh;
    mesh.numProp = 3;
    mesh.vertProperties.assign(verts, verts + static_cast<size_t>(vcount) * 3);
    mesh.triVerts.resize(static_cast<size_t>(fcount) * 3);
    for (size_t i = 0; i < mesh.triVerts.size(); ++i)
        mesh.triVerts[i] = static_cast<uint32_t>(faces[i]);
    return Manifold(mesh);
}

void ToBuffers(const Manifold& m, float** outVerts, int* outVcount, int** outFaces, int* outFcount) {
    MeshGL mesh = m.GetMeshGL();
    const int vcount = static_cast<int>(mesh.NumVert());
    const int fcount = static_cast<int>(mesh.NumTri());
    float* vbuf = new float[static_cast<size_t>(vcount) * 3];
    int* fbuf = new int[static_cast<size_t>(fcount) * 3];
    for (int v = 0; v < vcount; ++v)
        for (int k = 0; k < 3; ++k)
            vbuf[v * 3 + k] = mesh.vertProperties[static_cast<size_t>(v) * mesh.numProp + k];
    for (size_t i = 0; i < static_cast<size_t>(fcount) * 3; ++i)
        fbuf[i] = static_cast<int>(mesh.triVerts[i]);
    *outVerts = vbuf;
    *outVcount = vcount;
    *outFaces = fbuf;
    *outFcount = fcount;
}

void ClearOutputs(float** outVerts, int* outVcount, int** outFaces, int* outFcount) {
    if (outVerts) *outVerts = nullptr;
    if (outVcount) *outVcount = 0;
    if (outFaces) *outFaces = nullptr;
    if (outFcount) *outFcount = 0;
}

}  // namespace

extern "C" {

// Returns 0 on success, otherwise a Manifold::Error code (or -1 for bad arguments).
__declspec(dllexport) int BridgeModel_ConvexHull(const float* points, int count,
                                                 float** outVerts, int* outVcount, int** outFaces, int* outFcount) {
    ClearOutputs(outVerts, outVcount, outFaces, outFcount);
    if (!points || count < 4 || !outVerts || !outVcount || !outFaces || !outFcount) return -1;

    std::vector<manifold::vec3> pts(static_cast<size_t>(count));
    for (int i = 0; i < count; ++i)
        pts[i] = manifold::vec3(points[i * 3 + 0], points[i * 3 + 1], points[i * 3 + 2]);

    Manifold hull = Manifold::Hull(pts);
    if (hull.Status() != Manifold::Error::NoError) return static_cast<int>(hull.Status());
    ToBuffers(hull, outVerts, outVcount, outFaces, outFcount);
    return 0;
}

// op: 0 = union, 1 = difference (A - B), 2 = intersection.
// Returns 0 on success, otherwise a Manifold::Error code (-1 bad arguments, -2 bad op).
__declspec(dllexport) int BridgeModel_Boolean(const float* aVerts, int aVcount, const int* aFaces, int aFcount,
                                              const float* bVerts, int bVcount, const int* bFaces, int bFcount,
                                              int op,
                                              float** outVerts, int* outVcount, int** outFaces, int* outFcount) {
    ClearOutputs(outVerts, outVcount, outFaces, outFcount);
    if (!aVerts || !aFaces || !bVerts || !bFaces || aVcount <= 0 || aFcount <= 0 || bVcount <= 0 || bFcount <= 0 ||
        !outVerts || !outVcount || !outFaces || !outFcount)
        return -1;

    OpType type;
    switch (op) {
        case 0: type = OpType::Add; break;
        case 1: type = OpType::Subtract; break;
        case 2: type = OpType::Intersect; break;
        default: return -2;
    }

    Manifold a = FromBuffers(aVerts, aVcount, aFaces, aFcount);
    if (a.Status() != Manifold::Error::NoError) return static_cast<int>(a.Status());
    Manifold b = FromBuffers(bVerts, bVcount, bFaces, bFcount);
    if (b.Status() != Manifold::Error::NoError) return static_cast<int>(b.Status());

    Manifold result = a.Boolean(b, type);
    if (result.Status() != Manifold::Error::NoError) return static_cast<int>(result.Status());
    ToBuffers(result, outVerts, outVcount, outFaces, outFcount);
    return 0;
}

// Signed volume of a closed mesh (negative means the winding is inside-out). Returns NaN if the
// buffers aren't a valid manifold.
__declspec(dllexport) double BridgeModel_Volume(const float* verts, int vcount, const int* faces, int fcount) {
    if (!verts || !faces || vcount <= 0 || fcount <= 0) return std::numeric_limits<double>::quiet_NaN();
    Manifold m = FromBuffers(verts, vcount, faces, fcount);
    if (m.Status() != Manifold::Error::NoError) return std::numeric_limits<double>::quiet_NaN();
    return m.Volume();
}

}
