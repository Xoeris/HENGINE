// HENGINE Core - process entry, the IPC output channel and the viewport window (main thread).
#include "hz_host.h"
#include "hz_input.h"
#include "hz_nav.h"
#include "hz_viewport_api.h"

#include <cstdio>
#include <iostream>
#include <mutex>
#include <thread>

namespace hz {

Window g_window;

// ── output ──
// stdout is the IPC channel and several threads write to it (commands, render loop): one lock, one line per message.
static std::mutex g_outMutex;

void Emit(const std::string& json) {
    std::lock_guard<std::mutex> lock(g_outMutex);
    std::fwrite(json.data(), 1, json.size(), stdout);
    std::fputc('\n', stdout);
    std::fflush(stdout);
}

void EmitLog(const std::string& message) {
    Emit("{\"type\": \"log\", \"message\": " + hzjson::Quote(message) + "}");
}

// ── the viewport window ──
#ifdef _WIN32
static LRESULT CALLBACK ViewportWndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    LRESULT handled = 0;
    if (HandleViewportInput(hwnd, msg, wp, lp, handled)) return handled;   // hz_input.cpp
    switch (msg) {
    case WM_ERASEBKGND:
        return 1;   // the render thread covers the whole client area every frame: no background flash on resize
    case WM_PAINT: {
        // the render thread redraws continuously; only show what was last drawn (as the Python host did)
        PAINTSTRUCT ps;
        BeginPaint(hwnd, &ps);
        if (g_vp.Present) g_vp.Present();
        EndPaint(hwnd, &ps);
        return 0;
    }
    case WM_DESTROY:
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

HWND CreateViewportWindow() {
    WNDCLASSW wc{};
    // CS_DBLCLKS only (double click flies to the object). No CS_HREDRAW / CS_VREDRAW: they would repaint the whole window on every
    // resize, and WM_PAINT cannot draw here (only the GL thread swaps), so a resize would show an empty frame.
    wc.style = CS_DBLCLKS;
    wc.lpfnWndProc = ViewportWndProc;
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.lpszClassName = L"HENGINEViewportClass";
    wc.hbrBackground = CreateSolidBrush(RGB(30, 30, 30));
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    RegisterClassW(&wc);
    // WS_POPUP, hidden: valid without a parent until the editor docks it (ipc_attach_viewport)
    HWND hwnd = CreateWindowExW(0, L"HENGINEViewportClass", L"HENGINE Viewport", WS_POPUP, 0, 0, 800, 600,
                                nullptr, nullptr, wc.hInstance, nullptr);
    g_window.hwnd = hwnd;
    g_window.threadId = GetCurrentThreadId();
    if (hwnd) TouchpadSetup(hwnd);   // two-finger navigation from the touchpad's raw contacts (hz_nav.cpp)
    return hwnd;
}

int RunMessageLoop() {
    MSG msg;
    while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
    return (int)msg.wParam;
}
#else
HWND CreateViewportWindow() { return nullptr; }
int RunMessageLoop() { return 0; }
#endif

}  // namespace hz

int main() {
    // stdin / stdout carry UTF-8 JSON lines
    std::ios::sync_with_stdio(false);
#ifdef _WIN32
    SetConsoleOutputCP(CP_UTF8);

    HWND hwnd = hz::CreateViewportWindow();
    if (!hwnd) {
        hz::EmitLog("[CORE] The viewport window could not be created (error " + std::to_string(GetLastError()) + ")");
        return 1;
    }
    hz::Emit("{\"type\": \"native_handle\", \"handle\": " + std::to_string((unsigned long long)(uintptr_t)hwnd) + "}");
    hz::EmitLog("[CORE] HENGINE Core engine host started");

    // commands on their own thread; when the editor closes stdin the host closes its window and exits
    std::thread commands([] {
        hz::RunCommandLoop();
        hz::StopRenderLoop();
        PostThreadMessageW(hz::g_window.threadId, WM_QUIT, 0, 0);
    });
    commands.detach();

    int code = hz::RunMessageLoop();
    hz::StopRenderLoop();
    return code;
#else
    // Linux / macOS: no cross-process child window; emit a placeholder handle so the editor sends
    // ipc_attach_viewport with offscreen=true and the shared-memory frame path (OffscreenViewport.cs).
    hz::Emit("{\"type\": \"native_handle\", \"handle\": 1}");
    hz::EmitLog("[CORE] HENGINE Core engine host started (POSIX offscreen mode)");
    hz::RunCommandLoop();
    hz::StopRenderLoop();
    return 0;
#endif
}
