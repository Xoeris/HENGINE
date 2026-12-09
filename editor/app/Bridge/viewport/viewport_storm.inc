// Tornado (included by hengine_viewport.cpp after viewport_vfx.inc) and the exports of the Storm and Time objects.
//
// The Tornado is a rotating funnel built from GPU particles, computed from the particle id and the clock (no simulation state):
//   layer 0  the funnel: dust and cloud on a wall that is narrow at the ground and flares toward the top, turning faster near the
//            ground, swaying along its length
//   layer 2  the dust skirt: a wide ring of dust at the base, spiralling outward
//   debris   solid, lit chunks (boards, slabs, rubble) thrown around the lower part: real 3D boxes, tumbling as they orbit
// It stands where the Tornado object's icon is (on the ground below it), reaches from the ground to the cloud base unless a height is
// set (the same span as a Lightning bolt), and with Follow Wind it travels along the wind and meanders. The Storm object has no
// geometry of its own: the editor drives the weather from it, and the sky shader (viewport_sky.inc) shapes the clouds.
// The Time object (the scene clock, g_clock in hengine_viewport.cpp) is set from here too.

struct TornadoParams {
    bool on = false;
    float radius = 30, height = 0, speed = 1, debris = 1, intensity = 1;   // height 0 = from the cloud base to the ground
    float power = 1;                                                      // how hard it pulls light objects (the physics)
    bool follow = false; float travel = 1, windX = 0, windZ = 0;          // Follow Wind: moves along the (mean) wind at half its speed
    float color[3] = {0.22f, 0.20f, 0.18f};
    double t0 = 0;                                                        // the scene time its travel started at
};
static TornadoParams g_tornado;
static GLuint g_tornadoProg = 0, g_debrisProg = 0;

static float TornadoHeightNow() {
    if (g_tornado.height >= 1.0f) return g_tornado.height;
    return g_vp.cloudHeight * 1000.0f;   // the cloud base (the sky shader's cloud layer starts there): the funnel reaches the clouds
}

// where the funnel stands at scene time t seconds since it started, and how much of it is there (it dissolves at the end of a run)
static void TornadoCenterAt(const Entity& te, double t, float& x, float& z, float& fade) {
    x = te.pos.x; z = te.pos.z; fade = 1.0f;
    if (!g_tornado.follow) return;
    float wl = std::sqrt(g_tornado.windX * g_tornado.windX + g_tornado.windZ * g_tornado.windZ);
    if (wl < 0.05f) return;
    float dx = g_tornado.windX / wl, dz = g_tornado.windZ / wl;
    const double range = 1500.0;
    double dist = wl * 0.5 * g_tornado.travel * std::max(t, 0.0);
    double life = std::fmod(dist, range) / range;
    auto sm = [](double a, double b, double v) { double k = std::clamp((v - a) / (b - a), 0.0, 1.0); return k * k * (3.0 - 2.0 * k); };
    fade = (float)(sm(0.0, 0.03, life) * (1.0 - sm(0.95, 1.0, life)));
    double mea = std::sin(t * 0.09 + 1.3) * g_tornado.radius * 1.2 + std::sin(t * 0.23) * g_tornado.radius * 0.5;
    x += (float)(dx * life * range - dz * mea); z += (float)(dz * life * range + dx * mea);
}

bool GetTornadoLocked(float* out) {
    if (!out || !g_tornado.on) return false;
    Entity* te = g_vp.Find("TornadoNode");
    if (!te || te->hidden) return false;
    float cx, cz, fade;
    TornadoCenterAt(*te, SceneNow() - g_tornado.t0, cx, cz, fade);
    out[0] = cx / 1000.0f; out[1] = g_tornado.radius / 1000.0f; out[2] = cz / 1000.0f; 
    out[3] = fade * g_tornado.power * std::max(g_tornado.intensity, 0.5f);
    return true;
}

