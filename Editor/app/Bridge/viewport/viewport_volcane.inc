// Volcane adapter for the viewport (included by hengine_viewport.cpp):
// Snapshots the live scene into a volcane::Scene with Nanite-style cluster DAGs, 4-wide compressed BVHs,
// and a two-level TLAS. Runs volcane::Job on CPU or volcane::gpu::GpuJob on GPU.
// Implements Rendered viewport mode and offline F12 renders.

#include <chrono>
#include <unordered_map>
#include <memory>
#include <cstring>
#include <atomic>
#include <filesystem>
#include <cstdlib>
#include "../../../intern/volcane/volcane.h"
#include "../../../intern/volcane/volcane_gpu.h"

// ── materials override ──
struct VolcaneMatOverride { bool set = false; volcane::Material m; int texSlot = -1; };
static std::map<std::string, VolcaneMatOverride> g_volcaneMats;

// ── cluster mesh cache per entity ──
struct CachedEntityMesh {
    uint64_t hash = 0;
    std::shared_ptr<volcane::ClusterMesh> mesh;
};
static std::unordered_map<std::string, CachedEntityMesh> g_volcaneMeshCache;

static float g_volcaneLodBias = 0.5f;
static bool  g_volcaneDebugLOD = false;

// ── scene snapshot (caller holds g_mutex) ──
// <user cache>/HENGINE/Cache/volcane/<meshHash>.vcl, created on first use ("" if there is no cache folder)
static std::string VolcaneEnv(const char* name) {
#ifdef _WIN32
    char* v = nullptr; size_t n = 0;   // _dupenv_s: the viewport builds with /sdl, which rejects getenv
    if (_dupenv_s(&v, &n, name) != 0 || !v) return {};
    std::string s(v);
    free(v);
    return s;
#else
    const char* v = std::getenv(name);
    return v ? std::string(v) : std::string();
#endif
}

static std::string VolcaneCachePath(uint64_t meshHash) {
#ifdef _WIN32
    std::string base = VolcaneEnv("LOCALAPPDATA");
    const char sep = '\\';
#else
    std::string base = VolcaneEnv("XDG_CACHE_HOME");
    if (base.empty()) { std::string home = VolcaneEnv("HOME"); if (!home.empty()) base = home + "/.cache"; }
    const char sep = '/';
#endif
    if (base.empty()) return {};
    std::string dir = base + sep + "HENGINE" + sep + "Cache" + sep + "volcane";
    std::error_code ec;
    std::filesystem::create_directories(dir, ec);
    if (ec) return {};
    char name[32];
    snprintf(name, sizeof name, "%016llx.vcl", (unsigned long long)meshHash);
    return dir + sep + name;
}

