// Aetheris - bounding volume hierarchy (binned SAH) and ray intersection.
#pragma once

#include "aetheris_api.h"

#include "aetheris_scene.h"

namespace aetheris {

struct Hit { float t = 1e30f; int tri = -1; float b1 = 0, b2 = 0; bool ground = false; };

// Builds scene.nodes / scene.order over scene.tris. Call once after filling the triangles.
AETHERIS_API void BuildBVH(Scene& scene);

// Nearest hit along o + t*d (t in (1e-4, tmax)), including the ground plane at y = 0.
// any = true stops at the first hit (shadow rays).
AETHERIS_API bool Intersect(const Scene& scene, V3 o, V3 d, Hit& hit, bool any = false, float tmax = 1e30f);

}  // namespace aetheris
