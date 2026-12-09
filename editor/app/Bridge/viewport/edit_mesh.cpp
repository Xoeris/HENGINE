// edit_mesh.cpp - see edit_mesh.h.
#include "edit_mesh.h"

#include <algorithm>
#include <cmath>
#include <functional>
#include <numeric>
#include <queue>
#include <unordered_map>

namespace hzedit {

float Dot(P3 a, P3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
P3 Cross(P3 a, P3 b) { return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x}; }
float Length(P3 a) { return std::sqrt(Dot(a, a)); }
P3 Normalize(P3 a) { float l = Length(a); return l > 1e-12f ? a * (1.0f / l) : a; }

static const float kPi = 3.14159265358979f;

// ── small helpers ──────────────────────────────────────────────────────────────────────────────────
static int IndexIn(const std::vector<int>& loop, int v) {
    for (size_t i = 0; i < loop.size(); ++i) if (loop[i] == v) return (int)i;
    return -1;
}
static P3 NewellNormal(const std::vector<P3>& pts) {
    P3 n{};
    for (size_t i = 0; i < pts.size(); ++i) {
        P3 a = pts[i], b = pts[(i + 1) % pts.size()];
        n.x += (a.y - b.y) * (a.z + b.z);
        n.y += (a.z - b.z) * (a.x + b.x);
        n.z += (a.x - b.x) * (a.y + b.y);
    }
    return Normalize(n);
}

// Drops repeated consecutive indices (including the wrap) and faces left with < 3 vertices.
static void CleanFaces(PolyMesh& m, std::vector<char>* keepSel = nullptr) {
    std::vector<std::vector<int>> nf;
    std::vector<char> ns;
    for (size_t fi = 0; fi < m.f.size(); ++fi) {
        std::vector<int> loop;
        for (int x : m.f[fi]) if (loop.empty() || loop.back() != x) loop.push_back(x);
        while (loop.size() > 1 && loop.front() == loop.back()) loop.pop_back();
        std::vector<int> uniq = loop;
        std::sort(uniq.begin(), uniq.end());
        if (loop.size() < 3 || std::unique(uniq.begin(), uniq.end()) - uniq.begin() < 3) continue;
        nf.push_back(loop);
        ns.push_back(fi < m.fsel.size() ? m.fsel[fi] : 0);
    }
    m.f.swap(nf);
    m.fsel.swap(ns);
    (void)keepSel;
    // loose edges: drop degenerate ones, duplicates, and ones now covered by a face
    std::set<Edge> faceEdges;
    for (auto& loop : m.f)
        for (size_t i = 0; i < loop.size(); ++i) faceEdges.insert(MakeEdge(loop[i], loop[(i + 1) % loop.size()]));
    std::set<Edge> seen;
    std::vector<Edge> nl;
    for (auto e : m.loose) {
        e = MakeEdge(e.first, e.second);
        if (e.first == e.second || faceEdges.count(e) || !seen.insert(e).second) continue;
        nl.push_back(e);
    }
    m.loose.swap(nl);
}

static void FixSelSizes(PolyMesh& m) {
    m.vsel.resize(m.v.size(), 0);
    m.fsel.resize(m.f.size(), 0);
}

// ── building / queries ─────────────────────────────────────────────────────────────────────────────
void PolyMesh::Clear() { v.clear(); f.clear(); loose.clear(); vsel.clear(); fsel.clear(); esel.clear(); }

void PolyMesh::SetFromPolys(const std::vector<float>& verts, const std::vector<int>& faceSizes, const std::vector<int>& indices) {
    Clear();
    for (size_t i = 0; i + 2 < verts.size(); i += 3) v.push_back({verts[i], verts[i + 1], verts[i + 2]});
    size_t k = 0;
    for (int n : faceSizes) {
        if (n == 2 && k + 2 <= indices.size()) { loose.push_back(MakeEdge(indices[k], indices[k + 1])); k += 2; continue; }
        if (n < 3 || k + n > indices.size()) break;
        f.emplace_back(indices.begin() + k, indices.begin() + k + n);
        k += n;
    }
    FixSelSizes(*this);
}

void PolyMesh::SetFromTriangles(const std::vector<float>& verts, const std::vector<int>& tris, float maxAngleDeg) {
    Clear();
    for (size_t i = 0; i + 2 < verts.size(); i += 3) v.push_back({verts[i], verts[i + 1], verts[i + 2]});
    std::vector<std::vector<int>> t;
    for (size_t i = 0; i + 2 < tris.size(); i += 3) t.push_back({tris[i], tris[i + 1], tris[i + 2]});
    // candidate pairs across shared edges
    std::map<Edge, std::vector<int>> ef;
    for (int i = 0; i < (int)t.size(); ++i)
        for (int k = 0; k < 3; ++k) ef[MakeEdge(t[i][k], t[i][(k + 1) % 3])].push_back(i);
    struct Cand { float score; int a, b; std::vector<int> quad; };
    std::vector<Cand> cands;
    const float cosMax = std::cos(maxAngleDeg * kPi / 180.0f);
    for (auto& [e, fs] : ef) {
        if (fs.size() != 2) continue;
        int ta = fs[0], tb = fs[1];
        // rotate so the shared edge is (x -> y) in ta
        std::vector<int> A = t[ta], B = t[tb];
        int ia = -1;
        for (int k = 0; k < 3; ++k) if (MakeEdge(A[k], A[(k + 1) % 3]) == e) ia = k;
        int x = A[ia], y = A[(ia + 1) % 3], c = A[(ia + 2) % 3];
        int ib = IndexIn(B, y);
        if (ib < 0 || B[(ib + 1) % 3] != x) continue;  // inconsistent winding
        int d = B[(ib + 2) % 3];
        std::vector<int> quad = {y, c, x, d};
        std::vector<P3> q;
        for (int i : quad) q.push_back(v[i]);
        P3 na = NewellNormal({v[A[0]], v[A[1]], v[A[2]]}), nb = NewellNormal({v[B[0]], v[B[1]], v[B[2]]});
        if (Dot(na, nb) < cosMax) continue;
        P3 n = Normalize(na + nb);
        float dev = 0;
        bool convex = true;
        for (int k = 0; k < 4; ++k) {
            P3 p = q[(k + 3) % 4], cur = q[k], nx = q[(k + 1) % 4];
            P3 e1 = Normalize(cur - p), e2 = Normalize(nx - cur);
            if (Dot(Cross(e1, e2), n) <= 1e-6f) convex = false;
            float ang = std::acos(std::clamp(Dot(Normalize(p - cur), Normalize(nx - cur)), -1.0f, 1.0f));
            dev += std::fabs(ang - kPi / 2);
        }
        if (!convex) continue;
        cands.push_back({dev, ta, tb, quad});
    }
    std::sort(cands.begin(), cands.end(), [](const Cand& p, const Cand& q) { return p.score < q.score; });
    std::vector<char> used(t.size(), 0);
    for (auto& c : cands) {
        if (used[c.a] || used[c.b]) continue;
        used[c.a] = used[c.b] = 1;
        f.push_back(c.quad);
    }
    for (int i = 0; i < (int)t.size(); ++i) if (!used[i]) f.push_back(t[i]);
    FixSelSizes(*this);
}

void PolyMesh::GetPolys(std::vector<float>& verts, std::vector<int>& faceSizes, std::vector<int>& indices) const {
    verts.clear(); faceSizes.clear(); indices.clear();
    for (auto p : v) { verts.push_back(p.x); verts.push_back(p.y); verts.push_back(p.z); }
    for (auto& loop : f) { faceSizes.push_back((int)loop.size()); indices.insert(indices.end(), loop.begin(), loop.end()); }
    for (auto e : loose) { faceSizes.push_back(2); indices.push_back(e.first); indices.push_back(e.second); }
}

void TriangulatePolygon(const std::vector<P3>& pts, std::vector<int>& out) {
    out.clear();
    int n = (int)pts.size();
    if (n < 3) return;
    if (n == 3) { out = {0, 1, 2}; return; }
    P3 nrm = NewellNormal(pts);
    // project onto the plane: drop the dominant normal axis
    int ax = std::fabs(nrm.x) > std::fabs(nrm.y) ? (std::fabs(nrm.x) > std::fabs(nrm.z) ? 0 : 2) : (std::fabs(nrm.y) > std::fabs(nrm.z) ? 1 : 2);
    std::vector<float> X(n), Y(n);
    for (int i = 0; i < n; ++i) {
        const P3& p = pts[i];
        if (ax == 0) { X[i] = p.y; Y[i] = p.z; }
        else if (ax == 1) { X[i] = p.z; Y[i] = p.x; }
        else { X[i] = p.x; Y[i] = p.y; }
    }
    float s = (ax == 0 ? nrm.x : ax == 1 ? nrm.y : nrm.z) >= 0 ? 1.0f : -1.0f;  // orientation of the projection
    auto area2 = [&](int a, int b, int c) { return s * ((X[b] - X[a]) * (Y[c] - Y[a]) - (X[c] - X[a]) * (Y[b] - Y[a])); };
    std::vector<int> idx(n);
    std::iota(idx.begin(), idx.end(), 0);
    int guard = 0;
    while (idx.size() > 3 && guard++ < 10000) {
        bool clipped = false;
        int m = (int)idx.size();
        for (int i = 0; i < m; ++i) {
            int a = idx[(i + m - 1) % m], b = idx[i], c = idx[(i + 1) % m];
            if (area2(a, b, c) <= 1e-12f) continue;  // reflex or degenerate
            bool inside = false;
            for (int j = 0; j < m && !inside; ++j) {
                int p = idx[j];
                if (p == a || p == b || p == c) continue;
                if (area2(a, b, p) >= 0 && area2(b, c, p) >= 0 && area2(c, a, p) >= 0) inside = true;
            }
            if (inside) continue;
            out.insert(out.end(), {a, b, c});
            idx.erase(idx.begin() + i);
            clipped = true;
            break;
        }
        if (!clipped) break;  // numerically awkward polygon: fall back to a fan below
    }
    if (idx.size() == 3) out.insert(out.end(), {idx[0], idx[1], idx[2]});
    else for (size_t i = 1; i + 1 < idx.size(); ++i) out.insert(out.end(), {idx[0], idx[i], idx[i + 1]});
}

void PolyMesh::Triangulate(std::vector<int>& tris, std::vector<int>* triFace) const {
    tris.clear();
    if (triFace) triFace->clear();
    std::vector<P3> pts;
    std::vector<int> local;
    for (int fi = 0; fi < (int)f.size(); ++fi) {
        const auto& loop = f[fi];
        pts.clear();
        for (int i : loop) pts.push_back(v[i]);
        if (loop.size() == 4) {
            // split a quad along its shorter diagonal when that keeps both halves facing the same way
            P3 n = NewellNormal(pts);
            bool d02 = Length(pts[0] - pts[2]) <= Length(pts[1] - pts[3]);
            auto ok = [&](int a, int b, int c) { return Dot(Cross(pts[b] - pts[a], pts[c] - pts[a]), n) > 0; };
            if (d02 && !(ok(0, 1, 2) && ok(0, 2, 3))) d02 = false;
            if (!d02 && !(ok(1, 2, 3) && ok(1, 3, 0))) d02 = true;
            local = d02 ? std::vector<int>{0, 1, 2, 0, 2, 3} : std::vector<int>{1, 2, 3, 1, 3, 0};
        } else {
            TriangulatePolygon(pts, local);
        }
        for (int li : local) tris.push_back(loop[li]);
        if (triFace) for (size_t k = 0; k < local.size() / 3; ++k) triFace->push_back(fi);
    }
}

std::vector<Edge> PolyMesh::Edges() const {
    std::set<Edge> s;
    for (auto& loop : f)
        for (size_t i = 0; i < loop.size(); ++i) s.insert(MakeEdge(loop[i], loop[(i + 1) % loop.size()]));
    for (auto e : loose) s.insert(e);
    return {s.begin(), s.end()};
}

std::map<Edge, std::vector<int>> PolyMesh::EdgeFaces() const {
    std::map<Edge, std::vector<int>> m;
    for (int fi = 0; fi < (int)f.size(); ++fi)
        for (size_t i = 0; i < f[fi].size(); ++i) m[MakeEdge(f[fi][i], f[fi][(i + 1) % f[fi].size()])].push_back(fi);
    return m;
}

P3 PolyMesh::FaceNormal(int fi) const {
    std::vector<P3> pts;
    for (int i : f[fi]) pts.push_back(v[i]);
    return NewellNormal(pts);
}

P3 PolyMesh::FaceCenter(int fi) const {
    P3 c{};
    for (int i : f[fi]) c = c + v[i];
    return f[fi].empty() ? c : c * (1.0f / f[fi].size());
}

bool PolyMesh::Valid() const {
    int n = (int)v.size();
    for (auto& loop : f) {
        if (loop.size() < 3) return false;
        for (int i : loop) if (i < 0 || i >= n) return false;
    }
    for (auto e : loose) if (e.first < 0 || e.second >= n || e.first == e.second) return false;
    return true;
}

// ── selection ──────────────────────────────────────────────────────────────────────────────────────
void PolyMesh::SelectAll(bool on) {
    FixSelSizes(*this);
    std::fill(vsel.begin(), vsel.end(), on ? 1 : 0);
    std::fill(fsel.begin(), fsel.end(), on ? 1 : 0);
    esel.clear();
    if (on) for (auto e : Edges()) esel.insert(e);
}

void PolyMesh::Flush(SelectMode mode) {
    FixSelSizes(*this);
    auto edges = Edges();
    if (mode == SelVert) {
        esel.clear();
        for (auto e : edges) if (vsel[e.first] && vsel[e.second]) esel.insert(e);
        for (size_t fi = 0; fi < f.size(); ++fi)
            fsel[fi] = std::all_of(f[fi].begin(), f[fi].end(), [&](int i) { return vsel[i] != 0; });
    } else if (mode == SelEdge) {
        std::fill(vsel.begin(), vsel.end(), 0);
        std::set<Edge> valid;
        for (auto e : esel) if (std::binary_search(edges.begin(), edges.end(), e)) { valid.insert(e); vsel[e.first] = vsel[e.second] = 1; }
        esel.swap(valid);
        for (size_t fi = 0; fi < f.size(); ++fi) {
            bool all = true;
            for (size_t i = 0; i < f[fi].size() && all; ++i) all = esel.count(MakeEdge(f[fi][i], f[fi][(i + 1) % f[fi].size()])) > 0;
            fsel[fi] = all;
        }
    } else {
        std::fill(vsel.begin(), vsel.end(), 0);
        esel.clear();
        for (size_t fi = 0; fi < f.size(); ++fi) {
            if (!fsel[fi]) continue;
            for (size_t i = 0; i < f[fi].size(); ++i) {
                vsel[f[fi][i]] = 1;
                esel.insert(MakeEdge(f[fi][i], f[fi][(i + 1) % f[fi].size()]));
            }
        }
    }
}

void PolyMesh::InvertSelection(SelectMode mode) {
    FixSelSizes(*this);
    if (mode == SelVert) { for (auto& s : vsel) s = !s; }
    else if (mode == SelEdge) {
        std::set<Edge> inv;
        for (auto e : Edges()) if (!esel.count(e)) inv.insert(e);
        esel.swap(inv);
    } else { for (auto& s : fsel) s = !s; }
    Flush(mode);
}

int PolyMesh::SelectedVertCount() const { return (int)std::count_if(vsel.begin(), vsel.end(), [](char c) { return c != 0; }); }
std::vector<int> PolyMesh::SelectedVerts() const {
    std::vector<int> r;
    for (int i = 0; i < (int)vsel.size(); ++i) if (vsel[i]) r.push_back(i);
    return r;
}
std::vector<int> PolyMesh::SelectedFaces() const {
    std::vector<int> r;
    for (int i = 0; i < (int)fsel.size(); ++i) if (fsel[i]) r.push_back(i);
    return r;
}
P3 PolyMesh::SelectionCenter() const {
    P3 c{};
    int n = 0;
    for (int i = 0; i < (int)vsel.size(); ++i) if (vsel[i]) { c = c + v[i]; ++n; }
    return n ? c * (1.0f / n) : c;
}

static std::vector<std::vector<int>> VertNeighbours(const PolyMesh& m) {
    std::vector<std::vector<int>> nb(m.v.size());
    for (auto e : m.Edges()) { nb[e.first].push_back(e.second); nb[e.second].push_back(e.first); }
    return nb;
}

void PolyMesh::SelectLinked(SelectMode mode) {
    FixSelSizes(*this);
    auto nb = VertNeighbours(*this);
    std::queue<int> q;
    for (int i = 0; i < (int)v.size(); ++i) if (vsel[i]) q.push(i);
    while (!q.empty()) {
        int x = q.front(); q.pop();
        for (int y : nb[x]) if (!vsel[y]) { vsel[y] = 1; q.push(y); }
    }
    if (mode == SelFace) {
        for (size_t fi = 0; fi < f.size(); ++fi) fsel[fi] = vsel[f[fi][0]];
        Flush(SelFace);
    } else {
        Flush(SelVert);
    }
}

void PolyMesh::SelectMore(SelectMode mode) {
    FixSelSizes(*this);
    if (mode == SelFace) {
        std::vector<char> touch(v.size(), 0);
        for (size_t fi = 0; fi < f.size(); ++fi) if (fsel[fi]) for (int i : f[fi]) touch[i] = 1;
        for (size_t fi = 0; fi < f.size(); ++fi)
            if (std::any_of(f[fi].begin(), f[fi].end(), [&](int i) { return touch[i] != 0; })) fsel[fi] = 1;
        Flush(SelFace);
        return;
    }
    auto nb = VertNeighbours(*this);
    std::vector<char> add = vsel;
    for (int i = 0; i < (int)v.size(); ++i) if (vsel[i]) for (int j : nb[i]) add[j] = 1;
    vsel = add;
    Flush(SelVert);
}

void PolyMesh::SelectLess(SelectMode mode) {
    FixSelSizes(*this);
    if (mode == SelFace) {
        std::vector<char> outside(v.size(), 0);
        for (size_t fi = 0; fi < f.size(); ++fi) if (!fsel[fi]) for (int i : f[fi]) outside[i] = 1;
        for (size_t fi = 0; fi < f.size(); ++fi)
            if (fsel[fi] && std::any_of(f[fi].begin(), f[fi].end(), [&](int i) { return outside[i] != 0; })) fsel[fi] = 0;
        Flush(SelFace);
        return;
    }
    auto nb = VertNeighbours(*this);
    std::vector<char> keep = vsel;
    for (int i = 0; i < (int)v.size(); ++i)
        if (vsel[i]) for (int j : nb[i]) if (!vsel[j]) { keep[i] = 0; break; }
    vsel = keep;
    Flush(SelVert);
}

// Faces around vertex v in rotational order. out[i] = neighbour reached by v's outgoing edge in face
// fan[i], in[i] = neighbour of v's incoming edge; fan[i+1] is the face whose outgoing neighbour is
// in[i]. closed = the fan goes all the way round (interior manifold vertex).
struct Fan { std::vector<int> faces, out, in; bool closed = false; };
static Fan VertexFan(const PolyMesh& m, int vtx, const std::vector<std::vector<int>>& vertFaces) {
    Fan fan;
    std::vector<int> fs = vertFaces[vtx];
    if (fs.empty()) return fan;
    std::map<int, int> byOut;  // outgoing neighbour -> face
    std::map<int, int> outOf, inOf;
    for (int fi : fs) {
        const auto& L = m.f[fi];
        int k = IndexIn(L, vtx);
        int o = L[(k + 1) % L.size()], in = L[(k + L.size() - 1) % L.size()];
        byOut[o] = fi; outOf[fi] = o; inOf[fi] = in;
    }
    // for an open fan, start at the face whose outgoing edge has no face before it
    int start = fs[0];
    for (int fi : fs) {
        bool hasPrev = false;
        for (int g : fs) if (inOf[g] == outOf[fi]) { hasPrev = true; break; }
        if (!hasPrev) { start = fi; break; }
    }
    int cur = start;
    std::set<int> seen;
    while (cur >= 0 && !seen.count(cur)) {
        seen.insert(cur);
        fan.faces.push_back(cur); fan.out.push_back(outOf[cur]); fan.in.push_back(inOf[cur]);
        auto it = byOut.find(inOf[cur]);
        cur = it == byOut.end() ? -1 : it->second;
    }
    fan.closed = cur == start && fan.faces.size() == fs.size();
    return fan;
}
static std::vector<std::vector<int>> VertFaces(const PolyMesh& m) {
    std::vector<std::vector<int>> vf(m.v.size());
    for (int fi = 0; fi < (int)m.f.size(); ++fi) for (int i : m.f[fi]) vf[i].push_back(fi);
    return vf;
}

void PolyMesh::SelectEdgeLoop(int a, int b, SelectMode mode, bool extend) {
    FixSelSizes(*this);
    if (!extend) SelectAll(false);
    if (mode == SelFace) {
        auto ring = EdgeRing(a, b);
        std::set<Edge> rs(ring.begin(), ring.end());
        for (size_t fi = 0; fi < f.size(); ++fi) {
            int hits = 0;
            for (size_t i = 0; i < f[fi].size(); ++i) hits += rs.count(MakeEdge(f[fi][i], f[fi][(i + 1) % f[fi].size()])) ? 1 : 0;
            if (hits >= 2) fsel[fi] = 1;
        }
        Flush(SelFace);
        return;
    }
    auto ef = EdgeFaces();
    auto vf = VertFaces(*this);
    auto edgeCount = [&](int x) {
        std::set<int> n;
        for (int fi : vf[x]) { const auto& L = f[fi]; int k = IndexIn(L, x); n.insert(L[(k + 1) % L.size()]); n.insert(L[(k + L.size() - 1) % L.size()]); }
        return n;
    };
    std::vector<Edge> loop = {MakeEdge(a, b)};
    std::set<Edge> seen = {MakeEdge(a, b)};
    bool boundary = ef.count(MakeEdge(a, b)) && ef[MakeEdge(a, b)].size() == 1;
    for (int dir = 0; dir < 2; ++dir) {
        int prev = dir == 0 ? a : b, cur = dir == 0 ? b : a;
        for (int guard = 0; guard < 100000; ++guard) {
            int next = -1;
            if (boundary) {
                // follow the other boundary edge at cur
                for (int nb : edgeCount(cur)) {
                    Edge e = MakeEdge(cur, nb);
                    if (nb != prev && ef.count(e) && ef[e].size() == 1) { next = nb; break; }
                }
            } else {
                Fan fan = VertexFan(*this, cur, vf);
                if (!fan.closed || fan.faces.size() != 4) break;
                if (!std::all_of(fan.faces.begin(), fan.faces.end(), [&](int fi) { return f[fi].size() == 4; })) break;
                int k = IndexIn(fan.out, prev);
                if (k < 0) break;
                next = fan.out[(k + 2) % 4];
            }
            if (next < 0) break;
            Edge e = MakeEdge(cur, next);
            if (seen.count(e)) break;
            seen.insert(e);
            loop.push_back(e);
            prev = cur; cur = next;
        }
    }
    for (auto e : loop) { esel.insert(e); vsel[e.first] = vsel[e.second] = 1; }
    Flush(mode == SelEdge ? SelEdge : SelVert);
}

std::vector<Edge> PolyMesh::EdgeRing(int a, int b) const {
    auto ef = EdgeFaces();
    Edge e0 = MakeEdge(a, b);
    std::vector<Edge> ring = {e0};
    std::set<Edge> seen = {e0};
    auto it = ef.find(e0);
    if (it == ef.end()) return ring;
    for (int start : it->second) {
        Edge e = e0;
        int face = start;
        for (int guard = 0; guard < 100000; ++guard) {
            const auto& L = f[face];
            if (L.size() != 4) break;
            int k = -1;
            for (int i = 0; i < 4; ++i) if (MakeEdge(L[i], L[(i + 1) % 4]) == e) k = i;
            if (k < 0) break;
            Edge opp = MakeEdge(L[(k + 2) % 4], L[(k + 3) % 4]);
            if (seen.count(opp)) break;
            seen.insert(opp);
            ring.push_back(opp);
            const auto& fs = ef[opp];
            int nextFace = -1;
            for (int g : fs) if (g != face) nextFace = g;
            if (nextFace < 0) break;
            e = opp; face = nextFace;
        }
    }
    return ring;
}

// ── operators ──────────────────────────────────────────────────────────────────────────────────────
// Boundary edges of a face region, as directed edges (a -> b) the way they run in the region's faces.
static std::vector<std::pair<int, int>> RegionBoundary(const PolyMesh& m, const std::vector<char>& inRegion) {
    auto ef = m.EdgeFaces();
    std::vector<std::pair<int, int>> out;
    for (int fi = 0; fi < (int)m.f.size(); ++fi) {
        if (!inRegion[fi]) continue;
        const auto& L = m.f[fi];
        for (size_t i = 0; i < L.size(); ++i) {
            int a = L[i], b = L[(i + 1) % L.size()];
            int inside = 0;
            for (int g : ef[MakeEdge(a, b)]) inside += inRegion[g] ? 1 : 0;
            if (inside == 1) out.push_back({a, b});
        }
    }
    return out;
}

// Duplicates the region's vertices that are shared with the rest of the mesh, re-points the region's
// faces at the copies and joins old and new along the boundary with quads [a, b, b', a'].
// Returns old -> new for duplicated vertices.
static std::unordered_map<int, int> SplitRegion(PolyMesh& m, const std::vector<char>& inRegion, std::vector<int>* sideFaces) {
    auto boundary = RegionBoundary(m, inRegion);
    std::vector<char> shared(m.v.size(), 0);
    for (int fi = 0; fi < (int)m.f.size(); ++fi) if (!inRegion[fi]) for (int i : m.f[fi]) shared[i] = 1;
    for (auto e : m.loose) shared[e.first] = shared[e.second] = 1;
    for (auto [a, b] : boundary) shared[a] = shared[b] = 1;
    std::unordered_map<int, int> dup;
    for (int fi = 0; fi < (int)m.f.size(); ++fi) {
        if (!inRegion[fi]) continue;
        for (int& i : m.f[fi]) {
            if (!shared[i]) continue;
            auto it = dup.find(i);
            if (it == dup.end()) { m.v.push_back(m.v[i]); it = dup.emplace(i, (int)m.v.size() - 1).first; }
            i = it->second;
        }
    }
    for (auto [a, b] : boundary) {
        m.f.push_back({a, b, dup[b], dup[a]});
        if (sideFaces) sideFaces->push_back((int)m.f.size() - 1);
    }
    FixSelSizes(m);
    return dup;
}

P3 PolyMesh::Extrude(SelectMode mode) {
    FixSelSizes(*this);
    auto faces = SelectedFaces();
    if (!faces.empty()) {
        std::vector<char> region(f.size(), 0);
        P3 n{};
        for (int fi : faces) { region[fi] = 1; n = n + FaceNormal(fi); }
        SplitRegion(*this, region, nullptr);
        std::fill(vsel.begin(), vsel.end(), 0);
        std::fill(fsel.begin(), fsel.end(), 0);
        for (int fi : faces) { fsel[fi] = 1; for (int i : f[fi]) vsel[i] = 1; }
        Flush(mode == SelFace ? SelFace : SelVert);
        return Normalize(n);
    }
    if (!esel.empty()) {
        auto ef = EdgeFaces();
        std::unordered_map<int, int> dup;
        auto copy = [&](int i) {
            auto it = dup.find(i);
            if (it == dup.end()) { v.push_back(v[i]); it = dup.emplace(i, (int)v.size() - 1).first; }
            return it->second;
        };
        P3 n{};
        std::vector<Edge> newEdges;
        for (auto e : std::vector<Edge>(esel.begin(), esel.end())) {
            int a = e.first, b = e.second;
            auto it = ef.find(e);
            bool flip = false;
            if (it != ef.end() && it->second.size() == 1) {
                const auto& L = f[it->second[0]];
                int k = IndexIn(L, a);
                flip = L[(k + 1) % L.size()] == b;  // face has a->b, so the new quad must run b->a
                n = n + FaceNormal(it->second[0]);
            }
            int na = copy(a), nb = copy(b);
            if (flip) f.push_back({b, a, na, nb}); else f.push_back({a, b, nb, na});
            newEdges.push_back(MakeEdge(na, nb));
        }
        CleanFaces(*this);
        FixSelSizes(*this);
        SelectAll(false);
        esel.insert(newEdges.begin(), newEdges.end());
        for (auto e : newEdges) vsel[e.first] = vsel[e.second] = 1;
        Flush(mode == SelEdge ? SelEdge : SelVert);
        return Normalize(n);
    }
    auto verts = SelectedVerts();
    if (verts.empty()) return {};
    std::vector<int> nv;
    for (int i : verts) { v.push_back(v[i]); nv.push_back((int)v.size() - 1); loose.push_back(MakeEdge(i, nv.back())); }
    FixSelSizes(*this);
    SelectAll(false);
    for (int i : nv) vsel[i] = 1;
    Flush(SelVert);
    return {};
}

void PolyMesh::Inset(float thickness, float depth, bool individual) {
    FixSelSizes(*this);
    auto faces = SelectedFaces();
    if (faces.empty()) return;
    if (individual) {
        for (int fi : faces) {
            std::vector<int> L = f[fi];
            P3 n = FaceNormal(fi);
            int k = (int)L.size();
            std::vector<int> nv(k);
            for (int i = 0; i < k; ++i) {
                P3 p = v[L[(i + k - 1) % k]], c = v[L[i]], nx = v[L[(i + 1) % k]];
                P3 in1 = Normalize(Cross(n, Normalize(c - p))), in2 = Normalize(Cross(n, Normalize(nx - c)));
                P3 m = Normalize(in1 + in2);
                float s = thickness / std::max(Dot(m, in1), 0.2f);
                v.push_back(c + m * s + n * depth);
                nv[i] = (int)v.size() - 1;
            }
            for (int i = 0; i < k; ++i) f.push_back({L[i], L[(i + 1) % k], nv[(i + 1) % k], nv[i]});
            f[fi] = nv;
        }
    } else {
        std::vector<char> region(f.size(), 0);
        for (int fi : faces) region[fi] = 1;
        auto boundary = RegionBoundary(*this, region);
        // per boundary vertex: its incoming and outgoing boundary edge, and the region normal there
        std::unordered_map<int, int> prevOf, nextOf;
        for (auto [a, b] : boundary) { nextOf[a] = b; prevOf[b] = a; }
        std::vector<P3> vn(v.size());
        std::vector<char> inReg(v.size(), 0);
        for (int fi : faces) { P3 n = FaceNormal(fi); for (int i : f[fi]) { vn[i] = vn[i] + n; inReg[i] = 1; } }
        std::vector<P3> target(v.size());
        for (auto [vtx, nx] : nextOf) {
            auto pit = prevOf.find(vtx);
            if (pit == prevOf.end()) continue;
            P3 n = Normalize(vn[vtx]);
            P3 in1 = Normalize(Cross(n, Normalize(v[vtx] - v[pit->second]))), in2 = Normalize(Cross(n, Normalize(v[nx] - v[vtx])));
            P3 m = Normalize(in1 + in2);
            float s = thickness / std::max(Dot(m, in1), 0.2f);
            target[vtx] = v[vtx] + m * s + n * depth;
        }
        size_t oldCount = v.size();
        auto dup = SplitRegion(*this, region, nullptr);
        for (auto [o, nw] : dup) v[nw] = nextOf.count(o) && prevOf.count(o) ? target[o] : v[o] + Normalize(vn[o]) * depth;
        for (size_t i = 0; i < oldCount; ++i)  // interior vertices move with the depth
            if (inReg[i] && !dup.count((int)i)) v[i] = v[i] + Normalize(vn[i]) * depth;
    }
    FixSelSizes(*this);
    std::fill(vsel.begin(), vsel.end(), 0);
    std::fill(fsel.begin(), fsel.end(), 0);
    for (int fi : faces) fsel[fi] = 1;
    Flush(SelFace);
}

void PolyMesh::Bevel(float width) {
    FixSelSizes(*this);
    auto ef = EdgeFaces();
    auto vf = VertFaces(*this);
    std::set<Edge> S;
    for (auto e : esel) { auto it = ef.find(e); if (it != ef.end() && it->second.size() == 2) S.insert(e); }
    if (S.empty() || width <= 0) return;
    // bevel vertices need a closed fan; edges touching an open fan are skipped
    std::map<int, Fan> fans;
    for (auto e : std::vector<Edge>(S.begin(), S.end())) {
        for (int x : {e.first, e.second}) {
            if (!fans.count(x)) fans[x] = VertexFan(*this, x, vf);
            if (!fans[x].closed) { S.erase(e); break; }
        }
    }
    if (S.empty()) return;
    // limit the width so new points stay inside their edges
    float minLen = 1e30f;
    for (auto& [x, fan] : fans) for (int o : fan.out) minLen = std::min(minLen, Length(v[o] - v[x]));
    float w = std::min(width, 0.45f * minLen);

    // per bevel vertex: new points per face corner, and the L/R points of each beveled edge end
    std::map<std::pair<int, int>, std::vector<int>> corner;  // (vertex, face) -> replacement run
    std::map<std::pair<int, int>, int> Lpt, Rpt;             // (v, x): point in the face with v->x / x->v
    std::vector<int> capFaces;
    for (auto& [x, fan] : fans) {
        int k = (int)fan.faces.size();
        std::vector<char> bev(k);
        bool any = false;
        for (int i = 0; i < k; ++i) { bev[i] = S.count(MakeEdge(x, fan.out[i])) > 0; any |= bev[i] != 0; }
        if (!any) continue;
        P3 px = v[x];
        auto dir = [&](int i) { return Normalize(v[fan.out[(i % k + k) % k]] - px); };
        std::vector<int> pointOnEdge(k, -1), inFace(k, -1);
        std::vector<int> ring;
        // sectors start at each beveled edge E_j and run through faces j .. m
        for (int j = 0; j < k; ++j) {
            if (!bev[j]) continue;
            int m = j;
            while (!bev[(m + 1) % k]) m = (m + 1) % k;
            // m is the last face index before the next beveled edge (cyclic)
            int count = ((m - j) % k + k) % k;  // number of non-beveled edges in the sector
            if (count == 0) {
                P3 u1 = dir(j), u2 = dir(j + 1);
                float s = std::max(std::sin(std::acos(std::clamp(Dot(u1, u2), -1.0f, 1.0f)) * 0.5f), 0.1f);
                v.push_back(px + Normalize(u1 + u2) * (w / s));
                inFace[j] = (int)v.size() - 1;
                ring.push_back(inFace[j]);
            } else {
                for (int t = 1; t <= count; ++t) {
                    int ei = (j + t) % k;
                    P3 d = dir(ei);
                    float sL = std::sin(std::acos(std::clamp(Dot(d, dir(j)), -1.0f, 1.0f)));
                    float sR = std::sin(std::acos(std::clamp(Dot(d, dir(m + 1)), -1.0f, 1.0f)));
                    float s = t == 1 && t == count ? std::max(std::min(sL, sR), 0.2f) : t == 1 ? std::max(sL, 0.2f) : t == count ? std::max(sR, 0.2f) : 1.0f;
                    float dist = std::min(w / s, 0.9f * Length(v[fan.out[ei]] - px));
                    v.push_back(px + d * dist);
                    pointOnEdge[ei] = (int)v.size() - 1;
                    ring.push_back(pointOnEdge[ei]);
                }
            }
            int first = count == 0 ? inFace[j] : pointOnEdge[(j + 1) % k];
            int last = count == 0 ? inFace[j] : pointOnEdge[(j + count) % k];
            // face corners in this sector
            for (int t = 0; t <= count; ++t) {
                int fi = (j + t) % k;
                int left = t == 0 ? first : pointOnEdge[fi];             // point for edge E_fi (outgoing side)
                int right = t == count ? last : pointOnEdge[(fi + 1) % k]; // point for edge E_fi+1 (incoming side)
                std::vector<int> run;
                run.push_back(right);
                if (left != right) run.push_back(left);
                corner[{x, fan.faces[fi]}] = run;
            }
            Lpt[{x, fan.out[j]}] = first;                                // face fan.faces[j] has x -> out[j]
            Rpt[{x, fan.out[(m + 1) % k]}] = last;                       // face fan.faces[m] has out[m+1] -> x
        }
        if (ring.size() >= 3) {
            // cap polygon; orient it like the faces around the vertex
            std::vector<P3> pts;
            for (int i : ring) pts.push_back(v[i]);
            P3 avg{};
            for (int fi : fan.faces) avg = avg + FaceNormal(fi);
            if (Dot(NewellNormal(pts), avg) < 0) std::reverse(ring.begin(), ring.end());
            f.push_back(ring);
            capFaces.push_back((int)f.size() - 1);
        }
    }
    // rebuild the original faces' corners
    size_t origFaces = f.size() - capFaces.size();
    for (size_t fi = 0; fi < origFaces; ++fi) {
        std::vector<int> nl;
        for (int x : f[fi]) {
            auto it = corner.find({x, (int)fi});
            if (it == corner.end()) nl.push_back(x);
            else nl.insert(nl.end(), it->second.begin(), it->second.end());
        }
        f[fi] = nl;
    }
    // one quad per beveled edge
    std::vector<int> quads;
    for (auto e : S) {
        int a = e.first, b = e.second;
        auto la = Lpt.find({a, b}), ra = Rpt.find({a, b}), lb = Lpt.find({b, a}), rb = Rpt.find({b, a});
        if (la == Lpt.end() || ra == Rpt.end() || lb == Lpt.end() || rb == Rpt.end()) continue;
        f.push_back({la->second, ra->second, lb->second, rb->second});
        quads.push_back((int)f.size() - 1);
    }
    FixSelSizes(*this);
    std::fill(fsel.begin(), fsel.end(), 0);
    for (int q : quads) fsel[q] = 1;
    for (int c : capFaces) fsel[c] = 1;
    CleanFaces(*this);
    RemoveUnusedVerts();
    Flush(SelFace);
}

void PolyMesh::LoopCut(int a, int b, int cuts, float slide) {
    FixSelSizes(*this);
    cuts = std::clamp(cuts, 1, 64);
    auto ring = EdgeRing(a, b);
    std::set<Edge> rs(ring.begin(), ring.end());
    // orient every ring edge: start[e] is the vertex on the same side as a
    std::map<Edge, int> start;
    start[MakeEdge(a, b)] = a;
    auto ef = EdgeFaces();
    std::queue<Edge> q;
    q.push(MakeEdge(a, b));
    while (!q.empty()) {
        Edge e = q.front(); q.pop();
        int s = start[e];
        for (int fi : ef[e]) {
            const auto& L = f[fi];
            if (L.size() != 4) continue;
            int k = -1;
            for (int i = 0; i < 4; ++i) if (MakeEdge(L[i], L[(i + 1) % 4]) == e) k = i;
            Edge opp = MakeEdge(L[(k + 2) % 4], L[(k + 3) % 4]);
            if (!rs.count(opp) || start.count(opp)) continue;
            // the opposite edge's vertex joined to s by a side edge of the quad
            start[opp] = s == L[k] ? L[(k + 3) % 4] : L[(k + 2) % 4];
            q.push(opp);
        }
    }
    // new points on each ring edge, ordered from its start vertex
    std::map<Edge, std::vector<int>> pts;
    float step = 1.0f / (cuts + 1);
    float shift = std::clamp(slide, -1.0f, 1.0f) * step;  // slide 1 reaches the neighbouring edge (clamped below)
    for (auto e : ring) {
        int s = start.count(e) ? start[e] : e.first, t = s == e.first ? e.second : e.first;
        std::vector<int> list;
        for (int c = 1; c <= cuts; ++c) {
            float u = std::clamp(c * step + shift, 0.02f, 0.98f);
            v.push_back(v[s] + (v[t] - v[s]) * u);
            list.push_back((int)v.size() - 1);
        }
        pts[e] = list;
    }
    auto run = [&](int from, int to) {  // points on edge (from, to), ordered from 'from'
        Edge e = MakeEdge(from, to);
        std::vector<int> r = pts[e];
        int s = start.count(e) ? start[e] : e.first;
        if (s != from) std::reverse(r.begin(), r.end());
        return r;
    };
    std::vector<std::vector<int>> nf;
    std::vector<int> newVerts;
    for (auto& [e, list] : pts) newVerts.insert(newVerts.end(), list.begin(), list.end());
    for (auto& L : f) {
        int n = (int)L.size();
        std::vector<int> ringIdx;
        for (int i = 0; i < n; ++i) if (rs.count(MakeEdge(L[i], L[(i + 1) % n]))) ringIdx.push_back(i);
        if (n == 4 && ringIdx.size() == 2 && (ringIdx[1] - ringIdx[0]) == 2) {
            int k = ringIdx[0];
            int q0 = L[k], q1 = L[(k + 1) % 4], q2 = L[(k + 2) % 4], q3 = L[(k + 3) % 4];
            auto A = run(q0, q1), B = run(q3, q2);
            std::vector<int> colA = {q0}, colB = {q3};
            colA.insert(colA.end(), A.begin(), A.end()); colA.push_back(q1);
            colB.insert(colB.end(), B.begin(), B.end()); colB.push_back(q2);
            for (size_t c = 0; c + 1 < colA.size(); ++c) nf.push_back({colA[c], colA[c + 1], colB[c + 1], colB[c]});
        } else if (!ringIdx.empty()) {
            std::vector<int> nl;
            for (int i = 0; i < n; ++i) {
                nl.push_back(L[i]);
                if (rs.count(MakeEdge(L[i], L[(i + 1) % n]))) { auto r = run(L[i], L[(i + 1) % n]); nl.insert(nl.end(), r.begin(), r.end()); }
            }
            nf.push_back(nl);
        } else {
            nf.push_back(L);
        }
    }
    f.swap(nf);
    FixSelSizes(*this);
    SelectAll(false);
    for (int i : newVerts) vsel[i] = 1;
    Flush(SelVert);
}

void PolyMesh::Subdivide(int cuts) {
    FixSelSizes(*this);
    auto faces = SelectedFaces();
    if (faces.empty()) return;
    for (int it = 0; it < std::max(1, cuts); ++it) {
        std::vector<char> sel(f.size(), 0);
        for (int fi : faces) sel[fi] = 1;
        std::map<Edge, int> mid;
        auto midpoint = [&](int x, int y) {
            Edge e = MakeEdge(x, y);
            auto m = mid.find(e);
            if (m != mid.end()) return m->second;
            v.push_back((v[x] + v[y]) * 0.5f);
            return mid[e] = (int)v.size() - 1;
        };
        for (int fi : faces) for (size_t i = 0; i < f[fi].size(); ++i) midpoint(f[fi][i], f[fi][(i + 1) % f[fi].size()]);
        std::vector<std::vector<int>> nf;
        std::vector<char> nsel;
        for (int fi = 0; fi < (int)f.size(); ++fi) {
            const auto& L = f[fi];
            int n = (int)L.size();
            if (sel[fi]) {
                if (n == 3) {
                    int m0 = mid[MakeEdge(L[0], L[1])], m1 = mid[MakeEdge(L[1], L[2])], m2 = mid[MakeEdge(L[2], L[0])];
                    for (auto t : std::vector<std::vector<int>>{{L[0], m0, m2}, {m0, L[1], m1}, {m2, m1, L[2]}, {m0, m1, m2}}) { nf.push_back(t); nsel.push_back(1); }
                } else {
                    v.push_back(FaceCenter(fi));
                    int c = (int)v.size() - 1;
                    for (int i = 0; i < n; ++i) {
                        int prevMid = mid[MakeEdge(L[(i + n - 1) % n], L[i])], nextMid = mid[MakeEdge(L[i], L[(i + 1) % n])];
                        nf.push_back({L[i], nextMid, c, prevMid});
                        nsel.push_back(1);
                    }
                }
            } else {
                std::vector<int> nl;
                for (int i = 0; i < n; ++i) {
                    nl.push_back(L[i]);
                    auto m = mid.find(MakeEdge(L[i], L[(i + 1) % n]));
                    if (m != mid.end()) nl.push_back(m->second);
                }
                nf.push_back(nl);
                nsel.push_back(0);
            }
        }
        f.swap(nf);
        fsel.swap(nsel);
        faces = SelectedFaces();
    }
    FixSelSizes(*this);
    Flush(SelFace);
}

// ── Unsubdivide ──
// A quad Subdivide turns each n-gon into n quads {corner, next midpoint, centre, previous midpoint}. So in the
// subdivided region every quad has exactly one original corner (O), one face centre (F) opposite it and two
// edge midpoints (E). Labelling O/E/F across the quads and walking the quads around each F rebuilds the
// original faces in their original winding. Positions don't change (Subdivide here doesn't smooth).
static bool UnsubdivideOnce(PolyMesh& m) {
    auto faces = m.SelectedFaces();
    if (faces.empty()) return false;
    for (int fi : faces) if (m.f[fi].size() != 4) return false;   // only quad grids come from Subdivide
    std::vector<char> inQ(m.f.size(), 0);
    for (int fi : faces) inQ[fi] = 1;
    std::map<int, std::vector<int>> vq;                            // vertex -> selected quads using it
    for (int fi : faces) for (int i : m.f[fi]) vq[i].push_back(fi);

    enum : char { U = 0, O = 1, E = 2, F = 3 };
    std::map<int, char> cls;
    std::vector<char> done(m.f.size(), 0);

    // label one quad from any corner already known as O or F; false on a contradiction
    auto labelQuad = [&](int fi, bool& progressed) -> bool {
        const auto& c = m.f[fi];
        int k = -1;
        for (int i = 0; i < 4 && k < 0; ++i) { auto it = cls.find(c[i]); if (it != cls.end() && (it->second == O || it->second == F)) k = i; }
        if (k < 0) return true;   // not yet
        char a = cls[c[k]], opp = a == O ? F : O;
        const char want[4] = {a, E, opp, E};
        for (int j = 0; j < 4; ++j) {
            int vi = c[(k + j) % 4];
            auto it = cls.find(vi);
            if (it == cls.end()) cls[vi] = want[j];
            else if (it->second != want[j]) return false;
        }
        done[fi] = 1;
        progressed = true;
        return true;
    };

    for (int seedFace : faces) {
        if (done[seedFace]) continue;
        // this island: every selected quad reachable through shared vertices
        std::vector<int> island;
        {
            std::set<int> seen{seedFace};
            std::vector<int> stack{seedFace};
            while (!stack.empty()) {
                int fi = stack.back(); stack.pop_back();
                island.push_back(fi);
                for (int vi : m.f[fi]) for (int g : vq[vi]) if (seen.insert(g).second) stack.push_back(g);
            }
        }
        // seeds to try as an original corner: 1 or 3 quads around it can only be an O (a centre has >= 4
        // quads, a midpoint 2 or 4), then any corner of the first quad as O, then as F
        std::vector<std::pair<int, char>> seeds;
        for (int fi : island) for (int vi : m.f[fi]) { size_t n = vq[vi].size(); if (n == 1 || n == 3) seeds.push_back({vi, O}); }
        for (int vi : m.f[island[0]]) { seeds.push_back({vi, O}); seeds.push_back({vi, F}); }

        bool ok = false;
        for (auto [sv, sc] : seeds) {
            auto clsBackup = cls;
            cls[sv] = sc;
            bool good = true, progressed = true;
            while (good && progressed) {
                progressed = false;
                for (int fi : island) if (!done[fi] && !labelQuad(fi, progressed)) { good = false; break; }
            }
            for (int fi : island) if (!done[fi]) good = false;
            if (good) { ok = true; break; }
            cls = clsBackup;
            for (int fi : island) done[fi] = 0;
        }
        if (!ok) return false;
    }

    // every centre must have its whole fan selected, or its original face can't be rebuilt
    std::vector<std::vector<int>> rebuilt;
    for (auto& [vi, c] : cls) {
        if (c != F) continue;
        const auto& qs = vq[vi];
        if (qs.size() < 3) return false;
        // quad data around this centre: previous / next midpoint and the corner opposite
        struct Q { int prevE, nextE, o; };
        std::vector<Q> ring;
        for (int fi : qs) {
            const auto& L = m.f[fi];
            int k = 0;
            while (L[k] != vi) ++k;
            ring.push_back({L[(k + 1) % 4], L[(k + 3) % 4], L[(k + 2) % 4]});
        }
        // walk: the next quad starts (prevE) where this one ends (nextE)
        std::vector<int> loop;
        std::vector<char> used(ring.size(), 0);
        size_t cur = 0;
        for (size_t step = 0; step < ring.size(); ++step) {
            used[cur] = 1;
            loop.push_back(ring[cur].o);
            if (step + 1 == ring.size()) break;
            size_t nx = ring.size();
            for (size_t j = 0; j < ring.size(); ++j) if (!used[j] && ring[j].prevE == ring[cur].nextE) { nx = j; break; }
            if (nx == ring.size()) return false;   // fan isn't closed: not a full subdivided face
            cur = nx;
        }
        if (ring[cur].nextE != ring[0].prevE) return false;
        rebuilt.push_back(loop);
    }
    if (rebuilt.empty()) return false;

    // apply: keep unselected faces (minus the midpoints Subdivide inserted into their edges), add the rebuilt ones
    std::vector<std::vector<int>> nf;
    std::vector<char> nsel;
    for (size_t fi = 0; fi < m.f.size(); ++fi) {
        if (inQ[fi]) continue;
        std::vector<int> L;
        for (int vi : m.f[fi]) { auto it = cls.find(vi); if (it == cls.end() || it->second == O) L.push_back(vi); }
        if (L.size() >= 3) { nf.push_back(L); nsel.push_back(0); }
    }
    for (auto& L : rebuilt) { nf.push_back(L); nsel.push_back(1); }
    std::vector<Edge> nloose;
    for (auto e : m.loose) {
        auto a = cls.find(e.first), b = cls.find(e.second);
        if ((a == cls.end() || a->second == O) && (b == cls.end() || b->second == O)) nloose.push_back(e);
    }
    m.f.swap(nf);
    m.fsel.swap(nsel);
    m.loose.swap(nloose);
    m.esel.clear();
    for (auto& [vi, c] : cls) if (c != O && vi < (int)m.vsel.size()) m.vsel[vi] = 0;
    m.RemoveUnusedVerts();
    FixSelSizes(m);
    m.Flush(SelFace);
    return true;
}

bool PolyMesh::Unsubdivide(int iterations) {
    FixSelSizes(*this);
    bool any = false;
    for (int i = 0; i < std::max(1, iterations); ++i) {
        PolyMesh backup = *this;
        if (!UnsubdivideOnce(*this)) { *this = backup; break; }
        any = true;
    }
    return any;
}

// Applies a vertex remap (old index -> kept index) then cleans faces and unused vertices.
static void ApplyMerge(PolyMesh& m, const std::vector<int>& to) {
    // merged-away vertices lose their selection; targets keep it, so a fully collapsed piece survives
    // as a single vertex (like Blender) instead of vanishing with its faces
    for (size_t i = 0; i < to.size() && i < m.vsel.size(); ++i) if (to[i] != (int)i) m.vsel[i] = 0;
    for (auto& L : m.f) for (int& i : L) i = to[i];
    for (auto& e : m.loose) e = MakeEdge(to[e.first], to[e.second]);
    std::set<Edge> ns;
    for (auto e : m.esel) { Edge r = MakeEdge(to[e.first], to[e.second]); if (r.first != r.second) ns.insert(r); }
    m.esel.swap(ns);
    CleanFaces(m);
    m.RemoveUnusedVerts(true);
}

void PolyMesh::MergeAtCenter() {
    auto sel = SelectedVerts();
    if (sel.size() < 2) return;
    P3 c = SelectionCenter();
    std::vector<int> to(v.size());
    std::iota(to.begin(), to.end(), 0);
    for (int i : sel) to[i] = sel[0];
    v[sel[0]] = c;
    ApplyMerge(*this, to);
    Flush(SelVert);
}

void PolyMesh::MergeCollapse() {
    auto sel = SelectedVerts();
    if (sel.size() < 2) return;
    std::vector<int> to(v.size());
    std::iota(to.begin(), to.end(), 0);
    std::vector<std::vector<int>> nb(v.size());
    for (auto e : Edges()) if (vsel[e.first] && vsel[e.second]) { nb[e.first].push_back(e.second); nb[e.second].push_back(e.first); }
    std::vector<char> done(v.size(), 0);
    for (int s : sel) {
        if (done[s]) continue;
        std::vector<int> island;
        std::queue<int> q; q.push(s); done[s] = 1;
        while (!q.empty()) { int x = q.front(); q.pop(); island.push_back(x); for (int y : nb[x]) if (!done[y]) { done[y] = 1; q.push(y); } }
        P3 c{};
        for (int i : island) c = c + v[i];
        v[island[0]] = c * (1.0f / island.size());
        for (int i : island) to[i] = island[0];
    }
    ApplyMerge(*this, to);
    Flush(SelVert);
}

int PolyMesh::MergeByDistance(float dist) {
    auto sel = SelectedVerts();
    size_t before = v.size();
    std::vector<int> to(v.size());
    std::iota(to.begin(), to.end(), 0);
    std::sort(sel.begin(), sel.end(), [&](int a, int b) { return v[a].x < v[b].x; });
    for (size_t i = 0; i < sel.size(); ++i) {
        if (to[sel[i]] != sel[i]) continue;
        for (size_t j = i + 1; j < sel.size() && v[sel[j]].x - v[sel[i]].x <= dist; ++j)
            if (to[sel[j]] == sel[j] && Length(v[sel[j]] - v[sel[i]]) <= dist) to[sel[j]] = sel[i];
    }
    ApplyMerge(*this, to);
    Flush(SelVert);
    return (int)(before - v.size());
}

void PolyMesh::DeleteVerts() {
    FixSelSizes(*this);
    std::vector<std::vector<int>> nf;
    for (auto& L : f) if (std::none_of(L.begin(), L.end(), [&](int i) { return vsel[i] != 0; })) nf.push_back(L);
    f.swap(nf);
    std::vector<Edge> nl;
    for (auto e : loose) if (!vsel[e.first] && !vsel[e.second]) nl.push_back(e);
    loose.swap(nl);
    // selected vertices go even if something still referenced them (it can't now)
    std::vector<int> keepIdx;
    std::vector<int> to(v.size(), -1);
    std::vector<P3> nv;
    for (int i = 0; i < (int)v.size(); ++i) if (!vsel[i]) { to[i] = (int)nv.size(); nv.push_back(v[i]); }
    for (auto& L : f) for (int& i : L) i = to[i];
    for (auto& e : loose) e = MakeEdge(to[e.first], to[e.second]);
    v.swap(nv);
    vsel.assign(v.size(), 0);
    fsel.assign(f.size(), 0);
    esel.clear();
}

void PolyMesh::DeleteEdges() {
    FixSelSizes(*this);
    std::vector<std::vector<int>> nf;
    for (auto& L : f) {
        bool hit = false;
        for (size_t i = 0; i < L.size() && !hit; ++i) hit = esel.count(MakeEdge(L[i], L[(i + 1) % L.size()])) > 0;
        if (!hit) nf.push_back(L);
    }
    f.swap(nf);
    std::vector<Edge> nl;
    for (auto e : loose) if (!esel.count(e)) nl.push_back(e);
    loose.swap(nl);
    fsel.assign(f.size(), 0);
    esel.clear();
    RemoveUnusedVerts();
    SelectAll(false);
}

void PolyMesh::DeleteFaces() {
    FixSelSizes(*this);
    std::vector<std::vector<int>> nf;
    for (size_t fi = 0; fi < f.size(); ++fi) if (!fsel[fi]) nf.push_back(f[fi]);
    f.swap(nf);
    fsel.assign(f.size(), 0);
    esel.clear();
    RemoveUnusedVerts();
    SelectAll(false);
}

void PolyMesh::DeleteOnlyFaces() {
    FixSelSizes(*this);
    std::vector<std::vector<int>> nf;
    std::vector<Edge> freed;
    for (size_t fi = 0; fi < f.size(); ++fi) {
        if (!fsel[fi]) { nf.push_back(f[fi]); continue; }
        for (size_t i = 0; i < f[fi].size(); ++i) freed.push_back(MakeEdge(f[fi][i], f[fi][(i + 1) % f[fi].size()]));
    }
    f.swap(nf);
    loose.insert(loose.end(), freed.begin(), freed.end());
    fsel.assign(f.size(), 0);
    CleanFaces(*this);  // drops loose edges still used by remaining faces
    SelectAll(false);
}

// Joins the two faces on edge (a, b) into one polygon. Returns false if not possible.
static bool JoinAcrossEdge(PolyMesh& m, int a, int b) {
    int fa = -1, fb = -1;
    for (int fi = 0; fi < (int)m.f.size(); ++fi) {
        const auto& L = m.f[fi];
        int k = IndexIn(L, a);
        if (k < 0) continue;
        if (L[(k + 1) % L.size()] == b) fa = fi;
        else if (L[(k + L.size() - 1) % L.size()] == b) fb = fi;
    }
    if (fa < 0 || fb < 0 || fa == fb) return false;
    auto rot = [](const std::vector<int>& L, int startV) {
        int k = IndexIn(L, startV);
        std::vector<int> r;
        for (size_t i = 0; i < L.size(); ++i) r.push_back(L[(k + i) % L.size()]);
        return r;
    };
    auto A = rot(m.f[fa], b);  // b ... a
    auto B = rot(m.f[fb], a);  // a ... b
    std::vector<int> merged = A;
    merged.insert(merged.end(), B.begin() + 1, B.end() - 1);
    m.f[fa] = merged;
    m.f.erase(m.f.begin() + fb);
    if (fb < (int)m.fsel.size()) m.fsel.erase(m.fsel.begin() + fb);
    return true;
}

void PolyMesh::DissolveEdges() {
    FixSelSizes(*this);
    auto edges = std::vector<Edge>(esel.begin(), esel.end());
    for (auto e : edges) JoinAcrossEdge(*this, e.first, e.second);
    CleanFaces(*this);
    RemoveUnusedVerts();
    SelectAll(false);
}

void PolyMesh::DissolveFaces() {
    FixSelSizes(*this);
    // interior edges of the selected region
    std::vector<char> region = fsel;
    auto ef = EdgeFaces();
    std::vector<Edge> inner;
    for (auto& [e, fs] : ef) if (fs.size() == 2 && region[fs[0]] && region[fs[1]]) inner.push_back(e);
    for (auto e : inner) JoinAcrossEdge(*this, e.first, e.second);
    CleanFaces(*this);
    RemoveUnusedVerts();
    SelectAll(false);
}

void PolyMesh::DissolveVerts() {
    FixSelSizes(*this);
    auto sel = SelectedVerts();
    std::vector<char> gone(v.size(), 0);
    for (int x : sel) {
        auto vf = VertFaces(*this);
        std::set<int> nbs;
        for (int fi : vf[x]) { const auto& L = f[fi]; int k = IndexIn(L, x); nbs.insert(L[(k + 1) % L.size()]); nbs.insert(L[(k + L.size() - 1) % L.size()]); }
        if (nbs.size() == 2) {
            // a vertex in the middle of a chain: just drop it from its faces
            bool ok = true;
            for (int fi : vf[x]) if (f[fi].size() <= 3) ok = false;
            if (!ok) continue;
            for (int fi : vf[x]) f[fi].erase(f[fi].begin() + IndexIn(f[fi], x));
            gone[x] = 1;
            continue;
        }
        Fan fan = VertexFan(*this, x, vf);
        if (!fan.closed || fan.faces.size() < 2) continue;
        std::vector<int> merged;
        for (size_t i = 0; i < fan.faces.size(); ++i) {
            const auto& L = f[fan.faces[i]];
            int k = IndexIn(L, x);
            // from the outgoing neighbour round to the incoming one
            for (size_t s = 1; s < L.size(); ++s) {
                int p = L[(k + s) % L.size()];
                if (merged.empty() || merged.back() != p) merged.push_back(p);
            }
        }
        while (merged.size() > 1 && merged.front() == merged.back()) merged.pop_back();
        if (merged.size() < 3) continue;
        std::vector<int> faces = fan.faces;
        std::sort(faces.rbegin(), faces.rend());
        for (int fi : faces) { f.erase(f.begin() + fi); if (fi < (int)fsel.size()) fsel.erase(fsel.begin() + fi); }
        f.push_back(merged);
        fsel.push_back(0);
        gone[x] = 1;
    }
    for (int i = 0; i < (int)v.size(); ++i) if (gone[i]) vsel[i] = 0;
    CleanFaces(*this);
    RemoveUnusedVerts();
    SelectAll(false);
}

bool PolyMesh::Fill() {
    FixSelSizes(*this);
    auto sel = SelectedVerts();
    if (sel.size() < 2) return false;
    if (sel.size() == 2) {
        Edge e = MakeEdge(sel[0], sel[1]);
        for (auto x : Edges()) if (x == e) return false;
        loose.push_back(e);
        Flush(SelVert);
        return true;
    }
    // selected edges that form one closed loop
    std::map<int, std::vector<int>> adj;
    for (auto e : esel) { adj[e.first].push_back(e.second); adj[e.second].push_back(e.first); }
    std::vector<int> loop;
    bool isLoop = !adj.empty() && std::all_of(adj.begin(), adj.end(), [](auto& p) { return p.second.size() == 2; });
    if (isLoop) {
        int s = adj.begin()->first, prev = -1, cur = s;
        do {
            loop.push_back(cur);
            int nx = adj[cur][0] == prev ? adj[cur][1] : adj[cur][0];
            prev = cur; cur = nx;
        } while (cur != s && loop.size() <= adj.size());
        if (loop.size() != adj.size()) loop.clear();
    }
    if (loop.empty()) {
        // no loop: order the selected vertices around their centre in their best-fit plane
        if (sel.size() > 8) return false;
        P3 c = SelectionCenter();
        P3 n{};
        for (size_t i = 0; i < sel.size(); ++i) n = n + Cross(v[sel[i]] - c, v[sel[(i + 1) % sel.size()]] - c);
        n = Normalize(n);
        if (Length(n) < 0.5f) n = {0, 1, 0};
        P3 t = Normalize(Cross(n, std::fabs(n.y) < 0.9f ? P3{0, 1, 0} : P3{1, 0, 0})), bt = Cross(n, t);
        loop = sel;
        std::sort(loop.begin(), loop.end(), [&](int a, int b) {
            P3 da = v[a] - c, db = v[b] - c;
            return std::atan2(Dot(da, bt), Dot(da, t)) < std::atan2(Dot(db, bt), Dot(db, t));
        });
    }
    // orient against existing neighbouring faces: an existing face with a->b means the new one needs b->a
    auto ef = EdgeFaces();
    int agree = 0;
    for (size_t i = 0; i < loop.size(); ++i) {
        int a = loop[i], b = loop[(i + 1) % loop.size()];
        auto it = ef.find(MakeEdge(a, b));
        if (it == ef.end()) continue;
        for (int fi : it->second) {
            const auto& L = f[fi];
            int k = IndexIn(L, a);
            agree += L[(k + 1) % L.size()] == b ? -1 : 1;
        }
    }
    if (agree < 0) std::reverse(loop.begin(), loop.end());
    f.push_back(loop);
    FixSelSizes(*this);
    std::fill(fsel.begin(), fsel.end(), 0);
    fsel.back() = 1;
    CleanFaces(*this);
    Flush(SelFace);
    return true;
}

void PolyMesh::FlipNormals() {
    FixSelSizes(*this);
    for (size_t fi = 0; fi < f.size(); ++fi) if (fsel[fi]) std::reverse(f[fi].begin(), f[fi].end());
}

void PolyMesh::RecalcNormalsOutside() {
    FixSelSizes(*this);
    auto ef = EdgeFaces();
    std::vector<int> comp(f.size(), -1);
    int nComp = 0;
    auto dirOf = [&](int fi, int a, int b) {  // +1 if face fi runs a->b
        const auto& L = f[fi];
        int k = IndexIn(L, a);
        return L[(k + 1) % L.size()] == b ? 1 : -1;
    };
    for (int s = 0; s < (int)f.size(); ++s) {
        if (comp[s] >= 0) continue;
        std::queue<int> q; q.push(s); comp[s] = nComp;
        while (!q.empty()) {
            int fi = q.front(); q.pop();
            const auto L = f[fi];
            for (size_t i = 0; i < L.size(); ++i) {
                int a = L[i], b = L[(i + 1) % L.size()];
                for (int g : ef[MakeEdge(a, b)]) {
                    if (g == fi || comp[g] >= 0) continue;
                    if (dirOf(g, a, b) == 1) std::reverse(f[g].begin(), f[g].end());  // both run a->b: flip g
                    comp[g] = nComp;
                    q.push(g);
                }
            }
        }
        ++nComp;
    }
    // outward: positive signed volume per island
    std::vector<double> vol(nComp, 0);
    std::vector<int> tris, triFace;
    Triangulate(tris, &triFace);
    for (size_t t = 0; t < triFace.size(); ++t) {
        P3 a = v[tris[t * 3]], b = v[tris[t * 3 + 1]], c = v[tris[t * 3 + 2]];
        vol[comp[triFace[t]]] += Dot(a, Cross(b, c));
    }
    for (int fi = 0; fi < (int)f.size(); ++fi) if (vol[comp[fi]] < 0) std::reverse(f[fi].begin(), f[fi].end());
}

void PolyMesh::TranslateSelected(P3 d) {
    for (int i = 0; i < (int)v.size() && i < (int)vsel.size(); ++i) if (vsel[i]) v[i] = v[i] + d;
}

void PolyMesh::RemoveUnusedVerts(bool keepSelected) {
    std::vector<char> used(v.size(), 0);
    if (keepSelected) for (size_t i = 0; i < v.size() && i < vsel.size(); ++i) used[i] = vsel[i];
    for (auto& L : f) for (int i : L) used[i] = 1;
    for (auto e : loose) used[e.first] = used[e.second] = 1;
    std::vector<int> to(v.size(), -1);
    std::vector<P3> nv;
    std::vector<char> ns;
    for (int i = 0; i < (int)v.size(); ++i) {
        if (!used[i]) continue;
        to[i] = (int)nv.size();
        nv.push_back(v[i]);
        ns.push_back(i < (int)vsel.size() ? vsel[i] : 0);
    }
    for (auto& L : f) for (int& i : L) i = to[i];
    for (auto& e : loose) e = MakeEdge(to[e.first], to[e.second]);
    std::set<Edge> es;
    for (auto e : esel) if (to[e.first] >= 0 && to[e.second] >= 0) es.insert(MakeEdge(to[e.first], to[e.second]));
    v.swap(nv);
    vsel.swap(ns);
    esel.swap(es);
    FixSelSizes(*this);
}


// ── knife / bridge helpers ─────────────────────────────────────────────────────────────────────────
int PolyMesh::SplitEdge(int a, int b, P3 pos) {
    v.push_back(pos);
    int m = (int)v.size() - 1;
    for (auto& L : f) {
        int n = (int)L.size();
        for (int i = 0; i < n; ++i) {
            int x = L[i], y = L[(i + 1) % n];
            if ((x == a && y == b) || (x == b && y == a)) { L.insert(L.begin() + i + 1, m); break; }
        }
    }
    for (size_t i = 0; i < loose.size(); ++i)
        if (loose[i] == MakeEdge(a, b)) { loose[i] = MakeEdge(a, m); loose.push_back(MakeEdge(m, b)); break; }
    if (esel.erase(MakeEdge(a, b))) { esel.insert(MakeEdge(a, m)); esel.insert(MakeEdge(m, b)); }
    FixSelSizes(*this);
    return m;
}

bool PolyMesh::SplitFace(int fi, int va, int vb) {
    if (fi < 0 || fi >= (int)f.size() || va == vb) return false;
    auto L = f[fi];
    int n = (int)L.size(), i = -1, j = -1;
    for (int k = 0; k < n; ++k) { if (L[k] == va) i = k; if (L[k] == vb) j = k; }
    if (i < 0 || j < 0) return false;
    if ((i + 1) % n == j || (j + 1) % n == i) return false;   // already an edge
    std::vector<int> A, B;
    for (int k = i; ; k = (k + 1) % n) { A.push_back(L[k]); if (k == j) break; }
    for (int k = j; ; k = (k + 1) % n) { B.push_back(L[k]); if (k == i) break; }
    if (A.size() < 3 || B.size() < 3) return false;
    FixSelSizes(*this);
    char s = fsel[fi];
    f[fi] = A;
    f.push_back(B);
    fsel.push_back(s);
    return true;
}

// Bridge Edge Loops: two selected edge loops (closed or open, same vertex count) are joined by a band of
// quads. With faces selected, the faces are removed and their boundary loops bridged (tunnels through
// a mesh), like Blender.
bool PolyMesh::BridgeEdgeLoops() {
    FixSelSizes(*this);
    std::set<Edge> edges;
    auto sf = SelectedFaces();
    if (!sf.empty()) {
        std::map<Edge, int> count;
        for (int fi : sf)
            for (size_t i = 0; i < f[fi].size(); ++i) count[MakeEdge(f[fi][i], f[fi][(i + 1) % f[fi].size()])]++;
        for (auto& [e, c] : count) if (c == 1) edges.insert(e);
        std::vector<std::vector<int>> nf;
        for (size_t fi = 0; fi < f.size(); ++fi) if (!fsel[fi]) nf.push_back(f[fi]);
        f.swap(nf);
        fsel.assign(f.size(), 0);
    } else {
        edges = esel;
    }
    if (edges.size() < 2) return false;
    // components: every vertex must have degree <= 2
    std::map<int, std::vector<int>> adj;
    for (auto& e : edges) { adj[e.first].push_back(e.second); adj[e.second].push_back(e.first); }
    for (auto& [vtx, nb] : adj) if (nb.size() > 2) return false;
    std::set<int> seen;
    std::vector<std::vector<int>> chains;
    std::vector<bool> closed;
    auto walk = [&](int startV) {
        std::vector<int> c{startV};
        seen.insert(startV);
        int prev = -1, cur = startV;
        while (true) {
            int next = -1;
            for (int nb : adj[cur]) if (nb != prev && !seen.count(nb)) { next = nb; break; }
            if (next < 0) break;
            c.push_back(next); seen.insert(next); prev = cur; cur = next;
        }
        return c;
    };
    for (auto& [vtx, nb] : adj) if (nb.size() == 1 && !seen.count(vtx)) { chains.push_back(walk(vtx)); closed.push_back(false); }
    for (auto& [vtx, nb] : adj) if (!seen.count(vtx)) { chains.push_back(walk(vtx)); closed.push_back(true); }
    if (chains.size() != 2 || closed[0] != closed[1] || chains[0].size() != chains[1].size() || chains[0].size() < 2) return false;
    auto& A = chains[0];
    auto B = chains[1];
    int n = (int)A.size();
    bool loop = closed[0];
    // best alignment of B to A (rotation for loops, direction for both)
    float best = 1e30f;
    std::vector<int> bestB = B;
    for (int dir = 0; dir < 2; ++dir) {
        for (int off = 0; off < (loop ? n : 1); ++off) {
            float cost = 0;
            std::vector<int> C(n);
            for (int i = 0; i < n; ++i) {
                int k = dir == 0 ? (off + i) % n : ((off - i) % n + n) % n;
                if (!loop) k = dir == 0 ? i : n - 1 - i;
                C[i] = B[k];
                P3 d = v[A[i]] - v[C[i]];
                cost += Dot(d, d);
            }
            if (cost < best) { best = cost; bestB = C; }
        }
    }
    B = bestB;
    // winding: opposite to an existing face on A's edges, if any
    auto ef = EdgeFaces();
    bool flip = false;
    for (int i = 0; i + 1 < n || (loop && i < n); ++i) {
        int a0 = A[i], a1 = A[(i + 1) % n];
        auto it = ef.find(MakeEdge(a0, a1));
        if (it == ef.end() || it->second.empty()) continue;
        const auto& L = f[it->second[0]];
        for (size_t k = 0; k < L.size(); ++k)
            if (L[k] == a0 && L[(k + 1) % L.size()] == a1) flip = true;
        break;
    }
    size_t first = f.size();
    int segs = loop ? n : n - 1;
    for (int i = 0; i < segs; ++i) {
        int a0 = A[i], a1 = A[(i + 1) % n], b0 = B[i], b1 = B[(i + 1) % n];
        if (flip) f.push_back({a1, a0, b0, b1});
        else f.push_back({a0, a1, b1, b0});
    }
    FixSelSizes(*this);
    loose.erase(std::remove_if(loose.begin(), loose.end(), [&](const Edge& e) { return edges.count(e) > 0; }), loose.end());
    SelectAll(false);
    for (size_t k = first; k < f.size(); ++k) fsel[k] = 1;
    Flush(SelFace);
    return true;
}

}  // namespace hzedit