bool GetTornadoSkyLocked(V3 eye, float* outCenterReach, float* outAnimPower) {
    if (!outCenterReach || !outAnimPower || !g_tornado.on) return false;
    Entity* te = g_vp.Find("TornadoNode");
    if (!te || te->hidden) return false;
    float cx, cz, fade;
    TornadoCenterAt(*te, SceneNow() - g_tornado.t0, cx, cz, fade);
    if (fade < 0.01f) return false;

    // Center relative to camera eye in km (matches q.xz in sky raymarcher)
    outCenterReach[0] = (cx - eye.x) / 1000.0f;
    // Reach of cloud mesocyclone in km (2.2km to 5.5km)
    outCenterReach[1] = std::clamp(g_tornado.radius * 0.04f + 2.2f, 1.8f, 5.5f);
    outCenterReach[2] = (cz - eye.z) / 1000.0f;
    outCenterReach[3] = std::clamp(g_tornado.radius / 1000.0f, 0.02f, 0.4f);

    double now = SceneNow();
    float t = (float)std::fmod(now, 3600.0);
    float spinTime = t * std::max(g_tornado.speed, 0.3f);
    float power = fade * g_tornado.power * std::max(g_tornado.intensity, 0.5f);
    float darkness = std::clamp(g_tornado.intensity * 0.85f, 0.4f, 1.0f);

    outAnimPower[0] = spinTime;
    outAnimPower[1] = power;
    outAnimPower[2] = darkness;
    outAnimPower[3] = 1.0f;
    return true;
}


static const char* kTornadoVS = R"(#version 330 core
uniform mat4 uVP; uniform vec3 uCamR, uCamU, uBase, uWindV, uCol;
uniform float uTime, uR, uH, uSpeed, uDens, uLight, uFade;
uniform int uLayer;
out vec2 vUV; out vec4 vCol; flat out float vSeed;
// an integer hash: sin() of large arguments loses precision in 32-bit floats and the values clump (the funnel's base stayed empty)
float h(float n) { uint x = floatBitsToUint(n); x ^= x >> 16; x *= 0x7feb352du; x ^= x >> 15; x *= 0x846ca68bu; x ^= x >> 16; return float(x & 0xffffffu) / 16777216.0; }
vec3 sway(float t, float T) {
    return vec3(sin(T * 0.37 + t * 3.1) + 0.5 * sin(T * 0.83 + t * 7.0), 0.0, cos(T * 0.31 + t * 2.7) + 0.5 * cos(T * 0.71 + t * 5.5)) * uR * 0.30 * t * t;
}
float prof(float t) { return uR * (0.2 + 0.8 * pow(t, 1.3)); }   // the funnel's radius at height fraction t
void main() {
    int ck = gl_VertexID % 6;
    vec2 c = vec2((ck == 1 || ck == 2 || ck == 4) ? 1.0 : -1.0, (ck == 2 || ck == 4 || ck == 5) ? 1.0 : -1.0);
    float id = float(gl_VertexID / 6) + float(uLayer) * 9973.0;
    float r1 = h(id), r2 = h(id + 1.7), r3 = h(id + 3.1), r4 = h(id + 4.3), r5 = h(id + 5.9), r6 = h(id + 7.7);
    vUV = c; vCol = vec4(0.0); vSeed = r6;
    gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
    float T = uTime * uSpeed;
    vec3 p, col;
    float size, alpha;
    if (uLayer == 0) {   // the funnel
        float t = fract(r1 + T * 0.035);
        float Rt = prof(t);
        float w = 2.4 * (1.7 - 1.1 * t);
        float th = r2 * 6.2832 + T * w + t * 2.2;
        float rr = Rt * (0.55 + 0.45 * sqrt(r3));
        p = uBase + sway(t, T) + vec3(cos(th) * rr, t * uH, sin(th) * rr);
        size = (Rt * 0.26 + 2.4) * (0.55 + 0.9 * r4);
        float lit = 0.55 + 0.45 * cos(th - 0.9);
        col = uCol * mix(1.0, 0.85, t) * lit;
        alpha = 0.035 * uDens * uFade * smoothstep(0.0, 0.015, t) * (1.0 - smoothstep(0.88, 1.0, t));
    } else {   // the dust skirt on the ground
        float a = fract(r1 + T * 0.06);
        float th = r2 * 6.2832 + T * 1.6 * (1.0 - a * 0.6);
        float rr = uR * (0.12 + 1.1 * a) * (0.6 + 0.4 * r3);
        p = vec3(uBase.x + cos(th) * rr, 0.5 + a * uR * 0.5 * r4, uBase.z + sin(th) * rr) + sway(0.05, T);
        size = uR * (0.35 + 0.7 * a) * (0.6 + 0.8 * r5) + 2.5;
        col = uCol * vec3(1.18, 1.1, 0.95);
        alpha = 0.05 * uDens * uFade * (1.0 - a);
    }
    if (alpha <= 0.001) return;
    p += uWindV * (p.y * 0.03);
    p.y = max(p.y, 0.05);
    vec3 q = p + (uCamR * c.x + uCamU * c.y) * size;
    gl_Position = uVP * vec4(q, 1.0);
    vCol = vec4(col * uLight, alpha);
})";
static const char* kTornadoFS = R"(#version 330 core
in vec2 vUV; in vec4 vCol; flat in float vSeed; out vec4 o;
float hh(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }
float vn(vec2 p) {
    vec2 i = floor(p), f = fract(p); f = f * f * (3.0 - 2.0 * f);
    return mix(mix(hh(i), hh(i + vec2(1.0, 0.0)), f.x), mix(hh(i + vec2(0.0, 1.0)), hh(i + vec2(1.0, 1.0)), f.x), f.y);
}
void main() {
    float d = dot(vUV, vUV);
    if (d > 1.0) discard;
    // a puff of smoke, not a disc: the noise breaks its edge up into wisps (every puff has its own pattern)
    vec2 q = vUV * 1.7 + vSeed * 31.0;
    float n = 0.6 * vn(q) + 0.4 * vn(q * 2.3 + 7.0);
    float g = exp(-d * 2.6) * smoothstep(0.0, 0.5, n + 0.35 - d * 0.8) * (1.0 - d * d);
    o = vec4(vCol.rgb, vCol.a * g);
})";

