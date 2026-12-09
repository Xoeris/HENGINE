// G-buffer + realtime tracing driver (included by hengine_viewport.cpp, after viewport_world.inc).
// Stages S1 + S2 of the "Aetheris Realtime Tracing" plan (memory file, section 13): the raster pass writes what the tracer needs per
// pixel - world normal, albedo, motion vector, entity id and depth - and (S2) the Aetheris GPU kernel shades from it, tracing one
// sample for a tile of the pixels per frame and reusing the reprojected history for the rest (aetheris_gpu_kernel.h: kRealtimeMain).
//
// Switches (small text files, re-read once a second, Rendered mode only; no UI yet):
//   %TEMP%\HENGINE\gbuffer_debug.txt   0 off, 1 normal, 2 albedo, 3 motion, 4 depth, 5 entity id (shown instead of the tracer)
//   %TEMP%\HENGINE\realtime.txt        realtime tracing (Aetheris, GPU device) is the default; 0 = use the progressive job instead
// Not covered yet: World tiles (Ocean / Mountain), graph-material textures (albedo is the entity colour), specular / emissive
// shading (S7), skinned-mesh previous poses, the denoiser (S3), per-object instance update (S4); glass / VFX / weather stay raster overlays.

struct GBuffer {
    int w = 0, h = 0;
    GLuint fbo = 0, nrm = 0, alb = 0, mot = 0, id = 0, depth = 0, mat = 0, emi = 0, mat2 = 0, mat3 = 0;   // mat = metal, rough, trans, ior; emi = emitted radiance; mat2 = sheen, lustre, micro, sss; mat3 = coat, coatRough, aniso, alpha
    GLuint prog = 0, dbgProg = 0;
    M4 prevVP{};
    bool havePrev = false;
    std::map<std::string, M4> prevModel;
    int debug = 0;
    bool rt = true;         // realtime tracing: on by default; realtime.txt containing 0 turns it off
    bool rtOn = false;      // ... and it is possible this frame (Aetheris, GPU)
    bool ready = false;     // the G-buffer of this frame has been rendered (matches w x h)
    bool wasRtOn = false;
    int tile = 1;           // interleave: 1 / (tile x tile) of the pixels trace per frame, adapted to the GPU time
    unsigned frame = 0;
    std::chrono::steady_clock::time_point polled{};
};
static GBuffer g_gb;

static const char* kGbVS = R"(#version 330 core
layout(location = 0) in vec3 aPos; layout(location = 1) in vec3 aNrm; layout(location = 2) in vec2 aUV;
uniform mat4 uVP; uniform mat4 uModel; uniform mat4 uPrevVP; uniform mat4 uPrevModel;
out vec3 vN; out vec4 vCur; out vec4 vPrev; out vec2 vUVm;
void main() {
    vec4 wp = uModel * vec4(aPos, 1.0);
    vN = mat3(transpose(inverse(uModel))) * aNrm;
    vUVm = aUV;
    vCur = uVP * wp;
    vPrev = uPrevVP * (uPrevModel * vec4(aPos, 1.0));
    gl_Position = vCur;
})";
static const char* kGbFS = R"(#version 330 core
in vec3 vN; in vec4 vCur; in vec4 vPrev; in vec2 vUVm;
uniform vec3 uAlbedo; uniform float uId; uniform sampler2D uTex; uniform int uHasTex; uniform vec4 uMat; uniform vec3 uEmit;
uniform vec4 uMat2; uniform vec4 uMat3; uniform float uClip;
layout(location = 0) out vec4 oNrm; layout(location = 1) out vec4 oAlb; layout(location = 2) out vec2 oMot; layout(location = 3) out float oId;
layout(location = 4) out vec4 oMat; layout(location = 5) out vec4 oEmi; layout(location = 6) out vec4 oMat2; layout(location = 7) out vec4 oMat3;
vec3 s2l(vec3 c) { return mix(c / 12.92, pow((c + 0.055) / 1.055, vec3(2.4)), step(0.04045, c)); }
void main() {
    vec3 n = normalize(vN);
    if (!gl_FrontFacing) n = -n;
    oNrm = vec4(n, 1.0);
    vec3 alb = uAlbedo;
    if (uHasTex != 0) {
        vec4 t = texture(uTex, vUVm);
        if (uClip > 0.0 && t.a < uClip) discard;
        alb *= s2l(t.rgb);
    } else if (uClip > 0.0 && uMat3.a < uClip) {
        discard;
    }
    oAlb = vec4(alb, 1.0);
    oMat = uMat;
    oEmi = vec4(uEmit, 1.0);
    oMat2 = uMat2;
    oMat3 = uMat3;
    oMot = (vCur.xy / vCur.w - vPrev.xy / max(vPrev.w, 1e-5)) * 0.5;
    oId = uId;
})";
static const char* kGbDbgFS = R"(#version 330 core
in vec2 vUV; out vec4 o;
uniform sampler2D uN; uniform sampler2D uA; uniform sampler2D uM; uniform sampler2D uD; uniform sampler2D uI;
uniform int uMode; uniform float uNear; uniform float uFar;
void main() {
    vec4 a = texture(uA, vUV);
    if (a.a < 0.5) { o = vec4(0.08, 0.08, 0.1, 1.0); return; }
    vec3 c = vec3(0.0);
    if (uMode == 1) c = texture(uN, vUV).rgb * 0.5 + 0.5;
    else if (uMode == 2) c = a.rgb;
    else if (uMode == 3) c = vec3(0.5 + texture(uM, vUV).rg * 40.0, 0.5);
    else if (uMode == 4) {
        float z = texture(uD, vUV).r * 2.0 - 1.0;
        float lin = 2.0 * uNear * uFar / (uFar + uNear - z * (uFar - uNear));
        c = vec3(1.0 - exp(-lin * 0.05));
    } else {
        float id = texture(uI, vUV).r;
        c = fract(sin(vec3(id * 12.9898, id * 78.233, id * 37.719)) * 43758.5453);
    }
    o = vec4(c, 1.0);
})";

