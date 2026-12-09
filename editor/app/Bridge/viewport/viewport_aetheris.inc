// Aetheris adapter for the viewport (included by hengine_viewport.cpp): snapshots the live scene into an
// aetheris::Scene, runs aetheris::Job for the "Rendered" view and for "Render Image" (F12), draws the result,
// and exports the Aetheris_Viewport_Render* API the editor calls. The engine itself is desktop/intern/aetheris.

#include <chrono>
#include "../../../intern/aetheris/aetheris_gpu.h"

// ── S0 measure (Aetheris Realtime Tracing plan): per-frame cost of each part of the Rendered path, logged once a second ──
// Shared with viewport_volcane.inc. Times are CPU-side; GPU work is asynchronous, so "trace" is the submit cost, not GPU ms.
struct PTStat {
    enum { Env, Scene, Create, Trace, Composite, N };
    double ms[N] = {}, maxMs[N] = {};
    int frames = 0, rasterOnly = 0, rebuilds = 0;
    std::chrono::steady_clock::time_point t0 = std::chrono::steady_clock::now();
    void Add(int k, double v) { ms[k] += v; if (v > maxMs[k]) maxMs[k] = v; }
    void Flush(const char* tag) {
        auto now = std::chrono::steady_clock::now();
        if (now - t0 < std::chrono::seconds(1)) return;
        char b[512];
        double f = frames ? frames : 1;
        snprintf(b, sizeof b, "[RENDERSTAT] %s frames=%d rasterOnly=%d rebuilds=%d | avg ms: env=%.2f scene+bvh=%.2f create=%.2f trace=%.2f composite=%.2f | max: env=%.2f scene+bvh=%.2f create=%.2f trace=%.2f composite=%.2f\n",
                 tag, frames, rasterOnly, rebuilds, ms[Env] / f, ms[Scene] / f, ms[Create] / f, ms[Trace] / f, ms[Composite] / f,
                 maxMs[Env], maxMs[Scene], maxMs[Create], maxMs[Trace], maxMs[Composite]);
        OutputDebugStringA(b);
        fputs(b, stderr); fflush(stderr);   // the editor console shows stderr as "ERR>" lines
        *this = PTStat();
    }
};
struct PTTimer {
    PTStat& s; int k; std::chrono::steady_clock::time_point t = std::chrono::steady_clock::now();
    PTTimer(PTStat& st, int kind) : s(st), k(kind) {}
    ~PTTimer() { s.Add(k, std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t).count()); }
};
static PTStat g_ptStat;

// ── scene snapshot (caller holds g_mutex) ──
struct PTMatOverride { bool set = false; aetheris::Material m; int texSlot = -1; };
static std::map<std::string, PTMatOverride> g_ptMats;

static std::shared_ptr<aetheris::Scene> BuildPTSceneLocked() {
    auto S = std::make_shared<aetheris::Scene>();
    Viewport& vp = g_vp;
    for (auto& e : vp.entities) {
        if (e.hidden || e.renderHidden || e.emissive || e.isCamera || e.lightType || e.id == "LightNode" || e.faces.empty()) continue;
        if (e.gpuData.size() != e.faces.size() * 8) continue;
        aetheris::Material m;
        auto it = g_ptMats.find(e.id);
        if (it != g_ptMats.end() && it->second.set && e.matState == Entity::MatOk) {
            m = it->second.m;
            int slot = it->second.texSlot;
            if (slot >= 0 && slot < 4 && !e.tex[slot].cpu.empty()) {
                m.texW = e.tex[slot].cw; m.texH = e.tex[slot].ch;
                m.tex = std::make_shared<std::vector<unsigned char>>(e.tex[slot].cpu);
            }
        } else {
            m.base = v3(aetheris::srgb2lin(e.color[0]), aetheris::srgb2lin(e.color[1]), aetheris::srgb2lin(e.color[2]));
            m.rough = 0.55f; m.metal = 0;
            m.detail = true;
        }
        int mi = (int)S->mats.size();
        S->mats.push_back(m);
        M4 M = e.Model(), Mi = InverseModel(e);
        auto nx = [&](float x, float y, float z) {   // normal matrix = inverse transpose
            return norm(v3(Mi.m[0] * x + Mi.m[1] * y + Mi.m[2] * z, Mi.m[4] * x + Mi.m[5] * y + Mi.m[6] * z, Mi.m[8] * x + Mi.m[9] * y + Mi.m[10] * z));
        };
        size_t tc = e.faces.size() / 3;
        for (size_t t = 0; t < tc; ++t) {
            const float* g = &e.gpuData[t * 24];
            V3 a = XformPoint(M, v3(g[0], g[1], g[2])), b = XformPoint(M, v3(g[8], g[9], g[10])), c = XformPoint(M, v3(g[16], g[17], g[18]));
            aetheris::Tri tr;
            tr.p0 = a; tr.e1 = b - a; tr.e2 = c - a;
            if (len(cross(tr.e1, tr.e2)) < 1e-12f) continue;
            tr.n0 = nx(g[3], g[4], g[5]); tr.n1 = nx(g[11], g[12], g[13]); tr.n2 = nx(g[19], g[20], g[21]);
            tr.uv[0] = g[6]; tr.uv[1] = g[7]; tr.uv[2] = g[14]; tr.uv[3] = g[15]; tr.uv[4] = g[22]; tr.uv[5] = g[23];
            tr.mat = mi;
            S->tris.push_back(tr);
        }
    }
    aetheris::BuildBVH(*S);
    return S;
}

