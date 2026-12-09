// viewport_edit.inc - Edit Mode API of HENGINEViewport.dll. Included at the end of hengine_viewport.cpp
// (it uses that file's scene state: g_vp, g_mutex, Entity, the math helpers).
//
// Flow (driven by scripts/__boot__.py from mouse/keyboard input):
//   EnterEditMode(id) ... EditSelectAt / EditSelectBox* / EditSelectAll ... EditTransformBegin('G'|'R'|'S')
//   -> EditTransformUpdate(x, y)* -> EditTransformConfirm | EditTransformCancel ... ExitEditMode()
// Operators (extrude, inset, bevel, loop cut, subdivide, merge, delete/dissolve, fill, normals) act on
// the current selection. After a finished operation the caller reads the result with GetEntityPoly and
// sends it to the editor, which records it (undo, project save).

// ── helpers (caller holds g_mutex) ─────────────────────────────────────────────────────────────────
static M4 InverseModel(const Entity& e) {
    V3 s = e.scl;
    V3 is = v3(std::fabs(s.x) > 1e-8f ? 1 / s.x : 0, std::fabs(s.y) > 1e-8f ? 1 / s.y : 0, std::fabs(s.z) > 1e-8f ? 1 / s.z : 0);
    return Mul(Scale(is), Mul(RotAxis(0, -e.rot.x), Mul(RotAxis(1, -e.rot.y), Mul(RotAxis(2, -e.rot.z), Translate(v3(-e.pos.x, -e.pos.y, -e.pos.z))))));
}
static V3 ToV3(hzedit::P3 p) { return v3(p.x, p.y, p.z); }
static hzedit::P3 ToP3(V3 p) { return {p.x, p.y, p.z}; }

// Re-triangulates the polygon mesh into the renderable mesh (same vertex indices).
static void SyncPolyLocked(Entity& e) {
    std::vector<int> tris, triFace;
    e.poly.Triangulate(tris, &triFace);
    std::vector<float> pos;
    pos.reserve(e.poly.v.size() * 3);
    for (auto p : e.poly.v) { pos.push_back(p.x); pos.push_back(p.y); pos.push_back(p.z); }
    if (tris.empty()) {
        // nothing to shade (e.g. only loose edges): keep positions for picking, draw nothing
        e.positions = pos;
        e.faces.clear();
        e.gpuData.clear();
        e.dirty = true;
    } else {
        e.SetMesh(pos.data(), (int)e.poly.v.size(), tris.data(), (int)tris.size() / 3);
    }
    if (g_vp.edit.on && g_vp.edit.id == e.id) g_vp.edit.triFace = triFace;
    g_vp.edit.version++;
}

static Entity* EditEntityLocked() {
    if (!g_vp.edit.on) return nullptr;
    return g_vp.Find(g_vp.edit.id);
}

static float UnitsPerPixel(V3 at) {
    return 2.0f * std::tan(g_vp.fov * kDeg * 0.5f) * len(g_vp.Eye() - at) / std::max(g_vp.height, 1);
}

// true when world point wp isn't hidden behind the entity's own surface (always true in X-ray)
static bool VisibleLocked(const Entity& e, V3 wp) {
    if (g_vp.xray || e.faces.empty()) return true;
    V3 eye = g_vp.Eye(), d = wp - eye;
    float L = len(d);
    if (L < 1e-6f) return true;
    d = d * (1.0f / L);
    int tri; float u, v, dist;
    if (!RaycastEntityLocked(e, eye, d, tri, u, v, dist)) return true;
    return dist >= L * (1.0f - 0.004f) - 1e-4f;
}

struct ScreenPt { float x, y; bool ok; };
static std::vector<ScreenPt> ProjectVertsLocked(const Entity& e, std::vector<V3>* world = nullptr) {
    M4 model = e.Model(), vpm = g_vp.ViewProj();
    std::vector<ScreenPt> out(e.poly.v.size());
    if (world) world->resize(e.poly.v.size());
    for (size_t i = 0; i < e.poly.v.size(); ++i) {
        V3 w = XformPoint(model, ToV3(e.poly.v[i]));
        if (world) (*world)[i] = w;
        out[i].ok = Project(vpm, w, g_vp.width, g_vp.height, out[i].x, out[i].y);
    }
    return out;
}

// nearest visible edge to a pixel, within maxPx; returns false if none
static bool NearestEdgeLocked(const Entity& e, float x, float y, float maxPx, int& a, int& b) {
    std::vector<V3> W;
    auto S = ProjectVertsLocked(e, &W);
    float best = maxPx;
    a = b = -1;
    for (auto ed : e.poly.Edges()) {
        const auto &p = S[ed.first], &q = S[ed.second];
        if (!p.ok || !q.ok) continue;
        float d = DistToSegment(x, y, p.x, p.y, q.x, q.y);
        if (d >= best) continue;
        if (!VisibleLocked(e, (W[ed.first] + W[ed.second]) * 0.5f)) continue;
        best = d; a = ed.first; b = ed.second;
    }
    return a >= 0;
}

