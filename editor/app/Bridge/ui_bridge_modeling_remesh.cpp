// Isotropic triangle remeshing (Botsch & Kobbelt 2004): repeated
//   split edges > 4/3 L, collapse edges < 4/5 L, flip edges toward valence 6,
//   tangential relaxation + projection back onto the input surface (igl::AABB).
// Produces evenly sized, well-shaped triangles - the clean-up step after booleans leave slivers.
// Sharp features (dihedral > 45 degrees in the input) are preserved: feature edges are never flipped,
// feature vertices only slide along their crease, and corners (1 or 3+ feature edges) never move.
// This is our own implementation, not QuadriFlow: the output is triangles, not quads.
#include <Eigen/Core>
#include <igl/AABB.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace {

using Vec = Eigen::Vector3d;
using Tri = std::array<int, 3>;

inline uint64_t Key(int a, int b) {
    if (a > b) std::swap(a, b);
    return (uint64_t(uint32_t(a)) << 32) | uint32_t(b);
}

struct Remesher {
    std::vector<Vec> P;
    std::vector<Tri> F;
    std::vector<char> faceDead;
    double hi = 0, lo = 0;

    std::unordered_map<uint64_t, std::vector<int>> edgeFaces;
    std::vector<std::vector<int>> vertFaces;
    std::vector<char> boundary;
    std::unordered_set<uint64_t> feat;  // feature (crease) edges, kept up to date through split/collapse
    std::vector<int> fcnt;              // feature edges per vertex: 0 free, 2 on a crease, else corner

    bool Corner(int v) const { return fcnt[v] != 0 && fcnt[v] != 2; }

    void MarkFeatures(double cosThreshold) {
        Build();
        for (auto& [k, fs] : edgeFaces) {
            if (fs.size() != 2) { feat.insert(k); continue; }
            Vec n0 = Normal(P[F[fs[0]][0]], P[F[fs[0]][1]], P[F[fs[0]][2]]);
            Vec n1 = Normal(P[F[fs[1]][0]], P[F[fs[1]][1]], P[F[fs[1]][2]]);
            if (n0.norm() < 1e-12 || n1.norm() < 1e-12 || n0.normalized().dot(n1.normalized()) < cosThreshold) feat.insert(k);
        }
    }

    void Build() {
        edgeFaces.clear();
        edgeFaces.reserve(F.size() * 2);
        vertFaces.assign(P.size(), {});
        for (int f = 0; f < (int)F.size(); ++f) {
            if (faceDead[f]) continue;
            for (int i = 0; i < 3; ++i) {
                edgeFaces[Key(F[f][i], F[f][(i + 1) % 3])].push_back(f);
                vertFaces[F[f][i]].push_back(f);
            }
        }
        boundary.assign(P.size(), 0);
        for (auto& [k, fs] : edgeFaces)
            if (fs.size() != 2) boundary[int(k >> 32)] = boundary[int(k & 0xffffffffu)] = 1;
        fcnt.assign(P.size(), 0);
        for (uint64_t k : feat) { ++fcnt[int(k >> 32)]; ++fcnt[int(k & 0xffffffffu)]; }
    }

    void Compact() {
        size_t n = 0;
        for (size_t f = 0; f < F.size(); ++f)
            if (!faceDead[f]) F[n++] = F[f];
        F.resize(n);
        faceDead.assign(n, 0);
    }

    std::vector<int> Neighbours(int v) const {
        std::vector<int> n;
        for (int f : vertFaces[v])
            for (int x : F[f])
                if (x != v && std::find(n.begin(), n.end(), x) == n.end()) n.push_back(x);
        return n;
    }

    static Vec Normal(const Vec& a, const Vec& b, const Vec& c) { return (b - a).cross(c - a); }