static uint64_t Fnv(uint64_t h, const void* p, size_t n) {   // FNV-1a, for the scene / sky change signatures
    auto b = (const unsigned char*)p;
    for (size_t i = 0; i < n; ++i) { h ^= b[i]; h *= 1099511628211ull; }
    return h;
}

// fog (set by the *_SetFog export further down); defined before the lighting fill that reads it
static float g_ptFogDensity = 0.0f;
static float g_ptFogColor[3] = {1.0f, 1.0f, 1.0f};

// Lighting / environment for a snapshot, from the same sky model as the raster view.
static void SetPTLightingLocked(aetheris::Scene& S) {
    Entity* light = g_vp.Find("LightNode");
    V3 sun = light ? norm(light->pos) : norm(v3(0.4f, 0.8f, -0.5f));
    const SkyFrame& F = UpdateSkyFrame(sun, g_vp.lightIntensity, (std::max(g_vp.Eye().y, 0.0f) + 2.0f) / 1000.0f);
    S.sunDir = F.night ? F.sun : sun;   // at night the moon is the light
    S.sunCol = F.sunCol;
    g_lightsForRender = true; GatherLightsLocked(LightLum(F.sunCol)); g_lightsForRender = false;
    for (const auto& gl : g_lights)
        S.lights.push_back({gl.pos, gl.dir, gl.colReal, (int)gl.type, gl.cosO, gl.cosI, gl.radius});
    S.exposure = F.exposure;
    S.groundAlb = v3(aetheris::srgb2lin(0.58f), aetheris::srgb2lin(0.55f), aetheris::srgb2lin(0.50f));
    S.ground = false;   // the Shaded look has no ground plane: the sky's own ground gradient shows below the horizon
    // the raw sky (8192 atmosphere raymarches) only depends on the sun and the altitude: reused while an object just moves
    static std::vector<V3> s_envCache;
    static uint64_t s_envKey = 0;
    uint64_t envKey = 1469598103934665603ull;
    {
        float k[10] = {F.sun.x, F.sun.y, F.sun.z, F.night ? 1.0f : 0.0f, F.dark ? 1.0f : 0.0f, std::round(F.altKm * 20.0f), F.E, F.lightI, (float)S.envW, (float)S.envH};
        envKey = Fnv(envKey, k, sizeof k);
    }
    const bool envCached = envKey == s_envKey && s_envCache.size() == (size_t)S.envW * S.envH;
    if (envCached) S.env = s_envCache;
    else S.env.assign((size_t)S.envW * S.envH, V3{});
    using namespace hzsky;
    D3 s = d3(F.sun.x, F.sun.y, F.sun.z), ro = d3(0, Re + F.altKm, 0);   // F.sun: below the horizon at night
    for (int y = 0; y < S.envH && !envCached; ++y)
        for (int x = 0; x < S.envW; ++x) {
            double v = (y + 0.5) / S.envH, u = (x + 0.5) / S.envW;
            double th = v * PI, ph = (u - 0.5) * 2 * PI;
            double dy = std::cos(th), r = std::sin(th);
            D3 d = d3(r * std::cos(ph), std::max(dy, 0.002), r * std::sin(ph));
            double l = std::sqrt(dotd(d, d));
            d = mul(d, 1 / l);
            S.env[(size_t)y * S.envW + x] = F.night ? (F.dark ? v3(0, 0, 0) : NightSky(v3((float)d.x, (float)d.y, (float)d.z))) : ToV3d(Atmos(ro, d, s)) * (F.E * F.lightI);
        }
    if (!envCached) { s_envCache = S.env; s_envKey = envKey; }
    // clouds (the raster sky raymarches them; the path tracer's sky has none): grey the upper sky toward its
    // mean brightness by the coverage, so the light matches the overcast look of the Shaded view
    float cov = g_sky.noiseReady ? std::clamp(g_vp.cloudCoverage, 0.0f, 1.0f) : 0.0f;
    if (cov > 0) {
        for (int y = 0; y < S.envH / 2; ++y)
            for (int x = 0; x < S.envW; ++x) {
                V3& e = S.env[(size_t)y * S.envW + x];
                float l = aetheris::lum(e) * 1.1f;
                float k = cov * 0.75f * std::min(1.0f, (S.envH / 2 - y) / 6.0f);   // fade out toward the horizon
                e = e + (v3(l, l, l) - e) * k;
            }
    }
    // monitor icon off on SKY_ATMOSPHERE: no atmosphere / clouds in the render (a dim flat ambient instead)
    if (Entity* skyE = g_vp.Find("SkyNode"); skyE && skyE->renderHidden) { S.env.assign(S.env.size(), v3(0.04f, 0.04f, 0.045f)); S.exposure = 1.0f; }
    // HDRI world: replaces the physical sky, and its sun is in the image, so the analytic sun goes dark
    if (FillEnvFromHdri(S.env, S.envW, S.envH)) { S.sunCol = {}; S.exposure = 1.0f; }
    
    if (light && light->renderHidden) S.sunCol = {};   // monitor icon off on DIRECTIONAL LIGHT: no direct sun
    S.fogDensity = g_ptFogDensity;
    S.fogColor = v3(g_ptFogColor[0], g_ptFogColor[1], g_ptFogColor[2]);
}

