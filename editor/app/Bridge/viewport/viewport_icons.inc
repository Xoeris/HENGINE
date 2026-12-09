// Light icons + hidden entities (included by hengine_viewport.cpp).
//
// Lights are drawn as screen-facing icons (the editor rasterizes resources/svg/xoeris_light_*.svg and sends
// RGBA with SetLightIcon) instead of their small emissive spheres; the sphere mesh stays for picking.
// SetEntityHidden hides any entity (the editor's "delete" of the built-in camera / sun, undoable).

struct LightIcon { std::vector<unsigned char> rgba; int w = 0, h = 0; GLuint tex = 0; bool dirty = false; };
static uint32_t g_lightIconRev = 0;   // bumped by SetLightIcon: the HENGINE renderer re-uploads icons when it changes
static LightIcon g_lightIcons[24];   // + 10..13 VFX: lightning, fire, water, wind; 14 the Wind object   // 0 scene sun (LightNode), 1 point, 2 spot, 3 sun, 4 area, 5 sky (SkyNode), 6 rain, 7 snow, 8 lightning, 9 fog (weather)
static GLuint g_iconProg = 0, g_iconVao = 0, g_iconVbo = 0;
static GLint g_iconMVP = -1, g_iconTex = -1, g_iconCol = -1;

static const char* kIconVS = R"(#version 330 core
layout(location=0) in vec3 aPos;
layout(location=1) in vec2 aUV;
uniform mat4 uMVP;
out vec2 vUV;
void main() { vUV = aUV; gl_Position = uMVP * vec4(aPos, 1.0); })";
static const char* kIconFS = R"(#version 330 core
in vec2 vUV; uniform sampler2D uTex; uniform vec4 uCol; out vec4 o;
void main() { vec4 t = texture(uTex, vUV); o = vec4(uCol.rgb * t.rgb, t.a * uCol.a); if (o.a < 0.01) discard; })";

static int LightIconKind(const Entity& e) { if (e.vfxKind) return e.vfxKind >= 5 ? 14 + e.vfxKind : 9 + std::clamp(e.vfxKind, 1, 4);   // 5..7 = World tiles: icons 19..21
    return e.id == "LightNode" ? 0 : e.id == "SkyNode" ? 5 : e.id == "RainNode" ? 6 : e.id == "SnowNode" ? 7 : e.id == "LightningNode" ? 8 : e.id == "FogNode" ? 9 : e.id == "WindNode" ? 14 : e.id == "MoonNode" ? 15 : e.id == "GravityNode" ? 16 : e.id == "TornadoNode" ? 17 : e.id == "StormNode" ? 18 : e.id == "TimeNode" ? 22 : std::clamp(e.lightType, 1, 4); }
static bool IsLightEntity(const Entity& e) { return e.lightType != 0 || e.vfxKind != 0 || e.id == "LightNode" || e.id == "SkyNode" || e.id == "RainNode" || e.id == "SnowNode" || e.id == "LightningNode" || e.id == "FogNode" || e.id == "WindNode" || e.id == "MoonNode" || e.id == "GravityNode" || e.id == "TornadoNode" || e.id == "StormNode" || e.id == "TimeNode"; }
static bool LightIconsReady(const Entity& e) { const auto& ic = g_lightIcons[LightIconKind(e)]; return ic.w > 0 && ic.h > 0; }