static void GbFreeTargets() {
    GLuint t[9] = {g_gb.nrm, g_gb.alb, g_gb.mot, g_gb.id, g_gb.depth, g_gb.mat, g_gb.emi, g_gb.mat2, g_gb.mat3};
    glDeleteTextures(9, t);
    g_gb.nrm = g_gb.alb = g_gb.mot = g_gb.id = g_gb.depth = g_gb.mat = g_gb.emi = g_gb.mat2 = g_gb.mat3 = 0;
    if (g_gb.fbo) { p_glDeleteFramebuffers(1, &g_gb.fbo); g_gb.fbo = 0; }
    g_gb.havePrev = false;
}

static GLuint GbTex(int w, int h, int internalFmt, int fmt) {
    GLuint t = 0;
    glGenTextures(1, &t);
    glBindTexture(GL_TEXTURE_2D, t);
    glTexImage2D(GL_TEXTURE_2D, 0, internalFmt, w, h, 0, fmt, GL_FLOAT, nullptr);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, 0x2600 /*NEAREST*/);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, 0x2600);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, 0x812F /*CLAMP_TO_EDGE*/);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, 0x812F);
    return t;
}

// (Re)creates the targets at w x h. False when the framebuffer is incomplete (the G-buffer then stays off).
static bool GbEnsureLocked(int w, int h) {
    if (!g_gb.prog) {
        g_gb.prog = Link(kGbVS, kGbFS);
        g_gb.dbgProg = Link(kFullVS, kGbDbgFS);
        if (!g_gb.prog || !g_gb.dbgProg) { OutputDebugStringA("[GBUFFER] shader compile / link failed\n"); fputs("[GBUFFER] shader compile / link failed\n", stderr); return false; }
    }
    if (g_gb.fbo && g_gb.w == w && g_gb.h == h) return true;
    GbFreeTargets();
    g_gb.w = w; g_gb.h = h;
    g_gb.nrm = GbTex(w, h, 0x881A /*RGBA16F*/, GL_RGBA);
    g_gb.alb = GbTex(w, h, 0x881A /*RGBA16F: linear albedo*/, GL_RGBA);
    g_gb.mot = GbTex(w, h, 0x822F /*RG16F*/, 0x8227 /*RG*/);
    g_gb.id = GbTex(w, h, 0x822E /*R32F*/, 0x1903 /*RED*/);
    g_gb.depth = GbTex(w, h, GL_DEPTH_COMPONENT24, 0x1902 /*DEPTH_COMPONENT*/);
    g_gb.mat = GbTex(w, h, 0x881A /*RGBA16F*/, GL_RGBA);
    g_gb.emi = GbTex(w, h, 0x881A /*RGBA16F*/, GL_RGBA);
    g_gb.mat2 = GbTex(w, h, 0x881A /*RGBA16F*/, GL_RGBA);
    g_gb.mat3 = GbTex(w, h, 0x881A /*RGBA16F*/, GL_RGBA);
    p_glGenFramebuffers(1, &g_gb.fbo);
    p_glBindFramebuffer(GL_FRAMEBUFFER, g_gb.fbo);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, 0x8CE0, GL_TEXTURE_2D, g_gb.nrm, 0);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, 0x8CE1, GL_TEXTURE_2D, g_gb.alb, 0);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, 0x8CE2, GL_TEXTURE_2D, g_gb.mot, 0);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, 0x8CE3, GL_TEXTURE_2D, g_gb.id, 0);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, 0x8CE4, GL_TEXTURE_2D, g_gb.mat, 0);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, 0x8CE5, GL_TEXTURE_2D, g_gb.emi, 0);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, 0x8CE6, GL_TEXTURE_2D, g_gb.mat2, 0);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, 0x8CE7, GL_TEXTURE_2D, g_gb.mat3, 0);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, GL_DEPTH_ATTACHMENT, GL_TEXTURE_2D, g_gb.depth, 0);
    const GLenum bufs[8] = {0x8CE0, 0x8CE1, 0x8CE2, 0x8CE3, 0x8CE4, 0x8CE5, 0x8CE6, 0x8CE7};
    p_glDrawBuffers(8, bufs);
    bool ok = p_glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE;
    if (!ok) { OutputDebugStringA("[GBUFFER] framebuffer incomplete\n"); fputs("[GBUFFER] framebuffer incomplete\n", stderr); GbFreeTargets(); }
    return ok;
}