static std::chrono::steady_clock::time_point g_ptMoveT{};   // last camera-only restart (the view is moving)
// While the view moves, a one-third resolution, 2-bounce job is traced instead (one pass a frame, scaled up on screen): a full
// 6-bounce pass per frame is far too slow on integrated GPUs and on the CPU, and blocked every frame - the Rendered stutter.
// The full job takes over as soon as the view is still.
static std::unique_ptr<aetheris::gpu::GpuJob> g_gpuPreview;
static bool g_ptViewLow = false;   // the CPU job running is the low resolution moving one
static int PTLowDim(int d) { return std::max(8, d / 3); }
static aetheris::Camera PTCamera(float aspect) {
    aetheris::Camera c;
    g_vp.CameraBasis(c.r, c.u, c.f);
    c.eye = g_vp.Eye();
    c.tanHalf = std::tan(g_vp.fov * kDeg * 0.5f);
    c.aspect = aspect;
    if (g_vp.camView && g_vp.cam.dof) {   // looking through the camera: its depth of field too
        c.lensRadius = (g_vp.cam.focal / 1000.0f) / (2.0f * std::max(g_vp.cam.fstop, 0.1f));
        c.focusDist = std::max(g_vp.cam.focusDist, 0.01f);
    }
    return c;
}
static aetheris::Camera PTRenderCamera(float aspect);   // viewport_camera.inc: through the scene camera

// ── device: CPU (aetheris::Job, worker threads) or GPU (aetheris::gpu::GpuJob, OpenGL compute on this thread) ──
static bool g_aeGpuWanted = false;   // Preferences > Aetheris Render Devices (SetRenderDevice)
static bool g_aeGpuTried = false;
static std::string g_aeGpuInfo = "CPU";

#ifdef _WIN32
static void* AeGetProc(const char* name) {
    void* p = (void*)wglGetProcAddress(name);
    intptr_t v = (intptr_t)p;
    if (v == 0 || v == 1 || v == 2 || v == 3 || v == -1) p = (void*)GetProcAddress(GetModuleHandleA("opengl32.dll"), name);   // GL 1.1 entry points
    return p;
}
#else
static void* AeGetProc(const char* name) { return (void*)wglGetProcAddress(name); }
#endif

// On the GL thread: is the GPU device selected and working? Initialises it the first time.
static bool AeGpuLocked() {
    if (!g_aeGpuWanted) return false;
    if (!g_aeGpuTried) {
        g_aeGpuTried = true;
        std::string err;
        if (aetheris::gpu::Init(&AeGetProc, &err)) g_aeGpuInfo = "GPU: " + aetheris::gpu::Renderer();
        else g_aeGpuInfo = "CPU (GPU unavailable: " + err + ")";
        fprintf(stderr, "[AETHERIS] device: %s\n", g_aeGpuInfo.c_str());
    }
    return aetheris::gpu::Ready();
}

// ── viewport "Rendered" mode ──
static std::unique_ptr<aetheris::Job> g_ptView;
static std::unique_ptr<aetheris::gpu::GpuJob> g_gpuView;
static uint64_t g_ptSceneSig = 0, g_ptCamSig = 0;
static std::shared_ptr<aetheris::Scene> g_ptScene;
static GLuint g_ptTex = 0;
static int g_ptTexPass = -1;
static float g_ptScale = 0.75f;   // viewport render resolution scale
static std::chrono::steady_clock::time_point g_ptStartTime;   // when the current viewport job started

extern "C" __declspec(dllexport) void Aetheris_Viewport_SetFog(float density, float* color) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_ptFogDensity = density;
    if (color) { g_ptFogColor[0] = color[0]; g_ptFogColor[1] = color[1]; g_ptFogColor[2] = color[2]; }
}

static bool DrawPTRealtimeLocked(uint64_t ss, uint64_t cs, int w, int h, GLuint& tex);   // viewport_gbuffer.inc

// Draws the traced image (rows top-down: the composite flips via its v) over the raster view; alpha = coverage, so the raster
// sky and clouds stay where the tracer only saw sky.
static void PTCompositeLocked(GLuint tex, int shownPasses, int tw, int th) {
    PTTimer tmComposite(g_ptStat, PTStat::Composite);
    glDisable(GL_DEPTH_TEST);
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    GLuint cp = g_ptProg;
    p_glUseProgram(cp);
    LitParams lp{true, &g_skyFrame, Identity(), 0};
    SetLitUniforms(cp, lp);
    p_glUniform1f(p_glGetUniformLocation(cp, "uExposure"), g_ptScene ? g_ptScene->exposure : 1.0f);
    p_glUniform1i(p_glGetUniformLocation(cp, "uTex"), 0);
    {
        int passes = shownPasses > 0 ? shownPasses : 1;
        float dn = shownPasses == -2 ? 0.0f : std::clamp(1.0f - (passes - 1) / 48.0f, 0.0f, 1.0f);   // none on the blocky preview
        p_glUniform1f(p_glGetUniformLocation(cp, "uDenoise"), dn);
        p_glUniform3fv(p_glGetUniformLocation(cp, "uTexel"), 1, std::array<float, 3>{1.0f / std::max(1, tw), 1.0f / std::max(1, th), 0}.data());
    }
    p_glActiveTexture(0x84C0);
    glBindTexture(GL_TEXTURE_2D, tex);
    p_glBindVertexArray(g_gl.bgVao);
    glDrawArrays(GL_TRIANGLES, 0, 3);
    glBindTexture(GL_TEXTURE_2D, 0);
    glEnable(GL_DEPTH_TEST);
    glEnable(GL_BLEND);
    p_glUseProgram(g_gl.prog);
}

