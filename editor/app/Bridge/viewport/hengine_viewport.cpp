// HENGINEViewport.dll - triangle-mesh OpenGL renderer for the editor viewport.
//
// Replaces the prebuilt HENGINEBridge.dll viewport, which is a compute-shader SDF ray-marcher over a
// hard-coded scene (one analytic box) and so can never show edited geometry. Exports the same
// Aetheris_Viewport_* C API that scripts/__boot__.py binds via ctypes, plus:
//   Aetheris_Viewport_SetEntityMesh - replace an entity's triangle mesh (edited geometry)
//   Aetheris_Viewport_ReadPixels     - render one frame offscreen and copy it out (headless tests/export)
//   Aetheris_Viewport_SculptAt / SetBrushCursor / SetSculptMode / GetEntityMesh - sculpt brush on the
//                                      selected entity's mesh (draw, inflate, smooth, flatten)
//   Aetheris_Viewport_SetEmitter* / StepParticles / GetParticleStats - one CPU particle emitter drawn as
//                                      camera-facing soft sprites (additive or alpha blended)
//   Aetheris_Viewport_SetEntityMaterial / GetMaterialStatus - per-entity GLSL material (from the editor's
//                                      shader graph); compiled lazily on the render thread
//   Aetheris_Viewport_SetEntityPoly / GetEntityPoly / Edit* - polygon meshes and Blender-style Edit Mode
//                                      (selection, G/R/S, extrude, inset, bevel, loop cut, ...; see edit_mesh.h)
//
// Threading: __boot__.py calls into this DLL from three threads - the Win32 message thread (WM_PAINT ->
// Present), the stdin command thread (Attach, camera, picking, transforms) and a render thread
// (RenderFrame + Present every few ms). Every OpenGL call happens on whichever thread first calls
// RenderFrame; all other exports only mutate scene state under g_mutex, and meshes are uploaded to the
// GPU lazily on the render thread.
//
// Conventions: Y-up, right-handed; entity rotation is XYZ Euler in degrees applied as Rz*Ry*Rx; mouse
// coordinates are physical pixels relative to the viewport window's client area.
//
// Platforms: on Windows the engine hands over a child HWND and frames are presented with WGL. On Linux and
// macOS (hz_platform_posix.h) there is no window: AttachOffscreen sets the size, the context is a headless
// EGL / CGL one, and RenderOffscreen renders a frame and copies it out for the editor to display.
#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <GL/gl.h>
#else
#include "hz_platform_posix.h"
#endif
#include <cmath>
#include <array>
#include <cstdio>
#include <cstring>
#include <cstdint>
#include <mutex>
#include <atomic>
#include <string>
#include <vector>
#include <map>
#include <algorithm>
#include <functional>

#include "edit_mesh.h"

// ── Minimal GL 3.x loader (opengl32.lib only exports GL 1.1) ─────────────────────────────────────
typedef char GLchar;
typedef ptrdiff_t GLsizeiptr;
#define GL_ARRAY_BUFFER 0x8892
#define GL_STATIC_DRAW 0x88E4
#define GL_STREAM_DRAW 0x88E0
#define GL_FRAGMENT_SHADER 0x8B30
#define GL_VERTEX_SHADER 0x8B31
#define GL_COMPILE_STATUS 0x8B81
#define GL_LINK_STATUS 0x8B82
#define GL_FRAMEBUFFER 0x8D40
#define GL_READ_FRAMEBUFFER 0x8CA8
#define GL_DRAW_FRAMEBUFFER 0x8CA9
#define GL_RENDERBUFFER 0x8D41
#define GL_COLOR_ATTACHMENT0 0x8CE0
#define GL_DEPTH_ATTACHMENT 0x8D00
#define GL_FRAMEBUFFER_COMPLETE 0x8CD5
#define GL_DEPTH_COMPONENT24 0x81A6
#define GL_RGBA8 0x8058
#define GL_MULTISAMPLE 0x809D
#ifndef GL_PIXEL_PACK_BUFFER
#define GL_PIXEL_PACK_BUFFER 0x88EB
#endif
#ifndef GL_STREAM_READ
#define GL_STREAM_READ 0x88E1
#endif
#ifndef GL_MAP_READ_BIT
#define GL_MAP_READ_BIT 0x0001
#endif
typedef ptrdiff_t GLintptr;

#define HZ_GL_FUNCS(X) \
    X(GLuint, glCreateShader, (GLenum)) \
    X(void, glShaderSource, (GLuint, GLsizei, const GLchar* const*, const GLint*)) \
    X(void, glCompileShader, (GLuint)) \
    X(void, glGetShaderiv, (GLuint, GLenum, GLint*)) \
    X(void, glGetShaderInfoLog, (GLuint, GLsizei, GLsizei*, GLchar*)) \
    X(GLuint, glCreateProgram, (void)) \
    X(void, glAttachShader, (GLuint, GLuint)) \
    X(void, glLinkProgram, (GLuint)) \
    X(void, glGetProgramiv, (GLuint, GLenum, GLint*)) \
    X(void, glUseProgram, (GLuint)) \
    X(void, glDeleteProgram, (GLuint)) \
    X(void, glDeleteShader, (GLuint)) \
    X(void, glGetProgramInfoLog, (GLuint, GLsizei, GLsizei*, GLchar*)) \
    X(GLint, glGetUniformLocation, (GLuint, const GLchar*)) \
    X(void, glUniformMatrix4fv, (GLint, GLsizei, GLboolean, const GLfloat*)) \
    X(void, glUniform2fv, (GLint, GLsizei, const GLfloat*)) \
    X(void, glUniform3fv, (GLint, GLsizei, const GLfloat*)) \
    X(void, glUniform4fv, (GLint, GLsizei, const GLfloat*)) \
    X(void, glUniform1i, (GLint, GLint)) \
    X(void, glUniform1iv, (GLint, GLsizei, const GLint*)) \
    X(void, glFramebufferTextureLayer, (GLenum, GLenum, GLuint, GLint, GLint)) \
    X(void, glUniform1f, (GLint, GLfloat)) \
    X(void, glGenVertexArrays, (GLsizei, GLuint*)) \
    X(void, glBindVertexArray, (GLuint)) \
    X(void, glDeleteVertexArrays, (GLsizei, const GLuint*)) \
    X(void, glGenBuffers, (GLsizei, GLuint*)) \
    X(void, glBindBuffer, (GLenum, GLuint)) \
    X(void, glBufferData, (GLenum, GLsizeiptr, const void*, GLenum)) \
    X(void, glDeleteBuffers, (GLsizei, const GLuint*)) \
    X(void, glVertexAttribPointer, (GLuint, GLint, GLenum, GLboolean, GLsizei, const void*)) \
    X(void, glEnableVertexAttribArray, (GLuint)) \
    X(void, glGenFramebuffers, (GLsizei, GLuint*)) \
    X(void, glBindFramebuffer, (GLenum, GLuint)) \
    X(void, glDeleteFramebuffers, (GLsizei, const GLuint*)) \
    X(GLenum, glCheckFramebufferStatus, (GLenum)) \
    X(void, glFramebufferRenderbuffer, (GLenum, GLenum, GLenum, GLuint)) \
    X(void, glGenRenderbuffers, (GLsizei, GLuint*)) \
    X(void, glBindRenderbuffer, (GLenum, GLuint)) \
    X(void, glDeleteRenderbuffers, (GLsizei, const GLuint*)) \
    X(void, glRenderbufferStorageMultisample, (GLenum, GLsizei, GLenum, GLsizei, GLsizei)) \
    X(void, glBlitFramebuffer, (GLint, GLint, GLint, GLint, GLint, GLint, GLint, GLint, GLbitfield, GLenum)) \
    X(void, glActiveTexture, (GLenum)) \
    X(void, glTexImage3D, (GLenum, GLint, GLint, GLsizei, GLsizei, GLsizei, GLint, GLenum, GLenum, const void*)) \
    X(void, glFramebufferTexture2D, (GLenum, GLenum, GLenum, GLuint, GLint)) \
    X(void, glDrawBuffers, (GLsizei, const GLenum*)) \
    X(void, glGenerateMipmap, (GLenum))

#define HZ_DECLARE(ret, name, args) typedef ret(APIENTRY* PFN_##name) args; static PFN_##name p_##name = nullptr;
HZ_GL_FUNCS(HZ_DECLARE)
#undef HZ_DECLARE

typedef void*(APIENTRY* PFN_glMapBufferRange)(GLenum, GLintptr, GLsizeiptr, GLbitfield);
typedef GLboolean(APIENTRY* PFN_glUnmapBuffer)(GLenum);
static PFN_glMapBufferRange p_glMapBufferRange = nullptr;
static PFN_glUnmapBuffer p_glUnmapBuffer = nullptr;