// ── modal tools ────────────────────────────────────────────────────────────────────────────────────
static void ApplyTransformLocked(Entity& e, float x, float y) {
    auto& st = g_vp.edit;
    auto& P = e.poly;
    for (size_t i = 0; i < P.v.size() && i < st.backup.v.size(); ++i) P.v[i] = st.backup.v[i];
    M4 M = e.Model(), Mi = InverseModel(e), vpm = g_vp.ViewProj();
    V3 pivot = st.pivotW;
    float psx, psy;
    Project(vpm, pivot, g_vp.width, g_vp.height, psx, psy);
    float upp = UnitsPerPixel(pivot);
    V3 r, u, fwd;
    g_vp.CameraBasis(r, u, fwd);
    V3 A = st.axis == 3 ? norm(st.customAxis) : st.axis >= 0 ? v3(st.axis == 0, st.axis == 1, st.axis == 2) : v3(0, 0, 0);
    float dx = x - st.mx0, dy = y - st.my0;
    auto forSelected = [&](auto fn) {
        const bool prop = st.prop && st.propW.size() == P.v.size();
        for (size_t i = 0; i < P.v.size(); ++i) {
            float wgt = prop ? st.propW[i] : (i < P.vsel.size() && P.vsel[i]) ? 1.0f : 0.0f;
            if (wgt <= 0) continue;
            V3 w = XformPoint(M, ToV3(P.v[i]));
            V3 n = fn(w);
            P.v[i] = ToP3(XformPoint(Mi, wgt >= 1 ? n : w + (n - w) * wgt));
        }
    };
    if (st.tf == 'G') {
        V3 d;
        if (st.axis >= 0) {
            float t;
            if (st.hasNumeric) t = st.numeric;
            else {
                // pixels per world unit along the axis, at the pivot
                float ax, ay;
                Project(vpm, pivot + A, g_vp.width, g_vp.height, ax, ay);
                float sx = ax - psx, sy = ay - psy, l2 = sx * sx + sy * sy;
                t = l2 > 1e-6f ? (dx * sx + dy * sy) / l2 : 0;
            }
            d = A * t;
        } else {
            d = r * (dx * upp) - u * (dy * upp);
        }
        forSelected([&](V3 w) { return w + d; });
    } else if (st.tf == 'S') {
        float d0 = std::hypot(st.mx0 - psx, st.my0 - psy), d1 = std::hypot(x - psx, y - psy);
        float k = st.hasNumeric ? st.numeric : d1 / std::max(d0, 1.0f);
        forSelected([&](V3 w) {
            V3 o = w - pivot;
            if (st.axis >= 0) return w + A * (dot(o, A) * (k - 1));
            return pivot + o * k;
        });
    } else if (st.tf == 'R') {
        float ang;
        if (st.hasNumeric) ang = st.numeric * kDeg;
        else {
            float a0 = std::atan2(st.my0 - psy, st.mx0 - psx), a1 = std::atan2(y - psy, x - psx);
            ang = -(a1 - a0);  // screen y points down: clockwise on screen is a negative angle
        }
        V3 k = st.axis >= 0 ? A : v3(-fwd.x, -fwd.y, -fwd.z);  // free: about the view axis (toward the viewer)
        float c = std::cos(ang), s = std::sin(ang);
        forSelected([&](V3 w) {
            V3 o = w - pivot;
            V3 rot = o * c + cross(k, o) * s + k * (dot(k, o) * (1 - c));  // Rodrigues
            return pivot + rot;
        });
    }
    SyncPolyLocked(e);
}

static void ApplyModalOpLocked(Entity& e, float x, float y) {
    auto& st = g_vp.edit;
    e.poly = st.backup;
    if (st.modal == 4) {
        st.amount = st.hasNumeric ? st.numeric : std::clamp((x - st.mx0) / 200.0f, -1.0f, 1.0f);
        e.poly.LoopCut(st.lcA, st.lcB, st.lcCuts, st.amount);
    } else {
        float upp = UnitsPerPixel(st.pivotW);
        st.amount = st.hasNumeric ? st.numeric : std::hypot(x - st.mx0, y - st.my0) * upp;
        if (st.modal == 2) e.poly.Inset(st.amount, 0, st.individual);
        else e.poly.Bevel(st.amount);
    }
    SyncPolyLocked(e);
}

// Proportional editing weights: 1 for selected verts, smooth falloff (smoothstep) by world distance to
// the nearest selected vert inside propR, 0 beyond. Computed once per transform from the untouched mesh.
static void ComputePropWeightsLocked(Entity& e) {
    auto& st = g_vp.edit;
    st.propW.clear();
    if (!st.prop) return;
    const auto& P = st.backup;
    M4 M = e.Model();
    std::vector<V3> world(P.v.size());
    std::vector<size_t> sel;
    for (size_t i = 0; i < P.v.size(); ++i) {
        world[i] = XformPoint(M, ToV3(P.v[i]));
        if (i < P.vsel.size() && P.vsel[i]) sel.push_back(i);
    }
    st.propW.assign(P.v.size(), 0.0f);
    float R = std::max(st.propR, 1e-4f);
    for (size_t i = 0; i < P.v.size(); ++i) {
        if (i < P.vsel.size() && P.vsel[i]) { st.propW[i] = 1; continue; }
        float best = R * R;
        for (size_t s : sel) {
            V3 d = world[i] - world[s];
            best = std::min(best, dot(d, d));
        }
        float t = 1.0f - std::sqrt(best) / R;
        st.propW[i] = t > 0 ? t * t * (3 - 2 * t) : 0.0f;
    }
}

