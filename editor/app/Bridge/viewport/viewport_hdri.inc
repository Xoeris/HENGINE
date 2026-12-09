// HDRI world lighting for the path tracers (included by hengine_viewport.cpp, before viewport_aetheris.inc).
// Loads a Radiance .hdr (RGBE, flat or new-style RLE) equirectangular image; when one is set, Aetheris and
// Volcane light the scene with it instead of the physical sky + sun. The raster (Shaded) sky is unchanged.
#include <fstream>
#include <sstream>

static struct HdriState {
    bool on = false;
    std::string path;
    int w = 0, h = 0;
    std::vector<float> rgb;       // w * h * 3, linear radiance, rows top-down
    float strength = 1.0f;
    float rotDeg = 0.0f;          // turns the image around the up axis
    uint64_t rev = 0;             // bumps on every change so progressive renders restart
} g_hdri;

// Radiance RGBE reader. Returns false (and leaves 'out' empty) on anything it doesn't understand.
static bool LoadRadianceHdr(const std::string& path, int& w, int& h, std::vector<float>& out) {
    out.clear(); w = h = 0;
    std::ifstream f(path, std::ios::binary);
    if (!f) return false;
    std::string line;
    if (!std::getline(f, line) || line.rfind("#?", 0) != 0) return false;
    bool rgbe = true;
    while (std::getline(f, line)) {                       // header ends at an empty line
        if (!line.empty() && line.back() == '\r') line.pop_back();
        if (line.empty()) break;
        if (line.rfind("FORMAT=", 0) == 0) rgbe = line == "FORMAT=32-bit_rle_rgbe";
    }
    if (!rgbe || !std::getline(f, line)) return false;
    // resolution line, e.g. "-Y 1024 +X 2048" (istringstream: the viewport builds with /sdl, which rejects sscanf)
    std::string ya, xa;
    std::istringstream res(line);
    if (!(res >> ya >> h >> xa >> w)) { w = h = 0; return false; }
    bool flipY = ya == "+Y";                              // "-Y h +X w" is the usual top-down layout
    if (xa != "+X" || (ya != "-Y" && ya != "+Y") || w <= 0 || h <= 0 || w > 32768 || h > 32768) { w = h = 0; return false; }

    std::vector<unsigned char> scan((size_t)w * 4);
    out.resize((size_t)w * h * 3);
    for (int y = 0; y < h; ++y) {
        unsigned char head[4];
        if (!f.read(reinterpret_cast<char*>(head), 4)) { out.clear(); return false; }
        if (w >= 8 && w < 32768 && head[0] == 2 && head[1] == 2 && ((head[2] << 8) | head[3]) == w && !(head[2] & 0x80)) {
            // new-style RLE: the four channels are stored one after another, each run-length encoded
            for (int c = 0; c < 4; ++c) {
                int x = 0;
                while (x < w) {
                    int n = f.get();
                    if (n == EOF) { out.clear(); return false; }
                    if (n > 128) {
                        n -= 128;
                        int v = f.get();
                        if (v == EOF || x + n > w) { out.clear(); return false; }
                        for (int i = 0; i < n; ++i) scan[(size_t)(x++) * 4 + c] = (unsigned char)v;
                    } else {
                        if (n == 0 || x + n > w) { out.clear(); return false; }
                        for (int i = 0; i < n; ++i) {
                            int v = f.get();
                            if (v == EOF) { out.clear(); return false; }
                            scan[(size_t)(x++) * 4 + c] = (unsigned char)v;
                        }
                    }
                }
            }
        } else {
            // flat pixels (the 4 bytes already read are the first pixel)
            std::memcpy(scan.data(), head, 4);
            if (w > 1 && !f.read(reinterpret_cast<char*>(scan.data() + 4), (std::streamsize)(w - 1) * 4)) { out.clear(); return false; }
        }
        int row = flipY ? h - 1 - y : y;
        for (int x = 0; x < w; ++x) {
            const unsigned char* p = &scan[(size_t)x * 4];
            float k = p[3] ? std::ldexp(1.0f, (int)p[3] - (128 + 8)) : 0.0f;
            float* o = &out[((size_t)row * w + x) * 3];
            o[0] = p[0] * k; o[1] = p[1] * k; o[2] = p[2] * k;
        }
    }
    return true;
}

// Bilinear sample at equirect (u, v) in [0,1] (u wraps).
static V3 HdriSample(float u, float v) {
    const HdriState& H = g_hdri;
    u = u - std::floor(u);
    float fx = u * H.w - 0.5f, fy = std::clamp(v, 0.0f, 1.0f) * H.h - 0.5f;
    int x0 = (int)std::floor(fx), y0 = (int)std::floor(fy);
    float tx = fx - x0, ty = fy - y0;
    auto px = [&](int x, int y) {
        x = ((x % H.w) + H.w) % H.w; y = std::clamp(y, 0, H.h - 1);
        const float* p = &H.rgb[((size_t)y * H.w + x) * 3];
        return v3(p[0], p[1], p[2]);
    };
    V3 a = px(x0, y0) * (1 - tx) + px(x0 + 1, y0) * tx;
    V3 b = px(x0, y0 + 1) * (1 - tx) + px(x0 + 1, y0 + 1) * tx;
    return (a * (1 - ty) + b * ty) * H.strength;
}

