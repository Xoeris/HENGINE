// Volcane - the path tracing integrator.
#pragma once

#include "volcane_api.h"

#include "volcane_light.h"

namespace volcane {

// Radiance along the ray o + t*d: unidirectional path tracing with next-event estimation at every bounce,
// BSDF importance sampling and Russian roulette after 3 bounces. cover (optional) = 1 if the camera ray hit
// geometry, 0 if it only saw sky (the viewport blends its raster sky there).
// cone = ray footprint for per-ray cluster LOD selection.
VOLCANE_API V3 Trace(const Scene& scene, V3 o, V3 d, int maxBounces, Rng& rng, float* cover = nullptr, RayCone cone = {});

}  // namespace volcane
