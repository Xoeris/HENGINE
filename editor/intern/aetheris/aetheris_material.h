// Aetheris - surfaces and the BSDF (Lambert diffuse + GGX microfacet specular, metallic workflow).
#pragma once

#include "aetheris_api.h"

#include "aetheris_bvh.h"

namespace aetheris {

// Shading point: normals, resolved material values.
struct Surface { V3 N, Ng, base; float metal, rough; V3 emit; float trans, ior; bool frontFace;
                 float sheen = 0, lustre = 0.5f, micro = 0, sss = 0, coat = 0, coatRough = 0.1f, aniso = 0, alpha = 1, clip = 0; };

// The surface at a hit (texture lookup, procedural detail, back-face flip). d = the incoming ray direction.
AETHERIS_API Surface SurfaceAt(const Scene& scene, const Hit& hit, V3 p, V3 d);

// Probability of picking the specular lobe when sampling (from the Fresnel reflectance at this angle).
AETHERIS_API float SpecularProbability(const Surface& s, V3 wo);

// BSDF value for wo -> wi and the combined sampling pdf (ps = specular probability).
AETHERIS_API V3 EvalBSDF(const Surface& s, V3 wo, V3 wi, float& pdf, float ps);

// Samples an incoming direction: GGX visible normals (probability ps) or cosine-weighted diffuse.
AETHERIS_API V3 SampleBSDF(const Surface& s, V3 wo, float ps, Rng& rng, bool& isTrans);

}  // namespace aetheris