// the first digit of %TEMP%\HENGINE\<name> (0 when the file is missing)
static int GbReadSwitch(const char* name) {
    std::string path;
#ifdef _WIN32
    char tmp[MAX_PATH + 1] = {};
    if (GetTempPathA(MAX_PATH, tmp)) path = std::string(tmp) + "HENGINE\\" + name;
    FILE* f = nullptr;
    if (!path.empty()) fopen_s(&f, path.c_str(), "r");
#else
    const char* tmpd = std::getenv("TMPDIR");
    path = std::string(tmpd ? tmpd : "/tmp") + "/HENGINE/" + name;
    FILE* f = std::fopen(path.c_str(), "r");
#endif
    int mode = -1;   // -1 = missing / unreadable
    if (f) { int c = std::fgetc(f); if (c >= '0' && c <= '9') mode = c - '0'; std::fclose(f); }
    return mode;
}

static void GbPollSwitches() {
    auto now = std::chrono::steady_clock::now();
    if (now - g_gb.polled < std::chrono::seconds(1)) return;
    g_gb.polled = now;
    int d = GbReadSwitch("gbuffer_debug.txt");
    g_gb.debug = (d >= 0 && d <= 5) ? d : 0;
    g_gb.rt = GbReadSwitch("realtime.txt") != 0;   // default on; only an explicit 0 disables it
}

