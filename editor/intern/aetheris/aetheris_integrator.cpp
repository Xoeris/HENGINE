// Aetheris - unidirectional path tracer.
#include "aetheris_integrator.h"

namespace aetheris {

V3 Trace(const Scene& S, V3 o, V3 d, int maxBounces, Rng& rng, float* cover) {
    V3 L{}, T{1, 1, 1};   // radiance so far, path throughput
    int clipSkips = 0;    // surfaces skipped by alpha clip on this path
    for (int bounce = 0; bounce <= maxBounces; ++bounce) {
        Hit h;
        bool hit = Intersect(S, o, d, h);
        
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
                    if (!Intersect(S, p, wi, sh, true, dl * 0.999f)) {
                        L = L + mulv(T, l.col) * (1.0f / (4.0f * kPi));
                    }
                }
                
                // isotropic scatter
                float z = 2.0f * rng.next() - 1.0f;
                float rad = std::sqrt(std::max(1.0f - z * z, 0.0f));
                float ph = 2.0f * kPi * rng.next();
                o = p; d = v3(rad * std::cos(ph), rad * std::sin(ph), z);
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
        V3 p = o + d * h.t;
        Surface s = SurfaceAt(S, h, p, d);
        if (s.clip > 0 && s.alpha < s.clip && clipSkips < 32) {   // alpha clip: the ray passes through
            ++clipSkips; o = p + d * 1e-4f; --bounce;
            continue;
        }
        L = L + mulv(T, s.emit);
        V3 wo = d * -1.0f;
        float ps = SpecularProbability(s, wo);
        V3 po = p + s.Ng * 1e-4f;

        L = L + mulv(T, DirectLight(S, s, wo, po, ps, rng));
        if (bounce == maxBounces) break;

        // continue the path by sampling the BSDF
        bool isTrans = false;
        V3 wi = SampleBSDF(s, wo, ps, rng, isTrans);
        if (isTrans) {
            po = p - s.Ng * 1e-4f;
            T = mulv(T, s.base);
            o = po; d = wi;
            continue;
        }
        if (dot(wi, s.Ng) <= 0) break;
        float pdf;
        V3 f = EvalBSDF(s, wo, wi, pdf, ps);
        if (pdf <= 1e-8f || maxc(f) <= 0) break;
        T = mulv(T, f * (std::max(dot(s.N, wi), 0.0f) / pdf));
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

}  // namespace aetheris