static bool LoadGL() {
    bool ok = true;
#define HZ_LOAD(ret, name, args) \
    p_##name = (PFN_##name)wglGetProcAddress(#name); \
    if (!p_##name) ok = false;
    HZ_GL_FUNCS(HZ_LOAD)
#undef HZ_LOAD
    p_glMapBufferRange = (PFN_glMapBufferRange)wglGetProcAddress("glMapBufferRange");
    p_glUnmapBuffer = (PFN_glUnmapBuffer)wglGetProcAddress("glUnmapBuffer");
    return ok;
}

// ── Math ─────────────────────────────────────────────────────────────────────────────────────────
// The viewport shares the Aetheris render engine's vector type, so scene snapshots need no conversion.
#include "../../../intern/aetheris/aetheris.h"
using aetheris::V3;
using aetheris::v3;
using aetheris::dot;
using aetheris::cross;
using aetheris::len;
using aetheris::norm;
static const float kDeg = 3.14159265358979f / 180.0f;

struct M4 { float m[16]; };  // column-major, m[col*4+row]
static M4 Identity() { M4 r{}; r.m[0] = r.m[5] = r.m[10] = r.m[15] = 1; return r; }
static M4 Mul(const M4& a, const M4& b) {
    M4 r{};
    for (int c = 0; c < 4; ++c)
        for (int rr = 0; rr < 4; ++rr) {
            float s = 0;
            for (int k = 0; k < 4; ++k) s += a.m[k * 4 + rr] * b.m[c * 4 + k];
            r.m[c * 4 + rr] = s;
        }
    return r;
}
static V3 XformPoint(const M4& a, V3 p) {
    return {a.m[0] * p.x + a.m[4] * p.y + a.m[8] * p.z + a.m[12],
            a.m[1] * p.x + a.m[5] * p.y + a.m[9] * p.z + a.m[13],
            a.m[2] * p.x + a.m[6] * p.y + a.m[10] * p.z + a.m[14]};
}
static bool Project(const M4& vp, V3 p, int w, int h, float& sx, float& sy) {
    float x = vp.m[0] * p.x + vp.m[4] * p.y + vp.m[8] * p.z + vp.m[12];
    float y = vp.m[1] * p.x + vp.m[5] * p.y + vp.m[9] * p.z + vp.m[13];
    float ww = vp.m[3] * p.x + vp.m[7] * p.y + vp.m[11] * p.z + vp.m[15];
    if (ww <= 1e-6f) return false;
    sx = (x / ww * 0.5f + 0.5f) * w;
    sy = (1.0f - (y / ww * 0.5f + 0.5f)) * h;  // window y grows downward
    return true;
}
static M4 Translate(V3 t) { M4 r = Identity(); r.m[12] = t.x; r.m[13] = t.y; r.m[14] = t.z; return r; }
static M4 Scale(V3 s) { M4 r = Identity(); r.m[0] = s.x; r.m[5] = s.y; r.m[10] = s.z; return r; }
static M4 RotAxis(int axis, float deg) {
    M4 r = Identity();
    float c = std::cos(deg * kDeg), s = std::sin(deg * kDeg);
    int a = (axis + 1) % 3, b = (axis + 2) % 3;
    r.m[a * 4 + a] = c; r.m[b * 4 + a] = -s;
    r.m[a * 4 + b] = s; r.m[b * 4 + b] = c;
    return r;
}
static M4 Perspective(float fovyDeg, float aspect, float zn, float zf) {
    M4 r{};
    float f = 1.0f / std::tan(fovyDeg * kDeg * 0.5f);
    r.m[0] = f / aspect; r.m[5] = f;
    r.m[10] = (zf + zn) / (zn - zf); r.m[11] = -1;
    r.m[14] = 2 * zf * zn / (zn - zf);
    return r;
}
static M4 LookAt(V3 eye, V3 target, V3 up) {
    V3 f = norm(target - eye), s = norm(cross(f, up)), u = cross(s, f);
    M4 r = Identity();
    r.m[0] = s.x; r.m[4] = s.y; r.m[8] = s.z;
    r.m[1] = u.x; r.m[5] = u.y; r.m[9] = u.z;
    r.m[2] = -f.x; r.m[6] = -f.y; r.m[10] = -f.z;
    r.m[12] = -dot(s, eye); r.m[13] = -dot(u, eye); r.m[14] = dot(f, eye);
    return r;
}

// ── Scene ────────────────────────────────────────────────────────────────────────────────────────
// A camera's lens / clipping / output / depth of field (viewport_camera.inc)
struct CamParams {
    float focal = 50, sensor = 36, clipStart = 0.1f, clipEnd = 1000, fstop = 2.8f, focusDist = 5;
    bool dof = false;
    int resX = 1920, resY = 1080;
};

struct Entity {
    bool iconHidden = false;    // SetEntityIconHidden: a light / sky icon and gizmo hidden, its effect stays
    bool renderHidden = false;  // SetEntityRenderHidden: drawn in the viewport, left out of the path-traced render
    bool hidden = false;        // SetEntityHidden (viewport_icons.inc): not drawn / picked / shadowed / traced
    std::string parentId;       // scene hierarchy parent id ("" = none)
    // lights (point / spot / sun / area): drawn as a small emissive sphere, lighting via kLitGLSL's light list
    int lightType = 0;          // 0 none, 1 point, 2 spot, 3 sun, 4 area (a large soft point)
    int vfxKind = 0;            // VFX object (viewport_vfx.inc): 0 none, 1 lightning, 2 fire, 3 water, 4 wind - drawn as an icon
    float lcol[3] = {1, 1, 1};
    float lpower = 1000;        // watts (point / spot / area) or strength (sun)
    float lradius = 0.1f;       // soft size
    float lspot = 45, lblend = 0.15f;   // spot cone angle (deg) and edge blend
    // cameras (CameraNode and any added ones)
    bool isCamera = false;
    CamParams camp;
    std::string id;
    V3 pos, rot, scl{1, 1, 1};
    float color[4] = {0.8f, 0.8f, 0.8f, 1.0f};
    bool emissive = false;
    std::vector<float> positions;  // indexed source mesh (local space), for picking
    std::vector<int> faces;
    std::vector<float> gpuData;    // expanded per-triangle pos+normal, uploaded on the render thread
    bool dirty = true;
    GLuint vao = 0, vbo = 0;
    int gpuVerts = 0;
    // custom material: GLSL snippet defining hz_material(...), compiled on the render thread
    enum MatState { MatNone = 0, MatPending = 1, MatOk = 2, MatError = 3 };
    std::string matSrc, matError;
    int matState = MatNone;
    GLuint matProg = 0;
    GLint mMVP = -1, mModel = -1, mLit = -1, mLightDir = -1, mEye = -1;
    // polygon (n-gon) mesh when the entity has one; its triangulation is what `positions`/`faces` hold,
    // with the same vertex indices
    hzedit::PolyMesh poly;
    bool hasPoly = false;
    std::vector<float> cornerUV;  // 2 floats per triangle corner, in `faces` order; empty = box projection
    struct Tex {
        std::vector<unsigned char> px; int w = 0, h = 0; GLuint id = 0; bool pending = false;
        std::vector<unsigned char> cpu; int cw = 0, ch = 0;   // kept for the path tracer
        uint32_t rev = 0;                                      // bumped on every image / video frame (the path tracers restart on it)
    };
    uint32_t rev = 0;              // bumped on every mesh / UV change (path tracer restarts)
    V3 bbMin{}, bbMax{}; size_t bbN = ~(size_t)0; uint32_t bbRev = ~0u;   // local bounding box of `positions` (cached for the shadow fit)
    // skinning (viewport_rig.inc): rest positions + 4 influences per vertex; bones overlay segments
    std::vector<float> skinRest, skinW;
    std::vector<int> skinIdx;
    bool skinOn = false;
    std::vector<float> boneSegs;
    int activeBone = -1;
    Tex tex[4];                    // material image textures (slots sampled as uTex0..uTex3)
    std::vector<float> mask;   // sculpt mask per vertex (0 = free, 1 = protected); cleared when the vertex count changes

    M4 Model() const {
        return Mul(Translate(pos), Mul(RotAxis(2, rot.z), Mul(RotAxis(1, rot.y), Mul(RotAxis(0, rot.x), Scale(scl)))));
    }
    // Smooth shading with a crease angle: each triangle corner gets the area-weighted average normal of
    // the triangles sharing that vertex whose facing is within kCreaseDeg of this triangle. Curved
    // regions (smoothed meshes, spheres) shade smoothly; hard edges like a box's 90-degree corners stay
    // crisp because across them the neighbouring faces are excluded.
    void SetMesh(const float* v, int vc, const int* f, int fc) {
        static const float kCreaseCos = std::cos(40.0f * kDeg);
        if ((size_t)vc * 3 != positions.size()) mask.clear();
        if (cornerUV.size() != (size_t)fc * 6) cornerUV.clear();   // UVs belong to the old triangles
        ++rev;
        // a new shape invalidates the skin's rest positions (SetEntityPose restores them after its own call)
        skinOn = false; skinIdx.clear(); skinW.clear(); skinRest.clear();
        positions.assign(v, v + (size_t)vc * 3);
        faces.assign(f, f + (size_t)fc * 3);

        std::vector<V3> area(fc), unit(fc);  // unnormalised (area-weighted) and unit face normals
        std::vector<std::vector<int>> vertFaces((size_t)vc);
        for (int t = 0; t < fc; ++t) {
            V3 p0 = Pos(f[t * 3]), p1 = Pos(f[t * 3 + 1]), p2 = Pos(f[t * 3 + 2]);
            area[t] = cross(p1 - p0, p2 - p0);
            unit[t] = norm(area[t]);
            for (int k = 0; k < 3; ++k) vertFaces[f[t * 3 + k]].push_back(t);
        }

        gpuData.clear();
        gpuData.reserve((size_t)fc * 24);
        bool haveUV = cornerUV.size() == (size_t)fc * 6;
        for (int t = 0; t < fc; ++t) {
            // box projection fallback: the triangle's dominant normal axis picks the projection plane
            V3 an = unit[t];
            int ax = std::fabs(an.x) > std::fabs(an.y) ? (std::fabs(an.x) > std::fabs(an.z) ? 0 : 2) : (std::fabs(an.y) > std::fabs(an.z) ? 1 : 2);
            for (int k = 0; k < 3; ++k) {
                int i = f[t * 3 + k];
                V3 n{};
                for (int o : vertFaces[i])
                    if (dot(unit[o], unit[t]) >= kCreaseCos) n = n + area[o];
                n = len(n) > 1e-12f ? norm(n) : unit[t];
                V3 p = Pos(i);
                float u, v;
                if (haveUV) { u = cornerUV[(size_t)(t * 3 + k) * 2]; v = cornerUV[(size_t)(t * 3 + k) * 2 + 1]; }
                else if (ax == 0) { u = p.z + 0.5f; v = p.y + 0.5f; }
                else if (ax == 1) { u = p.x + 0.5f; v = p.z + 0.5f; }
                else { u = p.x + 0.5f; v = p.y + 0.5f; }
                float d[8] = {p.x, p.y, p.z, n.x, n.y, n.z, u, v};
                gpuData.insert(gpuData.end(), d, d + 8);
            }
        }
        dirty = true;
    }
    // Replaces the corner UVs (count = 2 per triangle corner) and patches them into the GPU data.
    void SetUVs(const float* uv, size_t count) {
        size_t corners = faces.size();
        if (!uv || count != corners * 2) { cornerUV.clear(); }
        else cornerUV.assign(uv, uv + count);
        ++rev;
        if (gpuData.size() == corners * 8 && cornerUV.size() == corners * 2)
            for (size_t c = 0; c < corners; ++c) { gpuData[c * 8 + 6] = cornerUV[c * 2]; gpuData[c * 8 + 7] = cornerUV[c * 2 + 1]; }
        dirty = true;
    }
    V3 Pos(int i) const { return v3(positions[(size_t)i * 3], positions[(size_t)i * 3 + 1], positions[(size_t)i * 3 + 2]); }
};

static void AppendBox(std::vector<float>& v, std::vector<int>& f, V3 c, V3 h) {
    int base = (int)v.size() / 3;
    for (int i = 0; i < 8; ++i) {
        v.push_back(c.x + ((i & 1) ? h.x : -h.x));
        v.push_back(c.y + ((i & 2) ? h.y : -h.y));
        v.push_back(c.z + ((i & 4) ? h.z : -h.z));
    }
    // counter-clockwise seen from outside
    const int q[6][4] = {{0, 2, 3, 1}, {4, 5, 7, 6}, {0, 1, 5, 4}, {2, 6, 7, 3}, {0, 4, 6, 2}, {1, 3, 7, 5}};
    for (auto& s : q) {
        int t[6] = {s[0], s[1], s[2], s[0], s[2], s[3]};
        for (int k : t) f.push_back(base + k);
    }
}
static void AppendSphere(std::vector<float>& v, std::vector<int>& f, float r, int seg) {
    int base = (int)v.size() / 3;
    for (int i = 0; i <= seg; ++i) {
        float th = 3.14159265f * i / seg;
        for (int j = 0; j <= seg * 2; ++j) {
            float ph = 3.14159265f * j / seg;
            v.push_back(r * std::sin(th) * std::cos(ph));
            v.push_back(r * std::cos(th));
            v.push_back(r * std::sin(th) * std::sin(ph));
        }
    }
    int row = seg * 2 + 1;
    for (int i = 0; i < seg; ++i)
        for (int j = 0; j < seg * 2; ++j) {
            int a = base + i * row + j, b = a + row;
            int t[6] = {a, a + 1, b, a + 1, b + 1, b};
            f.insert(f.end(), t, t + 6);
        }
}

enum class GizmoMode { None, Move, Rotate, Scale };

// ── Particle emitter ─────────────────────────────────────────────────────────────────────────────
// One emitter, simulated on the CPU. Particles spawn at `pos` inside a cone of half-angle `spread`
// around +Y, fall under `gravity`, optionally bounce off the ground plane, and fade from colorStart to
// colorEnd over their life. The render thread advances it by real elapsed time while `playing`;
// StepParticles advances it by an exact dt (deterministic, for tests / scrubbing).
struct Particle { V3 p, v; float age, life; };
struct Emitter {
    bool enabled = false, playing = false;
    V3 pos = {0, 1.2f, 0};
    float rate = 120, speed = 3, spread = 20, gravity = -9.8f, lifetime = 2, size = 0.08f;
    float colorStart[4] = {1.0f, 0.75f, 0.25f, 1.0f}, colorEnd[4] = {0.9f, 0.15f, 0.05f, 0.0f};
    bool additive = true, collide = true;
    std::vector<Particle> ps;
    float spawnAcc = 0;
    uint32_t rng = 0x9E3779B9u;
    float Rand() {  // xorshift32 -> [0,1)
        rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
        return (rng >> 8) * (1.0f / 16777216.0f);
    }
    void Reset() { ps.clear(); spawnAcc = 0; rng = 0x9E3779B9u; }
    void Step(float dt) {
        if (dt <= 0) return;
        const size_t kMax = 20000;
        // age + integrate (semi-implicit Euler), drop the dead
        size_t n = 0;
        for (auto& q : ps) {
            q.age += dt;
            if (q.age >= q.life) continue;
            q.v.y += gravity * dt;
            q.p = q.p + q.v * dt;
            if (collide && q.p.y < 0) { q.p.y = 0; q.v.y = -q.v.y * 0.35f; q.v.x *= 0.8f; q.v.z *= 0.8f; }
            ps[n++] = q;
        }
        ps.resize(n);
        // emit
        spawnAcc += rate * dt;
        const float cosMax = std::cos(std::clamp(spread, 0.0f, 180.0f) * kDeg);
        while (spawnAcc >= 1.0f) {
            spawnAcc -= 1.0f;
            if (ps.size() >= kMax) continue;
            float ct = 1.0f - Rand() * (1.0f - cosMax), st = std::sqrt(std::max(0.0f, 1.0f - ct * ct));
            float ph = Rand() * 6.2831853f;
            V3 dir = v3(st * std::cos(ph), ct, st * std::sin(ph));
            float sp = speed * (0.8f + 0.4f * Rand());
            float life = lifetime * (0.8f + 0.4f * Rand());
            // spread the spawn time over the step so bursts don't all start from the same point
            float back = Rand() * dt;
            Particle q{pos + dir * (sp * back), dir * sp, back, life};
            ps.push_back(q);
        }
    }
};

static float g_farBoost = 0.0f;   // a Tornado reaching the cloud base needs the view to reach it too
struct Viewport {
    HWND hwnd = nullptr;
    int width = 800, height = 600;
    // orbit camera
    V3 target = v3(0, 0.4f, 0);
    float yaw = 35, pitch = 22, dist = 6.5f, fov = 45;
    // the editor view's lens (Blender's View > Focal Length / Clip Start / End); lensMm 0 = keep 'fov' as set
    float lensMm = 0, clipStart = 0.01f, clipEnd = 1000.0f;
    // Infinite zoom out: no distance limit; the clipping range follows the orbit distance instead (the far plane always lies well
    // beyond the target, the near plane grows with it so depth precision holds). Looking through a camera keeps its own range.
    float MaxDist() const { return 1.0e7f; }
    float NearClip() const { return camView ? cam.clipStart : std::max(clipStart, dist * 2.0e-4f); }
    float FarClip() const { return std::max(camView ? std::max(cam.clipEnd, 500.0f) : std::max(clipEnd, dist * 4.0f), g_farBoost); }
    // camera flight to a target (double click on an object): target and distance ease from *0 to *1
    struct Fly { bool on = false; V3 t0, t1; float d0 = 0, d1 = 0; double start = 0, dur = 0.45;
                 bool rot = false; float yaw0 = 0, yaw1 = 0, pitch0 = 0, pitch1 = 0;
                 bool fovAnim = false, endCam = false; float fov0 = 0, fov1 = 0; } fly;   // fovAnim: the lens eases too; endCam: switch camera view on when the glide lands   // rot: Smooth View also eases yaw/pitch (numpad presets)
    // the scene camera (viewport_camera.inc): lens, clipping, output, depth of field
    CamParams cam;          // the active camera's (copied from its entity)
    std::string activeCam = "CameraNode";
    bool camView = false;   // looking through the scene camera (Numpad 0)
    bool camLock = false;   // Lock Camera to View: navigating moves the camera
    bool camMoved = false;  // the viewport moved the camera since the engine last asked
    struct SavedView { V3 target; float yaw = 35, pitch = 22, dist = 6.5f, fov = 45; } saved;   // restored lens on leaving
    float lightIntensity = 3.0f;  // scales the key (sun) light; ambient and camera fill stay as they are (1.0 = visual 3.0)
    int renderMode = 1;  // 1 shaded, 2 material (flat base colour), 3 unshaded (clay silhouette)
    struct HybridOptions {
        int tier = 0; // 0 Off, 1 Low, 2 Medium, 3 High, 4 Ultra
        bool rtShadows = true;
        bool rtAO = true;
        float aoRadius = 0.5f;
        bool rtReflections = true;
        float refCutoff = 0.5f;
        bool rtGI = true;
        int giBounces = 1;
        float giScale = 0.5f;
        float denoise = 1.0f;
        int debug = 0; // 0 off, 1 normal, 2 depth, 3 albedo, 4 roughness
    } hybrid;
    // Shaded mode's realistic sky (viewport_sky.inc)
    bool skyEnabled = true;
    bool uvChecker = false;   // UV grid preview on plain-colour objects
    bool weightViz = false;   // Weight Paint: the selected mesh's mask drawn as a weight heatmap
    float cloudCoverage = 0.5f, cloudDensity = 1.2f, cloudSpeed = 1.0f, cloudHeight = 1.5f;   // fair-weather cumulus
    bool xray = false;
    bool showGrid = true;   // View > Show Grid
    bool cloudAnimate = false;   // View > Animate Clouds: endless real-time drift (time-lapse), frozen otherwise
    float cloudClock = 0, cloudLastT = 0;
    std::vector<Entity> entities;
    std::string selected;                    // the active object (gizmo, inspector, edit mode)
    std::vector<std::string> selExtra;       // other selected objects (Shift+click / box select); move with the active one
    struct DragStart { std::string id; V3 pos, rot, scl; };
    std::vector<DragStart> dragExtra;        // their transforms when the current drag began
    enum class PivotMode { Median = 0, Active = 1, Individual = 2, Cursor = 3 };
    PivotMode pivotMode = PivotMode::Median;
    V3 cursor3D = v3(0, 0, 0);               // 3D cursor position
    V3 dragPivotW = v3(0, 0, 0);             // active pivot for the running transform
    bool quadView = false;                   // 4-way split viewports (Top, Front, Right, Persp)
    // gizmo / transform tool
    GizmoMode gizmo = GizmoMode::None;
    int gizmoAxis = -1;  // -1 free, 0/1/2 = X/Y/Z
    bool dragging = false;
    float dragX0 = 0, dragY0 = 0;
    float dragEffX = 0, dragEffY = 0, dragLastX = 0, dragLastY = 0;   // pointer as the drag sees it: Shift scales what the mouse moves by (Blender's precision)
    V3 startPos, startRot, startScl;
    // sculpt brush cursor (world space), drawn as a ring on the surface under the mouse
    bool sculptMode = false;
    bool cursorVisible = false;
    V3 cursorPos, cursorNormal;
    float cursorRadius = 0;
    Emitter emitter;
    // editor-simulated particle systems (one per object system, timeline driven): x y z size r g b a per particle
    struct Cloud { std::vector<float> d; bool additive = false; };
    std::map<int, Cloud> clouds;
    LARGE_INTEGER lastFrame{};  // for real-time particle stepping in RenderFrame
    // Edit Mode on one entity
    struct EditState {
        bool on = false;
        std::string id;
        int mode = hzedit::SelVert;
        int modal = 0;          // 0 none, 1 transform (G/R/S), 2 inset, 3 bevel, 4 loop-cut slide
        char tf = 'G';
        int axis = -1;          // -1 free (view), 0/1/2 world X/Y/Z, 3 custom (extrude normal, world)
        V3 customAxis;
        bool hasNumeric = false;
        float numeric = 0;
        bool individual = false;
        float mx0 = 0, my0 = 0; // mouse at modal start
        V3 pivotW;              // world pivot
        float amount = 0;       // last inset/bevel/slide amount
        int lcA = -1, lcB = -1, lcCuts = 1;
        hzedit::PolyMesh backup;
        bool box = false;
        float bx0 = 0, by0 = 0, bx1 = 0, by1 = 0;
        bool knifeOn = false;       // knife (K): clicked screen points + the cursor
        std::vector<float> knife;
        float kcx = 0, kcy = 0;
        std::vector<int> triFace;  // triangle -> polygon for the edited entity's current triangulation
        unsigned version = 0;      // bumps on every geometry/selection change
        bool prop = false;          // proportional editing (O): unselected verts near the selection follow G/R/S
        float propR = 1.0f;         // falloff radius, world units
        std::vector<float> propW;   // per-vertex weight for the running transform (1 = selected)
    } edit;

    Entity* Find(const std::string& id) {
        for (auto& e : entities) if (e.id == id) return &e;
        return nullptr;
    }
    V3 Eye() const {
        float cp = std::cos(pitch * kDeg), sp = std::sin(pitch * kDeg);
        float cy = std::cos(yaw * kDeg), sy = std::sin(yaw * kDeg);
        return target + v3(dist * cp * sy, dist * sp, dist * cp * cy);
    }
    M4 View() const { V3 r, u, f; CameraBasis(r, u, f); return LookAt(Eye(), target, u); }
    M4 Proj() const {   // through the camera, its own clipping range
        return Perspective(fov, height > 0 ? (float)width / height : 1.0f, NearClip(), FarClip());
    }
    M4 ViewProj() const { return Mul(Proj(), View()); }
    void CameraBasis(V3& right, V3& up, V3& fwd) const {
        // Turntable like Blender: the view's right axis is horizontal and set by the yaw alone, so it stays well defined at the
        // poles and when the view goes over the top (pitch past +-90 degrees = upside down, the up vector flips with it)
        fwd = norm(target - Eye());
        right = v3(std::cos(yaw * kDeg), 0, -std::sin(yaw * kDeg));
        up = cross(right, fwd);
    }
    // world-space ray through a pixel
    void Ray(float px, float py, V3& o, V3& d) const {
        if (!quadView) {
            V3 r, u, f;
            CameraBasis(r, u, f);
            float t = std::tan(fov * kDeg * 0.5f);
            float aspect = height > 0 ? (float)width / height : 1.0f;
            float nx = (2.0f * px / std::max(width, 1) - 1.0f) * t * aspect;
            float ny = (1.0f - 2.0f * py / std::max(height, 1)) * t;
            o = Eye();
            d = norm(f + r * nx + u * ny);
            return;
        }
        int hw = width / 2, hh = height / 2;
        if (px >= hw && py < hh) {
            // Top-Right: User Perspective
            float qx = px - hw, qy = py;
            int qw = width - hw, qh = hh;
            V3 r, u, f;
            CameraBasis(r, u, f);
            float t = std::tan(fov * kDeg * 0.5f);
            float aspect = qh > 0 ? (float)qw / qh : 1.0f;
            float nx = (2.0f * qx / std::max(qw, 1) - 1.0f) * t * aspect;
            float ny = (1.0f - 2.0f * qy / std::max(qh, 1)) * t;
            o = Eye();
            d = norm(f + r * nx + u * ny);
        } else if (px < hw && py < hh) {
            // Top-Left: Top Orthographic (looking down Y)
            float qx = px, qy = py;
            int qw = hw, qh = hh;
            float extent = dist * 0.5f;
            float aspect = qh > 0 ? (float)qw / qh : 1.0f;
            float nx = (2.0f * qx / std::max(qw, 1) - 1.0f) * extent * aspect;
            float nz = (2.0f * qy / std::max(qh, 1)) * extent;
            o = target + v3(nx, dist, nz);
            d = v3(0, -1, 0);
        } else if (px < hw && py >= hh) {
            // Bottom-Left: Front Orthographic (looking down Z)
            float qx = px, qy = py - hh;
            int qw = hw, qh = height - hh;
            float extent = dist * 0.5f;
            float aspect = qh > 0 ? (float)qw / qh : 1.0f;
            float nx = (2.0f * qx / std::max(qw, 1) - 1.0f) * extent * aspect;
            float ny = (1.0f - 2.0f * qy / std::max(qh, 1)) * extent;
            o = target + v3(nx, ny, dist);
            d = v3(0, 0, -1);
        } else {
            // Bottom-Right: Right Orthographic (looking down X)
            float qx = px - hw, qy = py - hh;
            int qw = width - hw, qh = height - hh;
            float extent = dist * 0.5f;
            float aspect = qh > 0 ? (float)qw / qh : 1.0f;
            float nz = -(2.0f * qx / std::max(qw, 1) - 1.0f) * extent * aspect;
            float ny = (1.0f - 2.0f * qy / std::max(qh, 1)) * extent;
            o = target + v3(dist, ny, nz);
            d = v3(-1, 0, 0);
        }
    }
};

static std::mutex g_mutex;
static Viewport g_vp;
static bool g_sceneInit = false;
static V3 ComputePivotLocked(const Entity& act);   // defined with the drag helpers below
// GL objects of removed entities. Only the render thread owns the GL context, so RemoveEntity (any thread)
// queues them here and RenderSceneLocked deletes them.
static std::vector<GLuint> g_deadVaos, g_deadVbos, g_deadProgs, g_deadTexs;

// Scene lights for the shaders (and the path tracer), gathered once per frame.
struct GpuLight { V3 pos, dir, colReal, colStudio; float type, cosO, cosI, radius; };
static std::vector<GpuLight> g_lights;
static M4 EntityRot(const Entity& e) { return Mul(RotAxis(2, e.rot.z), Mul(RotAxis(1, e.rot.y), RotAxis(0, e.rot.x))); }
static float LightLum(V3 c) { return 0.2126f * c.x + 0.7152f * c.y + 0.0722f * c.z; }
// sunLum: brightness of the sky's sun (the real look), 0 = studio look only
static bool g_lightsForRender = false;   // path-traced render: lights with the monitor icon off are left out
static void GatherLightsLocked(float sunLum) {
    g_lights.clear();
    float s = sunLum > 0 ? sunLum : 4.0f;
    for (auto& e : g_vp.entities) {
        if (e.lightType == 0 || e.hidden || (g_lightsForRender && e.renderHidden) || g_lights.size() >= 8) continue;
        GpuLight L;
        L.pos = e.pos;
        L.dir = norm(XformPoint(EntityRot(e), v3(0, 0, -1)));
        V3 col = v3(e.lcol[0], e.lcol[1], e.lcol[2]);
        L.type = (float)e.lightType;
        if (e.lightType == 3) {   // sun: strength like Blender (~4 = our sky sun)
            L.colReal = col * (e.lpower * s / 4.0f);
            L.colStudio = col * (e.lpower / 4.0f);
        } else {                  // watts -> radiant intensity P / 4pi, scaled to the sky's units
            float I = e.lpower / (4.0f * 3.14159265f);
            L.colReal = col * (I * s / 40.0f);
            L.colStudio = col * (I / 40.0f);
        }
        float half = std::clamp(e.lspot, 1.0f, 180.0f) * 0.5f * kDeg;
        L.cosO = std::cos(half);
        L.cosI = std::cos(half * (1.0f - std::clamp(e.lblend, 0.0f, 1.0f)));
        L.radius = std::max(e.lightType == 4 ? e.lradius * 2 : e.lradius, 0.01f);
        g_lights.push_back(L);
    }
}

static void RebuildCameraMeshLocked(Entity& e);   // viewport_camera.inc
static void SyncCameraViewLocked();
static void DrawCameraLocked(const M4& vpm);
static void DrawLightsLocked(const M4& vpm);
static void DrawGPLocked(const M4& vpm);          // viewport_gpencil.inc
static void DrawLightIconsLocked(const M4& vpm);  // viewport_icons.inc
static void DrawWeatherLocked(const M4& vpm);     // viewport_weather.inc
static void DrawVfxLocked(const M4& vpm);         // viewport_vfx.inc
static void DrawTornadoLocked(const M4& vpm);     // viewport_storm.inc
static void DrawWorldDepthLocked(const M4& m, float cx, float cz, float R);   // viewport_world.inc: tiles into the rain's collision map
static void RequestVfxRenderLocked(V3 eye, V3 r, V3 u, V3 f, float tanHalf, float aspect, int w, int h);   // F12: VFX over the render
static void VfxRenderTickLocked();
static void CompositeVfxRender(unsigned char* rgba, int w, int h);
static void DrawObjectBoxLocked();
static bool IsLightEntity(const Entity& e);
static bool LightIconsReady(const Entity& e);
static void DrawPassepartoutLocked();
static bool CameraNavLocked();
static void WriteCameraFromViewLocked();
static void LeaveCameraViewLocked();

static void InitSceneLocked() {
    if (g_sceneInit) return;
    g_sceneInit = true;
    std::vector<float> v;
    std::vector<int> f;

    Entity cube;
    cube.id = "CubeNode";
    cube.pos = v3(0, 0.5f, 0);
    cube.rot = v3(0, 0, 0);   // axis-aligned, like Blender's default cube
    float cubeCol[4] = {0.42f, 0.28f, 0.13f, 1};
    std::memcpy(cube.color, cubeCol, sizeof cubeCol);
    AppendBox(v, f, v3(0, 0, 0), v3(0.5f, 0.5f, 0.5f));
    cube.SetMesh(v.data(), (int)v.size() / 3, f.data(), (int)f.size() / 3);
    g_vp.entities.push_back(cube);

    Entity cam;
    cam.id = "CameraNode";
    cam.pos = v3(3.7f, 2.5f, 3.5f);   // Blender's default camera corner (7.36, -6.93, 4.96 Z-up), at our 1 m cube scale
    cam.rot = v3(-21.4f, 46.6f, 0);    // aimed at the cube centre
    float camCol[4] = {0.2f, 0.2f, 0.22f, 1};
    std::memcpy(cam.color, camCol, sizeof camCol);
    cam.isCamera = true;
    g_vp.entities.push_back(cam);
    RebuildCameraMeshLocked(g_vp.entities.back());

    Entity light;
    light.id = "LightNode";
    light.pos = v3(2.0f, 3.0f, -0.5f);   // Blender's default light (4.08, 1.0, 5.9 Z-up), halved
    light.emissive = true;
    float lightCol[4] = {1.0f, 0.96f, 0.82f, 1};
    std::memcpy(light.color, lightCol, sizeof lightCol);
    v.clear(); f.clear();
    AppendSphere(v, f, 0.25f, 12);
    light.SetMesh(v.data(), (int)v.size() / 3, f.data(), (int)f.size() / 3);
    g_vp.entities.push_back(light);

    Entity skyEnt;   // the Sky Atmosphere object: an icon like the light (the sphere is only for picking)
    skyEnt.id = "SkyNode";
    skyEnt.pos = v3(-2.0f, 3.0f, -0.5f);
    skyEnt.emissive = true;
    float skyCol[4] = {0.75f, 0.85f, 1.0f, 1};
    std::memcpy(skyEnt.color, skyCol, sizeof skyCol);
    v.clear(); f.clear();
    AppendSphere(v, f, 0.25f, 12);
    skyEnt.SetMesh(v.data(), (int)v.size() / 3, f.data(), (int)f.size() / 3);
    g_vp.entities.push_back(skyEnt);

    // Weather objects (Rain / Snow / Lightning / Fog): icons like the Sky, hidden until the editor adds them
    const struct { const char* id; float z; float col[4]; } wx[10] = {
        {"RainNode", 0.7f, {0.55f, 0.7f, 0.95f, 1}}, {"SnowNode", 1.9f, {0.9f, 0.95f, 1.0f, 1}}, {"LightningNode", 3.1f, {1.0f, 0.9f, 0.4f, 1}},
        {"FogNode", 4.3f, {0.8f, 0.83f, 0.88f, 1}}, {"WindNode", 5.5f, {0.8f, 0.95f, 0.9f, 1}},
        {"MoonNode", 2.0f, {0.8f, 0.86f, 1.0f, 1}},   // placed at (-4, 4, 2): its direction is where the moon hangs
        {"GravityNode", 7.0f, {0.7f, 0.85f, 1.0f, 1}}, {"TornadoNode", -30.0f, {0.75f, 0.7f, 0.65f, 1}}, {"StormNode", 8.2f, {0.6f, 0.65f, 0.8f, 1}},
        {"TimeNode", 9.4f, {0.95f, 0.8f, 0.45f, 1}},
    };
    for (const auto& d : wx) {
        Entity we;
        we.id = d.id;
        we.pos = std::string(d.id) == "MoonNode" ? v3(-4.0f, 4.0f, d.z) : std::string(d.id) == "TornadoNode" ? v3(30.0f, 0.5f, d.z) : v3(-2.0f, 3.0f, d.z);
        we.emissive = true;
        we.hidden = true;
        std::memcpy(we.color, d.col, sizeof d.col);
        v.clear(); f.clear();
        AppendSphere(v, f, 0.25f, 12);
        we.SetMesh(v.data(), (int)v.size() / 3, f.data(), (int)f.size() / 3);
        g_vp.entities.push_back(we);
    }
}

// ── GL state (render thread only) ────────────────────────────────────────────────────────────────
struct GLState {
    DWORD thread = 0;
    HDC hdc = nullptr;
    HGLRC ctx = nullptr;
    bool ok = false;
    GLuint prog = 0, bgProg = 0, bgVao = 0;
    GLint uMVP, uModel, uColor, uLit, uLightDir, uEye, uFade, uBias, bgTop, bgBottom;
    GLuint gridVao = 0, gridVbo = 0; int gridVerts = 0;
    GLuint groundVao = 0, groundVbo = 0;
    GLuint lineVao = 0, lineVbo = 0;
    GLuint partProg = 0, partVao = 0, partVbo = 0;
    GLint pVP = -1;
    GLuint msFbo = 0, msColor = 0, msDepth = 0;   // 4x MSAA scene target (or 0x MSAA in Hybrid)
    GLuint msNrm = 0, msAlb = 0, msMat = 0, msLinearDepth = 0; // MRT attachments for Hybrid
    GLuint rsFbo = 0, rsColor = 0;                 // single-sample resolve target (ReadPixels)
    int fbW = 0, fbH = 0;
    int fbSamples = 4; // tracked to know when to recreate if MSAA toggles
};
static GLState g_gl;

static const char* kVS = R"(#version 330 core
layout(location=0) in vec3 aPos;
layout(location=1) in vec3 aNrm;
layout(location=2) in vec2 aUV;
uniform mat4 uMVP; uniform mat4 uModel; uniform float uBias;   // uBias: pulls the vertex toward the camera in depth (lines lying on the ground)
out vec3 vN; out vec3 vW; out vec3 vL; out vec2 vUV;
void main() { vN = mat3(uModel) * aNrm; vW = (uModel * vec4(aPos, 1.0)).xyz; vL = aPos; vUV = aUV; gl_Position = uMVP * vec4(aPos, 1.0); gl_Position.z -= uBias * gl_Position.w; })";
// Realistic lighting shared by the scene, material and sky shaders (used when uReal == 1, i.e. Shaded mode
// with the sky): sun (GGX specular + Lambert) with PCF shadows, sky ambient, aerial-perspective fog, ACES.
static const char* kLitGLSL = R"(
uniform int uReal; uniform vec3 uSunDir; uniform vec3 uSunCol; uniform vec3 uSkyUp; uniform vec3 uSkyDown;
uniform vec3 uFogCol; uniform vec3 uFogSun; uniform float uFogDen; uniform float uExposure; uniform float uRough;
uniform sampler2DShadow uShadow; uniform mat4 uLightVP; uniform float uShadowTexel; uniform float uShadowBias;
uniform int uGroundVar;
uniform sampler2D uAOTex; uniform int uAOOn;   // screen-space ambient occlusion on unit 8 (viewport_ao.inc), Shaded look only
uniform int uCheckerUV;   // UV editing preview: a UV grid on plain-colour objects
// scene lights besides the sun: uLX = (type 1 point / 2 spot / 3 sun / 4 area, cos outer, cos inner, radius)
uniform int uNL; uniform vec3 uLP[8]; uniform vec3 uLD[8]; uniform vec3 uLC[8]; uniform vec3 uLS[8]; uniform vec4 uLX[8];
// their shadow maps: one depth array; uLSh = first layer per light (-1 none), point lights use 6 layers
uniform sampler2DArrayShadow uLShadow; uniform mat4 uLVPs[12]; uniform int uLSh[8];
float hzLightShadow(int i, vec3 P, vec3 N) {
    int b = uLSh[i];
    if (b < 0) return 1.0;
    int layer = b;
    if (uLX[i].x < 1.5) {   // point: cube face by major axis
        vec3 d = P - uLP[i], a = abs(d);
        layer += a.x > a.y && a.x > a.z ? (d.x > 0.0 ? 0 : 1) : (a.y > a.z ? (d.y > 0.0 ? 2 : 3) : (d.z > 0.0 ? 4 : 5));
    }
    float off = uLX[i].x > 2.5 && uLX[i].x < 3.5 ? 0.04 : 0.012 * length(P - uLP[i]) + 0.004;
    vec4 c = uLVPs[layer] * vec4(P + N * off, 1.0);
    if (c.w <= 0.0) return 1.0;
    vec3 q = c.xyz / c.w * 0.5 + 0.5;
    if (q.x <= 0.0 || q.x >= 1.0 || q.y <= 0.0 || q.y >= 1.0 || q.z >= 1.0) return 1.0;
    float s = 0.0, t = 1.0 / 1024.0;
    for (int x = -1; x <= 1; x++)
        for (int y = -1; y <= 1; y++) s += texture(uLShadow, vec4(q.xy + vec2(x, y) * t, float(layer), q.z - 0.0005));
    return s / 9.0;
}
// direction to light i and its attenuation (inverse square, spot cone)
vec3 hzLightDir(int i, vec3 P, out float att) {
    if (uLX[i].x > 2.5 && uLX[i].x < 3.5) { att = 1.0; return -uLD[i]; }
    vec3 d = uLP[i] - P;
    float d2 = dot(d, d), r = uLX[i].w;
    vec3 L = d / sqrt(max(d2, 1e-8));
    att = 1.0 / max(d2, r * r + 1e-4);
    if (uLX[i].x > 1.5 && uLX[i].x < 2.5) att *= smoothstep(uLX[i].y, uLX[i].z, dot(-L, uLD[i]));
    return L;
}
// the studio (non-sky) look: simple diffuse from each light
vec3 hzStudioLights(vec3 N, vec3 P) {
    vec3 s = vec3(0.0);
    for (int i = 0; i < uNL; i++) { float att; vec3 L = hzLightDir(i, P, att); float nl = max(dot(N, L), 0.0); if (nl > 0.0 && att > 0.0) s += uLS[i] * nl * att * hzLightShadow(i, P, N); }
    return s;
}
float hzAmbOcc = 1.0;   // ambient / sky-reflection occlusion for the current fragment
float hzMatOcc = 1.0;   // Aureon USR Occlusion: set by a material's hz_material2, multiplies hzAmbOcc
float hzHash3(vec3 p) { p = fract(p * 0.3183099 + 0.1); p *= 17.0; return fract(p.x * p.y * p.z * (p.x + p.y + p.z)); }
float hzN3(vec3 x) {
    vec3 i = floor(x), f = fract(x);
    f = f * f * (3.0 - 2.0 * f);
    return mix(mix(mix(hzHash3(i), hzHash3(i + vec3(1, 0, 0)), f.x), mix(hzHash3(i + vec3(0, 1, 0)), hzHash3(i + vec3(1, 1, 0)), f.x), f.y),
               mix(mix(hzHash3(i + vec3(0, 0, 1)), hzHash3(i + vec3(1, 0, 1)), f.x), mix(hzHash3(i + vec3(0, 1, 1)), hzHash3(i + vec3(1, 1, 1)), f.x), f.y), f.z);
}
float hzFbm3(vec3 p) { return 0.5 * hzN3(p) + 0.25 * hzN3(p * 2.03) + 0.125 * hzN3(p * 4.01) + 0.0625 * hzN3(p * 8.07); }
// Default physically based surface for plain-colour objects: mottled albedo, varying roughness and a fine
// bump, all from 3D noise in object space (so the pattern sticks to the object as it moves).
void hzSurface(inout vec3 alb, inout float rough, inout vec3 N, vec3 L) {
    float m = hzFbm3(L * 3.0);            // broad blotches (wear, dirt)
    float g = hzFbm3(L * 24.0);           // fine grain
    alb *= 0.8 + 0.32 * m + 0.14 * (g - 0.5);
    rough = clamp(0.42 + 0.38 * m + 0.2 * (g - 0.5), 0.18, 0.95);
    const float e = 0.004;
    vec3 grad = vec3(hzFbm3((L + vec3(e, 0, 0)) * 24.0) - g, hzFbm3((L + vec3(0, e, 0)) * 24.0) - g, hzFbm3((L + vec3(0, 0, e)) * 24.0) - g) / e;
    N = normalize(N - (grad - dot(grad, N) * N) * 0.0035);
}
float hzHash(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }
float hzVNoise(vec2 p) {
    vec2 i = floor(p), f = fract(p), u = f * f * (3.0 - 2.0 * f);
    return mix(mix(hzHash(i), hzHash(i + vec2(1, 0)), u.x), mix(hzHash(i + vec2(0, 1)), hzHash(i + vec2(1, 1)), u.x), u.y);
}
// large-scale albedo variation for the floor (patches of lighter / darker ground, faint detail)
// Each layer fades to its average once it is finer than about a pixel: unfiltered sub-pixel noise flickered and crawled
// whenever the view moved (it read as the ground stuttering).
float hzBand(vec2 p, float f, float fp) { return mix(0.5, hzVNoise(p * f), 1.0 - smoothstep(0.3, 1.0, fp * f)); }
vec3 hzGroundAlbedo(vec3 base, vec2 xz) {
    vec2 dx = dFdx(xz), dy = dFdy(xz);
    float fp = max(max(length(dx), length(dy)), 1e-5);   // metres per pixel here
    float n = 0.5 * hzBand(xz, 0.08, fp) + 0.3 * hzBand(xz, 0.35, fp) + 0.2 * hzBand(xz, 1.7, fp);
    float fine = hzBand(xz, 9.0, fp);
    return base * (0.72 + 0.45 * n) * (0.94 + 0.12 * fine);
}
const vec2 kShadowDisk[8] = vec2[8](
    vec2(-0.7071, 0.7071), vec2(0.7071, 0.7071),
    vec2(-0.7071, -0.7071), vec2(0.7071, -0.7071),
    vec2(-0.95, 0.0), vec2(0.95, 0.0),
    vec2(0.0, -0.95), vec2(0.0, 0.95)
);

float hzShadowAt(vec3 P, vec3 N) {
    float cosTheta = clamp(dot(N, uSunDir), 0.0, 1.0);
    float slopeBias = uShadowBias * (1.5 - cosTheta * 0.85);
    vec4 c = uLightVP * vec4(P + N * slopeBias, 1.0);
    vec3 q = c.xyz / c.w * 0.5 + vec3(0.5);
    if (q.x <= 0.0 || q.x >= 1.0 || q.y <= 0.0 || q.y >= 1.0 || q.z >= 1.0) return 1.0;

    float rnd = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
    float phi = rnd * 6.2831853;
    float cp = cos(phi), sp = sin(phi);
    mat2 rotM = mat2(cp, -sp, sp, cp);

    float innerRad = uShadowTexel * 0.85;
    float outerRad = uShadowTexel * (2.6 + clamp((1.0 - cosTheta) * 3.2, 0.0, 4.0));
    float sInner = 0.0, sOuter = 0.0;
    for (int i = 0; i < 4; i++) {
        vec2 offset = rotM * kShadowDisk[i] * innerRad;
        sInner += texture(uShadow, vec3(q.xy + offset, q.z - 0.0005));
    }
    for (int i = 4; i < 8; i++) {
        vec2 offset = rotM * kShadowDisk[i] * outerRad;
        sOuter += texture(uShadow, vec3(q.xy + offset, q.z - 0.0009));
    }
    float s = sInner * 0.15 + sOuter * 0.10;
    vec2 e = min(q.xy, vec2(1.0) - q.xy);
    return mix(1.0, s, smoothstep(0.0, 0.06, min(e.x, e.y)));
}

vec3 hzGodrays(vec3 P, vec3 E) {
    if (uReal != 1) return vec3(0.0);
    vec3 d = P - E; float L = length(d);
    if (L <= 0.6) return vec3(0.0);
    vec3 dir = d / L;
    float toSun = max(dot(dir, uSunDir), 0.0);
    float mie = pow(toSun, 16.0) * 0.95 + pow(toSun, 4.0) * 0.28;
    float atten = 1.0 - exp(-L * uFogDen * 5.0);
    return uSunCol * mie * atten * 1.1;
}

