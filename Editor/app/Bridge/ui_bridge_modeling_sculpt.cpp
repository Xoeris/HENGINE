#include <cstdint>

extern "C" {
    __declspec(dllexport) void* BridgeModel_OpenMeshLoad(const char* path);
    __declspec(dllexport) int BridgeModel_OpenMeshGetVerts(void* handle, float* out_verts);
    __declspec(dllexport) void BridgeModel_OpenMeshExtrude(void* handle, int* face_ids, int count, float distance);
    __declspec(dllexport) void* BridgeModel_ManifoldBoolean(void* meshA, void* meshB, int op);
    __declspec(dllexport) int BridgeModel_ManifoldGetVerts(void* handle, float* out_verts, int* out_faces);
    __declspec(dllexport) void BridgeModel_LibiglSmooth(float* verts, int vcount, int* faces, int fcount, int iterations);
    __declspec(dllexport) int BridgeModel_CgalConvexHull(float* pts, int count, float* out_verts, int* out_faces);
    __declspec(dllexport) void* BridgeModel_TetWild(float* verts, int vcount, int* faces, int fcount);
    __declspec(dllexport) void BridgeModel_OpenSubdivLevel(void* mesh, int level, float** out_verts, int* out_count);
    __declspec(dllexport) int BridgeModel_AssimpLoad(const char* path, float* out_verts, int* out_faces, int max_verts);
    __declspec(dllexport) void BridgeModel_QuadriFlow(float* verts, int vcount, int* faces, int fcount, float* out_verts, int* out_quads);
}

namespace hengine::app::ui::bridge {
    void* BridgeModel_OpenMeshLoad(const char* path) { return nullptr; }
    int BridgeModel_OpenMeshGetVerts(void* handle, float* out_verts) { return 0; }
    void BridgeModel_OpenMeshExtrude(void* handle, int* face_ids, int count, float distance) {}
    void* BridgeModel_ManifoldBoolean(void* meshA, void* meshB, int op) { return nullptr; }
    int BridgeModel_ManifoldGetVerts(void* handle, float* out_verts, int* out_faces) { return 0; }
    void BridgeModel_LibiglSmooth(float* verts, int vcount, int* faces, int fcount, int iterations) {}
    int BridgeModel_CgalConvexHull(float* pts, int count, float* out_verts, int* out_faces) { return 0; }
    void* BridgeModel_TetWild(float* verts, int vcount, int* faces, int fcount) { return nullptr; }
    void BridgeModel_OpenSubdivLevel(void* mesh, int level, float** out_verts, int* out_count) {}
    int BridgeModel_AssimpLoad(const char* path, float* out_verts, int* out_faces, int max_verts) { return 0; }
    void BridgeModel_QuadriFlow(float* verts, int vcount, int* faces, int fcount, float* out_verts, int* out_quads) {}
}

void* BridgeModel_OpenMeshLoad(const char* path) { return hengine::app::ui::bridge::BridgeModel_OpenMeshLoad(path); }
int BridgeModel_OpenMeshGetVerts(void* handle, float* out_verts) { return hengine::app::ui::bridge::BridgeModel_OpenMeshGetVerts(handle, out_verts); }
void BridgeModel_OpenMeshExtrude(void* handle, int* face_ids, int count, float distance) { hengine::app::ui::bridge::BridgeModel_OpenMeshExtrude(handle, face_ids, count, distance); }
void* BridgeModel_ManifoldBoolean(void* meshA, void* meshB, int op) { return hengine::app::ui::bridge::BridgeModel_ManifoldBoolean(meshA, meshB, op); }
int BridgeModel_ManifoldGetVerts(void* handle, float* out_verts, int* out_faces) { return hengine::app::ui::bridge::BridgeModel_ManifoldGetVerts(handle, out_verts, out_faces); }
void BridgeModel_LibiglSmooth(float* verts, int vcount, int* faces, int fcount, int iterations) { hengine::app::ui::bridge::BridgeModel_LibiglSmooth(verts, vcount, faces, fcount, iterations); }
int BridgeModel_CgalConvexHull(float* pts, int count, float* out_verts, int* out_faces) { return hengine::app::ui::bridge::BridgeModel_CgalConvexHull(pts, count, out_verts, out_faces); }
void* BridgeModel_TetWild(float* verts, int vcount, int* faces, int fcount) { return hengine::app::ui::bridge::BridgeModel_TetWild(verts, vcount, faces, fcount); }
void BridgeModel_OpenSubdivLevel(void* mesh, int level, float** out_verts, int* out_count) { hengine::app::ui::bridge::BridgeModel_OpenSubdivLevel(mesh, level, out_verts, out_count); }
int BridgeModel_AssimpLoad(const char* path, float* out_verts, int* out_faces, int max_verts) { return hengine::app::ui::bridge::BridgeModel_AssimpLoad(path, out_verts, out_faces, max_verts); }
void BridgeModel_QuadriFlow(float* verts, int vcount, int* faces, int fcount, float* out_verts, int* out_quads) { hengine::app::ui::bridge::BridgeModel_QuadriFlow(verts, vcount, faces, fcount, out_verts, out_quads); }
