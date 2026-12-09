// Volcane - GPU path tracing kernel (OpenGL 4.3 compute shader). A line-for-line port of the CPU integrator
// (volcane_bvh / volcane_material / volcane_light / volcane_integrator) so both devices render the same image.
// Supports Nanite-style per-ray cone LOD traversal over compressed clusters (Phase 5) and feedback streaming (Phase 6).
// One invocation = one sample of one pixel; each dispatch adds a pass to the accumulation image.
#pragma once

#include <string>

namespace volcane::gpu {

static const char* kTraceKernel_1 = R"GLSL(#version 430
layout(local_size_x = 8, local_size_y = 8) in;

layout(rgba32f, binding = 0) uniform image2D uAccum;   // rgb = radiance sum, a = coverage sum
layout(r32f, binding = 1) uniform image2D uVariance;   // sum of luminance squared

// Legacy triangle BVH buffers (fallback when no TLAS/clusters)
struct Tri { vec4 p0, e1, e2, n0, n1, n2, uv01, uv2m; };   // uv2m = (u2, v2, material, 0)
layout(std430, binding = 1) readonly buffer Tris { Tri tris[]; };
struct Node { vec4 bmin; vec4 bmax; ivec4 meta; };             // meta = (left, first, count, 0)
layout(std430, binding = 2) readonly buffer Nodes { Node nodes[]; };
layout(std430, binding = 3) readonly buffer Order { int order[]; };
struct Mat { vec4 baseMetal; vec4 emitRough; ivec4 tex; vec4 transIor; vec4 ex0; vec4 ex1; vec4 ex2; };      // tex = (detail, texel offset, w, h)
layout(std430, binding = 4) readonly buffer Mats { Mat mats[]; };
struct Lt { vec4 posType; vec4 dirCosO; vec4 colCosI; vec4 radius; };
layout(std430, binding = 5) readonly buffer Lights { Lt lights[]; };
layout(std430, binding = 6) readonly buffer Texels { uint texels[]; };   // RGBA8, rows bottom-up

// --- Volcane Nanite Cluster LOD SSBOs (Phase 5 & 6) ---
struct TLASGpuNode { vec4 bmin_left; vec4 bmax_inst; };
layout(std430, binding = 7) readonly buffer TLASNodes { TLASGpuNode tlasNodes[]; };

struct InstGpu {
    mat4 invM;         // world to object (4 vec4)
    mat4 M;            // object to world (4 vec4)
    ivec4 meta;        // x: bvh4Root, y: clusterOffset, z: vertOffset, w: triOffset
    vec4 bmin;         // object bounds min
    vec4 bmax;         // object bounds max
};
layout(std430, binding = 8) readonly buffer Instances { InstGpu instances[]; };

// 80 bytes per compact 4-wide BVH node: 5 vec4s
struct BVH4GpuNode {
    vec4 bmin_minErr;  // xyz = bmin, w = minErr
    vec4 bmax_maxErr;  // xyz = bmax, w = maxErr
    ivec4 child;       // 4 child indices (>=0 node, <0 ~clusterIdx)
    uvec4 qbounds0;    // x: qlo_x, y: qlo_y, z: qlo_z, w: qhi_x
    uvec4 qbounds1;    // x: qhi_y, y: qhi_z, z: childCount | (leafMask << 8), w: pad
};
layout(std430, binding = 9) readonly buffer BVH4Nodes { BVH4GpuNode bvh4Nodes[]; };

// 48 bytes per compressed cluster: 3 vec4s
struct ClusterGpu {
    vec4 bmin_lodErr;  // xyz = bmin, w = lodError
    vec4 bmax_parErr;  // xyz = bmax, w = parentError
    uvec4 offsets;     // x: vertOffset, y: triOffset, z: vertCount | (triCount << 16), w: level | (resident << 8)
};
layout(std430, binding = 10) readonly buffer Clusters { ClusterGpu clusters[]; };

layout(std430, binding = 11) readonly buffer ClusterTris { uint clusterTris[]; };
layout(std430, binding = 12) readonly buffer ClusterVerts { uvec4 clusterVerts[]; };

// Feedback buffer for virtual geometry cluster paging / streaming
layout(std430, binding = 13) buffer FeedbackBuffer {
    uint reqCount;
    uint reqClusters[1023];
};

uniform sampler2D uEnv;                                        // lat-long sky radiance
uniform vec3 uSunDir, uSunCol, uGroundAlb;
uniform int uGroundOn;   // 0: no ground plane
uniform float uSunCos, uExposure;
uniform float uFogDensity;
uniform vec3 uFogColor;
uniform vec3 uEye, uCamR, uCamU, uCamF;
uniform float uTanHalf, uAspect, uLensRadius, uFocusDist;
uniform int uNumLights, uNumNodes, uPass, uMaxBounces, uRowOffset;
uniform int uNumTLASNodes, uNumInstances, uDebugLOD;
uniform float uLodBias, uAdaptThresh;
uniform ivec2 uSize;

const float PI = 3.14159265358979;

// ── random numbers (PCG hash) ──
uint gState;
float rnd() {
    gState = gState * 747796405u + 2891336453u;
    uint w = ((gState >> ((gState >> 28u) + 4u)) ^ gState) * 277803737u;
    return float((w >> 22u) ^ w) * (1.0 / 4294967296.0);
}

float lum(vec3 c) { return dot(c, vec3(0.2126, 0.7152, 0.0722)); }
float maxc(vec3 c) { return max(c.x, max(c.y, c.z)); }
float srgb2lin(float c) { return pow(clamp(c, 0.0, 1.0), 2.2); }
void basis(vec3 n, out vec3 t, out vec3 b) {
    t = normalize(cross(abs(n.y) < 0.99 ? vec3(0, 1, 0) : vec3(1, 0, 0), n));
    b = cross(n, t);
}

// ── ray cone & intersection ──
struct RayCone { float width; float spread; };
struct Hit {
    float t;
    int tri;
    float b1, b2;
    bool ground;
    float lodError;
    int lodLevel;
    int instance;
    int cluster;
};

// ── dequantization & unpacking helpers ──
int signExtend16(uint u) {
    int i = int(u & 0xFFFFu);
    return (i >= 32768) ? (i - 65536) : i;
}

vec3 decodeOctNormal(int ox, int oy) {
    float px = float(ox) * (1.0 / 32767.0);
    float py = float(oy) * (1.0 / 32767.0);
    vec3 n = vec3(px, py, 1.0 - abs(px) - abs(py));
    if (n.z < 0.0) {
        float tx = (1.0 - abs(n.y)) * (n.x >= 0.0 ? 1.0 : -1.0);
        float ty = (1.0 - abs(n.x)) * (n.y >= 0.0 ? 1.0 : -1.0);
        n.x = tx; n.y = ty;
    }
    return normalize(n);
}

vec3 dequantizePos(uint qx, uint qy, uint qz, vec3 bmin, vec3 bmax) {
    vec3 diag = bmax - bmin;
    return vec3(
        bmin.x + float(qx) * (diag.x / 65535.0),
        bmin.y + float(qy) * (diag.y / 65535.0),
        bmin.z + float(qz) * (diag.z / 65535.0)
    );
}

float extractByte(uint packedVal, int i) {
    return float((packedVal >> (uint(i) * 8u)) & 0xFFu);
}

float boxHitQuantized(BVH4GpuNode nd, int childIdx, vec3 o, vec3 inv, float tmax) {
    float qlx = extractByte(nd.qbounds0.x, childIdx);
    float qly = extractByte(nd.qbounds0.y, childIdx);
    float qlz = extractByte(nd.qbounds0.z, childIdx);
    float qhx = extractByte(nd.qbounds0.w, childIdx);
    float qhy = extractByte(nd.qbounds1.x, childIdx);
    float qhz = extractByte(nd.qbounds1.y, childIdx);

    vec3 range = nd.bmax_maxErr.xyz - nd.bmin_minErr.xyz;
    vec3 cmin = nd.bmin_minErr.xyz + range * vec3(qlx, qly, qlz) * (1.0 / 255.0);
    vec3 cmax = nd.bmin_minErr.xyz + range * vec3(qhx, qhy, qhz) * (1.0 / 255.0);

    vec3 tx1 = (cmin - o) * inv, tx2 = (cmax - o) * inv;
    vec3 lo = min(tx1, tx2), hi = max(tx1, tx2);
    float tmin = max(lo.x, max(lo.y, lo.z)), tmx = min(hi.x, min(hi.y, hi.z));
    tmin = max(tmin, 0.0);
    return (tmx >= tmin && tmin < tmax) ? tmin : 1e30;
}

// Intersect all compressed triangles within a cluster (<= 128 tris)
bool intersectCompressedCluster(int clusterIdx, vec3 o, vec3 d, inout Hit h, bool anyHit) {
    ClusterGpu cl = clusters[clusterIdx];
    uint triCount = (cl.offsets.z >> 16u) & 0xFFFFu;
    uint triOffset = cl.offsets.y;
    uint vertOffset = cl.offsets.x;
    vec3 bmin = cl.bmin_lodErr.xyz, bmax = cl.bmax_parErr.xyz;

    bool found = false;
    for (uint j = 0u; j < triCount; ++j) {
        uint triData = clusterTris[triOffset + j];
        uint vi0 = triData & 0xFFu;
        uint vi1 = (triData >> 8u) & 0xFFu;
        uint vi2 = (triData >> 16u) & 0xFFu;

        uvec4 cv0 = clusterVerts[vertOffset + vi0];
        uvec4 cv1 = clusterVerts[vertOffset + vi1];
        uvec4 cv2 = clusterVerts[vertOffset + vi2];

        vec3 p0 = dequantizePos(cv0.x & 0xFFFFu, (cv0.x >> 16u) & 0xFFFFu, cv0.y & 0xFFFFu, bmin, bmax);
        vec3 p1 = dequantizePos(cv1.x & 0xFFFFu, (cv1.x >> 16u) & 0xFFFFu, cv1.y & 0xFFFFu, bmin, bmax);
        vec3 p2 = dequantizePos(cv2.x & 0xFFFFu, (cv2.x >> 16u) & 0xFFFFu, cv2.y & 0xFFFFu, bmin, bmax);

        vec3 e1 = p1 - p0, e2 = p2 - p0;
        vec3 pv = cross(d, e2);
        float det = dot(e1, pv);
        if (abs(det) < 1e-12) continue;
        float id = 1.0 / det;
        vec3 tv = o - p0;
        float u = dot(tv, pv) * id;
        if (u < 0.0 || u > 1.0) continue;
        vec3 qv = cross(tv, e1);
        float v = dot(d, qv) * id;
        if (v < 0.0 || u + v > 1.0) continue;
        float tt = dot(e2, qv) * id;
        if (tt > 1e-4 && tt < h.t) {
            h.t = tt;
            h.tri = int(j);
            h.b1 = u;
            h.b2 = v;
            h.ground = false;
            h.cluster = clusterIdx;
            found = true;
            if (anyHit) return true;
        }
    }
    return found;
}

// 4-wide compact BVH traversal with DAG-cut LOD selection
bool intersectClusterBVH4(int rootNode, int clusterOffset, int vertOffset, int triOffset,
                         vec3 o, vec3 d, vec3 inv, RayCone cone, inout Hit h, bool anyHit) {
    if (rootNode < 0) return false;
    struct Entry { int node; float tEntry; };
    Entry stack[32]; int sp = 0;

    BVH4GpuNode root = bvh4Nodes[rootNode];
    vec3 tx1 = (root.bmin_minErr.xyz - o) * inv, tx2 = (root.bmax_maxErr.xyz - o) * inv;
    vec3 lo = min(tx1, tx2), hi = max(tx1, tx2);
    float tmin = max(lo.x, max(lo.y, lo.z)), tmx = min(hi.x, min(hi.y, hi.z));
    tmin = max(tmin, 0.0);
    if (tmx >= tmin && tmin < h.t) stack[sp++] = Entry(rootNode, tmin);

    bool found = false;
    int guard = 0;
    while (sp > 0 && ++guard < 4096) {
        Entry e = stack[--sp];
        if (e.tEntry >= h.t) continue;
        if (e.node < 0 || e.node >= int(bvh4Nodes.length())) continue;
        BVH4GpuNode nd = bvh4Nodes[e.node];

        uint childCount = min(nd.qbounds1.z & 0xFFu, 4u);
        uint leafMask = (nd.qbounds1.z >> 8u) & 0xFFu;

        for (int i = 0; i < int(childCount); ++i) {
            float th = boxHitQuantized(nd, i, o, inv, h.t);
            if (th >= h.t) continue;

            bool isLeaf = (leafMask & (1u << uint(i))) != 0u;
            int childVal = (i == 0) ? nd.child.x : (i == 1) ? nd.child.y : (i == 2) ? nd.child.z : nd.child.w;

            if (isLeaf) {
                int localCi = (childVal < 0) ? (~childVal) : childVal;
                int globalCi = clusterOffset + localCi;
                if (globalCi < 0 || globalCi >= int(clusters.length())) continue;
                ClusterGpu cl = clusters[globalCi];

                uint resident = (cl.offsets.w >> 8u) & 0xFFu;
                if (resident == 0u) {
                    uint idx = atomicAdd(reqCount, 1u);
                    if (idx < 1023u) reqClusters[idx] = uint(globalCi);
                    continue;
                }

                float threshold = (cone.width + th * cone.spread) * uLodBias;
                if (cl.bmin_lodErr.w > threshold) continue;
                if (threshold >= cl.bmax_parErr.w) continue;

                if (intersectCompressedCluster(globalCi, o, d, h, anyHit)) {
                    h.cluster = globalCi;
                    h.lodLevel = int(cl.offsets.w & 0xFFu);
                    h.lodError = cl.bmin_lodErr.w;
                    found = true;
                    if (anyHit) return true;
                }
            } else {
                if (childVal >= 0 && sp < 31) {
                    stack[sp++] = Entry(childVal, th);
                }
            }
        }
    }
    return found;
}
)GLSL";

