// Sculpt Mode (Blender-style) - included at the end of hengine_viewport.cpp.
//
// A stroke is Begin -> Move* -> End on the selected entity's triangle mesh (local space). Each dab finds
// the surface under the mouse, gathers the vertices inside the brush sphere and moves them according to
// the brush, weighted by the falloff curve and (1 - mask). Symmetry repeats the dab mirrored across the
// object's local X/Y/Z planes. Grab / Snake Hook move vertices with the mouse; Layer raises the surface
// to a fixed height above where it was when the stroke began. The mask (per-vertex 0..1) protects
// vertices from every brush and is drawn as a dark overlay.

namespace hzsculpt {
enum Brush {
    Draw = 0, DrawSharp, Clay, ClayStrips, Layer, Inflate, Blob, Crease, Smooth, Flatten, Fill, Scrape, Pinch,
    Grab, SnakeHook, Mask, BrushCount
};
enum Falloff { FSmooth = 0, FSphere, FRoot, FSharp, FLinear, FConstant };

struct Params {
    int brush = Draw;
    float radius = 0.25f;      // world units
    float strength = 0.5f;     // 0..1
    int falloff = FSmooth;
    int symmetry = 0;          // bit 0 X, bit 1 Y, bit 2 Z (object local axes)
    float autosmooth = 0.0f;   // 0..1 extra smoothing after each dab
    bool frontOnly = true;     // ignore vertices facing away from the view
};

struct Stroke {
    bool active = false;
    std::string id;
    bool invert = false, smoothOverride = false;
    std::vector<std::vector<int>> nbr;        // vertex neighbours
    std::vector<std::vector<int>> vfaces;     // vertex -> triangles
    std::vector<float> origPos;               // positions when the stroke began (Layer)
    std::vector<V3> origN;
    std::vector<float> layerDone;             // Layer: fraction of the height already applied per vertex
    // Grab: captured vertices per symmetry pass (+ weights) and the stroke anchor
    struct Capture { std::vector<int> idx; std::vector<float> w; int mirror = 0; };
    std::vector<Capture> grab;
    V3 anchorWorld{};                         // hit point at the start (Grab / Snake Hook depth)
    float lastX = 0, lastY = 0;
    bool moved = false;
};

static Params g_params;
static Stroke g_stroke;

static float FalloffW(float r, int f) {   // r = distance / radius in [0, 1)
    r = std::clamp(r, 0.0f, 1.0f);
    switch (f) {
        case FSphere: return std::sqrt(std::max(0.0f, 1 - r * r));
        case FRoot: return 1 - std::sqrt(r);
        case FSharp: return (1 - r) * (1 - r);
        case FLinear: return 1 - r;
        case FConstant: return 1;
        default: { float t = 1 - r; return t * t * (3 - 2 * t); }  // smooth (Blender's default)
    }
}

static V3 MirrorV(V3 v, int m) { return v3(m & 1 ? -v.x : v.x, m & 2 ? -v.y : v.y, m & 4 ? -v.z : v.z); }
}  // namespace hzsculpt

using namespace hzsculpt;

static V3 VecToLocal(const Entity& e, V3 worldVec) {
    M4 Mi = InverseModel(e);
    return XformPoint(Mi, worldVec) - XformPoint(Mi, v3(0, 0, 0));
}

static void SculptBuildTopology(const Entity& e) {
    int vc = (int)e.positions.size() / 3, fc = (int)e.faces.size() / 3;
    g_stroke.nbr.assign(vc, {});
    g_stroke.vfaces.assign(vc, {});
    for (int t = 0; t < fc; ++t)
        for (int k = 0; k < 3; ++k) {
            int a = e.faces[t * 3 + k], b = e.faces[t * 3 + (k + 1) % 3];
            g_stroke.vfaces[a].push_back(t);
            g_stroke.nbr[a].push_back(b);
            g_stroke.nbr[b].push_back(a);
        }
    for (auto& n : g_stroke.nbr) { std::sort(n.begin(), n.end()); n.erase(std::unique(n.begin(), n.end()), n.end()); }
}

static V3 VertNormal(const std::vector<float>& P, const std::vector<int>& F, int i) {
    V3 n{};
    for (int t : g_stroke.vfaces[i]) {
        auto p = [&](int k) { int j = F[t * 3 + k]; return v3(P[j * 3], P[j * 3 + 1], P[j * 3 + 2]); };
        n = n + cross(p(1) - p(0), p(2) - p(0));
    }
    return norm(n);
}