static void BeginModalLocked(Entity& e, int modal, float x, float y) {
    auto& st = g_vp.edit;
    st.modal = modal;
    st.backup = e.poly;
    st.mx0 = x; st.my0 = y;
    st.hasNumeric = false;
    st.pivotW = XformPoint(e.Model(), ToV3(e.poly.SelectionCenter()));
    if (modal == 1) ComputePropWeightsLocked(e); else st.propW.clear();
}

extern "C" {

// ── polygon meshes ─────────────────────────────────────────────────────────────────────────────────
// faceSizes[i] vertices per face (2 = loose edge); indices concatenated. vsel (optional, vcount bytes)
// restores a vertex selection. Creates the entity if needed. Returns 1 on success.
__declspec(dllexport) int Aetheris_Viewport_SetEntityPoly(const char* id, const float* verts, int vcount,
                                                          const int* faceSizes, int fcount, const int* indices,
                                                          const unsigned char* vsel) {
    if (!id || !*id || !verts || vcount <= 0 || (fcount > 0 && (!faceSizes || !indices))) return 0;
    std::vector<int> sizes(faceSizes, faceSizes + std::max(fcount, 0));
    size_t total = 0;
    for (int n : sizes) { if (n < 2) return 0; total += n; }
    std::vector<int> idx(indices, indices + total);
    for (int i : idx) if (i < 0 || i >= vcount) return 0;
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    Entity* e = g_vp.Find(id);
    if (!e) { Entity n; n.id = id; g_vp.entities.push_back(n); e = &g_vp.entities.back(); }
    e->poly.SetFromPolys(std::vector<float>(verts, verts + (size_t)vcount * 3), sizes, idx);
    e->hasPoly = true;
    if (vsel) for (int i = 0; i < vcount; ++i) e->poly.vsel[i] = vsel[i] ? 1 : 0;
    auto& st = g_vp.edit;
    if (st.on && st.id == e->id) {
        st.modal = 0;
        st.box = false;
        e->poly.Flush(hzedit::SelVert);
        if (st.mode != hzedit::SelVert) e->poly.Flush((hzedit::SelectMode)st.mode);
    }
    SyncPolyLocked(*e);
    return 1;
}

// Two-call pattern: pass null buffers to get the counts. vcount/fcount/icount receive the sizes; face
// sizes include loose edges (size 2). vsel (optional) receives the vertex selection. Returns 1 when the
// entity exists and has (or can be given) a polygon mesh and the buffers were big enough.
__declspec(dllexport) int Aetheris_Viewport_GetEntityPoly(const char* id, float* verts, int maxVerts, int* faceSizes, int maxFaces,
                                                          int* indices, int maxIndices, unsigned char* vsel,
                                                          int* vcount, int* fcount, int* icount) {
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    Entity* e = id ? g_vp.Find(id) : nullptr;
    if (!e) return 0;
    hzedit::PolyMesh tmp;
    const hzedit::PolyMesh* P = &e->poly;
    if (!e->hasPoly) { tmp.SetFromTriangles(e->positions, e->faces); P = &tmp; }
    std::vector<float> v; std::vector<int> s, ix;
    P->GetPolys(v, s, ix);
    if (vcount) *vcount = (int)P->v.size();
    if (fcount) *fcount = (int)s.size();
    if (icount) *icount = (int)ix.size();
    if (!verts || !faceSizes || !indices) return 1;
    if (maxVerts < (int)P->v.size() || maxFaces < (int)s.size() || maxIndices < (int)ix.size()) return 0;
    std::memcpy(verts, v.data(), v.size() * sizeof(float));
    std::memcpy(faceSizes, s.data(), s.size() * sizeof(int));
    std::memcpy(indices, ix.data(), ix.size() * sizeof(int));
    if (vsel) for (size_t i = 0; i < P->v.size(); ++i) vsel[i] = i < P->vsel.size() ? P->vsel[i] : 0;
    return 1;
}

// Pure helper (no scene state): triangulates polygons for callers that need triangles (the editor's
// geometry pipeline). Returns the triangle count, or -1 if outTris is too small / input is bad.
__declspec(dllexport) int HzPoly_Triangulate(const float* verts, int vcount, const int* faceSizes, int fcount,
                                             const int* indices, int* outTris, int maxTris) {
    if (!verts || vcount <= 0 || fcount < 0) return -1;
    size_t total = 0;
    for (int i = 0; i < fcount; ++i) { if (faceSizes[i] < 2) return -1; total += faceSizes[i]; }
    for (size_t i = 0; i < total; ++i) if (indices[i] < 0 || indices[i] >= vcount) return -1;
    hzedit::PolyMesh P;
    P.SetFromPolys(std::vector<float>(verts, verts + (size_t)vcount * 3), std::vector<int>(faceSizes, faceSizes + fcount),
                   std::vector<int>(indices, indices + total));
    std::vector<int> tris;
    P.Triangulate(tris);
    int n = (int)tris.size() / 3;
    if (!outTris) return n;
    if (maxTris < n) return -1;
    std::memcpy(outTris, tris.data(), tris.size() * sizeof(int));
    return n;
}

// Whole-mesh operators for the editor's modifier stack (pure, no viewport state):
//   op 1 = bevel every edge (a = width), op 2 = recalculate normals outside.
// Two-call pattern: with outV == nullptr it only writes outCounts = {verts, faces, indices}; then call
// again with buffers of those sizes. Returns 1 on success, 0 on bad input.
__declspec(dllexport) int HzPoly_Op(int op, float a, const float* verts, int vcount, const int* faceSizes, int fcount,
                                    const int* indices, float* outV, int* outFaceSizes, int* outIdx, int* outCounts) {
    if (!verts || vcount <= 0 || fcount < 0 || !outCounts) return 0;
    size_t total = 0;
    for (int i = 0; i < fcount; ++i) { if (faceSizes[i] < 2) return 0; total += faceSizes[i]; }
    for (size_t i = 0; i < total; ++i) if (indices[i] < 0 || indices[i] >= vcount) return 0;
    hzedit::PolyMesh P;
    P.SetFromPolys(std::vector<float>(verts, verts + (size_t)vcount * 3), std::vector<int>(faceSizes, faceSizes + fcount),
                   std::vector<int>(indices, indices + total));
    if (op == 1) {
        if (!(a > 0)) return 0;
        P.SelectAll(true);
        P.Flush(hzedit::SelEdge);
        P.Bevel(a);
    } else if (op == 2) {
        P.SelectAll(true);
        P.RecalcNormalsOutside();
    } else {
        return 0;
    }
    std::vector<float> v; std::vector<int> fs, idx;
    P.GetPolys(v, fs, idx);
    outCounts[0] = (int)v.size() / 3; outCounts[1] = (int)fs.size(); outCounts[2] = (int)idx.size();
    if (!outV) return 1;
    std::memcpy(outV, v.data(), v.size() * sizeof(float));
    std::memcpy(outFaceSizes, fs.data(), fs.size() * sizeof(int));
    std::memcpy(outIdx, idx.data(), idx.size() * sizeof(int));
    return 1;
}

// ── mode ───────────────────────────────────────────────────────────────────────────────────────────
__declspec(dllexport) int Aetheris_Viewport_EnterEditMode(const char* id) {
    if (!id) return 0;
    std::string s(id);
    if (s == "CameraNode" || s == "LightNode" || s == "SkyNode" || s == "RainNode" || s == "SnowNode" || s == "LightningNode" || s == "FogNode" || s == "WindNode" || s == "MoonNode" || s == "GravityNode" || s == "TornadoNode" || s == "StormNode") return 0;
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    Entity* e = g_vp.Find(s);
    if (!e || (e->positions.empty() && !e->hasPoly)) return 0;
    if (!e->hasPoly) {
        e->poly.SetFromTriangles(e->positions, e->faces);
        e->hasPoly = true;
    }
    auto& st = g_vp.edit;
    st.on = true;
    st.id = s;
    st.modal = 0;
    st.box = false;
    g_vp.selected = s;
    g_vp.dragging = false;
    if (e->poly.SelectedVertCount() == 0) e->poly.SelectAll(true);  // like Blender's default cube
    e->poly.Flush((hzedit::SelectMode)st.mode);
    SyncPolyLocked(*e);
    return 1;
}

__declspec(dllexport) void Aetheris_Viewport_ExitEditMode() {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto& st = g_vp.edit;
    if (Entity* e = EditEntityLocked()) {
        if (st.modal) { e->poly = st.backup; SyncPolyLocked(*e); }
    }
    st.on = false;
    st.modal = 0;
    st.box = false;
}

// out[9]: vertices, edges, faces, selected vertices, selected edges, selected faces, select mode,
// in edit mode (0/1), modal tool (0 none, 1 transform, 2 inset, 3 bevel, 4 loop slide). Returns version.
__declspec(dllexport) int Aetheris_Viewport_EditGetInfo(int* out9) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto& st = g_vp.edit;
    Entity* e = EditEntityLocked();
    if (out9) {
        std::memset(out9, 0, 9 * sizeof(int));
        if (e) {
            const auto& P = e->poly;
            out9[0] = (int)P.v.size(); out9[1] = (int)P.Edges().size(); out9[2] = (int)P.f.size();
            out9[3] = P.SelectedVertCount(); out9[4] = (int)P.esel.size(); out9[5] = (int)P.SelectedFaces().size();
        }
        out9[6] = st.mode; out9[7] = st.on ? 1 : 0; out9[8] = st.modal;
    }
    return (int)st.version;
}