static const char* kTraceKernel_2 = R"GLSL(
// Two-level TLAS traversal over instances
bool intersectTLAS(vec3 o, vec3 d, RayCone cone, inout Hit h, bool anyHit, float tmax) {
    h.t = tmax; h.tri = -1; h.ground = false; h.instance = -1; h.cluster = -1;
    h.lodError = 0.0; h.lodLevel = 0;
    bool found = false;

    if (uGroundOn != 0 && d.y < -1e-6 && o.y > 0.0) {
        float t = -o.y / d.y;
        if (t < h.t) { h.t = t; h.ground = true; found = true; if (anyHit) return true; }
    }
    if (uNumTLASNodes == 0) return found;

    vec3 inv = vec3(1.0 / (abs(d.x) > 1e-12 ? d.x : 1e-12),
                    1.0 / (abs(d.y) > 1e-12 ? d.y : 1e-12),
                    1.0 / (abs(d.z) > 1e-12 ? d.z : 1e-12));

    struct Entry { int node; float tEntry; };
    Entry stack[32]; int sp = 0;

    TLASGpuNode root = tlasNodes[0];
    vec3 tx1 = (root.bmin_left.xyz - o) * inv, tx2 = (root.bmax_inst.xyz - o) * inv;
    vec3 lo = min(tx1, tx2), hi = max(tx1, tx2);
    float tmin = max(lo.x, max(lo.y, lo.z)), tmx = min(hi.x, min(hi.y, hi.z));
    tmin = max(tmin, 0.0);
    if (tmx >= tmin && tmin < h.t) stack[sp++] = Entry(0, tmin);

    int guard = 0;
    while (sp > 0 && ++guard < 4096) {
        Entry e = stack[--sp];
        if (e.tEntry >= h.t) continue;
        if (e.node < 0 || e.node >= uNumTLASNodes) continue;
        TLASGpuNode nd = tlasNodes[e.node];
        int left = int(nd.bmin_left.w);
        int instIdx = int(nd.bmax_inst.w);

        if (left == -1) {
            if (instIdx < 0 || instIdx >= uNumInstances) continue;
            InstGpu inst = instances[instIdx];

            vec4 oObj4 = inst.invM * vec4(o, 1.0);
            vec4 dObj4 = inst.invM * vec4(d, 0.0);
            vec3 oObj = oObj4.xyz;
            vec3 dObj = dObj4.xyz;
            float dLen = length(dObj);
            if (dLen < 1e-12) continue;
            float invDLen = 1.0 / dLen;
            vec3 dObjN = dObj * invDLen;

            RayCone coneObj;
            coneObj.width = cone.width * invDLen;
            coneObj.spread = cone.spread * invDLen;

            Hit hObj; hObj.t = h.t * dLen; hObj.tri = -1; hObj.ground = false;
            hObj.instance = instIdx; hObj.cluster = -1; hObj.lodError = 0.0; hObj.lodLevel = 0;

            vec3 invObj = vec3(1.0 / (abs(dObjN.x) > 1e-12 ? dObjN.x : 1e-12),
                               1.0 / (abs(dObjN.y) > 1e-12 ? dObjN.y : 1e-12),
                               1.0 / (abs(dObjN.z) > 1e-12 ? dObjN.z : 1e-12));

            if (intersectClusterBVH4(inst.meta.x, inst.meta.y, inst.meta.z, inst.meta.w,
                                    oObj, dObjN, invObj, coneObj, hObj, anyHit)) {
                float tWorld = hObj.t * invDLen;
                if (tWorld < h.t) {
                    h = hObj;
                    h.t = tWorld;
                    h.instance = instIdx;
                    found = true;
                    if (anyHit) return true;
                }
            }
        } else {
            int lIdx = left, rIdx = left + 1;
            TLASGpuNode ndL = tlasNodes[lIdx], ndR = tlasNodes[rIdx];

            vec3 tL1 = (ndL.bmin_left.xyz - o) * inv, tL2 = (ndL.bmax_inst.xyz - o) * inv;
            vec3 loL = min(tL1, tL2), hiL = max(tL1, tL2);
            float tminL = max(loL.x, max(loL.y, loL.z)), tmxL = min(hiL.x, min(hiL.y, hiL.z));
            tminL = max(tminL, 0.0);
            float tL = (tmxL >= tminL && tminL < h.t) ? tminL : 1e30;

            vec3 tR1 = (ndR.bmin_left.xyz - o) * inv, tR2 = (ndR.bmax_inst.xyz - o) * inv;
            vec3 loR = min(tR1, tR2), hiR = max(tR1, tR2);
            float tminR = max(loR.x, max(loR.y, loR.z)), tmxR = min(hiR.x, min(hiR.y, hiR.z));
            tminR = max(tminR, 0.0);
            float tR = (tmxR >= tminR && tminR < h.t) ? tminR : 1e30;

            if (tL < tR) {
                if (tR < 1e29 && sp < 31) stack[sp++] = Entry(rIdx, tR);
                if (tL < 1e29 && sp < 31) stack[sp++] = Entry(lIdx, tL);
            } else {
                if (tL < 1e29 && sp < 31) stack[sp++] = Entry(lIdx, tL);
                if (tR < 1e29 && sp < 31) stack[sp++] = Entry(rIdx, tR);
            }
        }
    }
    return found;
}