static void DrawPTLocked() {
    Viewport& vp = g_vp;
    ++g_ptStat.frames;
    struct Flusher { ~Flusher() { g_ptStat.Flush("Aetheris"); } } flusher_;
    // scene signature: meshes, transforms, colours, materials, light
    uint64_t ss = 1469598103934665603ull;
    for (auto& e : vp.entities) {
        if (e.isCamera) continue;   // not traced; navigating through a camera moves it every frame
        ss = Fnv(ss, e.id.data(), e.id.size());
        ss = Fnv(ss, &e.pos, sizeof(V3) * 3);
        ss = Fnv(ss, e.color, sizeof e.color);
        size_t n = e.gpuData.size();
        ss = Fnv(ss, &n, sizeof n);
        ss = Fnv(ss, &e.rev, sizeof e.rev);
        ss = Fnv(ss, &e.matState, sizeof e.matState);
        for (int k = 0; k < 4; ++k) ss = Fnv(ss, &e.tex[k].rev, sizeof e.tex[k].rev);   // an image / video frame arrived
        ss = Fnv(ss, &e.renderHidden, sizeof e.renderHidden);
        if (e.lightType) { ss = Fnv(ss, &e.lightType, sizeof(int)); ss = Fnv(ss, e.lcol, sizeof e.lcol); ss = Fnv(ss, &e.lpower, sizeof(float) * 4); }
    }
    ss = Fnv(ss, &vp.lightIntensity, sizeof(float));
    ss = Fnv(ss, &g_moon.rev, sizeof(int));   // the Moon object's settings
    { float cov = g_sky.noiseReady ? vp.cloudCoverage : -1.0f; ss = Fnv(ss, &cov, sizeof cov); }   // the sky light greys with clouds
    ss = Fnv(ss, &g_hdri.rev, sizeof g_hdri.rev);   // HDRI world changed
    ss = Fnv(ss, &g_ptFogDensity, sizeof(float));
    ss = Fnv(ss, g_ptFogColor, sizeof(float) * 3);
    uint64_t pm = 0;
    for (auto& [k, v] : g_ptMats) { pm = Fnv(pm ? pm : 7, k.data(), k.size()); pm = Fnv(pm, &v.m.base, sizeof v.m.base); pm = Fnv(pm, &v.m.metal, 8); pm = Fnv(pm, &v.m.emit, sizeof v.m.emit); pm = Fnv(pm, &v.m.sheen, sizeof(float) * 9); pm = Fnv(pm, &v.m.alphaTex, 1); pm = Fnv(pm, &v.texSlot, sizeof v.texSlot); }
    ss ^= pm;
    bool gpu = AeGpuLocked();
    int w = std::max(8, (int)(vp.width * g_ptScale)), h = std::max(8, (int)(vp.height * g_ptScale));
    V3 eye = vp.Eye();
    uint64_t cs = 1469598103934665603ull;
    cs = Fnv(cs, &eye, sizeof eye); cs = Fnv(cs, &vp.target, sizeof(V3));
    cs = Fnv(cs, &vp.fov, sizeof(float)); cs = Fnv(cs, &w, sizeof w); cs = Fnv(cs, &h, sizeof h);
    cs = Fnv(cs, &vp.camView, sizeof(bool)); cs = Fnv(cs, &vp.cam, sizeof vp.cam);
    cs = Fnv(cs, &gpu, sizeof gpu);   // switching device restarts the render

    // realtime tracing (viewport_gbuffer.inc): G-buffer + per-frame tracing + temporal reuse instead of the progressive job below
    if (gpu) {
        GLuint rtTex = 0;
        if (DrawPTRealtimeLocked(ss, cs, w, h, rtTex)) { PTCompositeLocked(rtTex, 8, w, h); return; }
    }

    auto now = std::chrono::steady_clock::now();
    // Realtime like a game engine: while the view or any object moves, the raster view underneath (lit, full resolution, no noise)
    // is what you see; the path tracer is stopped and only starts again - and refines over it - once everything has been still
    {
        static uint64_t s_seen = 0;
        uint64_t seen = ss * 1099511628211ull ^ cs;
        if (seen != s_seen) { s_seen = seen; g_ptMoveT = now; }
        if (now - g_ptMoveT < std::chrono::milliseconds(280)) {
            g_ptView.reset(); g_gpuView.reset(); g_gpuPreview.reset();
            g_ptTexPass = -1;
            ++g_ptStat.rasterOnly;
            return;
        }
    }
    bool running = gpu ? (g_gpuView || g_gpuPreview) : (bool)g_ptView;
    bool sceneChanged = ss != g_ptSceneSig, camChanged = cs != g_ptCamSig;
    // an object moving (a script, the physics) counts as a moving view: the cheap low resolution job shows it at once and the full
    // resolution job only starts when everything is still (rebuilding and re-uploading the scene every frame is what lagged)
    if (sceneChanged && running) {
        if (!gpu && g_ptViewLow && g_ptView->displayPass == 0 && now - g_ptStartTime < std::chrono::milliseconds(60)) sceneChanged = false;   // let it show a frame first
        else g_ptMoveT = now;
    }
    if (running && !sceneChanged && camChanged && gpu && g_gpuView && g_gpuView->Width() == w && g_gpuView->Height() == h) {
        // only the viewpoint moved: keep the uploaded scene, just start accumulating again (no per-frame re-upload)
        g_gpuView->Restart(PTCamera((float)w / h));
        if (g_gpuPreview) g_gpuPreview->Restart(PTCamera((float)w / h));
        g_ptMoveT = now;
        g_ptCamSig = cs;
        camChanged = false;
    }
    bool movingNow = now - g_ptMoveT < std::chrono::milliseconds(250);
    // CPU: a camera move restarts the job at low resolution (fast); once still, the full resolution job starts
    if (running && !sceneChanged && !gpu) {
        if (camChanged) {
            // keep the low job until it has shown something (otherwise every frame restarts it and nothing reaches the screen)
            if (g_ptViewLow && g_ptView->displayPass == 0 && now - g_ptStartTime < std::chrono::milliseconds(60)) camChanged = false;
            g_ptMoveT = now;
            movingNow = true;
        } else if (g_ptViewLow && !movingNow) camChanged = true;   // still again: refine at full resolution
    }
    if (!running || sceneChanged || camChanged) {
        g_ptStartTime = now;
        g_ptView.reset();    // stops and joins the previous CPU job
        g_gpuView.reset();   // frees the previous GPU job (this is the GL thread)
        g_gpuPreview.reset();
        if (ss != g_ptSceneSig || !g_ptScene) {
            ++g_ptStat.rebuilds;
            { PTTimer tm(g_ptStat, PTStat::Scene); g_ptScene = BuildPTSceneLocked(); }
            { PTTimer tm(g_ptStat, PTStat::Env); SetPTLightingLocked(*g_ptScene); }
        }
        g_ptSceneSig = ss; g_ptCamSig = cs;
        PTTimer tmCreate(g_ptStat, PTStat::Create);
        if (gpu) {
            // moving: only the cheap preview is created (the full job is created below once the view is still)
            if (!(movingNow && running)) g_gpuView = std::make_unique<aetheris::gpu::GpuJob>(g_ptScene, PTCamera((float)w / h), w, h, 6, 4096);
            g_gpuPreview = std::make_unique<aetheris::gpu::GpuJob>(g_ptScene, PTCamera((float)w / h), PTLowDim(w), PTLowDim(h), 2, 4096);
        } else {
            bool low = movingNow && running;
            auto job = std::make_unique<aetheris::Job>();
            job->scene = g_ptScene;
            job->cam = PTCamera((float)w / h);
            job->w = low ? PTLowDim(w) : w; job->h = low ? PTLowDim(h) : h;
            job->maxBounces = low ? 2 : 6; job->targetPasses = low ? 4 : 1024;
            job->preview = !low;
            job->Start();
            g_ptView = std::move(job);
            g_ptViewLow = low;
        }
        g_ptTexPass = -1;   // the old texture stays on screen until the new job publishes
    }

    if (gpu && !movingNow && !g_gpuView && g_ptScene)   // everything is still again: the full resolution job takes over
        g_gpuView = std::make_unique<aetheris::gpu::GpuJob>(g_ptScene, PTCamera((float)w / h), w, h, 6, 4096);

    GLuint tex = 0;
    int shownPasses = 1, tw = 1, th = 1;
    if (gpu) {
        // still: ~10 ms of full resolution passes per frame; moving: one cheap low resolution pass (scaled up on screen)
        aetheris::gpu::GpuJob* J = movingNow && g_gpuPreview ? g_gpuPreview.get() : g_gpuView.get();
        { PTTimer tm(g_ptStat, PTStat::Trace); J->Step(J == g_gpuPreview.get() ? 0.0 : 10.0); }
        tex = J->DisplayTexture();
        shownPasses = std::max(1, J->Passes());
        tw = J->Width(); th = J->Height();
    } else {
        // upload the latest CPU pass
        auto& J = *g_ptView;
        int jp = J.displayPass;
        if (jp != 0 && jp != g_ptTexPass) {
            std::lock_guard<std::mutex> lock(J.outMutex);
            if (!J.display.empty()) {
                if (!g_ptTex) glGenTextures(1, &g_ptTex);
                glBindTexture(GL_TEXTURE_2D, g_ptTex);
                size_t n = (size_t)J.w * J.h;
                std::vector<float> rgba(n * 4);
                bool hasCover = J.cover.size() == n;
                for (size_t i = 0; i < n; ++i) {
                    rgba[i * 4] = J.display[i * 3]; rgba[i * 4 + 1] = J.display[i * 3 + 1]; rgba[i * 4 + 2] = J.display[i * 3 + 2];
                    rgba[i * 4 + 3] = hasCover ? J.cover[i] : 1.0f;
                }
                glTexImage2D(GL_TEXTURE_2D, 0, 0x8814 /*GL_RGBA32F*/, J.w, J.h, 0, GL_RGBA, GL_FLOAT, rgba.data());
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
                g_ptTexPass = jp;
            }
        }
        if (!g_ptTex) return;   // nothing traced yet at all: the raster view stays visible
        tex = g_ptTex;
        shownPasses = g_ptTexPass;
        tw = J.w; th = J.h;
    }

    PTCompositeLocked(tex, shownPasses, tw, th);
}

