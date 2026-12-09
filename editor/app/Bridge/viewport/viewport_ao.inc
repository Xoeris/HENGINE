// Screen-space ambient occlusion for the Shaded look (included by hengine_viewport.cpp, after viewport_gbuffer.inc).
//
// The sky's ambient light reaches every surface as if nothing stood around it, so creases, the underside of a roof and the place where one
// object meets another stayed as bright as open walls. This pass darkens the AMBIENT light (and the sky reflection) where geometry nearby
// blocks the sky, the way Blender's Eevee does with Ambient Occlusion:
//   1. a light pre-pass draws every opaque object into a world-normal + depth target (this file's own, two attachments - not the heavy
//      8-target G-buffer of the realtime tracer),
//   2. a fullscreen pass samples a cosine-weighted hemisphere around each pixel (16 samples, rotated per pixel) in world space against that
//      depth and writes how open the pixel is,
//   3. a depth-aware 5x5 blur removes the sampling pattern,
//   4. the result sits on texture unit 8; hzShadeM (kLitGLSL) multiplies it into hzAmbOcc.
// The sun's direct light and its shadow map are untouched. The radius follows the distance (6 % of it, 0.15 .. 6 m), so it reads the same
// close up and far away.
// Switch: %TEMP%\HENGINE\ao.txt containing 0 turns it off (re-read once a second; on by default). Perspective view only (the
// 4-view layout and the X-Ray look skip it).

struct AoGL {
    int w = 0, h = 0;
    GLuint fbo = 0, nrm = 0, dep = 0;       // the pre-pass: world normal (RGBA16F) + depth
    GLuint aoFbo[2] = {0, 0}, ao[2] = {0, 0};   // the raw occlusion and the blurred one (R8)
    GLuint progG = 0, progAO = 0, progBlur = 0;
    bool failed = false;
};
static AoGL g_ao;

static const char* kAoGeoVS = R"(#version 330 core
layout(location = 0) in vec3 aPos; layout(location = 1) in vec3 aNrm;
uniform mat4 uVP; uniform mat4 uModel;
out vec3 vN;
void main() { vN = mat3(uModel) * aNrm; gl_Position = uVP * (uModel * vec4(aPos, 1.0)); })";
static const char* kAoGeoFS = R"(#version 330 core
in vec3 vN; out vec4 o;
void main() { vec3 n = normalize(vN); if (!gl_FrontFacing) n = -n; o = vec4(n, 1.0); })";

static const char* kAoFS = R"(#version 330 core
in vec2 vUV; out vec4 o;
uniform sampler2D uNrm; uniform sampler2D uDep;
uniform mat4 uVP; uniform vec3 uEye; uniform vec3 uCamR; uniform vec3 uCamU; uniform vec3 uCamF;
uniform float uTanHalf; uniform float uAspect; uniform float uNear; uniform float uFar; uniform float uStrength;
float linZ(float d) { float z = d * 2.0 - 1.0; return 2.0 * uNear * uFar / (uFar + uNear - z * (uFar - uNear)); }   // view-space depth along the view direction
float ign(vec2 p) { return fract(52.9829189 * fract(dot(p, vec2(0.06711056, 0.00583715)))); }
void main() {
    ivec2 ip = ivec2(gl_FragCoord.xy);
    float d = texelFetch(uDep, ip, 0).r;
    if (d >= 0.99999) { o = vec4(1.0); return; }          // the sky: open
    float lin = linZ(d);
    vec2 nd = vUV * 2.0 - 1.0;
    vec3 ray = uCamF + uCamR * (nd.x * uTanHalf * uAspect) + uCamU * (nd.y * uTanHalf);   // dot(ray, uCamF) = 1, so P = eye + ray * depth
    vec3 P = uEye + ray * lin;
    vec3 N = normalize(texelFetch(uNrm, ip, 0).xyz);
    float R = clamp(lin * 0.06, 0.15, 6.0);
    vec3 T = normalize(abs(N.y) < 0.99 ? cross(N, vec3(0.0, 1.0, 0.0)) : cross(N, vec3(1.0, 0.0, 0.0)));
    vec3 B = cross(N, T);
    float rot = ign(gl_FragCoord.xy) * 6.2831853;
    ivec2 sz = textureSize(uDep, 0);
    float occ = 0.0;
    const int NS = 16;
    for (int i = 0; i < NS; i++) {
        float fi = (float(i) + 0.5) / float(NS);
        float a = rot + float(i) * 2.399963;                                   // golden-angle spiral, rotated per pixel
        float r = sqrt(fi);
        vec3 h = vec3(cos(a) * r, sin(a) * r, sqrt(max(1.0 - fi, 0.0)));       // cosine-weighted hemisphere around N
        float sc = mix(0.1, 1.0, fi * fi);                                      // more samples close to the surface
        vec3 Sp = P + (T * h.x + B * h.y + N * h.z) * (R * sc);
        vec4 c = uVP * vec4(Sp, 1.0);
        if (c.w <= 0.0) continue;
        vec2 uv = c.xy / c.w * 0.5 + 0.5;
        if (uv.x < 0.0 || uv.y < 0.0 || uv.x > 1.0 || uv.y > 1.0) continue;
        float sd = texelFetch(uDep, ivec2(uv * vec2(sz)), 0).r;
        if (sd >= 0.99999) continue;
        float sceneLin = linZ(sd);
        float sampLin = dot(Sp - uEye, uCamF);
        float bias = 0.02 * R + 0.003 * lin;
        if (sampLin - sceneLin > bias) occ += smoothstep(0.0, 1.0, R / max(abs(lin - sceneLin), 1e-3));   // something stands in front of the sample
    }
    float ao = 1.0 - uStrength * occ / float(NS);
    o = vec4(clamp(ao, 0.0, 1.0), 0.0, 0.0, 1.0);
})";

