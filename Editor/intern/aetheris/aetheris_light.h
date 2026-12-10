// Aetheris - lighting: the sky environment and next-event estimation for the sun and scene lights.
#pragma once

#include "aetheris_api.h"

#include "aetheris_material.h"

namespace aetheris {

// Sky radiance along d (bilinear lookup in the lat-long environment map).
AETHERIS_API V3 Environment(const Scene& scene, V3 d);

// Direct light at a shading point from the sun (soft 0.53-degree cone) and every scene light (soft spheres),
// with shadow rays. po = the offset hit point, ps = specular probability for the BSDF pdf.
AETHERIS_API V3 DirectLight(const Scene& scene, const Surface& s, V3 wo, V3 po, float ps, Rng& rng);

}  // namespace aetheris
