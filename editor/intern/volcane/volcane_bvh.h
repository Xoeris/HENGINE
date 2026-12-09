// Volcane - bounding volume hierarchy (binned SAH) over triangles (Phase 0) and over cluster
// DAG nodes (Phase 2), plus LOD-aware ray intersection (IntersectLOD).
//
// Phase 0 / kept unchanged for small meshes and Aetheris parity:
//   BuildBVH / Intersect  triangle BVH, infinite ground plane, shadow / primary rays.
//
// Phase 2 additions:
//   RayCone              {width, spread} — describes the footprint of a ray for LOD selection.
//   BuildClusterBVH      builds ClusterMesh::clusterBVH (spatial BVH over all cluster nodes).
//   IntersectLOD         traverses the cluster BVH, applies DAG-cut LOD rule per leaf.
//   BuildTLAS            builds a TLAS::nodes BVH over all ClusterInstances.
//   IntersectTLAS        two-level traversal: TLAS -> per-instance BLAS (clusterBVH).
//
//   Hit::tri in IntersectLOD/IntersectTLAS context is an index into ClusterMesh::tris
//   (not Scene::tris). Use cm.tris[hit.tri].origTri to get the Scene::tris index for
//   level-0 clusters. For coarser clusters, origTri == -1; use cm.tris[hit.tri].mat
//   for material lookup directly.
#pragma once

#include "volcane_api.h"

#include "volcane_cluster.h"
#include "volcane_scene.h"

namespace volcane {

// ---------------------------------------------------------------------------
// Phase 2 — ray cone (declared early for Intersect)
// ---------------------------------------------------------------------------

/// Ray cone for per-ray LOD selection.
///   width  = half-width of the cone at the ray origin (0 for a pinhole camera ray).
///   spread = additional width per unit of ray distance (tangent of the half-angle).
/// Camera primary rays: spread = 2 * tanHalf / imageHeight, width = 0.
/// After a diffuse bounce: spread += large roughness term (Phase 3).
/// With {width=0, spread=0}: IntersectLOD always selects the finest level (LOD disabled).
struct RayCone { float width = 0, spread = 0; };

// ---------------------------------------------------------------------------
// Phase 0 / Phase 2+3 — Hit & Scene Intersection
// ---------------------------------------------------------------------------

struct Hit {
    float t = 1e30f;
    int tri = -1;        // Scene::tris index or ClusterMesh::tris index
    float b1 = 0, b2 = 0;
    bool ground = false;
    int instance = -1;   // TLAS instance index (-1 if ground or Scene::tris BVH)
    int cluster = -1;    // Cluster index in ClusterMesh (-1 if not cluster hit)
    int lodLevel = 0;    // DAG level of the selected cluster
    float lodError = 0;  // Geometric error of the selected cluster
};

/// Builds scene.nodes / scene.order over scene.tris. Call once after filling the triangles.
VOLCANE_API void BuildBVH(Scene& scene);

/// Nearest hit along o + t*d (t in (1e-4, tmax)), including the ground plane at y = 0.
/// any = true stops at the first hit (shadow rays).
/// If scene.tlas has instances, uses IntersectTLAS with cone LOD; otherwise uses triangle BVH.
VOLCANE_API bool Intersect(const Scene& scene, V3 o, V3 d, Hit& hit, bool any = false, float tmax = 1e30f, const RayCone& cone = {});
VOLCANE_API bool Intersect(const Scene& scene, V3 o, V3 d, const RayCone& cone, Hit& hit, bool any = false, float tmax = 1e30f);

/// Transform normal vector by inverse affine matrix transpose (handles non-uniform scaling).
VOLCANE_API V3 TransformNormal(const float invMatrix[16], V3 n);

// ---------------------------------------------------------------------------
// Phase 2 — cluster BVH & LOD traversal
// ---------------------------------------------------------------------------

/// Build ClusterMesh::clusterBVH — a binned-SAH spatial BVH over all clusters (all levels).
/// Call once after BuildClusterDAG.  Idempotent (safe to call again after modification).
VOLCANE_API void BuildClusterBVH(ClusterMesh& cm);

/// LOD-aware intersection against a single ClusterMesh (object space).
/// Applies the DAG-cut rule at every leaf:
///   threshold = (cone.width + hit_candidate_t * cone.spread) * kLod
///   select cluster if  lodError <= threshold < parentError
/// With cone = {0,0}: threshold == 0, only level-0 clusters (lodError==0) pass.
/// hit.tri is an index into cm.tris (not Scene::tris).
/// hit.b1, hit.b2 are barycentric coordinates for normal interpolation.
VOLCANE_API bool IntersectLOD(const ClusterMesh& cm, V3 o, V3 d, const RayCone& cone,
                  Hit& hit, bool any = false, float tmax = 1e30f, float kLod = 0.5f);

// ---------------------------------------------------------------------------
// Phase 2 — two-level BVH (TLAS over instances, BLAS = ClusterMesh::clusterBVH)
// ---------------------------------------------------------------------------

/// Pre-compute invMatrix for each ClusterInstance and build the TLAS BVH nodes.
/// Also derives worldBounds from the mesh's cluster bounds + the instance transform.
VOLCANE_API void BuildTLAS(TLAS& tlas);

/// Nearest LOD-aware hit across all instances in the TLAS.
/// Transforms the ray into each instance's object space before calling IntersectLOD.
/// hit.tri is an index into the *hit instance's* ClusterMesh::tris.
/// Returns false if no geometry or ground is hit.
VOLCANE_API bool IntersectTLAS(const TLAS& tlas, V3 o, V3 d, const RayCone& cone,
                   Hit& hit, int& hitInstance,
                   bool any = false, float tmax = 1e30f, float kLod = 0.5f);

// ---------------------------------------------------------------------------
// Phase 4 — compressed cluster intersection & 4-wide compact BVH traversal
// ---------------------------------------------------------------------------

/// Brute-force Moller-Trumbore intersection over the quantized triangles of a compressed cluster.
/// Vertices are dequantized on-the-fly from ccm.verts relative to cl.bmin/bmax.
/// hit.tri is set to the global index in ccm.tris.
VOLCANE_API bool IntersectCompressedCluster(const CompressedClusterMesh& ccm, int clusterIdx,
                                V3 o, V3 d, Hit& h, bool any);

/// LOD-aware intersection against a CompressedClusterMesh using its 4-wide compact BVH.
/// Tests up to 4 quantized child bounding boxes simultaneously at each inner node.
VOLCANE_API bool IntersectLOD(const CompressedClusterMesh& ccm, V3 o, V3 d, const RayCone& cone,
                  Hit& hit, bool any = false, float tmax = 1e30f, float kLod = 0.5f);

}  // namespace volcane