static std::shared_ptr<volcane::Scene> BuildVolcaneSceneLocked() {
    auto S = std::make_shared<volcane::Scene>();
    S->lodBias = g_volcaneLodBias;
    S->debugLOD = g_volcaneDebugLOD;

    Viewport& vp = g_vp;
    std::vector<volcane::ClusterInstance> instances;

    for (auto& e : vp.entities) {
        if (e.hidden || e.renderHidden || e.emissive || e.isCamera || e.lightType || e.id == "LightNode" || e.faces.empty()) continue;
        if (e.gpuData.size() != e.faces.size() * 8) continue;

        volcane::Material m;
        auto it = g_volcaneMats.find(e.id);
        if (it != g_volcaneMats.end() && it->second.set && e.matState == Entity::MatOk) {
            m = it->second.m;
            int slot = it->second.texSlot;
            if (slot >= 0 && slot < 4 && !e.tex[slot].cpu.empty()) {
                m.texW = e.tex[slot].cw; m.texH = e.tex[slot].ch;
                m.tex = std::make_shared<std::vector<unsigned char>>(e.tex[slot].cpu);
            }
        } else {
            m.base = volcane::v3(volcane::srgb2lin(e.color[0]), volcane::srgb2lin(e.color[1]), volcane::srgb2lin(e.color[2]));
            m.rough = 0.55f; m.metal = 0.0f;
            m.detail = true;
        }
        int mi = (int)S->mats.size();
        S->mats.push_back(m);

        // Check cache for this entity's cluster mesh
        uint64_t meshHash = 1469598103934665603ull;
        meshHash = Fnv(meshHash, e.gpuData.data(), e.gpuData.size() * sizeof(float));
        meshHash = Fnv(meshHash, e.faces.data(), e.faces.size() * sizeof(unsigned int));
        meshHash = Fnv(meshHash, &mi, sizeof mi);   // triangles store the scene material index

        std::shared_ptr<volcane::ClusterMesh> cmesh;
        auto cit = g_volcaneMeshCache.find(e.id);
        if (cit != g_volcaneMeshCache.end() && cit->second.hash == meshHash && cit->second.mesh) {
            cmesh = cit->second.mesh;
        } else {
            // Build new cluster DAG for this entity
            volcane::MeshInput input;
            size_t tc = e.faces.size() / 3;
            input.faces.reserve(tc);
            input.verts.reserve(tc * 3);

            for (size_t t = 0; t < tc; ++t) {
                const float* g = &e.gpuData[t * 24];
                int baseV = (int)input.verts.size();
                for (int v = 0; v < 3; ++v) {
                    volcane::MeshInput::Vertex vert;
                    vert.pos = volcane::v3(g[v * 8 + 0], g[v * 8 + 1], g[v * 8 + 2]);
                    vert.nrm = volcane::norm(volcane::v3(g[v * 8 + 3], g[v * 8 + 4], g[v * 8 + 5]));
                    vert.u   = g[v * 8 + 6];
                    vert.v   = g[v * 8 + 7];
                    input.verts.push_back(vert);
                }
                volcane::MeshInput::Face f;
                f.v[0] = baseV + 0; f.v[1] = baseV + 1; f.v[2] = baseV + 2;
                f.mat = mi;
                f.origIdx = (int)t;
                input.faces.push_back(f);
            }

            // disk cache: the DAG build (weld + partition + QEM per level) is the slow part for dense meshes
            std::string cachePath = VolcaneCachePath(meshHash);
            auto built = std::make_shared<volcane::ClusterMesh>();
            if (cachePath.empty() || !volcane::LoadClusterMesh(*built, cachePath) || built->clusters.empty()) {
                *built = volcane::BuildClusterDAG(volcane::WeldMeshInput(input));
#ifndef NDEBUG
                if (!built->clusters.empty()) volcane::ValidateClusterMesh(*built);
#endif
                if (!cachePath.empty() && !built->clusters.empty()) volcane::SaveClusterMesh(*built, cachePath);
            }
            volcane::BuildClusterBVH(*built);        // the 4-wide compressed BVH is collapsed from this one
            volcane::CompressClusterMesh(*built);
            cmesh = built;
            g_volcaneMeshCache[e.id] = { meshHash, cmesh };
        }

        // Add instance with model transform
        M4 M = e.Model(), Mi = InverseModel(e);
        volcane::ClusterInstance inst;
        inst.mesh = cmesh.get();
        std::memcpy(inst.matrix, M.m, 16 * sizeof(float));
        std::memcpy(inst.invMatrix, Mi.m, 16 * sizeof(float));

        // Compute conservative world bounds
        volcane::V3 wlo{1e30f, 1e30f, 1e30f}, Scanwhi{-1e30f, -1e30f, -1e30f};
        if (!cmesh->clusters.empty()) {
            volcane::V3 blo = cmesh->clusters[0].bounds.lo, bhi = cmesh->clusters[0].bounds.hi;
            for (const auto& cl : cmesh->clusters) {
                blo = volcane::vmin(blo, cl.bounds.lo); bhi = volcane::vmax(bhi, cl.bounds.hi);
            }
            for (int i = 0; i < 8; ++i) {
                V3 corner = v3(i & 1 ? bhi.x : blo.x, i & 2 ? bhi.y : blo.y, i & 4 ? bhi.z : blo.z);
                V3 w_ae = XformPoint(M, corner);
                volcane::V3 w = volcane::v3(w_ae.x, w_ae.y, w_ae.z);
                wlo = volcane::vmin(wlo, w); Scanwhi = volcane::vmax(Scanwhi, w);
            }
        }
        inst.worldBounds.lo = wlo;
        inst.worldBounds.hi = Scanwhi;
        instances.push_back(inst);
    }

    // Build TLAS
    S->tlas.instances = std::move(instances);
    volcane::BuildTLAS(S->tlas);

    // Also build fallback triangle BVH
    volcane::BuildBVH(*S);
    return S;
}

// fog (set by the *_SetFog export further down); defined before the lighting fill that reads it
static float g_volcaneFogDensity = 0.0f;
static float g_volcaneFogColor[3] = {1.0f, 1.0f, 1.0f};

