// HENGINE Core - the C++ engine host (HENGINECore.exe) that replaces the Python engine (scripts/__boot__.py, engine.xesc).
//
// The editor (Core/HENGINEController.cs) starts it with redirected stdin / stdout and talks the same line-based JSON protocol
// the Python host spoke, so the editor does not change: commands come in on stdin ("ipc_*"), events go out on stdout.
//
//   main thread     the viewport window (class "HENGINEViewportClass") and its Win32 message loop
//   command thread  reads stdin, one JSON command per line, and runs its handler (hz_ipc.cpp)
//   render thread   draws and presents the viewport once per display refresh (hz_render_loop.cpp)
//
// Everything the viewport does goes through HENGINEViewport.dll's exports, resolved at start-up (hz_viewport_api.h).
#pragma once
#include "hz_platform.h"

#include <atomic>
#include <string>
#include <vector>

#include "hz_json.h"

namespace hz {

// ── output to the editor (stdout, one JSON object per line; any thread) ──
void Emit(const std::string& json);
void EmitLog(const std::string& message);

// ── the viewport window ──
struct Window {
    HWND hwnd = nullptr;
    DWORD threadId = 0;               // the thread that owns it (its message loop)
};
extern Window g_window;
HWND CreateViewportWindow();          // main thread
int RunMessageLoop();                 // main thread, until WM_QUIT

// ── the render loop ──
void StartRenderLoop();               // once the viewport is attached (ipc_attach_viewport)
void StartOffscreenRenderLoop(const std::string& shmPath, int w, int h);
void ResizeOffscreen(int w, int h);
void StopRenderLoop();
bool RenderLoopRunning();

// virtual input state fed by OffscreenViewport.cs ("ipc_vp_input") on Linux / macOS
void SetVirtualInput(const std::vector<int>& keys, int x, int y, bool hasPos, bool inside);
void UpdateVirtualMouseButtons(WPARAM wp);

// the editor's requested viewport size (ipc_resize_viewport); "first_frame" goes out once a frame at that size was presented
extern std::atomic<int> g_editorW, g_editorH;
// GAME mode swap: "viewport_ready" goes out after two presented frames at the size asked for (ipc_reveal_when_ready)
void ArmReveal(int token, int w, int h);

// ── commands ──
void DispatchCommand(const hzjson::Value& msg);   // hz_ipc.cpp
void RunCommandLoop();                            // command thread: stdin until EOF

}  // namespace hz