__declspec(dllexport) void Aetheris_Viewport_EditSetSelectMode(int mode) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (mode < 0 || mode > 2) return;
    g_vp.edit.mode = mode;
    if (Entity* e = EditEntityLocked()) { e->poly.Flush((hzedit::SelectMode)mode); g_vp.edit.version++; }
}

// ── selection ──────────────────────────────────────────────────────────────────────────────────────
// Click select. extend = Shift (toggle), loop = Alt (edge loop / face loop). Returns 1 if something was hit.
__declspec(dllexport) int Aetheris_Viewport_EditSelectAt(float x, float y, int extend, int loop) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = EditEntityLocked();
    if (!e) return 0;
    auto& P = e->poly;
    auto& st = g_vp.edit;
    auto mode = (hzedit::SelectMode)st.mode;
    int hit = 0;
    if (loop) {
        int a, b;
        if (NearestEdgeLocked(*e, x, y, 14, a, b)) { P.SelectEdgeLoop(a, b, mode, extend != 0); hit = 1; }
    } else if (mode == hzedit::SelVert) {
        std::vector<V3> W;
        auto S = ProjectVertsLocked(*e, &W);
        float best = 16 * 16;
        int bi = -1;
        for (size_t i = 0; i < S.size(); ++i) {
            if (!S[i].ok) continue;
            float d = (S[i].x - x) * (S[i].x - x) + (S[i].y - y) * (S[i].y - y);
            if (d < best && VisibleLocked(*e, W[i])) { best = d; bi = (int)i; }
        }
        if (bi >= 0) {
            bool was = P.vsel[bi] != 0;
            if (!extend) P.SelectAll(false);
            P.vsel[bi] = extend ? !was : 1;
            P.Flush(hzedit::SelVert);
            hit = 1;
        }
    } else if (mode == hzedit::SelEdge) {
        int a, b;
        if (NearestEdgeLocked(*e, x, y, 12, a, b)) {
            hzedit::Edge ed = hzedit::MakeEdge(a, b);
            bool was = P.esel.count(ed) > 0;
            if (!extend) P.SelectAll(false);
            if (extend && was) P.esel.erase(ed); else P.esel.insert(ed);
            P.Flush(hzedit::SelEdge);
            hit = 1;
        }
    } else {
        int fi = -1;
        V3 o, d;
        g_vp.Ray(x, y, o, d);
        int tri; float u, v, dist;
        if (!g_vp.xray && RaycastEntityLocked(*e, o, d, tri, u, v, dist) && tri < (int)st.triFace.size()) fi = st.triFace[tri];
        if (fi < 0) {
            // x-ray (or a miss): nearest face centre on screen
            M4 model = e->Model(), vpm = g_vp.ViewProj();
            float best = 20 * 20;
            for (int k = 0; k < (int)P.f.size(); ++k) {
                float sx, sy;
                if (!Project(vpm, XformPoint(model, ToV3(P.FaceCenter(k))), g_vp.width, g_vp.height, sx, sy)) continue;
                float dd = (sx - x) * (sx - x) + (sy - y) * (sy - y);
                if (dd < best) { best = dd; fi = k; }
            }
        }
        if (fi >= 0) {
            bool was = P.fsel[fi] != 0;
            if (!extend) P.SelectAll(false);
            P.fsel[fi] = extend ? !was : 1;
            P.Flush(hzedit::SelFace);
            hit = 1;
        }
    }
    if (!hit && !extend) P.SelectAll(false);
    st.version++;
    return hit;
}

