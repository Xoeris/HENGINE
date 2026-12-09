// Aetheris - GPU device: the path tracer as an OpenGL 4.3 compute shader (NVIDIA, AMD and Intel GPUs on Windows
// and Linux; macOS stops at OpenGL 4.1, so it stays on the CPU). Same scene, camera and image as the CPU Job.
//
// Everything here must run on the thread that owns the host's OpenGL context: Init once, then create a GpuJob and
// call Step every frame. Jobs own GL objects, so destroy them on that thread too.
#pragma once

#include "aetheris_api.h"

#include <memory>
#include <string>
#include <vector>

#include "aetheris_scene.h"

namespace aetheris::gpu {

using GetProcFn = void* (*)(const char* name);

// Loads the GL entry points and compiles the kernels. False (and a reason) when the context is older than 4.3.
AETHERIS_API bool Init(GetProcFn getProc, std::string* error = nullptr);
AETHERIS_API bool Ready();
AETHERIS_API std::string Renderer();   // GL_RENDERER of the device doing the work, e.g. "NVIDIA GeForce RTX 4060 Laptop GPU/PCIe/SSE2"

class AETHERIS_API GpuJob;

// The raster pass's G-buffer textures (GL names) the realtime kernel shades from. nrm = world normal, alb = albedo + coverage,
// mot = uv motion (current - previous), depth = depth buffer, id = entity id (0 = ground). All bottom-up like GL.
// mat = metal / roughness / transmission / ior, emi = emitted radiance, mat2 = sheen/lustre/micro/sss, mat3 = coat/coatRough/aniso/alpha.
struct GBufferInputs { unsigned nrm = 0, alb = 0, mot = 0, depth = 0, id = 0, mat = 0, emi = 0, mat2 = 0, mat3 = 0; float nearZ = 0.1f, farZ = 1000.0f; };

class AETHERIS_API GpuJob {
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
    double passMs_ = 0;   // how long one full pass took (Step only starts a pass that fits its budget)

    // Realtime tracing (stage S2): a new viewpoint / scene WITHOUT dropping the temporal history (the kernel reprojects it).
    void SetCamera(const Camera& cam) { cam_ = cam; }
    void SetScene(std::shared_ptr<Scene> scene);
    // One frame: shades the G-buffer, tracing 1 sample for every pixel of the (tile x tile) interleave pattern whose index is
    // `phase` (tile 1 = every pixel), reusing the reprojected history for the rest. The result is DisplayTexture().
    void StepRealtime(const GBufferInputs& g, int tile, int phase, int maxBounces);
    double RtMs() const { return rtMs_; }   // smoothed GPU time of StepRealtime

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
    unsigned accum_ = 0, variance_ = 0, display_ = 0, env_ = 0;
    unsigned buf_[6] = {};   // tris, nodes, order, materials, lights, texels
    unsigned histC_[2] = {}, histG_[2] = {};   // realtime: ping-pong lighting history + geometry history
    int rtIdx_ = 0; bool rtHave_ = false; double rtMs_ = 0;
    void Upload();
    void Resolve();
};

}  // namespace aetheris::gpu