vec3 hzFogV(vec3 c, float dist, vec3 v) {
    float f = 1.0 - exp(-dist * uFogDen);
    return mix(c, uFogCol + uFogSun * pow(max(dot(v, uSunDir), 0.0), 8.0), f);
}
vec3 hzFog(vec3 c, vec3 P, vec3 E) {
    vec3 d = P - E; float L = length(d);
    vec3 fogged = hzFogV(c, L, d / max(L, 1e-4));
    return fogged + hzGodrays(P, E);
}
vec3 hzOut(vec3 hdr) {
    vec3 x = max(hdr * uExposure, vec3(0.0));
    vec3 bloom = max(x - vec3(1.0), vec3(0.0));
    x += bloom * 0.12;
    x = clamp((x * (2.51 * x + vec3(0.03))) / (x * (2.43 * x + vec3(0.59)) + vec3(0.14)), vec3(0.0), vec3(1.0));
    x = x * x * (vec3(3.0) - 2.0 * x) * 0.15 + x * 0.85;
    float dither = (fract(sin(dot(gl_FragCoord.xy, vec2(12.9898, 78.233))) * 43758.5453) - 0.5) / 255.0;
    return pow(x, vec3(1.0 / 2.2)) + vec3(dither);
}
// Aureon USR extras (set by a material's main(); the defaults leave every other surface unchanged): Lustre = specular level
// (0.5 = the usual 4% reflectance), Sheen = fabric rim, Subsurface = light wrapping past the terminator, Microdetail = fine normal grain.
float hzSpec = 0.5, hzSheen = 0.0, hzSss = 0.0, hzMicro = 0.0, hzCoat = 0.0, hzCoatRough = 0.1, hzAniso = 0.0;
// GGX distribution: isotropic, or stretched along the surface tangent when Anisotropy > 0
float hzDist(vec3 N, vec3 H, float rough, float nh) {
    float al = rough * rough;
    if (hzAniso <= 0.001) { float a2 = al * al; float dd = nh * nh * (a2 - 1.0) + 1.0; return a2 / (3.14159265 * dd * dd); }
    vec3 T = normalize(cross(N, abs(N.y) < 0.99 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0)));
    vec3 B = cross(N, T);
    float ax = max(al * (1.0 + hzAniso), 0.002), ay = max(al * (1.0 - hzAniso), 0.002);
    float th = dot(H, T) / ax, bh = dot(H, B) / ay;
    float s = th * th + bh * bh + nh * nh;
    return 1.0 / (3.14159265 * ax * ay * s * s);
}
vec3 hzMicroN(vec3 p) {
    vec3 q = p * 83.0;
    return vec3(fract(sin(dot(q, vec3(12.9898, 78.233, 37.719))) * 43758.5453), fract(sin(dot(q, vec3(39.346, 11.135, 83.155))) * 24634.6345), fract(sin(dot(q, vec3(73.156, 52.235, 9.151))) * 31415.9265)) - 0.5;
}
vec3 hzShadeM(vec3 albedo, vec3 P, vec3 N, vec3 V, float rough, float metal) {
    vec3 a = pow(max(albedo, vec3(0.0)), vec3(2.2));
    if (uAOOn == 1) hzAmbOcc *= texelFetch(uAOTex, ivec2(gl_FragCoord.xy), 0).r;   // creases and contact points get less sky light
    if (hzMicro > 0.0) { N = normalize(N + hzMicroN(P) * hzMicro * 0.35); rough = mix(rough, 1.0, hzMicro * 0.15); }
    rough = clamp(rough, 0.04, 1.0);
    metal = clamp(metal, 0.0, 1.0);
    vec3 F0 = mix(vec3(0.08 * hzSpec), a, metal);
    vec3 L = uSunDir;
    float ndl = max(dot(N, L), 0.0), nv = max(dot(N, V), 1e-3);
    float sh = ndl > 0.0 ? hzShadowAt(P, N) : 0.0;
    vec3 H = normalize(V + L);
    float nh = max(dot(N, H), 0.0);
    float D = hzDist(N, H, rough, nh);
    float k = (rough + 1.0) * (rough + 1.0) / 8.0;
    float G = nv / (nv * (1.0 - k) + k) * ndl / (ndl * (1.0 - k) + k);
    vec3 F = F0 + (vec3(1.0) - F0) * pow(1.0 - max(dot(H, V), 0.0), 5.0);
    vec3 kd = (vec3(1.0) - F) * (1.0 - metal);

    // Burley Disney diffuse
    float hdl = max(dot(H, L), 0.0);
    float fd90 = 0.5 + 2.0 * rough * hdl * hdl;
    float lightScatter = 1.0 + (fd90 - 1.0) * pow(clamp(1.0 - ndl, 0.0, 1.0), 5.0);
    float viewScatter = 1.0 + (fd90 - 1.0) * pow(clamp(1.0 - nv, 0.0, 1.0), 5.0);
    vec3 diffuseBRDF = kd * (a / 3.14159265) * lightScatter * viewScatter;

    // Specular energy compensation
    vec3 energyComp = vec3(1.0) + F0 * (vec3(1.0) / max(F, vec3(0.05)) - vec3(1.0)) * (rough * 0.45);
    vec3 specularBRDF = (D * G * F / max(4.0 * nv * ndl, 1e-3)) * energyComp;

    // Subsurface scattering, terminator softening & cinematic rim lighting
    float sssTerm = smoothstep(-0.25, 0.25, dot(N, L)) * 0.16 * (1.0 - metal);
    float rim = pow(clamp(1.0 - nv, 0.0, 1.0), 4.0) * max(dot(-V, L), 0.0) * (1.0 - metal);
    vec3 direct = (diffuseBRDF + specularBRDF) * uSunCol * ndl * sh + a * uSunCol * (sssTerm * (1.0 - sh * 0.5) + rim * 0.45 * sh);

    for (int i = 0; i < uNL; i++) {   // point / spot / sun / area lights, shadow mapped
        float att;
        vec3 Li = hzLightDir(i, P, att);
        float nl = max(dot(N, Li), 0.0);
        if (nl <= 0.0 || att <= 0.0) continue;
        att *= hzLightShadow(i, P, N);
        if (att <= 0.0) continue;
        vec3 Hi = normalize(V + Li);
        float nhi = max(dot(N, Hi), 0.0), Di = hzDist(N, Hi, rough, nhi);
        float Gi = nv / (nv * (1.0 - k) + k) * nl / (nl * (1.0 - k) + k);
        vec3 Fi = F0 + (vec3(1.0) - F0) * pow(1.0 - max(dot(Hi, V), 0.0), 5.0);
        float hdli = max(dot(Hi, Li), 0.0);
        float fd90i = 0.5 + 2.0 * rough * hdli * hdli;
        float diffi = (1.0 + (fd90i - 1.0) * pow(clamp(1.0 - nl, 0.0, 1.0), 5.0)) * viewScatter;
        direct += ((vec3(1.0) - Fi) * (1.0 - metal) * (a / 3.14159265) * diffi + Di * Gi * Fi / max(4.0 * nv * nl, 1e-3)) * uLC[i] * nl * att;
    }
    vec3 skyLight = mix(uSkyDown, uSkyUp, clamp(N.y * 0.5 + 0.5, 0.0, 1.0));
    vec3 groundBounce = uSkyDown * max(-N.y, 0.0) * 0.45;
    vec3 amb = a * (1.0 - metal) * (skyLight + groundBounce) * hzAmbOcc;
    vec3 R = reflect(-V, N);
    float horizOcc = clamp(1.0 + dot(R, N) * 1.5, 0.0, 1.0);
    vec3 Fv = F0 + (max(vec3(1.0 - rough), F0) - F0) * pow(1.0 - nv, 5.0);
    vec3 envSky = mix(uSkyDown, uSkyUp, clamp(R.y * 0.5 + 0.5, 0.0, 1.0));
    vec3 env = envSky * Fv * mix(1.0, 0.35, rough) * hzAmbOcc * horizOcc;
    vec3 extra = vec3(0.0);
    if (hzSheen > 0.0) extra += hzSheen * pow(1.0 - nv, 4.0) * mix(vec3(1.0), a, 0.5) * (mix(uSkyDown, uSkyUp, N.y * 0.5 + 0.5) + uSunCol * ndl * 0.25) * (1.0 - metal * 0.5);
    if (hzSss > 0.0) extra += a * hzSss * (1.0 - metal) * uSunCol * max((dot(N, L) + 0.6) / 1.6 - ndl, 0.0) * 0.5 * sh;
    vec3 res = direct + amb + env + extra;
    if (hzCoat > 0.0) {   // clearcoat: a second, glossy 4% layer over everything
        float cr = clamp(hzCoatRough, 0.03, 1.0), kc = (cr + 1.0) * (cr + 1.0) / 8.0;
        vec3 Hc = normalize(V + L);
        float nhc = max(dot(N, Hc), 0.0), ac = cr * cr * cr * cr, dc = nhc * nhc * (ac - 1.0) + 1.0, Dc = ac / (3.14159265 * dc * dc);
        float Fc = 0.04 + 0.96 * pow(1.0 - max(dot(Hc, V), 0.0), 5.0);
        float Gc = nv / (nv * (1.0 - kc) + kc) * ndl / (ndl * (1.0 - kc) + kc);
        vec3 cs = vec3(Dc * Gc * Fc / max(4.0 * nv * ndl, 1e-3)) * uSunCol * ndl * sh;
        float Fvc = 0.04 + 0.96 * pow(1.0 - nv, 5.0);
        vec3 cenv = mix(uSkyDown, uSkyUp, clamp(reflect(-V, N).y * 0.5 + 0.5, 0.0, 1.0)) * Fvc * mix(1.0, 0.35, cr) * hzAmbOcc;
        res = res * (1.0 - hzCoat * Fvc) + hzCoat * (cs + cenv);
    }
    return res;
}

vec3 hzShade(vec3 albedo, vec3 P, vec3 N, vec3 V, float rough) { return hzShadeM(albedo, P, N, V, rough, 0.0); }
)";
static const char* kFSHead = R"(#version 330 core
in vec3 vN; in vec3 vW; in vec3 vL; in vec2 vUV;
uniform vec4 uColor; uniform int uLit; uniform vec3 uLightDir; uniform vec3 uEye; uniform float uFade;
uniform float uId; uniform int uHybrid;
layout(location = 0) out vec4 o;
layout(location = 1) out vec4 oNrm;
layout(location = 2) out vec4 oAlb;
layout(location = 3) out vec4 oMat;
layout(location = 4) out float oDepth;
)";
static const char* kFSMain = R"(
void main() {
    float a = uColor.a;
    if (uFade > 0.0) {   // the grid fades out like Blender's: with distance, and toward the horizon where the view grazes the ground plane
        float d = length(vW - uEye);
        a *= 1.0 - smoothstep(uFade * 0.12, uFade, d);
        a *= smoothstep(0.0, 0.10, abs(uEye.y - vW.y) / max(d, 1e-4));
    }
    vec3 col = uColor.rgb;
    if (uCheckerUV == 1 && uGroundVar == 0 && uLit == 1) {
        vec2 c = floor(vUV * 8.0);
        float ch = mod(c.x + c.y, 2.0);
        vec2 g = abs(fract(vUV * 8.0) - 0.5);
        col = mix(vec3(0.85), vec3(0.25), ch) * mix(vec3(1.0, 0.55, 0.45), vec3(0.45, 0.65, 1.0), clamp(vUV.x, 0.0, 1.0));
        if (max(g.x, g.y) > 0.47) col = vec3(0.05);
    }
    if (uLit == 0) { o = vec4(col, a); return; }
    vec3 n = normalize(vN); if (!gl_FrontFacing) n = -n;
    if (uReal == 1) {
        vec3 alb = col;
        float rough = 0.45;
        if (uCheckerUV == 1) rough = 0.6;
        hzAmbOcc = clamp(n.y * 0.25 + 0.75, 0.35, 1.0);
        o = vec4(hzOut(hzFog(hzShade(alb, vW, n, normalize(uEye - vW), rough), vW, uEye)), a);
        return;
    }
    float key = max(dot(n, uLightDir), 0.0);  // uLightDir = unit direction * intensity
    float fill = max(dot(n, normalize(uEye - vW)), 0.0);   // soft light from the camera so no face is pure shadow
    vec3 hemi = mix(vec3(0.42, 0.40, 0.37), vec3(0.78, 0.80, 0.84), n.y * 0.5 + 0.5);
    o = vec4(col * (hemi * 0.7 + vec3(1.0, 0.97, 0.9) * key * 0.7 + fill * 0.45 + hzStudioLights(n, vW)), a);
    if (uHybrid == 1) {
        oNrm = vec4(n, 1.0); oAlb = vec4(col, 1.0); oMat = vec4(0.0, 0.45, 0.0, uId); oDepth = length(vW - uEye);
    }
})";
static std::string SceneFS() { return std::string(kFSHead) + kLitGLSL + kFSMain; }
// Material fragment shader = kMatHead + snippet + kMatMain. The snippet (generated by the editor's shader
// graph) must define:
//   void hz_material(vec3 P, vec3 L, vec3 N, vec3 V, out vec3 baseColor, out vec3 emission)
// P world position, L local (object) position, N world normal (facing the viewer), V direction to the eye.
// Lighting is the same as kFS, so graph materials sit naturally next to plain-colour ones.
static const char* kMatHead = R"(#version 330 core
in vec3 vN; in vec3 vW; in vec3 vL; in vec2 vUV;
uniform int uLit; uniform vec3 uLightDir; uniform vec3 uEye;
uniform sampler2D uTex0; uniform sampler2D uTex1; uniform sampler2D uTex2; uniform sampler2D uTex3;
uniform float uId; uniform int uHybrid;
layout(location = 0) out vec4 o;
layout(location = 1) out vec4 oNrm;
layout(location = 2) out vec4 oAlb;
layout(location = 3) out vec4 oMat;
layout(location = 4) out float oDepth;
)";
// The snippet defines (see Bridge/ShaderGraph.cs):
//   void hz_material(vec3 P, vec3 L, vec3 N, vec3 V, vec2 UV, out vec3 baseColor, out vec3 emission,
//                    out float roughness, out float metallic, out vec3 normal)
static const char* kMatMain = R"(
void main() {
    vec3 n = normalize(vN); if (!gl_FrontFacing) n = -n;
    vec3 v = normalize(uEye - vW);
    vec3 base = vec3(0.8), emit = vec3(0.0), nn = n;
    float rough = 0.5, metal = 0.0;
    hz_material(vW, vL, n, v, vUV, base, emit, rough, metal, nn);
    nn = normalize(nn);
    if (dot(nn, n) < 0.0) nn = n;
    if (uLit == 0) { o = vec4(base + emit, 1.0); return; }
    hzAmbOcc = mix(0.4, 1.0, smoothstep(0.0, 0.6, vW.y));
    if (uReal == 1) { o = vec4(hzOut(hzFog(hzShadeM(base, vW, nn, v, rough, metal) + pow(max(emit, vec3(0.0)), vec3(2.2)) / max(uExposure * 0.25, 1e-4), vW, uEye)), 1.0); return; }
    float key = max(dot(nn, uLightDir), 0.0);  // uLightDir = unit direction * intensity
    float fill = max(dot(nn, v), 0.0);
    vec3 hemi = mix(vec3(0.42, 0.40, 0.37), vec3(0.78, 0.80, 0.84), nn.y * 0.5 + 0.5);
    vec3 spec = vec3(pow(max(dot(reflect(-normalize(uLightDir), nn), v), 0.0), mix(64.0, 4.0, rough)) * (1.0 - rough) * 0.5);
    o = vec4(base * (1.0 - metal * 0.7) * (hemi * 0.7 + vec3(1.0, 0.97, 0.9) * key * 0.7 + fill * 0.45 + hzStudioLights(nn, vW)) + spec * mix(vec3(1.0), base, metal) + emit, 1.0);
    if (uHybrid == 1) {
        oNrm = vec4(nn, 1.0); oAlb = vec4(base, 1.0); oMat = vec4(metal, rough, 0.0, uId); oDepth = length(vW - uEye);
    }
})";
// Aureon USR materials (hz_material2): the same shading plus Sheen / Lustre / Microdetail / Subsurface.
static const char* kMatMain2 = R"(
void main() {
    vec3 n = normalize(vN); if (!gl_FrontFacing) n = -n;
    vec3 v = normalize(uEye - vW);
    vec3 base = vec3(0.8), emit = vec3(0.0), nn = n;
    float rough = 0.5, metal = 0.0, sheen = 0.0, lustre = 0.5, micro = 0.0, sss = 0.0, coat = 0.0, coatRough = 0.1, aniso = 0.0, alpha = 1.0, clip = 0.0;
    hz_material2(vW, vL, n, v, vUV, base, emit, rough, metal, nn, sheen, lustre, micro, sss, coat, coatRough, aniso, alpha, clip);
    if (clip > 0.0 && alpha < clip) discard;   // alpha clip
    nn = normalize(nn);
    if (dot(nn, n) < 0.0) nn = n;
    if (uLit == 0) { o = vec4(base + emit, 1.0); return; }
    hzAmbOcc = mix(0.4, 1.0, smoothstep(0.0, 0.6, vW.y)) * hzMatOcc;
    hzSpec = lustre; hzSheen = sheen; hzSss = sss; hzMicro = micro; hzCoat = coat; hzCoatRough = coatRough; hzAniso = aniso;
    if (uReal == 1) { o = vec4(hzOut(hzFog(hzShadeM(base, vW, nn, v, rough, metal) + pow(max(emit, vec3(0.0)), vec3(2.2)) / max(uExposure * 0.25, 1e-4), vW, uEye)), 1.0); return; }
    if (micro > 0.0) nn = normalize(nn + hzMicroN(vW) * micro * 0.35);
    float key = max(dot(nn, uLightDir), 0.0);
    float fill = max(dot(nn, v), 0.0);
    vec3 hemi = mix(vec3(0.42, 0.40, 0.37), vec3(0.78, 0.80, 0.84), nn.y * 0.5 + 0.5);
    vec3 spec = vec3(pow(max(dot(reflect(-normalize(uLightDir), nn), v), 0.0), mix(64.0, 4.0, rough)) * (1.0 - rough) * 0.5) * (lustre * 2.0);
    vec3 lit = hemi * 0.7 * hzMatOcc + vec3(1.0, 0.97, 0.9) * key * 0.7 + fill * 0.45 + hzStudioLights(nn, vW);
    vec3 col = base * (1.0 - metal * 0.7) * lit + spec * mix(vec3(1.0), base, metal) + emit;
    col += sheen * pow(1.0 - max(dot(nn, v), 0.0), 4.0) * mix(vec3(1.0), base, 0.5) * hemi * (1.0 - metal * 0.5);
    col += coat * vec3(pow(max(dot(reflect(-normalize(uLightDir), nn), v), 0.0), mix(160.0, 12.0, coatRough)) * 0.6);
    col += base * sss * (1.0 - metal) * max((dot(nn, normalize(uLightDir)) + 0.6) / 1.6 - key, 0.0) * 0.5;
    o = vec4(col, alpha);
    if (uHybrid == 1) {
        oNrm = vec4(nn, 1.0); oAlb = vec4(base, 1.0); oMat = vec4(metal, rough, 0.0, uId); oDepth = length(vW - uEye);
    }
})";
// Particles: per-vertex world position, sprite corner (-1..1) and colour; the fragment makes a soft disc.
static const char* kPartVS = R"(#version 330 core
layout(location=0) in vec3 aPos; layout(location=1) in vec2 aUV; layout(location=2) in vec4 aCol;
uniform mat4 uVP; out vec2 vUV; out vec4 vCol;
void main() { vUV = aUV; vCol = aCol; gl_Position = uVP * vec4(aPos, 1.0); })";
static const char* kPartFS = R"(#version 330 core
in vec2 vUV; in vec4 vCol; out vec4 o;
void main() { float r = length(vUV); if (r > 1.0) discard; o = vec4(vCol.rgb, vCol.a * smoothstep(1.0, 0.25, r)); })";
static const char* kBgVS = R"(#version 330 core
out float vT;
void main() { vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2) * 2.0 - 1.0; vT = p.y * 0.5 + 0.5; gl_Position = vec4(p, 0.999, 1.0); })";
static const char* kBgFS = R"(#version 330 core
in float vT; uniform vec3 uTop; uniform vec3 uBottom; out vec4 o;
void main() { o = vec4(mix(uBottom, uTop, smoothstep(0.35, 1.0, vT)), 1.0); })";

static GLuint Compile(GLenum type, const char* src) {
    GLuint s = p_glCreateShader(type);
    p_glShaderSource(s, 1, &src, nullptr);
    p_glCompileShader(s);
    GLint ok = 0;
    p_glGetShaderiv(s, GL_COMPILE_STATUS, &ok);
    if (!ok) {
        char log[2048] = {};
        p_glGetShaderInfoLog(s, sizeof log, nullptr, log);
        OutputDebugStringA(log);
        FILE* f = nullptr;
        fopen_s(&f, "shader_compile_error.log", "a");
        if (f) { std::fprintf(f, "[Compile error (%s)]: %s\n", type == GL_VERTEX_SHADER ? "VS" : "FS", log); std::fclose(f); }
        return 0;
    }
    return s;
}
// Like Compile/Link but returns the driver's error log instead of just failing (for user materials).
static GLuint LinkWithLog(const char* vs, const std::string& fs, std::string& err) {
    auto comp = [&](GLenum type, const char* src) -> GLuint {
        GLuint sh = p_glCreateShader(type);
        p_glShaderSource(sh, 1, &src, nullptr);
        p_glCompileShader(sh);
        GLint ok = 0;
        p_glGetShaderiv(sh, GL_COMPILE_STATUS, &ok);
        if (!ok) {
            char log[2048] = {};
            p_glGetShaderInfoLog(sh, sizeof log, nullptr, log);
            err = log;
            p_glDeleteShader(sh);
            return 0;
        }
        return sh;
    };
    GLuint a = comp(GL_VERTEX_SHADER, vs);
    if (!a) return 0;
    GLuint b = comp(GL_FRAGMENT_SHADER, fs.c_str());
    if (!b) { p_glDeleteShader(a); return 0; }
    GLuint prog = p_glCreateProgram();
    p_glAttachShader(prog, a);
    p_glAttachShader(prog, b);
    p_glLinkProgram(prog);
    p_glDeleteShader(a);
    p_glDeleteShader(b);
    GLint ok = 0;
    p_glGetProgramiv(prog, GL_LINK_STATUS, &ok);
    if (!ok) {
        char log[2048] = {};
        p_glGetProgramInfoLog(prog, sizeof log, nullptr, log);
        err = log;
        p_glDeleteProgram(prog);
        return 0;
    }
    return prog;
}

static void BuildMaterial(Entity& e) {
    if (e.matProg) { p_glDeleteProgram(e.matProg); e.matProg = 0; }
    e.matError.clear();
    GLuint prog = LinkWithLog(kVS, std::string(kMatHead) + kLitGLSL + "#line 1\n" + e.matSrc + (e.matSrc.find("hz_material2(") != std::string::npos ? kMatMain2 : kMatMain), e.matError);
    if (!prog) { e.matState = Entity::MatError; return; }
    e.matProg = prog;
    e.mMVP = p_glGetUniformLocation(prog, "uMVP");
    e.mModel = p_glGetUniformLocation(prog, "uModel");
    e.mLit = p_glGetUniformLocation(prog, "uLit");
    e.mLightDir = p_glGetUniformLocation(prog, "uLightDir");
    e.mEye = p_glGetUniformLocation(prog, "uEye");
    e.matState = Entity::MatOk;
}

static GLuint Link(const char* vs, const char* fs) {
    GLuint a = Compile(GL_VERTEX_SHADER, vs), b = Compile(GL_FRAGMENT_SHADER, fs);
    if (!a || !b) {
        FILE* f = nullptr;
        fopen_s(&f, "shader_compile_error.log", "a");
        if (f) { std::fprintf(f, "[Link failed: stage compile returned a=%u, b=%u]\n", a, b); std::fclose(f); }
        return 0;
    }
    GLuint p = p_glCreateProgram();
    p_glAttachShader(p, a);
    p_glAttachShader(p, b);
    p_glLinkProgram(p);
    GLint ok = 0;
    p_glGetProgramiv(p, GL_LINK_STATUS, &ok);
    if (!ok) {
        char log[2048] = {};
        p_glGetProgramInfoLog(p, sizeof log, nullptr, log);
        FILE* f = nullptr;
        fopen_s(&f, "shader_compile_error.log", "a");
        if (f) { std::fprintf(f, "[Link error]: %s\n", log); std::fclose(f); }
        p_glDeleteProgram(p);
        return 0;
    }
    return p;
}
// Entity meshes: position, normal, uv (attributes 0, 1, 2).
static void MakeEntityVao(GLuint& vao, GLuint& vbo, const std::vector<float>& data) {
    if (!vao) { p_glGenVertexArrays(1, &vao); p_glGenBuffers(1, &vbo); }
    p_glBindVertexArray(vao);
    p_glBindBuffer(GL_ARRAY_BUFFER, vbo);
    p_glBufferData(GL_ARRAY_BUFFER, (GLsizeiptr)(data.size() * sizeof(float)), data.data(), GL_STATIC_DRAW);
    p_glVertexAttribPointer(0, 3, GL_FLOAT, GL_FALSE, 8 * sizeof(float), (void*)0);
    p_glEnableVertexAttribArray(0);
    p_glVertexAttribPointer(1, 3, GL_FLOAT, GL_FALSE, 8 * sizeof(float), (void*)(3 * sizeof(float)));
    p_glEnableVertexAttribArray(1);
    p_glVertexAttribPointer(2, 2, GL_FLOAT, GL_FALSE, 8 * sizeof(float), (void*)(6 * sizeof(float)));
    p_glEnableVertexAttribArray(2);
}
static void MakeVao(GLuint& vao, GLuint& vbo, const std::vector<float>& data) {
    if (!vao) { p_glGenVertexArrays(1, &vao); p_glGenBuffers(1, &vbo); }
    p_glBindVertexArray(vao);
    p_glBindBuffer(GL_ARRAY_BUFFER, vbo);
    p_glBufferData(GL_ARRAY_BUFFER, (GLsizeiptr)(data.size() * sizeof(float)), data.data(), GL_STATIC_DRAW);
    p_glVertexAttribPointer(0, 3, GL_FLOAT, GL_FALSE, 6 * sizeof(float), (void*)0);
    p_glEnableVertexAttribArray(0);
    p_glVertexAttribPointer(1, 3, GL_FLOAT, GL_FALSE, 6 * sizeof(float), (void*)(3 * sizeof(float)));
    p_glEnableVertexAttribArray(1);
}

static void SetLightShadowUniforms(GLuint prog);   // viewport_lightshadow.inc
#include "viewport_hdri.inc"       // HDRI world: path-tracer lighting + the raster background (viewport_sky.inc)
#include "viewport_sky.inc"
static void DrawWorldTilesLocked(const M4& vpm, const LitParams& lit, V3 eye);   // viewport_world.inc
static void DrawUnderwaterLocked(const M4& vpm, V3 eye);                         // viewport_world.inc: the camera below an Ocean's surface
#include "viewport_lightshadow.inc"

static GLuint g_ptProg = 0;   // path-traced image composite (viewport_aetheris.inc)
static const char* kPTMain = R"(
uniform float uDenoise;   // 0 = off; 1 = full strength (the first passes)
uniform vec3 uTexel;
// Anti-aliasing of the traced image (FXAA 1.0): the tracer's input is rasterised without MSAA, so silhouettes and window edges come out as
// stair-steps. Edges are found in perceptual luma (coverage counts too, so the outline against the sky is smoothed), then the image is
// blended along the edge direction.
float hzAaLuma(vec4 c) { return sqrt(max(dot(c.rgb, vec3(0.2126, 0.7152, 0.0722)) * uExposure, 0.0)) + c.a * 0.6; }
vec4 hzAa(vec2 uv) {
    vec2 inv = uTexel.xy;
    vec4 M = texture(uTex, uv);
    vec4 NW = texture(uTex, uv + vec2(-1.0, -1.0) * inv), NE = texture(uTex, uv + vec2(1.0, -1.0) * inv);
    vec4 SW = texture(uTex, uv + vec2(-1.0, 1.0) * inv), SE = texture(uTex, uv + vec2(1.0, 1.0) * inv);
    float lM = hzAaLuma(M), lNW = hzAaLuma(NW), lNE = hzAaLuma(NE), lSW = hzAaLuma(SW), lSE = hzAaLuma(SE);
    float lMin = min(lM, min(min(lNW, lNE), min(lSW, lSE))), lMax = max(lM, max(max(lNW, lNE), max(lSW, lSE)));
    if (lMax - lMin < max(0.05, lMax * 0.1)) return M;   // flat: nothing to smooth
    vec2 dir = vec2(-((lNW + lNE) - (lSW + lSE)), (lNW + lSW) - (lNE + lSE));
    float dirReduce = max((lNW + lNE + lSW + lSE) * 0.25 * 0.125, 1.0 / 128.0);
    float rcp = 1.0 / (min(abs(dir.x), abs(dir.y)) + dirReduce);
    dir = clamp(dir * rcp, vec2(-8.0), vec2(8.0)) * inv;
    vec4 A = 0.5 * (texture(uTex, uv + dir * (1.0 / 3.0 - 0.5)) + texture(uTex, uv + dir * (2.0 / 3.0 - 0.5)));
    vec4 B = A * 0.5 + 0.25 * (texture(uTex, uv + dir * -0.5) + texture(uTex, uv + dir * 0.5));
    float lB = hzAaLuma(B);
    return (lB < lMin || lB > lMax) ? A : B;
}
void main() {
    vec2 uv = vec2(vUV.x, 1.0 - vUV.y);
    vec4 t0 = hzAa(uv);
    vec3 c0 = t0.rgb;
    vec3 c = c0;
    if (uDenoise > 0.0) {
        // joint bilateral: average neighbours whose colour is close, so edges stay sharp while grain melts
        float l0 = dot(c0, vec3(0.2126, 0.7152, 0.0722));
        float sr = 0.08 + 0.6 * uDenoise * (l0 + 0.05);
        vec3 sum = vec3(0.0); float wsum = 0.0;
        for (int y = -3; y <= 3; ++y)
            for (int x = -3; x <= 3; ++x) {
                vec3 s = texture(uTex, uv + vec2(x, y) * uTexel.xy * 1.5).rgb;
                vec3 d = s - c0;
                float w = exp(-float(x * x + y * y) / 8.0) * exp(-dot(d, d) / (sr * sr));
                sum += s * w; wsum += w;
            }
        c = mix(c0, sum / max(wsum, 1e-5), uDenoise);
    }
    o = vec4(hzOut(c), clamp(t0.a, 0.0, 1.0));
})";