// Box select: Begin/Update draw the rectangle; End applies it. op: 0 replace, 1 add (Shift), 2 subtract (Ctrl).
__declspec(dllexport) void Aetheris_Viewport_EditBoxBegin(float x, float y) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto& st = g_vp.edit;
    st.box = true;
    st.bx0 = st.bx1 = x; st.by0 = st.by1 = y;
}
__declspec(dllexport) void Aetheris_Viewport_EditBoxUpdate(float x, float y) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.edit.bx1 = x; g_vp.edit.by1 = y;
}
__declspec(dllexport) int Aetheris_Viewport_EditBoxEnd(int op) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto& st = g_vp.edit;
    st.box = false;
    Entity* e = EditEntityLocked();
    if (!e) return 0;
    auto& P = e->poly;
    float x0 = std::min(st.bx0, st.bx1), x1 = std::max(st.bx0, st.bx1), y0 = std::min(st.by0, st.by1), y1 = std::max(st.by0, st.by1);
    if (op == 0) P.SelectAll(false);
    std::vector<V3> W;
    auto S = ProjectVertsLocked(*e, &W);
    auto inside = [&](int i) { return S[i].ok && S[i].x >= x0 && S[i].x <= x1 && S[i].y >= y0 && S[i].y <= y1 && VisibleLocked(*e, W[i]); };
    std::vector<char> in(S.size());
    for (size_t i = 0; i < S.size(); ++i) in[i] = inside((int)i);
    int n = 0;
    auto mode = (hzedit::SelectMode)st.mode;
    if (mode == hzedit::SelVert) {
        for (size_t i = 0; i < in.size(); ++i) if (in[i]) { P.vsel[i] = op == 2 ? 0 : 1; ++n; }
        P.Flush(hzedit::SelVert);
    } else if (mode == hzedit::SelEdge) {
        for (auto ed : P.Edges()) {
            if (!in[ed.first] || !in[ed.second]) continue;
            if (op == 2) P.esel.erase(ed); else P.esel.insert(ed);
            ++n;
        }
        P.Flush(hzedit::SelEdge);
    } else {
        M4 model = e->Model(), vpm = g_vp.ViewProj();
        for (int k = 0; k < (int)P.f.size(); ++k) {
            V3 w = XformPoint(model, ToV3(P.FaceCenter(k)));
            float sx, sy;
            if (!Project(vpm, w, g_vp.width, g_vp.height, sx, sy) || sx < x0 || sx > x1 || sy < y0 || sy > y1) continue;
            if (!VisibleLocked(*e, w)) continue;
            P.fsel[k] = op == 2 ? 0 : 1;
            ++n;
        }
        P.Flush(hzedit::SelFace);
    }
    st.version++;
    return n;
}