// Legacy triangle BVH traversal
bool boxHit(int ni, vec3 o, vec3 inv, float tmax) {
    vec3 t1 = (nodes[ni].bmin.xyz - o) * inv, t2 = (nodes[ni].bmax.xyz - o) * inv;
    vec3 lo = min(t1, t2), hi = max(t1, t2);
    float tmin = max(lo.x, max(lo.y, lo.z)), tmx = min(hi.x, min(hi.y, hi.z));
    return tmx >= max(tmin, 0.0) && tmin < tmax;
}

bool intersectTriBVH(vec3 o, vec3 d, inout Hit h, bool anyHit, float tmax) {
    h.t = tmax; h.tri = -1; h.ground = false; h.instance = -1; h.cluster = -1;
    h.lodError = 0.0; h.lodLevel = 0;
    bool found = false;
    if (uGroundOn != 0 && d.y < -1e-6 && o.y > 0.0) {
        float t = -o.y / d.y;
        if (t < h.t) { h.t = t; h.ground = true; found = true; if (anyHit) return true; }
    }
    if (uNumNodes == 0) return found;
    vec3 inv = vec3(1.0 / (abs(d.x) > 1e-12 ? d.x : 1e-12), 1.0 / (abs(d.y) > 1e-12 ? d.y : 1e-12), 1.0 / (abs(d.z) > 1e-12 ? d.z : 1e-12));
    int stack[64]; int sp = 0;
    stack[sp++] = 0;
    while (sp > 0) {
        int ni = stack[--sp];
        if (!boxHit(ni, o, inv, h.t)) continue;
        ivec4 m = nodes[ni].meta;
        if (m.z > 0) {
            for (int i = m.y; i < m.y + m.z; ++i) {
                int ti = order[i];
                vec3 e1 = tris[ti].e1.xyz, e2 = tris[ti].e2.xyz;
                vec3 pv = cross(d, e2);
                float det = dot(e1, pv);
                if (abs(det) < 1e-12) continue;
                float id = 1.0 / det;
                vec3 tv = o - tris[ti].p0.xyz;
                float u = dot(tv, pv) * id;
                if (u < 0.0 || u > 1.0) continue;
                vec3 qv = cross(tv, e1);
                float v = dot(d, qv) * id;
                if (v < 0.0 || u + v > 1.0) continue;
                float tt = dot(e2, qv) * id;
                if (tt > 1e-4 && tt < h.t) {
                    h.t = tt; h.tri = ti; h.b1 = u; h.b2 = v; h.ground = false; found = true;
                    if (anyHit) return true;
                }
            }
        } else if (sp < 62) {
            stack[sp++] = m.x; stack[sp++] = m.x + 1;
        }
    }
    return found;
}

