// Aetheris - GPU device host side: GL loading, kernel compile, scene upload (SSBOs + sky texture), pass dispatch.
#include "aetheris_gpu.h"

#include <chrono>
#include <cstddef>
#include <cstring>

#include "aetheris_gpu_kernel.h"

#ifdef _WIN32
#define AE_APIENTRY __stdcall
#else
#define AE_APIENTRY
#endif

namespace aetheris::gpu {

// ── the GL subset the GPU device uses (own loader: aetheris doesn't depend on the host's GL headers) ──
using GLenum = unsigned int; using GLuint = unsigned int; using GLint = int; using GLsizei = int;
using GLboolean = unsigned char; using GLbitfield = unsigned int; using GLfloat = float; using GLchar = char;
using GLsizeiptr = std::ptrdiff_t; using GLintptr = std::ptrdiff_t;

enum : GLenum {
    GL_COMPUTE_SHADER = 0x91B9, GL_SHADER_STORAGE_BUFFER = 0x90D2, GL_STATIC_DRAW = 0x88E4,
    GL_COMPILE_STATUS = 0x8B81, GL_LINK_STATUS = 0x8B82, GL_INFO_LOG_LENGTH = 0x8B84,
    GL_TEXTURE_2D = 0x0DE1, GL_RGBA32F = 0x8814, GL_R32F = 0x822E, GL_RGBA = 0x1908, GL_FLOAT = 0x1406,
    GL_READ_WRITE = 0x88BA, GL_READ_ONLY = 0x88B8, GL_WRITE_ONLY = 0x88B9,
    GL_TEXTURE_MIN_FILTER = 0x2801, GL_TEXTURE_MAG_FILTER = 0x2800, GL_TEXTURE_WRAP_S = 0x2802, GL_TEXTURE_WRAP_T = 0x2803,
    GL_LINEAR = 0x2601, GL_NEAREST = 0x2600, GL_REPEAT = 0x2901, GL_CLAMP_TO_EDGE = 0x812F,
    GL_MAJOR_VERSION = 0x821B, GL_MINOR_VERSION = 0x821C, GL_RENDERER = 0x1F01,
    GL_TEXTURE0 = 0x84C0, GL_ACTIVE_TEXTURE = 0x84E0, GL_TEXTURE_BINDING_2D = 0x8069, GL_CURRENT_PROGRAM = 0x8B8D,
};
constexpr GLbitfield GL_ALL_BARRIER_BITS = 0xFFFFFFFFu;
constexpr int kEnvUnit = 7;   // texture unit for the sky, away from the ones the viewport uses

#define AE_GL(X) \
    X(GLuint, glCreateShader, (GLenum)) \
    X(void, glShaderSource, (GLuint, GLsizei, const GLchar* const*, const GLint*)) \
    X(void, glCompileShader, (GLuint)) \
    X(void, glGetShaderiv, (GLuint, GLenum, GLint*)) \
    X(void, glGetShaderInfoLog, (GLuint, GLsizei, GLsizei*, GLchar*)) \
    X(GLuint, glCreateProgram, (void)) \
    X(void, glAttachShader, (GLuint, GLuint)) \
    X(void, glLinkProgram, (GLuint)) \
    X(void, glGetProgramiv, (GLuint, GLenum, GLint*)) \
    X(void, glGetProgramInfoLog, (GLuint, GLsizei, GLsizei*, GLchar*)) \
    X(void, glDeleteShader, (GLuint)) \
    X(void, glUseProgram, (GLuint)) \
    X(GLint, glGetUniformLocation, (GLuint, const GLchar*)) \
    X(void, glUniform1i, (GLint, GLint)) \
    X(void, glUniform2i, (GLint, GLint, GLint)) \
    X(void, glUniform1f, (GLint, GLfloat)) \
    X(void, glUniform3f, (GLint, GLfloat, GLfloat, GLfloat)) \
    X(void, glGenBuffers, (GLsizei, GLuint*)) \
    X(void, glBindBuffer, (GLenum, GLuint)) \
    X(void, glBufferData, (GLenum, GLsizeiptr, const void*, GLenum)) \
    X(void, glBindBufferBase, (GLenum, GLuint, GLuint)) \
    X(void, glDeleteBuffers, (GLsizei, const GLuint*)) \
    X(void, glDispatchCompute, (GLuint, GLuint, GLuint)) \
    X(void, glMemoryBarrier, (GLbitfield)) \
    X(void, glBindImageTexture, (GLuint, GLuint, GLint, GLboolean, GLint, GLenum, GLenum)) \
    X(void, glActiveTexture, (GLenum)) \
    X(void, glGenTextures, (GLsizei, GLuint*)) \
    X(void, glBindTexture, (GLenum, GLuint)) \
    X(void, glTexImage2D, (GLenum, GLint, GLint, GLsizei, GLsizei, GLint, GLenum, GLenum, const void*)) \
    X(void, glTexParameteri, (GLenum, GLenum, GLint)) \
    X(void, glDeleteTextures, (GLsizei, const GLuint*)) \
    X(void, glGetTexImage, (GLenum, GLint, GLenum, GLenum, void*)) \
    X(const unsigned char*, glGetString, (GLenum)) \
    X(void, glGetIntegerv, (GLenum, GLint*)) \
    X(void, glFinish, (void))

#define AE_DECL(ret, name, args) using PFN_##name = ret(AE_APIENTRY*) args; static PFN_##name name##_ = nullptr;
AE_GL(AE_DECL)
#undef AE_DECL

static bool g_ready = false;
static GLuint g_trace = 0, g_resolve = 0, g_rt = 0;
static std::string g_renderer;

static GLuint Compile(const char* src, std::string* err) {
    GLuint sh = glCreateShader_(GL_COMPUTE_SHADER);
    glShaderSource_(sh, 1, &src, nullptr);
    glCompileShader_(sh);
    GLint ok = 0;
    glGetShaderiv_(sh, GL_COMPILE_STATUS, &ok);
    if (!ok) {
        GLint n = 0; glGetShaderiv_(sh, GL_INFO_LOG_LENGTH, &n);
        std::string log((size_t)std::max(n, 1), '\0');
        glGetShaderInfoLog_(sh, n, nullptr, log.data());
        if (err) *err = "kernel compile failed: " + log;
        glDeleteShader_(sh);
        return 0;
    }
    GLuint prog = glCreateProgram_();
    glAttachShader_(prog, sh);
    glLinkProgram_(prog);
    glDeleteShader_(sh);
    glGetProgramiv_(prog, GL_LINK_STATUS, &ok);
    if (!ok) {
        GLint n = 0; glGetProgramiv_(prog, GL_INFO_LOG_LENGTH, &n);
        std::string log((size_t)std::max(n, 1), '\0');
        glGetProgramInfoLog_(prog, n, nullptr, log.data());
        if (err) *err = "kernel link failed: " + log;
        return 0;
    }
    return prog;
}

bool Init(GetProcFn getProc, std::string* err) {
    if (g_ready) return true;
    bool ok = true;
#define AE_LOAD(ret, name, args) name##_ = (PFN_##name)getProc(#name); if (!name##_) ok = false;
    AE_GL(AE_LOAD)
#undef AE_LOAD
    if (!ok) { if (err) *err = "OpenGL 4.3 compute shaders aren't available on this device"; return false; }
    GLint maj = 0, mn = 0;
    glGetIntegerv_(GL_MAJOR_VERSION, &maj);
    glGetIntegerv_(GL_MINOR_VERSION, &mn);
    if (maj < 4 || (maj == 4 && mn < 3)) { if (err) *err = "the GPU driver offers OpenGL " + std::to_string(maj) + "." + std::to_string(mn) + "; Aetheris GPU needs 4.3"; return false; }
    g_trace = Compile(kTraceKernel, err);
    if (!g_trace) return false;
    g_resolve = Compile(kResolveKernel, err);
    if (!g_resolve) return false;
    {
        // the realtime kernel = everything of the trace kernel before its main() + kRealtimeMain
        std::string src = kTraceKernel;
        size_t m = src.rfind("void main() {");
        if (m != std::string::npos) { src = src.substr(0, m) + kRealtimeMain; g_rt = Compile(src.c_str(), err); }
        if (!g_rt && err && !err->empty()) *err = "realtime " + *err;   // not fatal: the progressive path still works
    }
    if (const unsigned char* r = glGetString_(GL_RENDERER)) g_renderer = (const char*)r;
    g_ready = true;
    return true;
}

bool Ready() { return g_ready; }
std::string Renderer() { return g_renderer; }

// ── GL state the viewport relies on is put back after each step ──
struct StateGuard {
    GLint prog = 0, active = 0, tex = 0;
    StateGuard() {
        glGetIntegerv_(GL_CURRENT_PROGRAM, &prog);
        glGetIntegerv_(GL_ACTIVE_TEXTURE, &active);
        glActiveTexture_(GL_TEXTURE0 + kEnvUnit);
        glGetIntegerv_(GL_TEXTURE_BINDING_2D, &tex);
    }
    ~StateGuard() {
        glActiveTexture_(GL_TEXTURE0 + kEnvUnit);
        glBindTexture_(GL_TEXTURE_2D, (GLuint)tex);
        glActiveTexture_((GLenum)active);
        glUseProgram_((GLuint)prog);
    }
};

static GLuint MakeTex(int w, int h, const float* data, bool sky) {
    GLuint t = 0;
    glGenTextures_(1, &t);
    glBindTexture_(GL_TEXTURE_2D, t);
    glTexImage2D_(GL_TEXTURE_2D, 0, (GLint)GL_RGBA32F, w, h, 0, GL_RGBA, GL_FLOAT, data);
    glTexParameteri_(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, sky ? GL_LINEAR : GL_NEAREST);
    glTexParameteri_(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, sky ? GL_LINEAR : GL_LINEAR);
    glTexParameteri_(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, sky ? GL_REPEAT : GL_CLAMP_TO_EDGE);
    glTexParameteri_(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
    return t;
}

GpuJob::GpuJob(std::shared_ptr<Scene> scene, const Camera& cam, int w, int h, int maxBounces, int targetPasses)
    : scene_(std::move(scene)), cam_(cam), w_(w), h_(h), bounces_(maxBounces), target_(targetPasses) {
    if (!g_ready) return;
    StateGuard guard;
    glActiveTexture_(GL_TEXTURE0 + kEnvUnit);
    accum_ = MakeTex(w_, h_, nullptr, false);
    variance_ = MakeTex(w_, h_, nullptr, false);
    display_ = MakeTex(w_, h_, nullptr, false);
    Upload();
}

GpuJob::~GpuJob() {
    if (!g_ready) return;
    GLuint tex[8] = {accum_, variance_, display_, env_, histC_[0], histC_[1], histG_[0], histG_[1]};
    glDeleteTextures_(8, tex);
    glDeleteBuffers_(6, buf_);
}

void GpuJob::SetScene(std::shared_ptr<Scene> scene) {
    if (!g_ready || !scene) return;
    StateGuard guard;
    scene_ = std::move(scene);
    glActiveTexture_(GL_TEXTURE0 + kEnvUnit);
    if (env_) { glDeleteTextures_(1, &env_); env_ = 0; }
    Upload();
}

// Scene -> GPU: std430 layouts matching the kernel's structs (vec4-aligned).
void GpuJob::Upload() {
    const Scene& S = *scene_;
    auto v4 = [](std::vector<float>& o, V3 a, float w) { o.push_back(a.x); o.push_back(a.y); o.push_back(a.z); o.push_back(w); };

    std::vector<float> tris;
    tris.reserve(S.tris.size() * 32);
    for (const Tri& t : S.tris) {
        v4(tris, t.p0, 0); v4(tris, t.e1, 0); v4(tris, t.e2, 0);
        v4(tris, t.n0, 0); v4(tris, t.n1, 0); v4(tris, t.n2, 0);
        tris.insert(tris.end(), {t.uv[0], t.uv[1], t.uv[2], t.uv[3]});
        tris.insert(tris.end(), {t.uv[4], t.uv[5], (float)t.mat, 0});
    }
    struct NodeGpu { float bmin[4], bmax[4]; int meta[4]; };
    std::vector<NodeGpu> nodes;
    nodes.reserve(S.nodes.size());
    for (const BVHNode& n : S.nodes)
        nodes.push_back({{n.bmin.x, n.bmin.y, n.bmin.z, 0}, {n.bmax.x, n.bmax.y, n.bmax.z, 0}, {n.left, n.first, n.count, 0}});

    struct MatGpu { float baseMetal[4], emitRough[4]; int tex[4]; float transIor[4]; float ex0[4], ex1[4], ex2[4]; };   // ex0 = sheen, lustre, micro, sss; ex1 = coat, coatRough, aniso, alphaTex; ex2 = alpha, clip
    std::vector<MatGpu> mats;
    std::vector<uint32_t> texels;
    for (const Material& m : S.mats) {
        MatGpu g{{m.base.x, m.base.y, m.base.z, m.metal}, {m.emit.x, m.emit.y, m.emit.z, m.rough}, {m.detail ? 1 : 0, 0, 0, 0}, {m.transmission, m.ior, 0, 0},
                  {m.sheen, m.lustre, m.micro, m.sss}, {m.coat, m.coatRough, m.aniso, m.alphaTex ? 1.0f : 0.0f}, {m.alpha, m.clip, 0, 0}};
        if (m.tex && m.texW > 0 && m.texH > 0 && m.tex->size() >= (size_t)m.texW * m.texH * 4) {
            g.tex[1] = (int)texels.size(); g.tex[2] = m.texW; g.tex[3] = m.texH;
            size_t n = (size_t)m.texW * m.texH;
            size_t at = texels.size();
            texels.resize(at + n);
            std::memcpy(texels.data() + at, m.tex->data(), n * 4);   // RGBA8 bytes = little-endian uint per texel
        }
        mats.push_back(g);
    }
    std::vector<float> lights;
    for (const Light& l : S.lights) {
        v4(lights, l.pos, (float)l.type); v4(lights, l.dir, l.cosO); v4(lights, l.col, l.cosI); v4(lights, V3{l.radius, 0, 0}, 0);
    }

    // empty buffers still need storage to bind
    auto upload = [&](int slot, const void* data, size_t bytes) {
        if (!buf_[slot]) glGenBuffers_(1, &buf_[slot]);
        glBindBuffer_(GL_SHADER_STORAGE_BUFFER, buf_[slot]);
        static const float zero[16] = {};
        glBufferData_(GL_SHADER_STORAGE_BUFFER, (GLsizeiptr)(bytes ? bytes : sizeof zero), bytes ? data : zero, GL_STATIC_DRAW);
    };
    upload(0, tris.data(), tris.size() * sizeof(float));
    upload(1, nodes.data(), nodes.size() * sizeof(NodeGpu));
    upload(2, S.order.data(), S.order.size() * sizeof(int));
    upload(3, mats.data(), mats.size() * sizeof(MatGpu));
    upload(4, lights.data(), lights.size() * sizeof(float));
    upload(5, texels.data(), texels.size() * sizeof(uint32_t));
    glBindBuffer_(GL_SHADER_STORAGE_BUFFER, 0);

    std::vector<float> env((size_t)S.envW * S.envH * 4, 0.0f);
    for (size_t i = 0; i < S.env.size() && i * 4 + 2 < env.size(); ++i) { env[i * 4] = S.env[i].x; env[i * 4 + 1] = S.env[i].y; env[i * 4 + 2] = S.env[i].z; }
    env_ = MakeTex(std::max(S.envW, 1), std::max(S.envH, 1), env.data(), true);
}

void GpuJob::Step(double budgetMs) {
    if (!g_ready || Done()) return;
    StateGuard guard;
    const Scene& S = *scene_;
    glUseProgram_(g_trace);
    auto U = [&](const char* n) { return glGetUniformLocation_(g_trace, n); };
    glUniform3f_(U("uSunDir"), S.sunDir.x, S.sunDir.y, S.sunDir.z);
    glUniform3f_(U("uSunCol"), S.sunCol.x, S.sunCol.y, S.sunCol.z);
    glUniform3f_(U("uGroundAlb"), S.groundAlb.x, S.groundAlb.y, S.groundAlb.z);
    glUniform1i_(U("uGroundOn"), S.ground ? 1 : 0);
    glUniform1f_(U("uSunCos"), S.sunCos);
    glUniform1f_(U("uExposure"), S.exposure);
    glUniform1f_(U("uFogDensity"), S.fogDensity);
    glUniform3f_(U("uFogColor"), S.fogColor.x, S.fogColor.y, S.fogColor.z);
    glUniform3f_(U("uEye"), cam_.eye.x, cam_.eye.y, cam_.eye.z);
    glUniform3f_(U("uCamR"), cam_.r.x, cam_.r.y, cam_.r.z);
    glUniform3f_(U("uCamU"), cam_.u.x, cam_.u.y, cam_.u.z);
    glUniform3f_(U("uCamF"), cam_.f.x, cam_.f.y, cam_.f.z);
    glUniform1f_(U("uTanHalf"), cam_.tanHalf);
    glUniform1f_(U("uAspect"), cam_.aspect);
    glUniform1f_(U("uLensRadius"), cam_.lensRadius);
    glUniform1f_(U("uFocusDist"), cam_.focusDist);
    glUniform1f_(U("uAdaptThresh"), 0.0f);   // adaptive sampling OFF: a pixel judged "converged" after 32 passes stopped sampling and just re-added its mean, freezing its noise (grainy surfaces, blotchy floor, band edges). Needs a per-pixel sample count before it can come back.
    glUniform1i_(U("uNumLights"), (int)S.lights.size());
    glUniform1i_(U("uNumNodes"), S.tris.empty() ? 0 : (int)S.nodes.size());
    glUniform1i_(U("uMaxBounces"), bounces_);
    glUniform2i_(U("uSize"), w_, h_);
    glUniform1i_(U("uEnv"), kEnvUnit);
    glActiveTexture_(GL_TEXTURE0 + kEnvUnit);
    glBindTexture_(GL_TEXTURE_2D, env_);
    for (int i = 0; i < 6; ++i) glBindBufferBase_(GL_SHADER_STORAGE_BUFFER, (GLuint)(i + 1), buf_[i]);
    glBindImageTexture_(0, accum_, 0, 0, 0, GL_READ_WRITE, GL_RGBA32F);
    glBindImageTexture_(1, variance_, 0, 0, 0, GL_READ_WRITE, GL_R32F);

    // bands of rows keep each dispatch short, so the driver's watchdog never sees one long job
    const int band = std::max(8, std::min(h_, (int)(262144 / std::max(w_, 1)) / 8 * 8));
    // Frame pacing: a pass is only started when it should finish inside the budget (measured from the last ones). Checking
    // the clock only after each pass overshot the frame now and then, so with vsync the frame time jumped 16 <-> 33 ms: stutter.
    auto t0 = std::chrono::steady_clock::now();
    double elapsed = 0;
    do {
        auto tp = std::chrono::steady_clock::now();
        glUniform1i_(U("uPass"), passes_);
        for (int y = 0; y < h_; y += band) {
            glUniform1i_(U("uRowOffset"), y);
            glDispatchCompute_((GLuint)((w_ + 7) / 8), (GLuint)((std::min(band, h_ - y) + 7) / 8), 1);
            glMemoryBarrier_(GL_ALL_BARRIER_BITS);
        }
        ++passes_;
        glFinish_();   // time the real work, not the queueing
        auto tn = std::chrono::steady_clock::now();
        double dt = std::chrono::duration<double, std::milli>(tn - tp).count();
        passMs_ = passMs_ <= 0 ? dt : passMs_ * 0.7 + dt * 0.3;
        elapsed = std::chrono::duration<double, std::milli>(tn - t0).count();
    } while (!Done() && elapsed + passMs_ < budgetMs);
    Resolve();
}

// Realtime: shade the raster G-buffer, tracing a tile of the pixels per frame, reusing the reprojected history for the rest.
void GpuJob::StepRealtime(const GBufferInputs& g, int tile, int phase, int maxBounces) {
    if (!g_ready || !g_rt || !g.nrm) return;
    StateGuard guard;
    const Scene& S = *scene_;
    tile = std::max(1, std::min(tile, 8));
    if (!histC_[0]) {
        glActiveTexture_(GL_TEXTURE0 + kEnvUnit);
        for (int i = 0; i < 2; ++i) { histC_[i] = MakeTex(w_, h_, nullptr, false); histG_[i] = MakeTex(w_, h_, nullptr, false); }
        rtHave_ = false;
    }
    const int in = rtIdx_, out = 1 - rtIdx_;
    glUseProgram_(g_rt);
    auto U = [&](const char* n) { return glGetUniformLocation_(g_rt, n); };
    glUniform3f_(U("uSunDir"), S.sunDir.x, S.sunDir.y, S.sunDir.z);
    glUniform3f_(U("uSunCol"), S.sunCol.x, S.sunCol.y, S.sunCol.z);
    glUniform3f_(U("uGroundAlb"), S.groundAlb.x, S.groundAlb.y, S.groundAlb.z);
    glUniform1i_(U("uGroundOn"), S.ground ? 1 : 0);
    glUniform1f_(U("uSunCos"), S.sunCos);
    glUniform1f_(U("uExposure"), S.exposure);
    glUniform1f_(U("uFogDensity"), 0.0f);
    glUniform3f_(U("uEye"), cam_.eye.x, cam_.eye.y, cam_.eye.z);
    glUniform3f_(U("uCamR"), cam_.r.x, cam_.r.y, cam_.r.z);
    glUniform3f_(U("uCamU"), cam_.u.x, cam_.u.y, cam_.u.z);
    glUniform3f_(U("uCamF"), cam_.f.x, cam_.f.y, cam_.f.z);
    glUniform1f_(U("uTanHalf"), cam_.tanHalf);
    glUniform1f_(U("uAspect"), cam_.aspect);
    glUniform1i_(U("uNumLights"), (int)S.lights.size());
    glUniform1i_(U("uNumNodes"), S.tris.empty() ? 0 : (int)S.nodes.size());
    glUniform1i_(U("uMaxBounces"), maxBounces);
    glUniform2i_(U("uSize"), w_, h_);
    glUniform1i_(U("uPass"), passes_);
    glUniform1f_(U("uNear"), g.nearZ);
    glUniform1f_(U("uFar"), g.farZ);
    glUniform1i_(U("uTile"), tile);
    glUniform1i_(U("uPhase"), phase % (tile * tile));
    glUniform1i_(U("uHaveHist"), rtHave_ ? 1 : 0);
    glUniform1i_(U("uEnv"), kEnvUnit);
    glActiveTexture_(GL_TEXTURE0 + kEnvUnit);
    glBindTexture_(GL_TEXTURE_2D, env_);
    for (int i = 0; i < 6; ++i) glBindBufferBase_(GL_SHADER_STORAGE_BUFFER, (GLuint)(i + 1), buf_[i]);
    // samplers on units 8.. (the viewport's own units stay untouched)
    const unsigned texs[11] = {g.nrm, g.alb, g.mot, g.depth, g.id, histC_[in], histG_[in], g.mat, g.emi, g.mat2, g.mat3};
    const char* names[11] = {"uGNrm", "uGAlb", "uGMot", "uGDepth", "uGId", "uHistC", "uHistG", "uGMat", "uGEmi", "uGMat2", "uGMat3"};
    for (int i = 0; i < 11; ++i) {
        glActiveTexture_(GL_TEXTURE0 + 8 + i);
        glBindTexture_(GL_TEXTURE_2D, texs[i]);
        glUniform1i_(U(names[i]), 8 + i);
    }
    glBindImageTexture_(2, histC_[out], 0, 0, 0, GL_WRITE_ONLY, GL_RGBA32F);
    glBindImageTexture_(3, histG_[out], 0, 0, 0, GL_WRITE_ONLY, GL_RGBA32F);
    glBindImageTexture_(4, display_, 0, 0, 0, GL_WRITE_ONLY, GL_RGBA32F);
    auto t0 = std::chrono::steady_clock::now();
    glDispatchCompute_((GLuint)((w_ + 7) / 8), (GLuint)((h_ + 7) / 8), 1);
    glMemoryBarrier_(GL_ALL_BARRIER_BITS);
    glFinish_();   // the real GPU time, which drives the tile size
    double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
    rtMs_ = rtMs_ <= 0 ? ms : rtMs_ * 0.7 + ms * 0.3;
    rtIdx_ = out; rtHave_ = true; ++passes_;
}

void GpuJob::Resolve() {
    glUseProgram_(g_resolve);
    glUniform1f_(glGetUniformLocation_(g_resolve, "uInvPasses"), passes_ > 0 ? 1.0f / passes_ : 0.0f);
    glUniform2i_(glGetUniformLocation_(g_resolve, "uSize"), w_, h_);
    glBindImageTexture_(0, accum_, 0, 0, 0, GL_READ_ONLY, GL_RGBA32F);
    glBindImageTexture_(1, display_, 0, 0, 0, GL_WRITE_ONLY, GL_RGBA32F);
    glDispatchCompute_((GLuint)((w_ + 7) / 8), (GLuint)((h_ + 7) / 8), 1);
    glMemoryBarrier_(GL_ALL_BARRIER_BITS);
}

void GpuJob::ReadBack(std::vector<float>& rgb, std::vector<float>* cover) const {
    if (!g_ready) return;
    StateGuard guard;
    std::vector<float> rgba((size_t)w_ * h_ * 4);
    glActiveTexture_(GL_TEXTURE0 + kEnvUnit);
    glBindTexture_(GL_TEXTURE_2D, display_);
    glGetTexImage_(GL_TEXTURE_2D, 0, GL_RGBA, GL_FLOAT, rgba.data());
    size_t n = (size_t)w_ * h_;
    rgb.resize(n * 3);
    if (cover) cover->resize(n);
    for (size_t i = 0; i < n; ++i) {
        rgb[i * 3] = rgba[i * 4]; rgb[i * 3 + 1] = rgba[i * 4 + 1]; rgb[i * 3 + 2] = rgba[i * 4 + 2];
        if (cover) (*cover)[i] = rgba[i * 4 + 3];
    }
}

}  // namespace aetheris::gpu