static bool g_offscreen = false;   // no window: render for RenderOffscreen (Linux / macOS)

static bool InitGL(HWND hwnd) {
    g_gl.thread = GetCurrentThreadId();
#ifndef _WIN32
    (void)hwnd;
    const char* err = "";
    if (!hzposix::CreateContext(&err)) { std::fprintf(stderr, "[viewport] OpenGL context: %s\n", err); return false; }
    if (!LoadGL11() || !LoadGL()) { std::fprintf(stderr, "[viewport] OpenGL entry points missing\n"); return false; }
#else
    g_gl.hdc = GetDC(hwnd);
    PIXELFORMATDESCRIPTOR pfd{};
    pfd.nSize = sizeof pfd;
    pfd.nVersion = 1;
    pfd.dwFlags = PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL | PFD_DOUBLEBUFFER;
    pfd.iPixelType = PFD_TYPE_RGBA;
    pfd.cColorBits = 32;
    pfd.cDepthBits = 24;
    int pf = ChoosePixelFormat(g_gl.hdc, &pfd);
    if (!pf || !SetPixelFormat(g_gl.hdc, pf, &pfd)) return false;
    g_gl.ctx = wglCreateContext(g_gl.hdc);  // compatibility profile: highest version the driver offers
    if (!g_gl.ctx || !wglMakeCurrent(g_gl.hdc, g_gl.ctx)) return false;
    if (!LoadGL()) return false;
    typedef BOOL(WINAPI * PFN_swap)(int);
    if (auto swap = (PFN_swap)wglGetProcAddress("wglSwapIntervalEXT")) swap(1);
#endif

    g_gl.prog = Link(kVS, SceneFS().c_str());
    g_gl.bgProg = Link(kBgVS, kBgFS);
    g_gl.partProg = Link(kPartVS, kPartFS);
    if (!g_gl.prog || !g_gl.bgProg || !g_gl.partProg) return false;
    g_gl.pVP = p_glGetUniformLocation(g_gl.partProg, "uVP");
    p_glGenVertexArrays(1, &g_gl.partVao);
    p_glGenBuffers(1, &g_gl.partVbo);
    p_glBindVertexArray(g_gl.partVao);
    p_glBindBuffer(GL_ARRAY_BUFFER, g_gl.partVbo);
    p_glVertexAttribPointer(0, 3, GL_FLOAT, GL_FALSE, 9 * sizeof(float), (void*)0);
    p_glEnableVertexAttribArray(0);
    p_glVertexAttribPointer(1, 2, GL_FLOAT, GL_FALSE, 9 * sizeof(float), (void*)(3 * sizeof(float)));
    p_glEnableVertexAttribArray(1);
    p_glVertexAttribPointer(2, 4, GL_FLOAT, GL_FALSE, 9 * sizeof(float), (void*)(5 * sizeof(float)));
    p_glEnableVertexAttribArray(2);
    g_gl.uMVP = p_glGetUniformLocation(g_gl.prog, "uMVP");
    g_gl.uModel = p_glGetUniformLocation(g_gl.prog, "uModel");
    g_gl.uColor = p_glGetUniformLocation(g_gl.prog, "uColor");
    g_gl.uLit = p_glGetUniformLocation(g_gl.prog, "uLit");
    g_gl.uLightDir = p_glGetUniformLocation(g_gl.prog, "uLightDir");
    g_gl.uEye = p_glGetUniformLocation(g_gl.prog, "uEye");
    g_gl.uFade = p_glGetUniformLocation(g_gl.prog, "uFade");
    g_gl.uBias = p_glGetUniformLocation(g_gl.prog, "uBias");
    g_gl.bgTop = p_glGetUniformLocation(g_gl.bgProg, "uTop");
    g_gl.bgBottom = p_glGetUniformLocation(g_gl.bgProg, "uBottom");
    p_glGenVertexArrays(1, &g_gl.bgVao);

    // grid: 1-unit lines over a 100x100 area on the ground plane (axes drawn separately)
    std::vector<float> grid;
    const int N = 50;
    for (int i = -N; i <= N; ++i) {
        if (i == 0) continue;
        float a[] = {(float)i, 0, (float)-N, 0, 0, 0, (float)i, 0, (float)N, 0, 0, 0,
                     (float)-N, 0, (float)i, 0, 0, 0, (float)N, 0, (float)i, 0, 0, 0};
        grid.insert(grid.end(), a, a + 24);
    }
    g_gl.gridVerts = (int)grid.size() / 6;
    MakeVao(g_gl.gridVao, g_gl.gridVbo, grid);

    const float G = 4000;  // reaches well into the fog, where the sky's own ground takes over
    std::vector<float> ground = {-G, 0, -G, 0, 1, 0, -G, 0, G, 0, 1, 0, G, 0, G, 0, 1, 0,
                                 -G, 0, -G, 0, 1, 0, G, 0, G, 0, 1, 0, G, 0, -G, 0, 1, 0};
    MakeVao(g_gl.groundVao, g_gl.groundVbo, ground);
    std::vector<float> empty(6, 0.0f);
    MakeVao(g_gl.lineVao, g_gl.lineVbo, empty);
    g_sky.ok = InitSkyGL();  // without it Shaded mode keeps the simple studio lighting
    g_ptProg = Link(kFullVS, (std::string(kCompHead) + kLitGLSL + kPTMain).c_str());
    p_glBindFramebuffer(GL_FRAMEBUFFER, 0);
    return true;
}

static void EnsureTargets(int w, int h) {
    int reqSamples = g_vp.hybrid.tier > 0 ? 0 : 4;
    if (w == g_gl.fbW && h == g_gl.fbH && g_gl.msFbo && g_gl.fbSamples == reqSamples) return;
    if (g_gl.msFbo) {
        p_glDeleteFramebuffers(1, &g_gl.msFbo);
        p_glDeleteFramebuffers(1, &g_gl.rsFbo);
        if (g_gl.fbSamples > 0) {
            GLuint rb[3] = {g_gl.msColor, g_gl.msDepth, g_gl.rsColor};
            p_glDeleteRenderbuffers(3, rb);
        } else {
            GLuint t[6] = {g_gl.msColor, g_gl.msDepth, g_gl.msNrm, g_gl.msAlb, g_gl.msMat, g_gl.msLinearDepth};
            glDeleteTextures(6, t);
            GLuint rb[1] = {g_gl.rsColor};
            p_glDeleteRenderbuffers(1, rb);
        }
        g_gl.msNrm = g_gl.msAlb = g_gl.msMat = g_gl.msLinearDepth = 0;
    }
    g_gl.fbW = w; g_gl.fbH = h; g_gl.fbSamples = reqSamples;
    
    p_glGenFramebuffers(1, &g_gl.msFbo);
    p_glBindFramebuffer(GL_FRAMEBUFFER, g_gl.msFbo);

    if (reqSamples > 0) {
        p_glGenRenderbuffers(1, &g_gl.msColor);
        p_glBindRenderbuffer(GL_RENDERBUFFER, g_gl.msColor);
        p_glRenderbufferStorageMultisample(GL_RENDERBUFFER, reqSamples, GL_RGBA8, w, h);
        p_glGenRenderbuffers(1, &g_gl.msDepth);
        p_glBindRenderbuffer(GL_RENDERBUFFER, g_gl.msDepth);
        p_glRenderbufferStorageMultisample(GL_RENDERBUFFER, reqSamples, GL_DEPTH_COMPONENT24, w, h);
        p_glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_RENDERBUFFER, g_gl.msColor);
        p_glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_DEPTH_ATTACHMENT, GL_RENDERBUFFER, g_gl.msDepth);
        const GLenum bufs[1] = {GL_COLOR_ATTACHMENT0};
        p_glDrawBuffers(1, bufs);
    } else {
        auto mkTex = [&](GLuint& t, int internalFmt, int fmt, int type) {
            glGenTextures(1, &t);
            glBindTexture(GL_TEXTURE_2D, t);
            glTexImage2D(GL_TEXTURE_2D, 0, internalFmt, w, h, 0, fmt, type, nullptr);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, 0x2600); // NEAREST
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, 0x2600);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, 0x812F); // CLAMP_TO_EDGE
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, 0x812F);
        };
        mkTex(g_gl.msColor, GL_RGBA8, GL_RGBA, GL_UNSIGNED_BYTE);
        mkTex(g_gl.msDepth, GL_DEPTH_COMPONENT24, GL_DEPTH_COMPONENT, GL_UNSIGNED_INT);
        mkTex(g_gl.msNrm, 0x881A /*RGBA16F*/, GL_RGBA, GL_FLOAT);
        mkTex(g_gl.msAlb, 0x881A, GL_RGBA, GL_FLOAT);
        mkTex(g_gl.msMat, 0x881A, GL_RGBA, GL_FLOAT);
        mkTex(g_gl.msLinearDepth, 0x822E /*R32F*/, 0x1903 /*RED*/, GL_FLOAT);
        
        p_glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, g_gl.msColor, 0);
        p_glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0+1, GL_TEXTURE_2D, g_gl.msNrm, 0);
        p_glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0+2, GL_TEXTURE_2D, g_gl.msAlb, 0);
        p_glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0+3, GL_TEXTURE_2D, g_gl.msMat, 0);
        p_glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0+4, GL_TEXTURE_2D, g_gl.msLinearDepth, 0);
        p_glFramebufferTexture2D(GL_FRAMEBUFFER, GL_DEPTH_ATTACHMENT, GL_TEXTURE_2D, g_gl.msDepth, 0);
        
        const GLenum bufs[5] = {GL_COLOR_ATTACHMENT0, GL_COLOR_ATTACHMENT0+1, GL_COLOR_ATTACHMENT0+2, GL_COLOR_ATTACHMENT0+3, GL_COLOR_ATTACHMENT0+4};
        p_glDrawBuffers(5, bufs);
    }

    p_glGenRenderbuffers(1, &g_gl.rsColor);
    p_glBindRenderbuffer(GL_RENDERBUFFER, g_gl.rsColor);
    p_glRenderbufferStorageMultisample(GL_RENDERBUFFER, 0, GL_RGBA8, w, h);
    p_glGenFramebuffers(1, &g_gl.rsFbo);
    p_glBindFramebuffer(GL_FRAMEBUFFER, g_gl.rsFbo);
    p_glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_RENDERBUFFER, g_gl.rsColor);
}

static void DrawLines(const std::vector<float>& data, const float color[4]) {
    p_glBindVertexArray(g_gl.lineVao);
    p_glBindBuffer(GL_ARRAY_BUFFER, g_gl.lineVbo);
    p_glBufferData(GL_ARRAY_BUFFER, (GLsizeiptr)(data.size() * sizeof(float)), data.data(), GL_STATIC_DRAW);
    p_glUniform4fv(g_gl.uColor, 1, color);
    glDrawArrays(GL_LINES, 0, (GLsizei)data.size() / 6);
}

static void DrawPrims(GLenum prim, const std::vector<float>& data, const float color[4]) {
    if (data.empty()) return;
    p_glBindVertexArray(g_gl.lineVao);
    p_glBindBuffer(GL_ARRAY_BUFFER, g_gl.lineVbo);
    p_glBufferData(GL_ARRAY_BUFFER, (GLsizeiptr)(data.size() * sizeof(float)), data.data(), GL_STREAM_DRAW);
    p_glUniform4fv(g_gl.uColor, 1, color);
    glDrawArrays(prim, 0, (GLsizei)data.size() / 6);
}

// Edit Mode overlay: selected-face tint, edges, vertex dots (vertex mode) or face dots (face mode), and
// the box-select rectangle. Points are pulled slightly toward the camera so they win the depth test
// against the mesh they sit on; in X-ray everything draws on top.
static void DrawEditOverlayLocked(Entity& e, const M4& vpm, V3 eye) {
    auto& st = g_vp.edit;
    const auto& P = e.poly;
    M4 model = e.Model();
    std::vector<V3> W(P.v.size());
    for (size_t i = 0; i < P.v.size(); ++i) {
        V3 w = XformPoint(model, v3(P.v[i].x, P.v[i].y, P.v[i].z));
        W[i] = w + norm(eye - w) * (0.0025f * len(eye - w));
    }
    auto put = [](std::vector<float>& b, V3 p) { float d[6] = {p.x, p.y, p.z, 0, 0, 0}; b.insert(b.end(), d, d + 6); };
    p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
    p_glUniform1i(g_gl.uLit, 0);
    p_glUniform1f(g_gl.uFade, 0);
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    if (g_vp.xray) glDisable(GL_DEPTH_TEST);
    glDepthMask(GL_FALSE);

    // selected faces
    std::vector<float> tint;
    for (size_t t = 0; t < st.triFace.size() && t * 3 + 2 < e.faces.size(); ++t) {
        int fi = st.triFace[t];
        if (fi >= (int)P.fsel.size() || !P.fsel[fi]) continue;
        for (int k = 0; k < 3; ++k) put(tint, W[e.faces[t * 3 + k]]);
    }
    const float tintCol[4] = {1.0f, 0.55f, 0.1f, 0.22f};
    DrawPrims(GL_TRIANGLES, tint, tintCol);

    // edges
    std::vector<float> plain, selected;
    for (auto ed : P.Edges()) {
        auto& b = P.esel.count(ed) ? selected : plain;
        put(b, W[ed.first]); put(b, W[ed.second]);
    }
    const float edgeCol[4] = {0.04f, 0.04f, 0.06f, 0.85f}, selCol[4] = {1.0f, 0.62f, 0.16f, 1.0f};
    glLineWidth(1.2f);
    DrawPrims(GL_LINES, plain, edgeCol);
    glLineWidth(2.0f);
    DrawPrims(GL_LINES, selected, selCol);
    glLineWidth(1.0f);

    // vertex / face dots
    std::vector<float> dots, selDots;
    if (st.mode == hzedit::SelVert) {
        for (size_t i = 0; i < W.size(); ++i) put(i < P.vsel.size() && P.vsel[i] ? selDots : dots, W[i]);
        glPointSize(5.0f);
    } else if (st.mode == hzedit::SelFace) {
        for (size_t fi = 0; fi < P.f.size(); ++fi) {
            hzedit::P3 c = P.FaceCenter((int)fi);
            V3 w = XformPoint(model, v3(c.x, c.y, c.z));
            put(fi < P.fsel.size() && P.fsel[fi] ? selDots : dots, w + norm(eye - w) * (0.0025f * len(eye - w)));
        }
        glPointSize(4.0f);
    }
    const float dotCol[4] = {0.02f, 0.02f, 0.03f, 1.0f};
    DrawPrims(GL_POINTS, dots, dotCol);
    glPointSize(st.mode == hzedit::SelVert ? 6.0f : 5.0f);
    DrawPrims(GL_POINTS, selDots, selCol);
    glPointSize(1.0f);
    glDepthMask(GL_TRUE);
    glEnable(GL_DEPTH_TEST);

    // knife polyline + rubber band to the cursor (screen space)
    if (st.knifeOn) {
        M4 id = Identity();
        p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, id.m);
        float w = (float)std::max(g_vp.width, 1), h = (float)std::max(g_vp.height, 1);
        auto nd = [&](float x, float y) { return v3(2 * x / w - 1, 1 - 2 * y / h, 0); };
        std::vector<float> ln, pt;
        size_t np = st.knife.size() / 2;
        for (size_t i = 0; i < np; ++i) {
            put(pt, nd(st.knife[i * 2], st.knife[i * 2 + 1]));
            if (i + 1 < np) { put(ln, nd(st.knife[i * 2], st.knife[i * 2 + 1])); put(ln, nd(st.knife[i * 2 + 2], st.knife[i * 2 + 3])); }
        }
        if (np > 0) { put(ln, nd(st.knife[np * 2 - 2], st.knife[np * 2 - 1])); put(ln, nd(st.kcx, st.kcy)); }
        glDisable(GL_DEPTH_TEST);
        const float kc[4] = {0.3f, 1.0f, 0.4f, 1.0f};
        glLineWidth(2.0f);
        if (!ln.empty()) DrawPrims(GL_LINES, ln, kc);
        glLineWidth(1.0f);
        glPointSize(7.0f);
        if (!pt.empty()) DrawPrims(GL_POINTS, pt, kc);
        glPointSize(1.0f);
        glEnable(GL_DEPTH_TEST);
        p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
    }
    // box select rectangle (screen space)
    if (st.box) {
        M4 id = Identity();
        p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, id.m);
        float w = (float)std::max(g_vp.width, 1), h = (float)std::max(g_vp.height, 1);
        auto nd = [&](float x, float y) { return v3(2 * x / w - 1, 1 - 2 * y / h, 0); };
        V3 a = nd(st.bx0, st.by0), b = nd(st.bx1, st.by0), c2 = nd(st.bx1, st.by1), d = nd(st.bx0, st.by1);
        std::vector<float> rect;
        put(rect, a); put(rect, b); put(rect, b); put(rect, c2); put(rect, c2); put(rect, d); put(rect, d); put(rect, a);
        glDisable(GL_DEPTH_TEST);
        const float rc[4] = {1, 1, 1, 0.9f};
        DrawPrims(GL_LINES, rect, rc);
        glEnable(GL_DEPTH_TEST);
        p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
    }
}

// Renders the scene into the MSAA target and resolves it into rsFbo. Caller holds g_mutex.
static int g_currentRenderEngine = 0;   // 0 = Aetheris (Classic), 1 = Volcane (Nanite Cluster LOD)
static void AeGpuRenderTickLocked();   // viewport_aetheris.inc
static void DrawPTLocked();       // viewport_aetheris.inc
static bool DrawGBufferDebugLocked(const M4& vpm);   // viewport_gbuffer.inc
static bool ComputeAmbientOcclusionLocked(const M4& vpm, int w, int h);   // viewport_ao.inc
static void StopPTViewLocked();
static void VolcaneGpuRenderTickLocked();   // viewport_volcane.inc
static void DrawVolcaneLocked();           // viewport_volcane.inc
static void StopVolcaneViewLocked();       // viewport_volcane.inc
static void DrawBonesLocked(const M4& vpm);                 // viewport_rig.inc
static void DrawWeightHeatLocked(Entity& e, const M4& vpm);
static void DrawSculptMaskLocked(Entity& e, const M4& vpm); // viewport_sculpt.inc
static void DrawHybridLocked(int w, int h); // viewport_aetheris.inc
// Material image textures live on units 3..6 (0 cloud noise, 1 shadow map, 2 sky history). Pending
// uploads happen here, on the render thread; empty slots get a 1x1 white texture.
static GLuint g_whiteTex = 0;
static void BindEntityTexturesLocked(Entity& e) {
    if (!g_whiteTex) {
        const unsigned char white[4] = {255, 255, 255, 255};
        glGenTextures(1, &g_whiteTex);
        glBindTexture(GL_TEXTURE_2D, g_whiteTex);
        glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA8, 1, 1, 0, GL_RGBA, GL_UNSIGNED_BYTE, white);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    }
    for (int k = 0; k < 4; ++k) {
        auto& t = e.tex[k];
        if (t.pending) {
            t.pending = false;
            if (t.w > 0 && t.h > 0 && t.px.size() == (size_t)t.w * t.h * 4) {
                if (!t.id) glGenTextures(1, &t.id);
                glBindTexture(GL_TEXTURE_2D, t.id);
                glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA8, t.w, t.h, 0, GL_RGBA, GL_UNSIGNED_BYTE, t.px.data());
                p_glGenerateMipmap(GL_TEXTURE_2D);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR_MIPMAP_LINEAR);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_REPEAT);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_REPEAT);
            } else if (t.id) {
                glDeleteTextures(1, &t.id);
                t.id = 0;
            }
            std::vector<unsigned char>().swap(t.px);
        }
        p_glActiveTexture(0x84C0 + 3 + k);
        glBindTexture(GL_TEXTURE_2D, t.id ? t.id : g_whiteTex);
        char name[8] = "uTex0";
        name[4] = (char)('0' + k);
        p_glUniform1i(p_glGetUniformLocation(e.matProg, name), 3 + k);
    }
}

// ═══════════════════════════════════════════════ the scene clock (the Time object) ═══════════════════════════════════════════════
// Everything that animates by itself (rain, waves, the tornado, VFX) reads SceneNow(), not the wall clock, so the Time object can
// slow it, stop it or run it backwards. Without a Time object the speed is 1. The speed graph is read at the real time since it started.
static double WallSeconds() {
    LARGE_INTEGER now, freq;
    QueryPerformanceCounter(&now);
    QueryPerformanceFrequency(&freq);
    return (double)now.QuadPart / (double)freq.QuadPart;
}
struct SceneClock {
    bool on = false, paused = false, reverse = false, loop = true;
    float scale = 1.0f, duration = 10.0f;
    std::vector<std::pair<float, float>> pts;   // (seconds into the graph, speed)
    double curveT = 0.0, time = 0.0, last = 0.0;
    float speed = 1.0f;                         // the effective speed this frame
};
static SceneClock g_clock;
static double SceneNow() { return g_clock.time; }
// Lightning's glow is a flash. Stretched by slow motion (Time object) it would hang blown out for seconds, so its fall-off runs faster the
// slower the scene is (1 at normal speed, ~3 at 0.1x): the glow and haze die down while the channel and its re-strikes still show the slow motion.
static float GlowDecayK() { float s = std::clamp(std::fabs(g_clock.speed), 0.05f, 1.0f); return 1.0f / std::sqrt(s); }
static float ClockGraphSpeed(const SceneClock& c, double t) {
    if (c.pts.empty()) return 1.0f;
    if (t <= c.pts.front().first) return c.pts.front().second;
    for (size_t i = 1; i < c.pts.size(); ++i)
        if (t <= c.pts[i].first) {
            float a = c.pts[i - 1].first, b = c.pts[i].first;
            float k = b > a ? (float)((t - a) / (b - a)) : 1.0f;
            k = k * k * (3.0f - 2.0f * k);   // eased between the points
            return c.pts[i - 1].second + (c.pts[i].second - c.pts[i - 1].second) * k;
        }
    return c.pts.back().second;
}
static void AdvanceSceneClockLocked() {
    SceneClock& c = g_clock;
    double now = WallSeconds();
    double dt = c.last > 0.0 ? std::clamp(now - c.last, 0.0, 0.25) : 0.0;
    c.last = now;
    float s = 1.0f;
    if (c.on) {
        double t = c.curveT;
        if (c.loop && c.duration > 0.01f) t = std::fmod(t, (double)c.duration);
        s = c.paused ? 0.0f : c.scale * ClockGraphSpeed(c, t) * (c.reverse ? -1.0f : 1.0f);
        c.curveT += dt;
    }
    c.speed = s;
    c.time += dt * s;
}