// Environment & lighting
static void SetVolcaneLightingLocked(volcane::Scene& S) {
    Entity* light = g_vp.Find("LightNode");
    V3 sun_ae = light ? norm(light->pos) : norm(v3(0.4f, 0.8f, -0.5f));
    const SkyFrame& F = UpdateSkyFrame(sun_ae, g_vp.lightIntensity, (std::max(g_vp.Eye().y, 0.0f) + 2.0f) / 1000.0f);
    { V3 ls = F.night ? F.sun : sun_ae; S.sunDir = volcane::v3(ls.x, ls.y, ls.z); }   // at night the moon is the light
    S.sunCol = volcane::v3(F.sunCol.x, F.sunCol.y, F.sunCol.z);
    g_lightsForRender = true; GatherLightsLocked(LightLum(F.sunCol)); g_lightsForRender = false;
    for (const auto& gl : g_lights) {
        volcane::Light l{};
        l.pos = volcane::v3(gl.pos.x, gl.pos.y, gl.pos.z);
        l.dir = volcane::v3(gl.dir.x, gl.dir.y, gl.dir.z);
        l.col = volcane::v3(gl.colReal.x, gl.colReal.y, gl.colReal.z);
        l.type = (int)gl.type;
        l.cosO = gl.cosO;
        l.cosI = gl.cosI;
        l.radius = gl.radius;
        S.lights.push_back(l);
    }
    S.exposure = F.exposure;
    S.groundAlb = volcane::v3(volcane::srgb2lin(0.58f), volcane::srgb2lin(0.55f), volcane::srgb2lin(0.50f));
    S.ground = false;   // see viewport_aetheris.inc
    // the raw sky (8192 atmosphere raymarches) only depends on the sun and the altitude: reused while an object just moves
    static std::vector<volcane::V3> s_envCache;
    static uint64_t s_envKey = 0;
    uint64_t envKey = 1469598103934665603ull;
    {
        float k[10] = {F.sun.x, F.sun.y, F.sun.z, F.night ? 1.0f : 0.0f, F.dark ? 1.0f : 0.0f, std::round(F.altKm * 20.0f), F.E, F.lightI, (float)S.envW, (float)S.envH};
        envKey = Fnv(envKey, k, sizeof k);
    }
    const bool envCached = envKey == s_envKey && s_envCache.size() == (size_t)S.envW * S.envH;
    if (envCached) S.env = s_envCache;
    else S.env.assign((size_t)S.envW * S.envH, volcane::V3{});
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
            V3 c_ae = F.night ? (F.dark ? v3(0, 0, 0) : NightSky(v3((float)d.x, (float)d.y, (float)d.z))) : ToV3d(Atmos(ro, d, s)) * (F.E * F.lightI);
            S.env[(size_t)y * S.envW + x] = volcane::v3(c_ae.x, c_ae.y, c_ae.z);
        }
    if (!envCached) { s_envCache = S.env; s_envKey = envKey; }
    float cov = g_sky.noiseReady ? std::clamp(g_vp.cloudCoverage, 0.0f, 1.0f) : 0.0f;
    if (cov > 0) {
        for (int y = 0; y < S.envH / 2; ++y)
            for (int x = 0; x < S.envW; ++x) {
                volcane::V3& e = S.env[(size_t)y * S.envW + x];
                float l = volcane::lum(e) * 1.1f;
                float k = cov * 0.75f * std::min(1.0f, (S.envH / 2 - y) / 6.0f);
                e = e + (volcane::v3(l, l, l) - e) * k;
            }
    }
    if (Entity* skyE = g_vp.Find("SkyNode"); skyE && skyE->renderHidden) { S.env.assign(S.env.size(), volcane::v3(0.04f, 0.04f, 0.045f)); S.exposure = 1.0f; }
    // HDRI world: replaces the physical sky, and its sun is in the image, so the analytic sun goes dark
    if (FillEnvFromHdri(S.env, S.envW, S.envH)) { S.sunCol = {}; S.exposure = 1.0f; }
    
    if (light && light->renderHidden) S.sunCol = {};
    S.fogDensity = g_volcaneFogDensity;
    S.fogColor = volcane::v3(g_volcaneFogColor[0], g_volcaneFogColor[1], g_volcaneFogColor[2]);
}

static volcane::Camera VolcaneCamera(float aspect) {
    volcane::Camera c;
    V3 ar, au, af;
    g_vp.CameraBasis(ar, au, af);
    c.r = volcane::v3(ar.x, ar.y, ar.z);
    c.u = volcane::v3(au.x, au.y, au.z);
    c.f = volcane::v3(af.x, af.y, af.z);
    V3 eye = g_vp.Eye();
    c.eye = volcane::v3(eye.x, eye.y, eye.z);
    c.tanHalf = std::tan(g_vp.fov * kDeg * 0.5f);
    c.aspect = aspect;
    if (g_vp.camView && g_vp.cam.dof) {
        c.lensRadius = (g_vp.cam.focal / 1000.0f) / (2.0f * std::max(g_vp.cam.fstop, 0.1f));
        c.focusDist = std::max(g_vp.cam.focusDist, 0.01f);
    }
    return c;
}

static volcane::Camera VolcaneRenderCamera(float aspect) {
    aetheris::Camera ac = PTRenderCamera(aspect);
    volcane::Camera vc;
    vc.eye = volcane::v3(ac.eye.x, ac.eye.y, ac.eye.z);
    vc.r   = volcane::v3(ac.r.x, ac.r.y, ac.r.z);
    vc.u   = volcane::v3(ac.u.x, ac.u.y, ac.u.z);
    vc.f   = volcane::v3(ac.f.x, ac.f.y, ac.f.z);
    vc.tanHalf = ac.tanHalf; vc.aspect = ac.aspect;
    vc.lensRadius = ac.lensRadius; vc.focusDist = ac.focusDist;
    return vc;
}

