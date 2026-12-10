// Aetheris - GPU path tracing kernel (OpenGL 4.3 compute shader). A line-for-line port of the CPU integrator
// (aetheris_bvh / aetheris_material / aetheris_light / aetheris_integrator) so both devices render the same image.
// One invocation = one sample of one pixel; each dispatch adds a pass to the accumulation image.
#pragma once

namespace aetheris::gpu {

static const char* kTraceKernel = R"GLSL(#version 430
layout(local_size_x = 8, local_size_y = 8) in;

layout(rgba32f, binding = 0) uniform image2D uAccum;   // rgb = radiance sum, a = coverage sum
layout(r32f, binding = 1) uniform image2D uVariance;   // sum of luminance squared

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

uniform sampler2D uEnv;                                        // lat-long sky radiance
uniform vec3 uSunDir, uSunCol, uGroundAlb;
uniform int uGroundOn;   // 0: no ground plane
uniform float uSunCos, uExposure, uAdaptThresh;
uniform float uFogDensity;
uniform vec3 uFogColor;
uniform vec3 uEye, uCamR, uCamU, uCamF;
uniform float uTanHalf, uAspect, uLensRadius, uFocusDist;
uniform int uNumLights, uNumNodes, uPass, uMaxBounces, uRowOffset;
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

// ── intersection ──
struct Hit { float t; int tri; float b1, b2; bool ground; };

bool boxHit(int ni, vec3 o, vec3 inv, float tmax) {
    vec3 t1 = (nodes[ni].bmin.xyz - o) * inv, t2 = (nodes[ni].bmax.xyz - o) * inv;
    vec3 lo = min(t1, t2), hi = max(t1, t2);
    float tmin = max(lo.x, max(lo.y, lo.z)), tmx = min(hi.x, min(hi.y, hi.z));
    return tmx >= max(tmin, 0.0) && tmin < tmax;
}

bool intersect(vec3 o, vec3 d, inout Hit h, bool anyHit, float tmax) {
    h.t = tmax; h.tri = -1; h.ground = false;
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
    s.sheen = mats[mi].ex0.x; s.lustre = mats[mi].ex0.y; s.micro = mats[mi].ex0.z; s.sss = mats[mi].ex0.w;
    s.coat = mats[mi].ex1.x; s.coatRough = mats[mi].ex1.y; s.aniso = mats[mi].ex1.z;
    s.clip = mats[mi].ex2.y; s.alpha = s.clip > 0.0 ? alphaAt(mi, u, v) : 1.0;
    if (s.micro > 0.0) {
        vec3 q = p * 83.0;
        vec3 g = vec3(hash3(q) - 0.5, hash3(q + vec3(17.3, 3.1, 9.7)) - 0.5, hash3(q + vec3(5.9, 41.7, 23.3)) - 0.5);
        s.N = normalize(s.N + g * (s.micro * 0.35));
        s.rough = s.rough + (1.0 - s.rough) * s.micro * 0.15;
    }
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
)GLSL" R"GLSL(    vec3 diff = (vec3(1) - F) * s.base * ((1.0 - s.metal) / PI);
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

vec3 sampleBSDF(Surf s, vec3 wo, float ps, out bool isTrans) {
    isTrans = false;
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
        float ac = max(s.coatRough * s.coatRough, 0.0025);
        float u1 = rnd(), u2 = rnd();
        vec3 hm = sampleGGXVNDF(wo, s.N, ac, ac, u1, u2);
        return normalize(hm * (2.0 * dot(wo, hm)) - wo);
    }
    if (rnd() < ps) {
        float a = max(s.rough * s.rough, 0.0025);
        float ax = s.aniso > 0.001 ? max(a * (1.0 + s.aniso), 0.0025) : a, ay = s.aniso > 0.001 ? max(a * (1.0 - s.aniso), 0.0025) : a;
        float u1 = rnd(), u2 = rnd();
        vec3 hm = sampleGGXVNDF(wo, s.N, ax, ay, u1, u2);
        return normalize(hm * (2.0 * dot(wo, hm)) - wo);
    }
    float u1 = rnd(), u2 = rnd();
    vec3 t, b; basis(s.N, t, b);
    float r = sqrt(u1), ph = 2.0 * PI * u2;
    return normalize(t * (r * cos(ph)) + b * (r * sin(ph)) + s.N * sqrt(max(0.0, 1.0 - r * r)));
}

// ── direct light ──
vec3 directLight(Surf s, vec3 wo, vec3 po, float ps) {
    vec3 L = vec3(0);
    if (lum(uSunCol) > 0.0) {
        vec3 st, sb; basis(uSunDir, st, sb);
        float cosT = 1.0 - rnd() * (1.0 - uSunCos), sinT = sqrt(max(0.0, 1.0 - cosT * cosT)), ph = 2.0 * PI * rnd();
        vec3 wi = normalize(st * (sinT * cos(ph)) + sb * (sinT * sin(ph)) + uSunDir * cosT);
        if (dot(wi, s.Ng) > 0.0) {
            float pdf;
            vec3 f = evalBSDF(s, wo, wi, pdf, ps);
            Hit sh;
            if (maxc(f) > 0.0 && !intersect(po, wi, sh, true, 1e30)) L += f * uSunCol * max(dot(s.N, wi), 0.0);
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
        if (!intersect(po, wi, sh, true, dist * 0.999)) L += f * lights[i].colCosI.rgb * (max(dot(s.N, wi), 0.0) * att);
    }
    return L;
}

// ── integrator ──
bool gNoSunDisc = false;   // realtime: the sun is already lit by next-event estimation, so an indirect ray must not add its disc again (fireflies)
vec3 trace(vec3 o, vec3 d, out float cover) {
    vec3 L = vec3(0), T = vec3(1);
    cover = 0.0;
    int clipSkips = 0;
    for (int bounce = 0; bounce <= uMaxBounces; ++bounce) {
        Hit h;
        bool hit = intersect(o, d, h, false, 1e30);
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
                    if (!intersect(p, wi, sh, true, dl * 0.999)) {
                        L += T * lights[i].colCosI.rgb * (1.0 / (4.0 * PI));
                    }
                }
                
                // isotropic scatter
                float z = 2.0 * rnd() - 1.0, rad = sqrt(max(1.0 - z * z, 0.0)), ph = 2.0 * PI * rnd();
                o = p; d = vec3(rad * cos(ph), rad * sin(ph), z);
                continue;
            }
        }