static void RenderSceneLocked() {
    AdvanceSceneClockLocked();
    if (!g_deadTexs.empty()) { glDeleteTextures((GLsizei)g_deadTexs.size(), g_deadTexs.data()); g_deadTexs.clear(); }
    if (!g_deadVaos.empty() || !g_deadVbos.empty() || !g_deadProgs.empty()) {
        if (!g_deadVaos.empty()) p_glDeleteVertexArrays((GLsizei)g_deadVaos.size(), g_deadVaos.data());
        if (!g_deadVbos.empty()) p_glDeleteBuffers((GLsizei)g_deadVbos.size(), g_deadVbos.data());
        for (GLuint p : g_deadProgs) p_glDeleteProgram(p);
        g_deadVaos.clear(); g_deadVbos.clear(); g_deadProgs.clear();
    }
    Viewport& vp = g_vp;
    SyncCameraViewLocked();   // camera view: the view follows the scene camera (also when it's animated)
    if (vp.hwnd) {   // follow the docked window's size every frame: live resizing without waiting for the IPC message
        RECT rc;
        if (GetClientRect(vp.hwnd, &rc) && rc.right > 0 && rc.bottom > 0) { vp.width = rc.right; vp.height = rc.bottom; }
    }
    if (vp.lensMm > 0 && !vp.camView && vp.width > 0 && vp.height > 0)
        vp.fov = std::clamp(2.0f * std::atan(36.0f / vp.lensMm * vp.height / vp.width) / kDeg, 1.0f, 170.0f);
    const int w = vp.width, h = vp.height;
    EnsureTargets(w, h);

    const bool shaded = vp.renderMode == 1 || vp.renderMode == 4;   // 4 = Rendered (path traced) keeps the sky for lighting
    const bool real = shaded && g_sky.ok && vp.skyEnabled;   // realistic sky, sun, shadows
    for (auto& e : vp.entities) {   // upload edited meshes first: the shadow pass draws them
        if (!e.dirty) continue;
        MakeEntityVao(e.vao, e.vbo, e.gpuData);
        e.gpuVerts = (int)e.gpuData.size() / 8;
        e.dirty = false;
    }
    Entity* light = vp.Find("LightNode");
    V3 sunDir = light ? norm(light->pos) : norm(v3(0.4f, 0.8f, -0.5f));
    const SkyFrame* sky = nullptr;
    M4 lightVP = Identity();
    float shadowBias = 0;
    if (real) {
        sky = &UpdateSkyFrame(sunDir, vp.lightIntensity, (std::max(vp.Eye().y, 0.0f) + 2.0f) / 1000.0f);
        V3 shadowDir = sky->night ? sky->sun : sunDir;   // at night the moon casts the shadows
        if (g_hdri.on && !g_hdri.rgb.empty()) {   // HDRI world: shadows fall away from the image's sun
            UpdateHdriLight();
            shadowDir = g_hdriLight.sunDir;
            if (shadowDir.y < 0.1f) shadowDir = norm(v3(shadowDir.x, 0.1f, shadowDir.z));   // below the horizon: keep a usable shadow
        }
        lightVP = SunLightVP(vp, shadowDir);
        shadowBias = 3.0f * SunShadowRadius(vp) / SkyGL::kShadow;
        RenderSkyPassesLocked(vp, *sky, lightVP, (float)(GetTickCount64() % 86400000ull) / 1000.0f);
    }
    GatherLightsLocked(real && sky ? LightLum(sky->sunCol) : 0.0f);
    if (shaded) RenderLightShadowsLocked(vp); else for (int& b : g_lsh.base) b = -1;
    LitParams lit{real, sky, lightVP, shadowBias};

    p_glBindFramebuffer(GL_FRAMEBUFFER, g_gl.msFbo);
    glViewport(0, 0, w, h);
    glEnable(GL_MULTISAMPLE);
    glClearColor(0.1f, 0.1f, 0.12f, 1);
    glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT);

    // ambient occlusion for the Shaded look: its own small normal + depth pre-pass, then the scene's shaders read it (viewport_ao.inc)
    g_aoOn = real && !vp.quadView && !vp.xray && vp.renderMode == 1 && ComputeAmbientOcclusionLocked(vp.ViewProj(), w, h);

    struct ViewQuad {
        int x, y, w, h;
        M4 view, vpm;
        V3 eye;
        bool isMain;
    };
    std::vector<ViewQuad> views;
    if (!vp.quadView) {
        views.push_back({0, 0, w, h, vp.View(), vp.ViewProj(), vp.Eye(), true});
    } else {
        int hw = w / 2, hh = h / 2;
        float aspectTop = (float)hw / std::max(h - hh, 1);
        float extent = vp.dist * 0.5f;
        // 0. Top-Left: Top Ortho (looking down Y)
        M4 viewTop = LookAt(vp.target + v3(0, vp.dist, 0), vp.target, v3(0, 0, -1));
        M4 projTop = Ortho(-extent * aspectTop, extent * aspectTop, -extent, extent, -1000.0f, 1000.0f);
        views.push_back({0, hh, hw, h - hh, viewTop, Mul(projTop, viewTop), vp.target + v3(0, vp.dist, 0), false});

        // 1. Top-Right: User Perspective
        float aspectPersp = (float)(w - hw) / std::max(h - hh, 1);
        M4 projPersp = Perspective(vp.fov, aspectPersp, vp.NearClip(), vp.FarClip());
        M4 viewPersp = vp.View();
        views.push_back({hw, hh, w - hw, h - hh, viewPersp, Mul(projPersp, viewPersp), vp.Eye(), true});

        // 2. Bottom-Left: Front Ortho (looking down Z)
        float aspectFront = (float)hw / std::max(hh, 1);
        M4 viewFront = LookAt(vp.target + v3(0, 0, vp.dist), vp.target, v3(0, 1, 0));
        M4 projFront = Ortho(-extent * aspectFront, extent * aspectFront, -extent, extent, -1000.0f, 1000.0f);
        views.push_back({0, 0, hw, hh, viewFront, Mul(projFront, viewFront), vp.target + v3(0, 0, vp.dist), false});

        // 3. Bottom-Right: Right Ortho (looking down X)
        float aspectRight = (float)(w - hw) / std::max(hh, 1);
        M4 viewRight = LookAt(vp.target + v3(vp.dist, 0, 0), vp.target, v3(0, 1, 0));
        M4 projRight = Ortho(-extent * aspectRight, extent * aspectRight, -extent, extent, -1000.0f, 1000.0f);
        views.push_back({hw, 0, w - hw, hh, viewRight, Mul(projRight, viewRight), vp.target + v3(vp.dist, 0, 0), false});
    }

    for (const auto& vq : views) {
        glViewport(vq.x, vq.y, vq.w, vq.h);
        glScissor(vq.x, vq.y, vq.w, vq.h);
        glEnable(GL_SCISSOR_TEST);

        // background
        glDisable(GL_DEPTH_TEST);
        if (real) DrawSkyBackgroundLocked(lit);
        p_glUseProgram(g_gl.bgProg);
        float top[3] = {0.40f, 0.39f, 0.37f}, bottom[3] = {0.62f, 0.59f, 0.54f};
        float flat[3] = {0.16f, 0.16f, 0.19f};
        p_glUniform3fv(g_gl.bgTop, 1, shaded ? top : flat);
        p_glUniform3fv(g_gl.bgBottom, 1, shaded ? bottom : flat);
        p_glBindVertexArray(g_gl.bgVao);
        if (!real) glDrawArrays(GL_TRIANGLES, 0, 3);

        glEnable(GL_DEPTH_TEST);
        glDepthFunc(GL_LEQUAL);
        p_glUseProgram(g_gl.prog);
        M4 view = vq.view, vpm = vq.vpm;
        V3 eye = vq.eye;
        float eyeA[3] = {eye.x, eye.y, eye.z};
        V3 ld = sunDir * vp.lightIntensity;
        SetLitUniforms(g_gl.prog, lit);
        p_glUniform1i(p_glGetUniformLocation(g_gl.prog, "uCheckerUV"), vp.uvChecker ? 1 : 0);
    float ldA[3] = {ld.x, ld.y, ld.z};
    p_glUniform3fv(g_gl.uLightDir, 1, ldA);
    p_glUniform3fv(g_gl.uEye, 1, eyeA);
    M4 id = Identity();
    p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
    p_glUniformMatrix4fv(g_gl.uModel, 1, GL_FALSE, id.m);

    // grid
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    p_glUniform1i(g_gl.uLit, 0);
    float gridCol[4] = {0.80f, 0.80f, 0.85f, real ? 0.35f : shaded ? 0.55f : 0.25f};
    float xCol[4] = {0.85f, 0.25f, 0.25f, 0.9f}, zCol[4] = {0.3f, 0.75f, 0.3f, 0.9f};
    auto drawGrid = [&]() {
        // the grid and the axes lie exactly on the ground plane: pull them toward the camera in depth (polygon offset does not apply
        // to line primitives), or they z-fight with the ground and shimmer when the view moves. The axes draw even with the grid hidden.
        p_glUniform1f(g_gl.uBias, 3.0e-5f);
        // 1 m lines near the view, then 10 m and 100 m levels as the view zooms out
        for (float s = 1; vp.showGrid && s <= 100000.0f; s *= 10) {   // 1 m .. 100 km levels: zoom out without limit
            if (s > 1 && vp.dist < s * 1.5f) break;
            if (s * 50 > vp.FarClip() * 4) break;
            M4 S = Identity();
            S.m[0] = S.m[5] = S.m[10] = s;
            M4 mv = Mul(vpm, S);
            p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, mv.m);
            p_glUniformMatrix4fv(g_gl.uModel, 1, GL_FALSE, S.m);
            p_glUniform1f(g_gl.uFade, std::max(38.0f, vp.dist * 6.0f) * std::min(s, 10.0f));
            p_glUniform4fv(g_gl.uColor, 1, gridCol);
            p_glBindVertexArray(g_gl.gridVao);
            glDrawArrays(GL_LINES, 0, g_gl.gridVerts);
        }
        p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
        p_glUniformMatrix4fv(g_gl.uModel, 1, GL_FALSE, id.m);
        p_glUniform1f(g_gl.uFade, std::max(38.0f, vp.dist * 6.0f) * 10.0f);
        float L = vp.FarClip();
        DrawLines({-L, 0, 0, 0, 0, 0, L, 0, 0, 0, 0, 0}, xCol);
        DrawLines({0, 0, -L, 0, 0, 0, 0, 0, L, 0, 0, 0}, zCol);
        p_glUniform1f(g_gl.uFade, 0);
        p_glUniform1f(g_gl.uBias, 0.0f);
    };
    drawGrid();

    // entities: 0 = opaque pass, 1 = transparent pass
    for (int pass = 0; pass < 2; ++pass) {
        if (pass == 0) {
            if (vp.xray) { glDepthMask(GL_FALSE); glEnable(GL_BLEND); glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA); }
            else { glDepthMask(GL_TRUE); glDisable(GL_BLEND); }
        } else {
            if (vp.xray) continue; // xray already drew everything blended
            glEnable(GL_BLEND);
            glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
            glDepthMask(GL_FALSE);
        }

        float entityIdx = 0;
        int hybridOn = (pass == 0 && vp.hybrid.tier > 0) ? 1 : 0;
        p_glUniform1i(p_glGetUniformLocation(g_gl.prog, "uHybrid"), hybridOn);
        for (auto& e : vp.entities) {
            entityIdx += 1.0f;
            if (e.dirty) {
                MakeEntityVao(e.vao, e.vbo, e.gpuData);
                e.gpuVerts = (int)e.gpuData.size() / 8;
                e.dirty = false;
            }
            if (e.isCamera || e.hidden) continue;
            if (vp.renderMode == 4 && e.renderHidden && !IsLightEntity(e)) continue;
            if (IsLightEntity(e) && LightIconsReady(e)) continue;

            bool transparent = e.color[3] < 1.0f || (vp.xray && pass == 0);
            if (vp.xray) transparent = true; // drawn in pass 0 anyway
            
            if (pass == 0 && transparent && !vp.xray) continue;
            if (pass == 1 && !transparent) continue;

            M4 model = e.Model();
            M4 mvp = Mul(vpm, model);
            if (e.matState == Entity::MatPending) BuildMaterial(e);
            
            if (e.matState == Entity::MatOk && !vp.xray && vp.renderMode != 3) {
                p_glUseProgram(e.matProg);
                SetLitUniforms(e.matProg, lit);
                BindEntityTexturesLocked(e);
                p_glUniformMatrix4fv(e.mMVP, 1, GL_FALSE, mvp.m);
                p_glUniformMatrix4fv(e.mModel, 1, GL_FALSE, model.m);
                p_glUniform1i(e.mLit, vp.renderMode == 2 ? 0 : 1);
                p_glUniform3fv(e.mLightDir, 1, ldA);
                p_glUniform3fv(e.mEye, 1, eyeA);
                p_glUniform1i(p_glGetUniformLocation(e.matProg, "uHybrid"), hybridOn);
                p_glUniform1f(p_glGetUniformLocation(e.matProg, "uId"), entityIdx);
                p_glBindVertexArray(e.vao);
                glDrawArrays(GL_TRIANGLES, 0, e.gpuVerts);
                p_glActiveTexture(0x84C0);
                p_glUseProgram(g_gl.prog);
                continue;
            }
            
            p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, mvp.m);
            p_glUniformMatrix4fv(g_gl.uModel, 1, GL_FALSE, model.m);
            float c[4] = {e.color[0], e.color[1], e.color[2], vp.xray ? 0.4f : e.color[3]};
            if (vp.renderMode == 3) { c[0] = c[1] = c[2] = 0.72f; }
            p_glUniform1i(g_gl.uLit, (vp.renderMode == 2 || e.emissive) ? 0 : 1);
            p_glUniform4fv(g_gl.uColor, 1, c);
            p_glUniform1f(p_glGetUniformLocation(g_gl.prog, "uId"), entityIdx);
            p_glBindVertexArray(e.vao);
            glDrawArrays(GL_TRIANGLES, 0, e.gpuVerts);
        }
    }
    glDepthMask(GL_TRUE);
    glEnable(GL_BLEND);
    if (vp.renderMode != 4) DrawWorldTilesLocked(vpm, lit, vq.eye);   // World tiles: Ocean / Mountain / Landscape (viewport_world.inc)

    // Rendered mode: the path-traced image covers the raster view; overlays below still draw on top
    if (vp.renderMode == 4 && g_ptProg) {
        if (DrawGBufferDebugLocked(vpm)) { StopPTViewLocked(); StopVolcaneViewLocked(); }   // S1: G-buffer channel instead of the tracer
        else if (g_currentRenderEngine == 1) DrawVolcaneLocked();
        else DrawPTLocked();
        p_glUseProgram(g_gl.prog);
        p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
        p_glUniformMatrix4fv(g_gl.uModel, 1, GL_FALSE, id.m);
        p_glUniform1i(g_gl.uLit, 0);
        glDepthMask(GL_FALSE);
        drawGrid();
        glDepthMask(GL_TRUE);
        DrawWorldTilesLocked(vpm, lit, vq.eye);   // over the traced image, behind nearer objects
    }
    else { 
        if (!(vp.renderMode == 3 && vp.hybrid.tier > 0)) StopPTViewLocked(); 
        StopVolcaneViewLocked(); 
    }

    if (vq.isMain) DrawUnderwaterLocked(vpm, vq.eye);   // under an Ocean's surface: refraction, absorption, caustics (viewport_world.inc)
    if (vq.isMain) DrawWeatherLocked(vpm);   // Rain / Snow / Lightning (viewport_weather.inc)
    if (vq.isMain) DrawVfxLocked(vpm);       // VFX objects: Lightning / Fire / Water / Wind (viewport_vfx.inc)
    if (vq.isMain) DrawTornadoLocked(vpm);   // the Tornado object (viewport_storm.inc)

    // selection outline (wireframe on top of the selected mesh)
    if (vp.edit.on) if (Entity* ed = vp.Find(vp.edit.id)) DrawEditOverlayLocked(*ed, vpm, eye);
    if (vp.weightViz && !vp.edit.on) { if (Entity* wm = vp.Find(vp.selected)) DrawWeightHeatLocked(*wm, vpm); }
    else if (vp.sculptMode && !vp.edit.on) if (Entity* sm = vp.Find(vp.selected)) DrawSculptMaskLocked(*sm, vpm);
    if (!vp.edit.on) DrawBonesLocked(vpm);
    DrawCameraLocked(vpm);
    DrawLightsLocked(vpm);
    DrawLightIconsLocked(vpm);
    DrawObjectBoxLocked();
    DrawGPLocked(vpm);
    if (!vp.sculptMode && !vp.edit.on) {
        float other[4] = {0.85f, 0.42f, 0.08f, 0.5f};
        for (const auto& id : vp.selExtra) {
            Entity* o = vp.Find(id);
            if (!o || o->hidden || o->isCamera || o->lightType || !o->vao) continue;
            M4 omvp = Mul(vpm, o->Model());
            p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, omvp.m);
            p_glUniform1i(g_gl.uLit, 0);
            p_glUniform4fv(g_gl.uColor, 1, other);
            glLineWidth(1.0f);
            if (o->hasPoly) {
                p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
                std::vector<float> lines;
                for (auto ed : o->poly.Edges())
                    for (int i : {ed.first, ed.second}) {
                        V3 w = XformPoint(o->Model(), v3(o->poly.v[i].x, o->poly.v[i].y, o->poly.v[i].z));
                        V3 k = w + norm(eye - w) * (0.002f * len(eye - w));
                        float d[6] = {k.x, k.y, k.z, 0, 0, 0};
                        lines.insert(lines.end(), d, d + 6);
                    }
                DrawLines(lines, other);
            } else {
                glPolygonMode(GL_FRONT_AND_BACK, GL_LINE);
                glEnable(GL_POLYGON_OFFSET_LINE);
                glPolygonOffset(-1, -1);
                p_glBindVertexArray(o->vao);
                glDrawArrays(GL_TRIANGLES, 0, o->gpuVerts);
                glDisable(GL_POLYGON_OFFSET_LINE);
                glPolygonMode(GL_FRONT_AND_BACK, GL_FILL);
            }
        }
    }
    Entity* selE = vp.Find(vp.selected);
    if (Entity* s = (vp.sculptMode || vp.edit.on || (selE && (selE->isCamera || selE->lightType))) ? nullptr : selE) {
        M4 model = s->Model();
        M4 mvp = Mul(vpm, model);
        p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, mvp.m);
        p_glUniform1i(g_gl.uLit, 0);
        float sel[4] = {1.0f, 0.69f, 0.13f, 0.55f};
        p_glUniform4fv(g_gl.uColor, 1, sel);
        glLineWidth(1.0f);
        if (s->hasPoly) {
            // polygon edges, so quads don't show their triangulation diagonal
            p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
            std::vector<float> lines;
            for (auto ed : s->poly.Edges())
                for (int i : {ed.first, ed.second}) {
                    V3 w = XformPoint(model, v3(s->poly.v[i].x, s->poly.v[i].y, s->poly.v[i].z));
                    V3 k = w + norm(eye - w) * (0.002f * len(eye - w));
                    float d[6] = {k.x, k.y, k.z, 0, 0, 0};
                    lines.insert(lines.end(), d, d + 6);
                }
            DrawLines(lines, sel);
        } else {
            glPolygonMode(GL_FRONT_AND_BACK, GL_LINE);
            glEnable(GL_POLYGON_OFFSET_LINE);
            glPolygonOffset(-1, -1);
            p_glBindVertexArray(s->vao);
            glDrawArrays(GL_TRIANGLES, 0, s->gpuVerts);
            glDisable(GL_POLYGON_OFFSET_LINE);
            glPolygonMode(GL_FRONT_AND_BACK, GL_FILL);
        }

        // transform gizmo: world-axis handles from the entity or pivot origin
        if (vp.gizmo != GizmoMode::None && vq.isMain) {
            V3 gPos = (vp.pivotMode == Viewport::PivotMode::Cursor) ? vp.cursor3D :
                      (vp.pivotMode == Viewport::PivotMode::Median && !vp.selExtra.empty()) ? ComputePivotLocked(*s) : s->pos;
            glDisable(GL_DEPTH_TEST);
            p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
            glLineWidth(3.0f);
            float gl = std::max(0.9f, 0.18f * len(eye - gPos));
            const float cols[3][4] = {{0.95f, 0.25f, 0.25f, 1}, {0.35f, 0.9f, 0.35f, 1}, {0.3f, 0.5f, 1.0f, 1}};
            for (int a = 0; a < 3; ++a) {
                V3 d = v3(a == 0, a == 1, a == 2) * gl;
                V3 e2 = gPos + d;
                float c[4];
                std::memcpy(c, cols[a], sizeof c);
                if (vp.gizmoAxis == a) { c[0] = 1; c[1] = 0.85f; c[2] = 0.1f; }
                DrawLines({gPos.x, gPos.y, gPos.z, 0, 0, 0, e2.x, e2.y, e2.z, 0, 0, 0}, c);
            }
            glLineWidth(1.0f);
            glEnable(GL_DEPTH_TEST);
        }
        glLineWidth(1.0f);
    }

    // 3D cursor crosshairs and ring
    if (vp.pivotMode == Viewport::PivotMode::Cursor || vp.cursor3D.x != 0 || vp.cursor3D.y != 0 || vp.cursor3D.z != 0) {
        glDisable(GL_DEPTH_TEST);
        p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
        glLineWidth(1.5f);
        float cr = std::max(0.15f, 0.03f * len(eye - vp.cursor3D));
        float red[4] = {1.0f, 0.2f, 0.2f, 0.9f};
        DrawLines({vp.cursor3D.x - cr * 1.5f, vp.cursor3D.y, vp.cursor3D.z, 0, 0, 0,
                   vp.cursor3D.x + cr * 1.5f, vp.cursor3D.y, vp.cursor3D.z, 0, 0, 0}, red);
        float grn[4] = {0.2f, 1.0f, 0.2f, 0.9f};
        DrawLines({vp.cursor3D.x, vp.cursor3D.y - cr * 1.5f, vp.cursor3D.z, 0, 0, 0,
                   vp.cursor3D.x, vp.cursor3D.y + cr * 1.5f, vp.cursor3D.z, 0, 0, 0}, grn);
        float blu[4] = {0.2f, 0.4f, 1.0f, 0.9f};
        DrawLines({vp.cursor3D.x, vp.cursor3D.y, vp.cursor3D.z - cr * 1.5f, 0, 0, 0,
                   vp.cursor3D.x, vp.cursor3D.y, vp.cursor3D.z + cr * 1.5f, 0, 0, 0}, blu);
        V3 r, u, f;
        vp.CameraBasis(r, u, f);
        std::vector<float> circ;
        const int kSegs = 24;
        for (int i = 0; i < kSegs; ++i) {
            float a0 = (float)i * 2.0f * 3.14159265f / kSegs;
            float a1 = (float)(i + 1) * 2.0f * 3.14159265f / kSegs;
            V3 p0 = vp.cursor3D + r * (std::cos(a0) * cr) + u * (std::sin(a0) * cr);
            V3 p1 = vp.cursor3D + r * (std::cos(a1) * cr) + u * (std::sin(a1) * cr);
            float seg[12] = {p0.x, p0.y, p0.z, 0, 0, 0, p1.x, p1.y, p1.z, 0, 0, 0};
            circ.insert(circ.end(), seg, seg + 12);
        }
        float wht[4] = {0.9f, 0.9f, 0.9f, 0.85f};
        DrawLines(circ, wht);
        glLineWidth(1.0f);
        glEnable(GL_DEPTH_TEST);
    }

    // sculpt brush cursor ring
    if (vp.sculptMode && vp.cursorVisible) {
        p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
        p_glUniform1i(g_gl.uLit, 0);
        V3 n = norm(vp.cursorNormal);
        V3 t = norm(cross(n, std::fabs(n.y) < 0.9f ? v3(0, 1, 0) : v3(1, 0, 0))), b = cross(n, t);
        std::vector<float> ring;
        const int kSeg = 48;
        for (int i = 0; i < kSeg; ++i) {
            for (int k : {i, i + 1}) {
                float a = 2 * 3.14159265f * k / kSeg;
                V3 q = vp.cursorPos + n * 0.004f + (t * std::cos(a) + b * std::sin(a)) * vp.cursorRadius;
                float d[6] = {q.x, q.y, q.z, 0, 0, 0};
                ring.insert(ring.end(), d, d + 6);
            }
        }
        const float col[4] = {1.0f, 1.0f, 1.0f, 0.9f};
        glDisable(GL_DEPTH_TEST);
        glLineWidth(1.5f);
        DrawLines(ring, col);
        glLineWidth(1.0f);
        glEnable(GL_DEPTH_TEST);
    }

    // particles: camera-facing quads, depth-tested against the scene but not writing depth
    if (vp.emitter.enabled) {
        Emitter& em = vp.emitter;
        V3 r, u, f;
        vp.CameraBasis(r, u, f);
        if (!em.ps.empty()) {
            std::vector<float> buf;
            buf.reserve(em.ps.size() * 54);
            const float cu[6][2] = {{-1, -1}, {1, -1}, {1, 1}, {-1, -1}, {1, 1}, {-1, 1}};
            for (const auto& q : em.ps) {
                float t = std::clamp(q.age / q.life, 0.0f, 1.0f);
                float c[4];
                for (int k = 0; k < 4; ++k) c[k] = em.colorStart[k] + (em.colorEnd[k] - em.colorStart[k]) * t;
                for (auto& corner : cu) {
                    V3 v = q.p + r * (corner[0] * em.size) + u * (corner[1] * em.size);
                    float d[9] = {v.x, v.y, v.z, corner[0], corner[1], c[0], c[1], c[2], c[3]};
                    buf.insert(buf.end(), d, d + 9);
                }
            }
            p_glUseProgram(g_gl.partProg);
            p_glUniformMatrix4fv(g_gl.pVP, 1, GL_FALSE, vpm.m);
            p_glBindVertexArray(g_gl.partVao);
            p_glBindBuffer(GL_ARRAY_BUFFER, g_gl.partVbo);
            p_glBufferData(GL_ARRAY_BUFFER, (GLsizeiptr)(buf.size() * sizeof(float)), buf.data(), GL_STREAM_DRAW);
            glEnable(GL_BLEND);
            glDepthMask(GL_FALSE);
            if (em.additive) glBlendFunc(GL_SRC_ALPHA, GL_ONE);
            glDrawArrays(GL_TRIANGLES, 0, (GLsizei)(buf.size() / 9));
            glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
            glDepthMask(GL_TRUE);
            p_glUseProgram(g_gl.prog);
        }
        // emitter marker: small octahedron outline
        p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
        p_glUniform1i(g_gl.uLit, 0);
        const float s = 0.12f;
        V3 c = em.pos, X = v3(s, 0, 0), Y = v3(0, s, 0), Z = v3(0, 0, s);
        V3 ring[4] = {c + X, c + Z, c - X, c - Z};
        std::vector<float> lines;
        auto seg = [&](V3 a, V3 b) { float d[12] = {a.x, a.y, a.z, 0, 0, 0, b.x, b.y, b.z, 0, 0, 0}; lines.insert(lines.end(), d, d + 12); };
        for (int i = 0; i < 4; ++i) { seg(ring[i], ring[(i + 1) % 4]); seg(ring[i], c + Y); seg(ring[i], c - Y); }
        const float mcol[4] = {0.3f, 0.85f, 1.0f, 0.9f};
        DrawLines(lines, mcol);
    }

    // editor particle systems: camera-facing discs
    if (!vp.clouds.empty()) {
        V3 r, u, f;
        vp.CameraBasis(r, u, f);
        const float cu[6][2] = {{-1, -1}, {1, -1}, {1, 1}, {-1, -1}, {1, 1}, {-1, 1}};
        p_glUseProgram(g_gl.partProg);
        p_glUniformMatrix4fv(g_gl.pVP, 1, GL_FALSE, vpm.m);
        p_glBindVertexArray(g_gl.partVao);
        p_glBindBuffer(GL_ARRAY_BUFFER, g_gl.partVbo);
        glEnable(GL_BLEND);
        glDepthMask(GL_FALSE);
        for (auto& [slot, cl] : vp.clouds) {
            size_t n = cl.d.size() / 8;
            if (!n) continue;
            std::vector<float> buf;
            buf.reserve(n * 54);
            for (size_t i = 0; i < n; ++i) {
                const float* q = &cl.d[i * 8];
                for (auto& corner : cu) {
                    V3 v = v3(q[0], q[1], q[2]) + r * (corner[0] * q[3]) + u * (corner[1] * q[3]);
                    float d[9] = {v.x, v.y, v.z, corner[0], corner[1], q[4], q[5], q[6], q[7]};
                    buf.insert(buf.end(), d, d + 9);
                }
            }
            p_glBufferData(GL_ARRAY_BUFFER, (GLsizeiptr)(buf.size() * sizeof(float)), buf.data(), GL_STREAM_DRAW);
            if (cl.additive) glBlendFunc(GL_SRC_ALPHA, GL_ONE); else glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
            glDrawArrays(GL_TRIANGLES, 0, (GLsizei)(buf.size() / 9));
        }
        glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
        glDepthMask(GL_TRUE);
        p_glUseProgram(g_gl.prog);
    }

    if (vq.isMain) DrawPassepartoutLocked();

    // orientation triad (top-right corner, rotation only)
    if (vq.isMain) {
        const int sz = std::max(60, std::min(vq.w, vq.h) / 8);
        glViewport(vq.x + vq.w - sz - 8, vq.y + vq.h - sz - 8, sz, sz);
        glDisable(GL_DEPTH_TEST);
        M4 rot = view;
        rot.m[12] = rot.m[13] = rot.m[14] = 0;
        M4 m = Mul(Mul(Translate(v3(0, 0, -3)), Scale(v3(1, 1, 1))), rot);
        M4 p = Perspective(40, 1, 0.1f, 10);
        M4 mvp = Mul(p, m);
        p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, mvp.m);
        glLineWidth(2.5f);
        const float cols[3][4] = {{0.95f, 0.3f, 0.3f, 1}, {0.4f, 0.9f, 0.4f, 1}, {0.35f, 0.55f, 1.0f, 1}};
        for (int a = 0; a < 3; ++a) DrawLines({0, 0, 0, 0, 0, 0, (float)(a == 0), (float)(a == 1), (float)(a == 2), 0, 0, 0}, cols[a]);
        glLineWidth(1.0f);
        glEnable(GL_DEPTH_TEST);
        glViewport(vq.x, vq.y, vq.w, vq.h);
    }
    glDisable(GL_BLEND);
    } // end for (const auto& vq : views)
    glDisable(GL_SCISSOR_TEST);

    if (vp.quadView) {
        int hw = w / 2, hh = h / 2;
        glViewport(0, 0, w, h);
        glDisable(GL_DEPTH_TEST);
        M4 screenProj = Ortho(0, (float)w, 0, (float)h, -1, 1);
        p_glUseProgram(g_gl.prog);
        p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, screenProj.m);
        p_glUniform1i(g_gl.uLit, 0);
        float divCol[4] = {0.18f, 0.18f, 0.24f, 1.0f};
        glLineWidth(2.0f);
        DrawLines({(float)hw, 0, 0, 0, 0, 0, (float)hw, (float)h, 0, 0, 0, 0,
                   0, (float)hh, 0, 0, 0, 0, (float)w, (float)hh, 0, 0, 0, 0}, divCol);
        glLineWidth(1.0f);
        glEnable(GL_DEPTH_TEST);
    }

    if (vp.renderMode == 3 && vp.hybrid.tier > 0) {
        DrawHybridLocked(w, h);
    }

    p_glBindFramebuffer(GL_READ_FRAMEBUFFER, g_gl.msFbo);
    p_glBindFramebuffer(GL_DRAW_FRAMEBUFFER, g_gl.rsFbo);
    p_glBlitFramebuffer(0, 0, w, h, 0, 0, w, h, GL_COLOR_BUFFER_BIT, GL_NEAREST);
}