// Geometry pass: the ground and every drawn entity into the G-buffer. Restores framebuffer, viewport and the raster state afterwards.
static void GbRenderGeometryLocked(const M4& vpm, int w, int h) {
    Viewport& vp = g_vp;
    GLint oldFbo = 0, oldVp[4] = {0, 0, 0, 0};
    glGetIntegerv(0x8CA6 /*GL_FRAMEBUFFER_BINDING*/, &oldFbo);
    glGetIntegerv(0x0BA2 /*GL_VIEWPORT*/, oldVp);

    p_glBindFramebuffer(GL_FRAMEBUFFER, g_gb.fbo);
    glViewport(0, 0, w, h);
    glDisable(GL_SCISSOR_TEST);
    glDisable(GL_BLEND);
    glEnable(GL_DEPTH_TEST);
    glDepthFunc(GL_LEQUAL);
    glDepthMask(GL_TRUE);
    glClearColor(0, 0, 0, 0);
    glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT);
    GLuint P = g_gb.prog;
    p_glUseProgram(P);
    M4 prevVP = g_gb.havePrev ? g_gb.prevVP : vpm;
    p_glUniformMatrix4fv(p_glGetUniformLocation(P, "uVP"), 1, GL_FALSE, vpm.m);
    p_glUniformMatrix4fv(p_glGetUniformLocation(P, "uPrevVP"), 1, GL_FALSE, prevVP.m);
    GLint uModel = p_glGetUniformLocation(P, "uModel"), uPrevModel = p_glGetUniformLocation(P, "uPrevModel");
    GLint uAlb = p_glGetUniformLocation(P, "uAlbedo"), uId = p_glGetUniformLocation(P, "uId");
    GLint uTexL = p_glGetUniformLocation(P, "uTex"), uHasTexL = p_glGetUniformLocation(P, "uHasTex");
    p_glUniform1i(uTexL, 0);
    GLint uMatL = p_glGetUniformLocation(P, "uMat"), uEmitL = p_glGetUniformLocation(P, "uEmit");
    GLint uMat2L = p_glGetUniformLocation(P, "uMat2"), uMat3L = p_glGetUniformLocation(P, "uMat3");
    GLint uClipL = p_glGetUniformLocation(P, "uClip");
    M4 id = Identity();

    // the ground plane (id 0): off, like the Shaded look (the tracers have none either); the sky shows below the horizon
    if (false) {
        p_glUniformMatrix4fv(uModel, 1, GL_FALSE, id.m);
        p_glUniformMatrix4fv(uPrevModel, 1, GL_FALSE, id.m);
        const float groundCol[3] = {0.58f, 0.55f, 0.50f};
        p_glUniform3fv(uAlb, 1, groundCol);
        p_glUniform1i(uHasTexL, 0);
        {
            const float gm[4] = {0.0f, 0.85f, 0.0f, 1.45f}, ge[3] = {0, 0, 0};
            const float gm2[4] = {0, 0.5f, 0, 0}, gm3[4] = {0, 0.1f, 0, 1};
            p_glUniform4fv(uMatL, 1, gm); p_glUniform3fv(uEmitL, 1, ge);
            p_glUniform4fv(uMat2L, 1, gm2); p_glUniform4fv(uMat3L, 1, gm3);
            p_glUniform1f(uClipL, 0.0f);
        }
        p_glUniform1f(uId, 0.0f);
        glEnable(GL_POLYGON_OFFSET_FILL);
        glPolygonOffset(1, 1);
        p_glBindVertexArray(g_gl.groundVao);
        glDrawArrays(GL_TRIANGLES, 0, 6);
        glDisable(GL_POLYGON_OFFSET_FILL);
    }
    std::map<std::string, M4> nowModel;
    float idx = 0;
    for (auto& e : vp.entities) {
        idx += 1.0f;
        if (e.isCamera || e.hidden || !e.vao || e.gpuVerts <= 0) continue;
        if (e.renderHidden && !IsLightEntity(e)) continue;
        if (IsLightEntity(e) && LightIconsReady(e)) continue;
        M4 model = e.Model();
        auto it = g_gb.prevModel.find(e.id);
        const M4& prev = (g_gb.havePrev && it != g_gb.prevModel.end()) ? it->second : model;
        p_glUniformMatrix4fv(uModel, 1, GL_FALSE, model.m);
        p_glUniformMatrix4fv(uPrevModel, 1, GL_FALSE, prev.m);
        {
            // the same albedo the progressive path uses: the material's base colour (linear) x its image texture, else the entity colour
            float a3[3] = {aetheris::srgb2lin(e.color[0]), aetheris::srgb2lin(e.color[1]), aetheris::srgb2lin(e.color[2])};
            GLuint texId = 0;
            p_glActiveTexture(0x84C0);
            auto mit = g_ptMats.find(e.id);
            if (mit != g_ptMats.end() && mit->second.set && e.matState == Entity::MatOk) {
                a3[0] = mit->second.m.base.x; a3[1] = mit->second.m.base.y; a3[2] = mit->second.m.base.z;
                int slot = mit->second.texSlot;
                if (slot >= 0 && slot < 4) {
                    auto& t = e.tex[slot];
                    if (t.pending) {   // upload the image now (same as BindEntityTexturesLocked)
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
                        } else if (t.id) { glDeleteTextures(1, &t.id); t.id = 0; }
                        std::vector<unsigned char>().swap(t.px);
                    }
                    texId = t.id;
                }
            }
            float mt[4] = {0.0f, 0.55f, 0.0f, 1.45f}, em[3] = {0, 0, 0};
            float m2[4] = {0, 0.5f, 0, 0}, m3[4] = {0, 0.1f, 0, 1}; // m2 = sheen, lustre, micro, sss; m3 = coat, coatRough, aniso, alpha
            float clip = 0.0f;
            if (mit != g_ptMats.end() && mit->second.set && e.matState == Entity::MatOk) {
                const auto& pm = mit->second.m;
                mt[0] = pm.metal; mt[1] = pm.rough; mt[2] = pm.transmission; mt[3] = pm.ior;
                em[0] = pm.emit.x; em[1] = pm.emit.y; em[2] = pm.emit.z;
                m2[0] = pm.sheen; m2[1] = pm.lustre; m2[2] = pm.micro; m2[3] = pm.sss;
                m3[0] = pm.coat; m3[1] = pm.coatRough; m3[2] = pm.aniso; m3[3] = pm.alpha;
                clip = pm.clip;
            }
            if (e.emissive) { em[0] = a3[0] * 4.0f; em[1] = a3[1] * 4.0f; em[2] = a3[2] * 4.0f; a3[0] = a3[1] = a3[2] = 0.0f; }   // glowing objects
            p_glUniform4fv(uMatL, 1, mt);
            p_glUniform3fv(uEmitL, 1, em);
            p_glUniform4fv(uMat2L, 1, m2);
            p_glUniform4fv(uMat3L, 1, m3);
            p_glUniform1f(uClipL, clip);
            p_glUniform3fv(uAlb, 1, a3);
            p_glUniform1i(uHasTexL, texId ? 1 : 0);
            if (texId) { p_glActiveTexture(0x84C0); glBindTexture(GL_TEXTURE_2D, texId); }
        }
        p_glUniform1f(uId, idx);
        p_glBindVertexArray(e.vao);
        glDrawArrays(GL_TRIANGLES, 0, e.gpuVerts);
        nowModel[e.id] = model;
    }
    g_gb.prevModel = std::move(nowModel);
    g_gb.prevVP = vpm;
    g_gb.havePrev = true;

    p_glBindFramebuffer(GL_FRAMEBUFFER, (GLuint)oldFbo);
    glViewport(oldVp[0], oldVp[1], oldVp[2], oldVp[3]);
    glEnable(GL_SCISSOR_TEST);
    glEnable(GL_BLEND);
    glEnable(GL_DEPTH_TEST);
    glDepthMask(GL_TRUE);
    p_glUseProgram(g_gl.prog);
}

