// Volcane - the scene a render works on: triangles, materials, lights, sky, camera.
// The host (the HENGINE viewport) fills one of these as a snapshot; a render never touches the live scene.
#pragma once

#include "volcane_api.h"

#include <memory>
#include <vector>

#include "volcane_cluster.h"
#include "volcane_math.h"

namespace volcane {

struct Tri {
    V3 p0, e1, e2;          // first vertex + two edges (world space)
    V3 n0, n1, n2;          // smooth vertex normals
    float uv[6];
    int mat;
};

struct Material {
    V3 base{0.8f, 0.8f, 0.8f};   // linear
    float metal = 0, rough = 0.5f;
    V3 emit{};                   // radiance (linear)
    bool detail = false;         // plain colour: mottled albedo / roughness like the Shaded view
    int texW = 0, texH = 0;
    std::shared_ptr<std::vector<unsigned char>> tex;   // base colour image, RGBA8, rows bottom-up
    float transmission = 0.0f;
    float ior = 1.45f;
    // Aureon USR extras (see aetheris_scene.h): Sheen, Lustre, Microdetail, Subsurface, Clearcoat + Spread, Anisotropy, alpha / Clip
    float sheen = 0, lustre = 0.5f, micro = 0, sss = 0, coat = 0, coatRough = 0.1f, aniso = 0, alpha = 1, clip = 0;
    bool alphaTex = false;

    VOLCANE_API V3 BaseAt(float u, float v) const;   // volcane_material.cpp
    VOLCANE_API float AlphaAt(float u, float v) const;
};

struct Light {
    enum Type { Point = 1, Spot = 2, Sun = 3, Area = 4 };
    V3 pos, dir, col;
    int type;
    float cosO, cosI, radius;    // spot cone (outer / inner cos), soft radius
};

struct BVHNode { V3 bmin, bmax; int left = -1, first = 0, count = 0; };

struct Scene {
    std::vector<Tri> tris;
    std::vector<Material> mats;
    std::vector<int> order;       // BVH leaf order (volcane_bvh.cpp)
    std::vector<BVHNode> nodes;

    TLAS tlas;                    // Nanite-style cluster TLAS (Phase 2 & 3)
    float lodBias = 0.5f;         // kLod factor: larger = coarser LOD, smaller = finer detail
    bool debugLOD = false;        // true = colour clusters by chosen LOD level (debug view)

    V3 sunDir{0, 1, 0}, sunCol{};
    float sunCos = 0.99996f;      // cos of the sun's angular radius (0.265 deg)
    std::vector<Light> lights;    // same units as sunCol

    int envW = 128, envH = 64;
    std::vector<V3> env;          // lat-long sky radiance
    V3 groundAlb{0.3f, 0.28f, 0.25f};   // infinite ground plane at y = 0
    bool ground = true;           // the infinite ground plane at y = 0 exists (the viewport turns it off: the Shaded look has none)
    float exposure = 1;
    float fogDensity = 0.0f;
    V3 fogColor{1.0f, 1.0f, 1.0f};
};

struct Camera {
    V3 eye, r, u, f;
    float tanHalf = 0.4f, aspect = 1;
    float lensRadius = 0, focusDist = 5;   // lensRadius > 0: thin-lens depth of field
};

}  // namespace volcane