static bool RenderLocked() {
    if (!g_vp.hwnd && !g_offscreen) return false;
    if (!g_gl.ok) {
        if (g_gl.thread) return false;  // init already failed once
        g_gl.ok = InitGL(g_vp.hwnd);
        if (!g_gl.ok) return false;
    }
    if (GetCurrentThreadId() != g_gl.thread) return false;
    AeGpuRenderTickLocked();   // F12 renders on the GPU advance here, on the GL thread
    VolcaneGpuRenderTickLocked();
    VfxRenderTickLocked();     // F12: the VFX drawn from the render camera, laid over the traced image
    RECT rc;
    if (GetClientRect(g_vp.hwnd, &rc) && rc.right > 0 && rc.bottom > 0) {
        g_vp.width = rc.right;
        g_vp.height = rc.bottom;
    }
    RenderSceneLocked();
    return true;
}

// ── Gizmo helpers (caller holds g_mutex) ─────────────────────────────────────────────────────────
static float DistToSegment(float px, float py, float ax, float ay, float bx, float by) {
    float dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
    float t = l2 > 0 ? std::clamp(((px - ax) * dx + (py - ay) * dy) / l2, 0.0f, 1.0f) : 0.0f;
    float cx = ax + t * dx - px, cy = ay + t * dy - py;
    return std::sqrt(cx * cx + cy * cy);
}
static int AxisFromString(const char* s) {
    if (!s || !*s) return -1;
    switch (s[0]) {
        case 'x': case 'X': return 0;
        case 'y': case 'Y': return 1;
        case 'z': case 'Z': return 2;
        default: return -1;  // "VIEW" or unknown -> free transform
    }
}
static V3 ComputePivotLocked(const Entity& act) {
    if (g_vp.pivotMode == Viewport::PivotMode::Cursor) return g_vp.cursor3D;
    if (g_vp.pivotMode == Viewport::PivotMode::Median && !g_vp.dragExtra.empty()) {
        V3 sum = g_vp.startPos;
        int count = 1;
        for (const auto& s : g_vp.dragExtra) {
            sum = sum + s.pos;
            count++;
        }
        return sum * (1.0f / count);
    }
    return g_vp.startPos; // Active element, Individual origins, or fallback
}

static void BeginDragLocked(Entity& e, float x, float y) {
    g_vp.dragging = true;
    g_vp.dragX0 = x;
    g_vp.dragY0 = y;
    g_vp.dragEffX = g_vp.dragLastX = x;
    g_vp.dragEffY = g_vp.dragLastY = y;
    g_vp.startPos = e.pos;
    g_vp.startRot = e.rot;
    g_vp.startScl = e.scl;
    g_vp.dragExtra.clear();
    for (const auto& id : g_vp.selExtra)
        if (const Entity* o = g_vp.Find(id); o && id != e.id) g_vp.dragExtra.push_back({id, o->pos, o->rot, o->scl});
    // Add child descendants for parenting
    std::function<void(const std::string&)> addChildren = [&](const std::string& pid) {
        for (const auto& o : g_vp.entities) {
            if (o.parentId == pid && o.id != e.id) {
                if (std::none_of(g_vp.dragExtra.begin(), g_vp.dragExtra.end(), [&](const Viewport::DragStart& d) { return d.id == o.id; })) {
                    g_vp.dragExtra.push_back({o.id, o.pos, o.rot, o.scl});
                }
                addChildren(o.id);
            }
        }
    };
    addChildren(e.id);
    for (const auto& id : g_vp.selExtra) addChildren(id);

    g_vp.dragPivotW = ComputePivotLocked(e);
}

// Applies transform deltas to all extra selected and parented entities according to the active pivot mode:
// Median Point: all objects orbit and scale around the median centroid of the selection.
// Active Element: objects orbit and scale around the active object's origin.
// Individual Origins: objects translate together, but rotate and scale around their own origins.
// 3D Cursor: objects orbit and scale around the 3D cursor position.
static void ApplyDragToExtrasLocked(Entity& act) {
    V3 dp = act.pos - g_vp.startPos, dr = act.rot - g_vp.startRot;
    V3 k = v3(g_vp.startScl.x != 0 ? act.scl.x / g_vp.startScl.x : 1, g_vp.startScl.y != 0 ? act.scl.y / g_vp.startScl.y : 1,
              g_vp.startScl.z != 0 ? act.scl.z / g_vp.startScl.z : 1);

    auto rotAxis = [](V3 v, int ax, float deg) {
        float c = std::cos(deg * kDeg), sn = std::sin(deg * kDeg);
        if (ax == 0) return v3(v.x, v.y * c - v.z * sn, v.y * sn + v.z * c);
        if (ax == 1) return v3(v.x * c + v.z * sn, v.y, -v.x * sn + v.z * c);
        return v3(v.x * c - v.y * sn, v.x * sn + v.y * c, v.z);
    };

    if (g_vp.pivotMode == Viewport::PivotMode::Individual) {
        for (const auto& s : g_vp.dragExtra) {
            Entity* o = g_vp.Find(s.id);
            if (!o) continue;
            switch (g_vp.gizmo) {
                case GizmoMode::Move: o->pos = s.pos + dp; break;
                case GizmoMode::Rotate: o->pos = s.pos; o->rot = s.rot + dr; break;
                case GizmoMode::Scale:
                    o->pos = s.pos;
                    o->scl = v3(s.scl.x * k.x, s.scl.y * k.y, s.scl.z * k.z);
                    break;
                default: break;
            }
        }
        return;
    }

    V3 pivot = g_vp.dragPivotW;

    if (g_vp.pivotMode == Viewport::PivotMode::Median || g_vp.pivotMode == Viewport::PivotMode::Cursor) {
        if (g_vp.gizmo == GizmoMode::Rotate) {
            V3 off = g_vp.startPos - pivot;
            off = rotAxis(rotAxis(rotAxis(off, 0, dr.x), 1, dr.y), 2, dr.z);
            act.pos = pivot + off;
        } else if (g_vp.gizmo == GizmoMode::Scale) {
            V3 off = g_vp.startPos - pivot;
            act.pos = pivot + v3(off.x * k.x, off.y * k.y, off.z * k.z);
        }
    }

    for (const auto& s : g_vp.dragExtra) {
        Entity* o = g_vp.Find(s.id);
        if (!o) continue;
        switch (g_vp.gizmo) {
            case GizmoMode::Move: o->pos = s.pos + dp; break;
            case GizmoMode::Rotate: {
                V3 off = s.pos - pivot;
                off = rotAxis(rotAxis(rotAxis(off, 0, dr.x), 1, dr.y), 2, dr.z);
                o->pos = pivot + off;
                o->rot = s.rot + dr;
                break;
            }
            case GizmoMode::Scale: {
                V3 off = s.pos - pivot;
                o->pos = pivot + v3(off.x * k.x, off.y * k.y, off.z * k.z);
                o->scl = v3(s.scl.x * k.x, s.scl.y * k.y, s.scl.z * k.z);
                break;
            }
            default: break;
        }
    }
}

extern "C" {

__declspec(dllexport) void Aetheris_Viewport_Attach(void* hwnd, int width, int height) {
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    g_vp.hwnd = (HWND)hwnd;
    if (width > 0 && height > 0) { g_vp.width = width; g_vp.height = height; }
}

static double NowSeconds() {
    LARGE_INTEGER now, freq;
    QueryPerformanceCounter(&now);
    QueryPerformanceFrequency(&freq);
    return (double)now.QuadPart / (double)freq.QuadPart;
}

// Stops a flight where it is (caller holds g_mutex). A glide that was easing the lens (camera view in/out)
// leaves the editor lens restored, never stuck half way.
static void CancelFlyLocked() {
    auto& f = g_vp.fly;
    if (f.on && f.fovAnim) g_vp.fov = g_vp.saved.fov;
    f.on = false; f.rot = false; f.fovAnim = false; f.endCam = false;
}

// Advances a camera flight (caller holds g_mutex).
static void StepFlyLocked() {
    auto& f = g_vp.fly;
    if (!f.on) return;
    float t = (float)std::clamp((NowSeconds() - f.start) / f.dur, 0.0, 1.0);
    float e = t * t * t * (t * (t * 6 - 15) + 10);   // smootherstep: gentle start and landing
    g_vp.target = f.t0 + (f.t1 - f.t0) * e;
    g_vp.dist = f.d0 + (f.d1 - f.d0) * e;
    if (f.rot) {
        g_vp.yaw = f.yaw0 + (f.yaw1 - f.yaw0) * e;       // yaw1 is pre-unwrapped to the shortest way round
        g_vp.pitch = f.pitch0 + (f.pitch1 - f.pitch0) * e;
        if (t >= 1) { g_vp.yaw = std::remainder(f.yaw1, 360.0f); g_vp.pitch = f.pitch1; }
    }
    if (f.fovAnim) g_vp.fov = f.fov0 + (f.fov1 - f.fov0) * e;
    if (t >= 1) {
        bool enter = f.endCam;
        f.on = false; f.rot = false; f.fovAnim = false; f.endCam = false;
        if (enter) { g_vp.camView = true; SyncCameraViewLocked(); }   // landed on the camera: now look through it
    }
}

// Blender's Smooth View: numpad presets and the orientation gizmo glide to the new angle instead of snapping.
static const double kSmoothViewSeconds = 0.2;
static void SmoothViewToLocked(float yaw, float pitch) {
    auto& f = g_vp.fly;
    CancelFlyLocked();   // interrupting a flight: hold the pose it reached, keep going from there
    f.t0 = f.t1 = g_vp.target;
    f.d0 = f.d1 = g_vp.dist;
    f.yaw0 = g_vp.yaw;
    f.yaw1 = f.yaw0 + std::remainder(yaw - f.yaw0, 360.0f);   // shortest rotation, never the long way round
    f.pitch0 = g_vp.pitch; f.pitch1 = pitch;
    f.rot = true;
    f.start = NowSeconds();
    f.dur = kSmoothViewSeconds;
    f.on = true;
}

// Real-time particle stepping between frames (caller holds g_mutex).
static void StepRealtimeLocked() {
    StepFlyLocked();
    {
        LARGE_INTEGER now, freq;
        QueryPerformanceCounter(&now);
        QueryPerformanceFrequency(&freq);
        if (g_vp.lastFrame.QuadPart && g_vp.emitter.enabled && g_vp.emitter.playing) {
            float dt = (float)((now.QuadPart - g_vp.lastFrame.QuadPart) / (double)freq.QuadPart);
            g_vp.emitter.Step(std::min(dt, 0.05f));  // clamp hitches (window drags, breakpoints)
        }
        g_vp.lastFrame = now;
    }
}

// True when the docked window's client size is no longer the size the last frame was rendered at (caller holds g_mutex).
static bool WindowSizeChangedLocked() {
    RECT rc;
    return g_vp.hwnd && GetClientRect(g_vp.hwnd, &rc) && rc.right > 0 && rc.bottom > 0
        && (rc.right != g_vp.width || rc.bottom != g_vp.height);
}

// Frames really rendered and presented (the editor's loading screen waits for one at the final size).
static std::atomic<int> g_framesPresented{0};
static int g_lastPresentedW = 0, g_lastPresentedH = 0;

// Renders and blits one frame at the window's current size (caller holds g_mutex).
static bool RenderAndBlitLocked() {
    if (!RenderLocked()) return false;
    // present path: resolved image -> window back buffer
    p_glBindFramebuffer(GL_READ_FRAMEBUFFER, g_gl.rsFbo);
    p_glBindFramebuffer(GL_DRAW_FRAMEBUFFER, 0);
    p_glBlitFramebuffer(0, 0, g_vp.width, g_vp.height, 0, 0, g_vp.width, g_vp.height, GL_COLOR_BUFFER_BIT, GL_NEAREST);
    return true;
}

__declspec(dllexport) void Aetheris_Viewport_RenderFrame() {
    std::lock_guard<std::mutex> lock(g_mutex);
    StepRealtimeLocked();
    if (!RenderAndBlitLocked()) return;
    // the window was resized while this frame rendered (the editor resizes it from another process at any moment):
    // render once more at the new size, so no frame is shown with the old projection
    if (WindowSizeChangedLocked()) RenderAndBlitLocked();
}

__declspec(dllexport) void Aetheris_Viewport_Present() {
    // Called from both the render thread and WM_PAINT on the message thread; only the thread that
    // owns the GL context may swap.
    if (!g_gl.ok || GetCurrentThreadId() != g_gl.thread) return;
    {
        // last check right before the swap: a frame rendered for the old size would be shown stretched with the old
        // field of view for one frame ("POV not instant"), so it is re-rendered at the new size first
        std::lock_guard<std::mutex> lock(g_mutex);
        if (WindowSizeChangedLocked()) RenderAndBlitLocked();
        g_lastPresentedW = g_gl.fbW; g_lastPresentedH = g_gl.fbH;
    }
    SwapBuffers(g_gl.hdc);   // pacing to the compositor is the render loop's job (scripts/__boot__.py: DwmFlush once per frame)
    if (g_gl.fbW > 0) g_framesPresented++;   // counted even when DWM isn't composing the window (the editor is cloaked while loading)
}

// How many frames were rendered and swapped so far, and the size of the last one (0 = GL not up yet).
__declspec(dllexport) int Aetheris_Viewport_FramesPresented(int* width, int* height) {
    if (width) *width = g_lastPresentedW;
    if (height) *height = g_lastPresentedH;
    return g_framesPresented.load();
}

// Renders one frame and copies it (RGBA8, top row first) into `rgba`, which must hold width*height*4
// bytes for the current viewport size (see GetViewportSize). Returns 1 on success.
__declspec(dllexport) int Aetheris_Viewport_ReadPixels(unsigned char* rgba, int width, int height) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!rgba || !RenderLocked() || width != g_vp.width || height != g_vp.height) return 0;
    p_glBindFramebuffer(GL_READ_FRAMEBUFFER, g_gl.rsFbo);
    std::vector<unsigned char> tmp((size_t)width * height * 4);
    glReadPixels(0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, tmp.data());
    for (int y = 0; y < height; ++y)
        std::memcpy(rgba + (size_t)y * width * 4, tmp.data() + (size_t)(height - 1 - y) * width * 4, (size_t)width * 4);
    return 1;
}

// Windowless mode (Linux / macOS): the viewport is width x height pixels and frames are pulled with
// RenderOffscreen. Call again whenever the editor's viewport is resized.
__declspec(dllexport) void Aetheris_Viewport_AttachOffscreen(int width, int height) {
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    g_offscreen = true;
    if (width > 0 && height > 0) { g_vp.width = width; g_vp.height = height; }
}

// Offscreen GPU Y-flip + double-buffered async PBO readback (Linux / macOS):
// Eliminates per-frame CPU row-by-row flip AND eliminates synchronous glReadPixels GPU stalls.
struct OffscreenReadback {
    GLuint flipFbo = 0, flipColor = 0;
    GLuint pbo[2] = {0, 0};
    int w = 0, h = 0;
    int writeIdx = 0, readIdx = 1;
    bool primed = false;

    void Ensure(int width, int height) {
        if (w == width && h == height && flipFbo) return;
        if (flipFbo) { p_glDeleteFramebuffers(1, &flipFbo); flipFbo = 0; }
        if (flipColor) { p_glDeleteRenderbuffers(1, &flipColor); flipColor = 0; }
        if (pbo[0]) { p_glDeleteBuffers(2, pbo); pbo[0] = pbo[1] = 0; }

        w = width; h = height;
        primed = false;
        writeIdx = 0; readIdx = 1;

        p_glGenRenderbuffers(1, &flipColor);
        p_glBindRenderbuffer(GL_RENDERBUFFER, flipColor);
        p_glRenderbufferStorageMultisample(GL_RENDERBUFFER, 0, GL_RGBA8, w, h);
        p_glGenFramebuffers(1, &flipFbo);
        p_glBindFramebuffer(GL_FRAMEBUFFER, flipFbo);
        p_glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_RENDERBUFFER, flipColor);

        if (p_glMapBufferRange && p_glUnmapBuffer) {
            GLsizeiptr bytes = (GLsizeiptr)((size_t)w * (size_t)h * 4u);
            p_glGenBuffers(2, pbo);
            for (int i = 0; i < 2; ++i) {
                p_glBindBuffer(GL_PIXEL_PACK_BUFFER, pbo[i]);
                p_glBufferData(GL_PIXEL_PACK_BUFFER, bytes, nullptr, GL_STREAM_READ);
            }
            p_glBindBuffer(GL_PIXEL_PACK_BUFFER, 0);
        }
    }
};
static OffscreenReadback g_offscreenRb;

// Steps real-time effects, renders a frame and copies it (RGBA8, top row first) into `rgba`, which holds
// width*height*4 bytes. Must always be called from the same thread (it owns the GL context). Returns 1 on
// success, 0 when the size doesn't match AttachOffscreen or there is no OpenGL.
__declspec(dllexport) int Aetheris_Viewport_RenderOffscreen(unsigned char* rgba, int width, int height) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!rgba || width != g_vp.width || height != g_vp.height) return 0;
    StepRealtimeLocked();
    if (!RenderLocked()) return 0;

    g_offscreenRb.Ensure(width, height);

    // Hardware GPU Y-flip from resolved FBO into flipFbo (zero CPU row flip)
    p_glBindFramebuffer(GL_READ_FRAMEBUFFER, g_gl.rsFbo);
    p_glBindFramebuffer(GL_DRAW_FRAMEBUFFER, g_offscreenRb.flipFbo);
    p_glBlitFramebuffer(0, height, width, 0, 0, 0, width, height, GL_COLOR_BUFFER_BIT, GL_NEAREST);
    p_glBindFramebuffer(GL_READ_FRAMEBUFFER, g_offscreenRb.flipFbo);

    const size_t bytes = (size_t)width * (size_t)height * 4u;
    if (g_offscreenRb.pbo[0] && p_glMapBufferRange && p_glUnmapBuffer) {
        if (!g_offscreenRb.primed) {
            // First frame (or first frame after resize): immediate readback so the frame is valid right away,
            // plus prime PBO 0 for non-blocking pipelining on subsequent frames.
            p_glBindBuffer(GL_PIXEL_PACK_BUFFER, 0);
            glReadPixels(0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, rgba);
            p_glBindBuffer(GL_PIXEL_PACK_BUFFER, g_offscreenRb.pbo[0]);
            glReadPixels(0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, nullptr);
            p_glBindBuffer(GL_PIXEL_PACK_BUFFER, 0);
            g_offscreenRb.readIdx = 0;
            g_offscreenRb.writeIdx = 1;
            g_offscreenRb.primed = true;
        } else {
            // Steady state: start async DMA of this frame into write PBO, copy completed previous frame from read PBO.
            p_glBindBuffer(GL_PIXEL_PACK_BUFFER, g_offscreenRb.pbo[g_offscreenRb.writeIdx]);
            glReadPixels(0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, nullptr);
            p_glBindBuffer(GL_PIXEL_PACK_BUFFER, g_offscreenRb.pbo[g_offscreenRb.readIdx]);
            if (const void* mapped = p_glMapBufferRange(GL_PIXEL_PACK_BUFFER, 0, (GLsizeiptr)bytes, GL_MAP_READ_BIT)) {
                std::memcpy(rgba, mapped, bytes);
                p_glUnmapBuffer(GL_PIXEL_PACK_BUFFER);
            }
            p_glBindBuffer(GL_PIXEL_PACK_BUFFER, 0);
            std::swap(g_offscreenRb.readIdx, g_offscreenRb.writeIdx);
        }
    } else {
        glReadPixels(0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, rgba);
    }

    g_lastPresentedW = width;
    g_lastPresentedH = height;
    g_framesPresented++;
    return 1;
}

__declspec(dllexport) void Aetheris_Viewport_GetViewportSize(int* width, int* height) {
    std::lock_guard<std::mutex> lock(g_mutex);
    RECT rc;
    if (g_vp.hwnd && GetClientRect(g_vp.hwnd, &rc) && rc.right > 0 && rc.bottom > 0) {
        g_vp.width = rc.right;
        g_vp.height = rc.bottom;
    }
    if (width) *width = g_vp.width;
    if (height) *height = g_vp.height;
}

// Flies the camera to frame an entity: the orbit target moves to the centre of its world bounds and the
// distance fits the bounds in the view, eased over ~0.45 s (the view direction is kept). Returns 1 if found.
__declspec(dllexport) int Aetheris_Viewport_FocusEntity(const char* id) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!id) return 0;
    for (auto& e : g_vp.entities) {
        if (e.id != id) continue;
        LeaveCameraViewLocked();
        M4 M = e.Model();
        V3 lo = v3(1e30f, 1e30f, 1e30f), hi = v3(-1e30f, -1e30f, -1e30f);
        size_t n = e.positions.size() / 3;
        for (size_t i = 0; i < n; ++i) {
            V3 p = XformPoint(M, v3(e.positions[i * 3], e.positions[i * 3 + 1], e.positions[i * 3 + 2]));
            lo = v3(std::min(lo.x, p.x), std::min(lo.y, p.y), std::min(lo.z, p.z));
            hi = v3(std::max(hi.x, p.x), std::max(hi.y, p.y), std::max(hi.z, p.z));
        }
        if (n == 0) { lo = e.pos - v3(0.5f, 0.5f, 0.5f); hi = e.pos + v3(0.5f, 0.5f, 0.5f); }
        V3 center = (lo + hi) * 0.5f;
        float radius = std::max(len(hi - lo) * 0.5f, 0.05f);
        float fit = radius / std::sin(g_vp.fov * kDeg * 0.5f) * 1.25f;   // whole object in view, with a margin
        auto& f = g_vp.fly;
        CancelFlyLocked();
        f.t0 = g_vp.target; f.d0 = g_vp.dist;
        f.t1 = center; f.d1 = std::clamp(fit, 0.5f, 200.0f);
        f.start = NowSeconds();
        // longer trips take a little longer, like Blender's smooth view
        f.dur = std::clamp(0.3 + 0.08 * std::log1p((double)len(f.t1 - f.t0) + std::fabs(f.d1 - f.d0)), 0.3, 0.8);
        f.on = true;
        return 1;
    }
    return 0;
}

// Orbit Around Selection (Blender): the view turns about the centre of the selected objects instead of the view centre.
static bool g_orbitSel = true;
__declspec(dllexport) void Aetheris_Viewport_SetOrbitAroundSelection(int on) { std::lock_guard<std::mutex> lock(g_mutex); g_orbitSel = on != 0; }

// centre of the selection: the mean of the world-bounds centres of every selected object
static bool SelectionCenterLocked(V3& out) {
    std::vector<std::string> ids;
    if (!g_vp.selected.empty()) ids.push_back(g_vp.selected);
    for (auto& s : g_vp.selExtra) ids.push_back(s);
    V3 sum = v3(0, 0, 0); int n = 0;
    for (auto& id : ids) {
        for (auto& e : g_vp.entities) {
            if (e.id != id) continue;
            // the local bounds centre is cached (a scan of every vertex per orbit step stalled the view and the render thread)
            struct LC { double t = -1; size_t n = 0; V3 c = v3(0, 0, 0); };
            static std::map<std::string, LC> cache;
            double now = NowSeconds();
            LC& lc = cache[id];
            size_t cnt = e.positions.size() / 3;
            if (lc.t < 0 || lc.n != cnt || now - lc.t > 1.0) {
                V3 lo = v3(1e30f, 1e30f, 1e30f), hi = v3(-1e30f, -1e30f, -1e30f);
                for (size_t i = 0; i < cnt; ++i) {
                    V3 p = v3(e.positions[i * 3], e.positions[i * 3 + 1], e.positions[i * 3 + 2]);
                    lo = v3(std::min(lo.x, p.x), std::min(lo.y, p.y), std::min(lo.z, p.z));
                    hi = v3(std::max(hi.x, p.x), std::max(hi.y, p.y), std::max(hi.z, p.z));
                }
                lc.c = cnt ? (lo + hi) * 0.5f : v3(0, 0, 0);
                lc.n = cnt; lc.t = now;
            }
            sum = sum + (cnt ? XformPoint(e.Model(), lc.c) : e.pos);
            ++n;
            break;
        }
    }
    if (!n) return false;
    out = sum * (1.0f / n);
    return true;
}

static V3 RotateAbout(V3 v, V3 axis, float deg) {   // Rodrigues
    float c = std::cos(deg * kDeg), s = std::sin(deg * kDeg);
    return v * c + cross(axis, v) * s + axis * (dot(axis, v) * (1.0f - c));
}

__declspec(dllexport) void Aetheris_Viewport_OrbitCamera(float dyaw, float dpitch) {
    std::lock_guard<std::mutex> lock(g_mutex);
    CancelFlyLocked();
    bool follow = CameraNavLocked();
    V3 pivot;
    bool around = g_orbitSel && !follow && SelectionCenterLocked(pivot);
    V3 eye0 = g_vp.Eye();
    float pitch0 = g_vp.pitch;
    // Blender's turntable (viewrotate_apply): no stop at the poles. Orbiting over the top turns the view upside down and keeps
    // going; while it is upside down the horizontal drag is reversed (vod->reverse) so the scene still follows the mouse.
    // (Looking through a camera keeps the old +-89 degree limit: a camera has no upside-down turntable.)
    float reverse = (!follow && std::cos(g_vp.pitch * kDeg) < 0.0f) ? -1.0f : 1.0f;
    dyaw *= reverse;
    g_vp.yaw += dyaw;
    g_vp.pitch = follow ? std::clamp(g_vp.pitch - dpitch, -89.0f, 89.0f) : std::remainder(g_vp.pitch - dpitch, 360.0f);
    if (around) {
        // turn the eye about the pivot by the same yaw / pitch the view just turned by, then keep looking the same distance ahead
        float dP = std::remainder(g_vp.pitch - pitch0, 360.0f);
        V3 o = RotateAbout(eye0 - pivot, v3(0, 1, 0), dyaw);
        float cy = std::cos(g_vp.yaw * kDeg), sy = std::sin(g_vp.yaw * kDeg);
        o = RotateAbout(o, v3(cy, 0, -sy), -dP);
        V3 eye1 = pivot + o;
        float cp = std::cos(g_vp.pitch * kDeg), sp = std::sin(g_vp.pitch * kDeg);
        g_vp.target = eye1 - v3(g_vp.dist * cp * sy, g_vp.dist * sp, g_vp.dist * cp * cy);
    }
    if (follow) WriteCameraFromViewLocked();
}

__declspec(dllexport) void Aetheris_Viewport_ZoomCamera(float amount) {
    std::lock_guard<std::mutex> lock(g_mutex);
    CancelFlyLocked();   // the user took over
    bool follow = CameraNavLocked();
    // infinite zoom: out is proportional to the distance; in keeps going, and once the orbit distance hits its floor the
    // view moves forward through the scene (the target travels with the eye) instead of stopping
    float want = g_vp.dist - amount * std::max(g_vp.dist * 0.12f, 0.25f);
    if (want < 0.05f)
    {
        V3 r, u, f;
        g_vp.CameraBasis(r, u, f);
        g_vp.target = g_vp.target + f * (0.05f - want);
        want = 0.05f;
    }
    g_vp.dist = std::min(want, g_vp.MaxDist());
    if (follow) WriteCameraFromViewLocked();
}

__declspec(dllexport) void Aetheris_Viewport_PanCamera(float dx, float dy) {
    std::lock_guard<std::mutex> lock(g_mutex);
    CancelFlyLocked();   // the user took over
    bool follow = CameraNavLocked();
    V3 r, u, f;
    g_vp.CameraBasis(r, u, f);
    float k = g_vp.dist * 0.5f;
    g_vp.target = g_vp.target - r * (dx * k) - u * (dy * k);
    if (follow) WriteCameraFromViewLocked();
}

__declspec(dllexport) void Aetheris_Viewport_SetViewPreset(int preset) {
    std::lock_guard<std::mutex> lock(g_mutex);
    LeaveCameraViewLocked();
    switch (preset) {
        case 1: SmoothViewToLocked(0, 0);     break;  // front
        case 2: SmoothViewToLocked(180, 0);   break;  // back
        case 3: SmoothViewToLocked(0, 89);    break;  // top
        case 4: SmoothViewToLocked(0, -89);   break;  // bottom
        case 5: SmoothViewToLocked(90, 0);    break;  // right
        case 6: SmoothViewToLocked(-90, 0);   break;  // left
        default: break;
    }
}

