// Volcane - GPU device host side: GL loading, kernel compile, scene upload (SSBOs + sky texture), pass dispatch.
// Implements Nanite-style cluster LOD ray cone traversal and virtual geometry streaming.
#include "volcane_gpu.h"

#include <chrono>
#include <cstddef>
#include <cstring>
#include <algorithm>

#include "volcane_gpu_kernel.h"

#ifdef _WIN32
#define AE_APIENTRY __stdcall
#else
#define AE_APIENTRY
#endif

namespace volcane::gpu {

// ── the GL subset the GPU device uses (own loader: volcane doesn't depend on the host's GL headers) ──
using GLenum = unsigned int; using GLuint = unsigned int; using GLint = int; using GLsizei = int;
using GLboolean = unsigned char; using GLbitfield = unsigned int; using GLfloat = float; using GLchar = char;
using GLsizeiptr = std::ptrdiff_t; using GLintptr = std::ptrdiff_t;
using GLuint64 = unsigned long long;

enum : GLenum {
    GL_COMPUTE_SHADER = 0x91B9, GL_SHADER_STORAGE_BUFFER = 0x90D2, GL_STATIC_DRAW = 0x88E4, GL_DYNAMIC_DRAW = 0x88E8,
    GL_COMPILE_STATUS = 0x8B81, GL_LINK_STATUS = 0x8B82, GL_INFO_LOG_LENGTH = 0x8B84,
    GL_TEXTURE_2D = 0x0DE1, GL_RGBA32F = 0x8814, GL_R32F = 0x822E, GL_RGBA = 0x1908, GL_FLOAT = 0x1406,
    GL_READ_WRITE = 0x88BA, GL_READ_ONLY = 0x88B8, GL_WRITE_ONLY = 0x88B9,
    GL_TEXTURE_MIN_FILTER = 0x2801, GL_TEXTURE_MAG_FILTER = 0x2800, GL_TEXTURE_WRAP_S = 0x2802, GL_TEXTURE_WRAP_T = 0x2803,
    GL_LINEAR = 0x2601, GL_NEAREST = 0x2600, GL_REPEAT = 0x2901, GL_CLAMP_TO_EDGE = 0x812F,
    GL_MAJOR_VERSION = 0x821B, GL_MINOR_VERSION = 0x821C, GL_RENDERER = 0x1F01,
    GL_TEXTURE0 = 0x84C0, GL_ACTIVE_TEXTURE = 0x84E0, GL_TEXTURE_BINDING_2D = 0x8069, GL_CURRENT_PROGRAM = 0x8B8D,
    GL_TIME_ELAPSED = 0x88BF, GL_QUERY_RESULT = 0x8866, GL_QUERY_RESULT_AVAILABLE = 0x8867,
};
constexpr GLbitfield GL_ALL_BARRIER_BITS = 0xFFFFFFFFu;
constexpr int kEnvUnit = 7;   // texture unit for the sky, away from the ones the viewport uses

#define AE_GL(X) \
    X(GLuint, glCreateShader, (GLenum)) \
    X(void, glShaderSource, (GLuint, GLsizei, const GLchar* const*, const GLint*)) \
    X(void, glCompileShader, (GLuint)) \
    X(void, glGetShaderiv, (GLuint, GLenum, GLint*)) \
    X(void, glGetShaderInfoLog, (GLuint, GLsizei, GLsizei*, GLchar*)) \
    X(GLuint, glCreateProgram, (void)) \
    X(void, glAttachShader, (GLuint, GLuint)) \
    X(void, glLinkProgram, (GLuint)) \
    X(void, glGetProgramiv, (GLuint, GLenum, GLint*)) \
    X(void, glGetProgramInfoLog, (GLuint, GLsizei, GLsizei*, GLchar*)) \
    X(void, glDeleteShader, (GLuint)) \
    X(void, glUseProgram, (GLuint)) \
    X(GLint, glGetUniformLocation, (GLuint, const GLchar*)) \
    X(void, glUniform1i, (GLint, GLint)) \
    X(void, glUniform2i, (GLint, GLint, GLint)) \
    X(void, glUniform1f, (GLint, GLfloat)) \
    X(void, glUniform3f, (GLint, GLfloat, GLfloat, GLfloat)) \
    X(void, glGenBuffers, (GLsizei, GLuint*)) \
    X(void, glBindBuffer, (GLenum, GLuint)) \
    X(void, glBufferData, (GLenum, GLsizeiptr, const void*, GLenum)) \
    X(void, glBufferSubData, (GLenum, GLintptr, GLsizeiptr, const void*)) \
    X(void, glGetBufferSubData, (GLenum, GLintptr, GLsizeiptr, void*)) \
    X(void, glBindBufferBase, (GLenum, GLuint, GLuint)) \
    X(void, glDeleteBuffers, (GLsizei, const GLuint*)) \
    X(void, glGenQueries, (GLsizei, GLuint*)) \
    X(void, glBeginQuery, (GLenum, GLuint)) \
    X(void, glEndQuery, (GLenum)) \
    X(void, glGetQueryObjectuiv, (GLuint, GLenum, GLuint*)) \
    X(void, glGetQueryObjectui64v, (GLuint, GLenum, GLuint64*)) \
    X(void, glDeleteQueries, (GLsizei, const GLuint*)) \
    X(void, glDispatchCompute, (GLuint, GLuint, GLuint)) \
    X(void, glMemoryBarrier, (GLbitfield)) \
    X(void, glBindImageTexture, (GLuint, GLuint, GLint, GLboolean, GLint, GLenum, GLenum)) \
    X(void, glActiveTexture, (GLenum)) \
    X(void, glGenTextures, (GLsizei, GLuint*)) \
    X(void, glBindTexture, (GLenum, GLuint)) \
    X(void, glTexImage2D, (GLenum, GLint, GLint, GLsizei, GLsizei, GLint, GLenum, GLenum, const void*)) \
    X(void, glTexParameteri, (GLenum, GLenum, GLint)) \
    X(void, glDeleteTextures, (GLsizei, const GLuint*)) \
    X(void, glGetTexImage, (GLenum, GLint, GLenum, GLenum, void*)) \
    X(const unsigned char*, glGetString, (GLenum)) \
    X(void, glGetIntegerv, (GLenum, GLint*)) \
    X(void, glFinish, (void))

#define AE_DECL(ret, name, args) using PFN_##name = ret(AE_APIENTRY*) args; static PFN_##name name##_ = nullptr;
AE_GL(AE_DECL)
#undef AE_DECL

static bool g_ready = false;
static GLuint g_trace = 0, g_resolve = 0;
static std::string g_renderer;

static GLuint Compile(const char* src, std::string* err) {
    GLuint sh = glCreateShader_(GL_COMPUTE_SHADER);
    glShaderSource_(sh, 1, &src, nullptr);
    glCompileShader_(sh);
    GLint ok = 0;
    glGetShaderiv_(sh, GL_COMPILE_STATUS, &ok);
    if (!ok) {
        GLint n = 0; glGetShaderiv_(sh, GL_INFO_LOG_LENGTH, &n);
        std::string log((size_t)std::max(n, 1), '\0');
        glGetShaderInfoLog_(sh, n, nullptr, log.data());
        if (err) *err = "kernel compile failed: " + log;
        glDeleteShader_(sh);
        return 0;
    }
    GLuint prog = glCreateProgram_();
    glAttachShader_(prog, sh);
    glLinkProgram_(prog);
    glDeleteShader_(sh);
    glGetProgramiv_(prog, GL_LINK_STATUS, &ok);
    if (!ok) {
        GLint n = 0; glGetProgramiv_(prog, GL_INFO_LOG_LENGTH, &n);
        std::string log((size_t)std::max(n, 1), '\0');
        glGetProgramInfoLog_(prog, n, nullptr, log.data());
        if (err) *err = "kernel link failed: " + log;
        return 0;
    }
    return prog;
}

bool Init(GetProcFn getProc, std::string* err) {
    if (g_ready) return true;
    bool ok = true;
#define AE_LOAD(ret, name, args) name##_ = (PFN_##name)getProc(#name); if (!name##_) ok = false;
    AE_GL(AE_LOAD)
#undef AE_LOAD
    if (!ok) { if (err) *err = "OpenGL 4.3 compute shaders aren't available on this device"; return false; }
    GLint maj = 0, mn = 0;
    glGetIntegerv_(GL_MAJOR_VERSION, &maj);
    glGetIntegerv_(GL_MINOR_VERSION, &mn);
    if (maj < 4 || (maj == 4 && mn < 3)) { if (err) *err = "the GPU driver offers OpenGL " + std::to_string(maj) + "." + std::to_string(mn) + "; Volcane GPU needs 4.3"; return false; }
    g_trace = Compile(GetTraceKernel().c_str(), err);
    if (!g_trace) return false;
    g_resolve = Compile(kResolveKernel, err);
    if (!g_resolve) return false;
    if (const unsigned char* r = glGetString_(GL_RENDERER)) g_renderer = (const char*)r;
    g_ready = true;
    return true;
}

bool Ready() { return g_ready; }
std::string Renderer() { return g_renderer; }

// ── GL state the viewport relies on is put back after each step ──
struct StateGuard {
    GLint prog = 0, active = 0, tex = 0;
    StateGuard() {
        glGetIntegerv_(GL_CURRENT_PROGRAM, &prog);
        glGetIntegerv_(GL_ACTIVE_TEXTURE, &active);
        glActiveTexture_(GL_TEXTURE0 + kEnvUnit);
        glGetIntegerv_(GL_TEXTURE_BINDING_2D, &tex);
    }
    ~StateGuard() {
        glActiveTexture_(GL_TEXTURE0 + kEnvUnit);
        glBindTexture_(GL_TEXTURE_2D, (GLuint)tex);
        glActiveTexture_((GLenum)active);
        glUseProgram_((GLuint)prog);
    }
};

static GLuint MakeTex(int w, int h, const float* data, bool sky) {
    GLuint t = 0;
    glGenTextures_(1, &t);
    glBindTexture_(GL_TEXTURE_2D, t);
    glTexImage2D_(GL_TEXTURE_2D, 0, (GLint)GL_RGBA32F, w, h, 0, GL_RGBA, GL_FLOAT, data);
    glTexParameteri_(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, sky ? GL_LINEAR : GL_NEAREST);
    glTexParameteri_(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, sky ? GL_LINEAR : GL_LINEAR);
    glTexParameteri_(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, sky ? GL_REPEAT : GL_CLAMP_TO_EDGE);
    glTexParameteri_(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
    return t;
}

GpuJob::GpuJob(std::shared_ptr<Scene> scene, const Camera& cam, int w, int h, int maxBounces, int targetPasses)
    : scene_(std::move(scene)), cam_(cam), w_(w), h_(h), bounces_(maxBounces), target_(targetPasses) {
    if (!g_ready) return;
    StateGuard guard;
    glActiveTexture_(GL_TEXTURE0 + kEnvUnit);
    accum_ = MakeTex(w_, h_, nullptr, false);
    variance_ = MakeTex(w_, h_, nullptr, false);
    display_ = MakeTex(w_, h_, nullptr, false);
    Upload();
}

GpuJob::~GpuJob() {
    if (!g_ready) return;
    // unbind our SSBOs / images first so the raster path never sees deleted objects on these bindings
    for (int i = 0; i < 13; ++i) glBindBufferBase_(GL_SHADER_STORAGE_BUFFER, (GLuint)(i + 1), 0);
    glBindImageTexture_(0, 0, 0, 0, 0, GL_READ_ONLY, GL_RGBA32F);
    glBindImageTexture_(1, 0, 0, 0, 0, GL_READ_ONLY, GL_R32F);
    GLuint tex[4] = {accum_, variance_, display_, env_};
    glDeleteTextures_(4, tex);
    glDeleteBuffers_(13, buf_);
    if (buf_[14]) glDeleteQueries_(2, &buf_[14]);
}

// Scene -> GPU: std430 layouts matching the kernel's structs (vec4-aligned).
void GpuJob::Upload() {
    const Scene& S = *scene_;
    auto v4 = [](std::vector<float>& o, V3 a, float w) { o.push_back(a.x); o.push_back(a.y); o.push_back(a.z); o.push_back(w); };

    // 0: Legacy Triangles
    std::vector<float> tris;
    tris.reserve(S.tris.size() * 32);
    for (const Tri& t : S.tris) {
        v4(tris, t.p0, 0); v4(tris, t.e1, 0); v4(tris, t.e2, 0);
        v4(tris, t.n0, 0); v4(tris, t.n1, 0); v4(tris, t.n2, 0);
        tris.insert(tris.end(), {t.uv[0], t.uv[1], t.uv[2], t.uv[3]});
        tris.insert(tris.end(), {t.uv[4], t.uv[5], (float)t.mat, 0});
    }

    // 1: Legacy BVH Nodes
    struct NodeGpu { float bmin[4], bmax[4]; int meta[4]; };
    std::vector<NodeGpu> nodes;
    nodes.reserve(S.nodes.size());
    for (const BVHNode& n : S.nodes)
        nodes.push_back({{n.bmin.x, n.bmin.y, n.bmin.z, 0}, {n.bmax.x, n.bmax.y, n.bmax.z, 0}, {n.left, n.first, n.count, 0}});

    // 3: Materials
    struct MatGpu { float baseMetal[4], emitRough[4]; int tex[4]; float transIor[4]; float ex0[4], ex1[4], ex2[4]; };   // ex0 = sheen, lustre, micro, sss; ex1 = coat, coatRough, aniso, alphaTex; ex2 = alpha, clip
    std::vector<MatGpu> mats;
    std::vector<uint32_t> texels;
    for (const Material& m : S.mats) {
        MatGpu g{{m.base.x, m.base.y, m.base.z, m.metal}, {m.emit.x, m.emit.y, m.emit.z, m.rough}, {m.detail ? 1 : 0, 0, 0, 0}, {m.transmission, m.ior, 0, 0},
                  {m.sheen, m.lustre, m.micro, m.sss}, {m.coat, m.coatRough, m.aniso, m.alphaTex ? 1.0f : 0.0f}, {m.alpha, m.clip, 0, 0}};
        if (m.tex && m.texW > 0 && m.texH > 0 && m.tex->size() >= (size_t)m.texW * m.texH * 4) {
            g.tex[1] = (int)texels.size(); g.tex[2] = m.texW; g.tex[3] = m.texH;
            size_t n = (size_t)m.texW * m.texH;
            size_t at = texels.size();
            texels.resize(at + n);
            std::memcpy(texels.data() + at, m.tex->data(), n * 4);   // RGBA8 bytes = little-endian uint per texel
        }
        mats.push_back(g);
    }

    // 4: Lights
    std::vector<float> lights;
    for (const Light& l : S.lights) {
        v4(lights, l.pos, (float)l.type); v4(lights, l.dir, l.cosO); v4(lights, l.col, l.cosI); v4(lights, V3{l.radius, 0, 0}, 0);
    }

    // --- Phase 5: TLAS, Instances, Compressed Clusters, BVH4, Verts, Tris ---
    const TLAS& tlas = S.tlas;
    numTLASNodes_ = (int)tlas.nodes.size();
    numInstances_ = (int)tlas.instances.size();

    struct TLASGpuNode { float bmin_left[4]; float bmax_inst[4]; };
    std::vector<TLASGpuNode> tlasNodesGpu;
    tlasNodesGpu.reserve(tlas.nodes.size());
    for (const TLASNode& n : tlas.nodes) {
        tlasNodesGpu.push_back({
            {n.bmin.x, n.bmin.y, n.bmin.z, (float)n.left},
            {n.bmax.x, n.bmax.y, n.bmax.z, (float)n.instanceIdx}
        });
    }

    struct InstGpu {
        float invM[16];   // world to object
        float M[16];      // object to world
        int meta[4];      // x: bvh4Root, y: clusterOffset, z: vertOffset, w: triOffset
        float bmin[4];    // object bounds min
        float bmax[4];    // object bounds max
    };
    std::vector<InstGpu> instsGpu;
    instsGpu.reserve(tlas.instances.size());

    // Must match BVH4GpuNode in volcane_gpu_kernel.h exactly (the C++ CompactBVHNode4 has a different field order):
    // bmin|minErr, bmax|maxErr, child[4], q0 = (qlo_x, qlo_y, qlo_z, qhi_x), q1 = (qhi_y, qhi_z, childCount | leafMask << 8, 0),
    // each q = the node's 4 child bytes packed little-endian into a uint.
    struct BVH4Gpu { float bmin[4]; float bmax[4]; int child[4]; uint32_t q0[4]; uint32_t q1[4]; };
    static_assert(sizeof(BVH4Gpu) == 80, "BVH4Gpu must be 80 bytes");
    auto pack4 = [](const uint8_t b[4]) { return (uint32_t)b[0] | ((uint32_t)b[1] << 8) | ((uint32_t)b[2] << 16) | ((uint32_t)b[3] << 24); };
    std::vector<BVH4Gpu> bvh4All;
    std::vector<CompressedCluster> clustersAll;
    std::vector<uint32_t> trisAll; // packed uint per CompressedTri
    std::vector<CompressedVertex> vertsAll;

    for (const ClusterInstance& inst : tlas.instances) {
        if (!inst.mesh) continue;
        const CompressedClusterMesh& ccm = inst.mesh->compressed;
        int bvh4Root = ccm.rootNode >= 0 ? (int)bvh4All.size() + ccm.rootNode : -1;
        int clusterOff = (int)clustersAll.size();
        int vertOff = (int)vertsAll.size();
        int triOff = (int)trisAll.size();

        InstGpu ig{};
        std::memcpy(ig.invM, inst.invMatrix, 16 * sizeof(float));
        std::memcpy(ig.M, inst.matrix, 16 * sizeof(float));
        ig.meta[0] = bvh4Root;
        ig.meta[1] = clusterOff;
        ig.meta[2] = vertOff;
        ig.meta[3] = triOff;
        ig.bmin[0] = inst.worldBounds.lo.x; ig.bmin[1] = inst.worldBounds.lo.y; ig.bmin[2] = inst.worldBounds.lo.z; ig.bmin[3] = 0.0f;
        ig.bmax[0] = inst.worldBounds.hi.x; ig.bmax[1] = inst.worldBounds.hi.y; ig.bmax[2] = inst.worldBounds.hi.z; ig.bmax[3] = 0.0f;
        instsGpu.push_back(ig);

        const int nodeBase = (int)bvh4All.size();
        for (const CompactBVHNode4& bNode : ccm.bvh4) {
            BVH4Gpu g{};
            g.bmin[0] = bNode.bmin.x; g.bmin[1] = bNode.bmin.y; g.bmin[2] = bNode.bmin.z; g.bmin[3] = bNode.minErr;
            g.bmax[0] = bNode.bmax.x; g.bmax[1] = bNode.bmax.y; g.bmax[2] = bNode.bmax.z; g.bmax[3] = bNode.maxErr;
            for (int c = 0; c < 4; ++c) {
                bool used = c < (int)bNode.childCount;
                bool isLeaf = (bNode.leafMask & (1 << c)) != 0;
                g.child[c] = !used ? -1 : (!isLeaf && bNode.child[c] >= 0) ? bNode.child[c] + nodeBase : bNode.child[c];
            }
            g.q0[0] = pack4(bNode.qlo_x); g.q0[1] = pack4(bNode.qlo_y); g.q0[2] = pack4(bNode.qlo_z); g.q0[3] = pack4(bNode.qhi_x);
            g.q1[0] = pack4(bNode.qhi_y); g.q1[1] = pack4(bNode.qhi_z);
            g.q1[2] = (uint32_t)bNode.childCount | ((uint32_t)bNode.leafMask << 8);
            bvh4All.push_back(g);
        }

        for (CompressedCluster cl : ccm.clusters) {
            cl.vertOffset += vertOff;
            cl.triOffset += triOff;
            cl.pad[0] = 1;   // resident: the kernel reads offsets.w >> 8 and skips (streams) non-resident clusters
            clustersAll.push_back(cl);
        }

        // Pack CompressedTri into uint32
        for (const CompressedTri& ct : ccm.tris) {
            uint32_t packed = (uint32_t)ct.v[0] | ((uint32_t)ct.v[1] << 8) | ((uint32_t)ct.v[2] << 16) | ((uint32_t)ct.mat << 24);
            trisAll.push_back(packed);
        }

        vertsAll.insert(vertsAll.end(), ccm.verts.begin(), ccm.verts.end());
    }

    // Feedback buffer initialized to 0
    std::vector<uint32_t> feedbackInit(1024, 0);

    // Upload helper (empty buffers still allocate a dummy float block to allow valid binding)
    auto upload = [&](int slot, const void* data, size_t bytes, GLenum usage = GL_STATIC_DRAW) {
        if (!buf_[slot]) glGenBuffers_(1, &buf_[slot]);
        glBindBuffer_(GL_SHADER_STORAGE_BUFFER, buf_[slot]);
        static const float zero[16] = {};
        glBufferData_(GL_SHADER_STORAGE_BUFFER, (GLsizeiptr)(bytes ? bytes : sizeof zero), bytes ? data : zero, usage);
    };

    upload(0, tris.data(), tris.size() * sizeof(float));
    upload(1, nodes.data(), nodes.size() * sizeof(NodeGpu));
    upload(2, S.order.data(), S.order.size() * sizeof(int));
    upload(3, mats.data(), mats.size() * sizeof(MatGpu));
    upload(4, lights.data(), lights.size() * sizeof(float));
    upload(5, texels.data(), texels.size() * sizeof(uint32_t));

    // Nanite Cluster LOD SSBOs
    upload(6, tlasNodesGpu.data(), tlasNodesGpu.size() * sizeof(TLASGpuNode));
    upload(7, instsGpu.data(), instsGpu.size() * sizeof(InstGpu));
    upload(8, bvh4All.data(), bvh4All.size() * sizeof(BVH4Gpu));
    streaming_ = clustersAll.size() > (size_t)maxStreamSlots_;
    if (streaming_) {
        cpuVerts_ = std::move(vertsAll);
        cpuTris_ = std::move(trisAll);
        origVertOffsets_.resize(clustersAll.size());
        origTriOffsets_.resize(clustersAll.size());
        
        slotToCluster_.assign(maxStreamSlots_, -1);
        freeSlots_.clear();
        for (int i = maxStreamSlots_ - 1; i >= 0; --i) freeSlots_.push_back(i);
        
        for (size_t i = 0; i < clustersAll.size(); ++i) {
            origVertOffsets_[i] = clustersAll[i].vertOffset;
            origTriOffsets_[i]  = clustersAll[i].triOffset;
            clustersAll[i].pad[0] = 0; // non-resident
        }
        gpuClusters_ = clustersAll;
        
        upload(9, gpuClusters_.data(), gpuClusters_.size() * sizeof(CompressedCluster));
        upload(10, nullptr, maxStreamSlots_ * 128 * sizeof(uint32_t));
        upload(11, nullptr, maxStreamSlots_ * 256 * sizeof(CompressedVertex));
    } else {
        upload(9, clustersAll.data(), clustersAll.size() * sizeof(CompressedCluster));
        upload(10, trisAll.data(), trisAll.size() * sizeof(uint32_t));
        upload(11, vertsAll.data(), vertsAll.size() * sizeof(CompressedVertex));
    }

    upload(12, feedbackInit.data(), feedbackInit.size() * sizeof(uint32_t), GL_DYNAMIC_DRAW);
    glBindBuffer_(GL_SHADER_STORAGE_BUFFER, 0);

    glGenQueries_(2, &buf_[14]);

    std::vector<float> env((size_t)S.envW * S.envH * 4, 0.0f);
    for (size_t i = 0; i < S.env.size() && i * 4 + 2 < env.size(); ++i) { env[i * 4] = S.env[i].x; env[i * 4 + 1] = S.env[i].y; env[i * 4 + 2] = S.env[i].z; }
    env_ = MakeTex(std::max(S.envW, 1), std::max(S.envH, 1), env.data(), true);
}

void GpuJob::ProcessStreamRequests(const std::vector<uint32_t>& reqs) {
    bool updatedClusters = false;
    for (uint32_t globalCi : reqs) {
        if (globalCi >= gpuClusters_.size()) continue;
        CompressedCluster& cl = gpuClusters_[globalCi];
        if (cl.pad[0] == 1) continue; // already resident

        int slot = -1;
        if (!freeSlots_.empty()) {
            slot = freeSlots_.back();
            freeSlots_.pop_back();
        } else {
            // Evict round-robin
            evictPtr_ = (evictPtr_ + 1) % maxStreamSlots_;
            slot = evictPtr_;
            int evictedCi = slotToCluster_[slot];
            if (evictedCi >= 0) {
                gpuClusters_[evictedCi].pad[0] = 0;
                glBindBuffer_(GL_SHADER_STORAGE_BUFFER, buf_[9]);
                glBufferSubData_(GL_SHADER_STORAGE_BUFFER, evictedCi * sizeof(CompressedCluster), sizeof(CompressedCluster), &gpuClusters_[evictedCi]);
            }
        }

        slotToCluster_[slot] = globalCi;

        uint32_t cpuVertOff = origVertOffsets_[globalCi];
        uint32_t cpuTriOff = origTriOffsets_[globalCi];

        // Upload verts
        if (cl.vertCount > 0) {
            glBindBuffer_(GL_SHADER_STORAGE_BUFFER, buf_[11]);
            glBufferSubData_(GL_SHADER_STORAGE_BUFFER, slot * 256 * sizeof(CompressedVertex), cl.vertCount * sizeof(CompressedVertex), &cpuVerts_[cpuVertOff]);
        }
        // Upload tris
        if (cl.triCount > 0) {
            glBindBuffer_(GL_SHADER_STORAGE_BUFFER, buf_[10]);
            glBufferSubData_(GL_SHADER_STORAGE_BUFFER, slot * 128 * sizeof(uint32_t), cl.triCount * sizeof(uint32_t), &cpuTris_[cpuTriOff]);
        }

        // Update cluster
        cl.vertOffset = slot * 256;
        cl.triOffset = slot * 128;
        cl.pad[0] = 1; // resident
        
        glBindBuffer_(GL_SHADER_STORAGE_BUFFER, buf_[9]);
        glBufferSubData_(GL_SHADER_STORAGE_BUFFER, globalCi * sizeof(CompressedCluster), sizeof(CompressedCluster), &cl);
        
        updatedClusters = true;
    }
    
    // Clear buffer binding just in case
    glBindBuffer_(GL_SHADER_STORAGE_BUFFER, 0);
}

void GpuJob::StreamCheck() {
    // We poll the feedback buffer less frequently to avoid constant stalls
    static unsigned tick = 0;
    if (!g_ready || !buf_[12] || (++tick & 3u) != 0) return;
    
    glBindBuffer_(GL_SHADER_STORAGE_BUFFER, buf_[12]);
    uint32_t reqCount = 0;
    glGetBufferSubData_(GL_SHADER_STORAGE_BUFFER, 0, sizeof(uint32_t), &reqCount);
    if (reqCount > 0) {
        uint32_t count = std::min(reqCount, 1023u);
        std::vector<uint32_t> reqs(count);
        glGetBufferSubData_(GL_SHADER_STORAGE_BUFFER, sizeof(uint32_t), count * sizeof(uint32_t), reqs.data());
        
        if (streaming_) ProcessStreamRequests(reqs);

        // Reset counter for next frame
        uint32_t zero = 0;
        glBufferSubData_(GL_SHADER_STORAGE_BUFFER, 0, sizeof(uint32_t), &zero);
    }
    glBindBuffer_(GL_SHADER_STORAGE_BUFFER, 0);
}

void GpuJob::Step(double budgetMs) {
    if (!g_ready || Done()) return;
    StateGuard guard;
    const Scene& S = *scene_;
    glUseProgram_(g_trace);
    auto U = [&](const char* n) { return glGetUniformLocation_(g_trace, n); };
    glUniform3f_(U("uSunDir"), S.sunDir.x, S.sunDir.y, S.sunDir.z);
    glUniform3f_(U("uSunCol"), S.sunCol.x, S.sunCol.y, S.sunCol.z);
    glUniform3f_(U("uGroundAlb"), S.groundAlb.x, S.groundAlb.y, S.groundAlb.z);
    glUniform1i_(U("uGroundOn"), S.ground ? 1 : 0);
    glUniform1f_(U("uSunCos"), S.sunCos);
    glUniform1f_(U("uExposure"), S.exposure);
    glUniform1f_(U("uFogDensity"), S.fogDensity);
    glUniform3f_(U("uFogColor"), S.fogColor.x, S.fogColor.y, S.fogColor.z);
    glUniform3f_(U("uEye"), cam_.eye.x, cam_.eye.y, cam_.eye.z);
    glUniform3f_(U("uCamR"), cam_.r.x, cam_.r.y, cam_.r.z);
    glUniform3f_(U("uCamU"), cam_.u.x, cam_.u.y, cam_.u.z);
    glUniform3f_(U("uCamF"), cam_.f.x, cam_.f.y, cam_.f.z);
    glUniform1f_(U("uTanHalf"), cam_.tanHalf);
    glUniform1f_(U("uAspect"), cam_.aspect);
    glUniform1f_(U("uLensRadius"), cam_.lensRadius);
    glUniform1f_(U("uFocusDist"), cam_.focusDist);
    glUniform1i_(U("uNumLights"), (int)S.lights.size());
    glUniform1i_(U("uNumNodes"), S.tris.empty() ? 0 : (int)S.nodes.size());
    glUniform1i_(U("uNumTLASNodes"), numTLASNodes_);
    glUniform1i_(U("uNumInstances"), numInstances_);
    glUniform1f_(U("uLodBias"), S.lodBias);
    glUniform1i_(U("uDebugLOD"), S.debugLOD ? 1 : 0);
    glUniform1f_(U("uAdaptThresh"), 0.0f);   // adaptive sampling OFF: a pixel judged "converged" after 32 passes stopped sampling and just re-added its mean, freezing its noise (grainy surfaces, blotchy floor, band edges). Needs a per-pixel sample count before it can come back.
    glUniform1i_(U("uMaxBounces"), bounces_);
    glUniform2i_(U("uSize"), w_, h_);
    glUniform1i_(U("uEnv"), kEnvUnit);
    glActiveTexture_(GL_TEXTURE0 + kEnvUnit);
    glBindTexture_(GL_TEXTURE_2D, env_);

    // Bind all 13 SSBO bindings (bindings 1 through 13)
    for (int i = 0; i < 13; ++i) glBindBufferBase_(GL_SHADER_STORAGE_BUFFER, (GLuint)(i + 1), buf_[i]);
    glBindImageTexture_(0, accum_, 0, 0, 0, GL_READ_WRITE, GL_RGBA32F);
    glBindImageTexture_(1, variance_, 0, 0, 0, GL_READ_WRITE, GL_R32F);

    // Check outstanding queries
    for (int i = 0; i < 2; ++i) {
        if (queryActive_[i]) {
            GLuint available = 0;
            glGetQueryObjectuiv_(buf_[14 + i], GL_QUERY_RESULT_AVAILABLE, &available);
            if (available) {
                GLuint64 timeNs = 0;
                glGetQueryObjectui64v_(buf_[14 + i], GL_QUERY_RESULT, &timeNs);
                double ms = timeNs / 1e6;
                if (ms > 0 && queryRows_[i] > 0) msPerRow_ = ms / queryRows_[i];
                queryActive_[i] = 0;
            }
        }
    }

    if (msPerRow_ < 0) msPerRow_ = std::max(1.0, budgetMs) / std::max(1, h_);

    int rowsToDispatch = std::max(8, (int)(budgetMs / msPerRow_));
    rowsToDispatch = (rowsToDispatch / 8) * 8; // multiple of 8
    // The first pass is always finished in one go (like Aetheris): the view restarts on every camera move, and showing
    // a half-done first pass mixed the path-traced rows with empty (transparent) ones, so the Rendered view flickered
    // between frames while orbiting (grid / axes and parts of the image popping in and out). After pass 0 the time
    // budget splits passes across frames as before; the watchdog-safe row chunks below still apply.
    if (passes_ == 0) rowsToDispatch = std::max(rowsToDispatch, h_ - curY_);

    bool canQuery = !queryActive_[queryIdx_];
    if (canQuery) {
        glBeginQuery_(GL_TIME_ELAPSED, buf_[14 + queryIdx_]);
        queryActive_[queryIdx_] = 1;
        queryRows_[queryIdx_] = 0;
    }

    // each dispatch stays small (~64K pixels) so no single GPU job runs long enough to trip the Windows watchdog (TDR)
    const int chunkRows = std::max(8, (65536 / std::max(w_, 1)) / 8 * 8);
    while (rowsToDispatch > 0 && !Done()) {
        int endY = std::min(h_, curY_ + std::min(rowsToDispatch, chunkRows));
        int rows = endY - curY_;
        
        glUniform1i_(U("uPass"), passes_);
        glUniform1i_(U("uRowOffset"), curY_);
        glDispatchCompute_((GLuint)((w_ + 7) / 8), (GLuint)((rows + 7) / 8), 1);
        glMemoryBarrier_(GL_ALL_BARRIER_BITS);

        if (canQuery) queryRows_[queryIdx_] += rows;
        rowsToDispatch -= rows;
        curY_ = endY;

        if (curY_ >= h_) {
            curY_ = 0;
            ++passes_;
        }
    }

    if (canQuery) {
        glEndQuery_(GL_TIME_ELAPSED);
        queryIdx_ ^= 1;
    }

    StreamCheck();
    Resolve();
}

void GpuJob::Resolve() {
    glUseProgram_(g_resolve);
    glUniform1i_(glGetUniformLocation_(g_resolve, "uPasses"), passes_);
    glUniform1i_(glGetUniformLocation_(g_resolve, "uCurY"), curY_);
    glUniform2i_(glGetUniformLocation_(g_resolve, "uSize"), w_, h_);
    glBindImageTexture_(0, accum_, 0, 0, 0, GL_READ_ONLY, GL_RGBA32F);
    glBindImageTexture_(1, display_, 0, 0, 0, GL_WRITE_ONLY, GL_RGBA32F);
    glDispatchCompute_((GLuint)((w_ + 7) / 8), (GLuint)((h_ + 7) / 8), 1);
    glMemoryBarrier_(GL_ALL_BARRIER_BITS);
}

void GpuJob::ReadBack(std::vector<float>& rgb, std::vector<float>* cover) const {
    if (!g_ready) return;
    StateGuard guard;
    std::vector<float> rgba((size_t)w_ * h_ * 4);
    glActiveTexture_(GL_TEXTURE0 + kEnvUnit);
    glBindTexture_(GL_TEXTURE_2D, display_);
    glGetTexImage_(GL_TEXTURE_2D, 0, GL_RGBA, GL_FLOAT, rgba.data());
    size_t n = (size_t)w_ * h_;
    rgb.resize(n * 3);
    if (cover) cover->resize(n);
    for (size_t i = 0; i < n; ++i) {
        rgb[i * 3] = rgba[i * 4]; rgb[i * 3 + 1] = rgba[i * 4 + 1]; rgb[i * 3 + 2] = rgba[i * 4 + 2];
        if (cover) (*cover)[i] = rgba[i * 4 + 3];
    }
}

}  // namespace volcane::gpu
