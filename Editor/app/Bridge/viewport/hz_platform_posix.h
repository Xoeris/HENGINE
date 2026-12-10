// Linux / macOS platform layer for hengine_viewport.cpp (Windows uses <windows.h> + <GL/gl.h> + WGL).
//
// There is no window here: the viewport renders into its own offscreen framebuffer and the engine copies each
// frame to the editor (Aetheris_Viewport_RenderOffscreen). The GL context is headless:
//   Linux  - EGL (libEGL.so.1), desktop OpenGL 3.3 core, on the session's display or Mesa's surfaceless platform
//   macOS  - CGL (OpenGL.framework), 3.2+ core profile (the system gives 4.1)
// Nothing is linked at build time: libraries are opened with dlopen and every GL entry point, including the
// OpenGL 1.1 ones Windows gets from opengl32.lib, is looked up at run time. So the library builds from any host
// (zig c++ cross-compiles it from Windows) with no GL headers or SDKs, and loads on machines without GPU drivers
// (context creation then fails and the viewport stays blank instead of the engine failing to start).
#pragma once

#include <dlfcn.h>
#include <chrono>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <functional>
#include <thread>

// ── Win32 names the shared code uses ──
#define __declspec(x) __attribute__((visibility("default")))
#define APIENTRY
#define WINAPI
typedef int BOOL;
typedef unsigned long DWORD;
typedef void* HWND;
typedef void* HDC;
typedef void* HGLRC;
struct RECT { long left, top, right, bottom; };
union LARGE_INTEGER { long long QuadPart; };

static inline DWORD GetCurrentThreadId() {
    return (DWORD)(std::hash<std::thread::id>{}(std::this_thread::get_id()) | 1u);   // never 0 ("no thread")
}
static inline BOOL GetClientRect(HWND, RECT*) { return 0; }   // no window: the size comes from AttachOffscreen
static inline BOOL QueryPerformanceCounter(LARGE_INTEGER* v) {
    v->QuadPart = std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
    return 1;
}
static inline BOOL QueryPerformanceFrequency(LARGE_INTEGER* v) { v->QuadPart = 1000000000LL; return 1; }
static inline BOOL SwapBuffers(HDC) { return 1; }
static inline void OutputDebugStringA(const char* s) { std::fputs(s, stderr); }
static inline unsigned long long GetTickCount64() {
    return (unsigned long long)std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
}
// MSVC's bounded copy with _TRUNCATE: always NUL-terminates, cuts what doesn't fit
#define _TRUNCATE ((size_t)-1)
static inline int strncpy_s(char* dst, size_t size, const char* src, size_t) {
    if (!dst || size == 0) return 22;
    size_t n = std::strlen(src);
    if (n >= size) n = size - 1;
    std::memcpy(dst, src, n);
    dst[n] = 0;
    return 0;
}
static inline int fopen_s(FILE** f, const char* path, const char* mode) {
    if (!f) return 22;
    *f = std::fopen(path, mode);
    return *f ? 0 : 1;
}

// ── OpenGL types and the 1.1 constants <GL/gl.h> would give ──
typedef unsigned int GLenum;
typedef unsigned int GLuint;
typedef int GLint;
typedef int GLsizei;
typedef unsigned char GLboolean;
typedef float GLfloat;
typedef float GLclampf;
typedef double GLdouble;
typedef unsigned int GLbitfield;
typedef unsigned char GLubyte;
typedef void GLvoid;