// action: 0 deselect all, 1 select all, 2 toggle (Blender's A with nothing / something selected), 3 invert,
// 4 select linked, 5 more, 6 less
__declspec(dllexport) void Aetheris_Viewport_EditSelectAll(int action) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = EditEntityLocked();
    if (!e) return;
    auto& P = e->poly;
    auto mode = (hzedit::SelectMode)g_vp.edit.mode;
    switch (action) {
        case 0: P.SelectAll(false); break;
        case 1: P.SelectAll(true); P.Flush(mode); break;
        case 2: { bool any = P.SelectedVertCount() > 0; P.SelectAll(!any); if (!any) P.Flush(mode); break; }
        case 3: P.InvertSelection(mode); break;
        case 4: P.SelectLinked(mode); break;
        case 5: P.SelectMore(mode); break;
        case 6: P.SelectLess(mode); break;
        default: break;
    }
    g_vp.edit.version++;
}

// Programmatic selection (scripts, tests): elements of `mode` by index; edges are index pairs.
__declspec(dllexport) void Aetheris_Viewport_EditSelectIndices(int mode, const int* idx, int count, int extend) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = EditEntityLocked();
    if (!e || !idx) return;
    auto& P = e->poly;
    if (!extend) P.SelectAll(false);
    if (mode == hzedit::SelVert) { for (int i = 0; i < count; ++i) if (idx[i] >= 0 && idx[i] < (int)P.v.size()) P.vsel[idx[i]] = 1; }
    else if (mode == hzedit::SelEdge) { for (int i = 0; i + 1 < count * 2; i += 2) P.esel.insert(hzedit::MakeEdge(idx[i], idx[i + 1])); }
    else { for (int i = 0; i < count; ++i) if (idx[i] >= 0 && idx[i] < (int)P.f.size()) P.fsel[idx[i]] = 1; }
    P.Flush((hzedit::SelectMode)mode);
    if (g_vp.edit.mode != mode) P.Flush((hzedit::SelectMode)g_vp.edit.mode);
    g_vp.edit.version++;
}

// ── modal tools ────────────────────────────────────────────────────────────────────────────────────
// Starts G ('G'), R ('R') or S ('S') on the selection at mouse (x, y). Returns 0 with nothing selected.
__declspec(dllexport) int Aetheris_Viewport_EditTransformBegin(int tool, float x, float y) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = EditEntityLocked();
    if (!e || e->poly.SelectedVertCount() == 0 || (tool != 'G' && tool != 'R' && tool != 'S')) return 0;
    BeginModalLocked(*e, 1, x, y);
    g_vp.edit.tf = (char)tool;
    g_vp.edit.axis = -1;
    return 1;
}
// axis: -1 free, 0/1/2 X/Y/Z; pressing the same axis again frees it (Blender's X then X)
__declspec(dllexport) void Aetheris_Viewport_EditTransformAxis(int axis) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto& st = g_vp.edit;
    st.axis = (axis == st.axis) ? -1 : std::clamp(axis, -1, 3);
}
// typed value: distance for G (with an axis), factor for S, degrees for R, amount for inset/bevel/slide
// Proportional editing on/off and radius. During a G/R/S transform the weights are rebuilt and the
// transform re-applied at the last mouse position, so the radius can be changed live (PageUp / PageDown).
__declspec(dllexport) void Aetheris_Viewport_EditSetProportional(int on, float radius, float x, float y) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto& st = g_vp.edit;
    st.prop = on != 0;
    if (std::isfinite(radius) && radius > 1e-3f) st.propR = std::min(radius, 1000.0f);
    Entity* e = g_vp.Find(st.id);
    if (e && st.modal == 1) { ComputePropWeightsLocked(*e); ApplyTransformLocked(*e, x, y); }
}

__declspec(dllexport) void Aetheris_Viewport_EditModalNumeric(float value, int has) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.edit.hasNumeric = has != 0 && std::isfinite(value);
    g_vp.edit.numeric = value;
}
__declspec(dllexport) void Aetheris_Viewport_EditModalUpdate(float x, float y) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = EditEntityLocked();
    if (!e) return;
    if (g_vp.edit.modal == 1) ApplyTransformLocked(*e, x, y);
    else if (g_vp.edit.modal >= 2) ApplyModalOpLocked(*e, x, y);
}
__declspec(dllexport) void Aetheris_Viewport_EditModalConfirm() {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.edit.modal = 0;
    g_vp.edit.backup.Clear();
}
__declspec(dllexport) void Aetheris_Viewport_EditModalCancel() {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto& st = g_vp.edit;
    Entity* e = EditEntityLocked();
    if (e && st.modal) { e->poly = st.backup; SyncPolyLocked(*e); }
    st.modal = 0;
    st.backup.Clear();
}

