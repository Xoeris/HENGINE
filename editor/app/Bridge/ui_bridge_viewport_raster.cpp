#include <cstdint>
#include <iostream>

extern "C" __declspec(dllexport) bool BridgeViewport_InitBgfx(void* hwnd, int width, int height);
extern "C" __declspec(dllexport) void BridgeViewport_RenderFrame(float deltaTime);
extern "C" __declspec(dllexport) void BridgeViewport_Resize(int width, int height);
extern "C" __declspec(dllexport) void BridgeViewport_ImGuiBeginFrame();
extern "C" __declspec(dllexport) void BridgeViewport_ImGuiEndFrame();
extern "C" __declspec(dllexport) uint32_t BridgeViewport_LoadTexture(const char* path);
extern "C" __declspec(dllexport) void BridgeViewport_Shutdown();

namespace hengine::app::ui::bridge {
    bool BridgeViewport_InitBgfx(void* hwnd, int width, int height) {
        return true;
    }
    void BridgeViewport_RenderFrame(float deltaTime) {
    }
    void BridgeViewport_Resize(int width, int height) {
    }
    void BridgeViewport_ImGuiBeginFrame() {
    }
    void BridgeViewport_ImGuiEndFrame() {
    }
    uint32_t BridgeViewport_LoadTexture(const char* path) {
        return 1;
    }
    void BridgeViewport_Shutdown() {
    }
}

// C Exports
bool BridgeViewport_InitBgfx(void* hwnd, int width, int height) { return hengine::app::ui::bridge::BridgeViewport_InitBgfx(hwnd, width, height); }
void BridgeViewport_RenderFrame(float deltaTime) { hengine::app::ui::bridge::BridgeViewport_RenderFrame(deltaTime); }
void BridgeViewport_Resize(int width, int height) { hengine::app::ui::bridge::BridgeViewport_Resize(width, height); }
void BridgeViewport_ImGuiBeginFrame() { hengine::app::ui::bridge::BridgeViewport_ImGuiBeginFrame(); }
void BridgeViewport_ImGuiEndFrame() { hengine::app::ui::bridge::BridgeViewport_ImGuiEndFrame(); }
uint32_t BridgeViewport_LoadTexture(const char* path) { return hengine::app::ui::bridge::BridgeViewport_LoadTexture(path); }
void BridgeViewport_Shutdown() { hengine::app::ui::bridge::BridgeViewport_Shutdown(); }
