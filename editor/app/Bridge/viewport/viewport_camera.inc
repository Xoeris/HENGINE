// Scene camera, Blender style (included by hengine_viewport.cpp).
//
// The "CameraNode" entity is a real camera: it looks down its local -Z with +Y up, has a lens (focal length and
// sensor width), clipping, an output resolution and depth of field. It is drawn as Blender's wireframe pyramid
// with the "up" triangle (its solid mesh is the same pyramid, used only for picking).
//
// Camera view (Numpad 0): the viewport looks through the camera, framed with a passepartout that darkens
// everything outside the render frame. Navigating leaves camera view, unless "Lock Camera to View" is on, in
// which case the navigation moves the camera itself. Ctrl+Alt+Numpad 0 moves the camera to the current view.
// The path tracer renders F12 through the camera, with thin-lens depth of field.

static Entity* SceneCamera() {   // the active camera
    Entity* e = g_vp.Find(g_vp.activeCam);
    if (e && e->isCamera && !e->hidden) return e;
    Entity* d = g_vp.Find("CameraNode");
    return d && !d->hidden ? d : nullptr;   // the built-in camera can be deleted (hidden)
}

// frame tangents (half extents at distance 1) for an output aspect: Blender's "Auto" sensor fit
static void CameraTangents(const CamParams& c, float aspect, float& tanH, float& tanV) {
    float t = (c.sensor * 0.5f) / std::max(c.focal, 0.1f);
    if (aspect >= 1) { tanH = t; tanV = t / aspect; }
    else { tanV = t; tanH = t * aspect; }
}

static float OutputAspect(const CamParams& c) { return (float)std::max(c.resX, 1) / (float)std::max(c.resY, 1); }
static void CameraTangents(float aspect, float& tanH, float& tanV) { CameraTangents(g_vp.cam, aspect, tanH, tanV); }
static float OutputAspect() { return OutputAspect(g_vp.cam); }

// camera rotation (no translation / scale) and its basis
static M4 CameraRot(const Entity& e) { return Mul(RotAxis(2, e.rot.z), Mul(RotAxis(1, e.rot.y), RotAxis(0, e.rot.x))); }
static void CameraBasisOf(const Entity& e, V3& right, V3& up, V3& fwd) {
    M4 R = CameraRot(e);
    right = norm(XformPoint(R, v3(1, 0, 0)));
    up = norm(XformPoint(R, v3(0, 1, 0)));
    fwd = norm(XformPoint(R, v3(0, 0, -1)));
}

// Blender's camera shape in local space: apex at the origin, the frame rectangle at depth d, the up triangle
static void CameraShape(const CamParams& c, float& hw, float& hh, float& d) {
    float tanH, tanV;
    CameraTangents(c, OutputAspect(c), tanH, tanV);
    hw = 0.35f;
    d = hw / tanH;
    hh = tanV * d;
    d = std::min(d, 2.5f);   // very long lenses: keep the drawing a sensible size
    hw = tanH * d; hh = tanV * d;
}

static void RebuildCameraMeshLocked(Entity& ent) {
    Entity* e = &ent;
    float hw, hh, d;
    CameraShape(e->camp, hw, hh, d);
    float ty = hh * 1.15f, tw = hw * 0.6f, th = hw * 0.5f;
    std::vector<float> v = {0, 0, 0, -hw, -hh, -d, hw, -hh, -d, hw, hh, -d, -hw, hh, -d,
                            -tw, ty, -d, tw, ty, -d, 0, ty + th, -d};
    std::vector<int> f = {0, 2, 1, 0, 3, 2, 0, 4, 3, 0, 1, 4, 1, 2, 3, 1, 3, 4, 5, 6, 7};
    e->SetMesh(v.data(), (int)v.size() / 3, f.data(), (int)f.size() / 3);
}

