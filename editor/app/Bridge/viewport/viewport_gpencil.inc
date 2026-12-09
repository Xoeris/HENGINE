// Grease Pencil strokes (included by hengine_viewport.cpp): 2D drawing in the 3D scene, Blender style.
//
// The editor owns the strokes (layers, keyframes, onion skin) and sends the ones to show for the current frame
// with SetGPStrokes. They're drawn as camera-facing ribbons whose width is a constant number of pixels, depth
// tested against the scene. GPPoint turns a mouse position into a point on the drawing plane; GPHit finds the
// stroke under the mouse for the eraser.

struct GPStroke { int id; float col[4]; float thickness; std::vector<V3> pts; };
static std::vector<GPStroke> g_gp;

static void DrawGPLocked(const M4& vpm) {
    if (g_gp.empty()) return;
    Viewport& vp = g_vp;
    V3 eye = vp.Eye(), r, u, f;
    vp.CameraBasis(r, u, f);
    float pixWorld = 2.0f * std::tan(vp.fov * kDeg * 0.5f) / std::max(vp.height, 1);   // world size of a pixel at distance 1
    p_glUseProgram(g_gl.prog);
    p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
    p_glUniform1i(g_gl.uLit, 0);
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    glDepthMask(GL_FALSE);
    for (const auto& s : g_gp) {
        if (s.pts.empty()) continue;
        std::vector<float> tri;
        auto put = [&](V3 a) { float d[6] = {a.x, a.y, a.z, 0, 0, 1}; tri.insert(tri.end(), d, d + 6); };
        auto halfAt = [&](V3 p) { return 0.5f * s.thickness * pixWorld * std::max(len(p - eye), 0.05f); };
        if (s.pts.size() == 1) {   // a dot
            V3 p = s.pts[0]; float h = halfAt(p);
            for (int i = 0; i < 12; ++i) {
                float a0 = i / 12.0f * 6.2831853f, a1 = (i + 1) / 12.0f * 6.2831853f;
                put(p); put(p + r * (std::cos(a0) * h) + u * (std::sin(a0) * h)); put(p + r * (std::cos(a1) * h) + u * (std::sin(a1) * h));
            }
        }
        for (size_t i = 0; i + 1 < s.pts.size(); ++i) {
            V3 a = s.pts[i], b = s.pts[i + 1];
            V3 seg = b - a;
            if (len(seg) < 1e-7f) continue;
            V3 va = norm(eye - a), side = cross(seg, va);
            if (len(side) < 1e-9f) continue;
            side = norm(side);
            V3 oa = side * halfAt(a), ob = side * halfAt(b);
            put(a - oa); put(a + oa); put(b + ob);
            put(a - oa); put(b + ob); put(b - ob);
            // round joint: a small fan at b fills the gap between segments
            float h = halfAt(b);
            for (int k = 0; k < 8; ++k) {
                float a0 = k / 8.0f * 6.2831853f, a1 = (k + 1) / 8.0f * 6.2831853f;
                put(b); put(b + r * (std::cos(a0) * h) + u * (std::sin(a0) * h)); put(b + r * (std::cos(a1) * h) + u * (std::sin(a1) * h));
            }
        }
        DrawPrims(GL_TRIANGLES, tri, s.col);
    }
    glDepthMask(GL_TRUE);
}

extern "C" {

// data: for each stroke [id, r, g, b, a, thickness(px), n, x0 y0 z0 ... ]; count = number of floats
__declspec(dllexport) void Aetheris_Viewport_SetGPStrokes(const float* data, int count) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_gp.clear();
    int i = 0;
    while (data && i + 7 <= count) {
        GPStroke s;
        s.id = (int)data[i];
        for (int k = 0; k < 4; ++k) s.col[k] = data[i + 1 + k];
        s.thickness = data[i + 5];
        int n = (int)data[i + 6];
        i += 7;
        if (n < 0 || i + n * 3 > count) break;
        for (int k = 0; k < n; ++k) s.pts.push_back(v3(data[i + k * 3], data[i + k * 3 + 1], data[i + k * 3 + 2]));
        i += n * 3;
        g_gp.push_back(std::move(s));
    }
}