    // ---- 1. split long edges -------------------------------------------------------------
    bool SplitPass() {
        Build();
        std::vector<std::pair<double, uint64_t>> longE;
        for (auto& [k, fs] : edgeFaces) {
            double l = (P[int(k >> 32)] - P[int(k & 0xffffffffu)]).norm();
            if (l > hi) longE.push_back({l, k});
        }
        std::sort(longE.begin(), longE.end(), [](auto& x, auto& y) { return x.first > y.first; });
        std::vector<char> locked(F.size(), 0);
        bool any = false;
        for (auto& [l, k] : longE) {
            const auto& fs = edgeFaces[k];
            if (fs.size() > 2) continue;
            bool skip = false;
            for (int f : fs) skip |= locked[f] != 0;
            if (skip) continue;
            int a = int(k >> 32), b = int(k & 0xffffffffu);
            int m = (int)P.size();
            P.push_back((P[a] + P[b]) * 0.5);
            if (feat.erase(k)) { feat.insert(Key(a, m)); feat.insert(Key(m, b)); }
            for (int f : fs) {
                int i = 0;
                while (!((F[f][i] == a || F[f][i] == b) && (F[f][(i + 1) % 3] == a || F[f][(i + 1) % 3] == b))) ++i;
                int u = F[f][i], v = F[f][(i + 1) % 3], w = F[f][(i + 2) % 3];
                F[f] = {u, m, w};
                F.push_back({m, v, w});
                faceDead.push_back(0);
                locked[f] = 1;
                locked.push_back(1);
            }
            any = true;
        }
        return any;
    }

    // ---- 2. collapse short edges ---------------------------------------------------------
    bool CollapsePass() {
        Build();
        std::vector<std::pair<double, uint64_t>> shortE;
        for (auto& [k, fs] : edgeFaces) {
            double l = (P[int(k >> 32)] - P[int(k & 0xffffffffu)]).norm();
            if (l < lo && fs.size() == 2) shortE.push_back({l, k});
        }
        std::sort(shortE.begin(), shortE.end());
        std::vector<char> locked(P.size(), 0);
        bool any = false;
        for (auto& [l, k] : shortE) {
            int a = int(k >> 32), b = int(k & 0xffffffffu);
            if (locked[a] || locked[b] || boundary[a] || boundary[b]) continue;
            // b is removed, a is kept. A feature vertex may only absorb, or slide along its own crease.
            const bool isFeat = feat.count(k) != 0;
            bool fa = fcnt[a] > 0, fb = fcnt[b] > 0;
            if (fb && !fa) { std::swap(a, b); std::swap(fa, fb); }
            if (fa && fb) {
                if (!isFeat) continue;                   // would pinch two creases together
                if (Corner(b)) { std::swap(a, b); }
                if (Corner(b)) continue;                 // both corners
            }
            auto na = Neighbours(a), nb = Neighbours(b);
            std::vector<int> common;
            for (int x : na)
                if (x != b && std::find(nb.begin(), nb.end(), x) != nb.end()) common.push_back(x);
            if (common.size() != 2) continue;  // link condition: keeps the mesh manifold
            std::unordered_set<int> uni(na.begin(), na.end());
            uni.insert(nb.begin(), nb.end());
            uni.erase(a);
            uni.erase(b);
            if (uni.size() < 3) continue;  // would degenerate (e.g. a tetrahedron)
            bool ok = true;
            for (int c : common) ok &= Neighbours(c).size() > 3;
            if (!ok) continue;
            Vec p = fa ? P[a] : (P[a] + P[b]) * 0.5;
            for (int n : uni) ok &= (p - P[n]).norm() < hi;  // don't create new long edges
            if (!ok) continue;
            // no face may flip or degenerate
            for (int v : {a, b})
                for (int f : vertFaces[v]) {
                    const Tri& t = F[f];
                    if ((t[0] == a || t[1] == a || t[2] == a) && (t[0] == b || t[1] == b || t[2] == b)) continue;
                    Vec q[3];
                    for (int i = 0; i < 3; ++i) q[i] = (t[i] == v) ? p : P[t[i]];
                    Vec n0 = Normal(P[t[0]], P[t[1]], P[t[2]]), n1 = Normal(q[0], q[1], q[2]);
                    if (n1.norm() < 1e-12 || n0.dot(n1) < 0.2 * n0.norm() * n1.norm()) ok = false;
                }
            if (!ok) continue;
            P[a] = p;
            feat.erase(Key(a, b));
            for (int n : nb)
                if (n != a && feat.erase(Key(b, n))) feat.insert(Key(a, n));
            for (int f : vertFaces[b]) {
                Tri& t = F[f];
                if (t[0] == a || t[1] == a || t[2] == a) faceDead[f] = 1;
                else for (int& x : t) if (x == b) x = a;
            }
            locked[a] = locked[b] = 1;
            for (int n : uni) locked[n] = 1;
            any = true;
        }
        Compact();
        return any;
    }

