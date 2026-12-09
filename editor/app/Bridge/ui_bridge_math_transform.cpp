#include <cstdint>

extern "C" {
    __declspec(dllexport) void BridgeMath_Mat4ToArray(const float* mat4_ptr, float* out_array_16);
    __declspec(dllexport) void BridgeMath_ImathToGlm(const void* imath_m44f, float* out_glm_mat4);
    __declspec(dllexport) int BridgeMath_ConvexHull(float* points, int count, float* out_verts);
    __declspec(dllexport) void* BridgeMath_Boolean(void* meshA, void* meshB, int op);
    __declspec(dllexport) int BridgeMath_DracoCompress(float* verts, int vCount, uint8_t* out_buf);
    __declspec(dllexport) void BridgeMath_Subdivide(void* mesh_handle, int level, float** out_verts, int* out_vcount);
}

namespace hengine::app::ui::bridge {
    void BridgeMath_Mat4ToArray(const float* mat4_ptr, float* out_array_16) {
        for(int i=0; i<16; ++i) out_array_16[i] = mat4_ptr[i];
    }
    void BridgeMath_ImathToGlm(const void* imath_m44f, float* out_glm_mat4) {
        const float* imath = static_cast<const float*>(imath_m44f);
        for(int i=0; i<16; ++i) out_glm_mat4[i] = imath[i];
    }
    int BridgeMath_ConvexHull(float* points, int count, float* out_verts) {
        return 0;
    }
    void* BridgeMath_Boolean(void* meshA, void* meshB, int op) {
        return nullptr;
    }
    int BridgeMath_DracoCompress(float* verts, int vCount, uint8_t* out_buf) {
        return 0;
    }
    void BridgeMath_Subdivide(void* mesh_handle, int level, float** out_verts, int* out_vcount) {
        *out_vcount = 0;
    }
}

void BridgeMath_Mat4ToArray(const float* mat4_ptr, float* out_array_16) { hengine::app::ui::bridge::BridgeMath_Mat4ToArray(mat4_ptr, out_array_16); }
void BridgeMath_ImathToGlm(const void* imath_m44f, float* out_glm_mat4) { hengine::app::ui::bridge::BridgeMath_ImathToGlm(imath_m44f, out_glm_mat4); }
int BridgeMath_ConvexHull(float* points, int count, float* out_verts) { return hengine::app::ui::bridge::BridgeMath_ConvexHull(points, count, out_verts); }
void* BridgeMath_Boolean(void* meshA, void* meshB, int op) { return hengine::app::ui::bridge::BridgeMath_Boolean(meshA, meshB, op); }
int BridgeMath_DracoCompress(float* verts, int vCount, uint8_t* out_buf) { return hengine::app::ui::bridge::BridgeMath_DracoCompress(verts, vCount, out_buf); }
void BridgeMath_Subdivide(void* mesh_handle, int level, float** out_verts, int* out_vcount) { hengine::app::ui::bridge::BridgeMath_Subdivide(mesh_handle, level, out_verts, out_vcount); }
