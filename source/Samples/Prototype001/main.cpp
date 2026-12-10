// HENGINE Prototype 001 (ARCHITECTURE §36): a city of lit, textured buildings held in an HSCENE, rendered by walking
// its entities, with frustum culling (HCULL), distance LOD (detailed mesh + full shader / box mesh + LOW_DETAIL
// variant), an orbiting camera entity and frame statistics - through HAPI only.
//   Prototype001 [--backend vulkan|gles] [--frames N] [--headless] [--screenshot out.ppm]
//                [--save-scene city.hscene] [--load-scene city.hscene]
#include "HLIB/Engine/API/API.hpp"
#include "HLIB/Engine/Scene/Culling.hpp"
#include "HLIB/Engine/Scene/Scene.hpp"

using HLIB::Engine::ECS::Entity;

#include <array>
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <string>
#include <vector>

#ifndef HLIB_ENGINE_SHADER_DIR
#define HLIB_ENGINE_SHADER_DIR "Shaders"
#endif

// Axis-aligned box from (x0,y0,z0) to (x1,y1,z1): position, normal
static void AddBox(std::vector<float>& v, float x0, float y0, float z0, float x1, float y1, float z1) {
    struct Face { float n[3]; int axis; float sign; };
    const Face faces[] = {{{1, 0, 0}, 0, 1}, {{-1, 0, 0}, 0, -1}, {{0, 1, 0}, 1, 1}, {{0, -1, 0}, 1, -1}, {{0, 0, 1}, 2, 1}, {{0, 0, -1}, 2, -1}};
    float lo[3] = {x0, y0, z0}, hi[3] = {x1, y1, z1};
    for (const Face& f : faces) {
        int a = f.axis, b = (a + 1) % 3, c = (a + 2) % 3;
        float fixed = f.sign > 0 ? hi[a] : lo[a];
        float corners[4][2] = {{lo[b], lo[c]}, {hi[b], lo[c]}, {hi[b], hi[c]}, {lo[b], hi[c]}};
        int order[6] = {0, 1, 2, 0, 2, 3};
        for (int i : order) {
            float p[3];
            p[a] = fixed;
            p[b] = corners[i][0];
            p[c] = corners[i][1];
            v.insert(v.end(), {p[0], p[1], p[2], f.n[0], f.n[1], f.n[2]});
        }
    }
}

// Procedural 256x256 concrete: value noise for weathering plus darker joints every 64 px (paving slabs)
static std::vector<uint8_t> ConcreteTexture(uint32_t size) {
    auto hash = [](uint32_t x, uint32_t y) {
        uint32_t h = x * 374761393u + y * 668265263u;
        h = (h ^ (h >> 13)) * 1274126177u;
        return (float)((h ^ (h >> 16)) & 0xFFFF) / 65535.0f;
    };
    auto noise = [&](float x, float y, uint32_t period) {  // tileable bilinear value noise
        uint32_t x0 = (uint32_t)x, y0 = (uint32_t)y;
        float fx = x - (float)x0, fy = y - (float)y0;
        auto at = [&](uint32_t a, uint32_t b) { return hash(a % period, b % period); };
        float top = at(x0, y0) + (at(x0 + 1, y0) - at(x0, y0)) * fx;
        float bot = at(x0, y0 + 1) + (at(x0 + 1, y0 + 1) - at(x0, y0 + 1)) * fx;
        return top + (bot - top) * fy;
    };
    std::vector<uint8_t> px(size * size * 4);
    for (uint32_t y = 0; y < size; ++y)
        for (uint32_t x = 0; x < size; ++x) {
            float n = 0.55f * noise(x / 32.0f, y / 32.0f, size / 32) + 0.3f * noise(x / 8.0f, y / 8.0f, size / 8) + 0.15f * hash(x, y);
            float v = 0.78f + 0.3f * (n - 0.5f);
            if (x % 64 < 2 || y % 64 < 2) v *= 0.7f;  // slab joints
            uint8_t c = (uint8_t)std::clamp(v * 255.0f, 0.0f, 255.0f);
            uint8_t* p = &px[(y * size + x) * 4];
            p[0] = c; p[1] = c; p[2] = c; p[3] = 255;
        }
    return px;
}

static bool WritePpm(const std::string& path, const std::vector<uint8_t>& rgba, uint32_t w, uint32_t h) {
    std::ofstream f(path, std::ios::binary);
    f << "P6\n" << w << " " << h << "\n255\n";
    for (size_t i = 0; i < (size_t)w * h; ++i) f.write(reinterpret_cast<const char*>(&rgba[i * 4]), 3);
    return (bool)f;
}

using HLIB::Engine::Core::Mat4;
using HLIB::Engine::Core::Quat;
using HLIB::Engine::Core::Vec3;