static void StopPTViewLocked() { g_ptView.reset(); g_gpuView.reset(); g_gpuPreview.reset(); }

// ── offline render ("Render Image", F12) ──
// CPU: g_ptRender runs on worker threads. GPU: RenderStart only queues the request; the GL thread creates the job,
// steps it every frame (AeGpuRenderTickLocked) and copies the image back for RenderResult.
static std::unique_ptr<aetheris::Job> g_ptRender;
static std::unique_ptr<aetheris::gpu::GpuJob> g_gpuRender;
static bool g_gpuRenderActive = false, g_gpuRenderPending = false, g_gpuRenderCancel = false;
static std::shared_ptr<aetheris::Scene> g_gpuRenderScene;
static aetheris::Camera g_gpuRenderCam;
static int g_gpuRenderW = 0, g_gpuRenderH = 0, g_gpuRenderSamples = 0, g_gpuRenderBounces = 6;
static std::atomic<int> g_gpuRenderPasses{-1};
static std::vector<float> g_gpuRenderOut;   // linear rgb, rows top-down (guarded by g_mutex)
static std::chrono::steady_clock::time_point g_gpuRenderLastCopy;
static void SnapshotGPForRenderLocked();                      // viewport_gpencil.inc
static void CompositeGPRender(unsigned char* rgba, int w, int h);