// Unified intersection interface
bool intersect(vec3 o, vec3 d, RayCone cone, inout Hit h, bool anyHit, float tmax) {
    if (uNumTLASNodes > 0) {
        return intersectTLAS(o, d, cone, h, anyHit, tmax);
    }
    return intersectTriBVH(o, d, h, anyHit, tmax);
}

vec3 env(vec3 d) {
    float u = atan(d.z, d.x) / (2.0 * PI) + 0.5;
    float v = acos(clamp(d.y, -1.0, 1.0)) / PI;
    return texture(uEnv, vec2(u, v)).rgb;
}

// ── procedural looks (the Shaded view's hzHash3 / hzN3 / hzFbm3, hzVNoise / hzGroundAlbedo) ──
float hash3(vec3 p) { p = fract(p * 0.3183099 + 0.1) * 17.0; return fract(p.x * p.y * p.z * (p.x + p.y + p.z)); }
float n3(vec3 x) {
    vec3 i = floor(x), f = fract(x);
    f = f * f * (3.0 - 2.0 * f);
    return mix(mix(mix(hash3(i + vec3(0, 0, 0)), hash3(i + vec3(1, 0, 0)), f.x), mix(hash3(i + vec3(0, 1, 0)), hash3(i + vec3(1, 1, 0)), f.x), f.y),
               mix(mix(hash3(i + vec3(0, 0, 1)), hash3(i + vec3(1, 0, 1)), f.x), mix(hash3(i + vec3(0, 1, 1)), hash3(i + vec3(1, 1, 1)), f.x), f.y), f.z);
}
float fbm3(vec3 p) { return 0.5 * n3(p) + 0.25 * n3(p * 2.03) + 0.125 * n3(p * 4.01) + 0.0625 * n3(p * 8.07); }
float hash2(float x, float y) { return fract(sin(x * 127.1 + y * 311.7) * 43758.5453); }
float vnoise(float x, float y) {
    float ix = floor(x), iy = floor(y), fx = x - ix, fy = y - iy;
    float ux = fx * fx * (3.0 - 2.0 * fx), uy = fy * fy * (3.0 - 2.0 * fy);
    float a = hash2(ix, iy), b = hash2(ix + 1.0, iy), c = hash2(ix, iy + 1.0), d = hash2(ix + 1.0, iy + 1.0);
    return (a + (b - a) * ux) + ((c + (d - c) * ux) - (a + (b - a) * ux)) * uy;
}
// layers finer than a pixel at this distance fade to their average (fp ~ metres per pixel, grazing), so a moving
// view's first passes don't sparkle with aliased noise
float band(float x, float z, float f, float fp) { return mix(0.5, vnoise(x * f, z * f), 1.0 - smoothstep(0.3, 1.0, fp * f)); }
vec3 groundAlbedo(vec3 base, float x, float z, float dist) {
    float fp = max(dist * 0.004, 1e-5);
    float n = 0.5 * band(x, z, 0.08, fp) + 0.3 * band(x, z, 0.35, fp) + 0.2 * band(x, z, 1.7, fp);
    float fine = band(x, z, 9.0, fp);
    float k = (0.72 + 0.45 * n) * (0.94 + 0.12 * fine);
    return base * (k * k);
}

// ── surfaces + BSDF ──
struct Surf { vec3 N, Ng, base; float metal, rough; vec3 emit; float trans, ior; bool frontFace; float sheen, lustre, micro, sss, coat, coatRough, aniso, alpha, clip; };

float alphaAt(int mi, float u, float v) {
    float a = mats[mi].ex2.x;
    ivec4 tx = mats[mi].tex;
    if (mats[mi].ex1.w < 0.5 || tx.z <= 0 || tx.w <= 0) return a;
    u -= floor(u); v -= floor(v);
    int x = min(tx.z - 1, int(u * float(tx.z))), y = min(tx.w - 1, int(v * float(tx.w)));
    return a * float((texels[tx.y + y * tx.z + x] >> 24) & 255u) / 255.0;
}