static const char* kAoBlurFS = R"(#version 330 core
in vec2 vUV; out vec4 o;
uniform sampler2D uAO; uniform sampler2D uDep; uniform float uNear; uniform float uFar;
float linZ(float d) { float z = d * 2.0 - 1.0; return 2.0 * uNear * uFar / (uFar + uNear - z * (uFar - uNear)); }
void main() {
    ivec2 ip = ivec2(gl_FragCoord.xy);
    ivec2 sz = textureSize(uAO, 0);
    float c = linZ(texelFetch(uDep, ip, 0).r);
    float sum = 0.0, wsum = 0.0;
    for (int y = -2; y <= 2; y++)
        for (int x = -2; x <= 2; x++) {
            ivec2 q = clamp(ip + ivec2(x, y), ivec2(0), sz - ivec2(1));
            float l = linZ(texelFetch(uDep, q, 0).r);
            float w = abs(l - c) < 0.04 * c + 0.02 ? 1.0 : 0.0;                 // do not blur across depth edges
            sum += texelFetch(uAO, q, 0).r * w; wsum += w;
        }
    o = vec4(wsum > 0.0 ? sum / wsum : 1.0, 0.0, 0.0, 1.0);
})";

static void AoFreeTargets() {
    GLuint t[4] = {g_ao.nrm, g_ao.dep, g_ao.ao[0], g_ao.ao[1]};
    glDeleteTextures(4, t);
    g_ao.nrm = g_ao.dep = g_ao.ao[0] = g_ao.ao[1] = 0;
    if (g_ao.fbo) { p_glDeleteFramebuffers(1, &g_ao.fbo); g_ao.fbo = 0; }
    for (int i = 0; i < 2; ++i) if (g_ao.aoFbo[i]) { p_glDeleteFramebuffers(1, &g_ao.aoFbo[i]); g_ao.aoFbo[i] = 0; }
}

