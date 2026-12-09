#include <cstdint>

extern "C" {
    __declspec(dllexport) void* BridgeAnim_LoadUsdStage(const char* path);
    __declspec(dllexport) void BridgeAnim_SampleOzz(void* anim_handle, float time, float* out_matrices, int joint_count);
    __declspec(dllexport) int BridgeAnim_LoadAlembic(const char* path, void** out_handle);
    __declspec(dllexport) void BridgeAnim_GetAlembicFrame(void* handle, int frame, float* out_verts, int* out_count);
    __declspec(dllexport) char* BridgeAnim_SerializeOtio(void* timeline_handle);
    __declspec(dllexport) int BridgeAnim_LoadBvh(const char* path, void** out_handle);
    __declspec(dllexport) void BridgeAnim_SampleBvh(void* handle, int frame, int joint, float* out_mat4);
    __declspec(dllexport) int BridgeAnim_GetField3DFrame(void* handle, int frame, float* out_data);
}

namespace hengine::app::ui::bridge {
    void* BridgeAnim_LoadUsdStage(const char* path) { return nullptr; }
    void BridgeAnim_SampleOzz(void* anim_handle, float time, float* out_matrices, int joint_count) {}
    int BridgeAnim_LoadAlembic(const char* path, void** out_handle) { *out_handle = nullptr; return 0; }
    void BridgeAnim_GetAlembicFrame(void* handle, int frame, float* out_verts, int* out_count) { *out_count = 0; }
    char* BridgeAnim_SerializeOtio(void* timeline_handle) { return nullptr; }
    int BridgeAnim_LoadBvh(const char* path, void** out_handle) { *out_handle = nullptr; return 0; }
    void BridgeAnim_SampleBvh(void* handle, int frame, int joint, float* out_mat4) {}
    int BridgeAnim_GetField3DFrame(void* handle, int frame, float* out_data) { return 0; }
}

void* BridgeAnim_LoadUsdStage(const char* path) { return hengine::app::ui::bridge::BridgeAnim_LoadUsdStage(path); }
void BridgeAnim_SampleOzz(void* anim_handle, float time, float* out_matrices, int joint_count) { hengine::app::ui::bridge::BridgeAnim_SampleOzz(anim_handle, time, out_matrices, joint_count); }
int BridgeAnim_LoadAlembic(const char* path, void** out_handle) { return hengine::app::ui::bridge::BridgeAnim_LoadAlembic(path, out_handle); }
void BridgeAnim_GetAlembicFrame(void* handle, int frame, float* out_verts, int* out_count) { hengine::app::ui::bridge::BridgeAnim_GetAlembicFrame(handle, frame, out_verts, out_count); }
char* BridgeAnim_SerializeOtio(void* timeline_handle) { return hengine::app::ui::bridge::BridgeAnim_SerializeOtio(timeline_handle); }
int BridgeAnim_LoadBvh(const char* path, void** out_handle) { return hengine::app::ui::bridge::BridgeAnim_LoadBvh(path, out_handle); }
void BridgeAnim_SampleBvh(void* handle, int frame, int joint, float* out_mat4) { hengine::app::ui::bridge::BridgeAnim_SampleBvh(handle, frame, joint, out_mat4); }
int BridgeAnim_GetField3DFrame(void* handle, int frame, float* out_data) { return hengine::app::ui::bridge::BridgeAnim_GetField3DFrame(handle, frame, out_data); }
