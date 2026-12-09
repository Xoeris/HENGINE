// Volcane - unidirectional path tracer.
#include "volcane_integrator.h"

namespace volcane {

V3 Trace(const Scene& S, V3 o, V3 d, int maxBounces, Rng& rng, float* cover, RayCone cone) {
    V3 L{}, T{1, 1, 1};   // radiance so far, path throughput
    int clipSkips = 0;    // surfaces skipped by alpha clip on this path
    for (int bounce = 0; bounce <= maxBounces; ++bounce) {
        Hit h;
        bool hit = Intersect(S, o, d, h, false, 1e30f, cone);
        
        if (S.fogDensity > 0.0f) {
            float dist = hit ? h.t : 1e30f;
            float t = -std::log(std::max(rng.next(), 1e-6f)) / std::max(S.fogDensity, 1e-4f);
            if (t < dist) {
                if (bounce == 0 && cover) *cover = 1.0f;
                V3 p = o + d * t;
                T = mulv(T, S.fogColor);
                
                // direct light in volume (isotropic phase = 1 / 4pi)
                for (const Light& l : S.lights) {
                    V3 wi; float dl;
                    if (l.type == Light::Sun) { wi = l.dir; dl = 1e30f; }
                    else { wi = l.pos - p; dl = std::sqrt(dot(wi, wi)); wi = wi * (1.0f / dl); }
                    Hit sh;
                    RayCone shadowCone;
                    shadowCone.width = cone.width + t * cone.spread;
                    shadowCone.spread = std::max(cone.spread, (l.radius / std::max(dl, 1e-3f)) * 0.5f);
                    if (!Intersect(S, p, wi, sh, true, dl * 0.999f, shadowCone)) {
                        L = L + mulv(T, l.col) * (1.0f / (4.0f * kPi));
                    }
                }
                
                // isotropic scatter
                float z = 2.0f * rng.next() - 1.0f;
                float rad = std::sqrt(std::max(1.0f - z * z, 0.0f));
                float ph = 2.0f * kPi * rng.next();
                o = p; d = v3(rad * std::cos(ph), rad * std::sin(ph), z);
                cone.width += t * cone.spread;
                cone.spread += 0.5f;
                continue;
            }
        }

        if (bounce == 0 && cover) *cover = hit ? 1.0f : 0.0f;
        if (!hit) {
            V3 e = Environment(S, d);
            if (bounce == 0 && dot(d, S.sunDir) > S.sunCos) e = e + S.sunCol * 40.0f;   // visible sun disk
            L = L + mulv(T, e);
            break;
        }

        // Advance cone width to the hit point
        cone.width += h.t * cone.spread;

        V3 p = o + d * h.t;
        Surface s = SurfaceAt(S, h, p, d);
        if (s.clip > 0 && s.alpha < s.clip && clipSkips < 32) {   // alpha clip: the ray passes through
            ++clipSkips; o = p + d * 1e-4f; --bounce;
            continue;
        }

        // Debug visualization: color by chosen LOD level (Phase 3)
        if (S.debugLOD && h.instance >= 0) {
            static const V3 kLodColors[] = {
                {0.1f, 0.9f, 0.1f},   // L0: green (finest)
                {0.1f, 0.8f, 0.9f},   // L1: cyan
                {0.2f, 0.3f, 1.0f},   // L2: blue
                {0.95f, 0.85f, 0.1f}, // L3: yellow
                {0.9f, 0.1f, 0.8f},   // L4: magenta
                {0.9f, 0.1f, 0.1f}    // L5+: red (coarsest)
            };
            int lvl = std::clamp(h.lodLevel, 0, 5);
            s.emit = kLodColors[lvl];
            s.base = kLodColors[lvl];
            if (bounce == 0) return s.emit;
        }

        L = L + mulv(T, s.emit);
        V3 wo = d * -1.0f;
        float ps = SpecularProbability(s, wo);

        // Guard against light leaks / self-intersection at coarse levels:
        // offset origin by chosen level's error plus epsilon
        float offsetEps = std::max(1e-4f, h.lodError * 1.5f + 1e-4f);
        V3 po = p + s.Ng * offsetEps;

        // Shadow rays inherit the cone footprint at this shading point
        L = L + mulv(T, DirectLight(S, s, wo, po, ps, rng, cone));
        if (bounce == maxBounces) break;

        // continue the path by sampling the BSDF
        bool isSpecular = false;
        V3 wi = SampleBSDF(s, wo, ps, rng, &isSpecular);
        if (dot(wi, s.Ng) <= 0) break;
        float pdf;
        V3 f = EvalBSDF(s, wo, wi, pdf, ps);
        if (pdf <= 1e-8f || maxc(f) <= 0) break;
        T = mulv(T, f * (std::max(dot(s.N, wi), 0.0f) / pdf));

        // Propagate cone spread:
        // Diffuse bounce -> broad scattering (large spread increase)
        // Specular bounce -> roughness-based term (GGX alpha * 0.5)
        if (isSpecular) {
            float alpha = std::max(s.rough * s.rough, 0.0025f);
            cone.spread += alpha * 0.5f;
        } else {
            cone.spread += 0.5f;
        }

        if (bounce >= 3) {   // Russian roulette
            float q = std::min(0.95f, maxc(T));
            if (rng.next() > q) break;
            T = T * (1 / q);
        }
        o = po; d = wi;
    }
    // firefly clamp (in display units)
    float l = lum(L) * S.exposure;
    if (l > 30) L = L * (30 / l);
    return L;
}

}  // namespace volcane