// The demo city: ground, a camera, a sun and grid x grid towers under a "City" entity.
// MeshRenderer.color holds the building's base colour; its alpha is reused as the window glow amount.
static HLIB::Engine::Scene::Scene BuildCity(int grid) {
    HLIB::Engine::Scene::Scene s;
    Vec3 baseColor{0.78f, 0.74f, 0.68f};
    Entity ground = s.Create("Ground");
    s.Add<HLIB::Engine::Components::Transform>(ground);
    s.Add<HLIB::Engine::Components::MeshRenderer>(ground, {"ground", "Ground", {0.46f, 0.47f, 0.45f, 0}});
    Entity cam = s.Create("Camera");
    s.Add<HLIB::Engine::Components::Transform>(cam);
    s.Add<HLIB::Engine::Components::Camera>(cam, {0.9f, 2.0f, 900.0f, true});
    Entity sun = s.Create("Sun");
    s.Add<HLIB::Engine::Components::Light>(sun, {HLIB::Engine::Components::Light::Kind::Directional, {1, 0.96f, 0.88f}, 1, 0});
    Entity city = s.Create("City");
    const float spacing = 18.0f;
    for (int gz = 0; gz < grid; ++gz)
        for (int gx = 0; gx < grid; ++gx) {
            Entity t = s.Create("Tower " + std::to_string(gx) + "," + std::to_string(gz));
            float height = 14.0f + (float)((gx * 7 + gz * 13) % 5) * 9.0f;
            s.Add<HLIB::Engine::Components::Transform>(t, {{(gx - grid / 2) * spacing, 0, (gz - grid / 2) * spacing}, {}, {11.0f, height, 11.0f}});
            s.Add<HLIB::Engine::Components::MeshRenderer>(t, {"building", "Building", {baseColor.x, baseColor.y, baseColor.z, ((gx + gz) % 3 == 0) ? 0.6f : 0.0f}});
            s.SetParent(t, city);
        }
    return s;
}

