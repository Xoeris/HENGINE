// Volcane — Nanite-style cluster LOD builder (Phase 1) + cluster BVH data types (Phase 2).
//
// A mesh is partitioned into clusters of <=128 triangles with good spatial locality.
// Adjacent clusters are grouped (4 per group), each group is simplified to ~50% triangles
// with locked boundary edges (quadric error metric collapse), then re-split — repeatedly —
// until a single root cluster remains.  The result is a Cluster DAG: a directed tree where
// every node carries its own geometric error and its parent's error, so a renderer can walk
// the DAG and pick a consistent LOD cut per ray.
//
// Phase 2 adds:
//  - ClusterBVHNode  spatial BVH over cluster DAG nodes (built by BuildClusterBVH)
//  - ClusterInstance transform + per-instance cluster mesh (entity model matrix reference)
//  - TLAS / TLASNode two-level BVH — TLAS over instances, BLAS = per-mesh clusterBVH
//
// All public types live in namespace volcane.
#pragma once

#include "volcane_api.h"

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <string>
#include <vector>

#include "volcane_math.h"

namespace volcane {

// ---------------------------------------------------------------------------
// Phase 1 data types
// ---------------------------------------------------------------------------

/// An axis-aligned bounding box.
struct AABB {
    V3 lo{ 1e30f, 1e30f, 1e30f };
    V3 hi{-1e30f,-1e30f,-1e30f };
    void expand(V3 p) { lo = vmin(lo, p); hi = vmax(hi, p); }
    void expand(const AABB& o) { lo = vmin(lo, o.lo); hi = vmax(hi, o.hi); }
    V3   center() const { return (lo + hi) * 0.5f; }
    float radius() const { return len(hi - lo) * 0.5f; }
    bool  valid() const { return lo.x <= hi.x; }
};

/// A single welded vertex used during cluster building.
struct ClusterVertex {
    V3    pos;
    V3    nrm;
    float uv[2];
};

/// A single triangle in the cluster-builder's working mesh, referencing global vertex indices.
struct ClusterTri {
    int v[3];          // indices into ClusterMesh::verts
    int mat;           // material id (preserved from Scene::Tri)
    int origTri = -1;  // index back into Scene::tris (-1 for simplified / coarser-level tris)
};

/// One cluster: a contiguous range of triangles (in ClusterMesh::tris) plus spatial bounds
/// and the error values needed for per-ray LOD selection.
struct Cluster {
    int  triBegin = 0, triCount = 0;   // range in ClusterMesh::tris
    AABB bounds;
    float bsRadius = 0;                // bounding-sphere radius (for cone-LOD cull)
    float lodError = 0;                // geometric error of this cluster's representation
    float parentError = 1e30f;         // error of the coarser parent cluster (always >= lodError)
    int   groupId = -1;                // which Group this cluster belongs to
    int   level = 0;                   // 0 = finest
    std::vector<int> childClusters;    // indices into ClusterMesh::clusters (finer children)
};

/// A group of (up to 4) adjacent clusters simplified together.
struct ClusterGroup {
    std::vector<int> clusters;         // out.clusters indices of the members
    int simplifiedCluster = -1;        // coarser cluster produced by this group (Phase 2 fills)
};

// ---------------------------------------------------------------------------
// Phase 2 data types — BVH over clusters
// ---------------------------------------------------------------------------

/// A node in the spatial BVH built over ClusterMesh cluster bounds (all levels).
/// Built by BuildClusterBVH (volcane_bvh.cpp), stored in ClusterMesh::clusterBVH.
///
/// Inner nodes accelerate the spatial search; leaves carry a single cluster index.
/// minErr / maxErr let traversal prune entire subtrees:
///   - if threshold > maxErr: all clusters here are finer than needed for this ray cone;
///     a coarser sibling (which is elsewhere in the BVH) will be selected instead => skip.
///   - if threshold < minErr: all clusters here are too coarse; keep descending.
///   (In practice only the per-leaf DAG-cut rule is authoritative; these are fast culls.)
struct ClusterBVHNode {
    V3  bmin, bmax;
    int left       = -1;   // inner: left child index (right = left+1); -1 = leaf
    int clusterIdx = -1;   // leaf only: index into ClusterMesh::clusters
    float minErr   = 0;    // minimum lodError in this subtree
    float maxErr   = 0;    // maximum lodError in this subtree
};

// ---------------------------------------------------------------------------
// Phase 4 data types & compression helpers
// ---------------------------------------------------------------------------

// IEEE 754 float32 <-> float16 (half-precision) conversion for UV coordinates.
inline uint16_t FloatToHalf(float f) {
    uint32_t x;
    std::memcpy(&x, &f, 4);
    uint32_t sign = (x >> 16) & 0x8000;
    int32_t exp = ((x >> 23) & 0xFF) - 127 + 15;
    uint32_t mant = x & 0x7FFFFF;
    if (exp <= 0) {
        if (exp < -10) return (uint16_t)sign;
        mant = (mant | 0x800000) >> (1 - exp);
        return (uint16_t)(sign | (mant >> 13));
    } else if (exp >= 31) {
        return (uint16_t)(sign | 0x7C00 | (mant ? 0x200 : 0));
    }
    return (uint16_t)(sign | (exp << 10) | (mant >> 13));
}

inline float HalfToFloat(uint16_t h) {
    uint32_t sign = (h & 0x8000) << 16;
    int32_t exp = (h >> 10) & 0x1F;
    uint32_t mant = h & 0x3FF;
    uint32_t x;
    if (exp == 0) {
        if (mant == 0) {
            x = sign;
        } else {
            exp = 1;
            while ((mant & 0x400) == 0) { mant <<= 1; exp--; }
            mant &= 0x3FF;
            x = sign | ((exp + 127 - 15) << 23) | (mant << 13);
        }
    } else if (exp == 31) {
        x = sign | 0x7F800000 | (mant << 13);
    } else {
        x = sign | ((exp + 127 - 15) << 23) | (mant << 13);
    }
    float f;
    std::memcpy(&f, &x, 4);
    return f;
}

// Octahedral normal encoding (Oct32: 2x16-bit signed shorts).
inline void EncodeOctahedralNormal(V3 n, int16_t& ox, int16_t& oy) {
    float l1 = std::fabs(n.x) + std::fabs(n.y) + std::fabs(n.z);
    if (l1 < 1e-12f) { ox = 0; oy = 0; return; }
    float px = n.x / l1;
    float py = n.y / l1;
    if (n.z < 0.0f) {
        float tx = (1.0f - std::fabs(py)) * (px >= 0.0f ? 1.0f : -1.0f);
        float ty = (1.0f - std::fabs(px)) * (py >= 0.0f ? 1.0f : -1.0f);
        px = tx; py = ty;
    }
    ox = (int16_t)std::clamp((int)std::round(px * 32767.0f), -32767, 32767);
    oy = (int16_t)std::clamp((int)std::round(py * 32767.0f), -32767, 32767);
}

inline V3 DecodeOctahedralNormal(int16_t ox, int16_t oy) {
    float px = ox * (1.0f / 32767.0f);
    float py = oy * (1.0f / 32767.0f);
    V3 n = v3(px, py, 1.0f - std::fabs(px) - std::fabs(py));
    if (n.z < 0.0f) {
        float tx = (1.0f - std::fabs(n.y)) * (n.x >= 0.0f ? 1.0f : -1.0f);
        float ty = (1.0f - std::fabs(n.x)) * (n.y >= 0.0f ? 1.0f : -1.0f);
        n.x = tx; n.y = ty;
    }
    return norm(n);
}

// Octahedral normal encoding (Oct16: 2x8-bit signed chars).
inline void EncodeOctahedralNormal8(V3 n, int8_t& ox, int8_t& oy) {
    float l1 = std::fabs(n.x) + std::fabs(n.y) + std::fabs(n.z);
    if (l1 < 1e-12f) { ox = 0; oy = 0; return; }
    float px = n.x / l1;
    float py = n.y / l1;
    if (n.z < 0.0f) {
        float tx = (1.0f - std::fabs(py)) * (px >= 0.0f ? 1.0f : -1.0f);
        float ty = (1.0f - std::fabs(px)) * (py >= 0.0f ? 1.0f : -1.0f);
        px = tx; py = ty;
    }
    ox = (int8_t)std::clamp((int)std::round(px * 127.0f), -127, 127);
    oy = (int8_t)std::clamp((int)std::round(py * 127.0f), -127, 127);
}

inline V3 DecodeOctahedralNormal8(int8_t ox, int8_t oy) {
    float px = ox * (1.0f / 127.0f);
    float py = oy * (1.0f / 127.0f);
    V3 n = v3(px, py, 1.0f - std::fabs(px) - std::fabs(py));
    if (n.z < 0.0f) {
        float tx = (1.0f - std::fabs(n.y)) * (n.x >= 0.0f ? 1.0f : -1.0f);
        float ty = (1.0f - std::fabs(n.x)) * (n.y >= 0.0f ? 1.0f : -1.0f);
        n.x = tx; n.y = ty;
    }
    return norm(n);
}

// Quantize vertex position to 16-bit unsigned relative to cluster AABB.
inline void QuantizePosition(V3 p, const AABB& bounds, uint16_t qpos[3]) {
    V3 diag = bounds.hi - bounds.lo;
    float kx = diag.x > 1e-9f ? 65535.0f / diag.x : 0.0f;
    float ky = diag.y > 1e-9f ? 65535.0f / diag.y : 0.0f;
    float kz = diag.z > 1e-9f ? 65535.0f / diag.z : 0.0f;
    qpos[0] = (uint16_t)std::clamp((int)((p.x - bounds.lo.x) * kx + 0.5f), 0, 65535);
    qpos[1] = (uint16_t)std::clamp((int)((p.y - bounds.lo.y) * ky + 0.5f), 0, 65535);
    qpos[2] = (uint16_t)std::clamp((int)((p.z - bounds.lo.z) * kz + 0.5f), 0, 65535);
}

inline V3 DequantizePosition(const uint16_t qpos[3], const AABB& bounds) {
    V3 diag = bounds.hi - bounds.lo;
    return v3(
        bounds.lo.x + (float)qpos[0] * (diag.x / 65535.0f),
        bounds.lo.y + (float)qpos[1] * (diag.y / 65535.0f),
        bounds.lo.z + (float)qpos[2] * (diag.z / 65535.0f)
    );
}

inline V3 DequantizePosition(const uint16_t qpos[3], V3 bmin, V3 bmax) {
    V3 diag = bmax - bmin;
    return v3(
        bmin.x + (float)qpos[0] * (diag.x / 65535.0f),
        bmin.y + (float)qpos[1] * (diag.y / 65535.0f),
        bmin.z + (float)qpos[2] * (diag.z / 65535.0f)
    );
}

/// A compact 16-byte vertex format:
/// - 6 bytes: 16-bit quantized position relative to cluster AABB
/// - 4 bytes: 2x16-bit octahedral normal (Oct32)
/// - 4 bytes: 2x16-bit FP16 UV
/// - 2 bytes: alignment padding (16-byte aligned for GPU std430 SSBOs)
struct CompressedVertex {
    uint16_t qpos[3];       // 6 bytes: quantized position
    int16_t  octNormal[2];  // 4 bytes: octahedral normal
    uint16_t uv[2];         // 4 bytes: FP16 UV
    uint16_t pad = 0;       // 2 bytes: alignment padding
};
static_assert(sizeof(CompressedVertex) == 16, "CompressedVertex must be 16 bytes");

/// A compact 4-byte triangle format:
/// - 3 bytes: local vertex indices within cluster (0..255)
/// - 1 byte: material index
struct CompressedTri {
    uint8_t v[3];           // 3 bytes: local vertex indices
    uint8_t mat = 0;        // 1 byte: material index
};
static_assert(sizeof(CompressedTri) == 4, "CompressedTri must be 4 bytes");

/// A compact 48-byte cluster header (std430 compatible 3x vec4):
struct CompressedCluster {
    V3       bmin;          // 12 bytes: cluster AABB min
    float    lodError = 0;  // 4 bytes: geometric error
    V3       bmax;          // 12 bytes: cluster AABB max
    float    parentError = 1e30f; // 4 bytes: parent cluster error
    uint32_t vertOffset = 0;// 4 bytes: offset into global CompressedClusterMesh::verts
    uint32_t triOffset  = 0;// 4 bytes: offset into global CompressedClusterMesh::tris
    uint16_t vertCount  = 0;// 2 bytes: count of unique local vertices (<=256)
    uint16_t triCount   = 0;// 2 bytes: count of triangles (<=128)
    uint8_t  level      = 0;// 1 byte: DAG level (0 = finest)
    uint8_t  pad[3]     = {};// 3 bytes: padding to 48 bytes
};
static_assert(sizeof(CompressedCluster) == 48, "CompressedCluster must be 48 bytes");

/// Compact 4-wide BVH node with quantized child bounding boxes (80 bytes, std430 5x vec4):
/// Stores up to 4 children with their bounding boxes quantized to 8-bit unsigned char [0..255]
/// relative to the node's parent bounding box [bmin, bmax].
struct CompactBVHNode4 {
    V3       bmin;             // 12 bytes: node AABB min
    V3       bmax;             // 12 bytes: node AABB max
    uint8_t  qlo_x[4];         // 4 bytes: child box min.x [0..255]
    uint8_t  qlo_y[4];         // 4 bytes: child box min.y [0..255]
    uint8_t  qlo_z[4];         // 4 bytes: child box min.z [0..255]
    uint8_t  qhi_x[4];         // 4 bytes: child box max.x [0..255]
    uint8_t  qhi_y[4];         // 4 bytes: child box max.y [0..255]
    uint8_t  qhi_z[4];         // 4 bytes: child box max.z [0..255]
    int32_t  child[4];         // 16 bytes: child node index (>=0) or ~clusterIdx (<0) for leaf
    float    minErr = 0;       // 4 bytes: min lodError in subtree
    float    maxErr = 0;       // 4 bytes: max lodError in subtree
    uint8_t  childCount = 0;   // 1 byte: number of active children (up to 4)
    uint8_t  leafMask = 0;     // 1 byte: bit i is 1 if child[i] is leaf cluster
    uint8_t  pad[6] = {};      // 6 bytes: alignment padding to 80 bytes
};
static_assert(sizeof(CompactBVHNode4) == 80, "CompactBVHNode4 must be 80 bytes");

/// Full compressed representation of a mesh's cluster DAG and BVH.
struct CompressedClusterMesh {
    std::vector<CompressedVertex>  verts;      // 16 bytes each
    std::vector<CompressedTri>     tris;       // 4 bytes each
    std::vector<CompressedCluster> clusters;   // 48 bytes each
    std::vector<CompactBVHNode4>   bvh4;       // 80 bytes each
    int rootNode = -1;