    // ---- 3. flip edges toward valence 6 --------------------------------------------------
    void FlipPass() {
        Build();
        std::vector<int> val(P.size(), 0);
        for (auto& [k, fs] : edgeFaces) { ++val[int(k >> 32)]; ++val[int(k & 0xffffffffu)]; }
        std::vector<char> locked(P.size(), 0);
        std::vector<uint64_t> keys;
        keys.reserve(edgeFaces.size());
        for (auto& kv : edgeFaces) keys.push_back(kv.first);
        std::sort(keys.begin(), keys.end());  // deterministic order
        for (uint64_t k : keys) {
            const auto& fs = edgeFaces[k];
            if (fs.size() != 2 || feat.count(k)) continue;
            int a = int(k >> 32), b = int(k & 0xffffffffu);
            if (locked[a] || locked[b]) continue;
            // orient: face f1 contains a->b, f2 contains b->a
            int f1 = fs[0], f2 = fs[1];
            auto has = [&](int f, int u, int v) {
                for (int i = 0; i < 3; ++i) if (F[f][i] == u && F[f][(i + 1) % 3] == v) return true;
                return false;
            };
            if (!has(f1, a, b)) std::swap(f1, f2);
            if (!has(f1, a, b) || !has(f2, b, a)) continue;  // inconsistent orientation
            auto opp = [&](int f) { for (int x : F[f]) if (x != a && x != b) return x; return -1; };
            int c = opp(f1), d = opp(f2);
            if (c == d || locked[c] || locked[d] || edgeFaces.count(Key(c, d))) continue;
            if (val[a] <= 3 || val[b] <= 3) continue;
            if ((P[c] - P[d]).norm() > hi) continue;  // a flip must not create a long edge
            auto dev = [](int v) { return std::abs(v - 6); };
            int before = dev(val[a]) + dev(val[b]) + dev(val[c]) + dev(val[d]);
            int after = dev(val[a] - 1) + dev(val[b] - 1) + dev(val[c] + 1) + dev(val[d] + 1);
            if (after >= before) continue;
            Vec nOld = Normal(P[a], P[b], P[c]).normalized() + Normal(P[b], P[a], P[d]).normalized();
            Vec n1 = Normal(P[a], P[d], P[c]), n2 = Normal(P[d], P[b], P[c]);
            if (n1.norm() < 1e-12 || n2.norm() < 1e-12 || n1.dot(nOld) <= 0 || n2.dot(nOld) <= 0) continue;
            F[f1] = {a, d, c};
            F[f2] = {d, b, c};
            --val[a]; --val[b]; ++val[c]; ++val[d];
            locked[a] = locked[b] = locked[c] = locked[d] = 1;
        }
    }

    // ---- 4. tangential relaxation + projection ----------------------------------------------
    void Relax(const igl::AABB<Eigen::MatrixXd, 3>& tree, const Eigen::MatrixXd& V0, const Eigen::MatrixXi& F0) {
        Build();
        std::vector<Vec> N(P.size(), Vec::Zero());
        for (const Tri& t : F) {
            Vec n = Normal(P[t[0]], P[t[1]], P[t[2]]);
            for (int x : t) N[x] += n;
        }
        std::vector<Vec> Q = P;
        std::vector<int> movable;
        for (int v = 0; v < (int)P.size(); ++v) {
            if (vertFaces[v].empty() || boundary[v] || Corner(v)) continue;
            auto nb = Neighbours(v);
            if (fcnt[v] == 2) {
                std::vector<int> fn;
                for (int x : nb) if (feat.count(Key(v, x))) fn.push_back(x);
                if (fn.size() != 2) continue;
                Vec t = (P[fn[1]] - P[fn[0]]).normalized();
                Vec d = (P[fn[0]] + P[fn[1]]) * 0.5 - P[v];
                Q[v] = P[v] + t * t.dot(d);  // slide along the crease only
                movable.push_back(v);
                continue;
            }
            Vec c = Vec::Zero();
            for (int x : nb) c += P[x];
            c /= double(nb.size());
            Vec n = N[v].norm() > 1e-12 ? N[v].normalized() : Vec::Zero();
            Vec d = c - P[v];
            Q[v] = P[v] + (d - n * n.dot(d));
            movable.push_back(v);
        }
        if (movable.empty()) return;
        Eigen::MatrixXd pts(movable.size(), 3);
        for (size_t i = 0; i < movable.size(); ++i) pts.row(i) = Q[movable[i]].transpose();
        Eigen::VectorXd sqr;
        Eigen::VectorXi idx;
        Eigen::MatrixXd closest;
        tree.squared_distance(V0, F0, pts, sqr, idx, closest);
        for (size_t i = 0; i < movable.size(); ++i) P[movable[i]] = closest.row(i).transpose();
    }