// debris: a box per instance (36 vertices), tumbling around the funnel, lit by the sun and the sky
static const char* kDebrisVS = R"(#version 330 core
uniform mat4 uVP; uniform vec3 uBase, uWindV, uSunDir, uCol;
uniform float uTime, uR, uH, uSpeed, uLight, uFade, uMaxH;
out vec3 vN; out vec3 vC;
float h(float n) { uint x = floatBitsToUint(n); x ^= x >> 16; x *= 0x7feb352du; x ^= x >> 15; x *= 0x846ca68bu; x ^= x >> 16; return float(x & 0xffffffu) / 16777216.0; }
vec3 sway(float t, float T) {
    return vec3(sin(T * 0.37 + t * 3.1) + 0.5 * sin(T * 0.83 + t * 7.0), 0.0, cos(T * 0.31 + t * 2.7) + 0.5 * cos(T * 0.71 + t * 5.5)) * uR * 0.30 * t * t;
}
float prof(float t) { return uR * (0.2 + 0.8 * pow(t, 1.3)); }
vec3 rot(vec3 v, vec3 k, float a) { float c = cos(a), s = sin(a); return v * c + cross(k, v) * s + k * dot(k, v) * (1.0 - c); }
void main() {
    int inst = gl_VertexID / 36, vid = gl_VertexID % 36;
    int face = vid / 6, k = vid % 6;
    vec2 uv = vec2((k == 1 || k == 2 || k == 4) ? 1.0 : -1.0, (k == 2 || k == 4 || k == 5) ? 1.0 : -1.0);
    vec3 n = face == 0 ? vec3(1, 0, 0) : face == 1 ? vec3(-1, 0, 0) : face == 2 ? vec3(0, 1, 0) : face == 3 ? vec3(0, -1, 0) : face == 4 ? vec3(0, 0, 1) : vec3(0, 0, -1);
    vec3 t1 = face < 2 ? vec3(0, 1, 0) : face < 4 ? vec3(0, 0, 1) : vec3(1, 0, 0);
    vec3 t2 = cross(n, t1);
    vec3 local = n + t1 * uv.x + t2 * uv.y;
    float id = float(inst) + 31337.0;
    float r1 = h(id), r2 = h(id + 1.7), r3 = h(id + 3.1), r4 = h(id + 4.3), r5 = h(id + 5.9), r6 = h(id + 7.7), r7 = h(id + 9.3), r8 = h(id + 11.1);
    float T = uTime * uSpeed;
    float t = pow(r1, 1.7) * min(uMaxH / uH, 1.0);
    float Rt = prof(t) * (0.9 + 0.7 * r5);
    float w = 3.4 * (1.6 - 1.1 * t) * (0.7 + 0.6 * r6);
    float th = r2 * 6.2832 + T * w;
    float lift = t * uH + 1.2 * sin(T * 2.0 + r3 * 40.0);
    vec3 centre = uBase + sway(t, T) + vec3(cos(th) * Rt, max(lift, 0.4), sin(th) * Rt);
    centre += uWindV * (centre.y * 0.03);
    // shape: boards, slabs and chunks, scaled with the funnel
    float sc = clamp(uR / 30.0, 0.5, 4.0);
    vec3 hext = vec3(0.12 + 0.9 * r4 * r4, 0.05 + 0.25 * r7, 0.08 + 0.45 * r8) * sc * 0.5;
    vec3 ax = normalize(vec3(r3 - 0.5, r5 - 0.5, r7 - 0.5) + vec3(0.001));
    vec3 q = local * hext;
    q = rot(q, ax, T * (1.5 + 3.0 * r6) + r8 * 6.28);
    vec3 nn = rot(n, ax, T * (1.5 + 3.0 * r6) + r8 * 6.28);
    vec3 pos = centre + q;
    gl_Position = uVP * vec4(pos, 1.0);
    vN = nn;
    float tint = r6;
    vec3 base = mix(vec3(0.10, 0.08, 0.06), vec3(0.50, 0.40, 0.28), tint);                // soil, rubble and boards
    base = mix(base, vec3(0.55, 0.55, 0.52), step(0.93, r2));                              // the odd bright fragment
    vC = mix(base, uCol * 2.6, 0.18) * uLight;
    if (uFade < 0.02 || r1 > uFade + 0.0) gl_Position = vec4(2.0, 2.0, 2.0, 1.0);          // fewer pieces while it forms / dissolves
})";
static const char* kDebrisFS = R"(#version 330 core
in vec3 vN; in vec3 vC; uniform vec3 uSunDir; out vec4 o;
void main() {
    vec3 n = normalize(vN);
    float ndl = max(dot(n, uSunDir), 0.0);
    float sky = 0.5 + 0.5 * n.y;
    o = vec4(vC * (0.25 + 0.30 * sky + 0.75 * ndl), 1.0);
})";