// Mouse (pixels) -> point on a drawing plane. plane: 0 view (through the orbit centre, facing the camera),
// 1 floor (Y = 0), 2 front (Z = 0), 3 side (X = 0). Returns 0 when the ray misses the plane.
__declspec(dllexport) int Aetheris_Viewport_GPPoint(float x, float y, int plane, float* out3) {
    std::lock_guard<std::mutex> lock(g_mutex);
    V3 o, d;
    g_vp.Ray(x, y, o, d);
    V3 n, p0 = v3(0, 0, 0);
    switch (plane) {
        case 1: n = v3(0, 1, 0); break;
        case 2: n = v3(0, 0, 1); break;
        case 3: n = v3(1, 0, 0); break;
        default: { V3 r, u, f; g_vp.CameraBasis(r, u, f); n = f; p0 = g_vp.target; break; }
    }
    float den = dot(d, n);
    if (std::fabs(den) < 1e-6f) return 0;
    float t = dot(p0 - o, n) / den;
    if (t <= 0) return 0;
    V3 p = o + d * t;
    if (out3) { out3[0] = p.x; out3[1] = p.y; out3[2] = p.z; }
    return 1;
}

// The id of the stroke passing within `radius` pixels of the mouse (topmost-drawn wins), or -1.
__declspec(dllexport) int Aetheris_Viewport_GPHit(float x, float y, float radius) {
    std::lock_guard<std::mutex> lock(g_mutex);
    M4 vpm = g_vp.ViewProj();
    int best = -1; float bd = radius;
    for (const auto& s : g_gp) {
        if (s.id < 0) continue;   // onion-skin ghosts can't be erased
        float px = 0, py = 0;
        bool prev = false;
        for (const auto& p : s.pts) {
            float sx, sy;
            if (!Project(vpm, p, g_vp.width, g_vp.height, sx, sy)) { prev = false; continue; }
            float d = std::sqrt((sx - x) * (sx - x) + (sy - y) * (sy - y));
            if (prev) d = std::min(d, DistToSegment(x, y, px, py, sx, sy));
            if (d < bd) { bd = d; best = s.id; }
            px = sx; py = sy; prev = true;
        }
    }
    return best;
}

}  // extern "C"

// ── Grease Pencil in the offline render (F12) ──
// The strokes shown when the render started are projected through the render camera and drawn over the
// path-traced image with anti-aliased capsules. Points hidden behind scene geometry (a ray from the camera
// hits something first) break the stroke, so drawings still sit "in" the scene.
static std::vector<GPStroke> g_gpRender;
static float g_gpRenderViewH = 1;

static void SnapshotGPForRenderLocked() {
    g_gpRender.clear();
    for (const auto& s : g_gp) if (s.id >= 0) g_gpRender.push_back(s);
    g_gpRenderViewH = (float)std::max(g_vp.height, 1);
}