// Extrude, then G along the extrusion normal (or free for vertices). Returns 0 with nothing selected.
__declspec(dllexport) int Aetheris_Viewport_EditExtrude(float x, float y) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = EditEntityLocked();
    if (!e || e->poly.SelectedVertCount() == 0) return 0;
    hzedit::P3 n = e->poly.Extrude((hzedit::SelectMode)g_vp.edit.mode);
    SyncPolyLocked(*e);
    BeginModalLocked(*e, 1, x, y);
    auto& st = g_vp.edit;
    st.tf = 'G';
    V3 wn = XformPoint(e->Model(), ToV3(n)) - XformPoint(e->Model(), v3(0, 0, 0));
    if (len(wn) > 1e-6f) { st.axis = 3; st.customAxis = norm(wn); } else st.axis = -1;
    return 1;
}
// Interactive inset (I) / bevel (Ctrl+B): the amount follows the mouse's distance from the start point.
__declspec(dllexport) int Aetheris_Viewport_EditInsetBegin(float x, float y, int individual) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = EditEntityLocked();
    if (!e || e->poly.SelectedFaces().empty()) return 0;
    BeginModalLocked(*e, 2, x, y);
    g_vp.edit.individual = individual != 0;
    return 1;
}
__declspec(dllexport) int Aetheris_Viewport_EditBevelBegin(float x, float y) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = EditEntityLocked();
    if (!e || e->poly.esel.empty()) return 0;
    BeginModalLocked(*e, 3, x, y);
    return 1;
}
// Loop cut (Ctrl+R) through the edge nearest the mouse, then slide it with the mouse.
__declspec(dllexport) int Aetheris_Viewport_EditLoopCutBegin(float x, float y, int cuts) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = EditEntityLocked();
    if (!e) return 0;
    int a, b;
    if (!NearestEdgeLocked(*e, x, y, 30, a, b)) return 0;
    BeginModalLocked(*e, 4, x, y);
    auto& st = g_vp.edit;
    st.lcA = a; st.lcB = b; st.lcCuts = std::clamp(cuts, 1, 64);
    ApplyModalOpLocked(*e, x, y);
    return 1;
}

// ── direct operators (no mouse) ────────────────────────────────────────────────────────────────────
// op: 1 extrude (no move), 2 inset(a, b=depth, c=individual), 3 bevel(a), 4 loop cut on edge (c, d) with
// (int)a cuts and slide b, 5 subdivide((int)a), 6 merge at centre, 7 merge collapse, 8 merge by distance(a),
// 9 delete verts, 10 delete edges, 11 delete faces, 12 delete only faces, 13 dissolve verts,
// 14 dissolve edges, 15 dissolve faces, 16 fill, 17 flip normals, 18 recalc normals outside,
// 19 translate selection by (a, b, c) local, 20 duplicate (Shift+D, no move), 21 bridge edge loops,
// 22 unsubdivide ((int)a iterations; 0 = the selection isn't a subdivided quad grid).
// Returns 1 if the mesh changed (for merge by distance: the number of removed vertices).
__declspec(dllexport) int Aetheris_Viewport_EditOp(int op, float a, float b, float c, float d) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = EditEntityLocked();
    if (!e || g_vp.edit.modal) return 0;
    auto& P = e->poly;
    auto mode = (hzedit::SelectMode)g_vp.edit.mode;
    int result = 1;
    switch (op) {
        case 1: P.Extrude(mode); break;
        case 2: P.Inset(a, b, c != 0); break;
        case 3: P.Bevel(a); break;
        case 4: P.LoopCut((int)c, (int)d, (int)a, b); break;
        case 5: P.Subdivide(std::max(1, (int)a)); break;
        case 6: P.MergeAtCenter(); break;
        case 7: P.MergeCollapse(); break;
        case 8: result = P.MergeByDistance(a > 0 ? a : 0.0001f); break;
        case 9: P.DeleteVerts(); break;
        case 10: P.DeleteEdges(); break;
        case 11: P.DeleteFaces(); break;
        case 12: P.DeleteOnlyFaces(); break;
        case 13: P.DissolveVerts(); break;
        case 14: P.DissolveEdges(); break;
        case 15: P.DissolveFaces(); break;
        case 16: result = P.Fill() ? 1 : 0; break;
        case 17: P.FlipNormals(); break;
        case 18: P.RecalcNormalsOutside(); break;
        case 19: P.TranslateSelected({a, b, c}); break;
        case 21: result = P.BridgeEdgeLoops() ? 1 : 0; break;
        case 22: result = P.Unsubdivide(std::max(1, (int)a)) ? 1 : 0; break;
        case 20: {
            // duplicate: copy the selected faces (and their vertices) as a separate piece
            auto faces = P.SelectedFaces();
            if (faces.empty()) { result = 0; break; }
            std::map<int, int> nv;
            std::vector<std::vector<int>> nf;
            for (int fi : faces) {
                std::vector<int> L;
                for (int i : P.f[fi]) {
                    auto it = nv.find(i);
                    if (it == nv.end()) { P.v.push_back(P.v[i]); it = nv.emplace(i, (int)P.v.size() - 1).first; }
                    L.push_back(it->second);
                }
                nf.push_back(L);
            }
            P.SelectAll(false);
            for (auto& L : nf) { P.f.push_back(L); }
            P.vsel.resize(P.v.size(), 0);
            P.fsel.resize(P.f.size(), 0);
            for (size_t k = P.f.size() - nf.size(); k < P.f.size(); ++k) P.fsel[k] = 1;
            P.Flush(hzedit::SelFace);
            if (mode != hzedit::SelFace) P.Flush(mode == hzedit::SelEdge ? hzedit::SelEdge : hzedit::SelVert);
            break;
        }
        default: result = 0; break;
    }
    SyncPolyLocked(*e);
    return result;
}

}  // extern "C"

// ── Knife (K) ──────────────────────────────────────────────────────────────────────────────────────
// The engine collects clicked screen points; EditKnifeSet shows the polyline (and the rubber band to the
// cursor), EditKnifeCut cuts. Each segment defines a plane through the eye and its two view rays; every
// front-facing face (all faces with cut-through) that the plane crosses within the segment's screen span is
// split along it, and the edges it crosses get a new vertex (shared with the neighbouring faces).
extern "C" {

__declspec(dllexport) void Aetheris_Viewport_EditKnifeSet(const float* pts, int n, float cx, float cy, int on) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto& st = g_vp.edit;
    st.knifeOn = on != 0;
    st.knife.assign(pts, pts + std::max(n, 0) * 2);
    st.kcx = cx; st.kcy = cy;
}