// Wireframe cameras (caller holds g_mutex, render thread). The one being looked through is hidden.
static void DrawOneCameraLocked(const M4& vpm, Entity* e, bool active);
static void DrawCameraLocked(const M4& vpm) {
    Entity* act = SceneCamera();
    for (auto& e : g_vp.entities)
        if (e.isCamera && !e.hidden && !(g_vp.camView && &e == act)) DrawOneCameraLocked(vpm, &e, &e == act);
}
static void DrawOneCameraLocked(const M4& vpm, Entity* e, bool active) {
    float hw, hh, d;
    CameraShape(e->camp, hw, hh, d);
    V3 apex = v3(0, 0, 0), c[4] = {v3(-hw, -hh, -d), v3(hw, -hh, -d), v3(hw, hh, -d), v3(-hw, hh, -d)};
    std::vector<float> lines;
    auto seg = [&](V3 a, V3 b) { float x[12] = {a.x, a.y, a.z, 0, 0, 0, b.x, b.y, b.z, 0, 0, 0}; lines.insert(lines.end(), x, x + 12); };
    for (int i = 0; i < 4; ++i) { seg(apex, c[i]); seg(c[i], c[(i + 1) % 4]); }
    float ty = hh * 1.15f, tw = hw * 0.6f, th = hw * 0.5f;
    V3 t0 = v3(-tw, ty, -d), t1 = v3(tw, ty, -d), t2 = v3(0, ty + th, -d);
    M4 mvp = Mul(vpm, e->Model());
    p_glUseProgram(g_gl.prog);
    p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, mvp.m);
    p_glUniform1i(g_gl.uLit, 0);
    bool sel = g_vp.selected == e->id;
    float col[4] = {sel ? 1.0f : 0.02f, sel ? 0.62f : 0.02f, sel ? 0.12f : 0.03f, 1.0f};
    glLineWidth(sel ? 2.0f : 1.5f);
    DrawLines(lines, col);
    // the up triangle: filled on the active camera, outlined on the others (Blender)
    if (active) {
        std::vector<float> tri = {t0.x, t0.y, t0.z, 0, 0, 1, t1.x, t1.y, t1.z, 0, 0, 1, t2.x, t2.y, t2.z, 0, 0, 1};
        DrawPrims(GL_TRIANGLES, tri, col);
    } else {
        lines.clear();
        seg(t0, t1); seg(t1, t2); seg(t2, t0);
        DrawLines(lines, col);
    }
    glLineWidth(1.0f);
}

// ── camera view ──
static void CameraViewTangents(float& tanH, float& tanV, float& vpTan) {
    CameraTangents(OutputAspect(), tanH, tanV);
    float va = g_vp.height > 0 ? (float)g_vp.width / g_vp.height : 1.0f;
    vpTan = std::max(tanV, tanH / va) / 0.88f;   // the frame fills the viewport with a margin
}

// Each frame in camera view: the orbit camera takes the scene camera's pose and lens.
static void SyncCameraViewLocked() {
    if (!g_vp.camView) return;
    Entity* e = SceneCamera();
    if (!e) { g_vp.camView = false; return; }
    V3 r, u, f;
    CameraBasisOf(*e, r, u, f);
    g_vp.pitch = std::clamp(std::asin(std::clamp(-f.y, -1.0f, 1.0f)) / kDeg, -89.9f, 89.9f);
    g_vp.yaw = std::atan2(-f.x, -f.z) / kDeg;
    g_vp.target = e->pos + f * g_vp.dist;
    float tanH, tanV, vpTan;
    CameraViewTangents(tanH, tanV, vpTan);
    g_vp.fov = 2 * std::atan(vpTan) / kDeg;
}

// Lock Camera to View: after navigation, the camera takes the view's pose.
static void WriteCameraFromViewLocked() {
    Entity* e = SceneCamera();
    if (!e) return;
    V3 eye = g_vp.Eye(), f = norm(g_vp.target - eye);
    e->pos = eye;
    e->rot = v3(std::asin(std::clamp(f.y, -1.0f, 1.0f)) / kDeg, std::atan2(-f.x, -f.z) / kDeg, 0);
    g_vp.camMoved = true;
}