static void DrawTornadoLocked(const M4& vpm) {
    if (!g_tornado.on) return;
    Entity* te = g_vp.Find("TornadoNode");
    if (!te || te->hidden) return;
    if (!g_tornadoProg) { g_tornadoProg = Link(kTornadoVS, kTornadoFS); if (!g_tornadoProg) return; }
    if (!g_debrisProg) g_debrisProg = Link(kDebrisVS, kDebrisFS);
    V3 r, u, f;
    g_vp.CameraBasis(r, u, f);
    double now = SceneNow();
    float t = (float)std::fmod(now, 3600.0);
    float cx, cz, fade;
    TornadoCenterAt(*te, now - g_tornado.t0, cx, cz, fade);
    if (fade < 0.01f) return;
    float H = TornadoHeightNow();
    // dimmer at night and under a dark sky
    float light = g_skyFrame.night ? 0.12f : 0.35f + 0.65f * std::min(g_vp.lightIntensity, 1.0f);
    float dens = std::clamp(g_tornado.intensity, 0.0f, 2.0f);
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    glEnable(GL_DEPTH_TEST);
    glDepthMask(GL_TRUE);
    glDisable(GL_CULL_FACE);
    V3 wind = WxGlobalWind(now);
    Entity* sunE = g_vp.Find("LightNode");
    V3 sunDir = sunE ? norm(sunE->pos) : norm(v3(0.4f, 0.8f, -0.5f));
    V3 col = v3(g_tornado.color[0], g_tornado.color[1], g_tornado.color[2]);
    // debris first (solid, depth written), then the translucent dust over it
    if (g_debrisProg && g_tornado.debris > 0.001f) {
        p_glUseProgram(g_debrisProg);
        WxM(g_debrisProg, "uVP", vpm); WxV3(g_debrisProg, "uBase", v3(cx, 0.0f, cz)); WxV3(g_debrisProg, "uWindV", wind);
        WxV3(g_debrisProg, "uSunDir", sunDir); WxV3(g_debrisProg, "uCol", col);
        WxF(g_debrisProg, "uTime", t); WxF(g_debrisProg, "uR", g_tornado.radius); WxF(g_debrisProg, "uH", H);
        WxF(g_debrisProg, "uSpeed", g_tornado.speed); WxF(g_debrisProg, "uLight", light); WxF(g_debrisProg, "uFade", fade);
        WxF(g_debrisProg, "uMaxH", std::min(H * 0.45f, 120.0f + g_tornado.radius * 3.0f));
        p_glBindVertexArray(g_gl.bgVao);   // attribute-less draw
        int n = (int)(2600.0f * std::min(g_tornado.debris, 3.0f));
        glDrawArrays(GL_TRIANGLES, 0, n * 36);
    }
    glDepthMask(GL_FALSE);
    p_glUseProgram(g_tornadoProg);
    WxM(g_tornadoProg, "uVP", vpm); WxV3(g_tornadoProg, "uCamR", r); WxV3(g_tornadoProg, "uCamU", u);
    WxV3(g_tornadoProg, "uBase", v3(cx, 0.0f, cz)); WxV3(g_tornadoProg, "uWindV", wind); WxV3(g_tornadoProg, "uCol", col);
    WxF(g_tornadoProg, "uTime", t); WxF(g_tornadoProg, "uR", g_tornado.radius); WxF(g_tornadoProg, "uH", H);
    WxF(g_tornadoProg, "uSpeed", g_tornado.speed); WxF(g_tornadoProg, "uDens", dens); WxF(g_tornadoProg, "uLight", light); WxF(g_tornadoProg, "uFade", fade);
    p_glBindVertexArray(g_gl.bgVao);   // attribute-less draw
    const int layers[2] = {2, 0};
    const int counts[2] = {1400, (int)(14000.0f * std::max(dens, 0.35f))};
    for (int i = 0; i < 2; ++i) {
        WxI(g_tornadoProg, "uLayer", layers[i]);
        glDrawArrays(GL_TRIANGLES, 0, counts[i] * 6);
    }
    glDepthMask(GL_TRUE);
    p_glUseProgram(g_gl.prog);
}

