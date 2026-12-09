// Aetheris - the path tracing integrator.
#pragma once

#include "aetheris_api.h"

#include "aetheris_light.h"

namespace aetheris {

// Radiance along the ray o + t*d: unidirectional path tracing with next-event estimation at every bounce,
// BSDF importance sampling and Russian roulette after 3 bounces. cover (optional) = 1 if the camera ray hit
// geometry, 0 if it only saw sky (the viewport blends its raster sky there).
AETHERIS_API V3 Trace(const Scene& scene, V3 o, V3 d, int maxBounces, Rng& rng, float* cover = nullptr);

}  // namespace aetheris