// Called by the Rendered branch before the tracer. Renders the G-buffer when the debug view or realtime tracing needs it and, for the
// debug view, draws the chosen channel instead of the traced image. Returns true when the debug view was drawn (the tracer is skipped).
static bool DrawGBufferDebugLocked(const M4& vpm) {
    GbPollSwitches();
    g_gb.ready = false;
    g_gb.rtOn = g_gb.rt && g_currentRenderEngine == 0 && AeGpuLocked();
    if (g_gb.wasRtOn && !g_gb.rtOn) StopPTViewLocked();   // leaving realtime: the progressive job starts fresh
    g_gb.wasRtOn = g_gb.rtOn;
    if (g_gb.debug == 0 && !g_gb.rtOn) { if (g_gb.fbo) GbFreeTargets(); return false; }
    Viewport& vp = g_vp;
    int w = std::max(8, (int)(vp.width * g_ptScale)), h = std::max(8, (int)(vp.height * g_ptScale));
    if (!GbEnsureLocked(w, h)) { g_gb.rtOn = false; return false; }
    GbRenderGeometryLocked(vpm, w, h);
    g_gb.ready = true;
    if (g_gb.debug == 0) return false;

    // ── debug view: the chosen channel over the viewport ──
    glDisable(GL_DEPTH_TEST);
    glDisable(GL_BLEND);
    GLuint D = g_gb.dbgProg;
    p_glUseProgram(D);
    const GLuint texs[5] = {g_gb.nrm, g_gb.alb, g_gb.mot, g_gb.depth, g_gb.id};
    const char* names[5] = {"uN", "uA", "uM", "uD", "uI"};
    for (int i = 0; i < 5; ++i) {
        p_glActiveTexture(0x84C0 + i);
        glBindTexture(GL_TEXTURE_2D, texs[i]);
        p_glUniform1i(p_glGetUniformLocation(D, names[i]), i);
    }
    p_glUniform1i(p_glGetUniformLocation(D, "uMode"), g_gb.debug);
    p_glUniform1f(p_glGetUniformLocation(D, "uNear"), vp.NearClip());
    p_glUniform1f(p_glGetUniformLocation(D, "uFar"), vp.FarClip());
    p_glBindVertexArray(g_gl.bgVao);
    glDrawArrays(GL_TRIANGLES, 0, 3);
    for (int i = 4; i >= 0; --i) { p_glActiveTexture(0x84C0 + i); glBindTexture(GL_TEXTURE_2D, 0); }
    glEnable(GL_DEPTH_TEST);
    glEnable(GL_BLEND);
    p_glUseProgram(g_gl.prog);
    return true;
}

