// Aetheris - a progressive render job: traces the whole image once per pass on all cores but one, and
// publishes the running average after every pass. Used for both the viewport's Rendered mode and F12 renders.
#pragma once

#include "aetheris_api.h"

#include <atomic>
#include <memory>
#include <mutex>
#include <thread>
#include <vector>

#include "aetheris_integrator.h"

namespace aetheris {

struct AETHERIS_API Job {
    // set before Start()
    std::shared_ptr<Scene> scene;
    Camera cam;
    int w = 0, h = 0, maxBounces = 6, targetPasses = 1 << 30;
    bool preview = false;          // show a blocky 1-sample image first (viewport), within a frame or two

    // progress / control
    std::atomic<int> passes{0};
    std::atomic<bool> stop{false};

    // output, guarded by outMutex
    std::mutex outMutex;
    std::vector<float> display;    // averaged linear RGB, rows top-down
    std::vector<float> cover;      // per pixel: fraction of camera rays that hit something (0 = only sky)
    std::atomic<int> displayPass{0};   // pass count of `display`; -2 = the blocky preview

    void Start();
    ~Job();

private:
    std::vector<V3> accum;
    std::vector<float> coverAcc;
    std::thread ctl;

    V3 Sample(int x, int y, int pass, float* cov);
    void RunPreview(unsigned threads);
    void Run();
};

}  // namespace aetheris
