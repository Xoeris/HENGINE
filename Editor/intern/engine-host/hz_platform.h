// HENGINE Core - platform abstraction (Windows uses <windows.h>; Linux & macOS use POSIX + dlopen and
// share the same Win32 message / virtual-key constants that OffscreenViewport.cs forwards via ipc_vp_input).
#pragma once

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

namespace hz {
using LibHandle = HMODULE;
}  // namespace hz

#else  // Linux / macOS

#include <dlfcn.h>
#include <limits.h>
#include <unistd.h>
#if defined(__APPLE__)
#include <mach-o/dyld.h>
#endif

#include <cstdint>
#include <string>

// Win32-compatible types & message constants so hz_input.cpp / hz_modes.cpp / hz_game.cpp
// process OffscreenViewport.cs's "ipc_vp_input" messages identically across all OSes.
using BOOL = int;
using BYTE = unsigned char;
using WORD = uint16_t;
using DWORD = uint32_t;
using UINT = unsigned int;
using WPARAM = uintptr_t;
using LPARAM = intptr_t;
using LRESULT = intptr_t;
using HWND = void*;
using HDC = void*;
using HMODULE = void*;
using HANDLE = void*;

struct POINT {
    long x;
    long y;
};
struct RECT {
    long left;
    long top;
    long right;
    long bottom;
};

#define LOWORD(l) ((WORD)(((uintptr_t)(l)) & 0xFFFFu))
#define HIWORD(l) ((WORD)((((uintptr_t)(l)) >> 16) & 0xFFFFu))
#define MAKELPARAM(lo, hi) ((LPARAM)(((uintptr_t)(WORD)(lo)) | (((uintptr_t)(WORD)(hi)) << 16)))
#define GET_WHEEL_DELTA_WPARAM(wp) ((short)HIWORD(wp))

// Window messages forwarded by OffscreenViewport.cs
#define WM_SETCURSOR    0x0020
#define WM_INPUT        0x00FF
#define WM_KEYDOWN      0x0100
#define WM_KEYUP        0x0101
#define WM_SYSKEYDOWN   0x0104
#define WM_MOUSEMOVE    0x0200
#define WM_LBUTTONDOWN  0x0201
#define WM_LBUTTONUP    0x0202
#define WM_LBUTTONDBLCLK 0x0203
#define WM_RBUTTONDOWN  0x0204
#define WM_RBUTTONUP    0x0205
#define WM_MBUTTONDOWN  0x0207
#define WM_MBUTTONUP    0x0208
#define WM_MOUSEWHEEL   0x020A
#define WM_MOUSEHWHEEL  0x020E

#define HTCLIENT 1

// Mouse / modifier flags in WPARAM
#define MK_LBUTTON 0x0001
#define MK_RBUTTON 0x0002
#define MK_SHIFT   0x0004
#define MK_CONTROL 0x0008
#define MK_MBUTTON 0x0010

// Virtual key codes
#define VK_LBUTTON  0x01
#define VK_RBUTTON  0x02
#define VK_MBUTTON  0x04
#define VK_TAB      0x09
#define VK_RETURN   0x0D
#define VK_SHIFT    0x10
#define VK_CONTROL  0x11
#define VK_MENU     0x12
#define VK_ESCAPE   0x1B
#define VK_SPACE    0x20
#define VK_LEFT     0x25
#define VK_UP       0x26
#define VK_RIGHT    0x27
#define VK_DOWN     0x28
#define VK_NUMPAD0  0x60
#define VK_LCONTROL 0xA2
#define VK_RCONTROL 0xA3

namespace hz {

using LibHandle = void*;

inline const char* SharedLibExt() {
#if defined(__APPLE__)
    return ".dylib";
#else
    return ".so";
#endif
}

inline std::string ExeDirUtf8() {
    char buf[PATH_MAX * 2] = {};
#if defined(__APPLE__)
    uint32_t sz = (uint32_t)sizeof(buf);
    if (_NSGetExecutablePath(buf, &sz) != 0) return ".";
    char real[PATH_MAX] = {};
    std::string p = realpath(buf, real) ? real : buf;
#else
    ssize_t n = readlink("/proc/self/exe", buf, sizeof(buf) - 1);
    if (n <= 0) return ".";
    buf[n] = '\0';
    std::string p(buf);
#endif
    size_t slash = p.find_last_of('/');
    return slash == std::string::npos ? "." : p.substr(0, slash);
}

inline LibHandle OpenLib(const std::string& path, std::string* err = nullptr) {
    void* h = dlopen(path.c_str(), RTLD_NOW | RTLD_LOCAL);
    if (!h && err) {
        const char* e = dlerror();
        *err = e ? e : "dlopen failed";
    }
    return h;
}

inline void* FindSym(LibHandle h, const char* name) { return h ? dlsym(h, name) : nullptr; }
inline void CloseLib(LibHandle h) { if (h) dlclose(h); }

}  // namespace hz

#endif
