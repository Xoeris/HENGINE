// Aetheris - binned-SAH BVH build and traversal (Moller-Trumbore triangles + the infinite ground plane).
#include "aetheris_bvh.h"

namespace aetheris {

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
        // best split over 3 axes x 12 bins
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

bool Intersect(const Scene& S, V3 o, V3 d, Hit& h, bool any, float tmax) {
    h.t = tmax;
    bool found = false;
    if (S.ground && d.y < -1e-6f && o.y > 0) {
        float t = -o.y / d.y;
        if (t < h.t) { h.t = t; h.ground = true; h.tri = -1; found = true; if (any) return true; }
    }
    if (S.nodes.empty()) return found;
    V3 inv = v3(1 / (std::fabs(d.x) > 1e-12f ? d.x : 1e-12f), 1 / (std::fabs(d.y) > 1e-12f ? d.y : 1e-12f), 1 / (std::fabs(d.z) > 1e-12f ? d.z : 1e-12f));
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
                    h.t = tt; h.tri = S.order[i]; h.b1 = u; h.b2 = v; h.ground = false; found = true;
                    if (any) return true;
                }
            }
        } else if (sp < 62) {
            stack[sp++] = n.left; stack[sp++] = n.left + 1;
        }
    }
    return found;
}

}  // namespace aetheris