// Vertices inside the brush sphere around local point c, with falloff * (1 - mask) * front-facing weights.
static void Gather(const Entity& e, const std::vector<float>& P, V3 c, float R, V3 viewLocal,
                   std::vector<int>& idx, std::vector<float>& w, bool useMask = true) {
    idx.clear(); w.clear();
    int vc = (int)P.size() / 3;
    bool hasMask = useMask && (int)e.mask.size() == vc;
    for (int i = 0; i < vc; ++i) {
        V3 p = v3(P[i * 3], P[i * 3 + 1], P[i * 3 + 2]);
        float d = len(p - c);
        if (d >= R) continue;
        float wt = FalloffW(d / R, g_params.falloff);
        if (hasMask) wt *= 1 - std::clamp(e.mask[i], 0.0f, 1.0f);
        if (g_params.frontOnly && dot(VertNormal(P, e.faces, i), viewLocal) > 0.05f) continue;
        if (wt <= 0) continue;
        idx.push_back(i); w.push_back(wt);
    }
}

static void SmoothVerts(std::vector<float>& P, const std::vector<int>& idx, const std::vector<float>& w, float s) {
    std::vector<V3> target(idx.size());
    for (size_t k = 0; k < idx.size(); ++k) {
        int i = idx[k];
        const auto& nb = g_stroke.nbr[i];
        if (nb.empty()) { target[k] = v3(P[i * 3], P[i * 3 + 1], P[i * 3 + 2]); continue; }
        V3 c{};
        for (int j : nb) c = c + v3(P[j * 3], P[j * 3 + 1], P[j * 3 + 2]);
        target[k] = c * (1.0f / nb.size());
    }
    for (size_t k = 0; k < idx.size(); ++k) {
        int i = idx[k];
        float t = std::clamp(s * w[k], 0.0f, 1.0f);
        for (int a = 0; a < 3; ++a) P[i * 3 + a] += ((&target[k].x)[a] - P[i * 3 + a]) * t;
    }
}