// Aureon USR extras of material mi onto the surface
void applyAureon(inout Surf s, int mi, vec3 p, float u, float v) {
    s.sheen = mats[mi].ex0.x; s.lustre = mats[mi].ex0.y; s.micro = mats[mi].ex0.z; s.sss = mats[mi].ex0.w;
    s.coat = mats[mi].ex1.x; s.coatRough = mats[mi].ex1.y; s.aniso = mats[mi].ex1.z;
    s.clip = mats[mi].ex2.y; s.alpha = s.clip > 0.0 ? alphaAt(mi, u, v) : 1.0;
    if (s.micro > 0.0) {
        vec3 q = p * 83.0;
        vec3 g = vec3(hash3(q) - 0.5, hash3(q + vec3(17.3, 3.1, 9.7)) - 0.5, hash3(q + vec3(5.9, 41.7, 23.3)) - 0.5);
        s.N = normalize(s.N + g * (s.micro * 0.35));
        s.rough = s.rough + (1.0 - s.rough) * s.micro * 0.15;
    }
}

vec3 baseAt(int mi, float u, float v) {
    vec3 base = mats[mi].baseMetal.rgb;
    ivec4 tx = mats[mi].tex;
    if (tx.z <= 0 || tx.w <= 0) return base;
    u -= floor(u); v -= floor(v);
    int x = min(tx.z - 1, int(u * float(tx.z))), y = min(tx.w - 1, int(v * float(tx.w)));
    uint p = texels[tx.y + y * tx.z + x];
    vec3 c = vec3(float(p & 255u), float((p >> 8) & 255u), float((p >> 16) & 255u)) / 255.0;
    return base * vec3(srgb2lin(c.r), srgb2lin(c.g), srgb2lin(c.b));
}

Surf surfaceAt(Hit h, vec3 p, vec3 d) {
    Surf s;
    s.sheen = 0.0; s.lustre = 0.5; s.micro = 0.0; s.sss = 0.0; s.coat = 0.0; s.coatRough = 0.1; s.aniso = 0.0; s.alpha = 1.0; s.clip = 0.0;
    if (h.ground) {
        s.N = s.Ng = vec3(0, 1, 0);
        s.base = groundAlbedo(uGroundAlb, p.x, p.z, h.t); s.metal = 0.0; s.rough = 0.85; s.emit = vec3(0);
        s.trans = 0.0; s.ior = 1.0; s.frontFace = true;
        return s;
    }

    if (h.instance >= 0) {
        InstGpu inst = instances[h.instance];
        ClusterGpu cl = clusters[h.cluster];
        uint triData = clusterTris[cl.offsets.y + uint(h.tri)];
        uint vi0 = triData & 0xFFu, vi1 = (triData >> 8u) & 0xFFu, vi2 = (triData >> 16u) & 0xFFu;
        int mi = int((triData >> 24u) & 0xFFu);

        uvec4 cv0 = clusterVerts[cl.offsets.x + vi0];
        uvec4 cv1 = clusterVerts[cl.offsets.x + vi1];
        uvec4 cv2 = clusterVerts[cl.offsets.x + vi2];

        vec3 p0 = dequantizePos(cv0.x & 0xFFFFu, (cv0.x >> 16u) & 0xFFFFu, cv0.y & 0xFFFFu, cl.bmin_lodErr.xyz, cl.bmax_parErr.xyz);
        vec3 p1 = dequantizePos(cv1.x & 0xFFFFu, (cv1.x >> 16u) & 0xFFFFu, cv1.y & 0xFFFFu, cl.bmin_lodErr.xyz, cl.bmax_parErr.xyz);
        vec3 p2 = dequantizePos(cv2.x & 0xFFFFu, (cv2.x >> 16u) & 0xFFFFu, cv2.y & 0xFFFFu, cl.bmin_lodErr.xyz, cl.bmax_parErr.xyz);

        vec3 objNg = normalize(cross(p1 - p0, p2 - p0));

        vec3 n0 = decodeOctNormal(signExtend16(cv0.y >> 16u), signExtend16(cv0.z & 0xFFFFu));
        vec3 n1 = decodeOctNormal(signExtend16(cv1.y >> 16u), signExtend16(cv1.z & 0xFFFFu));
        vec3 n2 = decodeOctNormal(signExtend16(cv2.y >> 16u), signExtend16(cv2.z & 0xFFFFu));

        float w0 = 1.0 - h.b1 - h.b2;
        vec3 objN = normalize(n0 * w0 + n1 * h.b1 + n2 * h.b2);

        mat3 normM = mat3(transpose(inst.invM));
        s.Ng = normalize(normM * objNg);
        s.N  = normalize(normM * objN);

        // CompressedVertex bytes: qpos 0-5, octNormal 6-9, uv (2 x half) 10-13, pad 14-15
        vec2 uv0 = unpackHalf2x16((cv0.z >> 16u) | (cv0.w << 16u));
        vec2 uv1 = unpackHalf2x16((cv1.z >> 16u) | (cv1.w << 16u));
        vec2 uv2 = unpackHalf2x16((cv2.z >> 16u) | (cv2.w << 16u));
        vec2 uv  = uv0 * w0 + uv1 * h.b1 + uv2 * h.b2;

        s.base = baseAt(mi, uv.x, uv.y);
        s.metal = mats[mi].baseMetal.a;
        s.rough = mats[mi].emitRough.a;
        s.emit = mats[mi].emitRough.rgb;
        s.trans = mats[mi].transIor.x; s.ior = mats[mi].transIor.y;
        applyAureon(s, mi, p, uv.x, uv.y);
        if (mats[mi].tex.x != 0) {
            float mb = fbm3(p * 3.0), g = fbm3(p * 24.0);
            float k = 0.8 + 0.32 * mb + 0.14 * (g - 0.5);
            s.base *= k * k;
            s.rough = clamp(0.42 + 0.38 * mb + 0.2 * (g - 0.5), 0.18, 0.95);
        }
        s.frontFace = true;
        if (dot(s.Ng, d) > 0.0) { s.Ng = -s.Ng; s.N = -s.N; s.frontFace = false; }
        if (dot(s.N, s.Ng) < 0.0) s.N = s.Ng;
        return s;
    }

    Tri t = tris[h.tri];
    float w0 = 1.0 - h.b1 - h.b2;
    s.Ng = normalize(cross(t.e1.xyz, t.e2.xyz));
    s.N = normalize(t.n0.xyz * w0 + t.n1.xyz * h.b1 + t.n2.xyz * h.b2);
    int mi = int(t.uv2m.z);
    float u = t.uv01.x * w0 + t.uv01.z * h.b1 + t.uv2m.x * h.b2, v = t.uv01.y * w0 + t.uv01.w * h.b1 + t.uv2m.y * h.b2;
    s.base = baseAt(mi, u, v); s.metal = mats[mi].baseMetal.a; s.rough = mats[mi].emitRough.a; s.emit = mats[mi].emitRough.rgb;
    s.trans = mats[mi].transIor.x; s.ior = mats[mi].transIor.y;
    applyAureon(s, mi, p, u, v);
    if (mats[mi].tex.x != 0) {
        float mb = fbm3(p * 3.0), g = fbm3(p * 24.0);
        float k = 0.8 + 0.32 * mb + 0.14 * (g - 0.5);
        s.base *= k * k;
        s.rough = clamp(0.42 + 0.38 * mb + 0.2 * (g - 0.5), 0.18, 0.95);
    }
    s.frontFace = true;
    if (dot(s.Ng, d) > 0.0) { s.Ng = -s.Ng; s.N = -s.N; s.frontFace = false; }
    if (dot(s.N, s.Ng) < 0.0) s.N = s.Ng;
    return s;
}
)GLSL";

