// Volcane - GPU device: the path tracer as an OpenGL 4.3 compute shader (NVIDIA, AMD and Intel GPUs on Windows
// and Linux; macOS stops at OpenGL 4.1, so it stays on the CPU). Same scene, camera and image as the CPU Job.
// Supports Nanite-style cluster LOD ray cone traversal and streaming.
//
// Everything here must run on the thread that owns the host's OpenGL context: Init once, then create a GpuJob and
// call Step every frame. Jobs own GL objects, so destroy them on that thread too.
#pragma once

#include "volcane_api.h"

#include <memory>
#include <string>
#include <vector>

#include "volcane_scene.h"

namespace volcane::gpu {

using GetProcFn = void* (*)(const char* name);

// Loads the GL entry points and compiles the kernels. False (and a reason) when the context is older than 4.3.
VOLCANE_API bool Init(GetProcFn getProc, std::string* error = nullptr);
VOLCANE_API bool Ready();
VOLCANE_API std::string Renderer();   // GL_RENDERER of the device doing the work, e.g. "NVIDIA GeForce RTX 4060 Laptop GPU/PCIe/SSE2"

class VOLCANE_API GpuJob {
public:
    GpuJob(std::shared_ptr<Scene> scene, const Camera& cam, int w, int h, int maxBounces, int targetPasses);
    ~GpuJob();
    GpuJob(const GpuJob&) = delete;
    GpuJob& operator=(const GpuJob&) = delete;

    // Traces passes until budgetMs is spent (at least one) or the target is reached.
    void Step(double budgetMs);

    // A new viewpoint for the same scene and size: starts accumulating again without re-uploading the scene
    // (pass 0 overwrites the accumulation images).
    void Restart(const Camera& cam) { cam_ = cam; passes_ = 0; }

    int Passes() const { return passes_; }
    bool Done() const { return passes_ >= target_; }
    int Width() const { return w_; }
    int Height() const { return h_; }
    unsigned DisplayTexture() const { return display_; }   // GL_RGBA32F: average rgb, alpha = coverage

    // Copies the display image to the CPU: rgb (w*h*3) and, optionally, coverage (w*h). Rows top-down.
    void ReadBack(std::vector<float>& rgb, std::vector<float>* cover) const;

    const std::shared_ptr<Scene>& SceneRef() const { return scene_; }
    const Camera& Cam() const { return cam_; }

private:
    std::shared_ptr<Scene> scene_;
    Camera cam_;
    int w_, h_, bounces_, target_, passes_ = 0;
    int numTLASNodes_ = 0, numInstances_ = 0;
    unsigned accum_ = 0, variance_ = 0, display_ = 0, env_ = 0;
    unsigned buf_[16] = {};   // SSBO slots 0..12, queries 14..15
    int curY_ = 0;
    int queryActive_[2] = {0, 0};
    int queryRows_[2] = {0, 0};
    int queryIdx_ = 0;
    double msPerRow_ = -1.0;

    // Streaming
    bool streaming_ = false;
    int maxStreamSlots_ = 65536; // ~260MB of geometry VRAM
    std::vector<int> freeSlots_;
    std::vector<int> slotToCluster_;
    int evictPtr_ = 0;
    std::vector<CompressedVertex> cpuVerts_;
    std::vector<uint32_t> cpuTris_;
    std::vector<CompressedCluster> gpuClusters_;
    std::vector<uint32_t> origVertOffsets_;
    std::vector<uint32_t> origTriOffsets_;
    void ProcessStreamRequests(const std::vector<uint32_t>& reqs);

    void Upload();
    void Resolve();
    void StreamCheck();
};

}  // namespace volcane::gpu