        if (bounce == 0) cover = hit ? 1.0 : 0.0;
        if (!hit) {
            vec3 e = env(d);
            if (bounce == 0 && !gNoSunDisc && dot(d, uSunDir) > uSunCos) e += uSunCol * 40.0;
            L += T * e;
            break;
        }
        vec3 p = o + d * h.t;
        Surf s = surfaceAt(h, p, d);
        if (s.clip > 0.0 && s.alpha < s.clip && clipSkips < 32) { ++clipSkips; o = p + d * 1e-4; --bounce; continue; }   // alpha clip
        L += T * s.emit;
        vec3 wo = -d;
        float ps = specProb(s, wo);
        vec3 po = p + s.Ng * 1e-4;
        L += T * directLight(s, wo, po, ps);
        if (bounce == uMaxBounces) break;
        bool isTrans = false;
        vec3 wi = sampleBSDF(s, wo, ps, isTrans);
        if (isTrans) {
            po = p - s.Ng * 1e-4;
            T *= s.base;
            o = po; d = wi;
            continue;
        }
        if (dot(wi, s.Ng) <= 0.0) break;
        float pdf;
        vec3 f = evalBSDF(s, wo, wi, pdf, ps);
        if (pdf <= 1e-8 || maxc(f) <= 0.0) break;
        T *= f * (max(dot(s.N, wi), 0.0) / pdf);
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
    if (uLensRadius > 0.0) {
        vec3 fp = uEye + d * (uFocusDist / max(dot(d, uCamF), 1e-4));
        float r = uLensRadius * sqrt(rnd()), ph = 2.0 * PI * rnd();
        o = uEye + uCamR * (r * cos(ph)) + uCamU * (r * sin(ph));
        d = normalize(fp - o);
    }
    float cover;
    vec3 c = trace(o, d, cover);
    if (any(isnan(c)) || any(isinf(c))) c = vec3(0.0);
    vec4 prev = uPass == 0 ? vec4(0) : imageLoad(uAccum, px);
    imageStore(uAccum, px, prev + vec4(c, cover));
    float prevV = uPass == 0 ? 0.0 : imageLoad(uVariance, px).r;
    float l = lum(c);
    imageStore(uVariance, px, vec4(prevV + l * l, 0, 0, 0));
}
)GLSL";