static const char* kTraceKernel_3 = R"GLSL(
float G1(float ndv, float a2) { return 2.0 * ndv / (ndv + sqrt(a2 + (1.0 - a2) * ndv * ndv)); }
vec3 fresnelF0(Surf s) { return s.base * s.metal + vec3(0.08 * s.lustre * (1.0 - s.metal)); }
float coatProb(Surf s) { return min(0.35, s.coat * 0.35); }

float specProb(Surf s, vec3 wo) {
    vec3 F0 = fresnelF0(s);
    float ndv = max(dot(s.N, wo), 1e-4);
    return clamp(lum(F0 + (vec3(1) - F0) * pow(1.0 - ndv, 5.0)) * (1.0 + s.metal), 0.15, 0.9);
}

vec3 evalBSDF(Surf s, vec3 wo, vec3 wi, out float pdf, float ps) {
    float ndl = dot(s.N, wi), ndv = max(dot(s.N, wo), 1e-4);
    pdf = 0.0;
    if (ndl <= 0.0) return vec3(0);
    float a = max(s.rough * s.rough, 0.0025), a2 = a * a;
    vec3 h = normalize(wo + wi);
    float ndh = max(dot(s.N, h), 0.0), vdh = max(dot(wo, h), 1e-4);
    float D;
    if (s.aniso > 0.001) {
        vec3 T, B; basis(s.N, T, B);
        float ax = max(a * (1.0 + s.aniso), 0.0025), ay = max(a * (1.0 - s.aniso), 0.0025);
        float th = dot(h, T) / ax, bh = dot(h, B) / ay, q = th * th + bh * bh + ndh * ndh;
        D = 1.0 / (PI * ax * ay * q * q);
        a2 = ax * ay;
    } else {
        float dd = ndh * ndh * (a2 - 1.0) + 1.0;
        D = a2 / (PI * dd * dd);
    }
    vec3 F0 = fresnelF0(s);
    float fw = pow(1.0 - vdh, 5.0);
    vec3 F = F0 + (vec3(1) - F0) * fw;
    float G = G1(ndv, a2) * G1(ndl, a2);
    vec3 spec = F * (D * G / (4.0 * ndv * ndl));
    vec3 diff = (vec3(1) - F) * s.base * ((1.0 - s.metal) / PI);
    if (s.sheen > 0.0) diff += (vec3(0.5) + s.base * 0.5) * (s.sheen * pow(1.0 - ndv, 4.0) * (1.0 - s.metal * 0.5) / PI);
    if (s.sss > 0.0) diff += s.base * (s.sss * (1.0 - s.metal) * max((ndl + 0.6) / 1.6 - ndl, 0.0) * 0.5 / PI);
    pdf = ps * (G1(ndv, a2) * D / (4.0 * ndv)) + (1.0 - ps) * (ndl / PI);
    vec3 res = diff + spec;
    if (s.coat > 0.0) {
        float ac = max(s.coatRough * s.coatRough, 0.0025), c2 = ac * ac;
        float dc = ndh * ndh * (c2 - 1.0) + 1.0, Dc = c2 / (PI * dc * dc);
        float Fc = 0.04 + 0.96 * fw, Fv = 0.04 + 0.96 * pow(1.0 - ndv, 5.0);
        float Gc = G1(ndv, c2) * G1(ndl, c2), pc = coatProb(s);
        res = res * (1.0 - s.coat * Fv) + vec3(s.coat * Fc * Dc * Gc / (4.0 * ndv * ndl));
        pdf = (1.0 - pc) * pdf + pc * (G1(ndv, c2) * Dc / (4.0 * ndv));
    }
    return res;
}

vec3 sampleGGXVNDF(vec3 wo, vec3 N, float ax, float ay, float u1, float u2) {
    vec3 T, B; basis(N, T, B);
    vec3 v = vec3(dot(wo, T), dot(wo, B), dot(wo, N));
    vec3 vh = normalize(vec3(ax * v.x, ay * v.y, v.z));
    float lensq = vh.x * vh.x + vh.y * vh.y;
    vec3 T1 = lensq > 0.0 ? vec3(-vh.y, vh.x, 0) / sqrt(lensq) : vec3(1, 0, 0);
    vec3 T2 = cross(vh, T1);
    float r = sqrt(u1), phi = 2.0 * PI * u2;
    float t1 = r * cos(phi), t2 = r * sin(phi);
    float sm = 0.5 * (1.0 + vh.z);
    t2 = (1.0 - sm) * sqrt(max(0.0, 1.0 - t1 * t1)) + sm * t2;
    vec3 nh = T1 * t1 + T2 * t2 + vh * sqrt(max(0.0, 1.0 - t1 * t1 - t2 * t2));
    vec3 ne = normalize(vec3(ax * nh.x, ay * nh.y, max(1e-6, nh.z)));
    return normalize(T * ne.x + B * ne.y + N * ne.z);
}