#ifndef GL_FALSE
#define GL_FALSE 0
#define GL_TRUE 1
#define GL_NONE 0
#define GL_ZERO 0
#define GL_POINTS 0x0000
#define GL_LINES 0x0001
#define GL_TRIANGLES 0x0004
#define GL_ONE 1
#define GL_SRC_ALPHA 0x0302
#define GL_ONE_MINUS_SRC_ALPHA 0x0303
#define GL_LEQUAL 0x0203
#define GL_FRONT_AND_BACK 0x0408
#define GL_CULL_FACE 0x0B44
#define GL_DEPTH_TEST 0x0B71
#define GL_VIEWPORT 0x0BA2
#define GL_BLEND 0x0BE2
#define GL_SCISSOR_BOX 0x0C10
#define GL_SCISSOR_TEST 0x0C11
#define GL_COLOR_CLEAR_VALUE 0x0C22
#define GL_TEXTURE_2D 0x0DE1
#define GL_UNSIGNED_BYTE 0x1401
#define GL_UNSIGNED_INT 0x1405
#define GL_FLOAT 0x1406
#define GL_DEPTH_COMPONENT 0x1902
#define GL_RGB 0x1907
#define GL_RGBA 0x1908
#define GL_LINE 0x1B01
#define GL_FILL 0x1B02
#define GL_NEAREST 0x2600
#define GL_LINEAR 0x2601
#define GL_LINEAR_MIPMAP_LINEAR 0x2703
#define GL_TEXTURE_MAG_FILTER 0x2800
#define GL_TEXTURE_MIN_FILTER 0x2801
#define GL_TEXTURE_WRAP_S 0x2802
#define GL_TEXTURE_WRAP_T 0x2803
#define GL_REPEAT 0x2901
#define GL_POLYGON_OFFSET_LINE 0x2A02
#define GL_POLYGON_OFFSET_FILL 0x8037
#define GL_DEPTH_BUFFER_BIT 0x00000100
#define GL_COLOR_BUFFER_BIT 0x00004000
#define GL_BACK 0x0405
#define GL_VENDOR 0x1F00
#define GL_RENDERER 0x1F01
#define GL_VERSION 0x1F02
#endif
#ifndef GL_RGB32F
#define GL_RGB32F 0x8815
#endif

// ── run-time symbol lookup ──
namespace hzposix {
inline void*& GLLib() { static void* h = nullptr; return h; }
#if defined(__APPLE__)
inline void* Open() {
    if (!GLLib()) GLLib() = dlopen("/System/Library/Frameworks/OpenGL.framework/OpenGL", RTLD_NOW | RTLD_GLOBAL);
    return GLLib();
}
inline void* GetProc(const char* name) { return Open() ? dlsym(GLLib(), name) : nullptr; }
#else
typedef void* (*PFN_eglGetProcAddress)(const char*);
inline void*& EGLLib() { static void* h = nullptr; return h; }
inline void* GetProc(const char* name) {
    if (!EGLLib()) EGLLib() = dlopen("libEGL.so.1", RTLD_NOW | RTLD_GLOBAL);
    if (!GLLib()) {
        GLLib() = dlopen("libOpenGL.so.0", RTLD_NOW | RTLD_GLOBAL);   // GLVND
        if (!GLLib()) GLLib() = dlopen("libGL.so.1", RTLD_NOW | RTLD_GLOBAL);
    }
    void* p = GLLib() ? dlsym(GLLib(), name) : nullptr;
    if (!p && EGLLib()) {
        static auto gpa = (PFN_eglGetProcAddress)dlsym(EGLLib(), "eglGetProcAddress");
        if (gpa) p = gpa(name);
    }
    return p;
}
#endif
}  // namespace hzposix

#define wglGetProcAddress(name) hzposix::GetProc(name)