// Orbit camera as 8 floats: target x/y/z, yaw, pitch (degrees), distance, vertical fov (degrees), unused.
__declspec(dllexport) void Aetheris_Viewport_GetCamera(float* out8) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!out8) return;
    float v[8] = {g_vp.target.x, g_vp.target.y, g_vp.target.z, g_vp.yaw, g_vp.pitch, g_vp.dist, g_vp.fov, 0};
    std::memcpy(out8, v, sizeof v);
}

__declspec(dllexport) void Aetheris_Viewport_SetCamera(const float* in8) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!in8) return;
    for (int i = 0; i < 7; ++i) if (!std::isfinite(in8[i])) return;
    LeaveCameraViewLocked();
    g_vp.target = v3(in8[0], in8[1], in8[2]);
    g_vp.yaw = in8[3];
    g_vp.pitch = std::remainder(in8[4], 360.0f);   // upside-down views (pitch past +-90) are valid now, like Blender's turntable
    g_vp.dist = std::clamp(in8[5], 0.05f, g_vp.MaxDist());
    g_vp.fov = std::clamp(in8[6], 10.0f, 120.0f);
}

__declspec(dllexport) void Aetheris_Viewport_SetFov(float degrees) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (std::isfinite(degrees)) (g_vp.camView ? g_vp.saved.fov : g_vp.fov) = std::clamp(degrees, 10.0f, 120.0f);
    g_vp.lensMm = 0;   // an explicit angle overrides the focal length
}

// The editor view's lens, like Blender's View panel: focal length in mm (72 mm sensor width; 0 keeps the current
// angle) and the clipping range in metres. Zooming out is limited by Clip End.
__declspec(dllexport) void Aetheris_Viewport_SetViewLens(float focalMm, float clipStart, float clipEnd) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!std::isfinite(focalMm) || !std::isfinite(clipStart) || !std::isfinite(clipEnd)) return;
    g_vp.lensMm = focalMm > 0 ? std::clamp(focalMm, 1.0f, 5000.0f) : 0.0f;
    g_vp.clipStart = std::clamp(clipStart, 0.0001f, 100.0f);
    g_vp.clipEnd = std::clamp(clipEnd, g_vp.clipStart * 10.0f, 1.0e6f);
    g_vp.dist = std::min(g_vp.dist, g_vp.MaxDist());
}

// Shaded mode's sky: clouds cover 0..1 of the sky, density scales their thickness, speed scales the wind;
// enabled = 0 falls back to the plain studio background and lighting.
__declspec(dllexport) void Aetheris_Viewport_SetSkyParams(float coverage, float density, float speed, int enabled) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (std::isfinite(coverage)) g_vp.cloudCoverage = std::clamp(coverage, 0.0f, 1.0f);
    if (std::isfinite(density)) g_vp.cloudDensity = std::clamp(density, 0.0f, 5.0f);
    if (std::isfinite(speed)) g_vp.cloudSpeed = std::clamp(speed, 0.0f, 50.0f);
    g_vp.skyEnabled = enabled != 0;
}

__declspec(dllexport) void Aetheris_Viewport_SetCloudHeight(float heightKm) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (std::isfinite(heightKm)) g_vp.cloudHeight = std::clamp(heightKm, 0.05f, 50.0f);
}

// Per-triangle-corner UVs for an entity's current mesh (2 floats per corner, `faces` order); count must
// be 6 * triangles, anything else clears them (box projection).
__declspec(dllexport) int Aetheris_Viewport_SetEntityUVs(const char* id, const float* uv, int count) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = g_vp.Find(id ? id : "");
    if (!e) return 0;
    e->SetUVs(uv, count > 0 ? (size_t)count : 0);
    return e->cornerUV.empty() ? (count == 0 ? 1 : 0) : 1;
}

// RGBA8 image for a material texture slot (0..3); w or h = 0 clears it. Uploaded on the render thread.
__declspec(dllexport) int Aetheris_Viewport_SetEntityTexture(const char* id, int slot, int w, int h, const unsigned char* rgba) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = g_vp.Find(id ? id : "");
    if (!e || slot < 0 || slot > 3 || w < 0 || h < 0 || w > 16384 || h > 16384) return 0;
    auto& t = e->tex[slot];
    t.w = w; t.h = h;
    if (w > 0 && h > 0 && rgba) { t.px.assign(rgba, rgba + (size_t)w * h * 4); t.cpu = t.px; t.cw = w; t.ch = h; }
    else { t.px.clear(); t.w = t.h = 0; t.cpu.clear(); t.cw = t.ch = 0; }
    t.pending = true;
    ++t.rev;
    return 1;
}

__declspec(dllexport) void Aetheris_Viewport_SetUVChecker(int on) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.uvChecker = on != 0;
}

__declspec(dllexport) void Aetheris_Viewport_SetLightIntensity(float k) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (std::isfinite(k)) g_vp.lightIntensity = std::clamp(k * 3.0f, 0.0f, 30.0f);
}

__declspec(dllexport) void Aetheris_Viewport_SetRenderMode(int mode) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (mode >= 1 && mode <= 4) g_vp.renderMode = mode;
}

__declspec(dllexport) void Aetheris_Viewport_SetXRay(bool enabled) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.xray = enabled;
}

__declspec(dllexport) void Aetheris_Viewport_SetShowGrid(bool enabled) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.showGrid = enabled;
}

__declspec(dllexport) void Aetheris_Viewport_SetCloudAnimation(bool enabled) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.cloudAnimate = enabled;
}

__declspec(dllexport) void Aetheris_Viewport_SetAspectRatio(float) {}   // size comes from GetClientRect
__declspec(dllexport) void Aetheris_Viewport_UpdateMatrices() {}        // matrices are rebuilt every frame

__declspec(dllexport) void Aetheris_Viewport_SelectEntity(const char* id) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.selected = id ? id : "";
    g_vp.selExtra.clear();
    g_vp.dragging = false;
}

// Multi-selection: newline-separated ids, the first one is the active object ("" clears everything).
__declspec(dllexport) void Aetheris_Viewport_SetSelection(const char* ids) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.selected.clear();
    g_vp.selExtra.clear();
    g_vp.dragging = false;
    std::string all = ids ? ids : "", cur;
    auto push = [&](const std::string& id) {
        if (id.empty() || !g_vp.Find(id)) return;
        if (g_vp.selected.empty()) { g_vp.selected = id; return; }
        if (id != g_vp.selected && std::find(g_vp.selExtra.begin(), g_vp.selExtra.end(), id) == g_vp.selExtra.end()) g_vp.selExtra.push_back(id);
    };
    for (char c : all) { if (c == '\n') { push(cur); cur.clear(); } else cur += c; }
    push(cur);
}

// Writes the selection (active first, newline-separated) into out. Returns how many objects are selected.
__declspec(dllexport) int Aetheris_Viewport_GetSelection(char* out, int cap) {
    std::lock_guard<std::mutex> lock(g_mutex);
    std::string s = g_vp.selected;
    for (const auto& id : g_vp.selExtra) s += "\n" + id;
    if (out && cap > 0) { size_t n = std::min(s.size(), (size_t)cap - 1); std::memcpy(out, s.data(), n); out[n] = 0; }
    return g_vp.selected.empty() ? 0 : 1 + (int)g_vp.selExtra.size();
}

__declspec(dllexport) void Aetheris_Viewport_SetParent(const char* childId, const char* parentId) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!childId) return;
    Entity* c = g_vp.Find(childId);
    if (c) c->parentId = parentId ? parentId : "";
}

__declspec(dllexport) void Aetheris_Viewport_SetPivotMode(int mode) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.pivotMode = (Viewport::PivotMode)std::clamp(mode, 0, 3);
}

__declspec(dllexport) int Aetheris_Viewport_GetPivotMode() {
    std::lock_guard<std::mutex> lock(g_mutex);
    return (int)g_vp.pivotMode;
}

__declspec(dllexport) void Aetheris_Viewport_SetQuadView(int enable) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.quadView = enable != 0;
}

__declspec(dllexport) int Aetheris_Viewport_GetQuadView() {
    std::lock_guard<std::mutex> lock(g_mutex);
    return g_vp.quadView ? 1 : 0;
}

__declspec(dllexport) void Aetheris_Viewport_Set3DCursor(float x, float y, float z) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.cursor3D = v3(x, y, z);
}

__declspec(dllexport) void Aetheris_Viewport_Get3DCursor(float* x, float* y, float* z) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (x) *x = g_vp.cursor3D.x;
    if (y) *y = g_vp.cursor3D.y;
    if (z) *z = g_vp.cursor3D.z;
}

__declspec(dllexport) int Aetheris_Viewport_GetDragExtraIds(char* out, int cap) {
    std::lock_guard<std::mutex> lock(g_mutex);
    std::string s;
    for (size_t i = 0; i < g_vp.dragExtra.size(); ++i) {
        if (i > 0) s += "\n";
        s += g_vp.dragExtra[i].id;
    }
    if (out && cap > 0) {
        size_t n = std::min(s.size(), (size_t)cap - 1);
        std::memcpy(out, s.data(), n);
        out[n] = 0;
    }
    return (int)g_vp.dragExtra.size();
}

// Writes the id of the nearest entity under the pixel into outId ("" when nothing is hit).
__declspec(dllexport) void Aetheris_Viewport_PickEntity(float x, float y, char* outId, int maxLen) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!outId || maxLen <= 0) return;
    outId[0] = 0;
    V3 o, d;
    g_vp.Ray(x, y, o, d);
    float best = 1e30f;
    const Entity* hit = nullptr;
    for (const auto& e : g_vp.entities) {
        if (e.hidden || e.iconHidden) continue;
        M4 model = e.Model();
        for (size_t t = 0; t + 2 < e.faces.size(); t += 3) {
            V3 p[3];
            for (int k = 0; k < 3; ++k) {
                int i = e.faces[t + k];
                p[k] = XformPoint(model, v3(e.positions[i * 3], e.positions[i * 3 + 1], e.positions[i * 3 + 2]));
            }
            // Moller-Trumbore
            V3 e1 = p[1] - p[0], e2 = p[2] - p[0], pv = cross(d, e2);
            float det = dot(e1, pv);
            if (std::fabs(det) < 1e-9f) continue;
            float inv = 1.0f / det;
            V3 tv = o - p[0];
            float u = dot(tv, pv) * inv;
            if (u < 0 || u > 1) continue;
            V3 qv = cross(tv, e1);
            float v = dot(d, qv) * inv;
            if (v < 0 || u + v > 1) continue;
            float dist = dot(e2, qv) * inv;
            if (dist > 1e-4f && dist < best) { best = dist; hit = &e; }
        }
    }
    if (hit) strncpy_s(outId, (size_t)maxLen, hit->id.c_str(), _TRUNCATE);
}

__declspec(dllexport) void Aetheris_Viewport_GetTransform(const char* id, float* px, float* py, float* pz,
                                                          float* rx, float* ry, float* rz,
                                                          float* sx, float* sy, float* sz) {
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    const Entity* e = g_vp.Find(id ? id : "");
    V3 p = e ? e->pos : V3{}, r = e ? e->rot : V3{}, s = e ? e->scl : v3(1, 1, 1);
    if (px) *px = p.x; if (py) *py = p.y; if (pz) *pz = p.z;
    if (rx) *rx = r.x; if (ry) *ry = r.y; if (rz) *rz = r.z;
    if (sx) *sx = s.x; if (sy) *sy = s.y; if (sz) *sz = s.z;
}

__declspec(dllexport) void Aetheris_Viewport_SetTransform(const char* id, float px, float py, float pz,
                                                          float rx, float ry, float rz,
                                                          float sx, float sy, float sz) {
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    if (Entity* e = g_vp.Find(id ? id : "")) {
        e->pos = v3(px, py, pz);
        e->rot = v3(rx, ry, rz);
        e->scl = v3(sx, sy, sz);
    }
}

// Replaces an entity's mesh (x,y,z per vertex, 3 indices per triangle, local space). Unknown ids
// create a new entity. Returns 1 on success, 0 on bad input (e.g. an out-of-range index).
__declspec(dllexport) int Aetheris_Viewport_SetEntityMesh(const char* id, const float* verts, int vcount,
                                                          const int* faces, int fcount) {
    if (!id || !*id || !verts || !faces || vcount <= 0 || fcount <= 0) return 0;
    for (int i = 0; i < fcount * 3; ++i)
        if (faces[i] < 0 || faces[i] >= vcount) return 0;
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    Entity* e = g_vp.Find(id);
    if (!e) {
        Entity n;
        n.id = id;
        g_vp.entities.push_back(n);
        e = &g_vp.entities.back();
    }
    e->SetMesh(verts, vcount, faces, fcount);
    e->hasPoly = false;
    e->poly.Clear();
    if (g_vp.edit.on && g_vp.edit.id == e->id) { g_vp.edit.on = false; g_vp.edit.modal = 0; }
    return 1;
}

// Removes a mesh entity (SetEntityMesh creates them). The camera and light can't be removed. Returns 1 if
// something was removed.
__declspec(dllexport) int Aetheris_Viewport_RemoveEntity(const char* id) {
    if (!id || !*id) return 0;
    std::string s(id);
    if (s == "CameraNode" || s == "LightNode" || s == "SkyNode" || s == "RainNode" || s == "SnowNode" || s == "LightningNode" || s == "FogNode" || s == "WindNode" || s == "MoonNode" || s == "GravityNode" || s == "TornadoNode" || s == "StormNode" || s == "TimeNode") return 0;
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    if (g_vp.activeCam == s) g_vp.activeCam = "CameraNode";
    auto it = std::find_if(g_vp.entities.begin(), g_vp.entities.end(), [&](const Entity& e) { return e.id == s; });
    if (it == g_vp.entities.end()) return 0;
    if (it->vao) g_deadVaos.push_back(it->vao);
    if (it->vbo) g_deadVbos.push_back(it->vbo);
    if (it->matProg) g_deadProgs.push_back(it->matProg);
    for (auto& t : it->tex) if (t.id) g_deadTexs.push_back(t.id);
    g_vp.entities.erase(it);
    if (g_vp.selected == s) { g_vp.selected.clear(); g_vp.dragging = false; }
    return 1;
}

// Base colour (RGB 0..1) used when the entity has no graph material. Returns 1 if the entity exists.
__declspec(dllexport) int Aetheris_Viewport_SetEntityColor(const char* id, float r, float g, float b) {
    if (!id) return 0;
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    Entity* e = g_vp.Find(id);
    if (!e) return 0;
    float c[3] = {r, g, b};
    for (int i = 0; i < 3; ++i) e->color[i] = std::isfinite(c[i]) ? std::clamp(c[i], 0.0f, 1.0f) : e->color[i];
    return 1;
}

// ── Scene enumeration (play mode snapshots every entity's transform) ──────────────────────────────
__declspec(dllexport) int Aetheris_Viewport_GetEntityCount() {
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    return (int)g_vp.entities.size();
}

// Copies the id of entity `index` into outId; returns 1 if the index is valid.
__declspec(dllexport) int Aetheris_Viewport_GetEntityId(int index, char* outId, int maxLen) {
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    if (index < 0 || index >= (int)g_vp.entities.size() || !outId || maxLen <= 0) return 0;
    strncpy_s(outId, (size_t)maxLen, g_vp.entities[index].id.c_str(), _TRUNCATE);
    return 1;
}

// ── Particles ────────────────────────────────────────────────────────────────────────────────────
// colorStart/colorEnd are RGBA (4 floats each; null keeps the current value). spread is the cone
// half-angle in degrees around +Y. additive: 1 additive blending (fire, sparks), 0 alpha (smoke, dust).
__declspec(dllexport) void Aetheris_Viewport_SetEmitterParams(float rate, float speed, float spread, float gravity,
                                                              float lifetime, float size, const float* colorStart,
                                                              const float* colorEnd, int additive, int collide) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Emitter& e = g_vp.emitter;
    e.rate = std::clamp(rate, 0.0f, 5000.0f);
    e.speed = std::max(0.0f, speed);
    e.spread = std::clamp(spread, 0.0f, 180.0f);
    e.gravity = gravity;
    e.lifetime = std::max(0.01f, lifetime);
    e.size = std::clamp(size, 0.001f, 5.0f);
    if (colorStart) std::memcpy(e.colorStart, colorStart, sizeof e.colorStart);
    if (colorEnd) std::memcpy(e.colorEnd, colorEnd, sizeof e.colorEnd);
    e.additive = additive != 0;
    e.collide = collide != 0;
}

__declspec(dllexport) void Aetheris_Viewport_SetEmitterPosition(float x, float y, float z) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.emitter.pos = v3(x, y, z);
}

// enabled: emitter exists/draws; playing: advances in real time on the render thread.
__declspec(dllexport) void Aetheris_Viewport_SetEmitterState(int enabled, int playing) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.emitter.enabled = enabled != 0;
    g_vp.emitter.playing = playing != 0;
}

__declspec(dllexport) void Aetheris_Viewport_ResetParticles() {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.emitter.Reset();
}

// Editor particle system `slot`: count particles of 8 floats (x y z size r g b a). count 0 removes it.
__declspec(dllexport) void Aetheris_Viewport_SetParticleCloud(int slot, const float* data, int count, int additive) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (count <= 0 || !data) { g_vp.clouds.erase(slot); return; }
    auto& c = g_vp.clouds[slot];
    c.d.assign(data, data + (size_t)count * 8);
    c.additive = additive != 0;
}

__declspec(dllexport) void Aetheris_Viewport_ClearParticleClouds() {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.clouds.clear();
}

// Advances the simulation by exactly dt seconds in `steps` equal sub-steps (deterministic).
__declspec(dllexport) void Aetheris_Viewport_StepParticles(float dt, int steps) {
    std::lock_guard<std::mutex> lock(g_mutex);
    steps = std::clamp(steps, 1, 100000);
    for (int i = 0; i < steps; ++i) g_vp.emitter.Step(dt / steps);
}

// Live particle count plus the bounding box of their positions (all zero when empty).
__declspec(dllexport) int Aetheris_Viewport_GetParticleStats(float* minXYZ, float* maxXYZ) {
    std::lock_guard<std::mutex> lock(g_mutex);
    const auto& ps = g_vp.emitter.ps;
    V3 lo = ps.empty() ? V3{} : ps[0].p, hi = lo;
    for (const auto& q : ps) {
        lo = v3(std::min(lo.x, q.p.x), std::min(lo.y, q.p.y), std::min(lo.z, q.p.z));
        hi = v3(std::max(hi.x, q.p.x), std::max(hi.y, q.p.y), std::max(hi.z, q.p.z));
    }
    if (minXYZ) { minXYZ[0] = lo.x; minXYZ[1] = lo.y; minXYZ[2] = lo.z; }
    if (maxXYZ) { maxXYZ[0] = hi.x; maxXYZ[1] = hi.y; maxXYZ[2] = hi.z; }
    return (int)ps.size();
}

// ── Materials ────────────────────────────────────────────────────────────────────────────────────
// Sets an entity's material from a GLSL snippet defining hz_material (see kMatHead); null/empty restores
// the plain colour. Compilation happens on the next rendered frame - poll GetMaterialStatus.
// Returns 1 if the entity exists.
__declspec(dllexport) int Aetheris_Viewport_SetEntityMaterial(const char* id, const char* glsl) {
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    Entity* e = g_vp.Find(id ? id : "");
    if (!e) return 0;
    e->matSrc = glsl ? glsl : "";
    e->matError.clear();
    e->matState = e->matSrc.empty() ? Entity::MatNone : Entity::MatPending;
    return 1;
}

// 0 none, 1 pending (not yet compiled), 2 ok, 3 error (log copied into errBuf), -1 unknown entity.
__declspec(dllexport) int Aetheris_Viewport_GetMaterialStatus(const char* id, char* errBuf, int errLen) {
    std::lock_guard<std::mutex> lock(g_mutex);
    const Entity* e = g_vp.Find(id ? id : "");
    if (!e) return -1;
    if (errBuf && errLen > 0) strncpy_s(errBuf, (size_t)errLen, e->matError.c_str(), _TRUNCATE);
    return e->matState;
}

// ── Sculpting ────────────────────────────────────────────────────────────────────────────────────
// Ray-casts one entity; on a hit returns the triangle, barycentrics and world distance.
static bool RaycastEntityLocked(const Entity& e, V3 o, V3 d, int& tri, float& bu, float& bv, float& dist) {
    M4 model = e.Model();
    dist = 1e30f;
    tri = -1;
    for (size_t t = 0; t + 2 < e.faces.size(); t += 3) {
        V3 p[3];
        for (int k = 0; k < 3; ++k) p[k] = XformPoint(model, e.Pos(e.faces[t + k]));
        V3 e1 = p[1] - p[0], e2 = p[2] - p[0], pv = cross(d, e2);
        float det = dot(e1, pv);
        if (std::fabs(det) < 1e-9f) continue;
        float inv = 1.0f / det;
        V3 tv = o - p[0];
        float u = dot(tv, pv) * inv;
        if (u < 0 || u > 1) continue;
        V3 qv = cross(tv, e1);
        float v = dot(d, qv) * inv;
        if (v < 0 || u + v > 1) continue;
        float h = dot(e2, qv) * inv;
        if (h > 1e-4f && h < dist) { dist = h; tri = (int)t / 3; bu = u; bv = v; }
    }
    return tri >= 0;
}

// Local-space hit point on triangle `tri` (barycentric interpolation avoids inverting the model matrix).
static V3 LocalHit(const Entity& e, int tri, float u, float v) {
    V3 a = e.Pos(e.faces[tri * 3]), b = e.Pos(e.faces[tri * 3 + 1]), c = e.Pos(e.faces[tri * 3 + 2]);
    return a * (1 - u - v) + b * u + c * v;
}

// World brush radius -> local units (approximate under non-uniform scale).
static float LocalRadius(const Entity& e, float worldRadius) {
    float s = (std::fabs(e.scl.x) + std::fabs(e.scl.y) + std::fabs(e.scl.z)) / 3.0f;
    return worldRadius / std::max(s, 1e-6f);
}

__declspec(dllexport) void Aetheris_Viewport_SetSculptMode(int enabled) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.sculptMode = enabled != 0;
    if (!g_vp.sculptMode) g_vp.cursorVisible = false;
}

// Moves the brush ring to the surface under (x, y); hides it when the mouse is off the selected mesh.
__declspec(dllexport) int Aetheris_Viewport_SetBrushCursor(float x, float y, float radius) {
    std::lock_guard<std::mutex> lock(g_mutex);
    const Entity* e = g_vp.Find(g_vp.selected);
    g_vp.cursorVisible = false;
    if (!e) return 0;
    V3 o, d;
    g_vp.Ray(x, y, o, d);
    int tri; float u, v, dist;
    if (!RaycastEntityLocked(*e, o, d, tri, u, v, dist)) return 0;
    M4 model = e->Model();
    V3 a = XformPoint(model, e->Pos(e->faces[tri * 3])), b = XformPoint(model, e->Pos(e->faces[tri * 3 + 1])),
       c = XformPoint(model, e->Pos(e->faces[tri * 3 + 2]));
    g_vp.cursorPos = o + d * dist;
    g_vp.cursorNormal = norm(cross(b - a, c - a));
    g_vp.cursorRadius = radius;
    g_vp.cursorVisible = true;
    return 1;
}

// One brush dab on the selected entity at mouse (x, y). radius is in world units, strength in 0..1
// (negative inverts: carve instead of draw, deflate instead of inflate). Falloff is (1 - (d/r)^2)^2.
// mode: 0 draw (push along the brush's average normal), 1 inflate (each vertex along its own normal),
// 2 smooth (toward the neighbour average), 3 flatten (toward the brush's average plane).
// Returns 1 if the dab hit the mesh and moved vertices.
__declspec(dllexport) int Aetheris_Viewport_SculptAt(float x, float y, float radius, float strength, int mode) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = g_vp.Find(g_vp.selected);
    if (!e || radius <= 0 || mode < 0 || mode > 3) return 0;
    V3 o, d;
    g_vp.Ray(x, y, o, d);
    int tri; float u, v, dist;
    if (!RaycastEntityLocked(*e, o, d, tri, u, v, dist)) return 0;
    const V3 c = LocalHit(*e, tri, u, v);
    const float R = LocalRadius(*e, radius);
    const int vc = (int)e->positions.size() / 3, fc = (int)e->faces.size() / 3;

    std::vector<int> idx;
    std::vector<float> w;
    for (int i = 0; i < vc; ++i) {
        float r = len(e->Pos(i) - c) / R;
        if (r < 1) { idx.push_back(i); w.push_back((1 - r * r) * (1 - r * r)); }
    }
    if (idx.empty()) return 0;

    // area-weighted vertex normals (local space)
    std::vector<V3> N((size_t)vc, V3{});
    for (int t = 0; t < fc; ++t) {
        int a = e->faces[t * 3], b = e->faces[t * 3 + 1], cc = e->faces[t * 3 + 2];
        V3 n = cross(e->Pos(b) - e->Pos(a), e->Pos(cc) - e->Pos(a));
        N[a] = N[a] + n; N[b] = N[b] + n; N[cc] = N[cc] + n;
    }
    V3 avgN{}, centre{};
    float wsum = 0;
    for (size_t k = 0; k < idx.size(); ++k) {
        avgN = avgN + N[idx[k]] * w[k];
        centre = centre + e->Pos(idx[k]) * w[k];
        wsum += w[k];
    }
    avgN = norm(avgN);
    centre = centre * (1.0f / wsum);

    std::vector<float> P = e->positions;
    auto add = [&](int i, V3 delta) { P[i * 3] += delta.x; P[i * 3 + 1] += delta.y; P[i * 3 + 2] += delta.z; };
    const float step = strength * R * 0.1f;  // one full-strength dab moves at most a tenth of the radius
    if (mode == 0) {
        for (size_t k = 0; k < idx.size(); ++k) add(idx[k], avgN * (step * w[k]));
    } else if (mode == 1) {
        for (size_t k = 0; k < idx.size(); ++k) add(idx[k], norm(N[idx[k]]) * (step * w[k]));
    } else if (mode == 2) {
        std::vector<V3> sum((size_t)vc, V3{});
        std::vector<int> cnt((size_t)vc, 0);
        for (int t = 0; t < fc; ++t)
            for (int k = 0; k < 3; ++k) {
                int a = e->faces[t * 3 + k], b = e->faces[t * 3 + (k + 1) % 3];
                sum[a] = sum[a] + e->Pos(b); ++cnt[a];
                sum[b] = sum[b] + e->Pos(a); ++cnt[b];
            }
        float s = std::clamp(std::fabs(strength), 0.0f, 1.0f);
        for (size_t k = 0; k < idx.size(); ++k) {
            int i = idx[k];
            if (cnt[i]) add(i, (sum[i] * (1.0f / cnt[i]) - e->Pos(i)) * (s * w[k]));
        }
    } else {
        float s = std::clamp(std::fabs(strength), 0.0f, 1.0f);
        for (size_t k = 0; k < idx.size(); ++k) {
            int i = idx[k];
            add(i, avgN * (-dot(e->Pos(i) - centre, avgN) * s * w[k]));
        }
    }
    std::vector<int> F = e->faces;  // SetMesh assigns from its arguments, so pass copies
    e->SetMesh(P.data(), vc, F.data(), fc);
    if (e->hasPoly && (int)e->poly.v.size() == vc)
        for (int i = 0; i < vc; ++i) e->poly.v[i] = {P[i * 3], P[i * 3 + 1], P[i * 3 + 2]};
    return 1;
}

// Copies an entity's current local-space mesh out (e.g. after sculpting). Call with null buffers to
// get the counts; returns 1 when the entity exists (and the buffers, if given, were big enough).
__declspec(dllexport) int Aetheris_Viewport_GetEntityMesh(const char* id, float* verts, int maxVerts,
                                                          int* faces, int maxFaces, int* vcount, int* fcount) {
    std::lock_guard<std::mutex> lock(g_mutex);
    const Entity* e = g_vp.Find(id ? id : "");
    if (!e) return 0;
    int vc = (int)e->positions.size() / 3, fc = (int)e->faces.size() / 3;
    if (vcount) *vcount = vc;
    if (fcount) *fcount = fc;
    if (!verts && !faces) return 1;
    if (!verts || !faces || maxVerts < vc || maxFaces < fc) return 0;
    std::memcpy(verts, e->positions.data(), e->positions.size() * sizeof(float));
    std::memcpy(faces, e->faces.data(), e->faces.size() * sizeof(int));
    return 1;
}