vec3 sampleBSDF(Surf s, vec3 wo, float ps, out bool isSpecular, out bool isTrans) {
    isSpecular = false; isTrans = false;
    if (s.trans > 0.0) {
        float etaI = 1.0, etaT = max(1.0, s.ior);
        if (!s.frontFace) { etaI = etaT; etaT = 1.0; }
        float eta = etaI / etaT;
        float cosI = dot(wo, s.N);
        float sin2T = eta * eta * (1.0 - cosI * cosI);
        float R = 1.0;
        if (sin2T < 1.0) {
            float cosT = sqrt(1.0 - sin2T);
            float Rparl = ((etaT * cosI) - (etaI * cosT)) / ((etaT * cosI) + (etaI * cosT));
            float Rperp = ((etaI * cosI) - (etaT * cosT)) / ((etaI * cosI) + (etaT * cosT));
            R = (Rparl * Rparl + Rperp * Rperp) / 2.0;
        }
        float pTrans = (1.0 - R) * s.trans * (1.0 - s.metal);
        if (rnd() < pTrans) {
            isTrans = true;
            return refract(-wo, s.N, eta);
        }
    }
    if (s.coat > 0.0 && rnd() < coatProb(s)) {
        isSpecular = true;
        float ac = max(s.coatRough * s.coatRough, 0.0025);
        float u1 = rnd(), u2 = rnd();
        vec3 hm = sampleGGXVNDF(wo, s.N, ac, ac, u1, u2);
        return normalize(hm * (2.0 * dot(wo, hm)) - wo);
    }
    if (rnd() < ps) {
        isSpecular = true;
        float a = max(s.rough * s.rough, 0.0025);
        float ax = s.aniso > 0.001 ? max(a * (1.0 + s.aniso), 0.0025) : a, ay = s.aniso > 0.001 ? max(a * (1.0 - s.aniso), 0.0025) : a;
        float u1 = rnd(), u2 = rnd();
        vec3 hm = sampleGGXVNDF(wo, s.N, ax, ay, u1, u2);
        return normalize(hm * (2.0 * dot(wo, hm)) - wo);
    }
    isSpecular = false;
    float u1 = rnd(), u2 = rnd();
    vec3 t, b; basis(s.N, t, b);
    float r = sqrt(u1), ph = 2.0 * PI * u2;
    return normalize(t * (r * cos(ph)) + b * (r * sin(ph)) + s.N * sqrt(max(0.0, 1.0 - r * r)));
}

// ── direct light ──
vec3 directLight(Surf s, vec3 wo, vec3 po, float ps, RayCone cone) {
    vec3 L = vec3(0);
    if (lum(uSunCol) > 0.0) {
        vec3 st, sb; basis(uSunDir, st, sb);
        float cosT = 1.0 - rnd() * (1.0 - uSunCos), sinT = sqrt(max(0.0, 1.0 - cosT * cosT)), ph = 2.0 * PI * rnd();
        vec3 wi = normalize(st * (sinT * cos(ph)) + sb * (sinT * sin(ph)) + uSunDir * cosT);
        if (dot(wi, s.Ng) > 0.0) {
            float pdf;
            vec3 f = evalBSDF(s, wo, wi, pdf, ps);
            Hit sh;
            RayCone shadowCone;
            shadowCone.width = cone.width;
            shadowCone.spread = max(cone.spread, (1.0 - uSunCos) * 0.5);
            if (maxc(f) > 0.0 && !intersect(po, wi, shadowCone, sh, true, 1e30)) L += f * uSunCol * max(dot(s.N, wi), 0.0);
        }
    }
    for (int i = 0; i < uNumLights; ++i) {
        int type = int(lights[i].posType.w);
        vec3 wi; float att, dist = 1e30;
        if (type == 3) { wi = -lights[i].dirCosO.xyz; att = 1.0; }
        else {
            float u1 = rnd(), u2 = rnd();
            float z = 1.0 - 2.0 * u1, rr = sqrt(max(0.0, 1.0 - z * z)), ph = 2.0 * PI * u2;
            float rad = lights[i].radius.x;
            vec3 lp = lights[i].posType.xyz + vec3(rr * cos(ph), rr * sin(ph), z) * rad;
            vec3 dv = lp - po;
            float d2 = dot(dv, dv);
            dist = sqrt(d2);
            wi = dv / max(dist, 1e-6);
            att = 1.0 / max(d2, rad * rad + 1e-4);
            if (type == 2) {
                float cd = dot(-wi, lights[i].dirCosO.xyz);
                float cosO = lights[i].dirCosO.w, cosI = lights[i].colCosI.w;
                float t = clamp((cd - cosO) / max(cosI - cosO, 1e-4), 0.0, 1.0);
                att *= t * t * (3.0 - 2.0 * t);
            }
        }
        if (att <= 0.0 || dot(wi, s.Ng) <= 0.0) continue;
        float pdf;
        vec3 f = evalBSDF(s, wo, wi, pdf, ps);
        if (maxc(f) <= 0.0) continue;
        Hit sh;
        RayCone shadowCone;
        shadowCone.width = cone.width;
        shadowCone.spread = max(cone.spread, (lights[i].radius.x / max(dist, 1e-3)) * 0.5);
        if (!intersect(po, wi, shadowCone, sh, true, dist * 0.999)) L += f * lights[i].colCosI.rgb * (max(dot(s.N, wi), 0.0) * att);
    }
    return L;
}

