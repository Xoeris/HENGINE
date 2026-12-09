// HENGINE Core - the render thread: draw and present the viewport once per display refresh.
//
// Pacing (as the Python host did it): the viewport is a child window, so SwapBuffers does not wait for vsync. Each frame waits until
// ~70% of a refresh has passed since it started, then DwmFlush waits for the compositor's next refresh. Without that, frames drifted
// against the display (a frame shown twice, the next one skipped: a visible jump while orbiting). The sleep is only a fallback for
// when nothing is composed (minimised): DwmFlush then returns at once.
#include "hz_host.h"
#include "hz_hrender.h"
#include "hz_nav.h"
#include "hz_state.h"
#include "hz_viewport_api.h"

#ifdef _WIN32
#include <dwmapi.h>
#include <timeapi.h>
#pragma comment(lib, "dwmapi.lib")
#pragma comment(lib, "winmm.lib")
#else
#include <fcntl.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <unistd.h>
#endif

#include <algorithm>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <thread>
#include <vector>

namespace hz {

std::atomic<int> g_editorW{0}, g_editorH{0};

static std::atomic<bool> g_running{false};
static std::thread g_thread;
static std::mutex g_threadMutex;

// GAME mode swap (ipc_reveal_when_ready)
static std::mutex g_revealMutex;
static int g_revealToken = 0, g_revealW = 0, g_revealH = 0, g_revealFrames = 0;

void ArmReveal(int token, int w, int h) {
    std::lock_guard<std::mutex> lock(g_revealMutex);
    g_revealToken = token; g_revealW = w; g_revealH = h; g_revealFrames = 0;
}

// "viewport_ready" after the second presented frame at the size asked for (the first can still be held by the compositor)
static void RevealPoll() {
    if (!g_vp.GetViewportSize) return;
    std::lock_guard<std::mutex> lock(g_revealMutex);
    if (!g_revealToken) return;
    int w = 0, h = 0;
    g_vp.GetViewportSize(&w, &h);
    if (w == g_revealW && h == g_revealH && ++g_revealFrames >= 2) {
        Emit("{\"type\": \"viewport_ready\", \"token\": " + std::to_string(g_revealToken) + "}");
        g_revealToken = 0;
    }
}

// "first_frame" closes the editor's loading screen: sent once a frame was really rendered and presented at the editor's size
static bool g_firstFrameSent = false;
static void FirstFramePoll() {
    if (g_firstFrameSent || !g_vp.FramesPresented || !g_editorW.load()) return;
    int w = 0, h = 0;
    int n = g_vp.FramesPresented(&w, &h);
    if (n > 0 && w == g_editorW.load() && h == g_editorH.load()) {
        g_firstFrameSent = true;
        Emit("{\"type\": \"first_frame\"}");
    }
}

#ifdef _WIN32
static double DisplayHz() {
    HDC dc = GetDC(nullptr);
    int hz = dc ? GetDeviceCaps(dc, VREFRESH) : 60;
    if (dc) ReleaseDC(nullptr, dc);
    return hz >= 24 && hz <= 500 ? (double)hz : 60.0;
}

static void RenderLoop() {
    using clock = std::chrono::steady_clock;
    timeBeginPeriod(1);
    const double period = 1.0 / DisplayHz();
    int fastFlushes = 0;
    while (g_running.load()) {
        auto frameStart = clock::now();
        NavStep();   // the camera advances exactly once per drawn frame, in step with the display
        g_vp.RenderFrame();
        g_vp.Present();
        FirstFramePoll();
        RevealPoll();
        CameraPoll();
        double spent = std::chrono::duration<double>(clock::now() - frameStart).count();
        double early = period * 0.7 - spent;
        if (early > 0.0005) std::this_thread::sleep_for(std::chrono::duration<double>(early));
        auto f0 = clock::now();
        bool ok = SUCCEEDED(DwmFlush());
        // a flush that returns at once several frames running means nothing is being composed: fall back to the sleep
        fastFlushes = ok && std::chrono::duration<double>(clock::now() - f0).count() < 0.0005 ? fastFlushes + 1 : 0;
        if (!ok || fastFlushes >= 3) std::this_thread::sleep_for(std::chrono::milliseconds(4));
    }
    timeEndPeriod(1);
}

void StartRenderLoop() {
    std::lock_guard<std::mutex> lock(g_threadMutex);
    if (g_running.load() || !g_vp.RenderFrame || !g_vp.Present) return;
    g_running = true;
    g_thread = std::thread(RenderLoop);
}

void StartOffscreenRenderLoop(const std::string&, int, int) { StartRenderLoop(); }
void ResizeOffscreen(int, int) {}
#else
static std::string g_shmPath;
static std::atomic<int> g_offW{800}, g_offH{600};

static double DetectPosixRefreshHz() {
    if (const char* env = std::getenv("HENGINE_MAX_FPS"); env && *env) {
        double v = std::atof(env);
        if (v >= 24.0 && v <= 500.0) return v;
    }
    // Check xrandr current active mode ("164.94*+" etc.) if available; works on Wayland/XWayland & X11
    if (FILE* fp = popen("xrandr --current 2>/dev/null", "r")) {
        char line[512];
        double best = 0.0;
        while (std::fgets(line, sizeof line, fp)) {
            if (!std::strchr(line, '*')) continue;
            // Walk tokens looking for "<rate>*"
            char* p = line;
            while (*p) {
                while (*p && (*p == ' ' || *p == '\t')) ++p;
                char* end = nullptr;
                double v = std::strtod(p, &end);
                if (end && end != p && (*end == '*' || (*end == '+' && end > p && end[-1] == '*'))) {
                    if (v >= 24.0 && v <= 500.0 && v > best) best = v;
                }
                while (*p && *p != ' ' && *p != '\t') ++p;
            }
        }
        pclose(fp);
        if (best >= 24.0) return best;
    }
    return 60.0;
}

static void OffscreenRenderLoop() {
    using clock = std::chrono::steady_clock;
    const double hz = DetectPosixRefreshHz();
    const auto period = std::chrono::duration_cast<clock::duration>(std::chrono::duration<double>(1.0 / hz));
    constexpr uint32_t kMagic = 0x50565A48u;   // "HZVP"

    int fd = -1;
    uint8_t* mapped = nullptr;
    size_t mappedSize = 0;
    int curW = 0, curH = 0;
    uint32_t seq = 0;
    uint32_t slot = 0;

    auto ensureShm = [&](int w, int h) -> bool {
        if (g_shmPath.empty()) return false;
        size_t frameBytes = (size_t)w * (size_t)h * 4u;
        // three slots: the UI copies the newest frame while the engine writes the one after it, never the same one
        size_t need = 32u + frameBytes * 3u;
        if (fd < 0) {
            fd = open(g_shmPath.c_str(), O_RDWR | O_CREAT, 0600);
            if (fd < 0) return false;
        }
        if (need > mappedSize) {
            // Round up allocation slightly (extra 25% headroom) to avoid repeated remaps during smooth window resize
            size_t alloc = need + (need / 4u);
            if (mapped) { munmap(mapped, mappedSize); mapped = nullptr; }
            if (ftruncate(fd, (off_t)alloc) != 0) return false;
            void* p = mmap(nullptr, alloc, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
            if (p == MAP_FAILED) return false;
            mapped = (uint8_t*)p;
            mappedSize = alloc;
            if (seq == 0) std::memset(mapped, 0, 32);
        }
        return mapped != nullptr;
    };

    auto nextDeadline = clock::now();
    while (g_running.load()) {
        int w = std::max(64, g_offW.load());
        int h = std::max(64, g_offH.load());
        if (w != curW || h != curH) {
            HrNativeResize(w, h);
            if (g_vp.AttachOffscreen) g_vp.AttachOffscreen(w, h);
            curW = w; curH = h;
        }

        NavStep();
        if ((HrNativeActive() || g_vp.RenderOffscreen) && ensureShm(curW, curH)) {
            size_t frameBytes = (size_t)curW * (size_t)curH * 4u;
            uint32_t nextSlot = (slot + 1u) % 3u;
            uint8_t* dst = mapped + 32u + (size_t)nextSlot * frameBytes;
            // E5: native HRENDER draws directly without loading HENGINEViewport; legacy path falls back to g_vp.RenderOffscreen
            if (HrRenderOffscreen(dst, curW, curH) || (g_vp.RenderOffscreen && g_vp.RenderOffscreen(dst, curW, curH))) {
                auto* hdr = reinterpret_cast<volatile uint32_t*>(mapped);
                hdr[2] = (uint32_t)curW;
                hdr[3] = (uint32_t)curH;
                hdr[4] = nextSlot;
                hdr[5] = 0;
                hdr[0] = kMagic;
                std::atomic_thread_fence(std::memory_order_release);
                hdr[1] = ++seq;
                slot = nextSlot;
                if (!g_firstFrameSent) {
                    g_firstFrameSent = true;
                    Emit("{\"type\": \"first_frame\"}");
                }
            }
        }
        RevealPoll();
        CameraPoll();

        // Phase-locked hybrid sleep + short spin for jitter-free pacing at full monitor refresh rate (60..240 Hz)
        auto now = clock::now();
        nextDeadline += period;
        if (nextDeadline < now) {
            nextDeadline = now;
        } else {
            auto rem = nextDeadline - now;
            constexpr auto kSpinMargin = std::chrono::microseconds(1500);
            if (rem > kSpinMargin) {
                std::this_thread::sleep_for(rem - kSpinMargin);
            }
            while (clock::now() < nextDeadline && g_running.load()) {
                std::this_thread::yield();
            }
        }
    }

    if (mapped) munmap(mapped, mappedSize);
    if (fd >= 0) close(fd);
}

void StartRenderLoop() {
    StartOffscreenRenderLoop(g_shmPath, g_offW.load(), g_offH.load());
}

void StartOffscreenRenderLoop(const std::string& shmPath, int w, int h) {
    std::lock_guard<std::mutex> lock(g_threadMutex);
    g_shmPath = shmPath;
    g_offW = std::max(64, w);
    g_offH = std::max(64, h);
    if (g_running.load() || (!HrNativeActive() && !g_vp.RenderOffscreen)) return;
    g_running = true;
    g_thread = std::thread(OffscreenRenderLoop);
}

void ResizeOffscreen(int w, int h) {
    g_offW = std::max(64, w);
    g_offH = std::max(64, h);
}
#endif

void StopRenderLoop() {
    std::lock_guard<std::mutex> lock(g_threadMutex);
    if (!g_running.exchange(false)) return;
    if (g_thread.joinable()) g_thread.join();
}

bool RenderLoopRunning() { return g_running.load(); }

}  // namespace hz