// ── device state ──
// Volcane on the GPU. It was off after a driver reset (TDR): the BVH4 nodes were uploaded in the C++ field order
// while the kernel reads another, so traversal followed garbage indices. Upload now repacks them, every GPU
// traversal has an iteration cap, and dispatches are 64K pixels. Set false to force the CPU again.
static constexpr bool kVolcaneGpuAllowed = true;
static bool g_volcaneGpuWanted = true;
static bool g_volcaneGpuTried = false;
static std::string g_volcaneGpuInfo = "CPU";

static bool VolcaneGpuLocked() {
    if (!kVolcaneGpuAllowed || !g_volcaneGpuWanted) return false;
    if (!g_volcaneGpuTried) {
        g_volcaneGpuTried = true;
        std::string err;
        if (volcane::gpu::Init(&AeGetProc, &err)) g_volcaneGpuInfo = "GPU: " + volcane::gpu::Renderer();
        else g_volcaneGpuInfo = "CPU (GPU unavailable: " + err + ")";
        fprintf(stderr, "[VOLCANE] device: %s\n", g_volcaneGpuInfo.c_str());
    }
    return volcane::gpu::Ready();
}

// ── viewport "Rendered" mode with Volcane ──
static std::unique_ptr<volcane::Job> g_volcaneView;
static std::unique_ptr<volcane::gpu::GpuJob> g_volcaneGpuView;
static std::unique_ptr<volcane::gpu::GpuJob> g_volcaneGpuPreview;   // the cheap low resolution job shown while the view or an object moves
static uint64_t g_volcaneSceneSig = 0, g_volcaneCamSig = 0;
static std::chrono::steady_clock::time_point g_volcaneStartTime;   // when the current viewport job started
static std::shared_ptr<volcane::Scene> g_volcaneScene;
static GLuint g_volcaneTex = 0;
static int g_volcaneTexPass = -1;

extern "C" __declspec(dllexport) void Volcane_Viewport_SetFog(float density, float* color) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_volcaneFogDensity = density;
    if (color) { g_volcaneFogColor[0] = color[0]; g_volcaneFogColor[1] = color[1]; g_volcaneFogColor[2] = color[2]; }
}

static void StopVolcaneViewLocked() {
    g_volcaneView.reset();
    g_volcaneGpuView.reset();
    g_volcaneGpuPreview.reset();
}