// ── integrator ──
vec3 trace(vec3 o, vec3 d, RayCone cone, out float cover) {
    vec3 L = vec3(0), T = vec3(1);
    int clipSkips = 0;
    cover = 0.0;
    for (int bounce = 0; bounce <= uMaxBounces; ++bounce) {
        Hit h;
        bool hit = intersect(o, d, cone, h, false, 1e30);
        
        if (uFogDensity > 0.0) {
            float dist = hit ? h.t : 1e30;
            float t = -log(max(rnd(), 1e-6)) / max(uFogDensity, 1e-4);
            if (t < dist) {
                if (bounce == 0) cover = 1.0;
                vec3 p = o + d * t;
                T *= uFogColor;
                
                // direct light in volume (isotropic phase = 1 / 4pi)
                for (int i = 0; i < uNumLights; ++i) {
                    vec3 wi; float dl;
                    if (lights[i].posType.w == 3.0) { wi = lights[i].dirCosO.xyz; dl = 1e30; }
                    else { wi = lights[i].posType.xyz - p; dl = length(wi); wi /= dl; }
                    Hit sh;
                    RayCone shadowCone;
                    shadowCone.width = cone.width + t * cone.spread;
                    shadowCone.spread = max(cone.spread, (lights[i].radius.x / max(dl, 1e-3)) * 0.5);
                    if (!intersect(p, wi, shadowCone, sh, true, dl * 0.999)) {
                        L += T * lights[i].colCosI.rgb * (1.0 / (4.0 * PI));
                    }
                }
                
                // isotropic scatter
                float z = 2.0 * rnd() - 1.0, rad = sqrt(max(1.0 - z * z, 0.0)), ph = 2.0 * PI * rnd();
                o = p; d = vec3(rad * cos(ph), rad * sin(ph), z);
                cone.width += t * cone.spread;
                cone.spread += 0.5;
                continue;
            }
        }

        if (bounce == 0) cover = hit ? 1.0 : 0.0;
        if (!hit) {
            vec3 e = env(d);
            if (bounce == 0 && dot(d, uSunDir) > uSunCos) e += uSunCol * 40.0;
            L += T * e;
            break;
        }

        // Primary ray LOD debug false coloring
        if (bounce == 0 && uDebugLOD != 0 && !h.ground) {
            const vec3 lodColors[6] = vec3[6](
                vec3(0.1, 0.9, 0.2),  // Level 0: Green
                vec3(0.9, 0.8, 0.1),  // Level 1: Yellow
                vec3(1.0, 0.5, 0.05), // Level 2: Orange
                vec3(0.9, 0.15, 0.15),// Level 3: Red
                vec3(0.7, 0.1, 0.9),  // Level 4: Purple
                vec3(0.1, 0.7, 0.9)   // Level 5+: Cyan
            );
            int lvl = clamp(h.lodLevel, 0, 5);
            return lodColors[lvl];
        }

        cone.width += h.t * cone.spread;
        vec3 p = o + d * h.t;
        Surf s = surfaceAt(h, p, d);
        if (s.clip > 0.0 && s.alpha < s.clip && clipSkips < 32) { ++clipSkips; o = p + d * 1e-4; --bounce; continue; }   // alpha clip
        L += T * s.emit;
        vec3 wo = -d;
        float ps = specProb(s, wo);
        float offsetEps = max(1e-4, h.lodError * 1.5 + 1e-4);
        vec3 po = p + s.Ng * offsetEps;
        L += T * directLight(s, wo, po, ps, cone);
        if (bounce == uMaxBounces) break;
        bool isSpecular; bool isTrans;
        vec3 wi = sampleBSDF(s, wo, ps, isSpecular, isTrans);
        if (isTrans) {
            po = p - s.Ng * offsetEps;
            T *= s.base;
            o = po; d = wi;
            continue;
        }
        if (dot(wi, s.Ng) <= 0.0) break;
        float pdf;
        vec3 f = evalBSDF(s, wo, wi, pdf, ps);
        if (pdf <= 1e-8 || maxc(f) <= 0.0) break;
        T *= f * (max(dot(s.N, wi), 0.0) / pdf);
        if (isSpecular) {
            float a = max(s.rough * s.rough, 0.0025);
            cone.spread += a * 0.5;
        } else {
            cone.spread += 0.5;
        }
        if (bounce >= 3) {
            float q = min(0.95, maxc(T));
            if (rnd() > q) break;
            T /= q;
        }
        o = po; d = wi;
    }
    float l = lum(L) * uExposure;
    if (l > 30.0) L *= 30.0 / l;
    return L;
}

void main() {
    ivec2 px = ivec2(gl_GlobalInvocationID.xy) + ivec2(0, uRowOffset);
    if (px.x >= uSize.x || px.y >= uSize.y) return;

    if (uPass > 32 && uAdaptThresh > 0.0) {
        vec4 prevC = imageLoad(uAccum, px);
        float lumSum = lum(prevC.rgb);
        float lumSqSum = imageLoad(uVariance, px).r;
        float meanLum = lumSum / float(uPass);
        float var = max(0.0, (lumSqSum / float(uPass)) - (meanLum * meanLum));
        float sem = sqrt(var / float(uPass)) / (meanLum + 1e-4);
        if (sem < uAdaptThresh) {
            vec3 meanColor = prevC.rgb / float(uPass);
            float meanCover = prevC.a / float(uPass);
            imageStore(uAccum, px, prevC + vec4(meanColor, meanCover));
            imageStore(uVariance, px, vec4(lumSqSum + meanLum * meanLum, 0, 0, 0));
            return;
        }
    }

    gState = uint(px.x) * 1973u + uint(px.y) * 9277u + uint(uPass) * 26699u + 1u;
    rnd(); rnd();
    float fx = ((float(px.x) + rnd()) / float(uSize.x)) * 2.0 - 1.0, fy = 1.0 - ((float(px.y) + rnd()) / float(uSize.y)) * 2.0;
    vec3 d = normalize(uCamF + uCamR * (fx * uTanHalf * uAspect) + uCamU * (fy * uTanHalf));
    vec3 o = uEye;
    RayCone cone;
    cone.spread = 2.0 * uTanHalf / float(uSize.y);
    cone.width = 0.0;
    if (uLensRadius > 0.0) {
        vec3 fp = uEye + d * (uFocusDist / max(dot(d, uCamF), 1e-4));
        float r = uLensRadius * sqrt(rnd()), ph = 2.0 * PI * rnd();
        o = uEye + uCamR * (r * cos(ph)) + uCamU * (r * sin(ph));
        d = normalize(fp - o);
        cone.width = uLensRadius;
    }
    float cover;
    vec3 c = trace(o, d, cone, cover);
    if (any(isnan(c)) || any(isinf(c))) c = vec3(0.0);
    vec4 prev = uPass == 0 ? vec4(0) : imageLoad(uAccum, px);
    imageStore(uAccum, px, prev + vec4(c, cover));
    float prevV = uPass == 0 ? 0.0 : imageLoad(uVariance, px).r;
    float l = lum(c);
    imageStore(uVariance, px, vec4(prevV + l * l, 0, 0, 0));
}
)GLSL";

inline std::string GetTraceKernel() {
    return std::string(kTraceKernel_1) + kTraceKernel_2 + kTraceKernel_3;
}

// Average of the accumulation image -> the display image (linear rgb, alpha = coverage).
static const char* kResolveKernel = R"GLSL(#version 430
layout(local_size_x = 8, local_size_y = 8) in;
layout(rgba32f, binding = 0) uniform readonly image2D uAccum;
layout(rgba32f, binding = 1) uniform writeonly image2D uOut;
uniform int uPasses;    // completed full passes
uniform int uCurY;      // rows [0, uCurY) already have one more sample (the pass in progress)
uniform ivec2 uSize;
void main() {
    ivec2 px = ivec2(gl_GlobalInvocationID.xy);
    if (px.x >= uSize.x || px.y >= uSize.y) return;
    // each row is averaged over its own sample count: the pass in progress has only reached row uCurY, and dividing
    // every row by the finished-pass count made the rows above it brighter (a hard horizontal line across the view)
    int n = uPasses + (px.y < uCurY ? 1 : 0);
    imageStore(uOut, px, n > 0 ? imageLoad(uAccum, px) / float(n) : vec4(0));
}
)GLSL";

}  // namespace volcane::gpu