// One dab of the current brush at local centre c (already mirrored for symmetry pass m).
static void DabAt(Entity& e, std::vector<float>& P, V3 c, V3 viewLocal, float R, int m) {
    std::vector<int> idx; std::vector<float> w;
    int brush = g_stroke.smoothOverride ? Smooth : g_params.brush;
    Gather(e, P, c, R, viewLocal, idx, w, brush != Mask);
    if (idx.empty()) return;
    float sgn = g_stroke.invert ? -1.0f : 1.0f;
    float S = std::clamp(g_params.strength, 0.0f, 1.0f);

    // brush-area normal and plane centre
    V3 an{}, pc{};
    float ws = 0;
    for (size_t k = 0; k < idx.size(); ++k) {
        int i = idx[k];
        an = an + VertNormal(P, e.faces, i) * w[k];
        pc = pc + v3(P[i * 3], P[i * 3 + 1], P[i * 3 + 2]) * w[k];
        ws += w[k];
    }
    an = norm(an);
    pc = pc * (1.0f / std::max(ws, 1e-6f));
    auto P3 = [&](int i) { return v3(P[i * 3], P[i * 3 + 1], P[i * 3 + 2]); };
    auto Add = [&](int i, V3 d) { P[i * 3] += d.x; P[i * 3 + 1] += d.y; P[i * 3 + 2] += d.z; };
    const float step = S * R * 0.1f;

    switch (brush) {
        case Draw:
            for (size_t k = 0; k < idx.size(); ++k) Add(idx[k], an * (sgn * step * w[k]));
            break;
        case DrawSharp:
            for (size_t k = 0; k < idx.size(); ++k) Add(idx[k], an * (sgn * step * w[k] * w[k] * w[k] * 1.5f));
            break;
        case Clay: case ClayStrips: {
            // build up toward a plane slightly above the surface; strips use a square footprint
            V3 planeP = pc + an * (sgn * R * 0.25f * S);
            V3 t1 = norm(cross(an, std::fabs(an.y) < 0.9f ? v3(0, 1, 0) : v3(1, 0, 0))), t2 = cross(an, t1);
            for (size_t k = 0; k < idx.size(); ++k) {
                int i = idx[k];
                V3 p = P3(i);
                float wk = w[k];
                if (brush == ClayStrips) {
                    V3 o = p - c;
                    float sq = std::max(std::fabs(dot(o, t1)), std::fabs(dot(o, t2))) / R;
                    if (sq >= 1) continue;
                    wk = FalloffW(sq, g_params.falloff) * (1 - ((int)e.mask.size() * 3 == (int)P.size() ? std::clamp(e.mask[i], 0.0f, 1.0f) : 0));
                }
                float h = dot(planeP - p, an);
                if (sgn * h <= 0) continue;   // only toward the plane
                Add(i, an * (h * std::min(1.0f, S * 0.6f) * wk));
            }
            break;
        }
        case Layer: {
            float H = sgn * R * 0.3f * S;
            int vc = (int)P.size() / 3;
            if ((int)g_stroke.layerDone.size() != vc) g_stroke.layerDone.assign(vc, 0.0f);
            for (size_t k = 0; k < idx.size(); ++k) {
                int i = idx[k];
                float target = std::max(g_stroke.layerDone[i], w[k]);
                float delta = target - g_stroke.layerDone[i];
                if (delta <= 0) continue;
                g_stroke.layerDone[i] = target;
                V3 n = g_stroke.origN.size() > (size_t)i ? g_stroke.origN[i] : an;
                Add(i, n * (H * delta));
            }
            break;
        }
        case Inflate:
            for (size_t k = 0; k < idx.size(); ++k) Add(idx[k], VertNormal(P, e.faces, idx[k]) * (sgn * step * w[k]));
            break;
        case Blob: {
            V3 core = c - an * R;   // push out radially from a point below the surface: round bulges
            for (size_t k = 0; k < idx.size(); ++k) Add(idx[k], norm(P3(idx[k]) - core) * (sgn * step * w[k]));
            break;
        }
        case Crease:
            for (size_t k = 0; k < idx.size(); ++k) {
                int i = idx[k];
                V3 p = P3(i), toC = c - p;
                toC = toC - an * dot(toC, an);   // tangential pull toward the stroke line
                Add(i, an * (-sgn * step * w[k]) + toC * (0.25f * S * w[k]));
            }
            break;
        case Smooth:
            SmoothVerts(P, idx, w, std::max(S, g_stroke.smoothOverride ? 0.5f : 0.0f));
            break;
        case Flatten: case Fill: case Scrape:
            for (size_t k = 0; k < idx.size(); ++k) {
                int i = idx[k];
                float h = dot(P3(i) - pc, an);   // + above the plane, - below
                if (brush == Fill && h * sgn >= 0) continue;
                if (brush == Scrape && h * sgn <= 0) continue;
                Add(i, an * (-h * S * 0.5f * w[k]));
            }
            break;
        case Pinch:
            for (size_t k = 0; k < idx.size(); ++k) {
                int i = idx[k];
                V3 toC = c - P3(i);
                toC = toC - an * dot(toC, an);
                Add(i, toC * (sgn * 0.3f * S * w[k]));
            }
            break;
        case Mask: {
            int vc = (int)P.size() / 3;
            if ((int)e.mask.size() != vc) e.mask.assign(vc, 0.0f);
            for (size_t k = 0; k < idx.size(); ++k)
                e.mask[idx[k]] = std::clamp(e.mask[idx[k]] + sgn * S * w[k], 0.0f, 1.0f);
            break;
        }
        default: break;
    }
    if (g_params.autosmooth > 0 && brush != Smooth && brush != Mask && brush != Grab && brush != SnakeHook)
        SmoothVerts(P, idx, w, g_params.autosmooth * 0.5f);
    (void)m;
}

static void CommitSculptLocked(Entity& e, std::vector<float>& P) {
    int vc = (int)P.size() / 3, fc = (int)e.faces.size() / 3;
    std::vector<int> F = e.faces;
    e.SetMesh(P.data(), vc, F.data(), fc);
    if (e.hasPoly && (int)e.poly.v.size() == vc)
        for (int i = 0; i < vc; ++i) e.poly.v[i] = {P[i * 3], P[i * 3 + 1], P[i * 3 + 2]};
}

// Mouse (x, y) -> local hit point and local view direction. False when off the mesh.
static bool SculptHit(const Entity& e, float x, float y, V3& hitLocal, V3& viewLocal, V3& hitWorld) {
    V3 o, d;
    g_vp.Ray(x, y, o, d);
    int tri; float u, v, dist;
    if (!RaycastEntityLocked(e, o, d, tri, u, v, dist)) return false;
    hitLocal = LocalHit(e, tri, u, v);
    hitWorld = o + d * dist;
    viewLocal = norm(VecToLocal(e, d));
    return true;
}