    void RemoveUnusedVerts() {
        std::vector<int> remap(P.size(), -1);
        std::vector<Vec> Pn;
        for (Tri& t : F)
            for (int& x : t) {
                if (remap[x] < 0) { remap[x] = (int)Pn.size(); Pn.push_back(P[x]); }
                x = remap[x];
            }
        P.swap(Pn);
    }
};

}  // namespace

extern "C" {

// targetLen <= 0 means "use the input's mean edge length". Returns 0 on success, -1 on bad input.
// Output buffers are new[]-allocated; free with BridgeModel_FreeFloatBuffer / BridgeModel_FreeIntBuffer.
__declspec(dllexport) int BridgeModel_Remesh(const float* verts, int vcount, const int* faces, int fcount,
                                             float targetLen, int iterations,
                                             float** outV, int* outVc, int** outF, int* outFc) {
    if (!verts || !faces || vcount < 3 || fcount < 1 || !outV || !outVc || !outF || !outFc) return -1;
    *outV = nullptr; *outF = nullptr; *outVc = *outFc = 0;
    for (int i = 0; i < fcount * 3; ++i)
        if (faces[i] < 0 || faces[i] >= vcount) return -1;

    Remesher r;
    r.P.resize(vcount);
    for (int i = 0; i < vcount; ++i) r.P[i] = Vec(verts[i * 3], verts[i * 3 + 1], verts[i * 3 + 2]);
    r.F.resize(fcount);
    for (int f = 0; f < fcount; ++f) r.F[f] = {faces[f * 3], faces[f * 3 + 1], faces[f * 3 + 2]};
    r.faceDead.assign(fcount, 0);

    Eigen::MatrixXd V0(vcount, 3);
    Eigen::MatrixXi F0(fcount, 3);
    for (int i = 0; i < vcount; ++i) V0.row(i) = r.P[i].transpose();
    for (int f = 0; f < fcount; ++f) F0.row(f) << r.F[f][0], r.F[f][1], r.F[f][2];
    igl::AABB<Eigen::MatrixXd, 3> tree;
    tree.init(V0, F0);

    double L = targetLen;
    if (!(L > 0)) {
        double sum = 0;
        for (const Tri& t : r.F)
            for (int i = 0; i < 3; ++i) sum += (r.P[t[i]] - r.P[t[(i + 1) % 3]]).norm();
        L = sum / (3.0 * fcount);
    }
    if (!(L > 0)) return -1;
    r.hi = 4.0 / 3.0 * L;
    r.lo = 4.0 / 5.0 * L;
    iterations = std::clamp(iterations, 1, 50);
    r.MarkFeatures(std::cos(45.0 * 3.14159265358979 / 180.0));

    for (int it = 0; it < iterations; ++it) {
        for (int s = 0; s < 12 && r.SplitPass(); ++s) {}
        if (r.P.size() > 2000000) break;  // runaway guard for tiny target lengths
        for (int s = 0; s < 12 && r.CollapsePass(); ++s) {}
        r.FlipPass();
        r.Relax(tree, V0, F0);
    }
    // Relaxation can stretch a few edges near fixed creases past 4/3 L; a last split + flip bounds them.
    for (int s = 0; s < 12 && r.SplitPass(); ++s) {}
    r.FlipPass();
    r.RemoveUnusedVerts();

    *outVc = (int)r.P.size();
    *outFc = (int)r.F.size();
    *outV = new float[r.P.size() * 3];
    *outF = new int[r.F.size() * 3];
    for (size_t i = 0; i < r.P.size(); ++i)
        for (int k = 0; k < 3; ++k) (*outV)[i * 3 + k] = (float)r.P[i][k];
    for (size_t f = 0; f < r.F.size(); ++f)
        for (int k = 0; k < 3; ++k) (*outF)[f * 3 + k] = r.F[f][k];
    return 0;
}

}  // extern "C"