static void CompositeGPRender(unsigned char* rgba, int w, int h) {
    const aetheris::Camera* cp = nullptr; const aetheris::Scene* sp = nullptr;
    if (g_gpRender.empty() || !RenderCamSceneLocked(cp, sp)) return;
    const aetheris::Camera& C = *cp;
    const aetheris::Scene& S = *sp;
    const float scale = h / len(C.u) / g_gpRenderViewH;   // len(u) is the region's height share: width as in the full frame
    // a render region scales r / u and shifts f, so invert [r * tanHalf * aspect, u * tanHalf, f] (as VfxRenderVP does)
    const V3 a = C.r * (C.tanHalf * C.aspect), b = C.u * C.tanHalf, c = C.f;
    float det = dot(a, cross(b, c));
    if (std::fabs(det) < 1e-12f) det = 1e-12f;
    const V3 ia = cross(b, c) * (1.0f / det), ib = cross(c, a) * (1.0f / det), ic = cross(a, b) * (1.0f / det);
    std::vector<float> cov;
    for (const auto& s : g_gpRender) {
        struct P2 { float x, y; bool vis; };
        std::vector<P2> pts;
        for (const auto& p : s.pts) {
            V3 v = p - C.eye;
            float z = dot(v, ic);
            if (z <= 1e-3f) { pts.push_back({0, 0, false}); continue; }
            float sx = dot(v, ia) / z, sy = dot(v, ib) / z;
            float dist = len(v);
            aetheris::Hit hit;
            bool occluded = aetheris::Intersect(S, C.eye, v * (1.0f / dist), hit, true, dist * 0.995f);
            pts.push_back({(sx * 0.5f + 0.5f) * w, (0.5f - sy * 0.5f) * h, !occluded});
        }
        float half = std::max(0.5f * s.thickness * scale, 0.5f);
        int x0 = w, y0 = h, x1 = -1, y1 = -1;
        for (const auto& q : pts) if (q.vis) {
            x0 = std::min(x0, (int)std::floor(q.x - half - 2)); y0 = std::min(y0, (int)std::floor(q.y - half - 2));
            x1 = std::max(x1, (int)std::ceil(q.x + half + 2)); y1 = std::max(y1, (int)std::ceil(q.y + half + 2));
        }
        x0 = std::max(x0, 0); y0 = std::max(y0, 0); x1 = std::min(x1, w - 1); y1 = std::min(y1, h - 1);
        if (x1 < x0 || y1 < y0) continue;
        int bw = x1 - x0 + 1, bh = y1 - y0 + 1;
        cov.assign((size_t)bw * bh, 0.0f);
        auto capsule = [&](P2 a, P2 b) {
            int cx0 = std::max(x0, (int)std::floor(std::min(a.x, b.x) - half - 1)), cx1 = std::min(x1, (int)std::ceil(std::max(a.x, b.x) + half + 1));
            int cy0 = std::max(y0, (int)std::floor(std::min(a.y, b.y) - half - 1)), cy1 = std::min(y1, (int)std::ceil(std::max(a.y, b.y) + half + 1));
            float dx = b.x - a.x, dy = b.y - a.y, l2 = dx * dx + dy * dy;
            for (int y = cy0; y <= cy1; ++y)
                for (int x = cx0; x <= cx1; ++x) {
                    float px = x + 0.5f - a.x, py = y + 0.5f - a.y;
                    float t = l2 > 1e-8f ? std::clamp((px * dx + py * dy) / l2, 0.0f, 1.0f) : 0.0f;
                    float ex = px - dx * t, ey = py - dy * t;
                    float c = std::clamp(half - std::sqrt(ex * ex + ey * ey) + 0.5f, 0.0f, 1.0f);
                    float& d = cov[(size_t)(y - y0) * bw + (x - x0)];
                    d = std::max(d, c);   // max, so overlapping segments / joints don't double up
                }
        };
        for (size_t i = 0; i < pts.size(); ++i) {
            if (!pts[i].vis) continue;
            if (i + 1 < pts.size() && pts[i + 1].vis) capsule(pts[i], pts[i + 1]);
            else capsule(pts[i], pts[i]);
        }
        float a = std::clamp(s.col[3], 0.0f, 1.0f);
        unsigned char cr = (unsigned char)std::lround(std::clamp(s.col[0], 0.0f, 1.0f) * 255);
        unsigned char cg = (unsigned char)std::lround(std::clamp(s.col[1], 0.0f, 1.0f) * 255);
        unsigned char cb = (unsigned char)std::lround(std::clamp(s.col[2], 0.0f, 1.0f) * 255);
        for (int y = 0; y < bh; ++y)
            for (int x = 0; x < bw; ++x) {
                float k = cov[(size_t)y * bw + x] * a;
                if (k <= 0) continue;
                unsigned char* px = rgba + ((size_t)(y + y0) * w + (x + x0)) * 4;
                px[0] = (unsigned char)std::lround(px[0] + (cr - px[0]) * k);
                px[1] = (unsigned char)std::lround(px[1] + (cg - px[1]) * k);
                px[2] = (unsigned char)std::lround(px[2] + (cb - px[2]) * k);
            }
    }
}
