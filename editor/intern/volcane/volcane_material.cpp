// Volcane - materials: textures, the Shaded view's procedural looks, and the Lambert + GGX BSDF.
#include "volcane_material.h"

namespace volcane {

// ── textures ──
V3 Material::BaseAt(float u, float v) const {
    if (!tex || texW <= 0 || texH <= 0) return base;
    u -= std::floor(u); v -= std::floor(v);
    int x = std::min(texW - 1, (int)(u * texW)), y = std::min(texH - 1, (int)(v * texH));
    const unsigned char* p = tex->data() + ((size_t)y * texW + x) * 4;
    return mulv(base, v3(srgb2lin(p[0] / 255.0f), srgb2lin(p[1] / 255.0f), srgb2lin(p[2] / 255.0f)));
}

// ── procedural looks ──
// The Shaded view's shader noise (kLitGLSL: hzHash3 / hzN3 / hzFbm3, hzVNoise / hzGroundAlbedo), so Rendered
// matches it: patchy ground, and mottled albedo / varying roughness on plain-colour objects.
static float Fract(float x) { return x - std::floor(x); }
static float Hash3(V3 p) {
    p = v3(Fract(p.x * 0.3183099f + 0.1f) * 17.0f, Fract(p.y * 0.3183099f + 0.1f) * 17.0f, Fract(p.z * 0.3183099f + 0.1f) * 17.0f);
    return Fract(p.x * p.y * p.z * (p.x + p.y + p.z));
}
static float N3(V3 x) {
    V3 i = v3(std::floor(x.x), std::floor(x.y), std::floor(x.z)), f = x - i;
    f = v3(f.x * f.x * (3 - 2 * f.x), f.y * f.y * (3 - 2 * f.y), f.z * f.z * (3 - 2 * f.z));
    auto H = [&](float a, float b, float c) { return Hash3(i + v3(a, b, c)); };
    auto L = [](float a, float b, float t) { return a + (b - a) * t; };
    return L(L(L(H(0, 0, 0), H(1, 0, 0), f.x), L(H(0, 1, 0), H(1, 1, 0), f.x), f.y),
             L(L(H(0, 0, 1), H(1, 0, 1), f.x), L(H(0, 1, 1), H(1, 1, 1), f.x), f.y), f.z);
}
static float Fbm3(V3 p) { return 0.5f * N3(p) + 0.25f * N3(p * 2.03f) + 0.125f * N3(p * 4.01f) + 0.0625f * N3(p * 8.07f); }
static float Hash2(float x, float y) { return Fract(std::sin(x * 127.1f + y * 311.7f) * 43758.5453f); }
static float VNoise(float x, float y) {
    float ix = std::floor(x), iy = std::floor(y), fx = x - ix, fy = y - iy;
    float ux = fx * fx * (3 - 2 * fx), uy = fy * fy * (3 - 2 * fy);
    float a = Hash2(ix, iy), b = Hash2(ix + 1, iy), c = Hash2(ix, iy + 1), d = Hash2(ix + 1, iy + 1);
    return (a + (b - a) * ux) + ((c + (d - c) * ux) - (a + (b - a) * ux)) * uy;
}
// layers finer than a pixel at this distance fade to their average (no aliased sparkle while the view moves)
static float Band(float x, float z, float f, float fp) {
    float t = std::clamp((fp * f - 0.3f) / 0.7f, 0.0f, 1.0f);
    return 0.5f + (VNoise(x * f, z * f) - 0.5f) * (1.0f - t * t * (3.0f - 2.0f * t));
}
static V3 GroundAlbedo(V3 base, float x, float z, float dist) {
    float fp = std::max(dist * 0.004f, 1e-5f);
    float n = 0.5f * Band(x, z, 0.08f, fp) + 0.3f * Band(x, z, 0.35f, fp) + 0.2f * Band(x, z, 1.7f, fp);
    float fine = Band(x, z, 9.0f, fp);
    // the raster applies this to the sRGB colour; in linear that's roughly the square of the factor
    float k = (0.72f + 0.45f * n) * (0.94f + 0.12f * fine);
    return base * (k * k);
}

float Material::AlphaAt(float u, float v) const {
    if (!alphaTex || !tex || texW <= 0 || texH <= 0) return alpha;
    u -= std::floor(u); v -= std::floor(v);
    int x = std::min(texW - 1, (int)(u * texW)), y = std::min(texH - 1, (int)(v * texH));
    return alpha * (tex->data()[((size_t)y * texW + x) * 4 + 3] / 255.0f);
}

// Aureon USR extras of a material onto the surface (after its normal / roughness are set).
static void ApplyAureon(Surface& s, const Material& m, V3 p, float u, float v) {
    s.sheen = m.sheen; s.lustre = m.lustre; s.micro = m.micro; s.sss = m.sss; s.coat = m.coat; s.coatRough = m.coatRough; s.aniso = m.aniso;
    s.clip = m.clip; s.alpha = m.clip > 0 ? m.AlphaAt(u, v) : 1.0f;
    if (m.micro > 0) {
        V3 q = p * 83.0f;
        V3 g = v3(Hash3(q) - 0.5f, Hash3(q + v3(17.3f, 3.1f, 9.7f)) - 0.5f, Hash3(q + v3(5.9f, 41.7f, 23.3f)) - 0.5f);
        s.N = norm(s.N + g * (m.micro * 0.35f));
        s.rough = s.rough + (1 - s.rough) * m.micro * 0.15f;
    }
}

Surface SurfaceAt(const Scene& S, const Hit& h, V3 p, V3 d) {
    Surface s;
    if (h.ground) {
        s.N = s.Ng = v3(0, 1, 0);
        s.base = GroundAlbedo(S.groundAlb, p.x, p.z, h.t); s.metal = 0; s.rough = 0.85f; s.emit = V3{};
        return s;
    }
    // Cluster mesh instance hit (Phase 2, 3 & 4)
    if (h.instance >= 0 && h.instance < (int)S.tlas.instances.size()) {
        const ClusterInstance& inst = S.tlas.instances[h.instance];
        if (inst.mesh && !inst.mesh->compressed.clusters.empty() && h.tri >= 0 && h.tri < (int)inst.mesh->compressed.tris.size()) {
            const CompressedClusterMesh& ccm = inst.mesh->compressed;
            const CompressedTri& ct = ccm.tris[h.tri];
            int ci = (h.cluster >= 0 && h.cluster < (int)ccm.clusters.size()) ? h.cluster : 0;
            const CompressedCluster& cl = ccm.clusters[ci];

            const CompressedVertex& v0 = ccm.verts[cl.vertOffset + ct.v[0]];
            const CompressedVertex& v1 = ccm.verts[cl.vertOffset + ct.v[1]];
            const CompressedVertex& v2 = ccm.verts[cl.vertOffset + ct.v[2]];

            V3 p0 = DequantizePosition(v0.qpos, cl.bmin, cl.bmax);
            V3 p1 = DequantizePosition(v1.qpos, cl.bmin, cl.bmax);
            V3 p2 = DequantizePosition(v2.qpos, cl.bmin, cl.bmax);

            V3 n0 = DecodeOctahedralNormal(v0.octNormal[0], v0.octNormal[1]);
            V3 n1 = DecodeOctahedralNormal(v1.octNormal[0], v1.octNormal[1]);
            V3 n2 = DecodeOctahedralNormal(v2.octNormal[0], v2.octNormal[1]);

            float w0 = 1.0f - h.b1 - h.b2;
            V3 nObj = norm(n0 * w0 + n1 * h.b1 + n2 * h.b2);
            V3 ngObj = norm(cross(p1 - p0, p2 - p0));

            s.N = TransformNormal(inst.invMatrix, nObj);
            s.Ng = TransformNormal(inst.invMatrix, ngObj);

            float u = HalfToFloat(v0.uv[0]) * w0 + HalfToFloat(v1.uv[0]) * h.b1 + HalfToFloat(v2.uv[0]) * h.b2;
            float v = HalfToFloat(v0.uv[1]) * w0 + HalfToFloat(v1.uv[1]) * h.b1 + HalfToFloat(v2.uv[1]) * h.b2;

            int matIdx = ct.mat;
            if (matIdx >= 0 && matIdx < (int)S.mats.size()) {
                const Material& m = S.mats[matIdx];
                s.base = m.BaseAt(u, v);
                s.metal = m.metal;
                s.rough = m.rough;
                s.emit = m.emit;
                ApplyAureon(s, m, p, u, v);
                if (m.detail) {
                    float mb = Fbm3(p * 3.0f), g = Fbm3(p * 24.0f);
                    float k = 0.8f + 0.32f * mb + 0.14f * (g - 0.5f);
                    s.base = s.base * (k * k);
                    s.rough = std::clamp(0.42f + 0.38f * mb + 0.2f * (g - 0.5f), 0.18f, 0.95f);
                }
            } else {
                s.base = v3(0.8f, 0.8f, 0.8f);
                s.metal = 0; s.rough = 0.5f; s.emit = V3{};
            }

            if (dot(s.Ng, d) > 0) { s.Ng = s.Ng * -1.0f; s.N = s.N * -1.0f; }
            if (dot(s.N, s.Ng) < 0) s.N = s.Ng;
            return s;
        } else if (inst.mesh && h.tri >= 0 && h.tri < (int)inst.mesh->tris.size()) {
            const ClusterMesh& cm = *inst.mesh;
            const ClusterTri& ct = cm.tris[h.tri];
            const ClusterVertex& v0 = cm.verts[ct.v[0]];
            const ClusterVertex& v1 = cm.verts[ct.v[1]];
            const ClusterVertex& v2 = cm.verts[ct.v[2]];
            float w0 = 1.0f - h.b1 - h.b2;

            V3 nObj = norm(v0.nrm * w0 + v1.nrm * h.b1 + v2.nrm * h.b2);
            V3 ngObj = norm(cross(v1.pos - v0.pos, v2.pos - v0.pos));

            s.N = TransformNormal(inst.invMatrix, nObj);
            s.Ng = TransformNormal(inst.invMatrix, ngObj);

            float u = v0.uv[0] * w0 + v1.uv[0] * h.b1 + v2.uv[0] * h.b2;
            float v = v0.uv[1] * w0 + v1.uv[1] * h.b1 + v2.uv[1] * h.b2;

            int matIdx = ct.mat;
            if (matIdx >= 0 && matIdx < (int)S.mats.size()) {
                const Material& m = S.mats[matIdx];
                s.base = m.BaseAt(u, v);
                s.metal = m.metal;
                s.rough = m.rough;
                s.emit = m.emit;
                if (m.detail) {
                    float mb = Fbm3(p * 3.0f), g = Fbm3(p * 24.0f);
                    float k = 0.8f + 0.32f * mb + 0.14f * (g - 0.5f);
                    s.base = s.base * (k * k);
                    s.rough = std::clamp(0.42f + 0.38f * mb + 0.2f * (g - 0.5f), 0.18f, 0.95f);
                }
            } else {
                s.base = v3(0.8f, 0.8f, 0.8f);
                s.metal = 0; s.rough = 0.5f; s.emit = V3{};
            }

            if (dot(s.Ng, d) > 0) { s.Ng = s.Ng * -1.0f; s.N = s.N * -1.0f; }
            if (dot(s.N, s.Ng) < 0) s.N = s.Ng;
            return s;
        }
    }
    // Scene::tris hit (Phase 0 fallback)
    if (h.tri >= 0 && h.tri < (int)S.tris.size()) {
        const Tri& t = S.tris[h.tri];
        float w0 = 1 - h.b1 - h.b2;
        s.Ng = norm(cross(t.e1, t.e2));
        s.N = norm(t.n0 * w0 + t.n1 * h.b1 + t.n2 * h.b2);
        const Material& m = S.mats[t.mat];
        float u = t.uv[0] * w0 + t.uv[2] * h.b1 + t.uv[4] * h.b2, v = t.uv[1] * w0 + t.uv[3] * h.b1 + t.uv[5] * h.b2;
        s.base = m.BaseAt(u, v); s.metal = m.metal; s.rough = m.rough; s.emit = m.emit;
        ApplyAureon(s, m, p, u, v);
        if (m.detail) {   // hzSurface: broad blotches + fine grain, in world space
            float mb = Fbm3(p * 3.0f), g = Fbm3(p * 24.0f);
            float k = 0.8f + 0.32f * mb + 0.14f * (g - 0.5f);
            s.base = s.base * (k * k);
            s.rough = std::clamp(0.42f + 0.38f * mb + 0.2f * (g - 0.5f), 0.18f, 0.95f);
        }
        if (dot(s.Ng, d) > 0) { s.Ng = s.Ng * -1.0f; s.N = s.N * -1.0f; }   // back face
        if (dot(s.N, s.Ng) < 0) s.N = s.Ng;
        return s;
    }
    return s;
}

// ── BSDF ──
static float G1(float ndv, float a2) { return 2 * ndv / (ndv + std::sqrt(a2 + (1 - a2) * ndv * ndv)); }

static V3 FresnelF0(const Surface& s) { return s.base * s.metal + v3(1, 1, 1) * (0.08f * s.lustre * (1 - s.metal)); }
static float CoatProbability(const Surface& s) { return std::min(0.35f, s.coat * 0.35f); }

float SpecularProbability(const Surface& s, V3 wo) {
    V3 F0 = FresnelF0(s);
    float ndv = std::max(dot(s.N, wo), 1e-4f);
    return std::clamp(lum(F0 + (v3(1, 1, 1) - F0) * std::pow(1 - ndv, 5.0f)) * (1 + s.metal), 0.15f, 0.9f);
}

V3 EvalBSDF(const Surface& s, V3 wo, V3 wi, float& pdf, float ps) {
    float ndl = dot(s.N, wi), ndv = std::max(dot(s.N, wo), 1e-4f);
    pdf = 0;
    if (ndl <= 0) return V3{};
    float a = std::max(s.rough * s.rough, 0.0025f), a2 = a * a;
    V3 h = norm(wo + wi);
    float ndh = std::max(dot(s.N, h), 0.0f), vdh = std::max(dot(wo, h), 1e-4f);
    float D;
    if (s.aniso > 0.001f) {   // GGX stretched along the surface tangent
        V3 T, B; Basis(s.N, T, B);
        float ax = std::max(a * (1 + s.aniso), 0.0025f), ay = std::max(a * (1 - s.aniso), 0.0025f);
        float th = dot(h, T) / ax, bh = dot(h, B) / ay, q = th * th + bh * bh + ndh * ndh;
        D = 1.0f / (kPi * ax * ay * q * q);
        a2 = ax * ay;
    } else {
        float dd = ndh * ndh * (a2 - 1) + 1;
        D = a2 / (kPi * dd * dd);
    }
    V3 F0 = FresnelF0(s);
    float fw = std::pow(1 - vdh, 5.0f);
    V3 F = F0 + (v3(1, 1, 1) - F0) * fw;
    float G = G1(ndv, a2) * G1(ndl, a2);
    V3 spec = F * (D * G / (4 * ndv * ndl));
    V3 diff = mulv(v3(1, 1, 1) - F, s.base) * ((1 - s.metal) / kPi);
    if (s.sheen > 0) diff = diff + (v3(1, 1, 1) * 0.5f + s.base * 0.5f) * (s.sheen * std::pow(1 - ndv, 4.0f) * (1 - s.metal * 0.5f) / kPi);
    if (s.sss > 0) diff = diff + s.base * (s.sss * (1 - s.metal) * std::max((ndl + 0.6f) / 1.6f - ndl, 0.0f) * 0.5f / kPi);
    float pdfSpec = G1(ndv, a2) * D / (4 * ndv);
    float pdfDiff = ndl / kPi;
    pdf = ps * pdfSpec + (1 - ps) * pdfDiff;
    V3 res = diff + spec;
    if (s.coat > 0) {   // clearcoat: a glossy 4% layer over everything; it takes its own share of the samples
        float ac = std::max(s.coatRough * s.coatRough, 0.0025f), c2 = ac * ac;
        float dc = ndh * ndh * (c2 - 1) + 1, Dc = c2 / (kPi * dc * dc);
        float Fc = 0.04f + 0.96f * fw, Fv = 0.04f + 0.96f * std::pow(1 - ndv, 5.0f);
        float Gc = G1(ndv, c2) * G1(ndl, c2), pc = CoatProbability(s);
        res = res * (1 - s.coat * Fv) + v3(1, 1, 1) * (s.coat * Fc * Dc * Gc / (4 * ndv * ndl));
        pdf = (1 - pc) * pdf + pc * (G1(ndv, c2) * Dc / (4 * ndv));
    }
    return res;
}

// Heitz 2018: sample the visible normal distribution
static V3 SampleGGXVNDF(V3 wo, V3 N, float ax, float ay, float u1, float u2) {
    V3 T, B; Basis(N, T, B);
    V3 v = v3(dot(wo, T), dot(wo, B), dot(wo, N));
    V3 vh = norm(v3(ax * v.x, ay * v.y, v.z));
    float lensq = vh.x * vh.x + vh.y * vh.y;
    V3 T1 = lensq > 0 ? v3(-vh.y, vh.x, 0) * (1 / std::sqrt(lensq)) : v3(1, 0, 0);
    V3 T2 = cross(vh, T1);
    float r = std::sqrt(u1), phi = 2 * kPi * u2;
    float t1 = r * std::cos(phi), t2 = r * std::sin(phi);
    float s = 0.5f * (1 + vh.z);
    t2 = (1 - s) * std::sqrt(std::max(0.0f, 1 - t1 * t1)) + s * t2;
    V3 nh = T1 * t1 + T2 * t2 + vh * std::sqrt(std::max(0.0f, 1 - t1 * t1 - t2 * t2));
    V3 ne = norm(v3(ax * nh.x, ay * nh.y, std::max(1e-6f, nh.z)));
    return norm(T * ne.x + B * ne.y + N * ne.z);
}

V3 SampleBSDF(const Surface& s, V3 wo, float ps, Rng& rng, bool* isSpecular) {
    if (s.coat > 0 && rng.next() < CoatProbability(s)) {
        if (isSpecular) *isSpecular = true;
        float ac = std::max(s.coatRough * s.coatRough, 0.0025f);
        float u1 = rng.next(), u2 = rng.next();
        V3 hm = SampleGGXVNDF(wo, s.N, ac, ac, u1, u2);
        return norm(hm * (2 * dot(wo, hm)) - wo);
    }
    if (rng.next() < ps) {
        if (isSpecular) *isSpecular = true;
        float a = std::max(s.rough * s.rough, 0.0025f);
        float ax = s.aniso > 0.001f ? std::max(a * (1 + s.aniso), 0.0025f) : a, ay = s.aniso > 0.001f ? std::max(a * (1 - s.aniso), 0.0025f) : a;
        float u1 = rng.next(), u2 = rng.next();
        V3 hm = SampleGGXVNDF(wo, s.N, ax, ay, u1, u2);
        return norm(hm * (2 * dot(wo, hm)) - wo);
    }
    if (isSpecular) *isSpecular = false;
    float u1 = rng.next(), u2 = rng.next();
    return SampleCosine(s.N, u1, u2);
}

}  // namespace volcane