__declspec(dllexport) int Aetheris_Viewport_EditKnifeCut(const float* pts, int n, int through) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto& st = g_vp.edit;
    st.knifeOn = false;
    st.knife.clear();
    Entity* e = EditEntityLocked();
    if (!e || st.modal || n < 2) return 0;
    auto& P = e->poly;
    M4 model = e->Model(), vpm = g_vp.ViewProj();
    V3 eye = g_vp.Eye();
    std::vector<int> cutVerts;
    int cuts = 0;
    for (int s = 0; s + 1 < n; ++s) {
        float x0 = pts[s * 2], y0 = pts[s * 2 + 1], x1 = pts[s * 2 + 2], y1 = pts[s * 2 + 3];
        float sl2 = (x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0);
        if (sl2 < 1.0f) continue;
        V3 o0, d0, o1, d1;
        g_vp.Ray(x0, y0, o0, d0);
        g_vp.Ray(x1, y1, o1, d1);
        V3 pn = cross(d0, (o1 + d1) - o0);
        if (len(pn) < 1e-9f) continue;
        pn = norm(pn);
        auto W = [&](int i) { return XformPoint(model, ToV3(P.v[i])); };
        // screen parameter of a world point along the segment (in 0..1 = inside)
        auto along = [&](V3 w) {
            float sx, sy;
            if (!Project(vpm, w, g_vp.width, g_vp.height, sx, sy)) return -1.0f;
            return ((sx - x0) * (x1 - x0) + (sy - y0) * (y1 - y0)) / sl2;
        };
        std::map<hzedit::Edge, int> made;   // edge -> new vertex (this segment)
        size_t faceCount = P.f.size();
        for (size_t fi = 0; fi < faceCount; ++fi) {
            const auto L = P.f[fi];
            int m = (int)L.size();
            if (m < 3) continue;
            // world normal (Newell) and centre
            V3 nrm = v3(0, 0, 0), c = v3(0, 0, 0);
            std::vector<V3> w(m);
            for (int i = 0; i < m; ++i) { w[i] = W(L[i]); c = c + w[i]; }
            c = c * (1.0f / m);
            for (int i = 0; i < m; ++i) {
                V3 a = w[i], b = w[(i + 1) % m];
                nrm.x += (a.y - b.y) * (a.z + b.z); nrm.y += (a.z - b.z) * (a.x + b.x); nrm.z += (a.x - b.x) * (a.y + b.y);
            }
            if (!through && dot(nrm, eye - c) <= 0) continue;
            std::vector<float> d(m);
            for (int i = 0; i < m; ++i) d[i] = dot(pn, w[i] - o0);
            // crossing sites: (vertex index) or (edge i..i+1, t)
            struct Site { int vtx; int ei; float t; V3 pos; };
            std::vector<Site> sites;
            const float eps = 1e-5f;
            for (int i = 0; i < m; ++i) {
                int j = (i + 1) % m;
                if (std::fabs(d[i]) <= eps) { sites.push_back({L[i], -1, 0, w[i]}); continue; }
                if (std::fabs(d[j]) <= eps) continue;
                if ((d[i] < 0) != (d[j] < 0)) {
                    float t = d[i] / (d[i] - d[j]);
                    sites.push_back({-1, i, t, w[i] + (w[j] - w[i]) * t});
                }
            }
            if (sites.size() != 2) continue;
            float t0 = along(sites[0].pos), t1 = along(sites[1].pos);
            if (t0 < -0.02f || t0 > 1.02f || t1 < -0.02f || t1 > 1.02f) continue;
            int vid[2];
            for (int k = 0; k < 2; ++k) {
                if (sites[k].vtx >= 0) { vid[k] = sites[k].vtx; continue; }
                int a = L[sites[k].ei], b = L[(sites[k].ei + 1) % m];
                auto key = hzedit::MakeEdge(a, b);
                auto it = made.find(key);
                if (it != made.end()) { vid[k] = it->second; continue; }
                hzedit::P3 pa = P.v[a], pb = P.v[b];
                float t = sites[k].t;
                vid[k] = made[key] = P.SplitEdge(a, b, pa + (pb - pa) * t);
                cutVerts.push_back(vid[k]);
            }
            if (P.SplitFace((int)fi, vid[0], vid[1])) {
                ++cuts;
                cutVerts.push_back(vid[0]); cutVerts.push_back(vid[1]);
            }
        }
    }
    if (cuts == 0) { SyncPolyLocked(*e); return 0; }
    P.vsel.resize(P.v.size(), 0);
    P.fsel.resize(P.f.size(), 0);
    P.SelectAll(false);
    for (int i : cutVerts) P.vsel[i] = 1;
    P.Flush(hzedit::SelVert);
    if (st.mode != hzedit::SelVert) P.Flush((hzedit::SelectMode)st.mode == hzedit::SelEdge ? hzedit::SelEdge : hzedit::SelVert);
    SyncPolyLocked(*e);
    return cuts;
}

}  // extern "C"