static std::chrono::steady_clock::time_point g_volcaneMoveT{};   // last camera-only restart (the view is moving)
// moving: a one-third resolution, 2-bounce job instead of the full one (see viewport_aetheris.inc: g_gpuPreview)
static bool g_volcaneViewLow = false;
static PTStat g_volcaneStat;   // S0 measure, see PTStat in viewport_aetheris.inc
static void DrawVolcaneLocked() {
    Viewport& vp = g_vp;
    ++g_volcaneStat.frames;
    struct Flusher { ~Flusher() { g_volcaneStat.Flush("Volcane"); } } flusher_;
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
    { float cov = g_sky.noiseReady ? vp.cloudCoverage : -1.0f; ss = Fnv(ss, &cov, sizeof cov); }
    ss = Fnv(ss, &g_hdri.rev, sizeof g_hdri.rev);   // HDRI world changed
    ss = Fnv(ss, &g_volcaneFogDensity, sizeof(float));
    ss = Fnv(ss, g_volcaneFogColor, sizeof(float) * 3);
    uint64_t pm = 0;
    for (auto& [k, v] : g_volcaneMats) {
        pm = Fnv(pm ? pm : 7, k.data(), k.size());
        pm = Fnv(pm, &v.m.base, sizeof v.m.base);
        pm = Fnv(pm, &v.m.metal, 8);
        pm = Fnv(pm, &v.m.emit, sizeof v.m.emit);
        pm = Fnv(pm, &v.m.sheen, sizeof(float) * 9);
        pm = Fnv(pm, &v.m.alphaTex, 1);
        pm = Fnv(pm, &v.texSlot, sizeof v.texSlot);
    }
    ss ^= pm;
    ss = Fnv(ss, &g_volcaneLodBias, sizeof(float));
    ss = Fnv(ss, &g_volcaneDebugLOD, sizeof(bool));

    bool gpu = VolcaneGpuLocked();
    int w = std::max(8, (int)(vp.width * g_ptScale)), h = std::max(8, (int)(vp.height * g_ptScale));
    V3 eye = vp.Eye();
    uint64_t cs = 1469598103934665603ull;
    cs = Fnv(cs, &eye, sizeof eye); cs = Fnv(cs, &vp.target, sizeof(V3));
    cs = Fnv(cs, &vp.fov, sizeof(float)); cs = Fnv(cs, &w, sizeof w); cs = Fnv(cs, &h, sizeof h);
    cs = Fnv(cs, &vp.camView, sizeof(bool)); cs = Fnv(cs, &vp.cam, sizeof vp.cam);
    cs = Fnv(cs, &gpu, sizeof gpu);

    auto now = std::chrono::steady_clock::now();
    // Realtime: the raster view shows while anything moves; the tracer restarts once everything has been still (see viewport_aetheris.inc)
    {
        static uint64_t s_seen = 0;
        uint64_t seen = ss * 1099511628211ull ^ cs;
        if (seen != s_seen) { s_seen = seen; g_volcaneMoveT = now; }
        if (now - g_volcaneMoveT < std::chrono::milliseconds(280)) {
            g_volcaneView.reset(); g_volcaneGpuView.reset(); g_volcaneGpuPreview.reset();
            g_volcaneTexPass = -1;
            ++g_volcaneStat.rasterOnly;
            return;
        }
    }
    bool running = gpu ? (g_volcaneGpuView || g_volcaneGpuPreview) : (bool)g_volcaneView;
    bool sceneChanged = ss != g_volcaneSceneSig, camChanged = cs != g_volcaneCamSig;
    // an object moving counts as a moving view (see viewport_aetheris.inc): cheap low resolution job now, full one when still
    if (sceneChanged && running) {
        if (!gpu && g_volcaneViewLow && g_volcaneView->displayPass == 0 && now - g_volcaneStartTime < std::chrono::milliseconds(60)) sceneChanged = false;
        else g_volcaneMoveT = now;
    }
    if (running && !sceneChanged && camChanged && gpu && g_volcaneGpuView && g_volcaneGpuView->Width() == w && g_volcaneGpuView->Height() == h) {
        // only the viewpoint moved: keep the uploaded scene, just start accumulating again (no per-frame re-upload)
        g_volcaneGpuView->Restart(VolcaneCamera((float)w / h));
        if (g_volcaneGpuPreview) g_volcaneGpuPreview->Restart(VolcaneCamera((float)w / h));
        g_volcaneMoveT = now;
        g_volcaneCamSig = cs;
        camChanged = false;
    }
    bool movingNow = now - g_volcaneMoveT < std::chrono::milliseconds(250);
    // CPU: a camera move restarts the job at low resolution (fast); once still, the full resolution job starts
    if (running && !sceneChanged && !gpu) {
        if (camChanged) {
            if (g_volcaneViewLow && g_volcaneView->displayPass == 0 && now - g_volcaneStartTime < std::chrono::milliseconds(60)) camChanged = false;
            g_volcaneMoveT = now;
            movingNow = true;
        } else if (g_volcaneViewLow && !movingNow) camChanged = true;
    }
    if (!running || sceneChanged || camChanged) {
        g_volcaneStartTime = now;
        g_volcaneView.reset();
        g_volcaneGpuView.reset();
        g_volcaneGpuPreview.reset();
        if (ss != g_volcaneSceneSig || !g_volcaneScene) {
            ++g_volcaneStat.rebuilds;
            { PTTimer tm(g_volcaneStat, PTStat::Scene); g_volcaneScene = BuildVolcaneSceneLocked(); }
            { PTTimer tm(g_volcaneStat, PTStat::Env); SetVolcaneLightingLocked(*g_volcaneScene); }
        }
        g_volcaneSceneSig = ss; g_volcaneCamSig = cs;
        PTTimer tmCreate(g_volcaneStat, PTStat::Create);
        auto lowDim = [](int d) { return std::max(8, d / 3); };
        if (gpu) {
            if (!(movingNow && running)) g_volcaneGpuView = std::make_unique<volcane::gpu::GpuJob>(g_volcaneScene, VolcaneCamera((float)w / h), w, h, 6, 4096);
            g_volcaneGpuPreview = std::make_unique<volcane::gpu::GpuJob>(g_volcaneScene, VolcaneCamera((float)w / h), lowDim(w), lowDim(h), 2, 4096);
        } else {
            bool low = movingNow && running;
            auto job = std::make_unique<volcane::Job>();
            job->scene = g_volcaneScene;
            job->cam = VolcaneCamera((float)w / h);
            job->w = low ? lowDim(w) : w; job->h = low ? lowDim(h) : h;
            job->maxBounces = low ? 2 : 6; job->targetPasses = low ? 4 : 1024;
            job->preview = !low;
            job->Start();
            g_volcaneView = std::move(job);
            g_volcaneViewLow = low;
        }
        g_volcaneTexPass = -1;
    }

    if (gpu && !movingNow && !g_volcaneGpuView && g_volcaneScene)   // everything is still again: the full resolution job takes over
        g_volcaneGpuView = std::make_unique<volcane::gpu::GpuJob>(g_volcaneScene, VolcaneCamera((float)w / h), w, h, 6, 4096);

    GLuint tex = 0;
    int shownPasses = 1, tw = 1, th = 1;
    if (gpu) {
        // still: ~10 ms of full resolution passes; moving: one cheap low resolution pass (scaled up on screen)
        volcane::gpu::GpuJob* J = movingNow && g_volcaneGpuPreview ? g_volcaneGpuPreview.get() : g_volcaneGpuView.get();
        { PTTimer tm(g_volcaneStat, PTStat::Trace); J->Step(J == g_volcaneGpuPreview.get() ? 1.0 : 10.0); }
        tex = J->DisplayTexture();
        shownPasses = std::max(1, J->Passes());
        tw = J->Width(); th = J->Height();
    } else {
        auto& J = *g_volcaneView;
        int jp = J.displayPass;
        if (jp != 0 && jp != g_volcaneTexPass) {
            std::lock_guard<std::mutex> lock(J.outMutex);
            if (!J.display.empty()) {
                if (!g_volcaneTex) glGenTextures(1, &g_volcaneTex);
                glBindTexture(GL_TEXTURE_2D, g_volcaneTex);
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
                g_volcaneTexPass = jp;
            }
        }
        if (!g_volcaneTex) return;
        tex = g_volcaneTex;
        shownPasses = g_volcaneTexPass;
        tw = J.w; th = J.h;
    }

    PTTimer tmComposite(g_volcaneStat, PTStat::Composite);
    glDisable(GL_DEPTH_TEST);
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    GLuint cp = g_ptProg;
    p_glUseProgram(cp);
    LitParams lp{true, &g_skyFrame, Identity(), 0};
    SetLitUniforms(cp, lp);
    p_glUniform1f(p_glGetUniformLocation(cp, "uExposure"), g_volcaneScene ? g_volcaneScene->exposure : 1.0f);
    p_glUniform1i(p_glGetUniformLocation(cp, "uTex"), 0);
    {
        int passes = shownPasses > 0 ? shownPasses : 1;
        float dn = shownPasses == -2 ? 0.0f : std::clamp(1.0f - (passes - 1) / 48.0f, 0.0f, 1.0f);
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

// ── offline render ("Render Image", F12) ──
static std::unique_ptr<volcane::Job> g_volcaneRender;
static std::unique_ptr<volcane::gpu::GpuJob> g_volcaneGpuRender;
static bool g_volcaneGpuRenderActive = false, g_volcaneGpuRenderPending = false, g_volcaneGpuRenderCancel = false;
static std::shared_ptr<volcane::Scene> g_volcaneGpuRenderScene;
static volcane::Camera g_volcaneGpuRenderCam;
static int g_volcaneGpuRenderW = 0, g_volcaneGpuRenderH = 0, g_volcaneGpuRenderSamples = 0, g_volcaneGpuRenderBounces = 6;
static std::atomic<int> g_volcaneGpuRenderPasses{-1};
static std::vector<float> g_volcaneGpuRenderOut;
static std::chrono::steady_clock::time_point g_volcaneGpuRenderLastCopy;

static void VolcaneGpuRenderTickLocked() {
    VolcaneGpuLocked();
    if (!g_volcaneGpuRenderActive) return;
    if (g_volcaneGpuRenderCancel) { g_volcaneGpuRender.reset(); g_volcaneGpuRenderPending = false; g_volcaneGpuRenderCancel = false; return; }
    if (g_volcaneGpuRenderPending) {
        g_volcaneGpuRenderPending = false;
        if (VolcaneGpuLocked()) {
            g_volcaneGpuRender = std::make_unique<volcane::gpu::GpuJob>(
                g_volcaneGpuRenderScene, g_volcaneGpuRenderCam, g_volcaneGpuRenderW, g_volcaneGpuRenderH, g_volcaneGpuRenderBounces, g_volcaneGpuRenderSamples);
            g_volcaneGpuRenderPasses = 0;
            g_volcaneGpuRenderLastCopy = std::chrono::steady_clock::now();
        } else {
            g_volcaneGpuRenderActive = false;
            auto job = std::make_unique<volcane::Job>();
            job->scene = g_volcaneGpuRenderScene; job->cam = g_volcaneGpuRenderCam;
            job->w = g_volcaneGpuRenderW; job->h = g_volcaneGpuRenderH; job->maxBounces = g_volcaneGpuRenderBounces; job->targetPasses = g_volcaneGpuRenderSamples;
            job->Start();
            g_volcaneRender = std::move(job);
            return;
        }
    }
    if (!g_volcaneGpuRender) return;
    g_volcaneGpuRender->Step(25.0);
    bool done = g_volcaneGpuRender->Done();
    auto now = std::chrono::steady_clock::now();
    if (done || now - g_volcaneGpuRenderLastCopy > std::chrono::milliseconds(700)) {
        g_volcaneGpuRender->ReadBack(g_volcaneGpuRenderOut, nullptr);
        g_volcaneGpuRenderLastCopy = now;
        g_volcaneGpuRenderPasses = g_volcaneGpuRender->Passes();
    }
    if (done) g_volcaneGpuRender.reset();
}

extern "C" {

// Engine selector: 0 = Aetheris (Classic), 1 = Volcane (Nanite Cluster LOD)
__declspec(dllexport) void HENGINE_Viewport_SetRenderEngine(int engine) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_currentRenderEngine = engine;
}

__declspec(dllexport) int HENGINE_Viewport_GetRenderEngine() {
    std::lock_guard<std::mutex> lock(g_mutex);
    return g_currentRenderEngine;
}

__declspec(dllexport) void Volcane_Viewport_SetLodBias(float bias) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (std::isfinite(bias) && bias > 0.0f) g_volcaneLodBias = bias;
}

__declspec(dllexport) void Volcane_Viewport_SetDebugLOD(int debug) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_volcaneDebugLOD = (debug != 0);
}

