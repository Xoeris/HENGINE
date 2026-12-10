// Volcane - progressive multi-threaded render job (camera rays, passes, preview, accumulation).
#include "volcane_job.h"
#include <cmath>

namespace volcane {

// One camera sample for pixel (x, y): jittered within the pixel, thin-lens depth of field when enabled.
V3 Job::Sample(int x, int y, int pass, float* cov) {
    Rng rng(((uint64_t)pass << 40) ^ ((uint64_t)y << 20) ^ (uint64_t)x ^ 0x9E3779B97F4A7C15ull);
    float px = ((x + rng.next()) / w) * 2 - 1, py = 1 - ((y + rng.next()) / h) * 2;
    V3 d = norm(cam.f + cam.r * (px * cam.tanHalf * cam.aspect) + cam.u * (py * cam.tanHalf));
    V3 o = cam.eye;
    RayCone cone;
    cone.spread = 2.0f * cam.tanHalf / (float)std::max(h, 1);
    cone.width = 0.0f;
    if (cam.lensRadius > 0) {
        // thin lens: start on the aperture disc, aim at where the pinhole ray meets the focus plane
        V3 fp = cam.eye + d * (cam.focusDist / std::max(dot(d, cam.f), 1e-4f));
        float r = cam.lensRadius * std::sqrt(rng.next()), ph = 2 * kPi * rng.next();
        o = cam.eye + cam.r * (r * std::cos(ph)) + cam.u * (r * std::sin(ph));
        d = norm(fp - o);
        cone.width = cam.lensRadius;
    }
    return Trace(*scene, o, d, maxBounces, rng, cov, cone);
}

// A fast first image: one sample per 4x4 block, so the viewport reacts at once while full passes run.
void Job::RunPreview(unsigned nt) {
    const int B = 4;
    int bw = (w + B - 1) / B, bh = (h + B - 1) / B;
    std::vector<float> img((size_t)w * h * 3), cv((size_t)w * h);
    std::atomic<int> nextRow{0};
    auto work = [&]() {
        for (;;) {
            int by = nextRow++;
            if (by >= bh || stop) return;
            for (int bx = 0; bx < bw; ++bx) {
                int cx = std::min(bx * B + B / 2, w - 1), cy = std::min(by * B + B / 2, h - 1);
                float cf = 1;
                V3 c = Sample(cx, cy, 977, &cf);
                for (int y = by * B; y < std::min(h, by * B + B); ++y)
                    for (int x = bx * B; x < std::min(w, bx * B + B); ++x) {
                        size_t i = ((size_t)y * w + x) * 3;
                        img[i] = c.x; img[i + 1] = c.y; img[i + 2] = c.z;
                        cv[(size_t)y * w + x] = cf;
                    }
            }
        }
    };
    std::vector<std::thread> ts;
    for (unsigned i = 0; i < nt; ++i) ts.emplace_back(work);
    for (auto& t : ts) t.join();
    if (stop) return;
    std::lock_guard<std::mutex> lock(outMutex);
    display.swap(img);
    cover.swap(cv);
    displayPass = -2;   // "preview": a new image, but not a real pass
}

void Job::Run() {
    accum.assign((size_t)w * h, V3{});
    coverAcc.assign((size_t)w * h, 0.0f);
    unsigned hc = std::thread::hardware_concurrency();
    unsigned nt = std::max(1u, hc > 1 ? hc - 1 : 1u);   // leave a core for the UI
    if (preview) RunPreview(nt);
    while (!stop && passes < targetPasses) {
        std::atomic<int> nextRow{0};
        int pass = passes;
        auto work = [&]() {
            for (;;) {
                int y = nextRow++;
                if (y >= h || stop) return;
                for (int x = 0; x < w; ++x) {
                    float cf = 1;
                    V3 smp = Sample(x, y, pass, &cf);
                    // a NaN / Inf sample would poison this pixel's average for good: drop it (black, this pass)
                    if (!std::isfinite(smp.x) || !std::isfinite(smp.y) || !std::isfinite(smp.z)) smp = V3{};
                    accum[(size_t)y * w + x] = accum[(size_t)y * w + x] + smp;
                    coverAcc[(size_t)y * w + x] += cf;
                }
            }
        };
        std::vector<std::thread> ts;
        for (unsigned i = 0; i < nt; ++i) ts.emplace_back(work);
        for (auto& t : ts) t.join();
        if (stop) break;
        passes++;
        std::lock_guard<std::mutex> lock(outMutex);
        display.resize((size_t)w * h * 3);
        cover.resize((size_t)w * h);
        float k = 1.0f / passes;
        for (size_t i = 0; i < accum.size(); ++i) {
            display[i * 3] = accum[i].x * k; display[i * 3 + 1] = accum[i].y * k; display[i * 3 + 2] = accum[i].z * k;
            cover[i] = coverAcc[i] * k;
        }
        displayPass = passes.load();
    }
}

void Job::Start() { ctl = std::thread([this] { Run(); }); }

Job::~Job() { stop = true; if (ctl.joinable()) ctl.join(); }

}  // namespace volcane