static int SymmetryCount() { return 1 << 3; }

// Screen-space mouse delta at the depth of `atWorld` -> local-space vector.
static V3 ScreenDeltaToLocal(const Entity& e, float dx, float dy, V3 atWorld) {
    V3 r, u, f;
    g_vp.CameraBasis(r, u, f);
    float upp = UnitsPerPixel(atWorld);
    return VecToLocal(e, r * (dx * upp) - u * (dy * upp));
}

extern "C" {

__declspec(dllexport) void Aetheris_Viewport_SetSculptParams(int brush, float radius, float strength, int falloff,
                                                             int symmetry, float autosmooth, int frontOnly) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (brush >= 0 && brush < BrushCount) g_params.brush = brush;
    if (std::isfinite(radius) && radius > 0) g_params.radius = radius;
    if (std::isfinite(strength)) g_params.strength = std::clamp(strength, 0.0f, 1.0f);
    g_params.falloff = std::clamp(falloff, 0, 5);
    g_params.symmetry = symmetry & 7;
    if (std::isfinite(autosmooth)) g_params.autosmooth = std::clamp(autosmooth, 0.0f, 1.0f);
    g_params.frontOnly = frontOnly != 0;
}

// phase 0 = begin (returns 1 if the brush is on the mesh), 1 = move, 2 = end.
// invert: Ctrl (carve / subtract mask); smooth: Shift (temporary Smooth brush).
__declspec(dllexport) int Aetheris_Viewport_SculptStroke(int phase, float x, float y, int invert, int smooth) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = g_vp.Find(phase == 0 ? g_vp.selected : g_stroke.id);
    if (phase == 2) { g_stroke.active = false; g_stroke.grab.clear(); g_stroke.layerDone.clear(); return e ? 1 : 0; }
    if (!e || e->faces.empty()) return 0;
    const float R = LocalRadius(*e, g_params.radius);

    if (phase == 0) {
        V3 c, view, hw;
        if (!SculptHit(*e, x, y, c, view, hw)) return 0;
        g_stroke = Stroke{};
        g_stroke.active = true;
        g_stroke.id = e->id;
        g_stroke.invert = invert != 0;
        g_stroke.smoothOverride = smooth != 0;
        g_stroke.lastX = x; g_stroke.lastY = y;
        g_stroke.anchorWorld = hw;
        SculptBuildTopology(*e);
        g_stroke.origPos = e->positions;
        int vc = (int)e->positions.size() / 3;
        g_stroke.origN.resize(vc);
        for (int i = 0; i < vc; ++i) g_stroke.origN[i] = VertNormal(e->positions, e->faces, i);
        if ((int)e->mask.size() != vc) e->mask.assign(vc, 0.0f);

        if (g_params.brush == Grab && !g_stroke.smoothOverride) {
            // capture the vertices under the brush (and their mirrors) once; they follow the mouse
            for (int m = 0; m < SymmetryCount(); ++m) {
                if ((m & ~g_params.symmetry) != 0) continue;
                Stroke::Capture cap;
                cap.mirror = m;
                Gather(*e, e->positions, MirrorV(c, m), R, MirrorV(view, m), cap.idx, cap.w);
                g_stroke.grab.push_back(std::move(cap));
            }
            return 1;
        }
    }
    if (!g_stroke.active) return 0;

    std::vector<float> P = e->positions;
    int brush = g_stroke.smoothOverride ? Smooth : g_params.brush;

    if (brush == Grab) {
        V3 d = ScreenDeltaToLocal(*e, x - g_stroke.lastX, y - g_stroke.lastY, g_stroke.anchorWorld);
        for (auto& cap : g_stroke.grab)
            for (size_t k = 0; k < cap.idx.size(); ++k) {
                int i = cap.idx[k];
                V3 md = MirrorV(d, cap.mirror) * cap.w[k];
                P[i * 3] += md.x; P[i * 3 + 1] += md.y; P[i * 3 + 2] += md.z;
            }
        g_stroke.lastX = x; g_stroke.lastY = y;
        CommitSculptLocked(*e, P);
        g_stroke.moved = true;
        return 1;
    }
    if (brush == SnakeHook && phase == 1) {
        // pull the region under the previous point along with the mouse; the brush travels with it
        V3 c, view, hw;
        V3 d = ScreenDeltaToLocal(*e, x - g_stroke.lastX, y - g_stroke.lastY, g_stroke.anchorWorld);
        float lx = g_stroke.lastX, ly = g_stroke.lastY;
        if (!SculptHit(*e, lx, ly, c, view, hw)) { g_stroke.lastX = x; g_stroke.lastY = y; return 0; }
        for (int m = 0; m < SymmetryCount(); ++m) {
            if ((m & ~g_params.symmetry) != 0) continue;
            std::vector<int> idx; std::vector<float> w;
            Gather(*e, P, MirrorV(c, m), R, MirrorV(view, m), idx, w);
            V3 md = MirrorV(d, m);
            float s = g_stroke.invert ? 0.5f : 1.0f;
            for (size_t k = 0; k < idx.size(); ++k) {
                int i = idx[k];
                P[i * 3] += md.x * w[k] * s; P[i * 3 + 1] += md.y * w[k] * s; P[i * 3 + 2] += md.z * w[k] * s;
            }
        }
        g_stroke.anchorWorld = XformPoint(e->Model(), c + d);
        g_stroke.lastX = x; g_stroke.lastY = y;
        CommitSculptLocked(*e, P);
        return 1;
    }
    if (brush == SnakeHook) return 1;

    V3 c, view, hw;
    if (!SculptHit(*e, x, y, c, view, hw)) { g_stroke.lastX = x; g_stroke.lastY = y; return 0; }
    for (int m = 0; m < SymmetryCount(); ++m) {
        if ((m & ~g_params.symmetry) != 0) continue;
        DabAt(*e, P, MirrorV(c, m), MirrorV(view, m), R, m);
    }
    g_stroke.lastX = x; g_stroke.lastY = y;
    if (brush != Mask) CommitSculptLocked(*e, P);
    return 1;
}

