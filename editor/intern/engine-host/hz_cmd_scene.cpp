// HENGINE Core - the editor's scene commands (ported from scripts/__boot__.py): meshes and polygon meshes with their UVs,
// materials (raster GLSL with its compile status, path-tracer materials for Aetheris and Volcane), textures, rig (skin, pose,
// bones, weights), hidden / icon / render flags, parenting, removal, lights and their icons, VFX, World tiles, weather, sky,
// the Time object, particles (the emitter and particle clouds), X-ray, and the scene readback for project save.
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <string>
#include <thread>
#include <vector>

#include "hz_game.h"
#include "hz_hrender.h"
#include "hz_ipc.h"
#include "hz_scene.h"
#include "hz_state.h"
#include "hz_viewport_api.h"

namespace hz {

SceneRegistry g_scene;

using hzjson::Value;

// ── helpers ──
static std::vector<float> Floats(const Value& v) {
    std::vector<float> out;
    if (!v.IsArray()) return out;
    out.reserve(v.arr.size());
    for (const Value& x : v.arr) out.push_back((float)x.Num(0));
    return out;
}

static std::vector<int> Ints(const Value& v) {
    std::vector<int> out;
    if (!v.IsArray()) return out;
    out.reserve(v.arr.size());
    for (const Value& x : v.arr) out.push_back((int)x.Num(0));
    return out;
}

// [r, g, b] with a fallback for missing channels
static void Rgb(const Value& v, float d0, float d1, float d2, float out[3]) {
    out[0] = d0; out[1] = d1; out[2] = d2;
    for (size_t i = 0; i < 3 && v.IsArray() && i < v.arr.size(); ++i) out[i] = (float)v.arr[i].Num(out[i]);
}

static bool ReadFile(const std::string& path, std::vector<unsigned char>& out, size_t limit = (size_t)-1) {
    std::ifstream f(std::filesystem::u8path(path), std::ios::binary);
    if (!f) return false;
    f.seekg(0, std::ios::end);
    size_t size = std::min((size_t)f.tellg(), limit);
    f.seekg(0);
    out.resize(size);
    return size == 0 || (bool)f.read((char*)out.data(), (std::streamsize)size);
}

static bool Base64Decode(const std::string& in, std::vector<unsigned char>& out) {
    static int table[256];
    static bool init = false;
    if (!init) {
        for (int& t : table) t = -1;
        const char* a = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        for (int i = 0; i < 64; ++i) table[(unsigned char)a[i]] = i;
        init = true;
    }
    out.clear();
    out.reserve(in.size() * 3 / 4);
    unsigned buf = 0;
    int bits = 0;
    for (unsigned char c : in) {
        if (c == '=' || c == '\n' || c == '\r') continue;
        int v = table[c];
        if (v < 0) return false;
        buf = (buf << 6) | (unsigned)v;
        bits += 6;
        if (bits >= 8) { bits -= 8; out.push_back((unsigned char)((buf >> bits) & 0xFF)); }
    }
    return true;
}

static void SetEntityUVs(const std::string& id, const Value& uvs) {
    if (!g_vp.SetEntityUVs || uvs.type == Value::Null) return;
    std::vector<float> uv = Floats(uvs);   // 2 floats per triangle corner, or [] for box projection
    float dummy = 0;
    g_vp.SetEntityUVs(id.c_str(), uv.empty() ? &dummy : uv.data(), (int)uv.size());
}

static std::string Fixed(double v, int decimals) {
    char buf[48];
    std::snprintf(buf, sizeof buf, "%.*f", decimals, v);
    std::string s = buf;   // trim trailing zeros like Python's round() output
    if (s.find('.') != std::string::npos) {
        while (!s.empty() && s.back() == '0') s.pop_back();
        if (!s.empty() && s.back() == '.') s += '0';
    }
    return s;
}

// the particle emitter: the editor sends any subset of these and the whole set is re-applied
struct EmitterState {
    bool enabled = false, playing = true, additive = true, collide = true;
    float rate = 120, speed = 3, spread = 20, gravity = -9.8f, lifetime = 2, size = 0.08f;
    float colorStart[4] = {1.0f, 0.75f, 0.25f, 1.0f}, colorEnd[4] = {0.9f, 0.15f, 0.05f, 0.0f}, position[3] = {0.0f, 1.2f, 0.0f};
};
static EmitterState g_emitter;
static std::mutex g_emitterMutex;

static void EmitEmitterStatus() {
    if (!g_vp.GetParticleStats) return;
    float lo[3], hi[3];
    int count = g_vp.GetParticleStats(lo, hi);
    bool en, pl;
    { std::lock_guard<std::mutex> lock(g_emitterMutex); en = g_emitter.enabled; pl = g_emitter.playing; }
    Emit(std::string("{\"type\": \"emitter_status\", \"enabled\": ") + (en ? "true" : "false") + ", \"playing\": " + (pl ? "true" : "false") +
         ", \"count\": " + std::to_string(count) + "}");
}

void PushVfx(const Value& d) {
    std::string id = d.Str("id", "");
    {
        std::lock_guard<std::mutex> lock(g_scene.mutex);
        g_scene.vfxSettings[id] = d;
    }
    if (!g_vp.SetVfx) return;
    float c[3];
    Rgb(d["color"], 1, 1, 1, c);
    g_vp.SetVfx(id.c_str(), d.Int("kind", 1), d.Int("mode", 1), d.Str("target", "").c_str(), c[0], c[1], c[2], (float)d.Num("intensity", 1),
                (float)d.Num("size", 1), (float)d.Num("speed", 1), (float)d.Num("rate", 12), d.Truthy("playing", true) ? 1 : 0,
                d.Str("source", "").c_str(), d.Truthy("aura", false) ? 1 : 0, (float)d.Num("inner_glow", 1), (float)d.Num("outer_glow", 1));
}

void RegisterSceneCommands() {
    // ── geometry ──
    Register("ipc_set_poly", [](const Value& m) {   // {"entity_id", "verts", "face_sizes", "indices", "selection"?, "uvs"?}
        const Value& d = m.DataOrSelf();
        std::string id = d.Str("entity_id", "");
        std::vector<float> verts = Floats(d["verts"]);
        std::vector<int> sizes = Ints(d["face_sizes"]), idx = Ints(d["indices"]);
        if (!g_vp.SetEntityPoly) { EmitLog("ipc_set_poly ignored: loaded viewport DLL has no polygon meshes"); return; }
        if (id.empty() || verts.empty()) return;
        std::vector<unsigned char> sel;
        const Value& s = d["selection"];
        if (s.IsArray() && s.arr.size() == verts.size() / 3)
            for (const Value& x : s.arr) sel.push_back(x.Truthy(false) ? 1 : 0);
        int fcount = (int)sizes.size();
        if (sizes.empty()) sizes.push_back(0);
        if (idx.empty()) idx.push_back(0);
        int ok = g_vp.SetEntityPoly(id.c_str(), verts.data(), (int)(verts.size() / 3), sizes.data(), fcount,
                                    idx.data(), sel.empty() ? nullptr : sel.data());
        if (!ok) EmitLog("Polygon mesh REJECTED for " + id);
        else SetEntityUVs(id, d["uvs"]);
    });
    Register("ipc_set_mesh", [](const Value& m) {   // {"entity_id", "verts": [x,y,z,...], "faces": [i,j,k,...], "uvs"?} (local space)
        const Value& d = m.DataOrSelf();
        std::string id = d.Str("entity_id", "");
        std::vector<float> verts = Floats(d["verts"]);
        std::vector<int> faces = Ints(d["faces"]);
        if (!g_vp.SetEntityMesh) { EmitLog("ipc_set_mesh ignored: loaded viewport DLL has no mesh upload"); return; }
        if (id.empty() || verts.empty() || faces.empty()) { EmitLog("ipc_set_mesh ignored: entity_id, verts and faces are required"); return; }
        int ok = g_vp.SetEntityMesh(id.c_str(), verts.data(), (int)(verts.size() / 3), faces.data(), (int)(faces.size() / 3));
        if (ok) SetEntityUVs(id, d["uvs"]);
        EmitLog("Mesh " + std::string(ok ? "updated" : "REJECTED") + " for " + id + ": " + std::to_string(verts.size() / 3) + " verts, " +
                std::to_string(faces.size() / 3) + " faces");
    });

    // ── materials and textures ──
    // {"entity_id", "glsl"}: a snippet defining hz_material() ("" = the plain colour). The viewport compiles it on its next frame,
    // so the result is polled for and reported as "material_status".
    Register("ipc_set_material", [](const Value& m) {
        const Value& d = m.DataOrSelf();
        std::string id = d.Str("entity_id", ""), glsl = d.Str("glsl", "");
        auto status = [&](bool ok, const std::string& err) {
            Emit("{\"type\": \"material_status\", \"entity_id\": " + hzjson::Quote(id) + ", \"ok\": " + (ok ? "true" : "false") +
                 ", \"error\": " + hzjson::Quote(err) + "}");
        };
        if (!g_vp.SetEntityMaterial) { status(false, "loaded viewport DLL has no material support"); return; }
        if (!g_vp.SetEntityMaterial(id.c_str(), glsl.c_str())) { status(false, "unknown entity '" + id + "'"); return; }
        std::thread([id] {
            char buf[2048] = {};
            int st = 1;
            for (int i = 0; i < 100; ++i) {   // up to ~2 s for the render thread to get to it
                st = g_vp.GetMaterialStatus ? g_vp.GetMaterialStatus(id.c_str(), buf, (int)sizeof buf) : 0;
                if (st != 1) break;
                std::this_thread::sleep_for(std::chrono::milliseconds(20));
            }
            std::string err = buf;
            while (!err.empty() && (err.back() == ' ' || err.back() == '\n' || err.back() == '\r')) err.pop_back();
            if (st == 1) err = "not compiled yet (is the viewport rendering?)";
            bool ok = st == 0 || st == 2;
            Emit("{\"type\": \"material_status\", \"entity_id\": " + hzjson::Quote(id) + ", \"ok\": " + (ok ? "true" : "false") +
                 ", \"error\": " + hzjson::Quote(ok ? "" : err) + "}");
        }).detach();
    });
    // the path tracers' material (both Aetheris and Volcane) with the Aureon USR extras
    Register("ipc_set_pt_material", [](const Value& m) {
        const Value& d = m.DataOrSelf();
        std::string id = d.Str("entity_id", "");
        bool set = d.Truthy("set", true);
        float b[3], e[3];
        Rgb(d["base"], 0.8f, 0.8f, 0.8f, b);
        Rgb(d["emission"], 0, 0, 0, e);
        using Base = void (*)(const char*, int, float, float, float, float, float, float, float, float, int, float, float);
        using Ex = void (*)(const char*, float, float, float, float, float, float, float, float, float, int);
        const char* engines[2] = {"Aetheris", "Volcane"};
        for (const char* eng : engines) {
            auto baseFn = g_vp.Get<Base>((std::string(eng) + "_Viewport_SetEntityPTMaterial").c_str());
            auto exFn = g_vp.Get<Ex>((std::string(eng) + "_Viewport_SetEntityPTMaterialEx").c_str());
            if (!baseFn) continue;
            baseFn(id.c_str(), set ? 1 : 0, b[0], b[1], b[2], (float)d.Num("metallic", 0), (float)d.Num("roughness", 0.5), e[0], e[1], e[2],
                   d.Int("tex_slot", -1), (float)d.Num("transmission", 0), (float)d.Num("ior", 1.45));
            if (exFn && set)
                exFn(id.c_str(), (float)d.Num("sheen", 0), (float)d.Num("lustre", 0.5), (float)d.Num("microdetail", 0), (float)d.Num("subsurface", 0),
                     (float)d.Num("clearcoat", 0), (float)d.Num("coat_spread", 0.1), (float)d.Num("anisotropy", 0), (float)d.Num("alpha", 1),
                     (float)d.Num("clip", 0), d.Truthy("alpha_tex", false) ? 1 : 0);
        }
    });
    // {"entity_id", "slot": 0-3, "path": raw RGBA file from the editor ("" clears)}: int32 width, int32 height, then w*h*4 bytes
    Register("ipc_set_texture", [](const Value& m) {
        const Value& d = m.DataOrSelf();
        std::string id = d.Str("entity_id", ""), path = d.Str("path", "");
        int slot = d.Int("slot", 0);
        if (!g_vp.SetEntityTexture || id.empty()) return;
        if (path.empty()) { g_vp.SetEntityTexture(id.c_str(), slot, 0, 0, nullptr); return; }
        std::vector<unsigned char> raw;
        if (!ReadFile(path, raw) || raw.size() < 8) { EmitLog("Texture for " + id + " slot " + std::to_string(slot) + " failed: cannot read " + path); return; }
        int w = (int)(raw[0] | raw[1] << 8 | raw[2] << 16 | (unsigned)raw[3] << 24), h = (int)(raw[4] | raw[5] << 8 | raw[6] << 16 | (unsigned)raw[7] << 24);
        if (w <= 0 || h <= 0 || raw.size() < 8 + (size_t)w * h * 4) { EmitLog("Texture for " + id + " slot " + std::to_string(slot) + " failed: truncated texture file"); return; }
        g_vp.SetEntityTexture(id.c_str(), slot, w, h, raw.data() + 8);
    });

    // ── rig ──
    Register("ipc_set_skin", [](const Value& m) {
        const Value& d = m.DataOrSelf();
        if (!g_vp.SetEntitySkin) return;
        std::vector<int> idx = Ints(d["idx"]);
        std::vector<float> w = Floats(d["w"]);
        int n = (int)(idx.size() / 4);
        if (idx.empty()) idx.push_back(0);
        if (w.empty()) w.push_back(0);
        std::string id = d.Str("entity_id", "");
        if (!g_vp.SetEntitySkin(id.c_str(), idx.data(), w.data(), n))
            EmitLog("Skin rejected for " + id + ": " + std::to_string(n) + " vertices don't match the mesh");
    });
    Register("ipc_clear_skin", [](const Value& m) { if (g_vp.ClearEntitySkin) g_vp.ClearEntitySkin(m.Str("entity_id", "").c_str()); });
    Register("ipc_set_pose", [](const Value& m) {
        const Value& d = m.DataOrSelf();
        if (!g_vp.SetEntityPose) return;
        std::vector<float> mats = Floats(d["mats"]);
        float dummy = 0;
        g_vp.SetEntityPose(d.Str("entity_id", "").c_str(), mats.empty() ? &dummy : mats.data(), (int)(mats.size() / 16));
    });
    Register("ipc_set_bones", [](const Value& m) {
        const Value& d = m.DataOrSelf();
        if (!g_vp.SetEntityBones) return;
        std::vector<float> segs = Floats(d["segs"]);
        g_vp.SetEntityBones(d.Str("entity_id", "").c_str(), segs.empty() ? nullptr : segs.data(), (int)(segs.size() / 6), d.Int("active", -1));
    });
    Register("ipc_set_mask", [](const Value& m) {
        const Value& d = m.DataOrSelf();
        if (!g_vp.SetEntityMask) return;
        std::vector<float> vals = Floats(d["values"]);
        float dummy = 0;
        g_vp.SetEntityMask(d.Str("entity_id", "").c_str(), vals.empty() ? &dummy : vals.data(), (int)vals.size());
    });
    Register("ipc_weight_mode", [](const Value& m) {
        bool on = m.Truthy("on", false);
        { StateLock lock(g_stateMutex); g_state.weightOn = on; }
        if (g_vp.SetWeightViz) g_vp.SetWeightViz(on ? 1 : 0);
    });

    // ── entity flags, parenting, removal ──
    Register("ipc_set_entity_hidden", [](const Value& m) {   // the editor's delete of the built-in camera / sun
        const Value& d = m["data"];
        if (g_vp.SetEntityHidden && d.Truthy("entity_id", false)) g_vp.SetEntityHidden(d.Str("entity_id", "").c_str(), d.Truthy("hidden", false) ? 1 : 0);
    });
    Register("ipc_set_entity_icon_hidden", [](const Value& m) {
        const Value& d = m["data"];
        if (g_vp.SetEntityIconHidden && d.Truthy("entity_id", false)) g_vp.SetEntityIconHidden(d.Str("entity_id", "").c_str(), d.Truthy("hidden", false) ? 1 : 0);
    });
    Register("ipc_set_entity_render_hidden", [](const Value& m) {
        const Value& d = m["data"];
        if (g_vp.SetEntityRenderHidden && d.Truthy("entity_id", false)) g_vp.SetEntityRenderHidden(d.Str("entity_id", "").c_str(), d.Truthy("hidden", false) ? 1 : 0);
    });
    Register("ipc_set_entity_color", [](const Value& m) {
        const Value& d = m["data"];
        std::vector<float> c = Floats(d["color"]);
        if (g_vp.SetEntityColor && c.size() >= 3) g_vp.SetEntityColor(d.Str("entity_id", "").c_str(), c[0], c[1], c[2]);
    });
    Register("ipc_set_parent", [](const Value& m) {   // {"child", "parent"}: the scene hierarchy parent ("" = none)
        std::string child = m.Str("child", ""), parent = m.Str("parent", "");
        if (g_vp.SetParent && !child.empty()) g_vp.SetParent(child.c_str(), parent.c_str());
    });
    Register("ipc_remove_entity", [](const Value& m) {   // mesh objects only; the camera and light stay
        std::string id = m["data"].Str("entity_id", "");
        if (!g_vp.RemoveEntity || id.empty()) return;
        int removed = g_vp.RemoveEntity(id.c_str());
        StateLock lock(g_stateMutex);
        if (removed && g_state.selected == id) {
            g_state.selected.clear();
            Emit("{\"type\": \"selection_update\", \"entity_id\": \"SceneRoot\"}");
        }
    });
    Register("ipc_set_xray", [](const Value& m) { if (g_vp.SetXRay) g_vp.SetXRay(m.Truthy("enabled", false)); });

    // ── lights ──
    Register("ipc_set_light", [](const Value& m) {
        const Value& d = m["data"];
        if (!g_vp.SetLight) return;
        float c[3];
        Rgb(d["color"], 1, 1, 1, c);
        g_vp.SetLight(d.Str("id", "").c_str(), d.Int("light_type", 1), c[0], c[1], c[2], (float)d.Num("power", 1000), (float)d.Num("radius", 0.1),
                      (float)d.Num("spot", 45), (float)d.Num("blend", 0.15));
    });
    Register("ipc_set_light_icon", [](const Value& m) {   // {"kind", "width", "height", "rgba": base64}: rasterised icon SVGs
        const Value& d = m["data"];
        std::vector<unsigned char> px;
        int w = d.Int("width", 0), h = d.Int("height", 0);
        if (Base64Decode(d.Str("rgba", ""), px) && w > 0 && h > 0 && px.size() == (size_t)w * h * 4) {
            int kind = d.Int("kind", 1);
            HrNativeSetLightIcon(kind, px.data(), w, h);
            if (g_vp.SetLightIcon) g_vp.SetLightIcon(kind, px.data(), w, h);
        }
    });

    // ── VFX and World tiles ──
    Register("ipc_set_vfx", [](const Value& m) {
        const Value& d = m["data"];
        if (d.Truthy("name", false)) {
            std::lock_guard<std::mutex> lock(g_scene.mutex);
            g_scene.vfxIdByName[d.Str("name", "")] = d.Str("id", "");
        }
        PushVfx(d);
    });
    Register("ipc_vfx_strike", [](const Value& m) {
        std::string id = m["data"].Str("id", "");
        {
            std::lock_guard<std::mutex> lock(g_scene.mutex);
            auto it = g_scene.vfxIdByName.find(id);
            if (it != g_scene.vfxIdByName.end()) id = it->second;
        }
        if (g_vp.VfxStrike) g_vp.VfxStrike(id.c_str());
    });
    Register("ipc_set_world", [](const Value& m) {   // kind 1 Ocean 2 Mountain 3 Landscape; params: 17 floats
        const Value& d = m["data"];
        if (!g_vp.SetWorld) return;
        float pr[17] = {};
        std::vector<float> p = Floats(d["params"]);
        for (size_t i = 0; i < 17 && i < p.size(); ++i) pr[i] = p[i];
        g_vp.SetWorld(d.Str("id", "").c_str(), d.Int("kind", 3), d.Int("seed", 1), d.Int("count", 1), d.Truthy("blend", false) ? 1 : 0,
                      d.Truthy("visible", true) ? 1 : 0, pr);
    });

    // ── sky, weather, time ──
    Register("ipc_set_sky", [](const Value& m) {
        if (g_vp.SetSkyParams)
            g_vp.SetSkyParams((float)m.Num("coverage", 0.5), (float)m.Num("density", 1.2), (float)m.Num("speed", 1.0), m.Truthy("enabled", true) ? 1 : 0);
        if (g_vp.SetCloudAnimation) g_vp.SetCloudAnimation(m.Truthy("animate", false));
        if (g_vp.SetCloudHeight && m.Has("height")) g_vp.SetCloudHeight((float)m.Num("height", 1.5));
    });
    Register("ipc_set_weather", [](const Value& m) {
        const Value& d = m.DataOrSelf();
        auto F = [&](const char* k, double def) { return (float)d.Num(k, def); };
        auto B = [&](const char* k, bool def) { return d.Truthy(k, def) ? 1 : 0; };
        if (g_vp.SetWeather)
            g_vp.SetWeather(B("rain", false), F("rain_intensity", 0.6), F("rain_speed", 18), F("rain_wind", 2), F("rain_length", 0.7), F("rain_opacity", 0.55),
                            B("rain_realistic", false), B("snow", false), F("snow_intensity", 0.5), F("snow_speed", 1.4), F("snow_wind", 0.6),
                            F("snow_size", 0.05), F("snow_turbulence", 0.6), B("lightning", false), F("lightning_rate", 6), F("lightning_brightness", 1),
                            F("lightning_radius", 80));
        if (g_vp.SetLightningStyle) g_vp.SetLightningStyle(d.Int("lightning_style", 0));
        if (g_vp.SetLightningGlow) g_vp.SetLightningGlow(F("lightning_glow", 1), F("lightning_outer_glow", 1));
        if (g_vp.SetLightningColor) {
            float lc[3];
            Rgb(d["lightning_color"], 0.55f, 0.75f, 1.0f, lc);
            g_vp.SetLightningColor(lc[0], lc[1], lc[2]);
        }
        if (g_vp.SetWeatherWind) g_vp.SetWeatherWind(B("wind", false), F("wind_speed", 5), F("wind_direction", 0), F("wind_gust", 0.3), F("wind_turbulence", 0.2));
        if (g_vp.SetMoon) {
            float mc[3];
            Rgb(d["moon_color"], 0.55f, 0.68f, 1.0f, mc);
            g_vp.SetMoon(B("moon", true), F("moon_intensity", 1), mc[0], mc[1], mc[2], F("moon_size", 1), F("moon_phase", 0.35), F("moon_glow", 1), F("stars", 1));
        }
        if (g_vp.SetTornado)
            g_vp.SetTornado(B("tornado", false), F("tornado_radius", 30), F("tornado_height", 300), F("tornado_speed", 1), F("tornado_debris", 1), F("tornado_intensity", 1));
        if (g_vp.SetTornadoExt) {
            float tc[3];
            Rgb(d["tornado_color"], 0.22f, 0.20f, 0.18f, tc);
            g_vp.SetTornadoExt(B("tornado_follow", false), F("tornado_travel", 1), F("tornado_power", 1), tc[0], tc[1], tc[2], F("tornado_wind_x", 0), F("tornado_wind_z", 0));
        }
        if (g_vp.SetStorm)
            g_vp.SetStorm(B("storm", false), d.Int("storm_type", 1), F("storm_size", 25), F("storm_eye", 0), F("storm_intensity", 0.8), F("storm_spin", 1),
                          F("storm_darkness", 1), F("storm_x", 0), F("storm_z", 0));
        if (g_vp.SetWeatherFog)
            g_vp.SetWeatherFog(B("fog", false), F("fog_density", 0.4), F("fog_height", 12), F("fog_noise", 0.6), F("fog_wind", 1), F("fog_scatter", 0.6));
    });
    Register("ipc_set_time", [](const Value& m) {   // the Time object: base speed, pause / reverse / loop, the speed graph
        const Value& d = m.DataOrSelf();
        if (!g_vp.SetTime) return;
        std::vector<float> flat;
        const Value& pts = d["points"];
        if (pts.IsArray())
            for (const Value& p : pts.arr)
                if (p.IsArray() && p.arr.size() >= 2) { flat.push_back((float)p.arr[0].Num(0)); flat.push_back((float)p.arr[1].Num(1)); }
        size_t n = flat.size() / 2;
        while (flat.size() < 2) flat.push_back(0.0f);
        g_vp.SetTime(d.Truthy("on", false) ? 1 : 0, (float)d.Num("scale", 1), d.Truthy("paused", false) ? 1 : 0, d.Truthy("reverse", false) ? 1 : 0,
                     d.Truthy("loop", true) ? 1 : 0, (float)d.Num("duration", 10), flat.data(), (int)n);
    });

    // ── particles ──
    Register("ipc_set_emitter", [](const Value& m) {   // any subset of the emitter's settings, plus "reset": true
        const Value& d = m.DataOrSelf();
        if (!g_vp.SetEmitterParams) { EmitLog("ipc_set_emitter ignored: loaded viewport DLL has no particles"); return; }
        EmitterState e;
        {
            std::lock_guard<std::mutex> lock(g_emitterMutex);
            EmitterState& s = g_emitter;
            if (d.Has("enabled")) s.enabled = d.Truthy("enabled", false);
            if (d.Has("playing")) s.playing = d.Truthy("playing", true);
            if (d.Has("additive")) s.additive = d.Truthy("additive", true);
            if (d.Has("collide")) s.collide = d.Truthy("collide", true);
            if (d.Has("rate")) s.rate = (float)d.Num("rate", s.rate);
            if (d.Has("speed")) s.speed = (float)d.Num("speed", s.speed);
            if (d.Has("spread")) s.spread = (float)d.Num("spread", s.spread);
            if (d.Has("gravity")) s.gravity = (float)d.Num("gravity", s.gravity);
            if (d.Has("lifetime")) s.lifetime = (float)d.Num("lifetime", s.lifetime);
            if (d.Has("size")) s.size = (float)d.Num("size", s.size);
            auto vec = [&](const char* k, float* out, size_t n) {
                std::vector<float> v = Floats(d[k]);
                for (size_t i = 0; i < n && i < v.size(); ++i) out[i] = v[i];
            };
            vec("color_start", s.colorStart, 4);
            vec("color_end", s.colorEnd, 4);
            vec("position", s.position, 3);
            e = s;
        }
        g_vp.SetEmitterParams(e.rate, e.speed, e.spread, e.gravity, e.lifetime, e.size, e.colorStart, e.colorEnd, e.additive ? 1 : 0, e.collide ? 1 : 0);
        if (g_vp.SetEmitterPosition) g_vp.SetEmitterPosition(e.position[0], e.position[1], e.position[2]);
        if (g_vp.SetEmitterState) g_vp.SetEmitterState(e.enabled ? 1 : 0, e.playing ? 1 : 0);
        if (d.Truthy("reset", false) && g_vp.ResetParticles) g_vp.ResetParticles();
        EmitEmitterStatus();
    });
    Register("ipc_get_emitter_status", [](const Value&) { EmitEmitterStatus(); });
    // {"slot", "path": raw file of count * 8 float32 (x y z size r g b a), "count", "additive"}; count 0 removes the cloud
    Register("ipc_set_particles", [](const Value& m) {
        const Value& d = m.DataOrSelf();
        if (!g_vp.SetParticleCloud) return;
        int slot = d.Int("slot", 0), count = d.Int("count", 0);
        if (count <= 0) { g_vp.SetParticleCloud(slot, nullptr, 0, 0); return; }
        std::vector<unsigned char> raw;
        if (!ReadFile(d.Str("path", ""), raw, (size_t)count * 32)) { EmitLog("Particles slot " + std::to_string(slot) + " failed: cannot read the file"); return; }
        count = (int)(raw.size() / 32);
        std::vector<float> buf((size_t)count * 8);
        std::memcpy(buf.data(), raw.data(), (size_t)count * 32);
        g_vp.SetParticleCloud(slot, buf.data(), count, d.Truthy("additive", false) ? 1 : 0);
    });

    // ── scene readback for project save: {"type": "scene_state", "entities": {id: [px..sz]}, "camera": [8]} ──
    Register("ipc_get_scene", [](const Value&) {
        if (!g_vp.GetEntityCount || !g_vp.GetEntityId) return;
        std::string o = "{\"type\": \"scene_state\", \"entities\": {";
        int n = g_vp.GetEntityCount();
        bool first = true;
        for (int i = 0; i < n; ++i) {
            char id[128] = {};
            if (!g_vp.GetEntityId(i, id, (int)sizeof id)) continue;
            float v[9] = {0, 0, 0, 0, 0, 0, 1, 1, 1};
            if (!GameSnapshotTransform(id, v) && g_vp.GetTransform)   // saving mid-play stores the pre-play scene
                g_vp.GetTransform(id, &v[0], &v[1], &v[2], &v[3], &v[4], &v[5], &v[6], &v[7], &v[8]);
            o += std::string(first ? "" : ", ") + hzjson::Quote(id) + ": [";
            for (int k = 0; k < 9; ++k) { char b[32]; std::snprintf(b, sizeof b, "%.9g", (double)v[k]); o += std::string(k ? ", " : "") + b; }
            o += "]";
            first = false;
        }
        o += "}";
        if (g_vp.GetCamera) {
            float c[8] = {};
            g_vp.GetCamera(c);
            o += ", \"camera\": [";
            for (int k = 0; k < 8; ++k) o += std::string(k ? ", " : "") + Fixed(c[k], 5);
            o += "]";
        }
        Emit(o + "}");
    });
}

}  // namespace hz
