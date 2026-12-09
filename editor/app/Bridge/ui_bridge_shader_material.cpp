#include <cstdint>

extern "C" {
    __declspec(dllexport) void* BridgeShader_MaterialXLoad(const char* path);
    __declspec(dllexport) int BridgeShader_MaterialXGetNodes(void* doc, char** out_names, char** out_types, int max);
    __declspec(dllexport) bool BridgeShader_GlslangCompile(const char* glsl_src, int stage, uint8_t* out_spirv, int* out_size);
    __declspec(dllexport) bool BridgeShader_OslCompile(const char* osl_src, char* out_errors, int max_err_len);
    __declspec(dllexport) bool BridgeShader_SpirvCrossDecompile(uint8_t* spirv, int size, int target_lang, char* out_src, int max_len);
    __declspec(dllexport) bool BridgeShader_ShadercCompile(const char* glsl, const char* entry, int stage, uint8_t* out_spv, int* out_size);
    __declspec(dllexport) bool BridgeShader_SlangCompile(const char* slang_src, char* out_errors, uint8_t* out_spirv, int* out_spirv_size);
    __declspec(dllexport) bool BridgeShader_SpirvToolsValidate(uint8_t* spirv, int size, char* out_diag, int max_diag);
}

namespace hengine::app::ui::bridge {
    void* BridgeShader_MaterialXLoad(const char* path) { return nullptr; }
    int BridgeShader_MaterialXGetNodes(void* doc, char** out_names, char** out_types, int max) { return 0; }
    bool BridgeShader_GlslangCompile(const char* glsl_src, int stage, uint8_t* out_spirv, int* out_size) { return true; }
    bool BridgeShader_OslCompile(const char* osl_src, char* out_errors, int max_err_len) { return true; }
    bool BridgeShader_SpirvCrossDecompile(uint8_t* spirv, int size, int target_lang, char* out_src, int max_len) { return true; }
    bool BridgeShader_ShadercCompile(const char* glsl, const char* entry, int stage, uint8_t* out_spv, int* out_size) { return true; }
    bool BridgeShader_SlangCompile(const char* slang_src, char* out_errors, uint8_t* out_spirv, int* out_spirv_size) { return true; }
    bool BridgeShader_SpirvToolsValidate(uint8_t* spirv, int size, char* out_diag, int max_diag) { return true; }
}

void* BridgeShader_MaterialXLoad(const char* path) { return hengine::app::ui::bridge::BridgeShader_MaterialXLoad(path); }
int BridgeShader_MaterialXGetNodes(void* doc, char** out_names, char** out_types, int max) { return hengine::app::ui::bridge::BridgeShader_MaterialXGetNodes(doc, out_names, out_types, max); }
bool BridgeShader_GlslangCompile(const char* glsl_src, int stage, uint8_t* out_spirv, int* out_size) { return hengine::app::ui::bridge::BridgeShader_GlslangCompile(glsl_src, stage, out_spirv, out_size); }
bool BridgeShader_OslCompile(const char* osl_src, char* out_errors, int max_err_len) { return hengine::app::ui::bridge::BridgeShader_OslCompile(osl_src, out_errors, max_err_len); }
bool BridgeShader_SpirvCrossDecompile(uint8_t* spirv, int size, int target_lang, char* out_src, int max_len) { return hengine::app::ui::bridge::BridgeShader_SpirvCrossDecompile(spirv, size, target_lang, out_src, max_len); }
bool BridgeShader_ShadercCompile(const char* glsl, const char* entry, int stage, uint8_t* out_spv, int* out_size) { return hengine::app::ui::bridge::BridgeShader_ShadercCompile(glsl, entry, stage, out_spv, out_size); }
bool BridgeShader_SlangCompile(const char* slang_src, char* out_errors, uint8_t* out_spirv, int* out_spirv_size) { return hengine::app::ui::bridge::BridgeShader_SlangCompile(slang_src, out_errors, out_spirv, out_spirv_size); }
bool BridgeShader_SpirvToolsValidate(uint8_t* spirv, int size, char* out_diag, int max_diag) { return hengine::app::ui::bridge::BridgeShader_SpirvToolsValidate(spirv, size, out_diag, max_diag); }