// The camera + scene of the current F12 render, whichever device runs it (Grease Pencil composites over it).
static bool RenderCamSceneLocked(const aetheris::Camera*& cam, const aetheris::Scene*& scene) {
    if (g_gpuRenderActive) { if (!g_gpuRenderScene) return false; cam = &g_gpuRenderCam; scene = g_gpuRenderScene.get(); return true; }
    if (!g_ptRender || !g_ptRender->scene) return false;
    cam = &g_ptRender->cam; scene = g_ptRender->scene.get();
    return true;
}

// Called at the start of every frame on the GL thread.
static void AeGpuRenderTickLocked() {
    AeGpuLocked();   // start the GPU as soon as it's selected, so the editor can show which device renders
    if (!g_gpuRenderActive) return;
    if (g_gpuRenderCancel) { g_gpuRender.reset(); g_gpuRenderPending = false; g_gpuRenderCancel = false; return; }
    if (g_gpuRenderPending) {
        g_gpuRenderPending = false;
        if (AeGpuLocked()) {
            g_gpuRender = std::make_unique<aetheris::gpu::GpuJob>(g_gpuRenderScene, g_gpuRenderCam, g_gpuRenderW, g_gpuRenderH, g_gpuRenderBounces, g_gpuRenderSamples);
            g_gpuRenderPasses = 0;
            g_gpuRenderLastCopy = std::chrono::steady_clock::now();
        } else {
            // the GPU couldn't start: render this one on the CPU instead
            g_gpuRenderActive = false;
            auto job = std::make_unique<aetheris::Job>();
            job->scene = g_gpuRenderScene; job->cam = g_gpuRenderCam;
            job->w = g_gpuRenderW; job->h = g_gpuRenderH; job->maxBounces = g_gpuRenderBounces; job->targetPasses = g_gpuRenderSamples;
            job->Start();
            g_ptRender = std::move(job);
            return;
        }
    }
    if (!g_gpuRender) return;
    g_gpuRender->Step(25.0);
    bool done = g_gpuRender->Done();
    auto now = std::chrono::steady_clock::now();
    if (done || now - g_gpuRenderLastCopy > std::chrono::milliseconds(700)) {   // the editor polls the result while it renders
        g_gpuRender->ReadBack(g_gpuRenderOut, nullptr);
        g_gpuRenderLastCopy = now;
        g_gpuRenderPasses = g_gpuRender->Passes();
    }
    if (done) g_gpuRender.reset();   // image kept in g_gpuRenderOut; GL memory freed
}

static void DrawHybridLocked(int w, int h) {
    Viewport& vp = g_vp;
    if (w <= 0 || h <= 0) return;
    
    bool gpu = AeGpuLocked();
    if (!gpu) return; 

    uint64_t ss = 1469598103934665603ull;
    for (auto& e : vp.entities) {
        if (e.isCamera) continue;
        ss = Fnv(ss, e.id.data(), e.id.size());
        ss = Fnv(ss, &e.pos, sizeof(V3) * 3);
        ss = Fnv(ss, e.color, sizeof e.color);
        size_t n = e.gpuData.size();
        ss = Fnv(ss, &n, sizeof n);
        ss = Fnv(ss, &e.rev, sizeof e.rev);
        ss = Fnv(ss, &e.matState, sizeof e.matState);
        for (int k = 0; k < 4; ++k) ss = Fnv(ss, &e.tex[k].rev, sizeof e.tex[k].rev);
        ss = Fnv(ss, &e.renderHidden, sizeof e.renderHidden);
        if (e.lightType) { ss = Fnv(ss, &e.lightType, sizeof(int)); ss = Fnv(ss, e.lcol, sizeof e.lcol); ss = Fnv(ss, &e.lpower, sizeof(float) * 4); }
    }
    ss = Fnv(ss, &vp.lightIntensity, sizeof(float));
    ss = Fnv(ss, &g_moon.rev, sizeof(int));
    { float cov = g_sky.noiseReady ? vp.cloudCoverage : -1.0f; ss = Fnv(ss, &cov, sizeof cov); }
    ss = Fnv(ss, &g_hdri.rev, sizeof g_hdri.rev);
    ss = Fnv(ss, &g_ptFogDensity, sizeof(float));
    ss = Fnv(ss, g_ptFogColor, sizeof(float) * 3);
    uint64_t pm = 0;
    for (auto& [k, v] : g_ptMats) { pm = Fnv(pm ? pm : 7, k.data(), k.size()); pm = Fnv(pm, &v.m.base, sizeof v.m.base); pm = Fnv(pm, &v.m.metal, 8); pm = Fnv(pm, &v.m.emit, sizeof v.m.emit); pm = Fnv(pm, &v.m.sheen, sizeof(float) * 9); pm = Fnv(pm, &v.m.alphaTex, 1); pm = Fnv(pm, &v.texSlot, sizeof v.texSlot); }
    ss ^= pm;

    V3 eye = vp.Eye();
    uint64_t cs = 1469598103934665603ull;
    cs = Fnv(cs, &eye, sizeof eye); cs = Fnv(cs, &vp.target, sizeof(V3));
    cs = Fnv(cs, &vp.fov, sizeof(float)); cs = Fnv(cs, &w, sizeof w); cs = Fnv(cs, &h, sizeof h);
    cs = Fnv(cs, &vp.camView, sizeof(bool)); cs = Fnv(cs, &vp.cam, sizeof vp.cam);

    bool sceneChanged = (ss != g_ptSceneSig || !g_ptScene);
    bool camChanged = (cs != g_ptCamSig);

    if (sceneChanged) {
        g_ptScene = BuildPTSceneLocked();
        SetPTLightingLocked(*g_ptScene);
        g_ptSceneSig = ss;
    }
    
    if (!g_gpuView || g_gpuView->Width() != w || g_gpuView->Height() != h) {
        g_gpuView = std::make_unique<aetheris::gpu::GpuJob>(g_ptScene, PTCamera((float)w / h), w, h, 6, 4096);
        g_ptCamSig = cs;
    } else if (sceneChanged || camChanged) {
        g_gpuView->Restart(PTCamera((float)w / h));
        g_ptCamSig = cs;
    }
    
    aetheris::gpu::GBufferInputs g;
    g.nrm = g_gl.msNrm;
    g.alb = g_gl.msAlb;
    g.mot = 0;
    g.depth = g_gl.msLinearDepth;
    g.id = 0; 
    g.mat = g_gl.msMat;
    g.emi = 0;
    g.mat2 = 0;
    g.mat3 = 0;
    g.nearZ = vp.cam.clipStart;
    g.farZ = vp.cam.clipEnd;
    
    PTTimer tm(g_ptStat, PTStat::Trace);
    g_gpuView->StepRealtime(g, 1, 0, vp.hybrid.tier == 1 ? 1 : 2);
    GLuint tex = g_gpuView->DisplayTexture();
    PTCompositeLocked(tex, -2, w, h);
}