// Realtime tracing for one frame (called from DrawPTLocked on the GPU device). False when realtime is off / not possible this frame:
// the caller then runs the progressive path. On true, `tex` is the shaded image to composite.
static bool DrawPTRealtimeLocked(uint64_t ss, uint64_t cs, int w, int h, GLuint& tex) {
    if (!g_gb.rtOn || !g_gb.ready || g_gb.w != w || g_gb.h != h) return false;
    Viewport& vp = g_vp;
    g_ptView.reset(); g_gpuPreview.reset();
    bool sceneChanged = ss != g_ptSceneSig || !g_ptScene;
    if (sceneChanged) {
        ++g_ptStat.rebuilds;
        { PTTimer tm(g_ptStat, PTStat::Scene); g_ptScene = BuildPTSceneLocked(); }
        { PTTimer tm(g_ptStat, PTStat::Env); SetPTLightingLocked(*g_ptScene); }
        g_ptSceneSig = ss;
    }
    bool newJob = !g_gpuView || g_gpuView->Width() != w || g_gpuView->Height() != h;
    {
        PTTimer tm(g_ptStat, PTStat::Create);
        if (newJob) g_gpuView = std::make_unique<aetheris::gpu::GpuJob>(g_ptScene, PTCamera((float)w / h), w, h, 2, 1 << 30);
        else if (sceneChanged) g_gpuView->SetScene(g_ptScene);   // keeps the temporal history
    }
    g_ptCamSig = cs;
    g_gpuView->SetCamera(PTCamera((float)w / h));

    aetheris::gpu::GBufferInputs gi;
    gi.nrm = g_gb.nrm; gi.alb = g_gb.alb; gi.mot = g_gb.mot; gi.depth = g_gb.depth; gi.id = g_gb.id; gi.mat = g_gb.mat; gi.emi = g_gb.emi; gi.mat2 = g_gb.mat2; gi.mat3 = g_gb.mat3;
    gi.nearZ = vp.NearClip(); gi.farZ = vp.FarClip();
    { PTTimer tm(g_ptStat, PTStat::Trace); g_gpuView->StepRealtime(gi, g_gb.tile, (int)(g_gb.frame++ % (unsigned)(g_gb.tile * g_gb.tile)), 1); }

    // keep the GPU time near the target (~16 ms): trace fewer pixels per frame when it runs long, more when there is room
    // (tile t traces 1/t^2 of the pixels, so going from t to t-1 multiplies the cost by t^2 / (t-1)^2)
    double ms = g_gpuView->RtMs();
    int t = g_gb.tile;
    if (ms > 14.0 && t < 8) g_gb.tile = t + 1;
    else if (t > 1 && ms * (double)(t * t) / (double)((t - 1) * (t - 1)) < 11.0) g_gb.tile = t - 1;

    tex = g_gpuView->DisplayTexture();
    return true;
}