__declspec(dllexport) void Volcane_Viewport_SetRenderDevice(int gpu) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_volcaneGpuWanted = kVolcaneGpuAllowed && gpu != 0;
    if (!kVolcaneGpuAllowed) g_volcaneGpuInfo = "CPU (Volcane GPU disabled until its kernel is TDR-safe)";
    else if (!g_volcaneGpuWanted) g_volcaneGpuInfo = "CPU";
    else if (volcane::gpu::Ready()) g_volcaneGpuInfo = "GPU: " + volcane::gpu::Renderer();
}

extern "C" __declspec(dllexport) int Volcane_Viewport_GetRenderDevice(char* out, int cap) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (out && cap > 0) {
        size_t n = std::min(g_volcaneGpuInfo.size(), (size_t)cap - 1);
        memcpy(out, g_volcaneGpuInfo.data(), n);
        out[n] = 0;
    }
    return (int)g_volcaneGpuInfo.size();
}

extern "C" __declspec(dllexport) int Volcane_Viewport_RenderStart(int w, int h, int samples, int bounces, float rx, float ry, float rw, float rh) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (w < 16 || h < 16 || w > 8192 || h > 8192 || samples < 1) return 0;
    g_volcaneRender.reset();
    g_volcaneGpuRenderOut.clear();
    auto S = BuildVolcaneSceneLocked();
    SetVolcaneLightingLocked(*S);
    volcane::Camera cam = VolcaneRenderCamera((float)w / h);
    if (rw < 1.0f || rh < 1.0f) {
        float cx = rx + rw * 0.5f;
        float cy = ry + rh * 0.5f;
        cam.f = cam.f + cam.r * (2.0f * cx - 1.0f) * cam.tanHalf * cam.aspect + cam.u * (1.0f - 2.0f * cy) * cam.tanHalf;
        cam.r = cam.r * rw;
        cam.u = cam.u * rh;
        w = std::max(1, (int)(w * rw));
        h = std::max(1, (int)(h * rh));
    }
    if (g_volcaneGpuWanted) {
        g_volcaneGpuRenderActive = true; g_volcaneGpuRenderPending = true; g_volcaneGpuRenderCancel = false;
        g_volcaneGpuRenderScene = S; g_volcaneGpuRenderCam = cam;
        g_volcaneGpuRenderW = w; g_volcaneGpuRenderH = h; g_volcaneGpuRenderSamples = samples; g_volcaneGpuRenderBounces = std::clamp(bounces, 1, 32);
        g_volcaneGpuRenderPasses = 0;
    } else {
        g_volcaneGpuRenderActive = false;
        auto job = std::make_unique<volcane::Job>();
        job->scene = S;
        job->cam = cam;
        job->w = w; job->h = h; job->maxBounces = std::clamp(bounces, 1, 32); job->targetPasses = samples;
        job->Start();
        g_volcaneRender = std::move(job);
    }
    SnapshotGPForRenderLocked();
    RequestVfxRenderLocked(v3(cam.eye.x, cam.eye.y, cam.eye.z), v3(cam.r.x, cam.r.y, cam.r.z), v3(cam.u.x, cam.u.y, cam.u.z),
                           v3(cam.f.x, cam.f.y, cam.f.z), cam.tanHalf, cam.aspect, w, h);
    return 1;
}