extern "C" {

// 1 = render with the GPU (OpenGL compute) when it works, 0 = CPU.
__declspec(dllexport) void Aetheris_Viewport_SetRenderDevice(int gpu) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_aeGpuWanted = gpu != 0;
    if (!g_aeGpuWanted) g_aeGpuInfo = "CPU";
    else if (aetheris::gpu::Ready()) g_aeGpuInfo = "GPU: " + aetheris::gpu::Renderer();
}

// The device actually rendering ("CPU", "GPU: <renderer>", or why the GPU fell back). Returns its length.
__declspec(dllexport) int Aetheris_Viewport_GetRenderDevice(char* out, int cap) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (out && cap > 0) {
        size_t n = std::min(g_aeGpuInfo.size(), (size_t)cap - 1);
        memcpy(out, g_aeGpuInfo.data(), n);
        out[n] = 0;
    }
    return (int)g_aeGpuInfo.size();
}

extern "C" {
__declspec(dllexport) int Volcane_Viewport_RenderStart(int w, int h, int samples, int bounces, float rx, float ry, float rw, float rh);
__declspec(dllexport) int Volcane_Viewport_RenderProgress();
__declspec(dllexport) void Volcane_Viewport_RenderCancel();
__declspec(dllexport) int Volcane_Viewport_RenderResult(unsigned char* rgba, int w, int h);
}

__declspec(dllexport) int Aetheris_Viewport_RenderStart(int w, int h, int samples, int bounces, float rx, float ry, float rw, float rh) {
    if (g_currentRenderEngine == 1) return Volcane_Viewport_RenderStart(w, h, samples, bounces, rx, ry, rw, rh);
    std::lock_guard<std::mutex> lock(g_mutex);
    if (w < 16 || h < 16 || w > 8192 || h > 8192 || samples < 1) return 0;
    g_ptRender.reset();
    g_gpuRenderOut.clear();
    auto S = BuildPTSceneLocked();
    SetPTLightingLocked(*S);
    aetheris::Camera cam = PTRenderCamera((float)w / h);
    if (rw < 1.0f || rh < 1.0f) {
        float cx = rx + rw * 0.5f;
        float cy = ry + rh * 0.5f;
        cam.f = cam.f + cam.r * (2.0f * cx - 1.0f) * cam.tanHalf * cam.aspect + cam.u * (1.0f - 2.0f * cy) * cam.tanHalf;
        cam.r = cam.r * rw;
        cam.u = cam.u * rh;
        w = std::max(1, (int)(w * rw));
        h = std::max(1, (int)(h * rh));
    }
    if (g_aeGpuWanted) {
        g_gpuRenderActive = true; g_gpuRenderPending = true; g_gpuRenderCancel = false;
        g_gpuRenderScene = S; g_gpuRenderCam = cam;
        g_gpuRenderW = w; g_gpuRenderH = h; g_gpuRenderSamples = samples; g_gpuRenderBounces = std::clamp(bounces, 1, 32);
        g_gpuRenderPasses = 0;
    } else {
        g_gpuRenderActive = false;
        auto job = std::make_unique<aetheris::Job>();
        job->scene = S;
        job->cam = cam;
        job->w = w; job->h = h; job->maxBounces = std::clamp(bounces, 1, 32); job->targetPasses = samples;
        job->Start();
        g_ptRender = std::move(job);
    }
    SnapshotGPForRenderLocked();
    RequestVfxRenderLocked(v3(cam.eye.x, cam.eye.y, cam.eye.z), v3(cam.r.x, cam.r.y, cam.r.z), v3(cam.u.x, cam.u.y, cam.u.z),
                           v3(cam.f.x, cam.f.y, cam.f.z), cam.tanHalf, cam.aspect, w, h);
    return 1;
}

// samples finished so far (-1 = no render)
__declspec(dllexport) int Aetheris_Viewport_RenderProgress() {
    if (g_currentRenderEngine == 1) return Volcane_Viewport_RenderProgress();
    if (g_gpuRenderActive) return g_gpuRenderPasses.load();
    return g_ptRender ? g_ptRender->passes.load() : -1;
}

__declspec(dllexport) void Aetheris_Viewport_RenderCancel() {
    if (g_currentRenderEngine == 1) { Volcane_Viewport_RenderCancel(); return; }
    if (g_gpuRenderActive) { g_gpuRenderCancel = true; return; }
    if (g_ptRender) g_ptRender->stop = true;
}