int main(int argc, char** argv) {
    HLIB::Engine::Application::ApplicationDesc desc;
    desc.name = "HENGINE Prototype 001";
    desc.clearColor = {0.53f, 0.68f, 0.85f, 1};
    std::string screenshot, saveScene, loadScene;
    for (int i = 1; i < argc; ++i) {
        std::string a = argv[i];
        if (a == "--backend" && i + 1 < argc) {
            std::string b = argv[++i];
            desc.graphicsBackend = b == "vulkan" ? HLIB::Engine::API::GraphicsBackend::Vulkan : b == "gles" ? HLIB::Engine::API::GraphicsBackend::OpenGLES : HLIB::Engine::API::GraphicsBackend::Automatic;
        } else if (a == "--frames" && i + 1 < argc) desc.maxFrames = std::stoull(argv[++i]);
        else if (a == "--headless") desc.headless = true;
        else if (a == "--screenshot" && i + 1 < argc) screenshot = argv[++i];
        else if (a == "--save-scene" && i + 1 < argc) saveScene = argv[++i];
        else if (a == "--load-scene" && i + 1 < argc) loadScene = argv[++i];
        else {
            std::fprintf(stderr, "usage: %s [--backend vulkan|gles] [--frames N] [--headless] [--screenshot out.ppm] [--save-scene f] [--load-scene f]\n", argv[0]);
            return 2;
        }
    }

    HLIB::Engine::Scene::Scene scene;
    if (!loadScene.empty()) {
        auto loaded = HLIB::Engine::Scene::Scene::Load(loadScene);
        if (!loaded) { std::fprintf(stderr, "%s\n", loaded.Err().ToString().c_str()); return 1; }
        scene = std::move(loaded.Value());
    } else {
        scene = BuildCity(15);
    }
    if (!saveScene.empty()) {
        if (auto e = scene.Save(saveScene); !e.Ok()) { std::fprintf(stderr, "%s\n", e.ToString().c_str()); return 1; }
        std::printf("saved %zu entities to %s\n", scene.Count(), saveScene.c_str());
    }

    HLIB::Engine::Application::Application app(desc);
    if (auto e = app.Initialize(); !e.Ok()) { std::fprintf(stderr, "Initialize failed: %s\n", e.ToString().c_str()); return 1; }

    const char* envDir = std::getenv("HLIB_ENGINE_SHADER_DIR");  // overrides the build-time path (e.g. on an Android device)
    std::string shaderPath = std::string(envDir ? envDir : HLIB_ENGINE_SHADER_DIR) + "/Building.hsl";
    auto full = app.LoadShaderFile(shaderPath);
    auto low = app.LoadShaderFile(shaderPath, {"LOW_DETAIL"});
    if (!full || !low) { std::fprintf(stderr, "%s\n", (!full ? full.Err() : low.Err()).ToString().c_str()); return 1; }

    // LOD 0: tower + setback + roof plant room; LOD 1: one box. Unit footprint, height 1 (scaled by the Transform).
    std::vector<float> lod0, lod1, ground;
    AddBox(lod0, -0.5f, 0.0f, -0.5f, 0.5f, 0.8f, 0.5f);
    AddBox(lod0, -0.4f, 0.8f, -0.4f, 0.4f, 0.97f, 0.4f);
    AddBox(lod0, -0.15f, 0.97f, -0.1f, 0.15f, 1.0f, 0.2f);
    AddBox(lod1, -0.5f, 0.0f, -0.5f, 0.5f, 1.0f, 0.5f);
    AddBox(ground, -300, -4.0f, -300, 300, 0.0f, 300);
    auto mesh0 = app.CreateMesh(*full, lod0);
    auto mesh1 = app.CreateMesh(*low, lod1);
    auto groundMesh = app.CreateMesh(*low, ground);
    auto matFull = app.CreateMaterial(*full);
    auto matLow = app.CreateMaterial(*low);
    auto concrete = app.CreateTexture(256, 256, ConcreteTexture(256));
    if (!mesh0 || !mesh1 || !groundMesh || !matFull || !matLow || !concrete) { std::fprintf(stderr, "resource creation failed\n"); return 1; }
    for (auto* m : {&*matFull, &*matLow}) m->SetTexture("Detail", *concrete);

    Entity camera;
    scene.Each<HLIB::Engine::Components::Camera>([&](Entity e, HLIB::Engine::Components::Camera& c) { if (c.active && !camera) camera = e; });
    if (!camera) { std::fprintf(stderr, "the scene has no active camera\n"); return 1; }

    const float lodDistance = 130.0f;
    double cpuMsSum = 0, time = 0;
    uint64_t lod0Draws = 0, lod1Draws = 0, culled = 0;
    while (app.IsRunning()) {
        app.BeginFrame();
        // fixed step when headless so screenshots are reproducible
        time += desc.headless || desc.maxFrames ? 1.0 / 60.0 : app.Stats().deltaSeconds;
        float ang = (float)time * 0.25f;
        Vec3 eye{std::cos(ang) * 135.0f, 70.0f, std::sin(ang) * 135.0f};
        scene.Get<HLIB::Engine::Components::Transform>(camera)->position = eye;
        const HLIB::Engine::Components::Camera& cam = *scene.Get<HLIB::Engine::Components::Camera>(camera);
        Mat4 viewProj = Mat4::Perspective(cam.fovY, (float)app.Width() / (float)app.Height(), cam.nearZ, cam.farZ) * Mat4::LookAt(eye, {0, 8, 0});
        HLIB::Engine::Rendering::Frustum frustum = HLIB::Engine::Rendering::Frustum::FromViewProj(viewProj);
        matFull->SetMatrix("ViewProj", viewProj.m);
        matLow->SetMatrix("ViewProj", viewProj.m);

        scene.Each<HLIB::Engine::Components::MeshRenderer>([&](Entity e, HLIB::Engine::Components::MeshRenderer& mr) {
            Mat4 world = scene.WorldMatrix(e);
            bool isGround = mr.mesh == "ground";
            bool nearCam = false;
            if (!isGround) {
                Vec3 center;
                float radius;
                HLIB::Engine::Rendering::BoxSphere(world, center, radius);
                if (!frustum.SphereVisible(center, radius)) { ++culled; return; }
                nearCam = HLIB::Engine::Core::Length(center - eye) < lodDistance;
            }
            HLIB::Engine::API::Material& m = nearCam ? *matFull : *matLow;
            m.SetMatrix("Model", world.m);
            m.SetVector("BaseColor", {mr.color[0], mr.color[1], mr.color[2], 1});
            m.SetFloat("WindowGlow", mr.color[3]);
            app.Draw(isGround ? *groundMesh : nearCam ? *mesh0 : *mesh1, m);
            if (!isGround) (nearCam ? lod0Draws : lod1Draws)++;
        });
        app.Render();
        app.EndFrame();
        cpuMsSum += app.Stats().cpuFrameMs;
    }

    uint64_t frames = app.Stats().frameIndex;
    std::printf("Prototype 001: %llu frames on %s (%s), %zu entities, %u draws/frame, avg CPU frame %.2f ms, LOD0 %llu, LOD1 %llu, culled %llu draws\n",
                (unsigned long long)frames, HLIB::Engine::API::ToString(app.ActiveBackend()), app.DeviceName().c_str(), scene.Count(), app.Stats().drawCalls,
                frames ? cpuMsSum / (double)frames : 0.0, (unsigned long long)lod0Draws, (unsigned long long)lod1Draws, (unsigned long long)culled);
    if (!screenshot.empty()) {
        auto px = app.Screenshot();
        if (!px || !WritePpm(screenshot, px.Value(), app.Width(), app.Height())) { std::fprintf(stderr, "screenshot failed\n"); return 1; }
        std::printf("wrote %s\n", screenshot.c_str());
    }
    app.Shutdown();
    return 0;
}
