// Shadows for scene lights (included by hengine_viewport.cpp after viewport_sky.inc).
//
// One depth texture array holds every light's shadow maps: spot / area lights get one perspective map, sun
// lights one orthographic map around the view target, point lights six 90-degree faces. The shader picks
// the layer (for point lights by the major axis of light -> fragment) and does 3x3 hardware PCF.

#define GL_TEXTURE_2D_ARRAY_ 0x8C1A
#define GL_TEXTURE7_ 0x84C7

struct LightShadowGL {
    static const int kSize = 1024, kLayers = 12;
    GLuint tex = 0, fbo = 0;
    bool ok = false, tried = false;
    M4 vps[kLayers];
    int base[8];            // first layer per light, -1 = no shadow
    int used = 0;
};
static LightShadowGL g_lsh;

static bool EnsureLightShadowsLocked() {
    if (g_lsh.tried) return g_lsh.ok;
    g_lsh.tried = true;
    if (!p_glFramebufferTextureLayer) return false;
    glGenTextures(1, &g_lsh.tex);
    p_glActiveTexture(GL_TEXTURE7_);
    glBindTexture(GL_TEXTURE_2D_ARRAY_, g_lsh.tex);
    p_glTexImage3D(GL_TEXTURE_2D_ARRAY_, 0, GL_DEPTH_COMPONENT24_, LightShadowGL::kSize, LightShadowGL::kSize, LightShadowGL::kLayers,
                   0, GL_DEPTH_COMPONENT, GL_FLOAT, nullptr);
    glTexParameteri(GL_TEXTURE_2D_ARRAY_, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
    glTexParameteri(GL_TEXTURE_2D_ARRAY_, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
    glTexParameteri(GL_TEXTURE_2D_ARRAY_, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
    glTexParameteri(GL_TEXTURE_2D_ARRAY_, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
    glTexParameteri(GL_TEXTURE_2D_ARRAY_, GL_TEXTURE_COMPARE_MODE, GL_COMPARE_REF_TO_TEXTURE);
    glTexParameteri(GL_TEXTURE_2D_ARRAY_, GL_TEXTURE_COMPARE_FUNC, GL_LEQUAL);
    p_glActiveTexture(GL_TEXTURE0);
    p_glGenFramebuffers(1, &g_lsh.fbo);
    p_glBindFramebuffer(GL_FRAMEBUFFER, g_lsh.fbo);
    p_glFramebufferTextureLayer(GL_FRAMEBUFFER, GL_DEPTH_ATTACHMENT, g_lsh.tex, 0, 0);
    glDrawBuffer(GL_NONE);
    glReadBuffer(GL_NONE);
    g_lsh.ok = p_glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE;
    p_glBindFramebuffer(GL_FRAMEBUFFER, 0);
    return g_lsh.ok;
}

// Render the shadow maps for g_lights (call after GatherLightsLocked). Leaves the framebuffer for the caller.
static void RenderLightShadowsLocked(Viewport& vp) {
    for (int& b : g_lsh.base) b = -1;
    g_lsh.used = 0;
    if (g_lights.empty() || !g_sky.depthProg || !EnsureLightShadowsLocked()) return;
    const float R = std::clamp(vp.dist * 1.3f, 8.0f, 60.0f);
    for (size_t i = 0; i < g_lights.size() && i < 8; ++i) {
        const GpuLight& L = g_lights[i];
        int type = (int)L.type;
        int need = type == 1 ? 6 : 1;
        if (g_lsh.used + need > LightShadowGL::kLayers) continue;
        int b = g_lsh.base[i] = g_lsh.used;
        g_lsh.used += need;
        auto upFor = [](V3 d) { return std::fabs(d.y) > 0.95f ? v3(0, 0, 1) : v3(0, 1, 0); };
        if (type == 1) {
            static const V3 ax[6] = {{1, 0, 0}, {-1, 0, 0}, {0, 1, 0}, {0, -1, 0}, {0, 0, 1}, {0, 0, -1}};
            M4 P = Perspective(95.0f, 1.0f, 0.05f, 200.0f);
            for (int k = 0; k < 6; ++k) g_lsh.vps[b + k] = Mul(P, LookAt(L.pos, L.pos + ax[k], upFor(ax[k])));
        } else if (type == 3) {
            V3 toSun = norm(v3(-L.dir.x, -L.dir.y, -L.dir.z)), c = vp.target;
            g_lsh.vps[b] = Mul(Ortho(-R, R, -R, R, 0.1f, R * 6), LookAt(c + toSun * (R * 3), c, upFor(toSun)));
        } else {   // spot (cone + margin) / area (wide hemisphere-ish frustum)
            float fov = type == 2 ? std::min(2.0f * std::acos(std::clamp(L.cosO, -1.0f, 1.0f)) / kDeg + 8.0f, 170.0f) : 150.0f;
            g_lsh.vps[b] = Mul(Perspective(fov, 1.0f, 0.05f, 200.0f), LookAt(L.pos, L.pos + L.dir, upFor(L.dir)));
        }
    }
    p_glBindFramebuffer(GL_FRAMEBUFFER, g_lsh.fbo);
    glViewport(0, 0, LightShadowGL::kSize, LightShadowGL::kSize);
    glDisable(GL_MULTISAMPLE);
    glEnable(GL_DEPTH_TEST);
    glDepthMask(GL_TRUE);
    glDisable(GL_BLEND);
    p_glUseProgram(g_sky.depthProg);
    glEnable(GL_POLYGON_OFFSET_FILL);
    glPolygonOffset(2.0f, 4.0f);
    for (int layer = 0; layer < g_lsh.used; ++layer) {
        p_glFramebufferTextureLayer(GL_FRAMEBUFFER, GL_DEPTH_ATTACHMENT, g_lsh.tex, 0, layer);
        glClear(GL_DEPTH_BUFFER_BIT);
        for (auto& e : vp.entities) {
            if (e.hidden || !e.vao || e.gpuVerts <= 0 || e.emissive || e.isCamera || e.lightType != 0) continue;
            M4 mvp = Mul(g_lsh.vps[layer], e.Model());
            p_glUniformMatrix4fv(g_sky.dMVP, 1, GL_FALSE, mvp.m);
            p_glBindVertexArray(e.vao);
            glDrawArrays(GL_TRIANGLES, 0, e.gpuVerts);
        }
    }
    glDisable(GL_POLYGON_OFFSET_FILL);
    p_glActiveTexture(GL_TEXTURE7_);
    glBindTexture(GL_TEXTURE_2D_ARRAY_, g_lsh.tex);
    p_glActiveTexture(GL_TEXTURE0);
}

static void SetLightShadowUniforms(GLuint prog) {
    auto loc = [&](const char* n) { return p_glGetUniformLocation(prog, n); };
    p_glUniform1i(loc("uLShadow"), 7);
    int base[8];
    for (int i = 0; i < 8; ++i) base[i] = g_lsh.ok ? g_lsh.base[i] : -1;
    p_glUniform1iv(loc("uLSh"), 8, base);
    if (g_lsh.used > 0) p_glUniformMatrix4fv(loc("uLVPs"), g_lsh.used, GL_FALSE, g_lsh.vps[0].m);
}