// Fill a path tracer's lat-long environment (same (u, v) layout as the sky bake: v = 0 is straight up)
// from the HDRI. Returns false when no HDRI is active, so the caller keeps its physical sky.
template <class EnvV3>
static bool FillEnvFromHdri(std::vector<EnvV3>& env, int envW, int envH) {
    if (!g_hdri.on || g_hdri.rgb.empty()) return false;
    float rot = g_hdri.rotDeg / 360.0f;
    for (int y = 0; y < envH; ++y)
        for (int x = 0; x < envW; ++x) {
            V3 c = HdriSample((x + 0.5f) / envW + rot, (y + 0.5f) / envH);
            auto& e = env[(size_t)y * envW + x];
            e.x = c.x; e.y = c.y; e.z = c.z;
        }
    return true;
}

// Raster (Shaded / Material) lighting from the HDRI: the scene shader only knows a hemisphere ambient
// (sky up / ground down) and one sun, so the image is reduced to exactly that: cosine-weighted irradiance
// of the upper and lower halves, and its brightest spot as the sun (irradiance of a 6 degree cap around it).
static struct { uint64_t rev = ~0ull; V3 up, down, sunDir, sunCol; } g_hdriLight;

static void UpdateHdriLight() {
    if (g_hdriLight.rev == g_hdri.rev || g_hdri.rgb.empty()) return;
    const HdriState& H = g_hdri;
    const float PI = 3.14159265f;
    int sx = std::max(1, H.w / 256), sy = std::max(1, H.h / 128);   // ~256 x 128 samples is plenty
    V3 up{}, down{};
    float best = -1; V3 bestDir = v3(0, 1, 0);
    auto dirAt = [&](int x, int y) {
        float u = (x + 0.5f) / H.w - H.rotDeg / 360.0f, v = (y + 0.5f) / H.h;
        float th = v * PI, ph = (u - 0.5f) * 2 * PI;
        return v3(std::sin(th) * std::cos(ph), std::cos(th), std::sin(th) * std::sin(ph));
    };
    for (int y = 0; y < H.h; y += sy)
        for (int x = 0; x < H.w; x += sx) {
            const float* p = &H.rgb[((size_t)y * H.w + x) * 3];
            V3 L = v3(p[0], p[1], p[2]) * H.strength;
            V3 d = dirAt(x, y);
            float dw = (2 * PI / H.w * sx) * (PI / H.h * sy) * std::sin((y + 0.5f) / H.h * PI);   // solid angle
            if (d.y > 0) up = up + L * (d.y * dw / PI); else down = down + L * (-d.y * dw / PI);
            float lum = 0.2126f * L.x + 0.7152f * L.y + 0.0722f * L.z;
            if (lum > best) { best = lum; bestDir = d; }
        }
    V3 sun{};
    const float cap = std::cos(6.0f * PI / 180.0f);
    for (int y = 0; y < H.h; y += sy)
        for (int x = 0; x < H.w; x += sx) {
            V3 d = dirAt(x, y);
            if (d.x * bestDir.x + d.y * bestDir.y + d.z * bestDir.z < cap) continue;
            const float* p = &H.rgb[((size_t)y * H.w + x) * 3];
            float dw = (2 * PI / H.w * sx) * (PI / H.h * sy) * std::sin((y + 0.5f) / H.h * PI);
            sun = sun + v3(p[0], p[1], p[2]) * (H.strength * dw);
        }
    g_hdriLight.up = up; g_hdriLight.down = down;
    g_hdriLight.sunDir = bestDir; g_hdriLight.sunCol = sun;
    g_hdriLight.rev = H.rev;
}

extern "C" {

// path "" (or null) turns the HDRI off. Returns 1 when the file loaded (or when turning off), 0 on a bad file.
__declspec(dllexport) int Aetheris_Viewport_SetHdri(const char* path, float strength, float rotDeg) {
    std::string p = path ? path : "";
    std::vector<float> rgb;
    int w = 0, h = 0;
    bool ok = true;
    bool reload = !p.empty();
    {
        std::lock_guard<std::mutex> lock(g_mutex);
        reload = reload && (p != g_hdri.path || g_hdri.rgb.empty());
    }
    if (reload) ok = LoadRadianceHdr(p, w, h, rgb);   // outside the lock: big files take a moment
    std::lock_guard<std::mutex> lock(g_mutex);
    if (p.empty()) { g_hdri.on = false; g_hdri.path.clear(); g_hdri.rgb.clear(); g_hdri.rgb.shrink_to_fit(); }
    else if (reload) {
        if (!ok) { g_hdri.on = false; ++g_hdri.rev; return 0; }
        g_hdri.path = p; g_hdri.w = w; g_hdri.h = h; g_hdri.rgb = std::move(rgb); g_hdri.on = true;
    }
    if (std::isfinite(strength) && strength >= 0) g_hdri.strength = strength;
    if (std::isfinite(rotDeg)) g_hdri.rotDeg = rotDeg;
    ++g_hdri.rev;
    return 1;
}

}  // extern "C"