static void DrawLightIconsLocked(const M4& vpm) {
    Viewport& vp = g_vp;
    if (!g_iconProg) {
        g_iconProg = Link(kIconVS, kIconFS);
        if (!g_iconProg) return;
        g_iconMVP = p_glGetUniformLocation(g_iconProg, "uMVP");
        g_iconTex = p_glGetUniformLocation(g_iconProg, "uTex");
        g_iconCol = p_glGetUniformLocation(g_iconProg, "uCol");
        p_glGenVertexArrays(1, &g_iconVao);
        p_glGenBuffers(1, &g_iconVbo);
        p_glBindVertexArray(g_iconVao);
        p_glBindBuffer(GL_ARRAY_BUFFER, g_iconVbo);
        p_glVertexAttribPointer(0, 3, GL_FLOAT, GL_FALSE, 5 * sizeof(float), (void*)0);
        p_glEnableVertexAttribArray(0);
        p_glVertexAttribPointer(1, 2, GL_FLOAT, GL_FALSE, 5 * sizeof(float), (void*)(3 * sizeof(float)));
        p_glEnableVertexAttribArray(1);
    }
    for (auto& ic : g_lightIcons) {
        if (!ic.dirty) continue;
        if (!ic.tex) glGenTextures(1, &ic.tex);
        glBindTexture(GL_TEXTURE_2D, ic.tex);
        glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, ic.w, ic.h, 0, GL_RGBA, GL_UNSIGNED_BYTE, ic.rgba.data());
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        ic.dirty = false;
    }
    V3 eye = vp.Eye(), r, u, f;
    vp.CameraBasis(r, u, f);
    float pixWorld = 2.0f * std::tan(vp.fov * kDeg * 0.5f) / std::max(vp.height, 1);
    p_glUseProgram(g_iconProg);
    p_glUniformMatrix4fv(g_iconMVP, 1, GL_FALSE, vpm.m);
    p_glUniform1i(g_iconTex, 0);
    p_glActiveTexture(0x84C0);
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    glDisable(GL_DEPTH_TEST);   // an overlay, like Blender's light icons
    p_glBindVertexArray(g_iconVao);
    p_glBindBuffer(GL_ARRAY_BUFFER, g_iconVbo);
    for (auto& e : vp.entities) {
        if (e.hidden || e.iconHidden || !IsLightEntity(e) || !LightIconsReady(e)) continue;
        const auto& ic = g_lightIcons[LightIconKind(e)];
        if (!ic.tex) continue;
        V3 p = e.pos;
        float d = dot(p - eye, f);
        if (d <= 0.01f) continue;
        float half = 16.0f * pixWorld * d;   // 32 px on screen at any distance
        V3 a = p - r * half - u * half, b = p + r * half - u * half, c = p + r * half + u * half, q = p - r * half + u * half;
        float v[30] = {a.x, a.y, a.z, 0, 1, b.x, b.y, b.z, 1, 1, c.x, c.y, c.z, 1, 0,
                       a.x, a.y, a.z, 0, 1, c.x, c.y, c.z, 1, 0, q.x, q.y, q.z, 0, 0};
        p_glBufferData(GL_ARRAY_BUFFER, sizeof v, v, GL_STREAM_DRAW);
        bool sel = vp.selected == e.id;
        float col[4] = {sel ? 1.0f : 0.92f, sel ? 0.79f : 0.92f, sel ? 0.29f : 0.95f, 1.0f};
        p_glUniform4fv(g_iconCol, 1, col);
        glBindTexture(GL_TEXTURE_2D, ic.tex);
        glDrawArrays(GL_TRIANGLES, 0, 6);
    }
    glBindTexture(GL_TEXTURE_2D, 0);
    glEnable(GL_DEPTH_TEST);
    p_glUseProgram(g_gl.prog);
}

// ── Object Mode box select: the rectangle (screen space) while dragging; ObjectBoxEnd lists what's inside ──
static bool g_objBoxOn = false;
static float g_objBox[4];

static void DrawObjectBoxLocked() {
    if (!g_objBoxOn) return;
    p_glUseProgram(g_gl.prog);
    M4 id = Identity();
    p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, id.m);
    p_glUniformMatrix4fv(g_gl.uModel, 1, GL_FALSE, id.m);
    p_glUniform1i(g_gl.uLit, 0);
    float w = (float)std::max(g_vp.width, 1), h = (float)std::max(g_vp.height, 1);
    auto nd = [&](float x, float y) { return v3(2 * x / w - 1, 1 - 2 * y / h, 0); };
    V3 a = nd(g_objBox[0], g_objBox[1]), b = nd(g_objBox[2], g_objBox[1]), c = nd(g_objBox[2], g_objBox[3]), d = nd(g_objBox[0], g_objBox[3]);
    std::vector<float> rect;
    auto put = [&](V3 p) { float q[6] = {p.x, p.y, p.z, 0, 0, 0}; rect.insert(rect.end(), q, q + 6); };
    put(a); put(b); put(b); put(c); put(c); put(d); put(d); put(a);
    glDisable(GL_DEPTH_TEST);
    const float col[4] = {1, 1, 1, 0.9f};
    DrawPrims(GL_LINES, rect, col);
    glEnable(GL_DEPTH_TEST);
}