    // Compression statistics
    size_t uncompressedBytes = 0;
    size_t compressedBytes   = 0;
    float  bytesPerTri       = 0.0f;
    float  compressionRatio  = 0.0f;
};

/// The full welded mesh, its DAG, and the cluster-level BVH.
struct ClusterMesh {
    std::vector<ClusterVertex>  verts;
    std::vector<ClusterTri>     tris;       // all tris across all clusters and levels
    std::vector<Cluster>        clusters;
    std::vector<ClusterGroup>   groups;
    int root = -1;                          // coarsest cluster (root of the DAG)

    // Phase 2: spatial BVH over ALL clusters (all levels). Populated by BuildClusterBVH.
    std::vector<ClusterBVHNode> clusterBVH;

    // Phase 4: compact compressed representation (quantized positions, octahedral normals, 16-bit UVs, 8-bit local indices, 4-wide BVH).
    CompressedClusterMesh compressed;
};

// ---------------------------------------------------------------------------
// Phase 2 data types — instances and TLAS
// ---------------------------------------------------------------------------

/// An instance of a ClusterMesh at a given affine transform.
/// matrix[16] is column-major (GL convention): matrix[col*4 + row].
/// The viewport fills matrix from the entity's model matrix; invMatrix is derived.
struct ClusterInstance {
    const ClusterMesh* mesh = nullptr;
    float matrix[16]    = {1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1};  // object->world
    float invMatrix[16] = {1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1};  // world->object
    AABB  worldBounds;   // conservative world-space AABB for the TLAS BVH
};

/// A node in the top-level BVH (TLAS) over ClusterInstances.
struct TLASNode {
    V3  bmin, bmax;
    int left        = -1;   // inner: left child index (right = left+1); -1 = leaf
    int instanceIdx = -1;   // leaf: index into TLAS::instances
};

/// Top-level acceleration structure: BVH over ClusterInstances.
/// Each leaf's BLAS is instance.mesh->clusterBVH.
struct TLAS {
    std::vector<ClusterInstance> instances;
    std::vector<TLASNode>        nodes;
};

// ---------------------------------------------------------------------------
// Input
// ---------------------------------------------------------------------------

/// Input mesh fed to BuildClusterDAG.
struct MeshInput {
    struct Vertex { V3 pos; V3 nrm; float u = 0, v = 0; };
    struct Face   { int v[3]; int mat; int origIdx; };
    std::vector<Vertex> verts;
    std::vector<Face>   faces;
};

// ---------------------------------------------------------------------------
// Phase 1 public API
// ---------------------------------------------------------------------------

/// Build the full cluster DAG from a flat triangle mesh.
VOLCANE_API ClusterMesh BuildClusterDAG(const MeshInput& input,
                            int maxClusterTris = 128,
                            float kSimplify    = 0.5f);

/// Build a MeshInput by welding Scene::tris (hash on quantised position+normal+uv).
VOLCANE_API MeshInput WeldSceneTris(const std::vector<struct Tri>& tris);

/// Weld a triangle-soup MeshInput into shared vertices (same position, normal and UV), dropping faces that
/// become degenerate. Without it no edge is shared and the simplifier can't collapse anything.
VOLCANE_API MeshInput WeldMeshInput(const MeshInput& in);

/// Serialise cm to path.  Returns false on I/O error.
VOLCANE_API bool SaveClusterMesh(const ClusterMesh& cm, const std::string& path);

/// Deserialise from path into cm.  Returns false if file is missing or corrupt.
VOLCANE_API bool LoadClusterMesh(ClusterMesh& cm, const std::string& path);

#ifndef NDEBUG
/// Validate DAG structure (monotonic errors, triangle counts, range validity).
VOLCANE_API bool ValidateClusterMesh(const ClusterMesh& cm);
#endif

// ---------------------------------------------------------------------------
// Phase 4 public API — compression & compact BVH
// ---------------------------------------------------------------------------

/// Compress an uncompressed ClusterMesh into a CompressedClusterMesh.
/// Quantizes positions to 16-bit relative to cluster AABB, encodes normals to
/// Oct32 (2x16-bit), converts UVs to FP16 half-float, re-indexes triangles to
/// 8-bit local indices, and builds a 4-wide compact BVH.
VOLCANE_API void CompressClusterMesh(const ClusterMesh& src, CompressedClusterMesh& dst);
inline void CompressClusterMesh(ClusterMesh& cm) {
    CompressClusterMesh(cm, cm.compressed);
}

/// Build a 4-wide compact BVH over clusters with 8-bit quantized child bounding boxes.
VOLCANE_API void BuildCompactClusterBVH4(const ClusterMesh& src, CompressedClusterMesh& dst);

/// Measure total compressed bytes divided by total triangles.
VOLCANE_API float MeasureBytesPerTri(const CompressedClusterMesh& cm);

/// Serialise compressed cluster mesh to disk (.vcl magic VCL2).
VOLCANE_API bool SaveCompressedClusterMesh(const CompressedClusterMesh& cm, const std::string& path);

/// Deserialise compressed cluster mesh from disk.
VOLCANE_API bool LoadCompressedClusterMesh(CompressedClusterMesh& cm, const std::string& path);

}  // namespace volcane
