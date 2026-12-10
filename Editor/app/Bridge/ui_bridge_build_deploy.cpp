#include <cstdint>

extern "C" {
    __declspec(dllexport) void BridgeBuild_InitPlatform(const char* target_os, const char* arch);
    __declspec(dllexport) int BridgeBuild_PackageEngineFiles(const char* dest_path);
    __declspec(dllexport) bool BridgeBuild_DeployToDevice(const char* device_ip);
    __declspec(dllexport) int BridgeBuild_RunCMake(const char* source_dir, const char* build_dir);
}

namespace hengine::app::ui::bridge {
    void BridgeBuild_InitPlatform(const char* target_os, const char* arch) {}
    int BridgeBuild_PackageEngineFiles(const char* dest_path) { return 0; }
    bool BridgeBuild_DeployToDevice(const char* device_ip) { return true; }
    int BridgeBuild_RunCMake(const char* source_dir, const char* build_dir) { return 0; }
}

void BridgeBuild_InitPlatform(const char* target_os, const char* arch) { hengine::app::ui::bridge::BridgeBuild_InitPlatform(target_os, arch); }
int BridgeBuild_PackageEngineFiles(const char* dest_path) { return hengine::app::ui::bridge::BridgeBuild_PackageEngineFiles(dest_path); }
bool BridgeBuild_DeployToDevice(const char* device_ip) { return hengine::app::ui::bridge::BridgeBuild_DeployToDevice(device_ip); }
int BridgeBuild_RunCMake(const char* source_dir, const char* build_dir) { return hengine::app::ui::bridge::BridgeBuild_RunCMake(source_dir, build_dir); }