static void EnterCameraViewLocked() {
    if (g_vp.camView || !SceneCamera()) return;
    CancelFlyLocked();
    g_vp.saved = {g_vp.target, g_vp.yaw, g_vp.pitch, g_vp.dist, g_vp.fov};
    g_vp.dist = std::clamp(g_vp.cam.focusDist, 1.0f, 20.0f);   // the orbit pivot when navigating locked
    g_vp.camView = true;
    SyncCameraViewLocked();
}

// Leaving camera view keeps the current pose (like Blender) but restores the viewport's own lens.
static void LeaveCameraViewLocked() {
    if (!g_vp.camView) { if (g_vp.fly.on && g_vp.fly.endCam) CancelFlyLocked(); return; }   // also drops a pending glide into camera view
    g_vp.camView = false;
    g_vp.fov = g_vp.saved.fov;
}

// Numpad 0 / Camera to View, Blender style: the view glides into the camera's pose and lens (Smooth View)
// and only then locks on. Navigation and the other view changes cancel the glide.
static bool CameraViewPendingLocked() { return g_vp.fly.on && g_vp.fly.endCam; }

static void SmoothEnterCameraViewLocked() {
    if (g_vp.camView || !SceneCamera()) return;
    V3 t0 = g_vp.target; float y0 = g_vp.yaw, p0 = g_vp.pitch, d0 = g_vp.dist, fv0 = g_vp.fov;
    EnterCameraViewLocked();                       // saves the editor view, then computes the camera's pose (instantly)
    if (!g_vp.camView) return;
    V3 t1 = g_vp.target; float y1 = g_vp.yaw, p1 = g_vp.pitch, d1 = g_vp.dist, fv1 = g_vp.fov;
    g_vp.camView = false;                          // not locked yet: glide there first
    g_vp.target = t0; g_vp.yaw = y0; g_vp.pitch = p0; g_vp.dist = d0; g_vp.fov = fv0;
    auto& f = g_vp.fly;
    f.t0 = t0; f.t1 = t1; f.d0 = d0; f.d1 = d1;
    f.yaw0 = y0; f.yaw1 = y0 + std::remainder(y1 - y0, 360.0f);   // the short way round
    f.pitch0 = p0; f.pitch1 = p1;
    f.fov0 = fv0; f.fov1 = fv1;
    f.rot = true; f.fovAnim = true; f.endCam = true;
    f.start = NowSeconds(); f.dur = kSmoothViewSeconds; f.on = true;
}

// Leaving keeps the pose (as before) and eases the lens back to the editor's own.
static void SmoothLeaveCameraViewLocked() {
    if (CameraViewPendingLocked()) { CancelFlyLocked(); return; }
    if (!g_vp.camView) return;
    float fv0 = g_vp.fov;
    LeaveCameraViewLocked();                       // restores fov = saved.fov
    float fv1 = g_vp.fov;
    g_vp.fov = fv0;
    auto& f = g_vp.fly;
    f.t0 = f.t1 = g_vp.target; f.d0 = f.d1 = g_vp.dist;
    f.fov0 = fv0; f.fov1 = fv1;
    f.rot = false; f.fovAnim = true; f.endCam = false;
    f.start = NowSeconds(); f.dur = kSmoothViewSeconds; f.on = true;
}