// ── OpenGL 1.1 entry points (opengl32.lib exports these on Windows) ──
#define HZ_GL11_FUNCS(X) \
    X(void, glBindTexture, (GLenum, GLuint)) \
    X(void, glBlendFunc, (GLenum, GLenum)) \
    X(void, glClear, (GLbitfield)) \
    X(void, glClearColor, (GLclampf, GLclampf, GLclampf, GLclampf)) \
    X(void, glColorMask, (GLboolean, GLboolean, GLboolean, GLboolean)) \
    X(void, glCopyTexSubImage2D, (GLenum, GLint, GLint, GLint, GLint, GLint, GLsizei, GLsizei)) \
    X(void, glDeleteTextures, (GLsizei, const GLuint*)) \
    X(void, glDepthFunc, (GLenum)) \
    X(void, glDepthMask, (GLboolean)) \
    X(void, glDisable, (GLenum)) \
    X(void, glDrawArrays, (GLenum, GLint, GLsizei)) \
    X(void, glDrawBuffer, (GLenum)) \
    X(void, glEnable, (GLenum)) \
    X(void, glGenTextures, (GLsizei, GLuint*)) \
    X(void, glGetFloatv, (GLenum, GLfloat*)) \
    X(void, glGetIntegerv, (GLenum, GLint*)) \
    X(const GLubyte*, glGetString, (GLenum)) \
    X(GLboolean, glIsEnabled, (GLenum)) \
    X(void, glLineWidth, (GLfloat)) \
    X(void, glPointSize, (GLfloat)) \
    X(void, glPolygonMode, (GLenum, GLenum)) \
    X(void, glPolygonOffset, (GLfloat, GLfloat)) \
    X(void, glReadBuffer, (GLenum)) \
    X(void, glReadPixels, (GLint, GLint, GLsizei, GLsizei, GLenum, GLenum, void*)) \
    X(void, glScissor, (GLint, GLint, GLsizei, GLsizei)) \
    X(void, glTexImage2D, (GLenum, GLint, GLint, GLsizei, GLsizei, GLint, GLenum, GLenum, const void*)) \
    X(void, glTexParameteri, (GLenum, GLenum, GLint)) \
    X(void, glViewport, (GLint, GLint, GLsizei, GLsizei))

#define HZ11_DECLARE(ret, name, args) typedef ret (*PFN11_##name) args; static PFN11_##name hz11_##name = nullptr;
HZ_GL11_FUNCS(HZ11_DECLARE)
#undef HZ11_DECLARE

static inline bool LoadGL11() {
    bool ok = true;
#define HZ11_LOAD(ret, name, args) hz11_##name = (PFN11_##name)hzposix::GetProc(#name); if (!hz11_##name) ok = false;
    HZ_GL11_FUNCS(HZ11_LOAD)
#undef HZ11_LOAD
    return ok;
}

#define glBindTexture hz11_glBindTexture
#define glBlendFunc hz11_glBlendFunc
#define glClear hz11_glClear
#define glClearColor hz11_glClearColor
#define glColorMask hz11_glColorMask
#define glCopyTexSubImage2D hz11_glCopyTexSubImage2D
#define glDeleteTextures hz11_glDeleteTextures
#define glDepthFunc hz11_glDepthFunc
#define glDepthMask hz11_glDepthMask
#define glDisable hz11_glDisable
#define glDrawArrays hz11_glDrawArrays
#define glDrawBuffer hz11_glDrawBuffer
#define glEnable hz11_glEnable
#define glGenTextures hz11_glGenTextures
#define glGetFloatv hz11_glGetFloatv
#define glGetIntegerv hz11_glGetIntegerv
#define glGetString hz11_glGetString
#define glIsEnabled hz11_glIsEnabled
#define glLineWidth hz11_glLineWidth
#define glPointSize hz11_glPointSize
#define glPolygonMode hz11_glPolygonMode
#define glPolygonOffset hz11_glPolygonOffset
#define glReadBuffer hz11_glReadBuffer
#define glReadPixels hz11_glReadPixels
#define glScissor hz11_glScissor
#define glTexImage2D hz11_glTexImage2D
#define glTexParameteri hz11_glTexParameteri
#define glViewport hz11_glViewport