__declspec(dllexport) void Aetheris_Viewport_SetGizmoMode(const char* mode) {
    std::lock_guard<std::mutex> lock(g_mutex);
    std::string m = mode ? mode : "";
    g_vp.gizmo = m == "move" ? GizmoMode::Move : m == "rotate" ? GizmoMode::Rotate
               : m == "scale" ? GizmoMode::Scale : GizmoMode::None;
    if (g_vp.gizmo == GizmoMode::None) { g_vp.dragging = false; g_vp.gizmoAxis = -1; }
}

__declspec(dllexport) void Aetheris_Viewport_SetGizmoAxis(const char* axis) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.gizmoAxis = AxisFromString(axis);
}

// Hit test against the drawn gizmo handles; a hit selects that axis and starts a drag.
__declspec(dllexport) bool Aetheris_Viewport_CheckGizmoHit(float x, float y) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = g_vp.Find(g_vp.selected);
    if (!e || g_vp.gizmo == GizmoMode::None) return false;
    M4 vpm = g_vp.ViewProj();
    V3 gPos = (g_vp.pivotMode == Viewport::PivotMode::Cursor) ? g_vp.cursor3D :
              (g_vp.pivotMode == Viewport::PivotMode::Median && !g_vp.selExtra.empty()) ? ComputePivotLocked(*e) : e->pos;
    float gl = std::max(0.9f, 0.18f * len(g_vp.Eye() - gPos));
    float ox, oy;
    if (!Project(vpm, gPos, g_vp.width, g_vp.height, ox, oy)) return false;
    int bestAxis = -1;
    float bestD = 12.0f;  // pixels
    for (int a = 0; a < 3; ++a) {
        float ex, ey;
        if (!Project(vpm, gPos + v3(a == 0, a == 1, a == 2) * gl, g_vp.width, g_vp.height, ex, ey)) continue;
        float dd = DistToSegment(x, y, ox, oy, ex, ey);
        if (dd < bestD) { bestD = dd; bestAxis = a; }
    }
    if (bestAxis < 0) return false;
    g_vp.gizmoAxis = bestAxis;
    BeginDragLocked(*e, x, y);
    return true;
}

// Keyboard (G/R/S) transform: begins a drag from the current mouse position; axis "X"/"Y"/"Z"
// constrains it, "VIEW" is free. Re-calling with a new axis keeps the original start transform.
__declspec(dllexport) void Aetheris_Viewport_StartKeyboardTransform(const char* axis, float x, float y) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = g_vp.Find(g_vp.selected);
    if (!e) return;
    if (!g_vp.dragging) BeginDragLocked(*e, x, y);
    g_vp.gizmoAxis = AxisFromString(axis);
}

// Transform snapping (Blender's Ctrl while dragging): the engine sets 'active' before each drag step.
static struct { bool active = false; float move = 1.0f, rotDeg = 15.0f, scale = 0.1f; } g_snap;

__declspec(dllexport) void Aetheris_Viewport_SetSnap(int active, float move, float rotDeg, float scale) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_snap.active = active != 0;
    if (std::isfinite(move) && move > 1e-4f) g_snap.move = move;
    if (std::isfinite(rotDeg) && rotDeg > 1e-3f) g_snap.rotDeg = rotDeg;
    if (std::isfinite(scale) && scale > 1e-4f) g_snap.scale = scale;
}

static float SnapTo(float v, float step) { return std::round(v / step) * step; }

// Blender's Shift while transforming: the mouse moves the value a tenth as far. Pressing it mid drag continues from where the value is
// (only the movement after that point is scaled), and releasing it does the same, so the value never jumps.
static bool g_precision = false;
__declspec(dllexport) void Aetheris_Viewport_SetPrecision(int active) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_precision = active != 0;
}

__declspec(dllexport) void Aetheris_Viewport_DragGizmo(float x, float y) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = g_vp.Find(g_vp.selected);
    if (!e || !g_vp.dragging || g_vp.gizmo == GizmoMode::None) return;
    {
        const float k = g_precision ? 0.1f : 1.0f;
        g_vp.dragEffX += (x - g_vp.dragLastX) * k;
        g_vp.dragEffY += (y - g_vp.dragLastY) * k;
        g_vp.dragLastX = x; g_vp.dragLastY = y;
    }
    float dx = g_vp.dragEffX - g_vp.dragX0, dy = g_vp.dragEffY - g_vp.dragY0;
    int a = g_vp.gizmoAxis;
    switch (g_vp.gizmo) {
        case GizmoMode::Move: {
            // world units per pixel at the object's depth
            float upp = 2.0f * std::tan(g_vp.fov * kDeg * 0.5f) * len(g_vp.Eye() - g_vp.startPos) / std::max(g_vp.height, 1);
            if (a < 0) {
                V3 r, u, f;
                g_vp.CameraBasis(r, u, f);
                e->pos = g_vp.startPos + r * (dx * upp) - u * (dy * upp);
                if (g_snap.active) e->pos = v3(SnapTo(e->pos.x, g_snap.move), SnapTo(e->pos.y, g_snap.move), SnapTo(e->pos.z, g_snap.move));
            } else {
                // move along the axis by the mouse delta projected onto the axis' screen direction
                M4 vpm = g_vp.ViewProj();
                float ox, oy, ex, ey;
                V3 axis = v3(a == 0, a == 1, a == 2);
                if (!Project(vpm, g_vp.startPos, g_vp.width, g_vp.height, ox, oy) ||
                    !Project(vpm, g_vp.startPos + axis, g_vp.width, g_vp.height, ex, ey)) break;
                float sx = ex - ox, sy = ey - oy, ppu = std::sqrt(sx * sx + sy * sy);
                if (ppu < 1e-3f) break;
                float t = (dx * sx + dy * sy) / (ppu * ppu);
                if (g_snap.active) t = SnapTo(t, g_snap.move);   // whole steps along the axis from the start
                e->pos = g_vp.startPos + axis * t;
            }
            break;
        }
        case GizmoMode::Rotate: {
            float deg = dx * 0.5f;
            if (g_snap.active) deg = SnapTo(deg, g_snap.rotDeg);
            e->rot = g_vp.startRot;
            if (a == 0) e->rot.x += deg; else if (a == 2) e->rot.z += deg; else e->rot.y += deg;
            break;
        }
        case GizmoMode::Scale: {
            float f = std::max(0.01f, 1.0f + dx * 0.01f);
            if (g_snap.active) f = std::max(g_snap.scale, SnapTo(f, g_snap.scale));
            e->scl = g_vp.startScl;
            if (a == 0) e->scl.x *= f;
            else if (a == 1) e->scl.y *= f;
            else if (a == 2) e->scl.z *= f;
            else e->scl = e->scl * f;
            break;
        }
        default: break;
    }
    ApplyDragToExtrasLocked(*e);
}

__declspec(dllexport) void Aetheris_Viewport_ReleaseGizmo() {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.dragging = false;
}

__declspec(dllexport) void Aetheris_Viewport_ConfirmGizmo() {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.dragging = false;
}

__declspec(dllexport) void Aetheris_Viewport_CancelGizmo() {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (Entity* e = g_vp.Find(g_vp.selected); e && g_vp.dragging) {
        e->pos = g_vp.startPos;
        e->rot = g_vp.startRot;
        e->scl = g_vp.startScl;
        for (const auto& s : g_vp.dragExtra)
            if (Entity* o = g_vp.Find(s.id)) { o->pos = s.pos; o->rot = s.rot; o->scl = s.scl; }
    }
    g_vp.dragging = false;
}

// Corner orientation triad: clicking an axis tip snaps the camera to look down that axis
// (X -> right, Y -> top, Z -> front); clicking it again flips to the opposite side.
// Must mirror the triad drawing code in RenderScene (corner rect, camera at -3, 40 degree fov).
__declspec(dllexport) bool Aetheris_Viewport_CheckOrientationGizmoHit(float x, float y) {
    std::lock_guard<std::mutex> lock(g_mutex);
    const int w = g_vp.width, h = g_vp.height;
    const int sz = std::max(60, std::min(w, h) / 8);
    const float x0 = (float)(w - sz - 8), y0 = 8.0f;  // top-left of the triad rect in window pixels
    if (x < x0 || x > x0 + sz || y < y0 || y > y0 + sz) return false;
    M4 rot = g_vp.View();
    rot.m[12] = rot.m[13] = rot.m[14] = 0;
    const M4 mvp = Mul(Perspective(40, 1, 0.1f, 10), Mul(Translate(v3(0, 0, -3)), rot));
    const float radius = std::max(8.0f, sz * 0.15f);
    int best = -1;
    float bestD = radius * radius;
    for (int a = 0; a < 3; ++a) {
        float sx, sy;
        if (!Project(mvp, v3(a == 0, a == 1, a == 2), sz, sz, sx, sy)) continue;
        float dx = x0 + sx - x, dy = y0 + sy - y;
        if (dx * dx + dy * dy < bestD) { bestD = dx * dx + dy * dy; best = a; }
    }
    if (best < 0) return false;
    static const float kPos[3][2] = {{90, 0}, {0, 89}, {0, 0}}, kNeg[3][2] = {{-90, 0}, {0, -89}, {180, 0}};
    const float* pos = kPos[best];
    LeaveCameraViewLocked();
    bool atPos = std::fabs(std::remainder(g_vp.yaw - pos[0], 360.0f)) < 1 && std::fabs(g_vp.pitch - pos[1]) < 1;
    const float* t = atPos ? kNeg[best] : pos;
    SmoothViewToLocked(t[0], t[1]);
    return true;
}

}

// Edit Mode API (polygon meshes, selection, modelling tools)
#include "viewport_edit.inc"
#include "viewport_sculpt.inc"
#include "viewport_aetheris.inc"   // the Aetheris render engine (intern/aetheris) for Rendered mode + F12
#include "viewport_volcane.inc"    // the Volcane Nanite Cluster LOD render engine (intern/volcane) for Rendered mode + F12
#include "viewport_rig.inc"
#include "viewport_camera.inc"
#include "viewport_gpencil.inc"
#include "viewport_icons.inc"
#include "viewport_weather.inc"   // Rain / Snow / Lightning
#include "viewport_vfx.inc"       // VFX objects (superpowers): Lightning / Fire / Water / Wind
#include "viewport_storm.inc"     // the Tornado object, the Storm object's exports
#include "viewport_world.inc"     // World tiles: Ocean / Mountain / Landscape
#include "viewport_gbuffer.inc"
#include "viewport_ao.inc"          // screen-space ambient occlusion for the Shaded look   // G-buffer (normal / albedo / motion / id / depth) for realtime tracing

// ── Read-only state for the HENGINE renderer (ARCHITECTURE §26.9 E2) ─────────────────────────────────────────────
// HENGINECore keeps driving this library for scene edits, picking, gizmos and the modes the new renderer has not
// taken over yet; the HENGINE renderer reads the scene back through these three exports and draws it itself.
extern "C" {

// out24: [0..15] model matrix (column-major, exactly what this library draws), [16..19] colour, [20] flags
// (1 hidden, 2 camera, 4 light, 8 emissive, 16 icon hidden, 32 has custom material, 64 vfx), [21] mesh revision,
// [22] draw-data float count (8 floats per vertex: position, normal, uv), [23] light type. Returns 0 for an unknown id.
__declspec(dllexport) int Aetheris_Viewport_GetEntityState(const char* id, float* out24) {
    std::lock_guard<std::mutex> lock(g_mutex);
    const Entity* e = g_vp.Find(id ? id : "");
    if (!e || !out24) return 0;
    M4 m = e->Model();
    std::memcpy(out24, m.m, 16 * sizeof(float));
    std::memcpy(out24 + 16, e->color, 4 * sizeof(float));
    int flags = (e->hidden ? 1 : 0) | (e->isCamera ? 2 : 0) | (e->lightType ? 4 : 0) | (e->emissive ? 8 : 0) |
                (e->iconHidden ? 16 : 0) | (e->matState == Entity::MatOk ? 32 : 0) | (e->vfxKind ? 64 : 0);
    out24[20] = (float)flags;
    out24[21] = (float)(e->rev & 0xFFFFFF);
    out24[22] = (float)e->gpuData.size();
    out24[23] = (float)e->lightType;
    return 1;
}

// Copies the entity's triangle-expanded draw data (8 floats per vertex) when cap is large enough; returns the float count.
__declspec(dllexport) int Aetheris_Viewport_GetEntityDrawData(const char* id, float* out, int cap) {
    std::lock_guard<std::mutex> lock(g_mutex);
    const Entity* e = g_vp.Find(id ? id : "");
    if (!e) return 0;
    int n = (int)e->gpuData.size();
    if (out && cap >= n) std::memcpy(out, e->gpuData.data(), (size_t)n * sizeof(float));
    return n;
}

// out48: [0..15] view, [16..31] projection (this library's own camera), [32..34] eye, [35] render mode, [36] show grid,
// [37] orbit distance, [38] far clip, [39..41] key light (direction * intensity), [42] sky enabled, [43] x-ray,
// [44] needs this library (1 when a feature the HENGINE renderer does not draw yet is in use), [45] width, [46] height.
__declspec(dllexport) void Aetheris_Viewport_GetViewState(float* out48) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!out48) return;
    InitSceneLocked();
    Viewport& vp = g_vp;
    std::memset(out48, 0, 48 * sizeof(float));
    // the per-frame view updates RenderLocked makes before drawing (camera view follows the scene camera, the lens
    // in mm sets the field of view): the HENGINE renderer draws instead of RenderLocked, so they happen here too
    StepFlyLocked();
    SyncCameraViewLocked();
    if (vp.lensMm > 0 && !vp.camView && vp.width > 0 && vp.height > 0)
        vp.fov = std::clamp(2.0f * std::atan(36.0f / vp.lensMm * vp.height / vp.width) / kDeg, 1.0f, 170.0f);
    M4 view = vp.View(), proj = vp.Proj();
    std::memcpy(out48, view.m, 16 * sizeof(float));
    std::memcpy(out48 + 16, proj.m, 16 * sizeof(float));
    V3 eye = vp.Eye();
    out48[32] = eye.x; out48[33] = eye.y; out48[34] = eye.z;
    out48[35] = (float)vp.renderMode;
    out48[36] = vp.showGrid ? 1.0f : 0.0f;
    out48[37] = vp.dist;
    out48[38] = vp.FarClip();
    const Entity* light = nullptr;
    for (const auto& e : vp.entities) if (e.id == "LightNode") { light = &e; break; }
    V3 sunDir = light ? norm(light->pos) : norm(v3(0.4f, 0.8f, -0.5f));
    V3 ld = sunDir * vp.lightIntensity;
    out48[39] = ld.x; out48[40] = ld.y; out48[41] = ld.z;
    out48[42] = vp.skyEnabled ? 1.0f : 0.0f;
    out48[43] = vp.xray ? 1.0f : 0.0f;
    bool vfx = false;
    for (const auto& e : vp.entities) vfx = vfx || e.vfxKind != 0;
    bool bones = false;
    for (const auto& e : vp.entities) bones = bones || !e.boneSegs.empty();
    bool customMat = false;
    if (vp.renderMode == 1 || vp.renderMode == 2)
        for (const auto& e : vp.entities) customMat = customMat || (!e.hidden && !e.matSrc.empty());
    bool needsLegacy = vp.renderMode == 4 || vp.quadView || vp.edit.on || vp.sculptMode || vp.weightViz || vp.xray || bones ||
                       vp.emitter.enabled || !vp.clouds.empty() || vp.camView || customMat ||
                       g_weather.rain || g_weather.snow || g_weather.lightning ||
                       (g_weather.fog && g_weather.fogDensity > 0.0f) || !g_gp.empty() || g_tornado.on || vfx || vp.hybrid.tier > 0;
    out48[44] = needsLegacy ? 1.0f : 0.0f;
    out48[45] = (float)vp.width;
    out48[46] = (float)vp.height;
    out48[47] = vp.NearClip();
}


// out16: [0] icon kind (-1: not drawn as an icon), [1] icon ready, [2..4] camera frustum half-width, half-height, depth
// (CameraShape), [5] active scene camera, [6] spot angle, [7] light radius, [8] selection (1 active, 2 other selected),
// [9..11] light/camera basis forward, [12..14] right (rotation only, from EntityRot). Returns 0 for an unknown id.
__declspec(dllexport) int Aetheris_Viewport_GetEntityExtra(const char* id, float* out16) {
    std::lock_guard<std::mutex> lock(g_mutex);
    const Entity* e = g_vp.Find(id ? id : "");
    if (!e || !out16) return 0;
    std::memset(out16, 0, 16 * sizeof(float));
    bool light = IsLightEntity(*e);
    out16[0] = light ? (float)LightIconKind(*e) : -1.0f;
    out16[1] = light && LightIconsReady(*e) ? 1.0f : 0.0f;
    if (e->isCamera) {
        float hw, hh, d;
        CameraShape(e->camp, hw, hh, d);
        out16[2] = hw; out16[3] = hh; out16[4] = d;
        out16[5] = e == SceneCamera() ? 1.0f : 0.0f;
    }
    out16[6] = e->lspot;
    out16[7] = e->lradius;
    out16[8] = g_vp.selected == e->id ? 1.0f : std::find(g_vp.selExtra.begin(), g_vp.selExtra.end(), e->id) != g_vp.selExtra.end() ? 2.0f : 0.0f;
    M4 R = EntityRot(*e);
    V3 f = norm(XformPoint(R, v3(0, 0, -1))), r = norm(XformPoint(R, v3(1, 0, 0)));
    out16[9] = f.x; out16[10] = f.y; out16[11] = f.z;
    out16[12] = r.x; out16[13] = r.y; out16[14] = r.z;
    out16[15] = (!e->tex[0].cpu.empty() && e->tex[0].cw > 0 && e->tex[0].ch > 0) ? (float)((e->tex[0].rev & 0xFFFFFF) | 1u) : 0.0f;
    return 1;
}

// Copies light icon `kind` (RGBA8) when cap is large enough; returns w*h*4 (0 when the editor has not sent it).
__declspec(dllexport) int Aetheris_Viewport_GetLightIcon(int kind, unsigned char* rgba, int cap, int* w, int* h) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (kind < 0 || kind > 23) return 0;
    const auto& ic = g_lightIcons[kind];
    if (w) *w = ic.w;
    if (h) *h = ic.h;
    int n = (int)ic.rgba.size();
    if (rgba && cap >= n) std::memcpy(rgba, ic.rgba.data(), (size_t)n);
    return n;
}

// out24: [0] gizmo mode (0 none, 1 move, 2 rotate, 3 scale), [1] hovered/dragged axis (-1 none), [2..4] gizmo origin,
// [5] gizmo drawn (an active, plain-mesh selection), [6..8] 3D cursor, [9] 3D cursor drawn, [10] light icon revision,
// [11] vertical field of view (degrees), [12] viewport height (px).
__declspec(dllexport) void Aetheris_Viewport_GetOverlayState(float* out24) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!out24) return;
    Viewport& vp = g_vp;
    std::memset(out24, 0, 24 * sizeof(float));
    out24[0] = (float)(vp.gizmo == GizmoMode::Move ? 1 : vp.gizmo == GizmoMode::Rotate ? 2 : vp.gizmo == GizmoMode::Scale ? 3 : 0);
    out24[1] = (float)vp.gizmoAxis;
    Entity* selE = vp.Find(vp.selected);
    Entity* s = (vp.sculptMode || vp.edit.on || (selE && (selE->isCamera || selE->lightType))) ? nullptr : selE;
    if (s && vp.gizmo != GizmoMode::None) {
        V3 gPos = (vp.pivotMode == Viewport::PivotMode::Cursor) ? vp.cursor3D
                  : (vp.pivotMode == Viewport::PivotMode::Median && !vp.selExtra.empty()) ? ComputePivotLocked(*s) : s->pos;
        out24[2] = gPos.x; out24[3] = gPos.y; out24[4] = gPos.z;
        out24[5] = 1;
    }
    out24[6] = vp.cursor3D.x; out24[7] = vp.cursor3D.y; out24[8] = vp.cursor3D.z;
    out24[9] = (vp.pivotMode == Viewport::PivotMode::Cursor || vp.cursor3D.x != 0 || vp.cursor3D.y != 0 || vp.cursor3D.z != 0) ? 1.0f : 0.0f;
    out24[10] = (float)(g_lightIconRev & 0xFFFFFF);
    out24[11] = vp.fov;
    out24[12] = (float)vp.height;
}

// out64: physical sky & lighting state (E2 step 3)
// [0..2] sunDir, [3..5] sunCol, [6..8] skyUp, [9..11] skyDown, [12..14] fogCol, [15..17] fogSun,
// [18] exposure, [19] eyeAltKm, [20] uE, [21] night, [22] skyGain, [23] cloudTime, [24] coverage,
// [25] cloudDen, [26] cloudBottom, [27] cloudTop, [28] moonOn, [29] moonSize, [30] moonGlow, [31] stars,
// [32] moonPhase, [33..35] moonCol, [36] stormOn, [37] stormR, [38] stormEye, [39] stormSpin, [40] stormDark,
// [41..42] stormC, [43..46] tornado, [47..50] tornadoAnim, [51..53] camR, [54..56] camU, [57..59] camF,
// [60] tanHalf, [61] aspect, [62] noiseReady, [63] hdriActive.
__declspec(dllexport) void Aetheris_Viewport_GetSkyState(float* out64) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!out64) return;
    InitSceneLocked();
    StartCloudNoiseBakeOnce();
    Viewport& vp = g_vp;
    std::memset(out64, 0, 64 * sizeof(float));
    const Entity* light = nullptr;
    for (const auto& e : vp.entities) if (e.id == "LightNode") { light = &e; break; }
    V3 sunDir = light ? norm(light->pos) : norm(v3(0.4f, 0.8f, -0.5f));
    V3 eye = vp.Eye();
    float altKm = std::max(0.002f, eye.y / 1000.0f);
    const SkyFrame& F = UpdateSkyFrame(sunDir, vp.lightIntensity, altKm);

    float tCenter[4] = {0, 0, 0, 0}, tAnim[4] = {0, 0, 0, 0};
    bool tornadoActive = GetTornadoSkyLocked(eye, tCenter, tAnim);
    static auto t0 = std::chrono::steady_clock::now();
    float timeSec = std::chrono::duration<float>(std::chrono::steady_clock::now() - t0).count();
    float dtc = timeSec - vp.cloudLastT;
    vp.cloudLastT = timeSec;
    if ((vp.cloudAnimate || tornadoActive) && dtc > 0.0f && dtc < 0.5f)
        vp.cloudClock += dtc * (vp.cloudAnimate ? 15.0f : 5.0f);

    bool noiseReady = g_noiseBaked.load();
    float cov = noiseReady ? vp.cloudCoverage : 0.0f;
    if (tornadoActive) cov = std::max(cov, 0.65f);
    float cb = std::max(vp.cloudHeight, 0.05f);

    auto put3 = [&](int idx, V3 v) { out64[idx] = v.x; out64[idx + 1] = v.y; out64[idx + 2] = v.z; };
    put3(0, F.sun); put3(3, F.sunCol); put3(6, F.skyUp); put3(9, F.skyDown); put3(12, F.fogCol); put3(15, F.fogSun);
    out64[18] = F.exposure;
    out64[19] = F.altKm;
    out64[20] = F.night ? 0.0015f : F.E * F.lightI;
    out64[21] = F.night ? 1.0f : 0.0f;
    out64[22] = F.night ? 1.0f : kSkyLookGain;
    out64[23] = vp.cloudClock * vp.cloudSpeed;
    out64[24] = cov;
    out64[25] = vp.cloudDensity;
    out64[26] = cb;
    out64[27] = cb + 3.0f;
    out64[28] = g_moon.on ? 1.0f : 0.0f;
    out64[29] = g_moon.size;
    out64[30] = g_moon.glow;
    out64[31] = g_moon.stars;
    out64[32] = std::acos(std::clamp(2.0f * g_moon.phase - 1.0f, -1.0f, 1.0f));
    out64[33] = g_moon.col[0]; out64[34] = g_moon.col[1]; out64[35] = g_moon.col[2];
    Entity* se = vp.Find("StormNode");
    bool stormOn = g_storm.on && se && !se->hidden;
    out64[36] = stormOn ? 1.0f : 0.0f;
    out64[37] = std::max(g_storm.size, 1.0f);
    out64[38] = g_storm.eye;
    out64[39] = g_storm.spin;
    out64[40] = g_storm.dark;
    out64[41] = g_storm.x + (se ? se->pos.x / 1000.0f : 0.0f);
    out64[42] = g_storm.z + (se ? se->pos.z / 1000.0f : 0.0f);
    std::memcpy(out64 + 43, tCenter, 16);
    std::memcpy(out64 + 47, tAnim, 16);
    V3 r, u, f;
    vp.CameraBasis(r, u, f);
    put3(51, r); put3(54, u); put3(57, f);
    out64[60] = std::tan(vp.fov * kDeg * 0.5f);
    out64[61] = vp.height > 0 ? (float)vp.width / vp.height : 1.0f;
    out64[62] = noiseReady ? 1.0f : 0.0f;
    out64[63] = (g_hdri.on && !g_hdri.rgb.empty()) ? 1.0f : 0.0f;
}

// Copies the baked 128^3 cloud noise volume expanded to RGBA8 (R=shape, G=detail) when cap is large enough.
// Returns 0 while still baking; otherwise N*N*N*4.
__declspec(dllexport) int Aetheris_Viewport_GetSkyNoise(unsigned char* rgba, int cap, int* dim) {
    StartCloudNoiseBakeOnce();
    if (!g_noiseBaked.load() || g_noiseData.empty()) {
        if (dim) *dim = 0;
        return 0;
    }
    const int N = kNoiseN;
    const size_t vox = (size_t)N * N * N;
    const int total = (int)(vox * 4);
    if (dim) *dim = N;
    if (rgba && cap >= total) {
        const uint8_t* src = g_noiseData.data();
        for (size_t i = 0; i < vox; ++i) {
            rgba[i * 4 + 0] = src[i * 2 + 0];
            rgba[i * 4 + 1] = src[i * 2 + 1];
            rgba[i * 4 + 2] = 0;
            rgba[i * 4 + 3] = 255;
        }
    }
    return total;
}

// out20: [0..15] SunLightVP (column-major), [16] shadow radius (m), [17] shadows enabled (1 when sun/moon above horizon).
__declspec(dllexport) void Aetheris_Viewport_GetShadowState(float* out20) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!out20) return;
    InitSceneLocked();
    Viewport& vp = g_vp;
    std::memset(out20, 0, 20 * sizeof(float));
    const Entity* light = nullptr;
    for (const auto& e : vp.entities) if (e.id == "LightNode") { light = &e; break; }
    V3 sunDir = light ? norm(light->pos) : norm(v3(0.4f, 0.8f, -0.5f));
    float altKm = std::max(0.002f, vp.Eye().y / 1000.0f);
    const SkyFrame& F = UpdateSkyFrame(sunDir, vp.lightIntensity, altKm);
    V3 sdir = F.sun;
    if (sdir.y > 0.0f) {
        M4 lvp = SunLightVP(vp, sdir);
        std::memcpy(out20, lvp.m, 16 * sizeof(float));
        out20[16] = SunShadowRadius(vp);
        out20[17] = 1.0f;
    }
}

// Copies entity texture slot (0..3, RGBA8) when cap is large enough; returns w*h*4 (0 when absent).
__declspec(dllexport) int Aetheris_Viewport_GetEntityTexture(const char* id, int slot, unsigned char* rgba, int cap, int* w, int* h, unsigned int* rev) {
    std::lock_guard<std::mutex> lock(g_mutex);
    const Entity* e = g_vp.Find(id ? id : "");
    if (!e || slot < 0 || slot > 3) return 0;
    const auto& t = e->tex[slot];
    if (w) *w = t.cw;
    if (h) *h = t.ch;
    if (rev) *rev = t.rev;
    int n = (int)t.cpu.size();
    if (n <= 0 || n != t.cw * t.ch * 4) return 0;
    if (rgba && cap >= n) std::memcpy(rgba, t.cpu.data(), (size_t)n);
    return n;
}

}  // extern "C"