static bool AoEnsureLocked(int w, int h) {
    if (!g_ao.progG) {
        g_ao.progG = Link(kAoGeoVS, kAoGeoFS);
        g_ao.progAO = Link(kFullVS, kAoFS);
        g_ao.progBlur = Link(kFullVS, kAoBlurFS);
        if (!g_ao.progG || !g_ao.progAO || !g_ao.progBlur) { fputs("[AO] shader compile / link failed - ambient occlusion is off\n", stderr); g_ao.failed = true; return false; }
    }
    if (g_ao.fbo && g_ao.w == w && g_ao.h == h) return true;
    AoFreeTargets();
    g_ao.w = w; g_ao.h = h;
    g_ao.nrm = GbTex(w, h, 0x881A /*RGBA16F*/, GL_RGBA);
    g_ao.dep = GbTex(w, h, GL_DEPTH_COMPONENT24, 0x1902 /*DEPTH_COMPONENT*/);
    g_ao.ao[0] = GbTex(w, h, 0x8229 /*R8*/, 0x1903 /*RED*/);
    g_ao.ao[1] = GbTex(w, h, 0x8229, 0x1903);
    p_glGenFramebuffers(1, &g_ao.fbo);
    p_glBindFramebuffer(GL_FRAMEBUFFER, g_ao.fbo);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, 0x8CE0, GL_TEXTURE_2D, g_ao.nrm, 0);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, GL_DEPTH_ATTACHMENT, GL_TEXTURE_2D, g_ao.dep, 0);
    const GLenum one[1] = {0x8CE0};
    p_glDrawBuffers(1, one);
    bool ok = p_glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE;
    for (int i = 0; i < 2 && ok; ++i) {
        p_glGenFramebuffers(1, &g_ao.aoFbo[i]);
        p_glBindFramebuffer(GL_FRAMEBUFFER, g_ao.aoFbo[i]);
        p_glFramebufferTexture2D(GL_FRAMEBUFFER, 0x8CE0, GL_TEXTURE_2D, g_ao.ao[i], 0);
        p_glDrawBuffers(1, one);
        ok = p_glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE;
    }
    if (!ok) { fputs("[AO] framebuffer incomplete - ambient occlusion is off\n", stderr); AoFreeTargets(); g_ao.failed = true; }
    return ok;
}