extern "C" {

// The Tornado object: on/off, radius at the top of the funnel (m), height (m, 0 = cloud to ground), rotation speed, debris amount, density.
__declspec(dllexport) void Aetheris_Viewport_SetTornado(int on, float radius, float height, float speed, float debris, float intensity) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto fin = [](float v, float lo, float hi, float def) { return std::isfinite(v) ? std::clamp(v, lo, hi) : def; };
    g_tornado.on = on != 0;
    g_tornado.radius = fin(radius, 2.0f, 400.0f, 30.0f);
    g_tornado.height = height < 1.0f ? 0.0f : fin(height, 20.0f, 3000.0f, 0.0f);
    g_farBoost = g_tornado.on ? (g_tornado.height < 1.0f ? 2600.0f : g_tornado.height * 1.7f + 200.0f) : 0.0f;   // keep its top inside the far plane
    g_tornado.speed = fin(speed, 0.1f, 6.0f, 1.0f);
    g_tornado.debris = fin(debris, 0.0f, 3.0f, 1.0f);
    g_tornado.intensity = fin(intensity, 0.0f, 3.0f, 1.0f);
}

// More of the Tornado: Follow Wind, how fast it travels (x the wind), pull power, colour, and the mean wind (m/s) it follows.
__declspec(dllexport) void Aetheris_Viewport_SetTornadoExt(int follow, float travel, float power, float cr, float cg, float cb, float windX, float windZ) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto fin = [](float v, float lo, float hi, float def) { return std::isfinite(v) ? std::clamp(v, lo, hi) : def; };
    g_tornado.follow = follow != 0;
    g_tornado.travel = fin(travel, 0.0f, 4.0f, 1.0f);
    g_tornado.power = fin(power, 0.0f, 10.0f, 1.0f);
    g_tornado.color[0] = fin(cr, 0.0f, 1.0f, 0.22f); g_tornado.color[1] = fin(cg, 0.0f, 1.0f, 0.20f); g_tornado.color[2] = fin(cb, 0.0f, 1.0f, 0.18f);
    g_tornado.windX = fin(windX, -200.0f, 200.0f, 0.0f); g_tornado.windZ = fin(windZ, -200.0f, 200.0f, 0.0f);
}

// A travelling tornado starts over from the icon.
__declspec(dllexport) void Aetheris_Viewport_ResetTornado() {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_tornado.t0 = SceneNow();
}

