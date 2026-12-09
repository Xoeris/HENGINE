// Volcane — Nanite-style cluster LOD builder implementation (Phase 1).
//
// Algorithm summary:
//  1. WeldSceneTris    weld Scene::Tri (Moller-Trumbore form) back to indexed vertices.
//  2. PartitionClusters  greedy region-growing over the triangle adjacency graph, seeded by
//                        spatial Morton order; clusters <= maxClusterTris triangles.
//  3. GroupClusters    union-find on shared-edge counts, up to 4 clusters per group.
//  4. CollapseGroup    quadric-error-metric (QEM) edge collapse with boundary edges locked,
//                      targeting kSimplify * triCount triangles. Records max displacement as
//                      the group's geometric error.
//  5. Re-split the simplified triangles into new clusters -> next level; repeat from 3
//     until one cluster remains (the root).
//  6. Back-propagate parentError: parentError >= lodError at every cluster.
//
// Not compiled into the viewport yet; Aetheris still renders.
#include "volcane_cluster.h"
#include "volcane_scene.h"

#include <algorithm>
#include <array>
#include <cassert>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <functional>
#include <unordered_map>
#include <unordered_set>

namespace volcane {

// ============================================================================
// Helpers
// ============================================================================

static uint64_t MortonPart1By2(uint64_t x) {
    x &= 0x1fffff;
    x = (x | (x << 32)) & 0x1f00000000ffffull;
    x = (x | (x << 16)) & 0x1f0000ff0000ffull;
    x = (x | (x <<  8)) & 0x100f00f00f00f00full;
    x = (x | (x <<  4)) & 0x10c30c30c30c3ull;
    x = (x | (x <<  2)) & 0x1249249249249ull;
    return x;
}
static uint64_t Morton3(uint64_t x, uint64_t y, uint64_t z) {
    return MortonPart1By2(x) | (MortonPart1By2(y) << 1) | (MortonPart1By2(z) << 2);
}

// Edge key: canonical (lo, hi) vertex pair.
struct Edge {
    int a, b;
    bool operator==(const Edge& o) const { return a == o.a && b == o.b; }
};
struct EdgeHash {
    size_t operator()(Edge e) const {
        return std::hash<uint64_t>{}(((uint64_t)(unsigned)e.a << 32) | (unsigned)e.b);
    }
};
static Edge makeEdge(int u, int v) { return u < v ? Edge{u, v} : Edge{v, u}; }

// Union-Find with path compression and union by rank.
struct UF {
    std::vector<int> p, rank_;
    explicit UF(int n) : p(n), rank_(n, 0) { for (int i = 0; i < n; ++i) p[i] = i; }
    int find(int x) { while (p[x] != x) { p[x] = p[p[x]]; x = p[x]; } return x; }
    void unite(int a, int b) {
        a = find(a); b = find(b);
        if (a == b) return;
        if (rank_[a] < rank_[b]) std::swap(a, b);
        p[b] = a;
        if (rank_[a] == rank_[b]) ++rank_[a];
    }
};

// ============================================================================
// Step 1: weld Scene::tris
// ============================================================================

MeshInput WeldSceneTris(const std::vector<Tri>& tris) {
    MeshInput out;
    struct Key {
        std::array<uint16_t, 8> d{};
        bool operator==(const Key& o) const { return d == o.d; }
    };
    struct KHash {
        size_t operator()(const Key& k) const {
            size_t h = 0;
            for (auto v : k.d) h = h * 2654435761ull ^ v;
            return h;
        }
    };

    // Global position bounds for quantisation.
    V3 glo{1e30f, 1e30f, 1e30f}, ghi{-1e30f,-1e30f,-1e30f};
    for (const auto& t : tris) {
        V3 a = t.p0, b = t.p0 + t.e1, c = t.p0 + t.e2;
        glo = vmin(glo, vmin(a, vmin(b, c)));
        ghi = vmax(ghi, vmax(a, vmax(b, c)));
    }

    auto quant = [](float f, float lo, float hi) -> uint16_t {
        float t = (f - lo) / (hi - lo + 1e-10f);
        return (uint16_t)std::min(65535.0f, std::max(0.0f, t * 65535.0f));
    };

    std::unordered_map<Key, int, KHash> index;
    for (int ti = 0; ti < (int)tris.size(); ++ti) {
        const Tri& t = tris[ti];
        V3 pos[3] = { t.p0, t.p0 + t.e1, t.p0 + t.e2 };
        V3 nrm[3] = { t.n0, t.n1, t.n2 };
        float uvs[3][2] = { {t.uv[0],t.uv[1]}, {t.uv[2],t.uv[3]}, {t.uv[4],t.uv[5]} };
        MeshInput::Face f2; f2.mat = t.mat; f2.origIdx = ti;
        for (int vi = 0; vi < 3; ++vi) {
            Key k;
            k.d[0] = quant(pos[vi].x, glo.x, ghi.x);
            k.d[1] = quant(pos[vi].y, glo.y, ghi.y);
            k.d[2] = quant(pos[vi].z, glo.z, ghi.z);
            k.d[3] = quant(nrm[vi].x, -1, 1);
            k.d[4] = quant(nrm[vi].y, -1, 1);
            k.d[5] = quant(nrm[vi].z, -1, 1);
            k.d[6] = quant(uvs[vi][0], 0, 1);
            k.d[7] = quant(uvs[vi][1], 0, 1);
            auto it = index.find(k);
            if (it == index.end()) {
                int id = (int)out.verts.size();
                MeshInput::Vertex v2;
                v2.pos = pos[vi]; v2.nrm = nrm[vi]; v2.u = uvs[vi][0]; v2.v = uvs[vi][1];
                out.verts.push_back(v2);
                index[k] = id;
                f2.v[vi] = id;
            } else {
                f2.v[vi] = it->second;
            }
        }
        out.faces.push_back(f2);
    }
    return out;
}

// ============================================================================
// Step 2: adjacency + partition
// ============================================================================

static std::vector<std::vector<int>> BuildAdjacency(const MeshInput& m) {
    std::unordered_map<Edge, std::vector<int>, EdgeHash> edgeMap;
    edgeMap.reserve(m.faces.size() * 3);
    for (int fi = 0; fi < (int)m.faces.size(); ++fi) {
        const auto& f = m.faces[fi];
        for (int e = 0; e < 3; ++e)
            edgeMap[makeEdge(f.v[e], f.v[(e+1)%3])].push_back(fi);
    }
    std::vector<std::vector<int>> adj(m.faces.size());
    for (auto& kv : edgeMap) {
        auto& list = kv.second;
        for (int i = 0; i < (int)list.size(); ++i)
            for (int j = i+1; j < (int)list.size(); ++j) {
                adj[list[i]].push_back(list[j]);
                adj[list[j]].push_back(list[i]);
            }
    }
    return adj;
}

static std::vector<int> MortonSort(const MeshInput& m) {
    V3 lo{1e30f, 1e30f, 1e30f}, hi{-1e30f,-1e30f,-1e30f};
    for (const auto& f : m.faces)
        for (int i = 0; i < 3; ++i) { lo = vmin(lo, m.verts[f.v[i]].pos); hi = vmax(hi, m.verts[f.v[i]].pos); }
    V3 range = hi - lo;
    auto safeDiv = [](float a, float b) { return b > 1e-10f ? a / b : 0.0f; };
    const uint64_t bits = (1 << 20) - 1;
    std::vector<std::pair<uint64_t,int>> mc(m.faces.size());
    for (int fi = 0; fi < (int)m.faces.size(); ++fi) {
        V3 c{};
        for (int i = 0; i < 3; ++i) c = c + m.verts[m.faces[fi].v[i]].pos;
        c = c * (1.0f/3.0f);
        uint64_t xi = (uint64_t)(safeDiv(c.x - lo.x, range.x) * bits);
        uint64_t yi = (uint64_t)(safeDiv(c.y - lo.y, range.y) * bits);
        uint64_t zi = (uint64_t)(safeDiv(c.z - lo.z, range.z) * bits);
        mc[fi] = {Morton3(xi, yi, zi), fi};
    }
    std::sort(mc.begin(), mc.end());
    std::vector<int> order(mc.size());
    for (size_t i = 0; i < mc.size(); ++i) order[i] = mc[i].second;
    return order;
}

static std::vector<int> PartitionClusters(const MeshInput& m,
                                          const std::vector<std::vector<int>>& adj,
                                          int maxTris,
                                          const std::vector<int>* faceKey = nullptr) {
    // Greedy region growing from Morton-ordered seeds. A cluster never crosses a face key (the group a face
    // was simplified in: Nanite re-splits each group on its own) and never exceeds 255 unique vertices,
    // because the compressed format stores 8-bit local vertex indices.
    const int kMaxVerts = 255;
    int n = (int)m.faces.size();
    std::vector<int> assign(n, -1);
    std::vector<int> order = MortonSort(m);
    std::vector<int> vertMark(m.verts.size(), -1);   // cluster id that already counts this vertex
    int clId = 0;
    for (int seed : order) {
        if (assign[seed] != -1) continue;
        int verts = 0;
        auto newVerts = [&](int fi) {
            int c = 0;
            for (int k = 0; k < 3; ++k) {
                int v = m.faces[fi].v[k];
                bool dup = (k > 0 && m.faces[fi].v[0] == v) || (k > 1 && m.faces[fi].v[1] == v);
                if (vertMark[v] != clId && !dup) ++c;
            }
            return c;
        };
        auto take = [&](int fi) {
            assign[fi] = clId;
            for (int k = 0; k < 3; ++k) { int v = m.faces[fi].v[k]; if (vertMark[v] != clId) { vertMark[v] = clId; ++verts; } }
        };
        std::vector<int> frontier = {seed};
        take(seed);
        int count = 1;
        size_t head = 0;
        while (head < frontier.size() && count < maxTris) {
            int cur = frontier[head++];
            for (int nb : adj[cur]) {
                if (assign[nb] != -1) continue;
                if (faceKey && (*faceKey)[nb] != (*faceKey)[seed]) continue;
                if (verts + newVerts(nb) > kMaxVerts) continue;
                take(nb);
                frontier.push_back(nb);
                if (++count >= maxTris) break;
            }
        }
        ++clId;
    }
    return assign;
}

// ============================================================================
// Step 3: group clusters (up to groupSize per group)
// ============================================================================

static std::vector<ClusterGroup> GroupClusters(const MeshInput& m,
                                               const std::vector<int>& assign,
                                               int numClusters,
                                               int groupSize = 4) {
    std::unordered_map<Edge, std::pair<int,int>, EdgeHash> clEdge;
    std::unordered_map<uint64_t, int> pairCount;
    for (int fi = 0; fi < (int)m.faces.size(); ++fi) {
        const auto& f = m.faces[fi];
        int ca = assign[fi];
        for (int e = 0; e < 3; ++e) {
            Edge ed = makeEdge(f.v[e], f.v[(e+1)%3]);
            auto it = clEdge.find(ed);
            if (it == clEdge.end()) {
                clEdge[ed] = {ca, -1};
            } else if (it->second.second == -1 && it->second.first != ca) {
                int cb = it->second.first;
                it->second.second = ca;
                uint64_t pk = ((uint64_t)std::min(ca,cb) << 32) | (unsigned)std::max(ca,cb);
                pairCount[pk]++;
            }
        }
    }
    UF uf(numClusters);
    std::vector<std::pair<int,uint64_t>> pairs;
    for (auto& kv : pairCount) pairs.push_back({kv.second, kv.first});
    std::sort(pairs.rbegin(), pairs.rend());
    std::vector<int> groupSizes(numClusters, 1);
    for (auto& [cnt, pk] : pairs) {
        int ca = (int)(pk >> 32), cb = (int)(pk & 0xffffffff);
        int ra = uf.find(ca), rb = uf.find(cb);
        if (ra == rb) continue;
        if (groupSizes[ra] + groupSizes[rb] > groupSize) continue;
        int sz = groupSizes[ra] + groupSizes[rb];
        uf.unite(ra, rb);
        groupSizes[uf.find(ra)] = sz;
    }
    std::unordered_map<int,int> rootToGroup;
    std::vector<ClusterGroup> groups;
    for (int c = 0; c < numClusters; ++c) {
        int r = uf.find(c);
        auto it = rootToGroup.find(r);
        if (it == rootToGroup.end()) {
            rootToGroup[r] = (int)groups.size();
            groups.push_back({});
        }
        groups[rootToGroup[r]].clusters.push_back(c);
    }
    return groups;
}

// ============================================================================
// Step 4: QEM edge collapse with locked boundary edges
// ============================================================================

struct Quadric {
    double q[10] = {};
    void addPlane(double a, double b, double c, double d) {
        q[0]+=a*a; q[1]+=a*b; q[2]+=a*c; q[3]+=a*d;
        q[4]+=b*b; q[5]+=b*c; q[6]+=b*d;
        q[7]+=c*c; q[8]+=c*d;
        q[9]+=d*d;
    }
    void add(const Quadric& o) { for (int i=0;i<10;++i) q[i]+=o.q[i]; }
    double eval(double x, double y, double z) const {
        return q[0]*x*x + 2*q[1]*x*y + 2*q[2]*x*z + 2*q[3]*x
             + q[4]*y*y + 2*q[5]*y*z + 2*q[6]*y
             + q[7]*z*z + 2*q[8]*z
             + q[9];
    }
    bool optimalPos(double& ox, double& oy, double& oz) const {
        double A[3][3] = {{ q[0],q[1],q[2] },{ q[1],q[4],q[5] },{ q[2],q[5],q[7] }};
        double b[3] = {-q[3],-q[6],-q[8]};
        auto det3 = [](double m[3][3]) {
            return m[0][0]*(m[1][1]*m[2][2]-m[1][2]*m[2][1])
                  -m[0][1]*(m[1][0]*m[2][2]-m[1][2]*m[2][0])
                  +m[0][2]*(m[1][0]*m[2][1]-m[1][1]*m[2][0]);
        };
        double det = det3(A);
        if (std::fabs(det) < 1e-12) return false;
        double inv = 1.0 / det;
        auto solve = [&](int col) {
            double M[3][3];
            for (int r=0;r<3;++r) for (int c=0;c<3;++c) M[r][c]=(c==col)?b[r]:A[r][c];
            return det3(M)*inv;
        };
        ox = solve(0); oy = solve(1); oz = solve(2);
        return true;
    }
};

struct QEMVertex { double x,y,z; Quadric q; bool removed=false, boundary=false; };
struct QEMFace   { int v[3]; int mat, origTri; bool removed=false, groupFace=false; };

static void ComputeQuadrics(std::vector<QEMVertex>& verts, const std::vector<QEMFace>& faces) {
    for (const auto& f : faces) {
        if (f.removed) continue;
        double ax=verts[f.v[0]].x, ay=verts[f.v[0]].y, az=verts[f.v[0]].z;
        double bx=verts[f.v[1]].x, by=verts[f.v[1]].y, bz=verts[f.v[1]].z;
        double cx=verts[f.v[2]].x, cy=verts[f.v[2]].y, cz=verts[f.v[2]].z;
        double nx=(by-ay)*(cz-az)-(bz-az)*(cy-ay);
        double ny=(bz-az)*(cx-ax)-(bx-ax)*(cz-az);
        double nz=(bx-ax)*(cy-ay)-(by-ay)*(cx-ax);
        double nl=std::sqrt(nx*nx+ny*ny+nz*nz);
        if (nl<1e-18) continue;
        double inv=1.0/nl;
        nx*=inv; ny*=inv; nz*=inv;
        double d=-(nx*ax+ny*ay+nz*az);
        double area=nl*0.5;
        Quadric kp; kp.addPlane(nx,ny,nz,d);
        for (int i=0;i<3;++i) for (int k=0;k<10;++k) verts[f.v[i]].q.q[k] += kp.q[k]*area;
    }
}

// A vertex is locked when it lies on an edge that is open (one face) or shared by faces of two different
// groups. Only unlocked vertices move, so groups simplify independently and never open cracks between them.
static void MarkGroupBoundaries(std::vector<QEMVertex>& verts, const std::vector<QEMFace>& faces, const std::vector<int>& faceGroup) {
    std::unordered_map<Edge, std::pair<int, int>, EdgeHash> edges;   // (face count, group of first face or -2 if mixed)
    edges.reserve(faces.size() * 3);
    for (int fi = 0; fi < (int)faces.size(); ++fi) {
        const auto& f = faces[fi];
        for (int e = 0; e < 3; ++e) {
            auto& rec = edges[makeEdge(f.v[e], f.v[(e + 1) % 3])];
            if (rec.first == 0) rec.second = faceGroup[fi];
            else if (rec.second != faceGroup[fi]) rec.second = -2;
            ++rec.first;
        }
    }
    for (auto& kv : edges)
        if (kv.second.first != 2 || kv.second.second == -2) { verts[kv.first.a].boundary = true; verts[kv.first.b].boundary = true; }
}

struct QEMEdge { int a,b; double cost; double px,py,pz;
    bool operator>(const QEMEdge& o) const { return cost>o.cost; } };

static inline void FaceNormal(const std::vector<QEMVertex>& V, const int v[3], double& nx, double& ny, double& nz) {
    double ax=V[v[0]].x, ay=V[v[0]].y, az=V[v[0]].z;
    double bx=V[v[1]].x-ax, by=V[v[1]].y-ay, bz=V[v[1]].z-az;
    double cx=V[v[2]].x-ax, cy=V[v[2]].y-ay, cz=V[v[2]].z-az;
    nx = by*cz-bz*cy; ny = bz*cx-bx*cz; nz = bx*cy-by*cx;
}

// QEM edge collapse inside one group until it has targetFaces faces (or nothing legal is left).
// Locked (boundary) vertices never move; a collapse onto a locked vertex keeps its position. Collapses that
// would flip a face are rejected. Returns the largest distance any collapsed vertex moved (the group error).
static float CollapseGroup(std::vector<QEMVertex>& verts,
                           std::vector<QEMFace>& faces,
                           const std::vector<int>& groupFaceIds,
                           int targetFaces) {
    struct Heap {
        std::vector<QEMEdge> data;
        void push(const QEMEdge& e) { data.push_back(e); std::push_heap(data.begin(),data.end(),std::greater<QEMEdge>{}); }
        QEMEdge pop() { std::pop_heap(data.begin(),data.end(),std::greater<QEMEdge>{}); QEMEdge e=data.back(); data.pop_back(); return e; }
        bool empty() const { return data.empty(); }
    } heap;

    std::unordered_map<int, std::vector<int>> vf;   // vertex -> incident group faces
    for (int fi : groupFaceIds) for (int k = 0; k < 3; ++k) vf[faces[fi].v[k]].push_back(fi);

    auto candidate = [&](int a, int b) {
        const QEMVertex &A = verts[a], &B = verts[b];
        if (A.removed || B.removed || (A.boundary && B.boundary)) return;
        Quadric qc = A.q; qc.add(B.q);
        double px, py, pz;
        if (A.boundary)      { px = A.x; py = A.y; pz = A.z; }
        else if (B.boundary) { px = B.x; py = B.y; pz = B.z; }
        else {
            // best of: QEM optimum, either endpoint, midpoint
            double cand[4][3] = {{A.x,A.y,A.z},{B.x,B.y,B.z},{(A.x+B.x)*0.5,(A.y+B.y)*0.5,(A.z+B.z)*0.5},{0,0,0}};
            int nc = 3;
            if (qc.optimalPos(cand[3][0], cand[3][1], cand[3][2])) {
                // reject an optimum far outside the edge (ill-conditioned quadric on flat regions)
                double ex=B.x-A.x, ey=B.y-A.y, ez=B.z-A.z, l2=ex*ex+ey*ey+ez*ez;
                double dx=cand[3][0]-cand[2][0], dy=cand[3][1]-cand[2][1], dz=cand[3][2]-cand[2][2];
                if (dx*dx+dy*dy+dz*dz <= l2 * 4.0) nc = 4;
            }
            int best = 0; double bc = 1e300;
            for (int i = 0; i < nc; ++i) { double c = qc.eval(cand[i][0], cand[i][1], cand[i][2]); if (c < bc) { bc = c; best = i; } }
            px = cand[best][0]; py = cand[best][1]; pz = cand[best][2];
        }
        QEMEdge e; e.a = a; e.b = b; e.px = px; e.py = py; e.pz = pz; e.cost = std::max(0.0, qc.eval(px, py, pz));
        heap.push(e);
    };

    {
        std::unordered_set<uint64_t> seen;
        for (int fi : groupFaceIds) {
            const auto& f = faces[fi];
            for (int e = 0; e < 3; ++e) {
                int a = f.v[e], b = f.v[(e + 1) % 3];
                uint64_t k = ((uint64_t)(unsigned)std::min(a, b) << 32) | (unsigned)std::max(a, b);
                if (seen.insert(k).second) candidate(a, b);
            }
        }
    }

    int remaining = 0;
    for (int fi : groupFaceIds) if (!faces[fi].removed) ++remaining;
    float maxErr = 0;

    while (!heap.empty() && remaining > targetFaces) {
        QEMEdge e = heap.pop();
        if (verts[e.a].removed || verts[e.b].removed) continue;
        int keep = e.a, rem = e.b;
        if (verts[rem].boundary) std::swap(keep, rem);
        if (verts[rem].boundary) continue;

        // still an edge?
        bool adjacent = false;
        for (int fi : vf[rem]) {
            const auto& f = faces[fi];
            if (!f.removed && (f.v[0] == keep || f.v[1] == keep || f.v[2] == keep)) { adjacent = true; break; }
        }
        if (!adjacent) continue;

        // flip test: every surviving face around rem / keep must keep its orientation
        double ox[2] = {verts[keep].x, verts[rem].x}, oy[2] = {verts[keep].y, verts[rem].y}, oz[2] = {verts[keep].z, verts[rem].z};
        bool flips = false;
        for (int pass = 0; pass < 2 && !flips; ++pass) {
            for (int fi : vf[pass == 0 ? rem : keep]) {
                const auto& f = faces[fi];
                if (f.removed) continue;
                bool hasK = f.v[0] == keep || f.v[1] == keep || f.v[2] == keep;
                bool hasR = f.v[0] == rem || f.v[1] == rem || f.v[2] == rem;
                if (hasK && hasR) continue;   // collapses away
                double n0x, n0y, n0z; FaceNormal(verts, f.v, n0x, n0y, n0z);
                verts[keep].x = verts[rem].x = e.px; verts[keep].y = verts[rem].y = e.py; verts[keep].z = verts[rem].z = e.pz;
                double n1x, n1y, n1z; FaceNormal(verts, f.v, n1x, n1y, n1z);
                verts[keep].x = ox[0]; verts[rem].x = ox[1]; verts[keep].y = oy[0]; verts[rem].y = oy[1]; verts[keep].z = oz[0]; verts[rem].z = oz[1];
                if (n0x * n1x + n0y * n1y + n0z * n1z <= 0.0) { flips = true; break; }
            }
        }
        if (flips) continue;

        auto dist = [&](int v) {
            double dx = verts[v].x - e.px, dy = verts[v].y - e.py, dz = verts[v].z - e.pz;
            return (float)std::sqrt(dx*dx + dy*dy + dz*dz);
        };
        maxErr = std::max(maxErr, std::max(dist(keep), dist(rem)));

        verts[keep].x = e.px; verts[keep].y = e.py; verts[keep].z = e.pz;
        verts[keep].q.add(verts[rem].q);
        verts[rem].removed = true;

        auto& kf = vf[keep];
        for (int fi : vf[rem]) {
            auto& f = faces[fi];
            if (f.removed) continue;
            for (int k = 0; k < 3; ++k) if (f.v[k] == rem) f.v[k] = keep;
            if (f.v[0] == f.v[1] || f.v[1] == f.v[2] || f.v[0] == f.v[2]) { f.removed = true; --remaining; }
            else kf.push_back(fi);
        }
        vf[rem].clear();

        for (int fi : kf) {
            const auto& f = faces[fi];
            if (f.removed) continue;
            for (int k = 0; k < 3; ++k) if (f.v[k] != keep) candidate(keep, f.v[k]);
        }
    }
    return maxErr;
}

// ============================================================================
// Vertex welding (input meshes arrive as triangle soup: 3 unique verts per triangle)
// ============================================================================

MeshInput WeldMeshInput(const MeshInput& in) {
    MeshInput out;
    if (in.faces.empty()) return out;
    V3 lo{1e30f, 1e30f, 1e30f}, hi{-1e30f, -1e30f, -1e30f};
    for (const auto& v : in.verts) { lo = vmin(lo, v.pos); hi = vmax(hi, v.pos); }
    // positions snap to 1/2^20 of the mesh size; normals and UVs must match closely too, so hard edges and
    // UV seams stay split (they become locked borders for the simplifier instead of smearing shading)
    V3 ext = hi - lo;
    float scale = std::max(ext.x, std::max(ext.y, ext.z));
    float inv = scale > 0 ? (float)(1 << 20) / scale : 1.0f;
    struct Key { int64_t p[3]; int64_t n[3]; int64_t t[2];   // all 8-byte: no padding bytes for memcmp/hash
        bool operator==(const Key& o) const { return !std::memcmp(this, &o, sizeof(Key)); } };
    struct KeyHash { size_t operator()(const Key& k) const {
        uint64_t h = 1469598103934665603ull;
        const unsigned char* b = reinterpret_cast<const unsigned char*>(&k);
        for (size_t i = 0; i < sizeof(Key); ++i) { h ^= b[i]; h *= 1099511628211ull; }
        return (size_t)h; } };
    std::unordered_map<Key, int, KeyHash> index;
    index.reserve(in.verts.size());
    std::vector<int> remap(in.verts.size());
    for (size_t i = 0; i < in.verts.size(); ++i) {
        const auto& v = in.verts[i];
        Key k; std::memset(&k, 0, sizeof k);
        k.p[0] = (int64_t)std::llround((v.pos.x - lo.x) * inv);
        k.p[1] = (int64_t)std::llround((v.pos.y - lo.y) * inv);
        k.p[2] = (int64_t)std::llround((v.pos.z - lo.z) * inv);
        k.n[0] = std::llround(v.nrm.x * 1000.0f); k.n[1] = std::llround(v.nrm.y * 1000.0f); k.n[2] = std::llround(v.nrm.z * 1000.0f);
        k.t[0] = std::llround(v.u * 4096.0f); k.t[1] = std::llround(v.v * 4096.0f);
        auto it = index.find(k);
        if (it == index.end()) { int id = (int)out.verts.size(); index.emplace(k, id); out.verts.push_back(v); remap[i] = id; }
        else remap[i] = it->second;
    }
    out.faces.reserve(in.faces.size());
    for (const auto& f : in.faces) {
        MeshInput::Face g = f;
        for (int k = 0; k < 3; ++k) g.v[k] = remap[f.v[k]];
        if (g.v[0] == g.v[1] || g.v[1] == g.v[2] || g.v[0] == g.v[2]) continue;   // degenerate after welding
        out.faces.push_back(g);
    }
    return out;
}

// ============================================================================
// Main builder
// ============================================================================
//
// DAG error rules (what the traversal's "lodError <= threshold < parentError" cut needs):
//  - a level-0 cluster has lodError 0;
//  - a cluster made by simplifying group G has lodError = err(G);
//  - every cluster in group G has parentError = err(G), where err(G) >= the lodError of all its clusters;
//  - clusters of the coarsest level have parentError = 1e30 (always acceptable).
// Each group's simplified faces are re-split into clusters on their own (face key = group), so all clusters
// made from G share exactly err(G) and the cut is consistent: no holes, no double surfaces.

ClusterMesh BuildClusterDAG(const MeshInput& input, int maxClusterTris, float kSimplify) {
    ClusterMesh out;
    if (input.faces.empty()) return out;

    MeshInput cur = input;
    std::vector<int> faceKey(cur.faces.size(), 0);   // partition may not cross keys
    std::vector<float> keyErr(1, 0.0f);              // lodError of clusters built from each key
    std::vector<int> prevLevelClusterIds;

    for (int level = 0; ; ++level) {
        const int nf = (int)cur.faces.size();
        if (nf == 0) break;

        // 1. this level's vertices
        const int vertBase = (int)out.verts.size();
        for (const auto& v : cur.verts) {
            ClusterVertex cv; cv.pos = v.pos; cv.nrm = v.nrm; cv.uv[0] = v.u; cv.uv[1] = v.v;
            out.verts.push_back(cv);
        }

        // 2. partition into clusters
        auto adj    = BuildAdjacency(cur);
        auto assign = PartitionClusters(cur, adj, maxClusterTris, &faceKey);
        const int numCl = *std::max_element(assign.begin(), assign.end()) + 1;
        std::vector<std::vector<int>> clFaces(numCl);
        for (int fi = 0; fi < nf; ++fi) clFaces[assign[fi]].push_back(fi);

        // 3. emit clusters
        std::vector<int> thisLevel;
        thisLevel.reserve(numCl);
        for (int ci = 0; ci < numCl; ++ci) {
            Cluster cl;
            cl.level = level;
            cl.triBegin = (int)out.tris.size();
            cl.triCount = (int)clFaces[ci].size();
            cl.lodError = keyErr[faceKey[clFaces[ci][0]]];
            cl.parentError = 1e30f;
            cl.groupId = -1;
            for (int fi : clFaces[ci]) {
                const auto& f = cur.faces[fi];
                ClusterTri ct; ct.mat = f.mat; ct.origTri = f.origIdx;
                for (int k = 0; k < 3; ++k) { ct.v[k] = vertBase + f.v[k]; cl.bounds.expand(cur.verts[f.v[k]].pos); }
                out.tris.push_back(ct);
            }
            cl.bsRadius = cl.bounds.radius();
            thisLevel.push_back((int)out.clusters.size());
            out.clusters.push_back(cl);
        }

        auto finish = [&]() {   // this level is the coarsest: its clusters are always acceptable
            for (int id : thisLevel) out.clusters[id].parentError = 1e30f;
            out.root = thisLevel[0];
            if (!prevLevelClusterIds.empty()) out.clusters[out.root].childClusters = prevLevelClusterIds;
        };
        if (numCl == 1 || level >= 24) { finish(); break; }

        // 4. group clusters, then simplify every group in one shared QEM state
        auto groups = GroupClusters(cur, assign, numCl, 4);
        std::vector<int> clusterGroup(numCl, 0);
        for (int gi = 0; gi < (int)groups.size(); ++gi) for (int ci : groups[gi].clusters) clusterGroup[ci] = gi;
        std::vector<int> faceGroup(nf);
        for (int fi = 0; fi < nf; ++fi) faceGroup[fi] = clusterGroup[assign[fi]];

        std::vector<QEMVertex> qv(cur.verts.size());
        for (size_t i = 0; i < cur.verts.size(); ++i) { qv[i].x = cur.verts[i].pos.x; qv[i].y = cur.verts[i].pos.y; qv[i].z = cur.verts[i].pos.z; }
        std::vector<QEMFace> qf(nf);
        for (int fi = 0; fi < nf; ++fi) {
            const auto& f = cur.faces[fi];
            for (int k = 0; k < 3; ++k) qf[fi].v[k] = f.v[k];
            qf[fi].mat = f.mat; qf[fi].origTri = f.origIdx; qf[fi].groupFace = true;
        }
        ComputeQuadrics(qv, qf);
        MarkGroupBoundaries(qv, qf, faceGroup);

        std::vector<std::vector<int>> groupFaces(groups.size());
        for (int fi = 0; fi < nf; ++fi) groupFaces[faceGroup[fi]].push_back(fi);

        std::vector<float> groupErr(groups.size(), 0.0f);
        const int groupBase = (int)out.groups.size();
        for (int gi = 0; gi < (int)groups.size(); ++gi) {
            int target = std::max(1, (int)(groupFaces[gi].size() * kSimplify));
            float err = CollapseGroup(qv, qf, groupFaces[gi], target);
            float childMax = 0;
            for (int ci : groups[gi].clusters) childMax = std::max(childMax, out.clusters[thisLevel[ci]].lodError);
            groupErr[gi] = std::max(err, childMax);
            ClusterGroup og;
            for (int ci : groups[gi].clusters) {
                Cluster& c = out.clusters[thisLevel[ci]];
                c.parentError = groupErr[gi];
                c.groupId = groupBase + gi;
                og.clusters.push_back(thisLevel[ci]);
            }
            out.groups.push_back(og);
        }

        // 5. next level: surviving faces, compacted vertices, face key = the group it came from
        MeshInput next;
        std::vector<int> nextKey;
        std::vector<int> remap(qv.size(), -1);
        for (int fi = 0; fi < nf; ++fi) {
            if (qf[fi].removed) continue;
            MeshInput::Face g; g.mat = qf[fi].mat; g.origIdx = -1;
            for (int k = 0; k < 3; ++k) {
                int v = qf[fi].v[k];
                if (remap[v] < 0) {
                    remap[v] = (int)next.verts.size();
                    MeshInput::Vertex nv = cur.verts[v];
                    nv.pos = v3((float)qv[v].x, (float)qv[v].y, (float)qv[v].z);
                    next.verts.push_back(nv);
                }
                g.v[k] = remap[v];
            }
            next.faces.push_back(g);
            nextKey.push_back(faceGroup[fi]);
        }

        // Less than 5% fewer faces: simplification is stuck (flat-shaded islands, all-border groups).
        // Keep this level as the coarsest and drop the near-copy.
        if (next.faces.empty() || next.faces.size() * 20 > (size_t)nf * 19) {
            out.groups.resize(groupBase);
            for (int id : thisLevel) out.clusters[id].groupId = -1;
            finish();
            break;
        }

        prevLevelClusterIds = thisLevel;
        cur = std::move(next);
        faceKey = std::move(nextKey);
        keyErr = std::move(groupErr);
    }
    return out;
}

// ============================================================================
// Cache — binary serialisation
// ============================================================================

static void wF(std::ostream& f, float v) { f.write(reinterpret_cast<const char*>(&v), 4); }
static void wI(std::ostream& f, int v)   { f.write(reinterpret_cast<const char*>(&v), 4); }
static void wV(std::ostream& f, V3 v)    { wF(f,v.x); wF(f,v.y); wF(f,v.z); }

static float rF(std::istream& f) { float v; f.read(reinterpret_cast<char*>(&v),4); return v; }
static int   rI(std::istream& f) { int v;   f.read(reinterpret_cast<char*>(&v),4); return v; }
static V3    rV(std::istream& f) { float x=rF(f),y=rF(f),z=rF(f); return {x,y,z}; }

bool SaveClusterMesh(const ClusterMesh& cm, const std::string& path) {
    std::ofstream f(path, std::ios::binary);
    if (!f) return false;
    f.write("VCL3", 4);   // VCL3: welded input + group-consistent DAG errors (VCL1 files are stale)
    wI(f,(int)cm.verts.size());
    for (const auto& v:cm.verts){wV(f,v.pos);wV(f,v.nrm);wF(f,v.uv[0]);wF(f,v.uv[1]);}
    wI(f,(int)cm.tris.size());
    for (const auto& t:cm.tris){wI(f,t.v[0]);wI(f,t.v[1]);wI(f,t.v[2]);wI(f,t.mat);wI(f,t.origTri);}
    wI(f,(int)cm.clusters.size());
    for (const auto& c:cm.clusters){
        wI(f,c.triBegin);wI(f,c.triCount);
        wV(f,c.bounds.lo);wV(f,c.bounds.hi);
        wF(f,c.bsRadius);wF(f,c.lodError);wF(f,c.parentError);
        wI(f,c.groupId);wI(f,c.level);
        wI(f,(int)c.childClusters.size());
        for (int ch:c.childClusters) wI(f,ch);
    }
    wI(f,(int)cm.groups.size());
    for (const auto& g:cm.groups){
        wI(f,(int)g.clusters.size());
        for (int ci:g.clusters) wI(f,ci);
        wI(f,g.simplifiedCluster);
    }
    wI(f,cm.root);
    return f.good();
}

bool LoadClusterMesh(ClusterMesh& cm, const std::string& path) {
    std::ifstream f(path, std::ios::binary);
    if (!f) return false;
    char magic[4]; f.read(magic,4);
    if (!f || std::memcmp(magic,"VCL3",4)!=0) return false;
    auto sane = [&](int n) { return f.good() && n >= 0 && n < (1 << 28); };
    int nv=rI(f); if (!sane(nv)) return false; cm.verts.resize(nv);
    for (auto& v:cm.verts){v.pos=rV(f);v.nrm=rV(f);v.uv[0]=rF(f);v.uv[1]=rF(f);}
    int nt=rI(f); if (!sane(nt)) return false; cm.tris.resize(nt);
    for (auto& t:cm.tris){t.v[0]=rI(f);t.v[1]=rI(f);t.v[2]=rI(f);t.mat=rI(f);t.origTri=rI(f);}
    int nc=rI(f); if (!sane(nc)) return false; cm.clusters.resize(nc);
    for (auto& c:cm.clusters){
        c.triBegin=rI(f);c.triCount=rI(f);
        c.bounds.lo=rV(f);c.bounds.hi=rV(f);
        c.bsRadius=rF(f);c.lodError=rF(f);c.parentError=rF(f);
        c.groupId=rI(f);c.level=rI(f);
        int nch=rI(f); if (!sane(nch)) return false; c.childClusters.resize(nch);
        for (int& ch:c.childClusters) ch=rI(f);
    }
    int ng=rI(f); if (!sane(ng)) return false; cm.groups.resize(ng);
    for (auto& g:cm.groups){
        int n=rI(f); if (!sane(n)) return false; g.clusters.resize(n);
        for (int& ci:g.clusters) ci=rI(f);
        g.simplifiedCluster=rI(f);
    }
    cm.root=rI(f);
    return f.good();
}

// ============================================================================
// Validation (debug only)
// ============================================================================

#ifndef NDEBUG
bool ValidateClusterMesh(const ClusterMesh& cm) {
    bool ok = true;
    auto err = [&](const char* msg){ std::fprintf(stderr,"[Volcane validate] %s\n",msg); ok=false; };

    if (cm.clusters.empty()) { err("No clusters"); return false; }

    // 1. Monotonic errors: parentError >= lodError.
    for (int ci=0;ci<(int)cm.clusters.size();++ci) {
        const auto& c=cm.clusters[ci];
        if (c.parentError < c.lodError - 1e-6f) {
            char buf[128];
            std::snprintf(buf,sizeof(buf),"Cluster %d: parentError(%g) < lodError(%g)",ci,c.parentError,c.lodError);
            err(buf);
        }
    }

    // 2. Triangle counts halve per level.
    {
        std::unordered_map<int,int> triPerLevel;
        for (const auto& c:cm.clusters) triPerLevel[c.level]+=c.triCount;
        int maxLevel=0;
        for (auto& kv:triPerLevel) maxLevel=std::max(maxLevel,kv.first);
        for (int l=0;l<maxLevel;++l) {
            int cur=triPerLevel.count(l)?triPerLevel[l]:0;
            int nxt=triPerLevel.count(l+1)?triPerLevel[l+1]:0;
            if (nxt>0&&cur>0) {
                float ratio=(float)nxt/cur;
                if (ratio>0.9f) {
                    char buf[128];
                    std::snprintf(buf,sizeof(buf),"Level %d->%d: tri ratio %.2f (expected ~0.5)",l,l+1,ratio);
                    err(buf);
                }
            }
        }
    }

    // 3. Level-0 clusters must have lodError == 0 (no simplification at finest level).
    for (const auto& c:cm.clusters) {
        if (c.level==0&&c.lodError>1e-6f) {
            char buf[128];
            std::snprintf(buf,sizeof(buf),"Level-0 cluster lodError=%g (should be 0)",c.lodError);
            err(buf);
        }
    }

    // 4. Tri range validity.
    for (int ci=0;ci<(int)cm.clusters.size();++ci) {
        const auto& c=cm.clusters[ci];
        if (c.triBegin<0||c.triBegin+c.triCount>(int)cm.tris.size()) err("Cluster tri range out of bounds");
    }

    // 5. Root exists.
    if (cm.root<0||cm.root>=(int)cm.clusters.size()) err("Invalid root cluster index");

    std::fprintf(stderr,"[Volcane validate] %s  (%d clusters, %d tris, %d verts)\n",
        ok?"PASS":"FAIL",(int)cm.clusters.size(),(int)cm.tris.size(),(int)cm.verts.size());
    return ok;
}
#endif

// ============================================================================
// Phase 4 — Compression & Compact BVH
// ============================================================================

static int CollapseBinaryTo4Wide(const ClusterMesh& src, int binNode, std::vector<CompactBVHNode4>& bvh4) {
    if (binNode < 0 || binNode >= (int)src.clusterBVH.size()) return -1;
    const auto& rootNd = src.clusterBVH[binNode];
    if (rootNd.left == -1) {
        int idx = (int)bvh4.size();
        bvh4.push_back({});
        CompactBVHNode4& n4 = bvh4.back();
        n4.bmin = rootNd.bmin; n4.bmax = rootNd.bmax;
        n4.minErr = rootNd.minErr; n4.maxErr = rootNd.maxErr;
        n4.childCount = 1; n4.leafMask = 1;
        n4.child[0] = rootNd.clusterIdx;
        n4.qlo_x[0] = n4.qlo_y[0] = n4.qlo_z[0] = 0;
        n4.qhi_x[0] = n4.qhi_y[0] = n4.qhi_z[0] = 255;
        return idx;
    }

    // Collect up to 4 children by expanding binary nodes
    std::vector<int> candidates = { rootNd.left, rootNd.left + 1 };
    while (candidates.size() < 4) {
        int bestIdx = -1;
        float bestArea = -1.0f;
        for (int i = 0; i < (int)candidates.size(); ++i) {
            int ci = candidates[i];
            if (ci >= 0 && ci < (int)src.clusterBVH.size() && src.clusterBVH[ci].left != -1) {
                V3 d = src.clusterBVH[ci].bmax - src.clusterBVH[ci].bmin;
                float a = d.x * (d.y + d.z) + d.y * d.z;
                if (a > bestArea) { bestArea = a; bestIdx = i; }
            }
        }
        if (bestIdx == -1) break;
        int expandNode = candidates[bestIdx];
        candidates[bestIdx] = src.clusterBVH[expandNode].left;
        candidates.push_back(src.clusterBVH[expandNode].left + 1);
    }

    int myIdx = (int)bvh4.size();
    bvh4.push_back({});
    CompactBVHNode4& n4 = bvh4[myIdx];
    n4.bmin = rootNd.bmin; n4.bmax = rootNd.bmax;
    n4.minErr = rootNd.minErr; n4.maxErr = rootNd.maxErr;
    n4.childCount = (uint8_t)candidates.size();

    V3 range = n4.bmax - n4.bmin;
    float kx = range.x > 1e-9f ? 255.0f / range.x : 0.0f;
    float ky = range.y > 1e-9f ? 255.0f / range.y : 0.0f;
    float kz = range.z > 1e-9f ? 255.0f / range.z : 0.0f;

    struct ChildJob { int slot; int binIdx; };
    std::vector<ChildJob> jobs;

    for (int i = 0; i < (int)candidates.size(); ++i) {
        int ci = candidates[i];
        if (ci < 0 || ci >= (int)src.clusterBVH.size()) continue;
        const auto& cnd = src.clusterBVH[ci];
        n4.qlo_x[i] = (uint8_t)std::clamp((int)std::floor((cnd.bmin.x - n4.bmin.x) * kx), 0, 255);
        n4.qlo_y[i] = (uint8_t)std::clamp((int)std::floor((cnd.bmin.y - n4.bmin.y) * ky), 0, 255);
        n4.qlo_z[i] = (uint8_t)std::clamp((int)std::floor((cnd.bmin.z - n4.bmin.z) * kz), 0, 255);
        n4.qhi_x[i] = (uint8_t)std::clamp((int)std::ceil((cnd.bmax.x - n4.bmin.x) * kx), 0, 255);
        n4.qhi_y[i] = (uint8_t)std::clamp((int)std::ceil((cnd.bmax.y - n4.bmin.y) * ky), 0, 255);
        n4.qhi_z[i] = (uint8_t)std::clamp((int)std::ceil((cnd.bmax.z - n4.bmin.z) * kz), 0, 255);

        if (cnd.left == -1) {
            n4.leafMask |= (uint8_t)(1 << i);
            n4.child[i] = cnd.clusterIdx;
        } else {
            jobs.push_back({ i, ci });
        }
    }

    for (const auto& job : jobs) {
        int childNodeIdx = CollapseBinaryTo4Wide(src, job.binIdx, bvh4);
        bvh4[myIdx].child[job.slot] = childNodeIdx;
    }

    return myIdx;
}

void BuildCompactClusterBVH4(const ClusterMesh& src, CompressedClusterMesh& dst) {
    dst.bvh4.clear();
    dst.rootNode = -1;
    if (src.clusterBVH.empty()) return;
    dst.rootNode = CollapseBinaryTo4Wide(src, 0, dst.bvh4);
}

void CompressClusterMesh(const ClusterMesh& src, CompressedClusterMesh& dst) {
    dst.verts.clear();
    dst.tris.clear();
    dst.clusters.clear();
    dst.bvh4.clear();
    dst.rootNode = -1;

    if (src.clusters.empty()) return;

    dst.clusters.reserve(src.clusters.size());

    for (int ci = 0; ci < (int)src.clusters.size(); ++ci) {
        const Cluster& sc = src.clusters[ci];
        CompressedCluster cc;
        cc.bmin = sc.bounds.lo;
        cc.bmax = sc.bounds.hi;
        cc.lodError = sc.lodError;
        cc.parentError = sc.parentError;
        cc.level = (uint8_t)sc.level;
        cc.vertOffset = (uint32_t)dst.verts.size();
        cc.triOffset  = (uint32_t)dst.tris.size();
        cc.triCount   = (uint16_t)sc.triCount;

        std::unordered_map<int, uint8_t> globalToLocal;
        globalToLocal.reserve(sc.triCount * 3);

        for (int ti = sc.triBegin; ti < sc.triBegin + sc.triCount; ++ti) {
            const ClusterTri& st = src.tris[ti];
            CompressedTri ct;
            ct.mat = (uint8_t)std::min(st.mat, 255);

            for (int k = 0; k < 3; ++k) {
                int gv = st.v[k];
                auto it = globalToLocal.find(gv);
                if (it == globalToLocal.end()) {
                    uint8_t localIdx = (uint8_t)globalToLocal.size();
                    globalToLocal[gv] = localIdx;

                    const ClusterVertex& sv = src.verts[gv];
                    CompressedVertex cv;
                    QuantizePosition(sv.pos, sc.bounds, cv.qpos);
                    EncodeOctahedralNormal(sv.nrm, cv.octNormal[0], cv.octNormal[1]);
                    cv.uv[0] = FloatToHalf(sv.uv[0]);
                    cv.uv[1] = FloatToHalf(sv.uv[1]);
                    cv.pad = 0;

                    dst.verts.push_back(cv);
                    ct.v[k] = localIdx;
                } else {
                    ct.v[k] = it->second;
                }
            }
            dst.tris.push_back(ct);
        }

        cc.vertCount = (uint16_t)globalToLocal.size();
        dst.clusters.push_back(cc);
    }

    BuildCompactClusterBVH4(src, dst);

    dst.uncompressedBytes = src.verts.size() * sizeof(ClusterVertex)
                          + src.tris.size() * sizeof(ClusterTri)
                          + src.clusters.size() * sizeof(Cluster)
                          + src.clusterBVH.size() * sizeof(ClusterBVHNode);
    dst.compressedBytes   = dst.verts.size() * sizeof(CompressedVertex)
                          + dst.tris.size() * sizeof(CompressedTri)
                          + dst.clusters.size() * sizeof(CompressedCluster)
                          + dst.bvh4.size() * sizeof(CompactBVHNode4);
    dst.bytesPerTri       = MeasureBytesPerTri(dst);
    dst.compressionRatio  = dst.compressedBytes > 0 ? (float)dst.uncompressedBytes / (float)dst.compressedBytes : 1.0f;
}

float MeasureBytesPerTri(const CompressedClusterMesh& cm) {
    size_t totalTris = cm.tris.size();
    if (totalTris == 0) return 0.0f;
    size_t totalBytes = cm.verts.size() * sizeof(CompressedVertex)
                      + cm.tris.size() * sizeof(CompressedTri)
                      + cm.clusters.size() * sizeof(CompressedCluster)
                      + cm.bvh4.size() * sizeof(CompactBVHNode4);
    return (float)totalBytes / (float)totalTris;
}

bool SaveCompressedClusterMesh(const CompressedClusterMesh& cm, const std::string& path) {
    std::ofstream f(path, std::ios::binary);
    if (!f) return false;
    f.write("VCL2", 4);
    uint64_t ub = (uint64_t)cm.uncompressedBytes, cb = (uint64_t)cm.compressedBytes;
    float bpt = cm.bytesPerTri, cr = cm.compressionRatio;
    f.write(reinterpret_cast<const char*>(&ub), 8);
    f.write(reinterpret_cast<const char*>(&cb), 8);
    f.write(reinterpret_cast<const char*>(&bpt), 4);
    f.write(reinterpret_cast<const char*>(&cr), 4);

    int nv = (int)cm.verts.size();
    f.write(reinterpret_cast<const char*>(&nv), 4);
    if (nv > 0) f.write(reinterpret_cast<const char*>(cm.verts.data()), nv * sizeof(CompressedVertex));

    int nt = (int)cm.tris.size();
    f.write(reinterpret_cast<const char*>(&nt), 4);
    if (nt > 0) f.write(reinterpret_cast<const char*>(cm.tris.data()), nt * sizeof(CompressedTri));

    int nc = (int)cm.clusters.size();
    f.write(reinterpret_cast<const char*>(&nc), 4);
    if (nc > 0) f.write(reinterpret_cast<const char*>(cm.clusters.data()), nc * sizeof(CompressedCluster));

    int nb = (int)cm.bvh4.size();
    f.write(reinterpret_cast<const char*>(&nb), 4);
    if (nb > 0) f.write(reinterpret_cast<const char*>(cm.bvh4.data()), nb * sizeof(CompactBVHNode4));

    int root = cm.rootNode;
    f.write(reinterpret_cast<const char*>(&root), 4);
    return f.good();
}

bool LoadCompressedClusterMesh(CompressedClusterMesh& cm, const std::string& path) {
    std::ifstream f(path, std::ios::binary);
    if (!f) return false;
    char magic[4]; f.read(magic, 4);
    if (std::memcmp(magic, "VCL2", 4) != 0) return false;
    uint64_t ub = 0, cb = 0; float bpt = 0, cr = 0;
    f.read(reinterpret_cast<char*>(&ub), 8);
    f.read(reinterpret_cast<char*>(&cb), 8);
    f.read(reinterpret_cast<char*>(&bpt), 4);
    f.read(reinterpret_cast<char*>(&cr), 4);
    cm.uncompressedBytes = (size_t)ub;
    cm.compressedBytes = (size_t)cb;
    cm.bytesPerTri = bpt;
    cm.compressionRatio = cr;

    int nv = 0; f.read(reinterpret_cast<char*>(&nv), 4);
    cm.verts.resize(nv);
    if (nv > 0) f.read(reinterpret_cast<char*>(cm.verts.data()), nv * sizeof(CompressedVertex));

    int nt = 0; f.read(reinterpret_cast<char*>(&nt), 4);
    cm.tris.resize(nt);
    if (nt > 0) f.read(reinterpret_cast<char*>(cm.tris.data()), nt * sizeof(CompressedTri));

    int nc = 0; f.read(reinterpret_cast<char*>(&nc), 4);
    cm.clusters.resize(nc);
    if (nc > 0) f.read(reinterpret_cast<char*>(cm.clusters.data()), nc * sizeof(CompressedCluster));

    int nb = 0; f.read(reinterpret_cast<char*>(&nb), 4);
    cm.bvh4.resize(nb);
    if (nb > 0) f.read(reinterpret_cast<char*>(cm.bvh4.data()), nb * sizeof(CompactBVHNode4));

    int root = -1; f.read(reinterpret_cast<char*>(&root), 4);
    cm.rootNode = root;
    return f.good();
}

}  // namespace volcane
