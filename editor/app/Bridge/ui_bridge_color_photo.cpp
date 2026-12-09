#include <cstdint>

extern "C" {
    __declspec(dllexport) void* BridgeColor_OcioLoadConfig(const char* path);
    __declspec(dllexport) int BridgeColor_OcioGetSpaces(void* cfg, char** out_names, int max);
    __declspec(dllexport) void BridgeColor_OcioTransform(void* cfg, const char* src, const char* dst, float* rgba_buf, int pixel_count);
    __declspec(dllexport) void BridgeColor_ApplyLut(const char* lut_path, float* rgba_buf, int pixel_count);
    __declspec(dllexport) bool BridgeColor_OiioRead(const char* path, float* out_rgba, int* out_w, int* out_h);
    __declspec(dllexport) bool BridgeColor_OiioWrite(const char* path, float* rgba, int w, int h, const char* fmt);
    __declspec(dllexport) bool BridgeColor_LibRawDecode(const char* path, float* out_rgb, int* out_w, int* out_h);
    __declspec(dllexport) void BridgeColor_LibRawGetMeta(const char* path, float* out_iso, float* out_shutter, float* out_wb_r, float* out_wb_b);
    __declspec(dllexport) int BridgeColor_LcmsGetProfiles(char** out_names, int max);
    __declspec(dllexport) void BridgeColor_CtlApply(const char* ctl_path, float* rgba_buf, int pixel_count);
    __declspec(dllexport) bool BridgeColor_WebpEncode(uint8_t* rgba, int w, int h, float quality, uint8_t* out_buf, int* out_size);
}

namespace hengine::app::ui::bridge {
    void* BridgeColor_OcioLoadConfig(const char* path) { return nullptr; }
    int BridgeColor_OcioGetSpaces(void* cfg, char** out_names, int max) { return 0; }
    void BridgeColor_OcioTransform(void* cfg, const char* src, const char* dst, float* rgba_buf, int pixel_count) {}
    void BridgeColor_ApplyLut(const char* lut_path, float* rgba_buf, int pixel_count) {}
    bool BridgeColor_OiioRead(const char* path, float* out_rgba, int* out_w, int* out_h) { return true; }
    bool BridgeColor_OiioWrite(const char* path, float* rgba, int w, int h, const char* fmt) { return true; }
    bool BridgeColor_LibRawDecode(const char* path, float* out_rgb, int* out_w, int* out_h) { return true; }
    void BridgeColor_LibRawGetMeta(const char* path, float* out_iso, float* out_shutter, float* out_wb_r, float* out_wb_b) {}
    int BridgeColor_LcmsGetProfiles(char** out_names, int max) { return 0; }
    void BridgeColor_CtlApply(const char* ctl_path, float* rgba_buf, int pixel_count) {}
    bool BridgeColor_WebpEncode(uint8_t* rgba, int w, int h, float quality, uint8_t* out_buf, int* out_size) { return true; }
}

void* BridgeColor_OcioLoadConfig(const char* path) { return hengine::app::ui::bridge::BridgeColor_OcioLoadConfig(path); }
int BridgeColor_OcioGetSpaces(void* cfg, char** out_names, int max) { return hengine::app::ui::bridge::BridgeColor_OcioGetSpaces(cfg, out_names, max); }
void BridgeColor_OcioTransform(void* cfg, const char* src, const char* dst, float* rgba_buf, int pixel_count) { hengine::app::ui::bridge::BridgeColor_OcioTransform(cfg, src, dst, rgba_buf, pixel_count); }
void BridgeColor_ApplyLut(const char* lut_path, float* rgba_buf, int pixel_count) { hengine::app::ui::bridge::BridgeColor_ApplyLut(lut_path, rgba_buf, pixel_count); }
bool BridgeColor_OiioRead(const char* path, float* out_rgba, int* out_w, int* out_h) { return hengine::app::ui::bridge::BridgeColor_OiioRead(path, out_rgba, out_w, out_h); }
bool BridgeColor_OiioWrite(const char* path, float* rgba, int w, int h, const char* fmt) { return hengine::app::ui::bridge::BridgeColor_OiioWrite(path, rgba, w, h, fmt); }
bool BridgeColor_LibRawDecode(const char* path, float* out_rgb, int* out_w, int* out_h) { return hengine::app::ui::bridge::BridgeColor_LibRawDecode(path, out_rgb, out_w, out_h); }
void BridgeColor_LibRawGetMeta(const char* path, float* out_iso, float* out_shutter, float* out_wb_r, float* out_wb_b) { hengine::app::ui::bridge::BridgeColor_LibRawGetMeta(path, out_iso, out_shutter, out_wb_r, out_wb_b); }
int BridgeColor_LcmsGetProfiles(char** out_names, int max) { return hengine::app::ui::bridge::BridgeColor_LcmsGetProfiles(out_names, max); }
void BridgeColor_CtlApply(const char* ctl_path, float* rgba_buf, int pixel_count) { hengine::app::ui::bridge::BridgeColor_CtlApply(ctl_path, rgba_buf, pixel_count); }
bool BridgeColor_WebpEncode(uint8_t* rgba, int w, int h, float quality, uint8_t* out_buf, int* out_size) { return hengine::app::ui::bridge::BridgeColor_WebpEncode(rgba, w, h, quality, out_buf, out_size); }
