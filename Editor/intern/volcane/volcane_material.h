// Volcane - surfaces and the BSDF (Lambert diffuse + GGX microfacet specular, metallic workflow).
#pragma once

#include "volcane_api.h"

#include "volcane_bvh.h"

namespace volcane {

// Shading point: normals, resolved material values.
struct Surface { V3 N, Ng, base; float metal, rough; V3 emit;
                 float sheen = 0, lustre = 0.5f, micro = 0, sss = 0, coat = 0, coatRough = 0.1f, aniso = 0, alpha = 1, clip = 0; };

// The surface at a hit (texture lookup, procedural detail, back-face flip). d = the incoming ray direction.
VOLCANE_API Surface SurfaceAt(const Scene& scene, const Hit& hit, V3 p, V3 d);

// Probability of picking the specular lobe when sampling (from the Fresnel reflectance at this angle).
VOLCANE_API float SpecularProbability(const Surface& s, V3 wo);

// BSDF value for wo -> wi and the combined sampling pdf (ps = specular probability).
VOLCANE_API V3 EvalBSDF(const Surface& s, V3 wo, V3 wi, float& pdf, float ps);

// Samples an incoming direction: GGX visible normals (probability ps) or cosine-weighted diffuse.
// isSpecular (optional): set to true if specular GGX lobe was chosen, false if diffuse.
VOLCANE_API V3 SampleBSDF(const Surface& s, V3 wo, float ps, Rng& rng, bool* isSpecular = nullptr);

}  // namespace volcane
