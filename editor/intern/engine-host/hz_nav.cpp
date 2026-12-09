// HENGINE Core - smooth view navigation and the raw touchpad reader (see hz_nav.h).
#include "hz_nav.h"

#ifdef _WIN32
#include <hidsdi.h>
#include <hidpi.h>
#endif

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <map>
#include <mutex>
#include <thread>
#include <vector>

#include "hz_host.h"
#include "hz_viewport_api.h"

#ifdef _WIN32
#pragma comment(lib, "hid.lib")
#endif

namespace hz {

double NowSeconds() {
    using namespace std::chrono;
    return duration<double>(steady_clock::now().time_since_epoch()).count();
}

// ── pending navigation ──
static std::mutex g_navMutex;
static float g_pending[5] = {0, 0, 0, 0, 0};    // pan x, pan y, orbit yaw, orbit pitch, zoom
static double g_wheelTotal = 0.0, g_wheelApplied = 0.0, g_wheelT0 = 0.0;   // the eased wheel-notch zoom glide
static double g_lastStep = -1.0;
static const double kResampleTau = 0.024;       // seconds the input is spent over
static const double kSmoothS = 0.180;           // wheel glide duration

void NavFeed(float panX, float panY, float yaw, float pitch, float zoom) {
    std::lock_guard<std::mutex> lock(g_navMutex);
    g_pending[0] += panX; g_pending[1] += panY; g_pending[2] += yaw; g_pending[3] += pitch; g_pending[4] += zoom;
}

void WheelZoomFeed(float amount) {
    // extend the glide's target from where it currently is and restart the ease
    std::lock_guard<std::mutex> lock(g_navMutex);
    g_wheelTotal = (g_wheelTotal - g_wheelApplied) + amount;
    g_wheelApplied = 0.0;
    g_wheelT0 = NowSeconds();
}

void NavStep() {
    double now = NowSeconds();
    double last = g_lastStep;
    g_lastStep = now;
    if (last < 0.0) return;
    double dt = now - last;
    float step[5];
    {
        std::lock_guard<std::mutex> lock(g_navMutex);
        // spend a share of what is pending (the share grows with the frame time), carry the rest to the next frame
        double k = kResampleTau <= 0.0 ? 1.0 : 1.0 - std::exp(-std::min(dt, 0.05) / kResampleTau);
        for (int i = 0; i < 5; ++i) {
            step[i] = (float)(g_pending[i] * k);
            g_pending[i] -= step[i];
            if (std::fabs(g_pending[i]) < 1e-4f) { step[i] += g_pending[i]; g_pending[i] = 0.0f; }
        }
        if (g_wheelTotal != g_wheelApplied) {
            double p = std::min(1.0, (now - g_wheelT0) / kSmoothS);
            double eased = 1.0 - (1.0 - p) * (1.0 - p) * (1.0 - p);   // ease-out cubic
            double want = g_wheelTotal * eased;
            step[4] += (float)(want - g_wheelApplied);
            g_wheelApplied = want;
            if (p >= 1.0) g_wheelTotal = g_wheelApplied = 0.0;
        }
    }
    if (!g_vp.PanCamera) return;
    if (step[0] != 0.0f || step[1] != 0.0f) g_vp.PanCamera(step[0], step[1]);
    if (step[2] != 0.0f || step[3] != 0.0f) g_vp.OrbitCamera(step[2], step[3]);
    if (step[4] != 0.0f) g_vp.ZoomCamera(step[4]);
}

// ── raw touchpad contacts ──
#ifdef _WIN32
struct TouchpadDevice {
    std::vector<char> ppd;                                    // HIDP_PREPARSED_DATA
    std::map<USHORT, std::pair<LONG, LONG>> rangeX, rangeY;   // link collection (one per finger) -> logical range
};

static std::mutex g_tpMutex;
static std::map<HANDLE, TouchpadDevice*> g_tpDevs;           // null = not a usable touchpad
static std::map<USHORT, std::pair<double, double>> g_fingers; // link collection -> last position (pad-width units)
static std::map<USHORT, double> g_fingerT;
static bool g_tpHavePrev = false;
static double g_tpPrevX = 0, g_tpPrevY = 0;
static size_t g_tpPrevN = 0;
static std::atomic<bool> g_tpHasRaw{false};
static std::atomic<double> g_tpPanT{0.0};
static bool g_tpLogged = false;

bool TouchpadHasRaw() { return g_tpHasRaw.load(); }
double TouchpadLastPanTime() { return g_tpPanT.load(); }

static TouchpadDevice* TouchpadDeviceLocked(HANDLE hdev) {
    auto it = g_tpDevs.find(hdev);
    if (it != g_tpDevs.end()) return it->second;
    g_tpDevs[hdev] = nullptr;
    UINT size = 0;
    GetRawInputDeviceInfoW(hdev, RIDI_PREPARSEDDATA, nullptr, &size);
    if (size == 0) return nullptr;
    std::vector<char> ppd(size);
    if (GetRawInputDeviceInfoW(hdev, RIDI_PREPARSEDDATA, ppd.data(), &size) == (UINT)-1) return nullptr;
    auto pp = (PHIDP_PREPARSED_DATA)ppd.data();
    HIDP_CAPS caps{};
    if (HidP_GetCaps(pp, &caps) != HIDP_STATUS_SUCCESS) return nullptr;
    USHORT n = caps.NumberInputValueCaps;
    std::vector<HIDP_VALUE_CAPS> vcaps(std::max<USHORT>(n, 1));
    if (HidP_GetValueCaps(HidP_Input, vcaps.data(), &n, pp) != HIDP_STATUS_SUCCESS) return nullptr;
    auto* d = new TouchpadDevice();
    for (USHORT i = 0; i < n; ++i) {
        const HIDP_VALUE_CAPS& c = vcaps[i];
        if (c.UsagePage != 0x01 || c.IsRange) continue;
        USAGE usage = c.NotRange.Usage;
        if (usage == 0x30) d->rangeX[c.LinkCollection] = {c.LogicalMin, c.LogicalMax};
        else if (usage == 0x31) d->rangeY[c.LinkCollection] = {c.LogicalMin, c.LogicalMax};
    }
    for (auto itX = d->rangeX.begin(); itX != d->rangeX.end();)   // a finger needs both axes
        itX = d->rangeY.count(itX->first) ? std::next(itX) : d->rangeX.erase(itX);
    if (d->rangeX.size() < 2) { delete d; return nullptr; }
    d->ppd = std::move(ppd);
    g_tpDevs[hdev] = d;
    g_tpHasRaw = true;
    return d;
}

void TouchpadSetup(HWND hwnd) {
    RAWINPUTDEVICE rid{0x0D, 0x05, RIDEV_INPUTSINK, hwnd};   // digitizer / touch pad
    if (!RegisterRawInputDevices(&rid, 1, sizeof rid)) {
        EmitLog("[TOUCHPAD] raw input unavailable (error " + std::to_string(GetLastError()) + ")");
        return;
    }
    // reading the devices' report layouts took ~1 s on first touch: do it now, off the message thread
    std::thread([] {
        UINT n = 0;
        GetRawInputDeviceList(nullptr, &n, sizeof(RAWINPUTDEVICELIST));
        std::vector<RAWINPUTDEVICELIST> list(std::max<UINT>(n, 1));
        UINT got = GetRawInputDeviceList(list.data(), &n, sizeof(RAWINPUTDEVICELIST));
        if (got == (UINT)-1) return;
        std::lock_guard<std::mutex> lock(g_tpMutex);
        for (UINT i = 0; i < got; ++i)
            if (list[i].dwType == RIM_TYPEHID && list[i].hDevice) TouchpadDeviceLocked(list[i].hDevice);
    }).detach();
}

void TouchpadInput(LPARAM lparam) {
    HWND hwnd = g_window.hwnd;
    POINT pt;
    RECT rc;
    GetCursorPos(&pt);
    ScreenToClient(hwnd, &pt);
    GetClientRect(hwnd, &rc);
    std::lock_guard<std::mutex> lock(g_tpMutex);
    if (!(pt.x >= 0 && pt.x < rc.right && pt.y >= 0 && pt.y < rc.bottom)) {   // only with the pointer over the viewport
        g_tpHavePrev = false;
        g_fingers.clear(); g_fingerT.clear();
        return;
    }
    UINT size = 0;
    GetRawInputData((HRAWINPUT)lparam, RID_INPUT, nullptr, &size, sizeof(RAWINPUTHEADER));
    if (size == 0) return;
    std::vector<BYTE> buf(size);
    if (GetRawInputData((HRAWINPUT)lparam, RID_INPUT, buf.data(), &size, sizeof(RAWINPUTHEADER)) == (UINT)-1) return;
    auto* raw = (RAWINPUT*)buf.data();
    if (raw->header.dwType != RIM_TYPEHID) return;
    TouchpadDevice* dev = TouchpadDeviceLocked(raw->header.hDevice);
    if (!dev) return;
    auto pp = (PHIDP_PREPARSED_DATA)dev->ppd.data();
    const DWORD sizeHid = raw->data.hid.dwSizeHid, count = raw->data.hid.dwCount;
    for (DWORD r = 0; r < count; ++r) {
        PCHAR report = (PCHAR)raw->data.hid.bRawData + (size_t)r * sizeHid;
        double now = NowSeconds();
        // a report may carry only some of the fingers: keep each finger's last position
        for (const auto& kv : dev->rangeX) {
            USHORT lc = kv.first;
            USAGE usages[8];
            ULONG n = 8;
            if (HidP_GetUsages(HidP_Input, 0x0D, lc, usages, &n, pp, report, sizeHid) != HIDP_STATUS_SUCCESS) continue;
            bool tip = false;
            for (ULONG i = 0; i < n; ++i) if (usages[i] == 0x42) tip = true;
            if (!tip) { g_fingers.erase(lc); g_fingerT.erase(lc); continue; }   // the finger left the pad
            ULONG vx = 0, vy = 0;
            if (HidP_GetUsageValue(HidP_Input, 0x01, lc, 0x30, &vx, pp, report, sizeHid) != HIDP_STATUS_SUCCESS) continue;
            if (HidP_GetUsageValue(HidP_Input, 0x01, lc, 0x31, &vy, pp, report, sizeHid) != HIDP_STATUS_SUCCESS) continue;
            double w = std::max<LONG>(1, kv.second.second - kv.second.first);
            const auto& ry = dev->rangeY[lc];
            double h = std::max<LONG>(1, ry.second - ry.first);
            g_fingers[lc] = {vx / w, vy / h * (h / w)};   // both in pad-width units, so the motion isn't stretched
            g_fingerT[lc] = now;
        }
        for (auto it = g_fingerT.begin(); it != g_fingerT.end();) {   // a finger that stopped reporting has left: no ghost contact
            if (now - it->second > 0.06) { g_fingers.erase(it->first); it = g_fingerT.erase(it); }
            else ++it;
        }
        if (g_fingers.size() < 2) { g_tpHavePrev = false; continue; }
        double cx = 0, cy = 0;
        for (const auto& f : g_fingers) { cx += f.second.first; cy += f.second.second; }
        cx /= g_fingers.size(); cy /= g_fingers.size();
        bool hadPrev = g_tpHavePrev && g_tpPrevN == g_fingers.size();
        double px = g_tpPrevX, py = g_tpPrevY;
        g_tpHavePrev = true; g_tpPrevX = cx; g_tpPrevY = cy; g_tpPrevN = g_fingers.size();
        if (GetKeyState(VK_CONTROL) & 0x8000) continue;   // Ctrl: zoom stays on the wheel messages (the pinch)
        if (!hadPrev) continue;
        g_tpPanT = now;
        if (!g_tpLogged) { g_tpLogged = true; EmitLog("[TOUCHPAD] two-finger orbit / Shift pan from raw touchpad contacts"); }
        double dx = cx - px, dy = cy - py;
        if (std::fabs(dx) > 0.12 || std::fabs(dy) > 0.12) continue;   // the centroid leapt (a finger joined / swapped / was lost)
        if (GetKeyState(VK_SHIFT) & 0x8000) NavFeed((float)(dx * 4.0), (float)(-dy * 4.0));        // Shift: pan, the scene follows
        else NavFeed(0.0f, 0.0f, (float)(-dx * 200.0), (float)(-dy * 200.0));                       // plain: orbit
    }
}
#else
bool TouchpadHasRaw() { return false; }
double TouchpadLastPanTime() { return 0.0; }
void TouchpadSetup(HWND) {}
void TouchpadInput(LPARAM) {}
#endif

}  // namespace hz
