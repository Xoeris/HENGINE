// Volcane - sky environment lookup and direct lighting (sun + point / spot / sun / area lights).
#include "volcane_light.h"

namespace volcane {

V3 Environment(const Scene& S, V3 d) {
    if (S.env.empty()) return V3{};
    float u = std::atan2(d.z, d.x) / (2 * kPi) + 0.5f;
    float v = std::acos(std::clamp(d.y, -1.0f, 1.0f)) / kPi;
    float fx = u * S.envW - 0.5f, fy = v * S.envH - 0.5f;
    int x0 = (int)std::floor(fx), y0 = (int)std::floor(fy);
    float tx = fx - x0, ty = fy - y0;
    auto at = [&](int x, int y) {
        x = ((x % S.envW) + S.envW) % S.envW; y = std::clamp(y, 0, S.envH - 1);
        return S.env[(size_t)y * S.envW + x];
    };
    V3 a = at(x0, y0) * (1 - tx) + at(x0 + 1, y0) * tx, b = at(x0, y0 + 1) * (1 - tx) + at(x0 + 1, y0 + 1) * tx;
    return a * (1 - ty) + b * ty;
}

// The sun: a random direction inside its disc, so shadows are soft like the real sun's.
static V3 SunLight(const Scene& S, const Surface& s, V3 wo, V3 po, float ps, Rng& rng, const RayCone& cone) {
    if (lum(S.sunCol) <= 0) return V3{};
    V3 st, sb; Basis(S.sunDir, st, sb);
    float cosT = 1 - rng.next() * (1 - S.sunCos), sinT = std::sqrt(std::max(0.0f, 1 - cosT * cosT)), ph = 2 * kPi * rng.next();
    V3 wi = norm(st * (sinT * std::cos(ph)) + sb * (sinT * std::sin(ph)) + S.sunDir * cosT);
    if (dot(wi, s.Ng) <= 0) return V3{};
    float pdf;
    V3 f = EvalBSDF(s, wo, wi, pdf, ps);
    if (maxc(f) <= 0) return V3{};
    Hit sh;
    RayCone shadowCone;
    shadowCone.width = cone.width;
    shadowCone.spread = 0.0046f;  // ~0.265 degree sun angular radius
    if (Intersect(S, po, wi, shadowCone, sh, true)) return V3{};
    return mulv(f, S.sunCol) * std::max(dot(s.N, wi), 0.0f);
}

// One scene light: a random point on its sphere (soft shadows), spot cone falloff, inverse-square distance.
static V3 SceneLight(const Scene& S, const Light& Lt, const Surface& s, V3 wo, V3 po, float ps, Rng& rng, const RayCone& cone) {
    V3 wi; float att, dist = 1e30f;
    if (Lt.type == Light::Sun) { wi = Lt.dir * -1.0f; att = 1; }
    else {
        float u1 = rng.next(), u2 = rng.next();
        V3 lp = Lt.pos + SampleSphere(u1, u2) * Lt.radius;
        V3 dv = lp - po;
        float d2 = dot(dv, dv);
        dist = std::sqrt(d2);
        wi = dv * (1 / std::max(dist, 1e-6f));
        att = 1 / std::max(d2, Lt.radius * Lt.radius + 1e-4f);
        if (Lt.type == Light::Spot) {
            float cd = dot(wi * -1.0f, Lt.dir);
            float t = std::clamp((cd - Lt.cosO) / std::max(Lt.cosI - Lt.cosO, 1e-4f), 0.0f, 1.0f);
            att *= t * t * (3 - 2 * t);
        }
    }
    if (att <= 0 || dot(wi, s.Ng) <= 0) return V3{};
    float pdf;
    V3 f = EvalBSDF(s, wo, wi, pdf, ps);
    if (maxc(f) <= 0) return V3{};
    Hit sh;
    RayCone shadowCone;
    shadowCone.width = cone.width;
    shadowCone.spread = (Lt.radius > 0 && dist > 1e-4f) ? (Lt.radius / dist) : 0.0f;
    if (Intersect(S, po, wi, shadowCone, sh, true, dist * 0.999f)) return V3{};
    return mulv(f, Lt.col) * (std::max(dot(s.N, wi), 0.0f) * att);
}

V3 DirectLight(const Scene& S, const Surface& s, V3 wo, V3 po, float ps, Rng& rng, const RayCone& cone) {
    V3 L = SunLight(S, s, wo, po, ps, rng, cone);
    for (const auto& Lt : S.lights) L = L + SceneLight(S, Lt, s, wo, po, ps, rng, cone);
    return L;
}

}  // namespace volcane