// Called by every navigation export before it changes the view. Returns true when the camera should follow.
// Light gizmos: spot cone, sun direction, area square (the light's sphere mesh draws itself, emissive).
static void DrawLightsLocked(const M4& vpm) {
    p_glUseProgram(g_gl.prog);
    p_glUniform1i(g_gl.uLit, 0);
    for (auto& e : g_vp.entities) {
        if (!e.lightType || e.hidden || e.iconHidden) continue;
        M4 R = EntityRot(e);
        V3 f = norm(XformPoint(R, v3(0, 0, -1))), r = norm(XformPoint(R, v3(1, 0, 0))), u = norm(XformPoint(R, v3(0, 1, 0)));
        std::vector<float> lines;
        auto seg = [&](V3 a, V3 b) { float x[12] = {a.x, a.y, a.z, 0, 0, 0, b.x, b.y, b.z, 0, 0, 0}; lines.insert(lines.end(), x, x + 12); };
        V3 p = e.pos;
        if (e.lightType == 2) {           // spot: cone to a circle at 1.5 units
            float L = 1.5f, rad = L * std::tan(std::clamp(e.lspot, 1.0f, 179.0f) * 0.5f * kDeg);
            V3 prev{};
            for (int i = 0; i <= 24; ++i) {
                float a = i / 24.0f * 2 * 3.14159265f;
                V3 q = p + f * L + r * (rad * std::cos(a)) + u * (rad * std::sin(a));
                if (i) seg(prev, q);
                if (i % 6 == 0 && i < 24) seg(p, q);
                prev = q;
            }
        } else if (e.lightType == 3) {    // sun: a ray along its direction
            seg(p, p + f * 2.0f);
            seg(p + f * 2.0f, p + f * 1.8f + r * 0.1f); seg(p + f * 2.0f, p + f * 1.8f - r * 0.1f);
        } else if (e.lightType == 4) {    // area: its square, facing its direction
            float h = std::max(e.lradius, 0.05f);
            V3 c4[4] = {p + (r + u) * h, p + (r - u) * h, p - (r + u) * h, p - (r - u) * h};
            for (int i = 0; i < 4; ++i) seg(c4[i], c4[(i + 1) % 4]);
            seg(p, p + f * 0.6f);
        } else {                          // point: a line down to the floor, like Blender
            seg(p, v3(p.x, 0, p.z));
        }
        p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
        bool sel = g_vp.selected == e.id;
        float col[4] = {sel ? 1.0f : 0.05f, sel ? 0.62f : 0.05f, sel ? 0.12f : 0.06f, 0.9f};
        DrawLines(lines, col);
    }
}

static bool CameraNavLocked() {
    if (!g_vp.camView) return false;
    if (g_vp.camLock) return true;
    LeaveCameraViewLocked();
    return false;
}

// Passepartout + frame border (camera view).
static void DrawPassepartoutLocked() {
    if (!g_vp.camView) return;
    float tanH, tanV, vpTan;
    CameraViewTangents(tanH, tanV, vpTan);
    float va = g_vp.height > 0 ? (float)g_vp.width / g_vp.height : 1.0f;
    float fx = tanH / (vpTan * va), fy = tanV / vpTan;   // frame half size in NDC
    p_glUseProgram(g_gl.prog);
    M4 I = Identity();
    p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, I.m);
    p_glUniform1i(g_gl.uLit, 0);
    glDisable(GL_DEPTH_TEST);
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    std::vector<float> q;
    auto quad = [&](float x0, float y0, float x1, float y1) {
        float p[6][2] = {{x0, y0}, {x1, y0}, {x1, y1}, {x0, y0}, {x1, y1}, {x0, y1}};
        for (auto& c : p) { float v[6] = {c[0], c[1], 0, 0, 0, 1}; q.insert(q.end(), v, v + 6); }
    };
    quad(-1, -1, 1, -fy); quad(-1, fy, 1, 1); quad(-1, -fy, -fx, fy); quad(fx, -fy, 1, fy);
    float shade[4] = {0, 0, 0, 0.55f};
    DrawPrims(GL_TRIANGLES, q, shade);
    std::vector<float> l;
    float cs[4][2] = {{-fx, -fy}, {fx, -fy}, {fx, fy}, {-fx, fy}};
    for (int i = 0; i < 4; ++i) {
        float a[12] = {cs[i][0], cs[i][1], 0, 0, 0, 1, cs[(i + 1) % 4][0], cs[(i + 1) % 4][1], 0, 0, 0, 1};
        l.insert(l.end(), a, a + 12);
    }
    float border[4] = {0.85f, 0.85f, 0.88f, 0.9f};
    DrawLines(l, border);
    // Lock Camera to View: a red dashed-looking inner border, as Blender shows the camera is being moved
    if (g_vp.camLock) {
        float fx2 = fx * 0.995f, fy2 = fy * 0.99f;
        std::vector<float> l2;
        float cs2[4][2] = {{-fx2, -fy2}, {fx2, -fy2}, {fx2, fy2}, {-fx2, fy2}};
        for (int i = 0; i < 4; ++i) {
            float a[12] = {cs2[i][0], cs2[i][1], 0, 0, 0, 1, cs2[(i + 1) % 4][0], cs2[(i + 1) % 4][1], 0, 0, 0, 1};
            l2.insert(l2.end(), a, a + 12);
        }
        float red[4] = {0.95f, 0.25f, 0.2f, 0.9f};
        DrawLines(l2, red);
    }
    glEnable(GL_DEPTH_TEST);
}