extern "C" __declspec(dllexport) int Volcane_Viewport_RenderProgress() {
    if (g_volcaneGpuRenderActive) return g_volcaneGpuRenderPasses.load();
    return g_volcaneRender ? g_volcaneRender->passes.load() : -1;
}

extern "C" __declspec(dllexport) void Volcane_Viewport_RenderCancel() {
    if (g_volcaneGpuRenderActive) { g_volcaneGpuRenderCancel = true; return; }
    if (g_volcaneRender) g_volcaneRender->stop = true;
}

extern "C" __declspec(dllexport) int Volcane_Viewport_RenderResult(unsigned char* rgba, int w, int h) {
    if (!rgba) return 0;
    if (g_volcaneGpuRenderActive) {
        std::lock_guard<std::mutex> lock(g_mutex);
        if (w != g_volcaneGpuRenderW || h != g_volcaneGpuRenderH || g_volcaneGpuRenderOut.size() != (size_t)w * h * 3 || !g_volcaneGpuRenderScene) return 0;
        volcane::ToneMapRGBA8(g_volcaneGpuRenderOut, w, h, g_volcaneGpuRenderScene->exposure, rgba);
    } else {
        if (!g_volcaneRender || w != g_volcaneRender->w || h != g_volcaneRender->h) return 0;
        auto& J = *g_volcaneRender;
        std::lock_guard<std::mutex> lock(J.outMutex);
        if (J.display.empty()) return 0;
        volcane::ToneMapRGBA8(J.display, w, h, J.scene->exposure, rgba);
    }
    CompositeGPRender(rgba, w, h);
    CompositeVfxRender(rgba, w, h);
    return 1;
}

