// HENGINE Core - loading libHENGINERender and feeding it the scene state HENGINEViewport keeps (read-only exports).
#include "hz_hrender.h"

#include "hz_host.h"
#include "hz_viewport_api.h"

#include <cstdlib>
#include <string>

namespace hz {

namespace {
// mirrors HRender/EditorViewport.h (HR_ABI_VERSION 4)
struct HR_SceneSource {
    int abiVersion;
    int (*GetEntityCount)(void);
    int (*GetEntityId)(int, char*, int);
    int (*GetEntityState)(const char*, float*);
    int (*GetEntityDrawData)(const char*, float*, int);
    void (*GetViewState)(float*);
    int (*GetSelection)(char*, int);
    int (*GetEntityExtra)(const char*, float*);
    int (*GetLightIcon)(int, unsigned char*, int, int*, int*);
    void (*GetOverlayState)(float*);
    void (*GetSkyState)(float*);
    int (*GetSkyNoise)(unsigned char*, int, int*);
    void (*GetShadowState)(float*);
    int (*GetEntityTexture)(const char*, int, unsigned char*, int, int*, int*, unsigned int*);
};
using CreateFn = void* (*)(const HR_SceneSource*, char*, int);
using NativeCreateFn = void* (*)(char*, int);
using RenderFn = int (*)(void*, unsigned char*, int, int);
using NameFn = const char* (*)(void*);
using SetSizeFn = void (*)(int, int);
using SetLightIconFn = void (*)(int, const unsigned char*, int, int);
using SetIntFn = void (*)(int);
using SetViewFn = void (*)(const float*, float, float, float, float, float);
using LoadPathFn = int (*)(const char*, char*, int);

enum class State { Untried, Off, On };
State g_state = State::Untried;
bool g_nativeMode = false;
LibHandle g_lib = nullptr;
void* g_hr = nullptr;
NativeCreateFn g_nativeCreate = nullptr;
RenderFn g_render = nullptr;
NameFn g_lastError = nullptr;
NameFn g_deviceName = nullptr;
SetSizeFn g_setSize = nullptr;
SetLightIconFn g_setLightIcon = nullptr;
SetIntFn g_setShowGrid = nullptr;
SetIntFn g_setRenderMode = nullptr;
SetViewFn g_setView = nullptr;
LoadPathFn g_loadHzProj = nullptr;
LoadPathFn g_compileHsl = nullptr;
int g_lastPath = -1;  // 1 HRENDER, 0 HENGINEViewport: logged when it changes

bool LoadRenderLib() {
    if (g_lib) return true;
    std::string path = ExeDirUtf8() + "/libHENGINERender" + SharedLibExt();
    std::string err;
    g_lib = OpenLib(path, &err);
    if (!g_lib) { EmitLog("[HRENDER] " + path + " could not be loaded (" + err + ") - using HENGINEViewport"); return false; }
    g_nativeCreate = reinterpret_cast<NativeCreateFn>(FindSym(g_lib, "HR_NativeCreate"));
    g_render = reinterpret_cast<RenderFn>(FindSym(g_lib, "HR_Render"));
    g_lastError = reinterpret_cast<NameFn>(FindSym(g_lib, "HR_LastError"));
    g_deviceName = reinterpret_cast<NameFn>(FindSym(g_lib, "HR_DeviceName"));
    g_setSize = reinterpret_cast<SetSizeFn>(FindSym(g_lib, "HR_NativeSetSize"));
    g_setLightIcon = reinterpret_cast<SetLightIconFn>(FindSym(g_lib, "HR_NativeSetLightIcon"));
    g_setShowGrid = reinterpret_cast<SetIntFn>(FindSym(g_lib, "HR_NativeSetShowGrid"));
    g_setRenderMode = reinterpret_cast<SetIntFn>(FindSym(g_lib, "HR_NativeSetRenderMode"));
    g_setView = reinterpret_cast<SetViewFn>(FindSym(g_lib, "HR_NativeSetView"));
    g_loadHzProj = reinterpret_cast<LoadPathFn>(FindSym(g_lib, "HR_NativeLoadHzProj"));
    g_compileHsl = reinterpret_cast<LoadPathFn>(FindSym(g_lib, "HR_NativeCompileHsl"));
    return g_render && g_lastError && g_deviceName;
}

bool Start() {
    // E5: native mode creates HR_NativeCreate on the render thread without ever loading HENGINEViewport.
    if (g_nativeMode) {
        if (!g_nativeCreate) return false;
        char buf[1024] = {};
        g_hr = g_nativeCreate(buf, sizeof buf);
        if (!g_hr) { EmitLog(std::string("[HRENDER] native start failed: ") + buf); return false; }
        EmitLog(std::string("[HRENDER] native HENGINE renderer active on ") + g_deviceName(g_hr) + " (legacy HENGINEViewport not loaded)");
        return true;
    }
    const char* want = std::getenv("HENGINE_RENDERER");
    if (want && std::string(want) == "legacy") return false;
    if (!LoadRenderLib()) return false;
    auto create = reinterpret_cast<CreateFn>(FindSym(g_lib, "HR_Create"));
    if (!create) { EmitLog("[HRENDER] libHENGINERender is missing HR_Create - using HENGINEViewport"); return false; }
    if (!g_vp.GetEntityState || !g_vp.GetEntityDrawData || !g_vp.GetViewState || !g_vp.GetEntityExtra || !g_vp.GetLightIcon || !g_vp.GetOverlayState ||
        !g_vp.GetSkyState || !g_vp.GetSkyNoise || !g_vp.GetShadowState || !g_vp.GetEntityTexture) {
        EmitLog("[HRENDER] HENGINEViewport has no read-only state exports (rebuild it) - using HENGINEViewport");
        return false;
    }
    HR_SceneSource src{4, g_vp.GetEntityCount, g_vp.GetEntityId, g_vp.GetEntityState, g_vp.GetEntityDrawData, g_vp.GetViewState, g_vp.GetSelection,
                       g_vp.GetEntityExtra, g_vp.GetLightIcon, g_vp.GetOverlayState, g_vp.GetSkyState, g_vp.GetSkyNoise,
                       g_vp.GetShadowState, g_vp.GetEntityTexture};
    char buf[1024] = {};
    g_hr = create(&src, buf, sizeof buf);
    if (!g_hr) { EmitLog(std::string("[HRENDER] could not start: ") + buf + " - using HENGINEViewport"); return false; }
    EmitLog(std::string("[HRENDER] HENGINE renderer active on ") + g_deviceName(g_hr) + " (falls back to HENGINEViewport for modes it does not draw yet)");
    return true;
}
}  // namespace

bool HrStartNative(int width, int height) {
    // Native mode never loads HENGINEViewport. It handles editing data but does not yet draw the Edit Mode, Sculpt,
    // weight paint, weather or particle visuals, so it stays opt-in; the default hybrid mode draws them.
    const char* want = std::getenv("HENGINE_RENDERER");
    if (!want || std::string(want) != "native") return false;
    if (!LoadRenderLib() || !g_nativeCreate) return false;
    g_nativeMode = true;
    if (g_setSize) g_setSize(width, height);
    BindNativeViewportApi(g_lib);  // all Editor commands now drive libHENGINERender's native scene
    return true;
}

bool HrNativeActive() { return g_nativeMode; }
void HrNativeResize(int width, int height) { if (g_nativeMode && g_setSize) g_setSize(width, height); }
void HrNativeSetLightIcon(int kind, const unsigned char* rgba, int w, int h) { if (g_setLightIcon) g_setLightIcon(kind, rgba, w, h); }
void HrNativeSetShowGrid(bool on) { if (g_setShowGrid) g_setShowGrid(on ? 1 : 0); }
void HrNativeSetRenderMode(int mode) { if (g_setRenderMode) g_setRenderMode(mode); }
void HrNativeSetView(const float* cam7, float fov, float lightIntensity, float lensMm, float clipStart, float clipEnd) {
    if (g_setView) g_setView(cam7, fov, lightIntensity, lensMm, clipStart, clipEnd);
}

bool HrNativeLoadHzProj(const std::string& path, std::string& err) {
    if (!g_loadHzProj) { err = "HR_NativeLoadHzProj unavailable"; return false; }
    char buf[1024] = {};
    int ok = g_loadHzProj(path.c_str(), buf, sizeof buf);
    if (!ok) err = buf;
    return ok == 1;
}

bool HrNativeCompileHsl(const std::string& hsl, std::string& err) {
    if (!g_compileHsl) { err = "HR_NativeCompileHsl unavailable"; return false; }
    char buf[2048] = {};
    int ok = g_compileHsl(hsl.c_str(), buf, sizeof buf);
    if (!ok) err = buf;
    return ok == 1;
}

bool HrRenderOffscreen(uint8_t* rgba, int width, int height) {
    if (g_state == State::Untried) g_state = Start() ? State::On : State::Off;
    if (g_state != State::On) return false;
    bool drew = g_render(g_hr, rgba, width, height) == 1;
    int path = drew ? 1 : 0;
    if (path != g_lastPath) {
        g_lastPath = path;
        const char* why = g_lastError(g_hr);
        EmitLog(drew ? "[HRENDER] viewport drawn by HENGINE"
                     : std::string("[HRENDER] viewport drawn by HENGINEViewport (") + (why && *why ? why : "a mode HENGINE does not draw yet") + ")");
    }
    return drew;
}

}  // namespace hz