// Path tracer camera for the offline render: always through the scene camera (Blender renders the active camera).
static aetheris::Camera PTRenderCamera(float aspect) {
    aetheris::Camera c;
    Entity* e = SceneCamera();
    if (!e) return PTCamera(aspect);
    CameraBasisOf(*e, c.r, c.u, c.f);
    c.eye = e->pos;
    float tanH, tanV;
    CameraTangents(aspect, tanH, tanV);
    c.tanHalf = tanV;
    c.aspect = aspect;
    if (g_vp.cam.dof) {
        c.lensRadius = (g_vp.cam.focal / 1000.0f) / (2.0f * std::max(g_vp.cam.fstop, 0.1f));   // focal (m) / (2 N)
        c.focusDist = std::max(g_vp.cam.focusDist, 0.01f);
    }
    return c;
}

extern "C" {

// Lens / clipping / output of a camera (created if it doesn't exist yet). DoF applies to the path tracer.
__declspec(dllexport) void Aetheris_Viewport_SetCameraParamsFor(const char* id, float focal, float sensor, float clipStart, float clipEnd, int dof,
                                                                float fstop, float focusDist, int resX, int resY) {
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    if (!id || !*id) return;
    Entity* e = g_vp.Find(id);
    if (!e) {
        Entity n;
        n.id = id;
        n.isCamera = true;
        float col[4] = {0.2f, 0.2f, 0.22f, 1};
        std::memcpy(n.color, col, sizeof col);
        g_vp.entities.push_back(n);
        e = &g_vp.entities.back();
    }
    e->isCamera = true;
    auto& c = e->camp;
    c.focal = std::clamp(focal, 1.0f, 5000.0f);
    c.sensor = std::clamp(sensor, 1.0f, 200.0f);
    c.clipStart = std::clamp(clipStart, 0.001f, 100.0f);
    c.clipEnd = std::clamp(clipEnd, c.clipStart + 0.01f, 100000.0f);
    c.dof = dof != 0;
    c.fstop = std::clamp(fstop, 0.1f, 128.0f);
    c.focusDist = std::clamp(focusDist, 0.01f, 10000.0f);
    c.resX = std::clamp(resX, 4, 16384);
    c.resY = std::clamp(resY, 4, 16384);
    RebuildCameraMeshLocked(*e);
    if (SceneCamera() == e) g_vp.cam = c;
}

__declspec(dllexport) void Aetheris_Viewport_SetCameraParams(float focal, float sensor, float clipStart, float clipEnd, int dof,
                                                             float fstop, float focusDist, int resX, int resY) {
    Aetheris_Viewport_SetCameraParamsFor("CameraNode", focal, sensor, clipStart, clipEnd, dof, fstop, focusDist, resX, resY);
}

// Which camera Numpad 0 looks through and F12 renders.
__declspec(dllexport) void Aetheris_Viewport_SetActiveCamera(const char* id) {
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    Entity* e = id ? g_vp.Find(id) : nullptr;
    g_vp.activeCam = e && e->isCamera ? std::string(id) : "CameraNode";
    if (Entity* a = SceneCamera()) g_vp.cam = a->camp;
}

// Creates or updates a light. type: 1 point, 2 spot, 3 sun, 4 area.
__declspec(dllexport) void Aetheris_Viewport_SetLight(const char* id, int type, float r, float g, float b, float power, float radius,
                                                      float spotDeg, float blend) {
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    if (!id || !*id) return;
    Entity* e = g_vp.Find(id);
    if (!e) {
        Entity n;
        n.id = id;
        n.pos = v3(0, 2, 0);
        std::vector<float> v; std::vector<int> f;
        AppendSphere(v, f, 0.12f, 10);
        n.SetMesh(v.data(), (int)v.size() / 3, f.data(), (int)f.size() / 3);
        g_vp.entities.push_back(n);
        e = &g_vp.entities.back();
    }
    e->emissive = true;
    e->lightType = std::clamp(type, 1, 4);
    e->lcol[0] = std::clamp(r, 0.0f, 1.0f); e->lcol[1] = std::clamp(g, 0.0f, 1.0f); e->lcol[2] = std::clamp(b, 0.0f, 1.0f);
    e->lpower = std::max(power, 0.0f);
    e->lradius = std::clamp(radius, 0.0f, 50.0f);
    e->lspot = std::clamp(spotDeg, 1.0f, 180.0f);
    e->lblend = std::clamp(blend, 0.0f, 1.0f);
    float bright = std::max({e->lcol[0], e->lcol[1], e->lcol[2], 0.001f});
    e->color[0] = e->lcol[0] / bright; e->color[1] = e->lcol[1] / bright; e->color[2] = e->lcol[2] / bright;
}

// mode 0 off, 1 on, 2 toggle. Returns the new state (1 = looking through the camera).
__declspec(dllexport) int Aetheris_Viewport_SetCameraView(int mode) {
    std::lock_guard<std::mutex> lock(g_mutex);
    bool cur = g_vp.camView || CameraViewPendingLocked();
    bool on = mode == 2 ? !cur : mode != 0;
    if (on) { if (!cur) SmoothEnterCameraViewLocked(); } else SmoothLeaveCameraViewLocked();
    return (g_vp.camView || CameraViewPendingLocked()) ? 1 : 0;   // 1 as soon as the glide into the camera starts
}

__declspec(dllexport) int Aetheris_Viewport_GetCameraView() {
    std::lock_guard<std::mutex> lock(g_mutex);
    return g_vp.camView ? 1 : 0;
}

__declspec(dllexport) void Aetheris_Viewport_SetCameraLock(int on) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.camLock = on != 0;
}

// Ctrl+Alt+Numpad 0: the camera jumps to the current view, then the viewport looks through it.
__declspec(dllexport) void Aetheris_Viewport_CameraToView() {
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    if (g_vp.camView || CameraViewPendingLocked()) return;
    float fov = g_vp.fov;
    WriteCameraFromViewLocked();
    SmoothEnterCameraViewLocked();
    g_vp.saved.fov = fov;
}

// 1 once after the camera was moved by the viewport (Lock Camera to View / Camera to View), so the engine can
// report the new transform to the editor.
__declspec(dllexport) int Aetheris_Viewport_ConsumeCameraMoved() {
    std::lock_guard<std::mutex> lock(g_mutex);
    int r = g_vp.camMoved ? 1 : 0;
    g_vp.camMoved = false;
    return r;
}

}  // extern "C"