// Linear (scene-referred) F12 result for EXR: RGB floats scaled by exposure, before tonemapping.
extern "C" __declspec(dllexport) int Volcane_Viewport_RenderResultLinear(float* rgb, int w, int h) {
    if (!rgb) return 0;
    const std::vector<float>* src = nullptr; float ex = 1.0f;
    std::unique_lock<std::mutex> jobLock;
    std::lock_guard<std::mutex> lock(g_mutex);
    if (g_volcaneGpuRenderActive) {
        if (w != g_volcaneGpuRenderW || h != g_volcaneGpuRenderH || !g_volcaneGpuRenderScene) return 0;
        src = &g_volcaneGpuRenderOut; ex = g_volcaneGpuRenderScene->exposure;
    } else {
        if (!g_volcaneRender || w != g_volcaneRender->w || h != g_volcaneRender->h) return 0;
        jobLock = std::unique_lock<std::mutex>(g_volcaneRender->outMutex);
        src = &g_volcaneRender->display; ex = g_volcaneRender->scene->exposure;
    }
    if (src->size() != (size_t)w * h * 3) return 0;
    for (size_t i = 0; i < src->size(); ++i) rgb[i] = (*src)[i] * ex;
    return 1;
}

__declspec(dllexport) void Volcane_Viewport_SetEntityPTMaterial(const char* id, int set, float r, float g, float b, float metal, float rough,
                                                               float er, float eg, float eb, int texSlot, float transmission, float ior) {
    std::lock_guard<std::mutex> lock(g_mutex);
    std::string key = id ? id : "";
    if (!set) { g_volcaneMats.erase(key); return; }
    VolcaneMatOverride o;
    o.set = true;
    o.m.base = volcane::v3(volcane::srgb2lin(r), volcane::srgb2lin(g), volcane::srgb2lin(b));
    o.m.metal = std::clamp(metal, 0.0f, 1.0f);
    o.m.rough = std::clamp(rough, 0.02f, 1.0f);
    float ex = std::max(g_skyFrame.exposure, 1e-4f);
    o.m.emit = volcane::v3(volcane::srgb2lin(er), volcane::srgb2lin(eg), volcane::srgb2lin(eb)) * (1.0f / (ex * 0.25f));
    o.texSlot = texSlot;
    o.m.transmission = std::clamp(transmission, 0.0f, 1.0f);
    o.m.ior = std::max(ior, 1.0f);
    g_volcaneMats[key] = o;
}

// Aureon USR extras (see Aetheris_Viewport_SetEntityPTMaterialEx).
__declspec(dllexport) void Volcane_Viewport_SetEntityPTMaterialEx(const char* id, float sheen, float lustre, float micro, float sss, float coat,
                                                                  float coatRough, float aniso, float alpha, float clip, int alphaTex) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto it = g_volcaneMats.find(id ? id : "");
    if (it == g_volcaneMats.end()) return;
    volcane::Material& m = it->second.m;
    m.sheen = std::clamp(sheen, 0.0f, 1.0f); m.lustre = std::clamp(lustre, 0.0f, 1.0f); m.micro = std::clamp(micro, 0.0f, 1.0f);
    m.sss = std::clamp(sss, 0.0f, 1.0f); m.coat = std::clamp(coat, 0.0f, 1.0f); m.coatRough = std::clamp(coatRough, 0.0f, 1.0f);
    m.aniso = std::clamp(aniso, 0.0f, 0.95f); m.alpha = std::clamp(alpha, 0.0f, 1.0f); m.clip = std::clamp(clip, 0.0f, 1.0f);
    m.alphaTex = alphaTex != 0;
}

}  // extern "C"