// Realtime tracing (stage S2): replaces kTraceKernel's main() (the host appends this to everything before it).
// Primary visibility comes from the raster G-buffer; per frame only a tile of the pixels shoots one sample (sun + lights next-event and
// one indirect bounce), the rest reuse the reprojected history. Lighting is stored demodulated (divided by albedo) so textures stay
// sharp; the result is albedo * lighting. Specular / emissive materials are not in the G-buffer yet (stage S7), so they shade as rough dielectric.
static const char* kRealtimeMain = R"GLSL(
uniform sampler2D uGNrm, uGAlb, uGMot, uGDepth, uGId, uHistC, uHistG, uGMat, uGEmi, uGMat2, uGMat3;
layout(rgba32f, binding = 2) uniform writeonly image2D uOutHistC;   // rgb = demodulated lighting, a = history length
layout(rgba32f, binding = 3) uniform writeonly image2D uOutHistG;   // xyz = normal, w = linear depth (0 = sky)
layout(rgba32f, binding = 4) uniform writeonly image2D uDisplay;    // rgb = shaded radiance, a = coverage
uniform float uNear, uFar;
uniform int uTile, uPhase, uHaveHist;

void main() {
    ivec2 px = ivec2(gl_GlobalInvocationID.xy);
    if (px.x >= uSize.x || px.y >= uSize.y) return;
    ivec2 g = ivec2(px.x, uSize.y - 1 - px.y);   // the G-buffer is bottom-up, the display top-down
    vec4 alb = texelFetch(uGAlb, g, 0);
    vec2 uvgl = (vec2(px.x, g.y) + 0.5) / vec2(uSize);
    vec3 rdir = uCamF + uCamR * ((uvgl.x * 2.0 - 1.0) * uTanHalf * uAspect) + uCamU * ((uvgl.y * 2.0 - 1.0) * uTanHalf);
    if (alb.a < 0.5) {
        vec3 d = normalize(rdir);
        vec3 e = env(d);
        if (dot(d, uSunDir) > uSunCos) e += uSunCol * 40.0;
        imageStore(uDisplay, px, vec4(e, 0.0));
        imageStore(uOutHistC, px, vec4(0.0));
        imageStore(uOutHistG, px, vec4(0.0));
        return;
    }
    float z = texelFetch(uGDepth, g, 0).r * 2.0 - 1.0;
    float lin = 2.0 * uNear * uFar / (uFar + uNear - z * (uFar - uNear));
    vec3 p = uEye + rdir * lin;
    vec3 N = normalize(texelFetch(uGNrm, g, 0).xyz);
    int idv = int(texelFetch(uGId, g, 0).r + 0.5);
    vec3 base = alb.rgb;
    vec4 gm = texelFetch(uGMat, g, 0);   // metal, roughness, transmission, ior
    vec4 gm2 = texelFetch(uGMat2, g, 0); // sheen, lustre, micro, sss
    vec4 gm3 = texelFetch(uGMat3, g, 0); // coat, coatRough, aniso, alpha
    vec3 emitR = texelFetch(uGEmi, g, 0).rgb;
    float rough = clamp(gm.g, 0.02, 1.0);
    if (idv == 0) { base = groundAlbedo(uGroundAlb, p.x, p.z, length(p - uEye)); rough = 0.85; gm = vec4(0.0, 0.85, 0.0, 1.45); gm2 = vec4(0.0, 0.5, 0.0, 0.0); gm3 = vec4(0.0, 0.1, 0.0, 1.0); }
    // metal / glass / smooth surfaces: their look depends on the albedo through the reflection, so they trace with the true albedo and
    // keep full radiance (not divided by albedo); diffuse surfaces keep the demodulated path so textures stay sharp
    bool full = gm.r > 0.05 || gm.b > 0.01 || rough < 0.35;

    // reproject last frame's lighting; reject on depth / normal mismatch (disocclusion)
    vec2 prevgl = uvgl - texelFetch(uGMot, g, 0).rg;
    vec2 prevtd = vec2(prevgl.x, 1.0 - prevgl.y);
    vec3 hist = vec3(0.0); float len = 0.0;
    if (uHaveHist != 0 && prevtd.x > 0.0 && prevtd.y > 0.0 && prevtd.x < 1.0 && prevtd.y < 1.0) {
        ivec2 pp = clamp(ivec2(prevtd * vec2(uSize)), ivec2(0), uSize - 1);
        vec4 hg = texelFetch(uHistG, pp, 0);
        if (hg.w > 0.0 && dot(hg.xyz, N) > 0.9 && abs(hg.w - lin) < 0.1 * lin + 0.02) {
            vec4 hc = texture(uHistC, prevtd);
            hist = hc.rgb; len = hc.a;
        }
    }

    vec3 cur = hist;
    bool phaseHit = ((px.x % uTile) + (px.y % uTile) * uTile == uPhase);
    bool doTrace = len < 0.5 || phaseHit;
    if (doTrace) {
        gState = uint(px.x) * 1973u + uint(px.y) * 9277u + uint(uPass) * 26699u + 1u;
        rnd(); rnd();
        Surf s;
        s.N = s.Ng = N; s.base = full ? base : vec3(1.0); s.metal = gm.r; s.rough = rough; s.emit = vec3(0.0);
        s.trans = gm.b; s.ior = max(gm.a, 1.0); s.frontFace = true;
        s.sheen = gm2.x; s.lustre = gm2.y; s.micro = gm2.z; s.sss = gm2.w; s.coat = gm3.x; s.coatRough = gm3.y; s.aniso = gm3.z; s.alpha = gm3.w; s.clip = 0.0;
        if (s.micro > 0.0) {
            vec3 q = p * 83.0;
            vec3 gr = vec3(hash3(q) - 0.5, hash3(q + vec3(17.3, 3.1, 9.7)) - 0.5, hash3(q + vec3(5.9, 41.7, 23.3)) - 0.5);
            s.N = normalize(s.N + gr * (s.micro * 0.35));
            s.rough = s.rough + (1.0 - s.rough) * s.micro * 0.15;
        }
        vec3 wo = normalize(uEye - p);
        float ps = specProb(s, wo);
        vec3 po = p + N * (1e-3 + 2e-4 * lin);
        vec3 L = directLight(s, wo, po, ps);
        bool isT;
        vec3 L2 = vec3(0.0);   // the indirect part, clamped on its own
        vec3 wi = sampleBSDF(s, wo, ps, isT);
        gNoSunDisc = true;
        if (!phaseHit && !full) {
            // a pixel revealed this frame outside its tile slot: direct light plus a cheap sky-ambient estimate (the sky map around the normal),
            // so it is not black until its slot comes round (up to tile x tile frames: that read as black speckle on every shadowed wall);
            // the traced indirect light replaces the estimate on its slot
            vec3 upv = vec3(0.0, 1.0, 0.0);
            L2 = 0.8 * 0.5 * (env(N) + env(normalize(N * 0.35 + upv)));
        } else if (isT) {
            float cv;
            L2 += trace(p - N * (1e-3 + 2e-4 * lin), wi, cv) * s.base;
        } else if (dot(wi, N) > 0.0) {
            float pdf;
            vec3 f = evalBSDF(s, wo, wi, pdf, ps);
            if (pdf > 1e-8) { float cv; L2 += trace(po, wi, cv) * f * (max(dot(N, wi), 0.0) / pdf); }
        }
        gNoSunDisc = false;
        float l2 = lum(L2) * uExposure;
        if (l2 > 6.0) L2 *= 6.0 / l2;   // firefly clamp on the single indirect sample
        L += L2;
        if (any(isnan(L)) || any(isinf(L))) L = vec3(0.0);
        float l = lum(L) * uExposure;
        if (l > 30.0) L *= 30.0 / l;
        float a = len < 0.5 ? 1.0 : max(1.0 / (len + 1.0), 0.06);
        cur = mix(hist, L, a);
        len = min(len + 1.0, 96.0);
    }
    imageStore(uOutHistC, px, vec4(cur, len));
    imageStore(uOutHistG, px, vec4(N, lin));
    imageStore(uDisplay, px, vec4((full ? cur : base * cur) + emitR, 1.0));
}
)GLSL";

// Average of the accumulation image -> the display image (linear rgb, alpha = coverage).
static const char* kResolveKernel = R"GLSL(#version 430
layout(local_size_x = 8, local_size_y = 8) in;
layout(rgba32f, binding = 0) uniform readonly image2D uAccum;
layout(rgba32f, binding = 1) uniform writeonly image2D uOut;
uniform float uInvPasses;
uniform ivec2 uSize;
void main() {
    ivec2 px = ivec2(gl_GlobalInvocationID.xy);
    if (px.x >= uSize.x || px.y >= uSize.y) return;
    imageStore(uOut, px, imageLoad(uAccum, px) * uInvPasses);
}
)GLSL";

}  // namespace aetheris::gpu