// Mask operations on the selected entity: 0 clear, 1 invert, 2 fill, 3 smooth the mask.
__declspec(dllexport) int Aetheris_Viewport_SculptMaskOp(int op) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = g_vp.Find(g_vp.selected);
    if (!e) return 0;
    int vc = (int)e->positions.size() / 3;
    if ((int)e->mask.size() != vc) e->mask.assign(vc, 0.0f);
    if (op == 0) std::fill(e->mask.begin(), e->mask.end(), 0.0f);
    else if (op == 1) for (auto& m : e->mask) m = 1 - m;
    else if (op == 2) std::fill(e->mask.begin(), e->mask.end(), 1.0f);
    else if (op == 3) {
        SculptBuildTopology(*e);
        std::vector<float> nm = e->mask;
        for (int i = 0; i < vc; ++i) {
            const auto& nb = g_stroke.nbr[i];
            if (nb.empty()) continue;
            float s = 0;
            for (int j : nb) s += e->mask[j];
            nm[i] = (e->mask[i] + s / nb.size()) * 0.5f;
        }
        e->mask = nm;
    }
    return 1;
}

}  // extern "C"

// Mask overlay: masked triangles darkened in a few alpha steps (drawn after the mesh, sculpt mode only).
static void DrawSculptMaskLocked(Entity& e, const M4& vpm) {
    int vc = (int)e.positions.size() / 3;
    if ((int)e.mask.size() != vc) return;
    bool any = false;
    for (float m : e.mask) if (m > 0.01f) { any = true; break; }
    if (!any) return;
    M4 model = e.Model();
    std::vector<float> buckets[4];
    for (size_t t = 0; t + 2 < e.faces.size(); t += 3) {
        float m = (e.mask[e.faces[t]] + e.mask[e.faces[t + 1]] + e.mask[e.faces[t + 2]]) / 3.0f;
        if (m <= 0.05f) continue;
        int b = std::min(3, (int)(m * 4));
        for (int k = 0; k < 3; ++k) {
            V3 p = XformPoint(model, e.Pos(e.faces[t + k]));
            float d[6] = {p.x, p.y, p.z, 0, 0, 0};
            buckets[b].insert(buckets[b].end(), d, d + 6);
        }
    }
    p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
    p_glUniform1i(g_gl.uLit, 0);
    p_glUniform1f(g_gl.uFade, 0);
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    glDepthMask(GL_FALSE);
    glEnable(GL_POLYGON_OFFSET_FILL);
    glPolygonOffset(-1, -1);
    for (int b = 0; b < 4; ++b) {
        float col[4] = {0.02f, 0.02f, 0.03f, 0.2f + 0.17f * b};
        DrawPrims(GL_TRIANGLES, buckets[b], col);
    }
    glDisable(GL_POLYGON_OFFSET_FILL);
    glDepthMask(GL_TRUE);
}
