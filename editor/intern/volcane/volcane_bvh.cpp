// Volcane - binned-SAH BVH build and traversal.
//
// Phase 0: triangle BVH (Moller-Trumbore, infinite ground plane) — unchanged.
// Phase 2: cluster BVH (spatial BVH over all cluster DAG nodes), IntersectLOD with
//          DAG-cut rule, two-level BVH (TLAS over instances + per-mesh cluster BLAS).
#include "volcane_bvh.h"

#include <algorithm>
#include <cassert>
#include <cmath>

namespace volcane {

// ============================================================================
// Phase 0 — triangle BVH (unchanged; Aetheris parity)
// ============================================================================

static void Bounds(const Tri& t, V3& lo, V3& hi) {
    V3 a = t.p0, b = t.p0 + t.e1, c = t.p0 + t.e2;
    lo = vmin(a, vmin(b, c)); hi = vmax(a, vmax(b, c));
}

static float Area(V3 lo, V3 hi) { V3 d = hi - lo; return 2 * (d.x * d.y + d.y * d.z + d.z * d.x); }

void BuildBVH(Scene& S) {
    size_t n = S.tris.size();
    S.order.resize(n);
    for (size_t i = 0; i < n; ++i) S.order[i] = (int)i;
    std::vector<V3> lo(n), hi(n), ce(n);
    for (size_t i = 0; i < n; ++i) { Bounds(S.tris[i], lo[i], hi[i]); ce[i] = (lo[i] + hi[i]) * 0.5f; }
    S.nodes.clear();
    S.nodes.reserve(n * 2 + 1);
    S.nodes.push_back({});
    struct Task { int node, first, count; };
    std::vector<Task> stack{{0, 0, (int)n}};
    while (!stack.empty()) {
        Task j = stack.back(); stack.pop_back();
        BVHNode& nd = S.nodes[j.node];
        V3 bl{1e30f, 1e30f, 1e30f}, bh{-1e30f, -1e30f, -1e30f}, cl = bl, ch = bh;
        for (int i = j.first; i < j.first + j.count; ++i) {
            int t = S.order[i];
            bl = vmin(bl, lo[t]); bh = vmax(bh, hi[t]);
            cl = vmin(cl, ce[t]); ch = vmax(ch, ce[t]);
        }
        nd.bmin = bl; nd.bmax = bh;
        if (j.count <= 4) { nd.first = j.first; nd.count = j.count; continue; }
        const int B = 12;
        float bestCost = 1e30f; int bestAxis = -1, bestBin = 0;
        for (int ax = 0; ax < 3; ++ax) {
            float cmin = (&cl.x)[ax], cmax = (&ch.x)[ax];
            if (cmax - cmin < 1e-9f) continue;
            V3 blo[B], bhi[B]; int bc[B] = {};
            for (int b = 0; b < B; ++b) { blo[b] = v3(1e30f, 1e30f, 1e30f); bhi[b] = v3(-1e30f, -1e30f, -1e30f); }
            float k = B / (cmax - cmin);
            for (int i = j.first; i < j.first + j.count; ++i) {
                int t = S.order[i];
                int b = std::min(B - 1, (int)(((&ce[t].x)[ax] - cmin) * k));
                bc[b]++; blo[b] = vmin(blo[b], lo[t]); bhi[b] = vmax(bhi[b], hi[t]);
            }
            float leftA[B], rightA[B]; int leftC[B], rightC[B];
            V3 l1{1e30f, 1e30f, 1e30f}, h1{-1e30f, -1e30f, -1e30f}; int c1 = 0;
            for (int b = 0; b < B - 1; ++b) { l1 = vmin(l1, blo[b]); h1 = vmax(h1, bhi[b]); c1 += bc[b]; leftA[b] = c1 ? Area(l1, h1) : 0; leftC[b] = c1; }
            V3 l2{1e30f, 1e30f, 1e30f}, h2{-1e30f, -1e30f, -1e30f}; int c2 = 0;
            for (int b = B - 1; b > 0; --b) { l2 = vmin(l2, blo[b]); h2 = vmax(h2, bhi[b]); c2 += bc[b]; rightA[b - 1] = c2 ? Area(l2, h2) : 0; rightC[b - 1] = c2; }
            for (int b = 0; b < B - 1; ++b) {
                if (!leftC[b] || !rightC[b]) continue;
                float cost = leftA[b] * leftC[b] + rightA[b] * rightC[b];
                if (cost < bestCost) { bestCost = cost; bestAxis = ax; bestBin = b; }
            }
        }
        if (bestAxis < 0 || bestCost >= Area(bl, bh) * j.count) { nd.first = j.first; nd.count = j.count; continue; }
        float cmin = (&cl.x)[bestAxis], k = B / ((&ch.x)[bestAxis] - cmin);
        auto mid = std::partition(S.order.begin() + j.first, S.order.begin() + j.first + j.count, [&](int t) {
            return std::min(B - 1, (int)(((&ce[t].x)[bestAxis] - cmin) * k)) <= bestBin;
        });
        int leftCount = (int)(mid - (S.order.begin() + j.first));
        if (leftCount == 0 || leftCount == j.count) { nd.first = j.first; nd.count = j.count; continue; }
        int l = (int)S.nodes.size();
        S.nodes.push_back({}); S.nodes.push_back({});
        S.nodes[j.node].left = l;
        stack.push_back({l, j.first, leftCount});
        stack.push_back({l + 1, j.first + leftCount, j.count - leftCount});
    }
}

static bool BoxHit(const BVHNode& n, V3 o, V3 inv, float tmax) {
    float tx1 = (n.bmin.x - o.x) * inv.x, tx2 = (n.bmax.x - o.x) * inv.x;
    float tmin = std::min(tx1, tx2), tmx = std::max(tx1, tx2);
    float ty1 = (n.bmin.y - o.y) * inv.y, ty2 = (n.bmax.y - o.y) * inv.y;
    tmin = std::max(tmin, std::min(ty1, ty2)); tmx = std::min(tmx, std::max(ty1, ty2));
    float tz1 = (n.bmin.z - o.z) * inv.z, tz2 = (n.bmax.z - o.z) * inv.z;
    tmin = std::max(tmin, std::min(tz1, tz2)); tmx = std::min(tmx, std::max(tz1, tz2));
    return tmx >= std::max(tmin, 0.0f) && tmin < tmax;
}

bool Intersect(const Scene& S, V3 o, V3 d, Hit& h, bool any, float tmax, const RayCone& cone) {
    h.t = tmax;
    h.tri = -1;
    h.instance = -1;
    h.cluster = -1;
    h.lodLevel = 0;
    h.lodError = 0;
    h.ground = false;
    bool found = false;

    // 1. Nanite-style Cluster TLAS (Phase 2 & 3)
    if (!S.tlas.instances.empty()) {
        int hitInst = -1;
        if (IntersectTLAS(S.tlas, o, d, cone, h, hitInst, any, h.t, S.lodBias)) {
            found = true;
            if (any) return true;
        }
    }

    // 2. Triangle BVH (small mesh fallback / legacy)
    if (!S.nodes.empty()) {
        V3 inv = v3(1 / (std::fabs(d.x) > 1e-12f ? d.x : 1e-12f),
                    1 / (std::fabs(d.y) > 1e-12f ? d.y : 1e-12f),
                    1 / (std::fabs(d.z) > 1e-12f ? d.z : 1e-12f));
        int stack[64], sp = 0;
        stack[sp++] = 0;
        while (sp) {
            const BVHNode& n = S.nodes[stack[--sp]];
            if (!BoxHit(n, o, inv, h.t)) continue;
            if (n.count) {
                for (int i = n.first; i < n.first + n.count; ++i) {
                    const Tri& t = S.tris[S.order[i]];
                    V3 pv = cross(d, t.e2);
                    float det = dot(t.e1, pv);
                    if (std::fabs(det) < 1e-12f) continue;
                    float id = 1 / det;
                    V3 tv = o - t.p0;
                    float u = dot(tv, pv) * id;
                    if (u < 0 || u > 1) continue;
                    V3 qv = cross(tv, t.e1);
                    float v = dot(d, qv) * id;
                    if (v < 0 || u + v > 1) continue;
                    float tt = dot(t.e2, qv) * id;
                    if (tt > 1e-4f && tt < h.t) {
                        h.t = tt; h.tri = S.order[i]; h.b1 = u; h.b2 = v;
                        h.ground = false; h.instance = -1; h.cluster = -1;
                        h.lodLevel = 0; h.lodError = 0;
                        found = true;
                        if (any) return true;
                    }
                }
            } else if (sp < 62) {
                stack[sp++] = n.left; stack[sp++] = n.left + 1;
            }
        }
    } else if (S.tlas.instances.empty()) {
        // Infinite ground plane fallback if no TLAS handled it
        if (S.ground && d.y < -1e-6f && o.y > 0) {
            float t = -o.y / d.y;
            if (t < h.t) { h.t = t; h.ground = true; h.tri = -1; found = true; }
        }
    }
    return found;
}

bool Intersect(const Scene& S, V3 o, V3 d, const RayCone& cone, Hit& h, bool any, float tmax) {
    return Intersect(S, o, d, h, any, tmax, cone);
}

// ============================================================================
// Phase 2 — cluster BVH helpers
// ============================================================================

// Slabs test against a ClusterBVHNode's AABB.  Returns the entry t (>= 0) or 1e30f on miss.
static float ClusterBoxHit(const ClusterBVHNode& n, V3 o, V3 inv, float tmax) {
    float tx1 = (n.bmin.x - o.x) * inv.x, tx2 = (n.bmax.x - o.x) * inv.x;
    float tmin = std::min(tx1, tx2), tmx = std::max(tx1, tx2);
    float ty1 = (n.bmin.y - o.y) * inv.y, ty2 = (n.bmax.y - o.y) * inv.y;
    tmin = std::max(tmin, std::min(ty1, ty2)); tmx = std::min(tmx, std::max(ty1, ty2));
    float tz1 = (n.bmin.z - o.z) * inv.z, tz2 = (n.bmax.z - o.z) * inv.z;
    tmin = std::max(tmin, std::min(tz1, tz2)); tmx = std::min(tmx, std::max(tz1, tz2));
    tmin = std::max(tmin, 0.0f);
    return (tmx >= tmin && tmin < tmax) ? tmin : 1e30f;
}

// Brute-force Moller-Trumbore intersection over the <= 128 triangles in a cluster.
// Vertices come from cm.verts; triangle indices come from cm.tris[triBegin..triEnd).
// hit.tri is set to the cm.tris index (not Scene::tris index).
static bool IntersectCluster(const ClusterMesh& cm, int triBegin, int triCount,
                              V3 o, V3 d, Hit& h, bool any) {
    bool found = false;
    for (int i = triBegin; i < triBegin + triCount; ++i) {
        const ClusterTri& ct = cm.tris[i];
        // Reconstruct Moller-Trumbore form from welded vertices.
        V3 p0 = cm.verts[ct.v[0]].pos;
        V3 e1 = cm.verts[ct.v[1]].pos - p0;
        V3 e2 = cm.verts[ct.v[2]].pos - p0;
        V3 pv = cross(d, e2);
        float det = dot(e1, pv);
        if (std::fabs(det) < 1e-12f) continue;
        float id = 1.0f / det;
        V3 tv = o - p0;
        float u = dot(tv, pv) * id;
        if (u < 0 || u > 1) continue;
        V3 qv = cross(tv, e1);
        float v = dot(d, qv) * id;
        if (v < 0 || u + v > 1) continue;
        float tt = dot(e2, qv) * id;
        if (tt > 1e-4f && tt < h.t) {
            h.t = tt; h.tri = i; h.b1 = u; h.b2 = v; h.ground = false;
            found = true;
            if (any) return true;
        }
    }
    return found;
}

// ============================================================================
// Phase 2 — BuildClusterBVH
// ============================================================================

// Binned-SAH BVH over all clusters (all levels) in a ClusterMesh.
// Stored in cm.clusterBVH; leaves carry one cluster each.
void BuildClusterBVH(ClusterMesh& cm) {
    int n = (int)cm.clusters.size();
    cm.clusterBVH.clear();
    if (n == 0) return;

    // Working arrays: cluster centroids and bounds.
    std::vector<V3>  clo(n), chi(n), cce(n);
    for (int i = 0; i < n; ++i) {
        clo[i] = cm.clusters[i].bounds.lo;
        chi[i] = cm.clusters[i].bounds.hi;
        cce[i] = cm.clusters[i].bounds.center();
    }

    // Sorted order array (like Scene::order but for clusters).
    std::vector<int> order(n);
    for (int i = 0; i < n; ++i) order[i] = i;

    cm.clusterBVH.reserve(n * 2 + 1);
    cm.clusterBVH.push_back({});  // root

    struct Task { int node, first, count; };
    std::vector<Task> stack{{0, 0, n}};

    while (!stack.empty()) {
        Task j = stack.back(); stack.pop_back();
        ClusterBVHNode& nd = cm.clusterBVH[j.node];

        // Compute node AABB, centroid range, and error range.
        V3 bl{1e30f,1e30f,1e30f}, bh{-1e30f,-1e30f,-1e30f};
        V3 cl{1e30f,1e30f,1e30f}, ch{-1e30f,-1e30f,-1e30f};
        float minE = 1e30f, maxE = 0;
        for (int i = j.first; i < j.first + j.count; ++i) {
            int ci = order[i];
            bl = vmin(bl, clo[ci]); bh = vmax(bh, chi[ci]);
            cl = vmin(cl, cce[ci]); ch = vmax(ch, cce[ci]);
            minE = std::min(minE, cm.clusters[ci].lodError);
            maxE = std::max(maxE, cm.clusters[ci].lodError);
        }
        nd.bmin = bl; nd.bmax = bh;
        nd.minErr = minE; nd.maxErr = maxE;

        // Leaf: single cluster.
        if (j.count == 1) {
            nd.left = -1; nd.clusterIdx = order[j.first];
            continue;
        }
        // Small leaf: up to 2 clusters per leaf for performance.
        // For correctness we use 1 to get exact LOD selection, but this is a tunable knob.
        if (j.count <= 1) { nd.left = -1; nd.clusterIdx = order[j.first]; continue; }

        // Binned SAH split.
        const int B = 12;
        float bestCost = 1e30f; int bestAxis = -1, bestBin = 0;
        for (int ax = 0; ax < 3; ++ax) {
            float cmin = (&cl.x)[ax], cmax = (&ch.x)[ax];
            if (cmax - cmin < 1e-9f) continue;
            V3 blo_b[B], bhi_b[B]; int bc[B] = {};
            for (int b = 0; b < B; ++b) { blo_b[b] = v3(1e30f,1e30f,1e30f); bhi_b[b] = v3(-1e30f,-1e30f,-1e30f); }
            float k = B / (cmax - cmin);
            for (int i = j.first; i < j.first + j.count; ++i) {
                int ci = order[i];
                int b = std::min(B-1, (int)(((&cce[ci].x)[ax] - cmin) * k));
                bc[b]++; blo_b[b] = vmin(blo_b[b], clo[ci]); bhi_b[b] = vmax(bhi_b[b], chi[ci]);
            }
            float leftA[B], rightA[B]; int leftC[B], rightC[B];
            V3 l1{1e30f,1e30f,1e30f}, h1{-1e30f,-1e30f,-1e30f}; int c1 = 0;
            for (int b=0;b<B-1;++b){l1=vmin(l1,blo_b[b]);h1=vmax(h1,bhi_b[b]);c1+=bc[b];leftA[b]=c1?Area(l1,h1):0;leftC[b]=c1;}
            V3 l2{1e30f,1e30f,1e30f}, h2{-1e30f,-1e30f,-1e30f}; int c2 = 0;
            for (int b=B-1;b>0;--b){l2=vmin(l2,blo_b[b]);h2=vmax(h2,bhi_b[b]);c2+=bc[b];rightA[b-1]=c2?Area(l2,h2):0;rightC[b-1]=c2;}
            for (int b=0;b<B-1;++b){
                if (!leftC[b]||!rightC[b]) continue;
                float cost = leftA[b]*leftC[b]+rightA[b]*rightC[b];
                if (cost < bestCost){bestCost=cost;bestAxis=ax;bestBin=b;}
            }
        }
        if (bestAxis < 0 || bestCost >= Area(bl, bh) * j.count) {
            // No good split: make a leaf containing the first cluster.
            // The remaining clusters in this range will be orphaned — avoid by forcing a split
            // at the midpoint if count > 1.
            int mid = j.first + j.count / 2;
            int l = (int)cm.clusterBVH.size();
            cm.clusterBVH.push_back({}); cm.clusterBVH.push_back({});
            cm.clusterBVH[j.node].left = l; cm.clusterBVH[j.node].clusterIdx = -1;
            stack.push_back({l, j.first, mid - j.first});
            stack.push_back({l+1, mid, j.first + j.count - mid});
            continue;
        }
        float cmin = (&cl.x)[bestAxis], k = B / ((&ch.x)[bestAxis] - cmin);
        auto mid = std::partition(order.begin() + j.first, order.begin() + j.first + j.count, [&](int ci) {
            return std::min(B-1,(int)(((&cce[ci].x)[bestAxis] - cmin)*k)) <= bestBin;
        });
        int leftCount = (int)(mid - (order.begin() + j.first));
        if (leftCount == 0 || leftCount == j.count) leftCount = j.count / 2;
        int l = (int)cm.clusterBVH.size();
        cm.clusterBVH.push_back({}); cm.clusterBVH.push_back({});
        cm.clusterBVH[j.node].left = l; cm.clusterBVH[j.node].clusterIdx = -1;
        stack.push_back({l, j.first, leftCount});
        stack.push_back({l+1, j.first + leftCount, j.count - leftCount});
    }
}

// ============================================================================
// Phase 2 — IntersectLOD
// ============================================================================

bool IntersectLOD(const ClusterMesh& cm, V3 o, V3 d, const RayCone& cone,
                  Hit& h, bool any, float tmax, float kLod) {
    h.t = tmax;
    bool found = false;

    // no ground plane here: this runs in OBJECT space; the world ground is tested by Intersect/IntersectTLAS

    if (cm.clusterBVH.empty()) return found;

    V3 inv = v3(
        1.0f / (std::fabs(d.x) > 1e-12f ? d.x : 1e-12f),
        1.0f / (std::fabs(d.y) > 1e-12f ? d.y : 1e-12f),
        1.0f / (std::fabs(d.z) > 1e-12f ? d.z : 1e-12f));

    // Traversal stack: node index + entry t (for sorted order).
    struct Entry { int node; float tEntry; };
    Entry stack[128]; int sp = 0;
    float tEntry = ClusterBoxHit(cm.clusterBVH[0], o, inv, h.t);
    if (tEntry < 1e29f) stack[sp++] = {0, tEntry};

    while (sp) {
        Entry e = stack[--sp];
        if (e.tEntry >= h.t) continue;  // entire subtree behind current best hit

        const ClusterBVHNode& nd = cm.clusterBVH[e.node];

        if (nd.left == -1) {
            // Leaf: apply DAG-cut LOD rule.
            int ci = nd.clusterIdx;
            if (ci < 0) continue;
            const Cluster& cl = cm.clusters[ci];

            // Compute LOD threshold at the candidate hit distance.
            // We use e.tEntry as a conservative lower bound on the actual hit distance:
            // this makes the threshold slightly smaller (finer detail) which is safe —
            // it never skips geometry that should be visible.
            float threshold = (cone.width + e.tEntry * cone.spread) * kLod;

            // DAG-cut rule: select this cluster if its error is in the right band.
            //   lodError  <= threshold  => this level or coarser is acceptable
            //   threshold <  parentError => a finer level is NOT needed (this is the cut)
            // Both must hold. If threshold < lodError, this cluster is too coarse; a finer
            // level exists in the BVH and will be encountered. If threshold >= parentError,
            // this cluster is finer than needed; a coarser cluster should be used instead —
            // skip it (the coarser cluster also lives in the BVH and will be selected).
            if (cl.lodError > threshold) {
                // Cluster is too coarse for this ray. Finer children will be selected.
                continue;
            }
            if (threshold >= cl.parentError) {
                // Cluster is finer than this ray needs. A coarser cluster covers the same
                // region with sufficient accuracy. Skip this fine cluster.
                continue;
            }
            // This is the right LOD cut: intersect the cluster's triangles.
            if (IntersectCluster(cm, cl.triBegin, cl.triCount, o, d, h, any)) {
                h.cluster = ci;
                h.lodLevel = cl.level;
                h.lodError = cl.lodError;
                found = true;
                if (any) return true;
            }
        } else {
            // Inner node: push children sorted by entry distance (nearer first).
            int lIdx = nd.left, rIdx = nd.left + 1;
            float tL = ClusterBoxHit(cm.clusterBVH[lIdx], o, inv, h.t);
            float tR = ClusterBoxHit(cm.clusterBVH[rIdx], o, inv, h.t);
            if (tL > tR) { std::swap(tL, tR); std::swap(lIdx, rIdx); }
            // Push farther first so nearer is popped first.
            if (tR < 1e29f && sp < 126) stack[sp++] = {rIdx, tR};
            if (tL < 1e29f && sp < 126) stack[sp++] = {lIdx, tL};
        }
    }
    return found;
}

// ============================================================================
// Phase 2 — TLAS: BuildTLAS + IntersectTLAS
// ============================================================================

// Affine transform: apply column-major 4x4 matrix M to a point p (w=1).
static V3 TransformPoint(const float M[16], V3 p) {
    return v3(M[0]*p.x + M[4]*p.y + M[8]*p.z  + M[12],
              M[1]*p.x + M[5]*p.y + M[9]*p.z  + M[13],
              M[2]*p.x + M[6]*p.y + M[10]*p.z + M[14]);
}
// Apply matrix to a direction (w=0, no translation).
static V3 TransformDir(const float M[16], V3 d) {
    return v3(M[0]*d.x + M[4]*d.y + M[8]*d.z,
              M[1]*d.x + M[5]*d.y + M[9]*d.z,
              M[2]*d.x + M[6]*d.y + M[10]*d.z);
}

// Invert a 4x4 affine matrix (last row assumed [0,0,0,1]).
// Returns false if singular; writes result into out[16].
static bool InvertAffine(const float M[16], float out[16]) {
    // Extract 3x3 rotation/scale part and translation.
    float r[3][3] = {
        {M[0],M[1],M[2]}, {M[4],M[5],M[6]}, {M[8],M[9],M[10]}
    };
    // Cofactor matrix.
    float c[3][3];
    c[0][0]=r[1][1]*r[2][2]-r[1][2]*r[2][1];
    c[0][1]=r[1][2]*r[2][0]-r[1][0]*r[2][2];
    c[0][2]=r[1][0]*r[2][1]-r[1][1]*r[2][0];
    c[1][0]=r[0][2]*r[2][1]-r[0][1]*r[2][2];
    c[1][1]=r[0][0]*r[2][2]-r[0][2]*r[2][0];
    c[1][2]=r[0][1]*r[2][0]-r[0][0]*r[2][1];
    c[2][0]=r[0][1]*r[1][2]-r[0][2]*r[1][1];
    c[2][1]=r[0][2]*r[1][0]-r[0][0]*r[1][2];
    c[2][2]=r[0][0]*r[1][1]-r[0][1]*r[1][0];
    float det = r[0][0]*c[0][0]+r[0][1]*c[0][1]+r[0][2]*c[0][2];
    if (std::fabs(det) < 1e-12f) return false;
    float inv = 1.0f / det;
    // Inverse rotation part (transpose of cofactor * inv).
    float invR[3][3];
    for (int i=0;i<3;++i) for (int j=0;j<3;++j) invR[i][j]=c[j][i]*inv;
    // Inverse translation: -invR * t.
    float tx=M[12], ty=M[13], tz=M[14];
    // Write result in column-major.
    out[ 0]=invR[0][0]; out[ 1]=invR[0][1]; out[ 2]=invR[0][2]; out[ 3]=0;
    out[ 4]=invR[1][0]; out[ 5]=invR[1][1]; out[ 6]=invR[1][2]; out[ 7]=0;
    out[ 8]=invR[2][0]; out[ 9]=invR[2][1]; out[10]=invR[2][2]; out[11]=0;
    out[12]=-(invR[0][0]*tx+invR[1][0]*ty+invR[2][0]*tz);
    out[13]=-(invR[0][1]*tx+invR[1][1]*ty+invR[2][1]*tz);
    out[14]=-(invR[0][2]*tx+invR[1][2]*ty+invR[2][2]*tz);
    out[15]=1;
    return true;
}

// Derive a conservative world-space AABB for an instance by transforming all 8 corners
// of the object-space AABB.
static AABB TransformAABB(const AABB& aabb, const float M[16]) {
    AABB world;
    V3 corners[8] = {
        {aabb.lo.x,aabb.lo.y,aabb.lo.z}, {aabb.hi.x,aabb.lo.y,aabb.lo.z},
        {aabb.lo.x,aabb.hi.y,aabb.lo.z}, {aabb.hi.x,aabb.hi.y,aabb.lo.z},
        {aabb.lo.x,aabb.lo.y,aabb.hi.z}, {aabb.hi.x,aabb.lo.y,aabb.hi.z},
        {aabb.lo.x,aabb.hi.y,aabb.hi.z}, {aabb.hi.x,aabb.hi.y,aabb.hi.z},
    };
    for (auto& c : corners) world.expand(TransformPoint(M, c));
    return world;
}

// Build the TLAS BVH over ClusterInstances.  Also derives invMatrix and worldBounds for each.
void BuildTLAS(TLAS& tlas) {
    int n = (int)tlas.instances.size();
    tlas.nodes.clear();
    if (n == 0) return;

    // Pre-compute invMatrix and worldBounds for every instance.
    for (auto& inst : tlas.instances) {
        InvertAffine(inst.matrix, inst.invMatrix);
        if (inst.mesh) {
            // World AABB = union of all cluster bounds transformed to world space.
            AABB objBounds;
            for (const auto& cl : inst.mesh->clusters)
                objBounds.expand(cl.bounds);
            inst.worldBounds = TransformAABB(objBounds, inst.matrix);
        }
    }

    // Binned-SAH BVH over instances (same algorithm as triangle BVH).
    std::vector<V3> ilo(n), ihi(n), ice(n);
    for (int i = 0; i < n; ++i) {
        ilo[i] = tlas.instances[i].worldBounds.lo;
        ihi[i] = tlas.instances[i].worldBounds.hi;
        ice[i] = tlas.instances[i].worldBounds.center();
    }

    std::vector<int> order(n);
    for (int i = 0; i < n; ++i) order[i] = i;

    tlas.nodes.reserve(n * 2 + 1);
    tlas.nodes.push_back({});

    struct Task { int node, first, count; };
    std::vector<Task> stack{{0, 0, n}};

    while (!stack.empty()) {
        Task j = stack.back(); stack.pop_back();
        TLASNode& nd = tlas.nodes[j.node];

        V3 bl{1e30f,1e30f,1e30f}, bh{-1e30f,-1e30f,-1e30f};
        V3 cl{1e30f,1e30f,1e30f}, ch{-1e30f,-1e30f,-1e30f};
        for (int i = j.first; i < j.first + j.count; ++i) {
            int ii = order[i];
            bl=vmin(bl,ilo[ii]); bh=vmax(bh,ihi[ii]);
            cl=vmin(cl,ice[ii]); ch=vmax(ch,ice[ii]);
        }
        nd.bmin = bl; nd.bmax = bh;

        if (j.count == 1) { nd.left=-1; nd.instanceIdx=order[j.first]; continue; }

        const int B = 12;
        float bestCost=1e30f; int bestAxis=-1, bestBin=0;
        for (int ax=0;ax<3;++ax){
            float cmin=(&cl.x)[ax], cmax=(&ch.x)[ax];
            if (cmax-cmin<1e-9f) continue;
            V3 blo_b[B], bhi_b[B]; int bc[B]={};
            for(int b=0;b<B;++b){blo_b[b]=v3(1e30f,1e30f,1e30f);bhi_b[b]=v3(-1e30f,-1e30f,-1e30f);}
            float k=B/(cmax-cmin);
            for(int i=j.first;i<j.first+j.count;++i){
                int ii=order[i];
                int b=std::min(B-1,(int)(((&ice[ii].x)[ax]-cmin)*k));
                bc[b]++;blo_b[b]=vmin(blo_b[b],ilo[ii]);bhi_b[b]=vmax(bhi_b[b],ihi[ii]);
            }
            float leftA[B],rightA[B];int leftC[B],rightC[B];
            V3 l1{1e30f,1e30f,1e30f},h1{-1e30f,-1e30f,-1e30f};int c1=0;
            for(int b=0;b<B-1;++b){l1=vmin(l1,blo_b[b]);h1=vmax(h1,bhi_b[b]);c1+=bc[b];leftA[b]=c1?Area(l1,h1):0;leftC[b]=c1;}
            V3 l2{1e30f,1e30f,1e30f},h2{-1e30f,-1e30f,-1e30f};int c2=0;
            for(int b=B-1;b>0;--b){l2=vmin(l2,blo_b[b]);h2=vmax(h2,bhi_b[b]);c2+=bc[b];rightA[b-1]=c2?Area(l2,h2):0;rightC[b-1]=c2;}
            for(int b=0;b<B-1;++b){
                if(!leftC[b]||!rightC[b]) continue;
                float cost=leftA[b]*leftC[b]+rightA[b]*rightC[b];
                if(cost<bestCost){bestCost=cost;bestAxis=ax;bestBin=b;}
            }
        }
        int leftCount;
        if (bestAxis < 0 || bestCost >= Area(bl,bh)*j.count) {
            leftCount = j.count / 2;
        } else {
            float cmin=(&cl.x)[bestAxis], k=B/((&ch.x)[bestAxis]-cmin);
            auto mid=std::partition(order.begin()+j.first, order.begin()+j.first+j.count, [&](int ii){
                return std::min(B-1,(int)(((&ice[ii].x)[bestAxis]-cmin)*k))<=bestBin;
            });
            leftCount=(int)(mid-(order.begin()+j.first));
            if (leftCount==0||leftCount==j.count) leftCount=j.count/2;
        }
        int l=(int)tlas.nodes.size();
        tlas.nodes.push_back({}); tlas.nodes.push_back({});
        tlas.nodes[j.node].left=l; tlas.nodes[j.node].instanceIdx=-1;
        stack.push_back({l, j.first, leftCount});
        stack.push_back({l+1, j.first+leftCount, j.count-leftCount});
    }
}

// AABB slab test for TLASNode.
static float TLASBoxHit(const TLASNode& nd, V3 o, V3 inv, float tmax) {
    float tx1=(nd.bmin.x-o.x)*inv.x, tx2=(nd.bmax.x-o.x)*inv.x;
    float tmin=std::min(tx1,tx2), tmx=std::max(tx1,tx2);
    float ty1=(nd.bmin.y-o.y)*inv.y, ty2=(nd.bmax.y-o.y)*inv.y;
    tmin=std::max(tmin,std::min(ty1,ty2)); tmx=std::min(tmx,std::max(ty1,ty2));
    float tz1=(nd.bmin.z-o.z)*inv.z, tz2=(nd.bmax.z-o.z)*inv.z;
    tmin=std::max(tmin,std::min(tz1,tz2)); tmx=std::min(tmx,std::max(tz1,tz2));
    tmin=std::max(tmin,0.0f);
    return (tmx>=tmin&&tmin<tmax)?tmin:1e30f;
}

bool IntersectTLAS(const TLAS& tlas, V3 o, V3 d, const RayCone& cone,
                   Hit& h, int& hitInstance,
                   bool any, float tmax, float kLod) {
    h.t = tmax;
    h.ground = false;
    hitInstance = -1;
    bool found = false;

    // Ground plane (shared; not per-instance).
    if (d.y < -1e-6f && o.y > 0) {
        float t = -o.y / d.y;
        if (t < h.t) { h.t=t; h.ground=true; h.tri=-1; found=true; if (any) return true; }
    }

    if (tlas.nodes.empty()) return found;

    V3 inv = v3(
        1.0f/(std::fabs(d.x)>1e-12f?d.x:1e-12f),
        1.0f/(std::fabs(d.y)>1e-12f?d.y:1e-12f),
        1.0f/(std::fabs(d.z)>1e-12f?d.z:1e-12f));

    struct Entry { int node; float tEntry; };
    Entry stack[64]; int sp = 0;
    float te = TLASBoxHit(tlas.nodes[0], o, inv, h.t);
    if (te < 1e29f) stack[sp++] = {0, te};

    while (sp) {
        Entry e = stack[--sp];
        if (e.tEntry >= h.t) continue;
        const TLASNode& nd = tlas.nodes[e.node];

        if (nd.left == -1) {
            // Leaf: intersect the instance's BLAS in object space.
            int ii = nd.instanceIdx;
            if (ii < 0 || !tlas.instances[ii].mesh) continue;
            const ClusterInstance& inst = tlas.instances[ii];

            // Transform ray to object space.
            V3 oObj = TransformPoint(inst.invMatrix, o);
            V3 dObj = TransformDir(inst.invMatrix, d);
            // The ray direction length changes under a non-uniform scale.
            // We record a scale factor so t values remain consistent in world space.
            float dLen = len(dObj);
            if (dLen < 1e-12f) continue;
            float invDLen = 1.0f / dLen;
            V3 dObjN = dObj * invDLen;  // normalised object-space direction

            // Scale cone to object space (conservative: use max scale factor).
            float coneScaled = cone.spread * invDLen;
            RayCone coneObj{cone.width * invDLen, coneScaled};

            Hit hObj; hObj.t = h.t * dLen;  // scale tmax to object-space t
            bool hitMesh = false;
            if (!inst.mesh->compressed.clusters.empty()) {
                hitMesh = IntersectLOD(inst.mesh->compressed, oObj, dObjN, coneObj, hObj, any, hObj.t, kLod);
            } else {
                hitMesh = IntersectLOD(*inst.mesh, oObj, dObjN, coneObj, hObj, any, hObj.t, kLod);
            }
            if (hitMesh) {
                float tWorld = hObj.t * invDLen;  // convert back to world-space t
                if (tWorld < h.t) {
                    h = hObj;
                    h.t = tWorld;
                    h.ground = false;
                    h.instance = ii;
                    hitInstance = ii;
                    found = true;
                    if (any) return true;
                }
            }
        } else {
            int lIdx=nd.left, rIdx=nd.left+1;
            float tL=TLASBoxHit(tlas.nodes[lIdx],o,inv,h.t);
            float tR=TLASBoxHit(tlas.nodes[rIdx],o,inv,h.t);
            if (tL>tR){std::swap(tL,tR);std::swap(lIdx,rIdx);}
            if (tR<1e29f&&sp<62) stack[sp++]={rIdx,tR};
            if (tL<1e29f&&sp<62) stack[sp++]={lIdx,tL};
        }
    }
    return found;
}

V3 TransformNormal(const float invMatrix[16], V3 n) {
    // Normal transforms by (M^-1)^T. Since invMatrix is M^-1, row dot:
    V3 r = v3(
        invMatrix[0] * n.x + invMatrix[1] * n.y + invMatrix[2] * n.z,
        invMatrix[4] * n.x + invMatrix[5] * n.y + invMatrix[6] * n.z,
        invMatrix[8] * n.x + invMatrix[9] * n.y + invMatrix[10] * n.z
    );
    float l = len(r);
    return l > 1e-12f ? r * (1.0f / l) : v3(0, 1, 0);
}

// ============================================================================
// Phase 4 — Compressed Cluster & 4-Wide BVH Traversal
// ============================================================================

bool IntersectCompressedCluster(const CompressedClusterMesh& ccm, int clusterIdx,
                                V3 o, V3 d, Hit& h, bool any) {
    if (clusterIdx < 0 || clusterIdx >= (int)ccm.clusters.size()) return false;
    const CompressedCluster& cl = ccm.clusters[clusterIdx];
    bool found = false;

    for (int i = 0; i < (int)cl.triCount; ++i) {
        int triGlobal = (int)(cl.triOffset + i);
        const CompressedTri& ct = ccm.tris[triGlobal];

        const CompressedVertex& v0 = ccm.verts[cl.vertOffset + ct.v[0]];
        const CompressedVertex& v1 = ccm.verts[cl.vertOffset + ct.v[1]];
        const CompressedVertex& v2 = ccm.verts[cl.vertOffset + ct.v[2]];

        V3 p0 = DequantizePosition(v0.qpos, cl.bmin, cl.bmax);
        V3 p1 = DequantizePosition(v1.qpos, cl.bmin, cl.bmax);
        V3 p2 = DequantizePosition(v2.qpos, cl.bmin, cl.bmax);

        V3 e1 = p1 - p0;
        V3 e2 = p2 - p0;
        V3 pv = cross(d, e2);
        float det = dot(e1, pv);
        if (std::fabs(det) < 1e-12f) continue;
        float id = 1.0f / det;
        V3 tv = o - p0;
        float u = dot(tv, pv) * id;
        if (u < 0.0f || u > 1.0f) continue;
        V3 qv = cross(tv, e1);
        float v = dot(d, qv) * id;
        if (v < 0.0f || u + v > 1.0f) continue;
        float tt = dot(e2, qv) * id;
        if (tt > 1e-4f && tt < h.t) {
            h.t = tt;
            h.tri = triGlobal;
            h.b1 = u;
            h.b2 = v;
            h.ground = false;
            found = true;
            if (any) return true;
        }
    }
    return found;
}

static float BoxHitQuantized(const CompactBVHNode4& nd, int childIdx, V3 o, V3 inv, float tmax) {
    V3 range = nd.bmax - nd.bmin;
    float cmin_x = nd.bmin.x + range.x * (nd.qlo_x[childIdx] * (1.0f / 255.0f));
    float cmin_y = nd.bmin.y + range.y * (nd.qlo_y[childIdx] * (1.0f / 255.0f));
    float cmin_z = nd.bmin.z + range.z * (nd.qlo_z[childIdx] * (1.0f / 255.0f));
    float cmax_x = nd.bmin.x + range.x * (nd.qhi_x[childIdx] * (1.0f / 255.0f));
    float cmax_y = nd.bmin.y + range.y * (nd.qhi_y[childIdx] * (1.0f / 255.0f));
    float cmax_z = nd.bmin.z + range.z * (nd.qhi_z[childIdx] * (1.0f / 255.0f));

    float tx1 = (cmin_x - o.x) * inv.x, tx2 = (cmax_x - o.x) * inv.x;
    float tmin = std::min(tx1, tx2), tmx = std::max(tx1, tx2);
    float ty1 = (cmin_y - o.y) * inv.y, ty2 = (cmax_y - o.y) * inv.y;
    tmin = std::max(tmin, std::min(ty1, ty2)); tmx = std::min(tmx, std::max(ty1, ty2));
    float tz1 = (cmin_z - o.z) * inv.z, tz2 = (cmax_z - o.z) * inv.z;
    tmin = std::max(tmin, std::min(tz1, tz2)); tmx = std::min(tmx, std::max(tz1, tz2));
    tmin = std::max(tmin, 0.0f);
    return (tmx >= tmin && tmin < tmax) ? tmin : 1e30f;
}

bool IntersectLOD(const CompressedClusterMesh& ccm, V3 o, V3 d, const RayCone& cone,
                  Hit& h, bool any, float tmax, float kLod) {
    h.t = tmax;
    bool found = false;

    // no ground plane here: this runs in OBJECT space; the world ground is tested by Intersect/IntersectTLAS

    if (ccm.bvh4.empty() || ccm.rootNode < 0) return found;

    V3 inv = v3(
        1.0f / (std::fabs(d.x) > 1e-12f ? d.x : 1e-12f),
        1.0f / (std::fabs(d.y) > 1e-12f ? d.y : 1e-12f),
        1.0f / (std::fabs(d.z) > 1e-12f ? d.z : 1e-12f));

    struct Entry { int node; float tEntry; };
    Entry stack[64]; int sp = 0;

    // Test root node
    const auto& root = ccm.bvh4[ccm.rootNode];
    float tx1 = (root.bmin.x - o.x) * inv.x, tx2 = (root.bmax.x - o.x) * inv.x;
    float tmin = std::min(tx1, tx2), tmx = std::max(tx1, tx2);
    float ty1 = (root.bmin.y - o.y) * inv.y, ty2 = (root.bmax.y - o.y) * inv.y;
    tmin = std::max(tmin, std::min(ty1, ty2)); tmx = std::min(tmx, std::max(ty1, ty2));
    float tz1 = (root.bmin.z - o.z) * inv.z, tz2 = (root.bmax.z - o.z) * inv.z;
    tmin = std::max(tmin, std::min(tz1, tz2)); tmx = std::min(tmx, std::max(tz1, tz2));
    tmin = std::max(tmin, 0.0f);
    if (tmx >= tmin && tmin < h.t) stack[sp++] = { ccm.rootNode, tmin };

    while (sp) {
        Entry e = stack[--sp];
        if (e.tEntry >= h.t) continue;

        const CompactBVHNode4& nd = ccm.bvh4[e.node];

        struct CandHit { int childSlot; float tHit; bool isLeaf; };
        CandHit hits[4];
        int numHits = 0;

        for (int i = 0; i < (int)nd.childCount; ++i) {
            float th = BoxHitQuantized(nd, i, o, inv, h.t);
            if (th < 1e29f) {
                bool isLeaf = (nd.leafMask & (1 << i)) != 0;
                hits[numHits++] = { i, th, isLeaf };
            }
        }

        // Sort child hits nearer first
        for (int i = 0; i < numHits - 1; ++i) {
            for (int j = i + 1; j < numHits; ++j) {
                if (hits[i].tHit > hits[j].tHit) std::swap(hits[i], hits[j]);
            }
        }

        // Push inner nodes to stack (farther first), intersect leaves directly
        for (int i = numHits - 1; i >= 0; --i) {
            const auto& ch = hits[i];
            if (ch.tHit >= h.t) continue;

            if (ch.isLeaf) {
                int ci = nd.child[ch.childSlot];
                if (ci < 0 || ci >= (int)ccm.clusters.size()) continue;
                const CompressedCluster& cl = ccm.clusters[ci];

                float threshold = (cone.width + ch.tHit * cone.spread) * kLod;
                if (cl.lodError > threshold) continue;
                if (threshold >= cl.parentError) continue;

                if (IntersectCompressedCluster(ccm, ci, o, d, h, any)) {
                    h.cluster = ci;
                    h.lodLevel = cl.level;
                    h.lodError = cl.lodError;
                    found = true;
                    if (any) return true;
                }
            } else {
                int childNode = nd.child[ch.childSlot];
                if (childNode >= 0 && childNode < (int)ccm.bvh4.size() && sp < 63) {
                    stack[sp++] = { childNode, ch.tHit };
                }
            }
        }
    }
    return found;
}

}  // namespace volcane