// What the physics needs of the tornado right now: x, z of its axis, how much of it is there (0..1), radius, height, pull power,
// rotation speed. Returns 0 while there is none.
__declspec(dllexport) int Aetheris_Viewport_GetTornado(float* out) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!out || !g_tornado.on) return 0;
    Entity* te = g_vp.Find("TornadoNode");
    if (!te || te->hidden) return 0;
    float cx, cz, fade;
    TornadoCenterAt(*te, SceneNow() - g_tornado.t0, cx, cz, fade);
    out[0] = cx; out[1] = cz; out[2] = fade; out[3] = g_tornado.radius; out[4] = TornadoHeightNow(); out[5] = g_tornado.power; out[6] = g_tornado.speed;
    return 1;
}

// The Time object (the scene clock): on, base speed, paused, reverse, loop the speed graph, graph length (s), n (t, speed) pairs.
__declspec(dllexport) void Aetheris_Viewport_SetTime(int on, float scale, int paused, int reverse, int loop, float duration, const float* pts, int n) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto fin = [](float v, float lo, float hi, float def) { return std::isfinite(v) ? std::clamp(v, lo, hi) : def; };
    SceneClock& c = g_clock;
    bool wasOn = c.on;
    c.on = on != 0;
    c.scale = fin(scale, 0.0f, 20.0f, 1.0f);
    c.paused = paused != 0; c.reverse = reverse != 0; c.loop = loop != 0;
    c.duration = fin(duration, 0.1f, 3600.0f, 10.0f);
    c.pts.clear();
    for (int i = 0; pts && i < n && i < 256; ++i) c.pts.push_back({fin(pts[i * 2], 0.0f, 3600.0f, 0.0f), fin(pts[i * 2 + 1], 0.0f, 20.0f, 1.0f)});
    std::sort(c.pts.begin(), c.pts.end(), [](const auto& a, const auto& b) { return a.first < b.first; });
    if (c.on && !wasOn) c.curveT = 0.0;
}

// The scene's speed right now (1 = real time, 0 paused, negative rewinding): the game physics steps by it.
__declspec(dllexport) float Aetheris_Viewport_GetTimeSpeed() {
    std::lock_guard<std::mutex> lock(g_mutex);
    return g_clock.speed;
}

__declspec(dllexport) double Aetheris_Viewport_GetSceneTime() {
    std::lock_guard<std::mutex> lock(g_mutex);
    return g_clock.time;
}

// The timeline drives the scene clock: the clock continues from t at the scene's own speed (so waves, rain and the tornado's travel
// follow the frame being shown, and agree with the physics bake, whose time is (frame - start) / fps).
__declspec(dllexport) void Aetheris_Viewport_SetSceneTime(double t) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (std::isfinite(t)) g_clock.time = t;
}

// Starts the scene over: clock 0, a travelling tornado back at its icon, the speed graph from its beginning.
__declspec(dllexport) void Aetheris_Viewport_ResetScene() {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_clock.time = 0.0; g_clock.curveT = 0.0; g_tornado.t0 = 0.0;
}

// Restarts the speed graph (Play pressed).
__declspec(dllexport) void Aetheris_Viewport_ResetTimeGraph() {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_clock.curveT = 0.0;
}

// The Storm object: on/off, type (0 Thunderstorm .. 4 Superstorm), radius (km), eye radius (km), intensity, rotation, cloud
// darkness, centre offset (km). The clouds are shaped in the sky shader; the editor drives rain / wind / lightning from it.
__declspec(dllexport) void Aetheris_Viewport_SetStorm(int on, int type, float size, float eye, float intensity, float spin, float dark, float x, float z) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto fin = [](float v, float lo, float hi, float def) { return std::isfinite(v) ? std::clamp(v, lo, hi) : def; };
    g_storm.on = on != 0;
    g_storm.type = std::clamp(type, 0, 4);
    g_storm.size = fin(size, 1.0f, 1000.0f, 25.0f);
    g_storm.eye = fin(eye, 0.0f, 200.0f, 0.0f);
    g_storm.intensity = fin(intensity, 0.0f, 3.0f, 0.8f);
    g_storm.spin = fin(spin, 0.0f, 6.0f, 1.0f);
    g_storm.dark = fin(dark, 0.0f, 3.0f, 1.0f);
    g_storm.x = fin(x, -2000.0f, 2000.0f, 0.0f);
    g_storm.z = fin(z, -2000.0f, 2000.0f, 0.0f);
    ++g_storm.rev;
}

}  // extern "C"
