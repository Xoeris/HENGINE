#include <cstdint>

extern "C" {
    __declspec(dllexport) int BridgeVfx_LoadVdb(const char* path, void** out_handle);
    __declspec(dllexport) void BridgeVfx_GetVdbMeta(void* handle, int grid_idx, char* out_name, float* out_bbox_min, float* out_bbox_max);
    __declspec(dllexport) bool BridgeVfx_DecodeFrame(void* ffmpeg_ctx, uint8_t* out_bgra, int width, int height);
    __declspec(dllexport) void* BridgeVfx_OpenVideo(const char* path, int* out_w, int* out_h, double* out_fps, int* out_total_frames);
    __declspec(dllexport) bool BridgeVfx_ReadImage(const char* path, float* out_rgba, int* out_w, int* out_h, int* out_channels);
    __declspec(dllexport) bool BridgeVfx_VipsOp(const char* op_name, float* in_buf, int w, int h, float* param, int param_count, float* out_buf);
    __declspec(dllexport) int BridgeVfx_GetOcioColorSpaces(void* ocio_cfg, char** out_names, int max_count);
    __declspec(dllexport) void BridgeVfx_ApplyOcio(void* ocio_cfg, const char* src_space, const char* dst_space, float* buf, int pixel_count);
    __declspec(dllexport) void BridgeVfx_EffekseerFrame(void* efk_handle, float dt, uint8_t* out_rgba, int w, int h);
    __declspec(dllexport) bool BridgeVfx_DecodeRaw(const char* path, float* out_rgb, int* out_w, int* out_h);
}

namespace hengine::app::ui::bridge {
    int BridgeVfx_LoadVdb(const char* path, void** out_handle) { *out_handle = nullptr; return 0; }
    void BridgeVfx_GetVdbMeta(void* handle, int grid_idx, char* out_name, float* out_bbox_min, float* out_bbox_max) {}
    bool BridgeVfx_DecodeFrame(void* ffmpeg_ctx, uint8_t* out_bgra, int width, int height) { return true; }
    void* BridgeVfx_OpenVideo(const char* path, int* out_w, int* out_h, double* out_fps, int* out_total_frames) { return nullptr; }
    bool BridgeVfx_ReadImage(const char* path, float* out_rgba, int* out_w, int* out_h, int* out_channels) { return true; }
    bool BridgeVfx_VipsOp(const char* op_name, float* in_buf, int w, int h, float* param, int param_count, float* out_buf) { return true; }
    int BridgeVfx_GetOcioColorSpaces(void* ocio_cfg, char** out_names, int max_count) { return 0; }
    void BridgeVfx_ApplyOcio(void* ocio_cfg, const char* src_space, const char* dst_space, float* buf, int pixel_count) {}
    void BridgeVfx_EffekseerFrame(void* efk_handle, float dt, uint8_t* out_rgba, int w, int h) {}
    bool BridgeVfx_DecodeRaw(const char* path, float* out_rgb, int* out_w, int* out_h) { return true; }
}

int BridgeVfx_LoadVdb(const char* path, void** out_handle) { return hengine::app::ui::bridge::BridgeVfx_LoadVdb(path, out_handle); }
void BridgeVfx_GetVdbMeta(void* handle, int grid_idx, char* out_name, float* out_bbox_min, float* out_bbox_max) { hengine::app::ui::bridge::BridgeVfx_GetVdbMeta(handle, grid_idx, out_name, out_bbox_min, out_bbox_max); }
bool BridgeVfx_DecodeFrame(void* ffmpeg_ctx, uint8_t* out_bgra, int width, int height) { return hengine::app::ui::bridge::BridgeVfx_DecodeFrame(ffmpeg_ctx, out_bgra, width, height); }
void* BridgeVfx_OpenVideo(const char* path, int* out_w, int* out_h, double* out_fps, int* out_total_frames) { return hengine::app::ui::bridge::BridgeVfx_OpenVideo(path, out_w, out_h, out_fps, out_total_frames); }
bool BridgeVfx_ReadImage(const char* path, float* out_rgba, int* out_w, int* out_h, int* out_channels) { return hengine::app::ui::bridge::BridgeVfx_ReadImage(path, out_rgba, out_w, out_h, out_channels); }
bool BridgeVfx_VipsOp(const char* op_name, float* in_buf, int w, int h, float* param, int param_count, float* out_buf) { return hengine::app::ui::bridge::BridgeVfx_VipsOp(op_name, in_buf, w, h, param, param_count, out_buf); }
int BridgeVfx_GetOcioColorSpaces(void* ocio_cfg, char** out_names, int max_count) { return hengine::app::ui::bridge::BridgeVfx_GetOcioColorSpaces(ocio_cfg, out_names, max_count); }
void BridgeVfx_ApplyOcio(void* ocio_cfg, const char* src_space, const char* dst_space, float* buf, int pixel_count) { hengine::app::ui::bridge::BridgeVfx_ApplyOcio(ocio_cfg, src_space, dst_space, buf, pixel_count); }
void BridgeVfx_EffekseerFrame(void* efk_handle, float dt, uint8_t* out_rgba, int w, int h) { hengine::app::ui::bridge::BridgeVfx_EffekseerFrame(efk_handle, dt, out_rgba, w, h); }
bool BridgeVfx_DecodeRaw(const char* path, float* out_rgb, int* out_w, int* out_h) { return hengine::app::ui::bridge::BridgeVfx_DecodeRaw(path, out_rgb, out_w, out_h); }