// Renders the occlusion for this frame and leaves it on texture unit 8. False (and nothing bound) when it is off or cannot run.
static bool ComputeAmbientOcclusionLocked(const M4& vpm, int w, int h) {
    static std::chrono::steady_clock::time_point polled{};
    static bool enabled = true;
    auto now = std::chrono::steady_clock::now();
    if (now - polled > std::chrono::seconds(1)) { polled = now; enabled = GbReadSwitch("ao.txt") != 0; }
    if (!enabled || g_ao.failed || w < 16 || h < 16) return false;
    if (!AoEnsureLocked(w, h)) return false;
    Viewport& vp = g_vp;

    GLint oldFbo = 0, oldVp[4] = {0, 0, 0, 0};
    glGetIntegerv(0x8CA6 /*GL_FRAMEBUFFER_BINDING*/, &oldFbo);
    glGetIntegerv(0x0BA2 /*GL_VIEWPORT*/, oldVp);
    const GLboolean wasScissor = glIsEnabled(GL_SCISSOR_TEST), wasBlend = glIsEnabled(GL_BLEND), wasDepth = glIsEnabled(GL_DEPTH_TEST);

    glDisable(GL_SCISSOR_TEST);
    glDisable(GL_BLEND);
    glViewport(0, 0, w, h);

    // 1. every opaque object: world normal + depth
    p_glBindFramebuffer(GL_FRAMEBUFFER, g_ao.fbo);
    glEnable(GL_DEPTH_TEST);
    glDepthFunc(GL_LEQUAL);
    glDepthMask(GL_TRUE);
    glClearColor(0, 0, 0, 0);
    glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT);
    p_glUseProgram(g_ao.progG);
    p_glUniformMatrix4fv(p_glGetUniformLocation(g_ao.progG, "uVP"), 1, GL_FALSE, vpm.m);
    GLint uModel = p_glGetUniformLocation(g_ao.progG, "uModel");
    for (auto& e : vp.entities) {   // the same objects the opaque pass of the scene draws
        if (e.isCamera || e.hidden || !e.vao || e.gpuVerts <= 0) continue;
        if (IsLightEntity(e) && LightIconsReady(e)) continue;
        if (e.color[3] < 1.0f) continue;
        M4 model = e.Model();
        p_glUniformMatrix4fv(uModel, 1, GL_FALSE, model.m);
        p_glBindVertexArray(e.vao);
        glDrawArrays(GL_TRIANGLES, 0, e.gpuVerts);
    }

    // 2. the occlusion
    V3 r, u, f;
    vp.CameraBasis(r, u, f);
    V3 eye = vp.Eye();
    glDisable(GL_DEPTH_TEST);
    p_glBindFramebuffer(GL_FRAMEBUFFER, g_ao.aoFbo[0]);
    p_glUseProgram(g_ao.progAO);
    p_glActiveTexture(0x84C0); glBindTexture(GL_TEXTURE_2D, g_ao.nrm);
    p_glActiveTexture(0x84C1); glBindTexture(GL_TEXTURE_2D, g_ao.dep);
    p_glUniform1i(p_glGetUniformLocation(g_ao.progAO, "uNrm"), 0);
    p_glUniform1i(p_glGetUniformLocation(g_ao.progAO, "uDep"), 1);
    p_glUniformMatrix4fv(p_glGetUniformLocation(g_ao.progAO, "uVP"), 1, GL_FALSE, vpm.m);
    p_glUniform3fv(p_glGetUniformLocation(g_ao.progAO, "uEye"), 1, &eye.x);
    p_glUniform3fv(p_glGetUniformLocation(g_ao.progAO, "uCamR"), 1, &r.x);
    p_glUniform3fv(p_glGetUniformLocation(g_ao.progAO, "uCamU"), 1, &u.x);
    p_glUniform3fv(p_glGetUniformLocation(g_ao.progAO, "uCamF"), 1, &f.x);
    p_glUniform1f(p_glGetUniformLocation(g_ao.progAO, "uTanHalf"), std::tan(vp.fov * kDeg * 0.5f));
    p_glUniform1f(p_glGetUniformLocation(g_ao.progAO, "uAspect"), (float)w / (float)h);
    p_glUniform1f(p_glGetUniformLocation(g_ao.progAO, "uNear"), vp.NearClip());
    p_glUniform1f(p_glGetUniformLocation(g_ao.progAO, "uFar"), vp.FarClip());
    p_glUniform1f(p_glGetUniformLocation(g_ao.progAO, "uStrength"), 1.0f);
    p_glBindVertexArray(g_gl.bgVao);
    glDrawArrays(GL_TRIANGLES, 0, 3);

    // 3. the depth-aware blur
    p_glBindFramebuffer(GL_FRAMEBUFFER, g_ao.aoFbo[1]);
    p_glUseProgram(g_ao.progBlur);
    p_glActiveTexture(0x84C0); glBindTexture(GL_TEXTURE_2D, g_ao.ao[0]);
    p_glActiveTexture(0x84C1); glBindTexture(GL_TEXTURE_2D, g_ao.dep);
    p_glUniform1i(p_glGetUniformLocation(g_ao.progBlur, "uAO"), 0);
    p_glUniform1i(p_glGetUniformLocation(g_ao.progBlur, "uDep"), 1);
    p_glUniform1f(p_glGetUniformLocation(g_ao.progBlur, "uNear"), vp.NearClip());
    p_glUniform1f(p_glGetUniformLocation(g_ao.progBlur, "uFar"), vp.FarClip());
    glDrawArrays(GL_TRIANGLES, 0, 3);

    // the result for the scene's shaders (unit 8; SetLitUniforms points uAOTex there)
    p_glActiveTexture(0x84C0 + 8); glBindTexture(GL_TEXTURE_2D, g_ao.ao[1]);
    p_glActiveTexture(0x84C1); glBindTexture(GL_TEXTURE_2D, 0);
    p_glActiveTexture(0x84C0); glBindTexture(GL_TEXTURE_2D, 0);

    p_glBindFramebuffer(GL_FRAMEBUFFER, (GLuint)oldFbo);
    glViewport(oldVp[0], oldVp[1], oldVp[2], oldVp[3]);
    if (wasScissor) glEnable(GL_SCISSOR_TEST); else glDisable(GL_SCISSOR_TEST);
    if (wasBlend) glEnable(GL_BLEND); else glDisable(GL_BLEND);
    if (wasDepth) glEnable(GL_DEPTH_TEST); else glDisable(GL_DEPTH_TEST);
    glDepthMask(GL_TRUE);
    p_glUseProgram(g_gl.prog);
    return true;
}