// ── headless context ──
namespace hzposix {
#if defined(__APPLE__)
typedef int (*PFN_CGLChoosePixelFormat)(const int*, void**, int*);
typedef int (*PFN_CGLCreateContext)(void*, void*, void**);
typedef int (*PFN_CGLSetCurrentContext)(void*);
typedef int (*PFN_CGLDestroyPixelFormat)(void*);

inline bool CreateContext(const char** err) {
    if (!Open()) { *err = "OpenGL.framework not found"; return false; }
    auto choose = (PFN_CGLChoosePixelFormat)dlsym(GLLib(), "CGLChoosePixelFormat");
    auto create = (PFN_CGLCreateContext)dlsym(GLLib(), "CGLCreateContext");
    auto makeCurrent = (PFN_CGLSetCurrentContext)dlsym(GLLib(), "CGLSetCurrentContext");
    auto destroyPf = (PFN_CGLDestroyPixelFormat)dlsym(GLLib(), "CGLDestroyPixelFormat");
    if (!choose || !create || !makeCurrent) { *err = "CGL entry points missing"; return false; }
    // kCGLPFAOpenGLProfile = 99 (kCGLOGLPVersion_3_2_Core = 0x3200), kCGLPFAColorSize = 8, kCGLPFADepthSize = 12,
    // kCGLPFAAccelerated = 73, kCGLPFAAllowOfflineRenderers = 96
    const int attrs[] = {99, 0x3200, 8, 24, 12, 24, 73, 96, 0};
    const int attrsSoft[] = {99, 0x3200, 8, 24, 12, 24, 96, 0};
    void* pf = nullptr; int n = 0;
    if (choose(attrs, &pf, &n) != 0 || !pf) { pf = nullptr; choose(attrsSoft, &pf, &n); }
    if (!pf) { *err = "no OpenGL 3.2 core pixel format"; return false; }
    void* ctx = nullptr;
    int rc = create(pf, nullptr, &ctx);
    if (destroyPf) destroyPf(pf);
    if (rc != 0 || !ctx) { *err = "CGLCreateContext failed"; return false; }
    if (makeCurrent(ctx) != 0) { *err = "CGLSetCurrentContext failed"; return false; }
    return true;
}
#else
typedef void* EGLDisplay;
typedef void* EGLConfig;
typedef void* EGLContext;
typedef void* EGLSurface;
typedef void* EGLDeviceEXT;
typedef int EGLint;
typedef unsigned int EGLBoolean;
typedef EGLDisplay (*PFN_eglGetDisplay)(void*);
typedef EGLBoolean (*PFN_eglInitialize)(EGLDisplay, EGLint*, EGLint*);
typedef EGLBoolean (*PFN_eglTerminate)(EGLDisplay);
typedef EGLBoolean (*PFN_eglBindAPI)(unsigned int);
typedef EGLBoolean (*PFN_eglChooseConfig)(EGLDisplay, const EGLint*, EGLConfig*, EGLint, EGLint*);
typedef EGLContext (*PFN_eglCreateContext)(EGLDisplay, EGLConfig, EGLContext, const EGLint*);
typedef EGLBoolean (*PFN_eglDestroyContext)(EGLDisplay, EGLContext);
typedef EGLSurface (*PFN_eglCreatePbufferSurface)(EGLDisplay, EGLConfig, const EGLint*);
typedef EGLBoolean (*PFN_eglDestroySurface)(EGLDisplay, EGLSurface);
typedef EGLBoolean (*PFN_eglMakeCurrent)(EGLDisplay, EGLSurface, EGLSurface, EGLContext);
typedef void* (*PFN_eglGetPlatformDisplayEXT)(unsigned int, void*, const EGLint*);
typedef EGLBoolean (*PFN_eglQueryDevicesEXT)(EGLint, EGLDeviceEXT*, EGLint*);

inline int ScoreRenderer(const char* renderer, const char* vendor) {
    auto containsCI = [](const char* hay, const char* needle) -> bool {
        if (!hay || !needle) return false;
        size_t nlen = std::strlen(needle);
        for (const char* p = hay; *p; ++p) {
            size_t i = 0;
            while (i < nlen && p[i]) {
                char a = p[i] >= 'A' && p[i] <= 'Z' ? (char)(p[i] + 32) : p[i];
                char b = needle[i] >= 'A' && needle[i] <= 'Z' ? (char)(needle[i] + 32) : needle[i];
                if (a != b) break;
                ++i;
            }
            if (i == nlen) return true;
        }
        return false;
    };
    if (containsCI(renderer, "llvmpipe") || containsCI(renderer, "softpipe") ||
        containsCI(renderer, "swrast") || containsCI(renderer, "lavapipe"))
        return 1;  // CPU software fallback
    if (containsCI(renderer, "nvidia") || containsCI(vendor, "nvidia") ||
        containsCI(renderer, "geforce") || containsCI(renderer, "rtx") ||
        containsCI(renderer, "quadro") || containsCI(renderer, "radeon") ||
        containsCI(vendor, "amd") || containsCI(vendor, "ati"))
        return 3;  // discrete hardware GPU (highest priority)
    return 2;      // integrated / mobile hardware GPU (Intel Iris Xe, Mali, Adreno, etc.)
}

inline bool CreateContext(const char** err) {
    if (!EGLLib()) EGLLib() = dlopen("libEGL.so.1", RTLD_NOW | RTLD_GLOBAL);
    if (!EGLLib()) { *err = "libEGL.so.1 not found (install the GPU driver / Mesa EGL)"; return false; }
#define HZ_EGL(name) auto name = (PFN_##name)dlsym(EGLLib(), #name)
    HZ_EGL(eglGetDisplay); HZ_EGL(eglInitialize); HZ_EGL(eglTerminate); HZ_EGL(eglBindAPI);
    HZ_EGL(eglChooseConfig); HZ_EGL(eglCreateContext); HZ_EGL(eglDestroyContext);
    HZ_EGL(eglCreatePbufferSurface); HZ_EGL(eglDestroySurface); HZ_EGL(eglMakeCurrent);
#undef HZ_EGL
    if (!eglGetDisplay || !eglInitialize || !eglBindAPI || !eglChooseConfig || !eglCreateContext || !eglMakeCurrent) {
        *err = "EGL entry points missing"; return false;
    }
    auto getPlatformDisplayEXT = (PFN_eglGetPlatformDisplayEXT)GetProc("eglGetPlatformDisplayEXT");
    auto queryDevicesEXT = (PFN_eglQueryDevicesEXT)GetProc("eglQueryDevicesEXT");

    const unsigned EGL_OPENGL_API = 0x30A2;
    const unsigned EGL_PLATFORM_DEVICE_EXT = 0x313F;
    const unsigned EGL_PLATFORM_SURFACELESS_MESA = 0x31DD;
    const EGLint EGL_NONE = 0x3038;

    // Build ordered candidate EGL displays:
    //   1. Hardware EGL devices via EGL_EXT_device_enumeration (finds discrete NVIDIA/AMD and Intel GPUs directly,
    //      completely avoiding XWayland's DRI3-less llvmpipe software fallback!)
    //   2. EGL_PLATFORM_SURFACELESS_MESA (headless GPU rendering)
    //   3. Session default display (last resort)
    EGLDisplay candidates[16] = {};
    int candCount = 0;
    auto pushUnique = [&](EGLDisplay d) {
        if (!d || candCount >= 16) return;
        for (int i = 0; i < candCount; ++i) if (candidates[i] == d) return;
        candidates[candCount++] = d;
    };

    if (queryDevicesEXT && getPlatformDisplayEXT) {
        EGLDeviceEXT devs[12] = {};
        EGLint numDevs = 0;
        if (queryDevicesEXT(12, devs, &numDevs) && numDevs > 0) {
            for (EGLint i = 0; i < numDevs; ++i)
                pushUnique(getPlatformDisplayEXT(EGL_PLATFORM_DEVICE_EXT, devs[i], nullptr));
        }
    }
    if (getPlatformDisplayEXT)
        pushUnique(getPlatformDisplayEXT(EGL_PLATFORM_SURFACELESS_MESA, nullptr, nullptr));
    pushUnique(eglGetDisplay(nullptr));

    // Request highest OpenGL Core version first (4.6 -> 4.5 -> 4.3 for Aetheris/Volcane compute shaders -> 3.3 fallback)
    const EGLint ctx46[] = {0x3098, 4, 0x30FB, 6, 0x30FD, 1, EGL_NONE};
    const EGLint ctx45[] = {0x3098, 4, 0x30FB, 5, 0x30FD, 1, EGL_NONE};
    const EGLint ctx43[] = {0x3098, 4, 0x30FB, 3, 0x30FD, 1, EGL_NONE};
    const EGLint ctx33[] = {0x3098, 3, 0x30FB, 3, 0x30FD, 1, EGL_NONE};
    const EGLint ctx33c[] = {0x3098, 3, 0x30FB, 3, 0x30FD, 2, EGL_NONE};
    const EGLint* ctxAttempts[] = {ctx46, ctx45, ctx43, ctx33, ctx33c, nullptr};

    const EGLint withPbuffer[] = {0x3033, 1, 0x3040, 8, 0x3024, 8, 0x3023, 8, 0x3022, 8, 0x3021, 8, 0x3025, 24, EGL_NONE};
    const EGLint anySurface[] = {0x3040, 8, 0x3024, 8, 0x3023, 8, 0x3022, 8, EGL_NONE};

    EGLDisplay bestDpy = nullptr;
    EGLSurface bestSurf = nullptr;
    EGLContext bestCtx = nullptr;
    int bestScore = 0;
    char bestInfo[256] = {};

    auto releaseCtx = [&](EGLDisplay d, EGLSurface s, EGLContext c) {
        if (!d) return;
        eglMakeCurrent(d, nullptr, nullptr, nullptr);
        if (s && eglDestroySurface) eglDestroySurface(d, s);
        if (c && eglDestroyContext) eglDestroyContext(d, c);
    };

    for (int i = 0; i < candCount; ++i) {
        EGLDisplay dpy = candidates[i];
        EGLint major = 0, minor = 0;
        if (!eglInitialize(dpy, &major, &minor)) continue;
        if (!eglBindAPI(EGL_OPENGL_API)) continue;

        EGLConfig cfg = nullptr;
        EGLint n = 0;
        bool hasPbuffer = eglChooseConfig(dpy, withPbuffer, &cfg, 1, &n) && n > 0;
        if (!hasPbuffer && !(eglChooseConfig(dpy, anySurface, &cfg, 1, &n) && n > 0)) continue;

        EGLContext ctx = nullptr;
        for (const EGLint* attrs : ctxAttempts) {
            ctx = eglCreateContext(dpy, cfg, nullptr, attrs);
            if (ctx) break;
        }
        if (!ctx) continue;

        // Try surfaceless first (lowest overhead on NVIDIA & Mesa); fall back to tiny pbuffer if required.
        EGLSurface surf = nullptr;
        bool madeCurrent = eglMakeCurrent(dpy, nullptr, nullptr, ctx) != 0;
        if (!madeCurrent && hasPbuffer && eglCreatePbufferSurface) {
            const EGLint pbSize[] = {0x3057, 16, 0x3056, 16, EGL_NONE};
            surf = eglCreatePbufferSurface(dpy, cfg, pbSize);
            if (surf) madeCurrent = eglMakeCurrent(dpy, surf, surf, ctx) != 0;
        }
        if (!madeCurrent) {
            releaseCtx(dpy, surf, ctx);
            continue;
        }

        auto getStr = (const GLubyte* (*)(GLenum))GetProc("glGetString");
        const char* ren = getStr ? (const char*)getStr(GL_RENDERER) : "";
        const char* ven = getStr ? (const char*)getStr(GL_VENDOR) : "";
        const char* ver = getStr ? (const char*)getStr(GL_VERSION) : "";
        int score = ScoreRenderer(ren, ven);

        if (score > bestScore) {
            if (bestCtx) releaseCtx(bestDpy, bestSurf, bestCtx);
            bestDpy = dpy; bestSurf = surf; bestCtx = ctx; bestScore = score;
            std::snprintf(bestInfo, sizeof bestInfo, "%s (%s)", ren ? ren : "unknown", ver ? ver : "?");
            if (bestScore >= 3) break;  // found discrete hardware GPU (e.g., NVIDIA RTX / AMD Radeon)
        } else {
            releaseCtx(dpy, surf, ctx);
        }
    }

    if (bestCtx && eglMakeCurrent(bestDpy, bestSurf, bestSurf, bestCtx)) {
        std::fprintf(stderr, "[viewport] Hardware EGL context: %s (tier=%d)\n", bestInfo, bestScore);
        return true;
    }
    *err = "no EGL display could create an OpenGL context";
    return false;
}
#endif
}  // namespace hzposix