extern "C" {

// kind: 0 scene sun (LightNode), 1 point, 2 spot, 3 sun, 4 area. rgba: w*h*4 bytes, rows top-down.
__declspec(dllexport) void Aetheris_Viewport_SetLightIcon(int kind, const unsigned char* rgba, int w, int h) {
    if (kind < 0 || kind > 23 || !rgba || w <= 0 || h <= 0 || w > 1024 || h > 1024) return;
    std::lock_guard<std::mutex> lock(g_mutex);
    auto& ic = g_lightIcons[kind];
    ic.rgba.assign(rgba, rgba + (size_t)w * h * 4);
    ic.w = w; ic.h = h; ic.dirty = true;
    ++g_lightIconRev;
}

// Hides only a light / sky entity's icon and gizmo (the eye); the light still lights.
__declspec(dllexport) int Aetheris_Viewport_SetEntityIconHidden(const char* id, int hidden) {
    if (!id) return 0;
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    Entity* e = g_vp.Find(id);
    if (!e) return 0;
    e->iconHidden = hidden != 0;
    if (e->iconHidden && g_vp.selected == e->id) g_vp.selected.clear();
    return 1;
}

// Leaves an entity out of the Rendered view / F12 render (still drawn and pickable in the other views).
__declspec(dllexport) int Aetheris_Viewport_SetEntityRenderHidden(const char* id, int hidden) {
    if (!id) return 0;
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    Entity* e = g_vp.Find(id);
    if (!e) return 0;
    e->renderHidden = hidden != 0;
    return 1;
}

// Hides / shows an entity: not drawn, picked, shadowed or path traced (a hidden camera is no render camera).
__declspec(dllexport) int Aetheris_Viewport_SetEntityHidden(const char* id, int hidden) {
    if (!id) return 0;
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    Entity* e = g_vp.Find(id);
    if (!e) return 0;
    e->hidden = hidden != 0;
    if (e->hidden && g_vp.selected == e->id) g_vp.selected.clear();
    return 1;
}

// Object Mode box select. on = 1 while dragging (draws the rectangle), 0 hides it.
__declspec(dllexport) void Aetheris_Viewport_ObjectBoxSet(float x0, float y0, float x1, float y1, int on) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_objBoxOn = on != 0;
    g_objBox[0] = x0; g_objBox[1] = y0; g_objBox[2] = x1; g_objBox[3] = y1;
}

// Hides the rectangle and writes the ids of the visible objects whose origin projects inside it, nearest to the
// box centre first, one per line. Returns how many.
__declspec(dllexport) int Aetheris_Viewport_ObjectBoxEnd(char* out, int cap) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_objBoxOn = false;
    float x0 = std::min(g_objBox[0], g_objBox[2]), x1 = std::max(g_objBox[0], g_objBox[2]);
    float y0 = std::min(g_objBox[1], g_objBox[3]), y1 = std::max(g_objBox[1], g_objBox[3]);
    float cx = (x0 + x1) * 0.5f, cy = (y0 + y1) * 0.5f;
    M4 vpm = g_vp.ViewProj();
    std::vector<std::pair<float, std::string>> hits;
    for (const auto& e : g_vp.entities) {
        if (e.hidden || e.id.empty()) continue;
        if (g_vp.camView && e.isCamera && SceneCamera() == &e) continue;   // the camera being looked through
        float sx, sy;
        if (!Project(vpm, e.pos, g_vp.width, g_vp.height, sx, sy)) continue;
        if (sx < x0 || sx > x1 || sy < y0 || sy > y1) continue;
        hits.push_back({(sx - cx) * (sx - cx) + (sy - cy) * (sy - cy), e.id});
    }
    std::sort(hits.begin(), hits.end());
    std::string list;
    for (auto& h : hits) { if (!list.empty()) list += '\n'; list += h.second; }
    if (out && cap > 0) {
        size_t n = std::min(list.size(), (size_t)cap - 1);
        memcpy(out, list.data(), n);
        out[n] = 0;
    }
    return (int)hits.size();
}

}  // extern "C"
