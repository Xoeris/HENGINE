// HENGINE Core - the command loop (stdin) and the handlers of the editor's "ipc_*" commands.
//
// Each handler mirrors what scripts/__boot__.py did for the same command, so the editor sees the same behaviour. Commands not
// ported yet are reported once each in the Console (and otherwise ignored), which is what keeps this host opt-in for now.
#include "hz_ipc.h"
#include "hz_host.h"
#include "hz_hrender.h"
#include "hz_input.h"
#include "hz_viewport_api.h"

#include <chrono>
#include <cstdio>
#include <functional>
#include <iostream>
#include <mutex>
#include <set>
#include <string>
#include <thread>
#include <unordered_map>

namespace hz {

using hzjson::Value;

// ── render device report: the GPU starts on the render thread, so the device really used is read back a moment later ──
static std::mutex g_devMutex;
static std::string g_devEngine = "aetheris";
static std::chrono::steady_clock::time_point g_devAt{};
static bool g_devPending = false;

static void ScheduleDeviceReport() {
    std::lock_guard<std::mutex> lock(g_devMutex);
    g_devAt = std::chrono::steady_clock::now() + std::chrono::seconds(1);
    g_devPending = true;
}

static void DeviceReportPoll() {
    std::string engine;
    {
        std::lock_guard<std::mutex> lock(g_devMutex);
        if (!g_devPending || std::chrono::steady_clock::now() < g_devAt) return;
        g_devPending = false;
        engine = g_devEngine;
    }
    bool volcane = engine == "volcane";
    auto fn = volcane ? g_vp.Get<int (*)(char*, int)>("Volcane_Viewport_GetRenderDevice") : g_vp.GetRenderDevice;
    if (!fn) return;
    char buf[512] = {};
    fn(buf, (int)sizeof buf);
    std::string info = buf;
    Emit("{\"type\": \"render_device\", \"info\": " + hzjson::Quote(info) + "}");
    EmitLog(std::string("[") + (volcane ? "VOLCANE" : "AETHERIS") + "] Rendering on " + info);
}

// ── handlers ──
static std::unordered_map<std::string, Handler>& Handlers() {
    static std::unordered_map<std::string, Handler> h;
    return h;
}

void Register(const char* type, Handler fn) { Handlers()[type] = std::move(fn); }

static void RegisterHandlers() {
    RegisterViewCommands();    // hz_cmd_view.cpp: navigation, selection, gizmo, view settings, scene camera
    RegisterSceneCommands();   // hz_cmd_scene.cpp: meshes, materials, textures, rig, lights, VFX, world, weather, sky, time, particles
    RegisterModeCommands();    // hz_modes.cpp: Edit Mode, Sculpt, Grease Pencil, the offline render (F12)
    RegisterGameCommands();    // hz_game.cpp: GAME play / stop, game physics, scripts and their runtimes
    // dock the viewport window into the editor's host control, load the viewport library and start drawing
    Register("ipc_attach_viewport", [](const Value& msg) {
        const Value& d = msg.DataOrSelf();
        bool offscreen = d.Truthy("offscreen", false);
#ifndef _WIN32
        offscreen = true;
#endif
        if (offscreen) {
            std::string shm = d.Str("shm", "");
            int w = std::max(64, d.Int("width", 800));
            int h = std::max(64, d.Int("height", 600));
            g_editorW = w; g_editorH = h;
            if (HrStartNative(w, h)) {
                // E5: native HRENDER mode — legacy libHENGINEViewport is not loaded.
                StartOffscreenRenderLoop(shm, w, h);
            } else {
                std::string err;
                if (LoadViewportApi(&err)) {
                    if (g_vp.AttachOffscreen) g_vp.AttachOffscreen(w, h);
                    StartOffscreenRenderLoop(shm, w, h);
                } else {
                    EmitLog("[CORE] " + err);
                }
            }
            EmitLog("Attached offscreen viewport (" + std::to_string(w) + "x" + std::to_string(h) + ")");
            Emit("{\"type\": \"selection_update\", \"entity_id\": \"SceneRoot\"}");
            return;
        }
#ifdef _WIN32
        auto parent = (HWND)(uintptr_t)(unsigned long long)d.Num("handle", 0.0);
        HWND hwnd = g_window.hwnd;
        if (!hwnd || !parent) return;
        SetParent(hwnd, parent);
        LONG_PTR style = GetWindowLongPtrW(hwnd, GWL_STYLE);
        style &= ~(LONG_PTR)(WS_POPUP | WS_CAPTION | WS_SYSMENU | WS_THICKFRAME);
        style |= WS_CHILD;
        SetWindowLongPtrW(hwnd, GWL_STYLE, style);
        ShowWindow(hwnd, SW_SHOW);
        UpdateWindow(hwnd);
        std::string err;
        if (LoadViewportApi(&err)) {
            g_vp.Attach(hwnd, 800, 600);
            StartRenderLoop();
        } else {
            EmitLog("[CORE] " + err);
        }
        char buf[160];
        std::snprintf(buf, sizeof buf, "Successfully docked viewport window %llu to parent %llu", (unsigned long long)(uintptr_t)hwnd,
                      (unsigned long long)(uintptr_t)parent);
        EmitLog(buf);
        Emit("{\"type\": \"selection_update\", \"entity_id\": \"SceneRoot\"}");
#endif
    });

    Register("ipc_resize_viewport", [](const Value& msg) {
        const Value& d = msg.DataOrSelf();
        int w = std::max(64, d.Int("width", 800)), h = std::max(64, d.Int("height", 600));
        g_editorW = w; g_editorH = h;
#ifdef _WIN32
        HWND hwnd = g_window.hwnd;
        if (hwnd) {
            // the editor already sized the window live; resizing it again to the same size would only invalidate it once more
            RECT rc{};
            if (!(GetClientRect(hwnd, &rc) && rc.right == w && rc.bottom == h))
                SetWindowPos(hwnd, nullptr, 0, 0, w, h, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
            if (g_vp.Attach) g_vp.Attach(hwnd, w, h);
            return;
        }
#endif
        ResizeOffscreen(w, h);
    });

    // Linux / macOS: OffscreenViewport.cs forwards mouse & keyboard events as Win32-style messages
    Register("ipc_vp_input", [](const Value& msg) {
        const Value& d = msg.DataOrSelf();
        UINT m = (UINT)d.Int("msg", 0);
        if (!m) return;
        WPARAM wp = (WPARAM)(long long)d.Num("wparam", 0.0);
        LPARAM lp = (LPARAM)(long long)d.Num("lparam", 0.0);
        std::vector<int> keys;
        const Value& ka = d["keys"];
        if (ka.IsArray()) {
            keys.reserve(ka.arr.size());
            for (const Value& k : ka.arr) keys.push_back(k.Int(0));
        }
        bool hasPos = d.Has("x") && d.Has("y");
        int x = d.Int("x", 0), y = d.Int("y", 0);
        bool inside = d.Truthy("inside", false);
        SetVirtualInput(keys, x, y, hasPos, inside);
        if (hasPos) UpdateVirtualMouseButtons(wp);
        LRESULT res = 0;
        HandleViewportInput(g_window.hwnd, m, wp, lp, res);
    });

    // HIPC version handshake (ARCHITECTURE §26.5): reply with our protocol and every command we handle, so a mismatched
    // Editor / HENGINECore pair fails clearly instead of silently ignoring commands.
    Register("ipc_hello", [](const Value& msg) {
        int theirs = msg.DataOrSelf().Int("protocol", 0);
        std::string caps;
        for (auto& [name, fn] : Handlers()) caps += (caps.empty() ? "" : ", ") + hzjson::Quote(name);
        Emit("{\"type\": \"hello\", \"protocol\": " + std::to_string(HIPC_PROTOCOL_VERSION) +
             ", \"engine\": \"HENGINECore\", \"capabilities\": [" + caps + "]}");
        if (theirs != HIPC_PROTOCOL_VERSION)
            EmitLog("[CORE] HIPC protocol mismatch: editor " + std::to_string(theirs) + ", engine " +
                    std::to_string(HIPC_PROTOCOL_VERSION) + " - update the Editor and HENGINECore together");
    });

    Register("ipc_reveal_when_ready", [](const Value& msg) {
        const Value& d = msg.DataOrSelf();
        ArmReveal(d.Int("token", 0), d.Int("width", 0), d.Int("height", 0));
    });

    Register("ipc_set_grid", [](const Value& msg) {
        bool en = msg.Truthy("enabled", true);
        HrNativeSetShowGrid(en);
        if (g_vp.SetShowGrid) g_vp.SetShowGrid(en);
    });

    // E3: load a .hzproj project directly into HSCENE / HENTITY
    Register("ipc_load_hzproj", [](const Value& msg) {
        std::string path = msg.DataOrSelf().Str("path", "");
        std::string err;
        bool ok = HrNativeLoadHzProj(path, err);
        Emit("{\"type\": \"hzproj_loaded\", \"ok\": " + std::string(ok ? "true" : "false") + ", \"error\": " + hzjson::Quote(err) + "}");
    });

    // E4: compile HSL shader source via Source/HSL
    Register("ipc_compile_hsl", [](const Value& msg) {
        std::string hsl = msg.DataOrSelf().Str("hsl", "");
        std::string err;
        bool ok = HrNativeCompileHsl(hsl, err);
        Emit("{\"type\": \"hsl_compiled\", \"ok\": " + std::string(ok ? "true" : "false") + ", \"error\": " + hzjson::Quote(err) + "}");
    });

    Register("ipc_set_cloud_animation", [](const Value& msg) {
        if (g_vp.SetCloudAnimation) g_vp.SetCloudAnimation(msg.Truthy("enabled", false));
    });

    // the timeline's position (seconds from the start frame): waves, rain and the tornado's travel follow the frame shown
    Register("ipc_scene_time", [](const Value& msg) {
        if (g_vp.SetSceneTime) g_vp.SetSceneTime(msg.Num("t", 0.0));
    });

    Register("ipc_reset_scene", [](const Value&) { if (g_vp.ResetScene) g_vp.ResetScene(); });
    Register("ipc_reset_tornado", [](const Value&) { if (g_vp.ResetTornado) g_vp.ResetTornado(); });

    // Preferences > render device (GPU compute or CPU) for both path tracers; the device really used is reported a second later
    Register("ipc_set_render_device", [](const Value& msg) {
        int gpu = msg.Truthy("gpu", false) ? 1 : 0;
        if (auto f = g_vp.Get<void (*)(int)>("Aetheris_Viewport_SetRenderDevice")) f(gpu);
        if (auto f = g_vp.Get<void (*)(int)>("Volcane_Viewport_SetRenderDevice")) f(gpu);
        ScheduleDeviceReport();
    });

    Register("ipc_set_render_engine", [](const Value& msg) {
        std::string engine = msg.Str("engine", "aetheris");
        for (char& c : engine) c = (char)tolower((unsigned char)c);
        if (auto f = g_vp.Get<void (*)(int)>("HENGINE_Viewport_SetRenderEngine")) f(engine == "volcane" ? 1 : 0);
        { std::lock_guard<std::mutex> lock(g_devMutex); g_devEngine = engine; }
        ScheduleDeviceReport();
    });

    Register("ipc_set_volcane_lod", [](const Value& msg) {
        if (auto f = g_vp.Get<void (*)(float)>("Volcane_Viewport_SetLodBias")) f((float)msg.Num("bias", 0.5));
        if (auto f = g_vp.Get<void (*)(int)>("Volcane_Viewport_SetDebugLOD")) f(msg.Truthy("debug", false) ? 1 : 0);
    });

    // HDRI world lighting for Aetheris / Volcane: path "" turns it off
    Register("ipc_set_hdri", [](const Value& msg) {
        auto f = g_vp.Get<int (*)(const char*, float, float)>("Aetheris_Viewport_SetHdri");
        if (!f) return;
        std::string path = msg.Str("path", "");
        int ok = f(path.c_str(), (float)msg.Num("strength", 1.0), (float)msg.Num("rotation", 0.0));
        if (path.empty()) return;
        size_t slash = path.find_last_of("\\/");
        std::string name = slash == std::string::npos ? path : path.substr(slash + 1);
        EmitLog(ok ? "[HDRI] World lighting: " + name : "[HDRI] Could not read " + path + " (Radiance .hdr only)");
    });
}

void DispatchCommand(const Value& msg) {
    static std::once_flag once;
    std::call_once(once, RegisterHandlers);
    std::string type = msg.Str("type", "");
    auto it = Handlers().find(type);
    if (it != Handlers().end()) {
        it->second(msg);
        return;
    }
    // not ported yet: say so once per command type
    static std::set<std::string> reported;
    if (!type.empty() && reported.insert(type).second)
        EmitLog("[CORE] '" + type + "' is not handled by the C++ engine host yet");
}

void RunCommandLoop() {
    // the device report needs a clock tick even when no command arrives: a small poller beside the blocking stdin read
    std::atomic<bool> alive{true};
    std::thread poller([&alive] {
        while (alive.load()) {
            DeviceReportPoll();
            std::this_thread::sleep_for(std::chrono::milliseconds(100));
        }
    });
    std::string line;
    while (std::getline(std::cin, line)) {
        size_t a = line.find_first_not_of(" \t\r\n"), b = line.find_last_not_of(" \t\r\n");
        if (a == std::string::npos) continue;
        std::string clean = line.substr(a, b - a + 1);
        Value msg;
        std::string err;
        if (!hzjson::Parse(clean, msg, &err)) {
            EmitLog("Error in engine command loop: " + err + " | Raw line: " + clean.substr(0, 300));
            continue;
        }
        try {
            DispatchCommand(msg);
        } catch (const std::exception& e) {
            EmitLog(std::string("Error in engine command loop: ") + e.what() + " | Raw line: " + clean.substr(0, 300));
        }
    }
    alive = false;
    poller.join();
}

}  // namespace hz