// Tonemapped RGBA8, rows top-down (image file order). Returns 1 when an image is available.
__declspec(dllexport) int Aetheris_Viewport_RenderResult(unsigned char* rgba, int w, int h) {
    if (g_currentRenderEngine == 1) return Volcane_Viewport_RenderResult(rgba, w, h);
    if (!rgba) return 0;
    if (g_gpuRenderActive) {
        std::lock_guard<std::mutex> lock(g_mutex);
        if (w != g_gpuRenderW || h != g_gpuRenderH || g_gpuRenderOut.size() != (size_t)w * h * 3 || !g_gpuRenderScene) return 0;
        aetheris::ToneMapRGBA8(g_gpuRenderOut, w, h, g_gpuRenderScene->exposure, rgba);
    } else {
        if (!g_ptRender || w != g_ptRender->w || h != g_ptRender->h) return 0;
        auto& J = *g_ptRender;
        std::lock_guard<std::mutex> lock(J.outMutex);
        if (J.display.empty()) return 0;
        aetheris::ToneMapRGBA8(J.display, w, h, J.scene->exposure, rgba);
    }
    CompositeGPRender(rgba, w, h);
    CompositeVfxRender(rgba, w, h);
    return 1;
}
// Linear (scene-referred) F12 result for EXR: RGB floats scaled by exposure, before tonemapping.
__declspec(dllexport) int Volcane_Viewport_RenderResultLinear(float* rgb, int w, int h);
__declspec(dllexport) int Aetheris_Viewport_RenderResultLinear(float* rgb, int w, int h) {
    if (g_currentRenderEngine == 1) return Volcane_Viewport_RenderResultLinear(rgb, w, h);
    if (!rgb) return 0;
    const std::vector<float>* src = nullptr; float ex = 1.0f;
    std::unique_lock<std::mutex> jobLock;
    std::lock_guard<std::mutex> lock(g_mutex);
    if (g_gpuRenderActive) {
        if (w != g_gpuRenderW || h != g_gpuRenderH || !g_gpuRenderScene) return 0;
        src = &g_gpuRenderOut; ex = g_gpuRenderScene->exposure;
    } else {
        if (!g_ptRender || w != g_ptRender->w || h != g_ptRender->h) return 0;
        jobLock = std::unique_lock<std::mutex>(g_ptRender->outMutex);
        src = &g_ptRender->display; ex = g_ptRender->scene->exposure;
    }
    if (src->size() != (size_t)w * h * 3) return 0;
    for (size_t i = 0; i < src->size(); ++i) rgb[i] = (*src)[i] * ex;
    return 1;
}

// Material for the path tracer (from the material graph's constants): linear-space base colour,
// metallic, roughness, emission (0..1 sRGB like the graph, scaled by exposure here); texSlot >= 0 samples
// that material texture slot for the base colour. set = 0 removes the override.
__declspec(dllexport) void Aetheris_Viewport_SetEntityPTMaterial(const char* id, int set, float r, float g, float b, float metal, float rough,
                                                                 float er, float eg, float eb, int texSlot, float transmission, float ior) {
    std::lock_guard<std::mutex> lock(g_mutex);
    std::string key = id ? id : "";
    if (!set) { g_ptMats.erase(key); return; }
    PTMatOverride o;
    o.set = true;
    o.m.base = v3(aetheris::srgb2lin(r), aetheris::srgb2lin(g), aetheris::srgb2lin(b));
    o.m.metal = std::clamp(metal, 0.0f, 1.0f);
    o.m.rough = std::clamp(rough, 0.02f, 1.0f);
    float ex = std::max(g_skyFrame.exposure, 1e-4f);
    o.m.emit = v3(aetheris::srgb2lin(er), aetheris::srgb2lin(eg), aetheris::srgb2lin(eb)) * (1.0f / (ex * 0.25f));
    o.texSlot = texSlot;
    o.m.transmission = std::clamp(transmission, 0.0f, 1.0f);
    o.m.ior = std::max(ior, 1.0f);
    g_ptMats[key] = o;
}

// Aureon USR extras for an entity's path-tracer material (call after SetEntityPTMaterial; ignored when it has no override):
// sheen, lustre (specular level), microdetail, subsurface, clearcoat + its spread, anisotropy, alpha, alpha clip; alphaTex = alpha from the base image.
__declspec(dllexport) void Aetheris_Viewport_SetEntityPTMaterialEx(const char* id, float sheen, float lustre, float micro, float sss, float coat,
                                                                   float coatRough, float aniso, float alpha, float clip, int alphaTex) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto it = g_ptMats.find(id ? id : "");
    if (it == g_ptMats.end()) return;
    aetheris::Material& m = it->second.m;
    m.sheen = std::clamp(sheen, 0.0f, 1.0f); m.lustre = std::clamp(lustre, 0.0f, 1.0f); m.micro = std::clamp(micro, 0.0f, 1.0f);
    m.sss = std::clamp(sss, 0.0f, 1.0f); m.coat = std::clamp(coat, 0.0f, 1.0f); m.coatRough = std::clamp(coatRough, 0.0f, 1.0f);
    m.aniso = std::clamp(aniso, 0.0f, 0.95f); m.alpha = std::clamp(alpha, 0.0f, 1.0f); m.clip = std::clamp(clip, 0.0f, 1.0f);
    m.alphaTex = alphaTex != 0;
}

__declspec(dllexport) void Aetheris_Viewport_SetRenderScale(float s) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (std::isfinite(s)) g_ptScale = std::clamp(s, 0.1f, 1.0f);
}

}  // extern "C"
