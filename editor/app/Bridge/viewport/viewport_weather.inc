// Weather: Rain, Snow, Lightning and Fog (included by hengine_viewport.cpp).
//
// The editor's Weather objects (Add > Weather) switch these on through SetWeather. The approach is procedural / simulation
// based, the way a VFX package such as Houdini builds it, evaluated on the GPU:
//
//   COLLISION FIELD  every frame the scene is rendered top-down (orthographic, depth only) around the camera into a height
//              map - the equivalent of a collision volume. Every particle samples it at its own position (a VOP "volume
//              sample"), so drops and flakes stop on the ground, on roofs and on top of objects, nothing falls under an
//              overhang, and every impact is drawn exactly where and when a drop reaches the surface it really hit.
//   Rain       a particle population: each drop has a diameter from a Marshall-Palmer-like distribution (many small, few
//              large) and falls at its Gunn-Kinzer terminal speed (scaled by the Fall Speed setting), pushed by wind with gusts
//              (value-noise turbulence). Far drops are thin soft streaks (at least ~1 px wide, brighter looking toward the
//              sun); near drops are lit 3D water bulbs. The volume follows the camera from the ground up to the cloud base
//              (1.5 km), grows with altitude and fades as the camera enters the clouds. It dims and hazes the view, wets the
//              ground that is not under cover (darker, puddles that mirror the sky; builds up and dries slowly) and drifts
//              low mist banks. "Realistic" adds the impacts, spawned at the exact landing point and time (emission on
//              collision): a CROWN (a thin flaring sheet of water whose rim breaks into points) that throws droplets on
//              ballistic arcs, and RIPPLES - a damped capillary wave packet (a leading crest and two trailing ones) that bends
//              the scene under it (screen-space refraction), mirrors the sky on its slopes and glints in the sun. A second,
//              denser population of small unseen drops keeps the puddles near the camera busy
//   Water drops  are lenses: a drop shows the already-drawn scene behind it upside-down and wide-angle (refraction), darker toward
//              the rim, with Fresnel sky reflection, a sharp sun highlight and a caustic
//   Snow       soft flakes with a cool rim, size-dependent fall speed, flutter, the same wind and collision; they fade out as
//              they touch down
//   Lightning  strikes happen in the WORLD: random spots within a radius of the Lightning object (move its icon to move the
//              storm); most pick an object in range and hit its highest point. The BOLT is built per strike by fractal
//              midpoint displacement (8 passes, self-similar kinks from hundreds of metres down to metres), with branches and
//              branches of branches that die out in the air. It plays like the real thing: a dim stepped leader feels its way
//              down with bright tips, upward streamers rise from the struck surface to meet it, then the return stroke lights
//              the main channel (branches fade fast) and re-strikes flicker down the same channel. Four additive layers
//              (atmosphere, halo, mid, white core). On impact a DISCHARGE TREE grows: a graph over sample points of the struck
//              surface (or the ground), a shortest-path (Dijkstra) tree from the impact point, each edge drawn once with its
//              width and brightness set by how many branches it feeds (thick trunks, thin tips: a Lichtenberg figure), kinked
//              and crackling, with flickering twigs. It is depth tested, so only the side you see carries it. Sparks fly from
//              the impact and from each tip as the discharge reaches it. The sky flash is strongest toward the strike
//   Fog        a participating medium evaluated per pixel against the scene's depth (the MSAA depth is resolved into a texture):
//              the exponential height fog's optical depth from the camera to the pixel's surface is integrated in closed form
//              (smooth - no slices, no steps), scaled by drifting 3D noise sampled at jittered points along the near part of
//              the ray (banks and wisps). Objects fade into it as silhouettes and the horizon disappears. Colour: the sky's
//              ambient light plus sun in-scattering with a Henyey-Greenstein phase (it glows toward the sun)
// Weather is a viewport effect; the path tracer (Rendered view / F12) does not draw it.
//
// No point sprites (the viewport's GL context is a compatibility context, where gl_PointCoord is undefined unless
// GL_POINT_SPRITE is on): every particle is a quad.

#include <queue>
#include <functional>
#include <algorithm>

#ifndef GL_PROGRAM_POINT_SIZE
#define GL_PROGRAM_POINT_SIZE 0x8642
#endif
#ifndef GL_FRAMEBUFFER_BINDING_
#define GL_FRAMEBUFFER_BINDING_ 0x8CA6
#endif

struct WeatherParams {
    bool rain = false, snow = false, lightning = false, rainReal = false;
    float rainI = 0.6f, rainSpeed = 18.0f, rainWind = 2.0f, rainLen = 0.7f, rainAlpha = 0.55f;
    float snowI = 0.5f, snowSpeed = 1.4f, snowWind = 0.6f, snowSize = 0.05f, snowTurb = 0.6f;
    float ltRate = 6.0f, ltBright = 1.0f, ltRadius = 80.0f;
    int ltStyle = 0;   // 0 Classic, 1 Crackle, 2 Braided, 3 Branching, 4 Plasma (the Lightning object's Style)
    float ltCol[3] = {0.55f, 0.75f, 1.0f};   // the bolt's colour (the default is the original blue-white look)
    float ltGlow = 1.0f, ltOuter = 1.0f;   // Bolt Glow (the glow hugging the channel) and Outer Glow (the wide haze + contact halo), 0..3
    bool fog = false;
    float fogDensity = 0.4f, fogHeight = 12.0f, fogNoise = 0.6f, fogWind = 1.0f, fogScatter = 0.6f;
    // the Wind object: one global wind for rain, snow, splashes, fog and VFX (and the editor's physics wind)
    bool wind = false;
    float windSpeed = 5.0f, windDir = 0.0f, windGust = 0.3f, windTurb = 0.2f;   // m/s, degrees around Y (0 = +X), 0..1, 0..2
};
static WeatherParams g_weather;

// The global wind (world m/s, horizontal) at clock time `now`: the Wind object's speed and direction, breathing with gusts.
static V3 WxGlobalWind(double now) {
    const WeatherParams& w = g_weather;
    if (!w.wind) return v3(0, 0, 0);
    float a = w.windDir * 3.14159265f / 180.0f;
    float g = 1.0f + w.windGust * (0.5f * (float)std::sin(now * 0.7) + 0.3f * (float)std::sin(now * 1.9 + 1.0) + 0.2f * (float)std::sin(now * 4.3 + 2.0));
    return v3(std::cos(a), 0.0f, std::sin(a)) * (w.windSpeed * std::max(g, 0.0f));
}

static GLuint g_wxRain = 0, g_wxRipple = 0, g_wxCrown = 0, g_wxSnow = 0, g_wxFlash = 0, g_wxWet = 0, g_wxMist = 0, g_wxSpark = 0, g_wxGlow = 0,
              g_wxBulb = 0, g_wxRibbon = 0, g_wxFog = 0, g_wxWater = 0;
static bool g_wxTried = false;

// ═══════════════════════════════════════════════ GLSL ═══════════════════════════════════════════════
// an integer hash (PCG) over the float's bits: the old sin() hash was correlated between neighbouring ids and drew visible clumps
static const char* kWxHash = R"(
uniform vec2 uWindDir;   // the wind's direction (x, z): the Wind object's, else the classic diagonal (1, 0.4)
uint wxu(uint x) { x = x * 747796405u + 2891336453u; x = ((x >> ((x >> 28u) + 4u)) ^ x) * 277803737u; return (x >> 22u) ^ x; }
float wxh(float n) { return float(wxu(floatBitsToUint(n)) >> 8u) / 16777216.0; }
)";

// the collision height map + the shared drop kinematics (diameter, terminal speed, wind with gusts)
static const char* kWxField = R"(
uniform sampler2D uMap; uniform vec3 uMapInfo; uniform vec2 uMapDepth;   // xy = map centre (x, z), z = half range; x = top y, y = depth range
float wxSurf(vec2 xz) {                                                   // height of the highest surface at (x, z); the ground is 0
    if (uMapInfo.z <= 0.0) return 0.0;
    vec2 q = (xz - uMapInfo.xy) / (2.0 * uMapInfo.z) + 0.5;
    if (q.x <= 0.002 || q.x >= 0.998 || q.y <= 0.002 || q.y >= 0.998) return 0.0;
    float d = textureLod(uMap, q, 0.0).r;
    return uMapDepth.x - d * uMapDepth.y;
}
float wxn2(vec2 p) {                                                      // smooth 2D value noise
    vec2 i = floor(p), f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = wxh(i.x * 57.0 + i.y * 131.0), b = wxh((i.x + 1.0) * 57.0 + i.y * 131.0);
    float c = wxh(i.x * 57.0 + (i.y + 1.0) * 131.0), d = wxh((i.x + 1.0) * 57.0 + (i.y + 1.0) * 131.0);
    return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}
float wxDiam(float id) { return clamp(-log(1.0 - 0.999 * wxh(id + 3.7)) * 0.9, 0.35, 5.0); }   // mm: many small drops, few large
float wxVt(float dmm, float speed) { return max((9.65 - 10.3 * exp(-0.6 * dmm)) * speed / 9.0, 1.0); }   // Gunn-Kinzer terminal speed, scaled by the setting
vec2 wxXZ(vec3 r, float t, vec2 camXZ, float box, vec2 wind) {            // where a drop is horizontally at time t: wind plus gusts, wrapped around the camera
    vec2 b = r.xz * box;
    vec2 gust = vec2(wxn2(b * 0.05 + vec2(t * 0.3, 0.0)) - 0.5, wxn2(b * 0.05 + vec2(17.0, t * 0.3)) - 0.5);
    vec2 xz = b + wind * t + gust * (1.5 + 0.8 * length(wind));
    return camXZ + (mod(xz - camXZ, vec2(box)) - vec2(box * 0.5));
}
)";

// ── rain streaks: one quad per drop (6 vertices) ──
static const char* kWxRainVS = R"(#version 330 core
uniform mat4 uVP; uniform vec3 uCam, uSun; uniform float uTime, uBox, uLo, uHeight, uSpeed, uWind, uLen, uFade, uPix, uSunI;
out float vA; out float vS; out float vSun;
)";
static const char* kWxRainVS2 = R"(
void main() {
    int k = gl_VertexID % 6;
    float id = float(gl_VertexID / 6);
    float a = (k == 2 || k == 4 || k == 5) ? 1.0 : 0.0;     // 0 = the head of the streak, 1 = its tail
    float s = (k == 1 || k == 3 || k == 4) ? 1.0 : -1.0;    // which side of the streak
    vec3 r = vec3(wxh(id), wxh(id + 17.3), wxh(id + 41.9));
    float dmm = wxDiam(id);
    float vt = wxVt(dmm, uSpeed);
    float q = mod(uTime * vt + r.y * uHeight, uHeight);     // metres fallen from the top of the rain window
    float y = uLo + uHeight - q;
    vec2 wind = uWind * uWindDir;
    vec2 xz = wxXZ(r, uTime, uCam.xz, uBox, wind);
    float h = wxSurf(xz);                                   // what this drop will hit: the ground, a roof, the top of an object
    vA = 0.0; vS = 0.0; vSun = 0.0;
    gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
    if (y <= h) return;                                     // it has already landed (its impact is drawn by the splash pass)
    vec3 head = vec3(xz.x, y, xz.y);
    vec3 dir = normalize(vec3(wind.x, -max(uSpeed, 1.0), wind.y));   // one slant for the whole storm: rain falls in parallel
    float len = uLen * (0.55 + 0.9 * wxh(id + 3.3)) * clamp(vt / max(uSpeed, 1.0), 0.5, 1.3);
    vec3 tail = head - dir * len;
    tail.y = max(tail.y, h);                                // the streak ends in the surface
    vec3 mid = mix(head, tail, a);
    vec3 view = mid - uCam;
    float d = length(view);
    vec3 perp = normalize(cross(dir, view) + vec3(1e-6));
    float hw = max(0.005, d * 0.55 / uPix);                 // at least about one pixel wide at any distance
    gl_Position = uVP * vec4(mid + perp * s * hw, 1.0);
    float flick = 0.4 + 0.6 * wxh(id + 9.9);                // drops differ in brightness
    float sunlit = pow(max(dot(view / max(d, 1e-3), uSun), 0.0), 4.0);   // looking toward the sun: back-lit drops glow
    float lit = 0.45 + 1.2 * sunlit * min(uSunI, 1.5);
    vA = (1.0 - smoothstep(uBox * 0.25, uBox * 0.5, d)) * smoothstep(0.3, 1.5, d) * (0.3 + 0.7 * smoothstep(1.5, 5.0, d)) * (a > 0.5 ? 0.08 : 1.0) * flick * lit * uFade;
    vS = s; vSun = sunlit;
})";
static const char* kWxRainFS = R"(#version 330 core
in float vA; in float vS; in float vSun; uniform vec4 uCol; out vec4 o;
void main() { o = vec4(mix(uCol.rgb, vec3(1.0, 0.95, 0.85), vSun * 0.6), uCol.a * vA * (1.0 - vS * vS)); })";

// ── impacts (emission on collision): drops reaching their surface, laid out in WORLD cells ──
// The ground around the camera is cut into fixed world cells (uCell metres); every cell owns uPerCell drop slots, each landing
// once per uPeriod seconds (phase from the slot's hash) at a random spot in its cell that changes every landing. The camera
// only decides WHICH cells are drawn, never where a drop lands - so impacts stay put while the view pans / zooms (the old
// impacts followed the falling-drop volume, which wraps around the camera, and jumped a whole box width as it moved).
// sid -> cell (column / row in a uCells x uCells block centred on the camera) + slot. tau = seconds since it landed.
static const char* kWxLand = R"(
uniform float uCell, uPeriod; uniform int uCells, uPerCell;
bool wxLanding(float sid, float box, out vec3 r, out float dmm, out vec2 xz, out float h, out float tau) {
    int isid = int(sid);
    int ci = isid / uPerCell, k = isid - ci * uPerCell;
    ivec2 cc = ivec2(floor(uCam.xz / uCell)) + ivec2(ci % uCells, ci / uCells) - ivec2(uCells / 2);
    float seed = float(cc.x) * 0.1731 + float(cc.y) * 7.3193 + float(k) * 13.7713;
    float ph = wxh(seed + 0.37);
    float cyc = floor(uTime / uPeriod + ph);                       // which landing this is
    tau = (uTime / uPeriod + ph - cyc) * uPeriod;
    float s2 = seed + cyc * 1.618;
    r = vec3(wxh(s2 + 1.1), wxh(s2 + 2.3), wxh(s2 + 4.7));
    xz = (vec2(cc) + vec2(wxh(s2 + 5.3), wxh(s2 + 6.1))) * uCell;
    dmm = wxDiam(s2 * 3.1);
    h = wxSurf(xz);
    return length(xz - uCam.xz) < box;
}
)";

// ripples: one quad per impact lying on the surface it hit
static const char* kWxRippleVS = R"(#version 330 core
uniform mat4 uVP; uniform vec3 uCam; uniform float uTime, uBox, uLo, uHeight, uSpeed, uWind, uPix, uFade, uIdBase;
out vec2 vUV; out float vAge; out vec3 vW; out float vAmp;
)";
static const char* kWxRippleVS2 = R"(
void main() {
    int ck = gl_VertexID % 6;   // two triangles: (-1,-1) (1,-1) (1,1)  (-1,-1) (1,1) (-1,1)
    vec2 c = vec2((ck == 1 || ck == 2 || ck == 4) ? 1.0 : -1.0, (ck == 2 || ck == 4 || ck == 5) ? 1.0 : -1.0);
    float sid = float(gl_VertexID / 6) + uIdBase;
    vUV = vec2(0.0); vAge = 1.0; vW = vec3(0.0); vAmp = 0.0;
    gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
    vec3 r; float dmm, h, tau; vec2 xz;
    if (!wxLanding(sid, uBox, r, dmm, xz, h, tau)) return;
    float life = 0.7 + 0.2 * dmm;                             // bigger drops ring longer
    if (tau > life) return;
    float R = 0.07 + 0.035 * dmm;                             // how far the rings travel (m): a few cm for drizzle, ~25 cm for big drops
    vec3 p = vec3(xz.x, h + 0.006, xz.y);
    float d = length(p - uCam);
    if (R * uPix / max(d, 0.1) < 2.0) return;                 // under ~2 px: invisible
    vec3 q = vec3(p.x + c.x * R, p.y, p.z + c.y * R);
    gl_Position = uVP * vec4(q, 1.0);
    vUV = c; vAge = tau / life; vW = q;
    vAmp = (0.5 + 0.18 * dmm) * (1.0 - smoothstep(uBox * 0.3, uBox * 0.48, d)) * uFade;
})";
static const char* kWxRippleFS = R"(#version 330 core
in vec2 vUV; in float vAge; in vec3 vW; in float vAmp;
uniform mat4 uVP; uniform vec2 uViewSize; out vec4 o;
// Height of a drop's ripple at radius r (0..1 of its reach) and age (0..1). The impact sends out a SHOCKWAVE: a sharp leading
// crest with a trough right behind it that runs out fast and slows, followed by a train of weaker, shorter rings; the crater
// in the middle rebounds (the jet) and rings for a moment. Everything flattens as it spreads and as it dies.
float rip(float r, float age) {
    float front = 0.05 + 0.95 * (1.0 - exp(-3.0 * age)) / (1.0 - exp(-3.0));
    float x = front - r;                                       // distance behind the leading crest
    float h = 0.0;
    if (x > -0.04) {
        float shock = 1.5 * exp(-(x * x) / 0.0005) - 0.9 * exp(-((x - 0.045) * (x - 0.045)) / 0.0007);
        float train = cos(6.2832 * (x - 0.045) / 0.075) * exp(-x / 0.16) * smoothstep(0.03, 0.08, x) * step(0.0, x);
        h = (shock + 0.6 * train) * pow(1.0 - age, 1.5) / (0.3 + 2.5 * r);
    }
    h += exp(-r * r / 0.004) * cos(age * 38.0) * exp(-age * 9.0) * 0.9;   // the crater's rebound
    return h * (1.0 - smoothstep(0.88, 1.0, r));
}
void main() {
    float r = length(vUV);
    if (r > 1.0) discard;
    const float e = 0.006;
    float slope = (rip(r + e, vAge) - rip(max(r - e, 0.0), vAge)) / (2.0 * e) * 0.011 * vAmp;   // world slope along the radius
    vec2 g = (r > 1e-4 ? vUV / r : vec2(0.0)) * slope;
    // the screen offset a short step along the gradient makes (refraction), summed with everything else hitting this pixel
    vec4 a = uVP * vec4(vW, 1.0), b = uVP * vec4(vW + vec3(g.x, 0.0, g.y) * 0.08, 1.0);
    vec2 off = (b.xy / b.w - a.xy / a.w) * 0.5 * uViewSize;
    o = vec4(off, g);
})";

// The water: ripples are not drawn one over another - their slopes are ADDED in a float buffer (so many drops interfere into a
// continuous, turbulent surface, like a real puddle in heavy rain), then shaded once: the summed slope bends the scene under the
// water, mirrors a different part of the sky and catches the sun.
static const char* kWxWaterVS = R"(#version 330 core
out vec2 vNdc;
void main() { vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2) * 2.0 - 1.0; vNdc = p; gl_Position = vec4(p, 0.0, 1.0); })";
static const char* kWxWaterFS = R"(#version 330 core
in vec2 vNdc;
uniform sampler2D uScene, uAcc; uniform vec2 uViewSize;
uniform vec3 uCamF, uCamR, uCamU, uSun, uSky; uniform float uTanH, uAspect, uSunI, uWet;
out vec4 o;
vec3 skyc(vec3 d) { return d.y < 0.0 ? vec3(0.05, 0.06, 0.07) : mix(uSky * 0.7, uSky * 1.3, sqrt(d.y)); }
void main() {
    vec4 acc = texelFetch(uAcc, ivec2(gl_FragCoord.xy), 0);
    vec2 g = acc.zw;
    float gl = length(g);
    if (gl < 1e-4) discard;
    g *= min(1.0, 0.35 / gl);                                  // a pile-up of crests is still a water surface, not a cliff
    vec2 off = acc.xy * min(1.0, 0.35 / gl);
    vec3 N = normalize(vec3(-g.x, 1.0, -g.y));
    vec3 V = -normalize(uCamF + uCamR * (vNdc.x * uTanH * uAspect) + uCamU * (vNdc.y * uTanH));
    vec3 R = reflect(-V, N), Rf = reflect(-V, vec3(0.0, 1.0, 0.0));
    float fres = 0.02 + 0.98 * pow(1.0 - clamp(dot(N, V), 0.0, 1.0), 5.0);
    vec3 bg = texture(uScene, clamp((gl_FragCoord.xy + off) / uViewSize, vec2(0.001), vec2(0.999))).rgb;
    float wet = clamp(0.35 + uWet, 0.0, 1.0);
    float m = smoothstep(0.004, 0.05, gl);
    float spec = pow(max(dot(R, uSun), 0.0), 250.0) * 5.0 * min(uSunI, 1.5) * m;   // sun glints on the crests
    vec3 col = bg + (skyc(R) - skyc(Rf)) * (0.3 + 1.7 * fres) * wet
             + uSky * dot(N - vec3(0.0, 1.0, 0.0), normalize(uSun + vec3(0.0, 0.5, 0.0))) * 1.2 * wet
             + vec3(1.0, 0.97, 0.9) * spec;
    o = vec4(max(col, vec3(0.0)), wet * smoothstep(1e-4, 0.004, gl));
})";

// crown splash: per impact 10 quads for the wall of the crown + 6 droplet streaks
static const char* kWxCrownVS = R"(#version 330 core
uniform mat4 uVP; uniform vec3 uCam; uniform float uTime, uBox, uLo, uHeight, uSpeed, uWind, uPix, uFade, uIdBase;
out float vA; out vec2 vUV; out vec3 vN; out vec3 vW; out float vK;
)";
static const char* kWxCrownVS2 = R"(
void main() {
    int ck = gl_VertexID % 6;   // two triangles over the corners (0,0) (1,0) (1,1)  (0,0) (1,1) (0,1)
    vec2 c = vec2((ck == 1 || ck == 2 || ck == 4) ? 1.0 : 0.0, (ck == 2 || ck == 4 || ck == 5) ? 1.0 : 0.0);
    int quad = gl_VertexID / 6;
    int part = quad % 16;                                     // 0..9 the crown's wall, 10..15 the droplets
    float sid = float(quad / 16) + uIdBase;
    vA = 0.0; vUV = vec2(0.0); vN = vec3(0.0, 1.0, 0.0); vW = vec3(0.0); vK = 0.0;
    gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
    vec3 r; float dmm, h, tau; vec2 xz;
    if (!wxLanding(sid, uBox, r, dmm, xz, h, tau)) return;
    if (dmm < 0.9 || tau > 0.6) return;                       // drizzle barely splashes
    const float K = 1.0;                                      // real size
    float Tc = 0.07 + 0.025 * dmm;                            // how long the crown stands
    float rc0 = 0.0035 * dmm * K;                             // contact radius
    float hc0 = 0.006 * dmm * K;                              // crown height
    vec3 base = vec3(xz.x, h, xz.y);
    float d = length(base - uCam);
    if (rc0 * 4.0 * uPix / max(d, 0.1) < 2.5) return;         // a few pixels at most: not worth drawing
    float fade = (1.0 - smoothstep(uBox * 0.25, uBox * 0.45, d)) * uFade;
    float spin = r.x * 6.2832;
    if (part < 10) {
        // the crown: a thin sheet of water thrown up in a ring, flaring outward, its rim broken into points
        float u = tau / Tc;
        if (u >= 1.0) return;
        float j = float(part) + c.x;
        float a = j * 0.6283185 + spin;
        float tooth = 0.55 + 0.6 * wxh(sid + mod(j, 10.0) * 1.37);
        float Rb = rc0 * (1.0 + 2.0 * sqrt(u));
        float Ht = hc0 * pow(sin(3.14159 * min(u * 1.25, 1.0)), 0.8) * tooth;
        float Rt = Rb * (1.0 + 0.45 * u) + Ht * 0.35;
        vec3 rd = vec3(cos(a), 0.0, sin(a));
        vec3 p = base + rd * mix(Rb, Rt, c.y) + vec3(0.0, Ht * c.y + 0.002, 0.0);
        gl_Position = uVP * vec4(p, 1.0);
        vN = normalize(rd * (Ht + 1e-4) - vec3(0.0, Rt - Rb, 0.0));   // outward normal of the flaring wall
        vUV = c; vW = p; vK = 0.0;
        vA = (1.0 - u * u) * fade;
    } else {
        // droplets pinched off the crown's points: ballistic beads with a short motion blur
        int k = part - 10;
        float t = tau - Tc * 0.45;                            // they leave when the crown is tallest
        if (t <= 0.0) return;
        float j = floor(wxh(sid + float(k) * 3.7) * 10.0);
        float a = j * 0.6283185 + spin;
        float tooth = 0.55 + 0.6 * wxh(sid + j * 1.37);
        vec3 rd = vec3(cos(a), 0.0, sin(a));
        vec3 p0 = base + rd * rc0 * 2.3 + vec3(0.0, hc0 * tooth + 0.002, 0.0);
        float sc = 0.5 + 0.15 * dmm;
        vec3 v0 = rd * (0.35 + 0.55 * wxh(sid + float(k) * 5.1)) * sc + vec3(0.0, (0.6 + 0.9 * wxh(sid + float(k) * 7.9)) * sc, 0.0);
        vec3 p1 = p0 + v0 * t - vec3(0.0, 4.9 * t * t, 0.0);
        if (p1.y < h) return;                                 // fell back down
        float tb = max(t - 0.022, 0.0);
        vec3 pb = p0 + v0 * tb - vec3(0.0, 4.9 * tb * tb, 0.0);
        vec3 view = p1 - uCam;
        float dist = length(view);
        vec3 dir = p1 - pb;
        float dl = length(dir);
        vec3 dn = dl > 1e-6 ? dir / dl : vec3(0.0, 1.0, 0.0);
        vec3 perp = normalize(cross(dn, view) + vec3(1e-6));
        float rw = max(0.0011 * K * (0.6 + 0.2 * dmm), dist * 0.8 / uPix);   // the bead's radius, at least ~1.5 px across
        vec3 p = mix(pb - dn * rw, p1 + dn * rw, c.y) + perp * (c.x * 2.0 - 1.0) * rw;
        gl_Position = uVP * vec4(p, 1.0);
        vUV = vec2(c.x * 2.0 - 1.0, c.y); vW = p; vK = 1.0;
        vA = fade * (1.0 - smoothstep(0.25, 0.45, t));
    }
})";
static const char* kWxCrownFS = R"(#version 330 core
in float vA; in vec2 vUV; in vec3 vN; in vec3 vW; in float vK;
uniform vec3 uCam, uSun, uSky; uniform float uSunI; out vec4 o;
void main() {
    if (vA <= 0.0) discard;
    vec3 V = normalize(uCam - vW);
    float sun = min(uSunI, 1.5);
    float back = pow(max(dot(-V, uSun), 0.0), 3.0) * 0.6 * sun;          // sunlight through the water, looking toward the sun
    if (vK > 0.5) {
        // a droplet: a bright bead, its blurred tail fading behind it
        float across = 1.0 - vUV.x * vUV.x;
        float along = mix(0.3, 1.0, smoothstep(0.0, 0.85, vUV.y));
        vec3 col = mix(uSky * 1.15, vec3(1.0), 0.45) + vec3(1.0, 0.97, 0.9) * back;
        o = vec4(col, clamp(across * along * 0.85 + back * 0.3, 0.0, 1.0) * vA);
        return;
    }
    float tip = 1.0 - 0.45 * sin(3.14159 * vUV.x);                     // between two points the rim dips: the crown's fingers
    if (vUV.y > tip) discard;
    vec3 N = normalize(vN);
    if (dot(N, V) < 0.0) N = -N;                                         // the inside of the sheet shows too
    float fres = 0.04 + 0.96 * pow(1.0 - clamp(dot(N, V), 0.0, 1.0), 4.0);
    vec3 R = reflect(-V, N);
    float spec = pow(max(dot(R, uSun), 0.0), 60.0) * 2.5 * sun;
    float rim = smoothstep(0.55, 0.95, vUV.y / tip);                     // the thicker, beaded rim
    vec3 sky = mix(uSky * 0.7, uSky * 1.3, clamp(R.y * 0.5 + 0.5, 0.0, 1.0));
    vec3 col = sky * (0.6 + 0.5 * fres) + vec3(1.0, 0.97, 0.92) * (spec + back) + vec3(0.15) * rim;
    float a = (0.14 + 0.5 * fres + 0.4 * rim + back * 0.3) * vA;
    o = vec4(col, clamp(a + spec * 0.4, 0.0, 0.92));
})";

// the near-drop fragment shader: the water-drop lens (uDroplets = 1; 0 is an unused flat ring)
static const char* kWxSplashFS = R"(#version 330 core
in float vA; in vec2 vUV; in vec3 vCenter; in vec3 vE1; in vec3 vE2; in vec2 vD; in vec2 vCtr;
uniform vec4 uCol; uniform int uDroplets; uniform vec3 uCam, uSun, uSky; uniform float uSunI;
uniform sampler2D uScene; uniform vec2 uViewSize; out vec4 o;
void main() {
    float d2 = dot(vUV, vUV);
    if (d2 > 1.0) discard;
    if (uDroplets == 0) {
        float d = sqrt(d2);
        float ring = smoothstep(0.6, 0.78, d) * (1.0 - smoothstep(0.88, 1.0, d));
        o = vec4(uCol.rgb, uCol.a * vA * ring);
        return;
    }
    // A water drop is a lens: it shows the scene behind it upside-down and wide-angle (refraction, sampled from the already
    // drawn view), darker toward the rim where the light is bent away, with Fresnel reflection of the sky, a sharp sun
    // highlight and a soft caustic where sunlight is focused through it.
    float r = sqrt(d2);
    float z = sqrt(1.0 - d2);
    vec3 fwd = normalize(uCam - vCenter);
    vec3 N = normalize(vE1 * vUV.x + vE2 * vUV.y + fwd * z);
    float ndv = clamp(dot(N, fwd), 0.0, 1.0);
    float fres = 0.02 + 0.98 * pow(1.0 - ndv, 5.0);
    vec2 off = gl_FragCoord.xy - vCtr;                                     // this pixel relative to the drop's centre, in pixels
    float lens = 1.15 + 1.9 * (1.0 - z);                                   // inverted, and the rim looks at a much wider area
    vec2 sp = clamp(vCtr - off * lens, vec2(1.0), uViewSize - vec2(1.0));
    vec3 refr = texture(uScene, sp / uViewSize).rgb * vec3(0.93, 0.97, 1.0);
    refr *= 1.0 - 0.6 * smoothstep(0.62, 1.0, r);                          // the rim bends light away
    vec3 R = reflect(-fwd, N);
    float spec = pow(max(dot(R, uSun), 0.0), 140.0) * 3.5 * min(uSunI, 1.5);
    float spec2 = pow(max(dot(vec3(-R.x, R.y, -R.z), uSun), 0.0), 60.0) * 0.5 * min(uSunI, 1.5);   // a second, dimmer window glint
    vec3 T = refract(-fwd, N, 0.75);
    float caustic = pow(max(dot(T, uSun), 0.0), 6.0) * 0.55 * min(uSunI, 1.5) * smoothstep(0.2, 0.9, r);
    vec3 col = refr * (1.0 - fres * 0.85) + uSky * fres * 1.2 + vec3(1.0, 0.97, 0.9) * (spec + spec2 + caustic);
    col *= 1.0 - 0.3 * smoothstep(0.85, 1.0, r);                           // a thin dark meniscus line at the edge
    o = vec4(col, vA * (1.0 - smoothstep(0.93, 1.0, r)));
})";

// ── near rain drops: lens impostors in a small volume around the camera (fragment shader = the splash droplet's) ──
static const char* kWxBulbVS = R"(#version 330 core
uniform mat4 uVP; uniform vec3 uCam, uRight, uUp; uniform float uTime, uBox, uLo, uHeight, uSpeed, uWind, uPix, uFade;
uniform vec2 uViewSize;
out float vA; out vec2 vUV; out vec3 vCenter; out vec3 vE1; out vec3 vE2; out vec2 vD; out vec2 vCtr;
)";
static const char* kWxBulbVS2 = R"(
void main() {
    int ck = gl_VertexID % 6;
    vec2 c = vec2((ck == 1 || ck == 2 || ck == 4) ? 1.0 : -1.0, (ck == 2 || ck == 4 || ck == 5) ? 1.0 : -1.0);
    float id = float(gl_VertexID / 6) + 5000.0;
    vec3 r = vec3(wxh(id), wxh(id + 17.3), wxh(id + 41.9));
    float dmm = 1.6 + 2.6 * wxh(id + 3.7);                            // the big ones
    float vt = wxVt(dmm, uSpeed) * 0.7;                               // a touch slower than real so the shape reads
    float q = mod(uTime * vt + r.y * uHeight, uHeight);
    float y = uLo + uHeight - q;
    vec2 wind = uWind * uWindDir;
    vec2 xz = wxXZ(r, uTime, uCam.xz, uBox, wind);
    float h = wxSurf(xz);
    vA = 0.0; vUV = vec2(0.0); vCenter = vec3(0.0); vE1 = vec3(1.0, 0.0, 0.0); vE2 = vec3(0.0, 1.0, 0.0); vD = vec2(1.0, 0.0); vCtr = vec2(0.0);
    gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
    if (y <= h) return;                                               // landed on something
    vec3 p = vec3(xz.x, y, xz.y);
    vec3 vel = vec3(wind.x, -max(uSpeed, 1.0), wind.y);   // the same slant as the streaks
    float dist = length(p - uCam);
    float rad = dmm * 0.0005 * 1.5;                                   // real size (radius = half the diameter), a touch larger so it reads
    float R = clamp(rad, dist * 1.0 / uPix, dist * 4.0 / uPix);       // 2 to 8 px across on screen, however close
    float stretch = 0.3 + 0.07 * dmm;                                 // elongated along the fall
    vec2 dir2 = vec2(dot(vel, uRight), dot(vel, uUp));
    float l2 = length(dir2);
    dir2 = l2 > 1e-3 ? dir2 / l2 : vec2(0.0, -1.0);
    vec3 e1 = uRight * dir2.x + uUp * dir2.y;
    vec3 e2 = uRight * (-dir2.y) + uUp * dir2.x;
    gl_Position = uVP * vec4(p + e1 * c.x * R * (1.0 + stretch) + e2 * c.y * R, 1.0);
    vUV = c; vCenter = p; vE1 = e1; vE2 = e2; vD = dir2;
    vec4 cc = uVP * vec4(p, 1.0);
    vCtr = (cc.xy / cc.w * 0.5 + 0.5) * uViewSize;
    vA = smoothstep(0.6, 2.0, dist) * (1.0 - smoothstep(uBox * 0.35, uBox * 0.5, dist)) * uFade * smoothstep(h, h + 0.1, y);
})";

// ── wet ground: darkening + sky-mirroring puddles on a big plane that follows the camera; dry where something covers it ──
static const char* kWxWetVS = R"(#version 330 core
uniform mat4 uVP; uniform vec3 uCam; uniform float uRange;
out vec3 vW;
void main() {
    int ck = gl_VertexID % 6;
    vec2 c = vec2((ck == 1 || ck == 2 || ck == 4) ? 1.0 : -1.0, (ck == 2 || ck == 4 || ck == 5) ? 1.0 : -1.0);
    vec3 p = vec3(uCam.x + c.x * uRange, 0.004, uCam.z + c.y * uRange);
    vW = p;
    gl_Position = uVP * vec4(p, 1.0);
})";
static const char* kWxWetFS1 = R"(#version 330 core
in vec3 vW; uniform vec3 uCam, uSky; uniform float uWet, uFade, uRange;
out vec4 o;
)";
static const char* kWxWetFS2 = R"(
void main() {
    vec2 q = vW.xz;
    float n = 0.7 * wxn2(q * 0.11) + 0.3 * wxn2(q * 0.43);
    float puddle = smoothstep(0.52, 0.72, n) * uWet;              // puddles only form once the ground is soaked
    float d = length(vW - uCam);
    float edge = 1.0 - smoothstep(uRange * 0.6, uRange * 0.95, d);
    float covered = smoothstep(0.03, 0.3, wxSurf(q));       // under a roof / an object: no rain reaches it
    vec3 V = normalize(uCam - vW);
    float fres = 0.04 + 0.96 * pow(1.0 - clamp(V.y, 0.0, 1.0), 5.0);   // grazing angles mirror the sky
    float wet = uWet * uFade * edge * (1.0 - covered);
    // wet ground is evenly a little darker; puddles are water - they MIRROR the sky instead of going black (the old dark
    // puddles read as blotchy shadows on the ground)
    float dark = wet * 0.16;
    float refl = wet * (0.06 + 0.5 * puddle) * (0.25 + 0.75 * fres);
    vec3 col = mix(vec3(0.05, 0.055, 0.065), uSky, refl / max(dark + refl, 1e-4));
    o = vec4(col, min(dark + refl, 0.6));
})";

// ── mist: soft low banks (camera-facing, flattened) drifting near the ground ──
static const char* kWxMistVS = R"(#version 330 core
uniform mat4 uVP; uniform vec3 uCam, uRight; uniform float uTime, uRange;
out vec2 vUV; out float vA;
)";
static const char* kWxMistVS2 = R"(
void main() {
    int ck = gl_VertexID % 6;
    vec2 c = vec2((ck == 1 || ck == 2 || ck == 4) ? 1.0 : -1.0, (ck == 2 || ck == 4 || ck == 5) ? 1.0 : -1.0);
    float id = float(gl_VertexID / 6);
    vec3 r = vec3(wxh(id), wxh(id + 17.3), wxh(id + 41.9));
    vec2 drift = vec2(0.7, 0.3) * uTime * (0.4 + 0.6 * wxh(id + 5.1));
    vec2 xz = uCam.xz + (mod(r.xz * uRange * 2.0 + drift - uCam.xz, uRange * 2.0) - uRange);
    float size = 10.0 + 26.0 * wxh(id + 9.0);
    float hy = 1.5 + 3.5 * wxh(id + 13.0);
    vec3 p = vec3(xz.x, hy * 0.95, xz.y);
    float d = length(p - uCam);
    gl_Position = uVP * vec4(p + uRight * c.x * size + vec3(0.0, c.y * hy, 0.0), 1.0);
    vUV = c;
    vA = smoothstep(4.0, 22.0, d) * (1.0 - smoothstep(uRange * 0.55, uRange, d));
})";
static const char* kWxMistFS = R"(#version 330 core
in vec2 vUV; in float vA; uniform vec4 uCol; out vec4 o;
void main() {
    float d = dot(vUV, vUV);
    if (d > 1.0) discard;
    float g = 1.0 - d;
    o = vec4(uCol.rgb, uCol.a * vA * g * g);
})";

// ── snow: one camera-facing quad per flake ──
static const char* kWxSnowVS = R"(#version 330 core
uniform mat4 uVP; uniform vec3 uCam, uRight, uUp; uniform float uTime, uBox, uLo, uHeight, uSpeed, uWind, uSize, uTurb, uPix, uFade;
out float vA; out vec2 vUV;
)";
static const char* kWxSnowVS2 = R"(
void main() {
    int ck = gl_VertexID % 6;
    vec2 c = vec2((ck == 1 || ck == 2 || ck == 4) ? 1.0 : -1.0, (ck == 2 || ck == 4 || ck == 5) ? 1.0 : -1.0);
    float id = float(gl_VertexID / 6);
    vec3 r = vec3(wxh(id), wxh(id + 17.3), wxh(id + 41.9));
    float sz = 0.6 + 0.8 * wxh(id + 3.3);                              // bigger flakes fall a little faster
    float vs = uSpeed * (0.55 + 0.5 * sz);
    float q = mod(uTime * vs + r.y * uHeight, uHeight);
    float y = uLo + uHeight - q;
    vec2 wind = uWind * uWindDir;
    vec2 xz = wxXZ(r, uTime, uCam.xz, uBox, wind)
            + uTurb * vec2(sin(uTime * 0.9 + id * 1.7), cos(uTime * 0.7 + id * 2.3));       // flutter
    float h = wxSurf(xz);
    vA = 0.0; vUV = vec2(0.0);
    gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
    if (y <= h) return;                                                // it touched down
    vec3 p = vec3(xz.x, y, xz.y);
    float d = length(p - uCam);
    float world = uSize * sz;
    float size = clamp(world, d * 3.0 / uPix, d * 14.0 / uPix) * 0.5;   // half size: between about 3 and 14 px across, whatever the distance
    gl_Position = uVP * vec4(p + (uRight * c.x + uUp * c.y) * size, 1.0);
    vUV = c;
    vA = (1.0 - smoothstep(uBox * 0.3, uBox * 0.5, d)) * smoothstep(0.3, 1.2, d) * uFade * smoothstep(h, h + 0.15, y);   // melts into the surface
})";
static const char* kWxSnowFS = R"(#version 330 core
in float vA; in vec2 vUV; uniform vec4 uCol; out vec4 o;
void main() {
    float d = length(vUV);
    if (d > 1.0) discard;
    vec3 col = mix(uCol.rgb, vec3(0.5, 0.58, 0.76), smoothstep(0.45, 1.0, d));   // a cool rim keeps white flakes visible on a bright sky
    o = vec4(col, uCol.a * vA * (1.0 - smoothstep(0.75, 1.0, d)));
})";

// ── lightning: every channel (the bolt, its branches, the streamers, the discharge tree) is a polyline built on the CPU and
// drawn as camera-facing ribbons from a dynamic vertex buffer (position, tangent, side, width multiplier, brightness) ──
static const char* kWxRibbonVS = R"(#version 330 core
layout(location=0) in vec3 aPos;
layout(location=1) in vec3 aTan;
layout(location=2) in vec3 aSWB;
uniform mat4 uVP; uniform vec3 uCam; uniform float uWidth, uMaxDist;
out float vS; out float vB;
void main() {
    vec3 view = aPos - uCam;
    float dist = length(view);
    vec3 perp = normalize(cross(aTan, view) + vec3(1e-6));
    // a constant size on screen up to uMaxDist, real size beyond: a small discharge seen from far away shrinks with distance
    // instead of piling its glowing branches into one bright blob
    float w = uWidth * clamp(dist, 2.0, uMaxDist) * 0.01 * aSWB.y;
    gl_Position = uVP * vec4(aPos + perp * aSWB.x * w, 1.0);
    vS = aSWB.x; vB = aSWB.z;
})";
static const char* kWxRibbonFS = R"(#version 330 core
in float vS; in float vB; uniform vec4 uCol; uniform float uK; out vec4 o;
void main() { o = vec4(uCol.rgb * vB, uCol.a * exp(-vS * vS * uK)); }   // brightness over 1 burns the colour toward white
)";

// ── impact: sparks thrown from the impact and from each point the discharge reaches (motion-stretched, ballistic), and glow ──
static const char* kWxSparkVS = R"(#version 330 core
uniform mat4 uVP; uniform vec3 uCam; uniform vec4 uPts[16]; uniform vec3 uNrm[16]; uniform int uNPts;
uniform float uAge, uPix, uBright, uFloor;
out float vA; out float vHeat; out float vS;
)";
static const char* kWxSparkVS2 = R"(
void main() {
    int k = gl_VertexID % 6;
    float id = float(gl_VertexID / 6);
    float a = (k == 2 || k == 4 || k == 5) ? 1.0 : 0.0;
    float s = (k == 1 || k == 3 || k == 4) ? 1.0 : -1.0;
    vA = 0.0; vHeat = 0.0; vS = s;
    gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
    int pi = wxh(id + 5.9) < 0.4 ? 0 : min(int(wxh(id + 51.3) * float(uNPts)), uNPts - 1);   // many from the impact itself
    vec4 o4 = uPts[pi];
    vec3 n = uNrm[pi];
    float t = uAge - o4.w * (0.8 + 0.4 * wxh(id + 2.2));    // a point throws its sparks when the discharge reaches it
    float life = 0.2 + 0.55 * wxh(id + 7.7);
    if (t <= 0.0 || t > life) return;
    vec3 jit = vec3(wxh(id), wxh(id + 17.3), wxh(id + 41.9)) * 2.0 - 1.0;
    vec3 vel = normalize(n * 1.3 + jit + vec3(0.0, 0.35, 0.0)) * (1.2 + 6.0 * pow(wxh(id + 63.1), 2.0));
    float t0 = max(t - 0.03, 0.0);
    vec3 p1 = o4.xyz + vel * t - vec3(0.0, 4.9 * t * t, 0.0);
    vec3 p0 = o4.xyz + vel * t0 - vec3(0.0, 4.9 * t0 * t0, 0.0);
    p1.y = max(p1.y, uFloor); p0.y = max(p0.y, uFloor);
    vec3 mid = mix(p1, p0, a);
    vec3 view = mid - uCam;
    vec3 dirv = normalize(p1 - p0 + vec3(1e-5));
    vec3 perp = normalize(cross(dirv, view) + vec3(1e-6));
    float hw = max(0.006, length(view) * 1.1 / uPix);
    gl_Position = uVP * vec4(mid + perp * s * hw, 1.0);
    float lifeT = t / life;
    vA = (1.0 - lifeT) * (a > 0.5 ? 0.25 : 1.0) * uBright;
    vHeat = 1.0 - lifeT;
})";
static const char* kWxSparkFS = R"(#version 330 core
in float vA; in float vHeat; in float vS; out vec4 o;
void main() {
    vec3 col = mix(vec3(1.0, 0.42, 0.1), vec3(0.85, 0.92, 1.0), vHeat * vHeat);   // electric white-blue, cooling to molten orange
    o = vec4(col, vA * (1.0 - vS * vS));
})";
static const char* kWxGlowVS = R"(#version 330 core
uniform mat4 uVP; uniform vec3 uCenter, uRight, uUp; uniform float uSize;
out vec2 vUV;
void main() {
    int ck = gl_VertexID % 6;
    vec2 c = vec2((ck == 1 || ck == 2 || ck == 4) ? 1.0 : -1.0, (ck == 2 || ck == 4 || ck == 5) ? 1.0 : -1.0);
    gl_Position = uVP * vec4(uCenter + (uRight * c.x + uUp * c.y) * uSize, 1.0);
    vUV = c;
})";
static const char* kWxGlowFS = R"(#version 330 core
in vec2 vUV; uniform vec4 uCol; out vec4 o;
void main() {
    float d = dot(vUV, vUV);
    if (d > 1.0) discard;
    float g = exp(-d * 5.0) * (1.0 - d);
    o = vec4(uCol.rgb, uCol.a * g);
})";

// ── fog: one full-screen pass reading the resolved scene depth ──
static const char* kWxFogVS = R"(#version 330 core
out vec2 vNdc;
void main() { vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2) * 2.0 - 1.0; vNdc = p; gl_Position = vec4(p, 0.0, 1.0); })";
static const char* kWxFogFS1 = R"(#version 330 core
in vec2 vNdc;
uniform sampler2D uDepth; uniform vec2 uNearFar; uniform float uTanH, uAspect, uFogFar;
uniform vec3 uCam, uCamF, uCamR, uCamU, uSun, uAmb; uniform float uDensity, uHeight, uNoise, uTime, uWind, uSunI, uScatter;
out vec4 o;
)";
static const char* kWxFogFS2 = R"(
float n3(vec3 p) {                                              // 3D value noise
    vec3 i = floor(p), f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    float n = i.x + i.y * 57.0 + i.z * 113.0;
    return mix(mix(mix(wxh(n), wxh(n + 1.0), f.x), mix(wxh(n + 57.0), wxh(n + 58.0), f.x), f.y),
               mix(mix(wxh(n + 113.0), wxh(n + 114.0), f.x), mix(wxh(n + 170.0), wxh(n + 171.0), f.x), f.y), f.z);
}
float wisp(vec3 p) {                                            // 0.1 .. ~1.9, mean ~1: banks and holes drifting with the wind
    vec3 q = p - vec3(uWindDir.x, 0.0, uWindDir.y) * uWind * uTime;
    float w = 0.62 * n3(q * 0.035) + 0.38 * n3(q * 0.11 + vec3(0.0, uTime * 0.04, 0.0));
    // gentle: deep holes let the darker ground show through as blotches that slide with the view (they read as shadows)
    return mix(1.0, 0.7 + 0.6 * smoothstep(0.2, 0.8, w), uNoise);
}
void main() {
    vec3 rd = normalize(uCamF + uCamR * (vNdc.x * uTanH * uAspect) + uCamU * (vNdc.y * uTanH));
    float d = texelFetch(uDepth, ivec2(gl_FragCoord.xy), 0).r;
    float n = uNearFar.x, f = uNearFar.y;
    float zv = 2.0 * n * f / (f + n - (2.0 * d - 1.0) * (f - n));  // view-space depth of the surface
    float D = d >= 0.99999 ? uFogFar : min(zv / max(dot(rd, uCamF), 1e-3), uFogFar);
    // optical depth of exp(-y / H) along the ray, in closed form
    float H = max(uHeight, 0.1), y0 = max(uCam.y, 0.0), k = rd.y;
    float base = exp(-y0 / H);
    float integ = abs(k) < 1e-4 ? base * D : base * H / k * (1.0 - exp(-k * D / H));
    // the noise, averaged over jittered points along the part of the ray where it shows (it blurs out with distance)
    float jit = wxh(gl_FragCoord.x * 0.731 + gl_FragCoord.y * 17.13 + fract(uTime) * 3.7);
    float span = min(D, 160.0), acc = 0.0;
    for (int i = 0; i < 6; ++i) acc += wisp(uCam + rd * (span * (float(i) + jit) / 6.0));
    float tau = uDensity * integ * mix(1.0, acc / 6.0, clamp(160.0 / max(D, 1.0), 0.35, 1.0));
    float a = 1.0 - exp(-tau);
    float mu = dot(rd, uSun), g = 0.7;
    float hg = (1.0 - g * g) / (12.566 * pow(max(1.0 + g * g - 2.0 * g * mu, 1e-3), 1.5));
    vec3 col = uAmb + vec3(1.0, 0.9, 0.75) * hg * uScatter * min(uSunI, 1.5) * 1.6 * max(uSun.y + 0.1, 0.0);
    o = vec4(col, a);
})";

// the scene depth resolved out of the MSAA target, for the fog
static GLuint g_wxFogDepthTex = 0, g_wxFogFbo = 0;
static int g_wxFogW = 0, g_wxFogH = 0;
static bool ResolveDepthForFogLocked() {
    int W = g_gl.fbW, Hh = g_gl.fbH;
    if (W <= 0 || Hh <= 0 || !g_gl.msFbo || !p_glFramebufferTexture2D) return false;
    if (!g_wxFogDepthTex || W != g_wxFogW || Hh != g_wxFogH) {
        if (!g_wxFogDepthTex) glGenTextures(1, &g_wxFogDepthTex);
        glBindTexture(GL_TEXTURE_2D, g_wxFogDepthTex);
        glTexImage2D(GL_TEXTURE_2D, 0, GL_DEPTH_COMPONENT24_, W, Hh, 0, GL_DEPTH_COMPONENT, GL_FLOAT, nullptr);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_COMPARE_MODE, 0);
        if (!g_wxFogFbo) p_glGenFramebuffers(1, &g_wxFogFbo);
        p_glBindFramebuffer(GL_FRAMEBUFFER, g_wxFogFbo);
        p_glFramebufferTexture2D(GL_FRAMEBUFFER, GL_DEPTH_ATTACHMENT, GL_TEXTURE_2D, g_wxFogDepthTex, 0);
        glDrawBuffer(GL_NONE);
        glReadBuffer(GL_NONE);
        bool ok = p_glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE;
        p_glBindFramebuffer(GL_FRAMEBUFFER, g_gl.msFbo);
        if (!ok) return false;
        g_wxFogW = W; g_wxFogH = Hh;
    }
    p_glBindFramebuffer(GL_READ_FRAMEBUFFER, g_gl.msFbo);
    p_glBindFramebuffer(GL_DRAW_FRAMEBUFFER, g_wxFogFbo);
    p_glBlitFramebuffer(0, 0, W, Hh, 0, 0, W, Hh, GL_DEPTH_BUFFER_BIT, GL_NEAREST);   // MSAA depth -> one sample per pixel
    p_glBindFramebuffer(GL_FRAMEBUFFER, g_gl.msFbo);
    return true;
}

static const char* kWxFlashFS = R"(#version 330 core
uniform vec4 uCol; out vec4 o;
void main() { o = uCol; })";
static const char* kWxFlashVS = R"(#version 330 core
void main() { vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2) * 2.0 - 1.0; gl_Position = vec4(p, 0.0, 1.0); })";

static void InitWeatherProgramsLocked() {
    if (g_wxTried) return;
    g_wxTried = true;
    auto join = [](const char* a, const char* b, const char* c) { return std::string(a) + b + c; };
    auto join4 = [](const char* a, const char* b, const char* c, const char* d) { return std::string(a) + b + c + d; };
    auto land = [](const char* head, const char* body) { return std::string(head) + kWxHash + kWxField + kWxLand + body; };
    g_wxRain = Link(join4(kWxRainVS, kWxHash, kWxField, kWxRainVS2).c_str(), kWxRainFS);
    g_wxRipple = Link(land(kWxRippleVS, kWxRippleVS2).c_str(), kWxRippleFS);
    g_wxCrown = Link(land(kWxCrownVS, kWxCrownVS2).c_str(), kWxCrownFS);
    g_wxSnow = Link(join4(kWxSnowVS, kWxHash, kWxField, kWxSnowVS2).c_str(), kWxSnowFS);
    g_wxBulb = Link(join4(kWxBulbVS, kWxHash, kWxField, kWxBulbVS2).c_str(), kWxSplashFS);
    g_wxWet = Link(kWxWetVS, join4(kWxWetFS1, kWxHash, kWxField, kWxWetFS2).c_str());
    g_wxMist = Link(join(kWxMistVS, kWxHash, kWxMistVS2).c_str(), kWxMistFS);
    g_wxRibbon = Link(kWxRibbonVS, kWxRibbonFS);
    g_wxSpark = Link(join(kWxSparkVS, kWxHash, kWxSparkVS2).c_str(), kWxSparkFS);
    g_wxGlow = Link(kWxGlowVS, kWxGlowFS);
    g_wxFlash = Link(kWxFlashVS, kWxFlashFS);
    g_wxFog = Link(kWxFogVS, join(kWxFogFS1, kWxHash, kWxFogFS2).c_str());
    g_wxWater = Link(kWxWaterVS, kWxWaterFS);
}

// ═══════════════════════════════════════════════ helpers ═══════════════════════════════════════════════
static void WxF(GLuint prog, const char* name, float v) { p_glUniform1f(p_glGetUniformLocation(prog, name), v); }
static void WxI(GLuint prog, const char* name, int v) { p_glUniform1i(p_glGetUniformLocation(prog, name), v); }
static void WxV2(GLuint prog, const char* name, float x, float y) { float a[2] = {x, y}; p_glUniform2fv(p_glGetUniformLocation(prog, name), 1, a); }
static void WxV3(GLuint prog, const char* name, V3 v) { float a[3] = {v.x, v.y, v.z}; p_glUniform3fv(p_glGetUniformLocation(prog, name), 1, a); }
static void WxV4(GLuint prog, const char* name, float r, float g, float b, float a) { float c[4] = {r, g, b, a}; p_glUniform4fv(p_glGetUniformLocation(prog, name), 1, c); }
static void WxM(GLuint prog, const char* name, const M4& m) { p_glUniformMatrix4fv(p_glGetUniformLocation(prog, name), 1, GL_FALSE, m.m); }

static double WxHash(double x) { double s = std::sin(x * 12.9898) * 43758.5453; return s - std::floor(s); }
static float WxSmooth(float a, float b, float x) { float t = std::clamp((x - a) / (b - a), 0.0f, 1.0f); return t * t * (3.0f - 2.0f * t); }

// ═══════════════════════════════════════════════ collision field ═══════════════════════════════════════════════
// A top-down orthographic depth render of the scene around the camera: depth -> height of the highest surface at every (x, z).
struct WxCollision {
    GLuint tex = 0, fbo = 0;
    bool ok = false, tried = false, valid = false;
    float cx = 0, cz = 0;
    int frame = 0;
};
static WxCollision g_wxCol;
static const int kWxColSize = 1024;
static const float kWxColHalf = 70.0f, kWxColTop = 250.0f, kWxColFar = 250.0f;

static bool WxRenderCollisionLocked(V3 eye) {
    WxCollision& c = g_wxCol;
    if (!c.tried) {
        c.tried = true;
        if (!p_glFramebufferTexture2D || !g_sky.depthProg) return false;
        GLint prevFbo = 0;
        glGetIntegerv(GL_FRAMEBUFFER_BINDING_, &prevFbo);
        glGenTextures(1, &c.tex);
        glBindTexture(GL_TEXTURE_2D, c.tex);
        glTexImage2D(GL_TEXTURE_2D, 0, GL_DEPTH_COMPONENT24_, kWxColSize, kWxColSize, 0, GL_DEPTH_COMPONENT, GL_FLOAT, nullptr);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_COMPARE_MODE, 0);   // plain depth values, no shadow comparison
        p_glGenFramebuffers(1, &c.fbo);
        p_glBindFramebuffer(GL_FRAMEBUFFER, c.fbo);
        p_glFramebufferTexture2D(GL_FRAMEBUFFER, GL_DEPTH_ATTACHMENT, GL_TEXTURE_2D, c.tex, 0);
        glDrawBuffer(GL_NONE);
        glReadBuffer(GL_NONE);
        c.ok = p_glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE;
        p_glBindFramebuffer(GL_FRAMEBUFFER, (GLuint)prevFbo);
    }
    if (!c.ok) return false;
    // snap the map to its own texel grid so it does not shimmer while the camera moves; the scene is mostly static, so refresh every other frame
    const float texel = 2.0f * kWxColHalf / kWxColSize;
    // the map stays where it is until the camera has moved well away from its centre: orbiting must not redraw the whole scene into it
    // every frame (a big model made that a stutter); moving things (objects, waves) refresh it a few times a second
    float cx = c.cx, cz = c.cz;
    bool moved = !c.valid || std::fabs(eye.x - c.cx) > 18.0f || std::fabs(eye.z - c.cz) > 18.0f;
    if (moved) { cx = std::floor(eye.x / texel) * texel; cz = std::floor(eye.z / texel) * texel; }
    c.cx = cx; c.cz = cz;
    if (c.valid && !moved && (++c.frame % 5)) return true;
    const float R = kWxColHalf, top = kWxColTop, farD = kWxColFar;
    M4 m{};   // column-major: clip.x = (x - cx) / R, clip.y = (z - cz) / R, clip.z = 2 (top - y) / farD - 1, so depth = (top - y) / farD
    m.m[0 * 4 + 0] = 1.0f / R;  m.m[3 * 4 + 0] = -cx / R;
    m.m[2 * 4 + 1] = 1.0f / R;  m.m[3 * 4 + 1] = -cz / R;
    m.m[1 * 4 + 2] = -2.0f / farD; m.m[3 * 4 + 2] = 2.0f * top / farD - 1.0f;
    m.m[3 * 4 + 3] = 1.0f;
    GLint prevFbo = 0, prevVp[4] = {0, 0, 0, 0};
    glGetIntegerv(GL_FRAMEBUFFER_BINDING_, &prevFbo);
    glGetIntegerv(GL_VIEWPORT, prevVp);
    GLboolean wasMs = glIsEnabled(GL_MULTISAMPLE), wasCull = glIsEnabled(GL_CULL_FACE), wasBlend = glIsEnabled(GL_BLEND);
    p_glBindFramebuffer(GL_FRAMEBUFFER, c.fbo);
    glViewport(0, 0, kWxColSize, kWxColSize);
    glDisable(GL_MULTISAMPLE);
    glDisable(GL_CULL_FACE);
    glDisable(GL_BLEND);
    glEnable(GL_DEPTH_TEST);
    glDepthMask(GL_TRUE);
    glClear(GL_DEPTH_BUFFER_BIT);
    p_glUseProgram(g_sky.depthProg);
    for (auto& e : g_vp.entities) {
        if (e.hidden || !e.vao || e.gpuVerts <= 0 || e.emissive || e.isCamera || e.lightType != 0) continue;
        M4 mvp = Mul(m, e.Model());
        p_glUniformMatrix4fv(g_sky.dMVP, 1, GL_FALSE, mvp.m);
        p_glBindVertexArray(e.vao);
        glDrawArrays(GL_TRIANGLES, 0, e.gpuVerts);
    }
    DrawWorldDepthLocked(m, cx, cz, R);   // the World tiles: rain lands on the sea surface, mountains and plains too
    p_glBindFramebuffer(GL_FRAMEBUFFER, (GLuint)prevFbo);
    glViewport(prevVp[0], prevVp[1], prevVp[2], prevVp[3]);
    if (wasMs) glEnable(GL_MULTISAMPLE);
    if (wasCull) glEnable(GL_CULL_FACE);
    if (wasBlend) glEnable(GL_BLEND);
    c.valid = true;
    return true;
}

// bind the height map on texture unit 1 and tell a program where it is (no map: the field is flat ground)
static void WxBindCollision(GLuint prog) {
    WxI(prog, "uMap", 1);
    const WxCollision& c = g_wxCol;
    WxV3(prog, "uMapInfo", c.ok && c.valid ? v3(c.cx, c.cz, kWxColHalf) : v3(0, 0, 0));
    WxV2(prog, "uMapDepth", kWxColTop, kWxColFar);
}

// the scene as drawn so far, as a texture the drops refract (the MSAA target is resolved, then copied)
static GLuint g_wxSceneTex = 0;
static int g_wxSceneW = 0, g_wxSceneH = 0;
static bool GrabSceneForDropsLocked() {
    int W = g_gl.fbW, Hh = g_gl.fbH;
    if (W <= 0 || Hh <= 0 || !g_gl.msFbo || !g_gl.rsFbo) return false;
    if (!g_wxSceneTex) glGenTextures(1, &g_wxSceneTex);
    glBindTexture(GL_TEXTURE_2D, g_wxSceneTex);
    if (W != g_wxSceneW || Hh != g_wxSceneH) {
        glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, W, Hh, 0, GL_RGBA, GL_UNSIGNED_BYTE, nullptr);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        g_wxSceneW = W; g_wxSceneH = Hh;
    }
    p_glBindFramebuffer(GL_READ_FRAMEBUFFER, g_gl.msFbo);
    p_glBindFramebuffer(GL_DRAW_FRAMEBUFFER, g_gl.rsFbo);
    p_glBlitFramebuffer(0, 0, W, Hh, 0, 0, W, Hh, GL_COLOR_BUFFER_BIT, GL_NEAREST);   // resolve the MSAA image
    p_glBindFramebuffer(GL_READ_FRAMEBUFFER, g_gl.rsFbo);
    glCopyTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, 0, 0, W, Hh);
    p_glBindFramebuffer(GL_FRAMEBUFFER, g_gl.msFbo);                                   // back to drawing into the scene target
    p_glActiveTexture(0x84C0);
    glBindTexture(GL_TEXTURE_2D, g_wxSceneTex);
    return true;
}

// the ripple accumulation buffer (RGBA16F: screen offset + world slope, summed) sharing the resolved scene depth
static GLuint g_wxAccTex = 0, g_wxAccFbo = 0;
static int g_wxAccW = 0, g_wxAccH = 0;
static bool BeginRippleAccumLocked(GLuint depthTex) {
    int W = g_gl.fbW, Hh = g_gl.fbH;
    if (W <= 0 || Hh <= 0 || !p_glFramebufferTexture2D) return false;
    if (!g_wxAccTex || W != g_wxAccW || Hh != g_wxAccH) {
        if (!g_wxAccTex) glGenTextures(1, &g_wxAccTex);
        glBindTexture(GL_TEXTURE_2D, g_wxAccTex);
        glTexImage2D(GL_TEXTURE_2D, 0, 0x881A /*GL_RGBA16F*/, W, Hh, 0, GL_RGBA, GL_FLOAT, nullptr);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
        g_wxAccW = W; g_wxAccH = Hh;
    }
    if (!g_wxAccFbo) p_glGenFramebuffers(1, &g_wxAccFbo);
    p_glBindFramebuffer(GL_FRAMEBUFFER, g_wxAccFbo);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, 0x8CE0 /*GL_COLOR_ATTACHMENT0*/, GL_TEXTURE_2D, g_wxAccTex, 0);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, GL_DEPTH_ATTACHMENT, GL_TEXTURE_2D, depthTex, 0);
    if (p_glCheckFramebufferStatus(GL_FRAMEBUFFER) != GL_FRAMEBUFFER_COMPLETE) { p_glBindFramebuffer(GL_FRAMEBUFFER, g_gl.msFbo); return false; }
    GLfloat cc[4];
    glGetFloatv(GL_COLOR_CLEAR_VALUE, cc);
    glClearColor(0.0f, 0.0f, 0.0f, 0.0f);
    glClear(GL_COLOR_BUFFER_BIT);
    glClearColor(cc[0], cc[1], cc[2], cc[3]);
    return true;
}

// ═══════════════════════════════════════════════ lightning ═══════════════════════════════════════════════
// a small deterministic random stream (xorshift64*), so one strike always builds the same bolt
struct WxRng {
    unsigned long long s;
    explicit WxRng(unsigned long long seed) : s(seed * 0x9E3779B97F4A7C15ull + 0x632BE59BD9B4E019ull) { if (!s) s = 1; }
    float U() { s ^= s >> 12; s ^= s << 25; s ^= s >> 27; return (float)((s * 0x2545F4914F6CDD1Dull) >> 40) / 16777216.0f; }
    float S() { return U() * 2.0f - 1.0f; }
    float G() { return (U() + U() + U() - 1.5f) * 2.0f; }   // roughly normal, sd 1
};

// Fractal midpoint displacement from a to b (how Houdini lightning setups build a channel): each pass splits every segment at its
// middle and pushes the new point sideways by a random amount proportional to that segment's length, so the kinks are
// self-similar from hundreds of metres down to a metre.
static void WxJag(std::vector<V3>& out, V3 a, V3 b, int levels, float rough, WxRng& rng, float roughBig = -1.0f) {
    std::vector<V3> pts = {a, b}, nx;
    for (int l = 0; l < levels; ++l) {
        nx.clear();
        for (size_t i = 0; i + 1 < pts.size(); ++i) {
            V3 p = pts[i], q = pts[i + 1], d = q - p;
            float L = len(d);
            V3 dn = d * (1.0f / std::max(L, 1e-6f));
            V3 rv = v3(rng.G(), rng.G(), rng.G());
            rv = rv - dn * dot(rv, dn);                        // sideways only
            nx.push_back(p);
            nx.push_back((p + q) * 0.5f + rv * (L * (l < 3 && roughBig >= 0.0f ? roughBig : rough)));   // big passes: the overall wander
        }
        nx.push_back(pts.back());
        pts.swap(nx);
    }
    out = pts;
}

// where the current strike lands (chosen once per strike): the highest point of an object in range, or open ground
struct WxStrike {
    long long idx = -1;
    V3 bottom = v3(0, 0, 0);
    bool onObject = false;
    std::string entity;                 // the struck object
    V3 center = v3(0, 0, 0), extent = v3(0.3f, 0.0f, 0.3f);   // its world bounding box (ground strikes: a small patch)
    std::vector<V3> tri;                // world triangles (3 points each) of the struck object, thinned to a few thousand
    std::vector<V3> triN;               // their outward normals
    std::vector<float> cum;             // cumulative area, for area-weighted random surface points
    // the discharge tree: a shortest-path tree over sample points of the surface; each path runs from the impact point out to a far point
    struct Pt { V3 p, n; float dist; };
    std::vector<Pt> nodes;
    std::vector<std::vector<int>> paths;   // node indices, root first
    std::vector<int> cnt;                   // per node: how many paths run through it (the root carries them all)
    M4 prevInv{};                           // the struck object's inverse transform when the contact was last placed: a moving
                                            // object carries its discharge, impact point and the bolt's lower end with it
    float maxDist = 1.0f, linkR = 0.1f;
};
static WxStrike g_wxStrike;

// a random point on the struck object's surface (area-weighted) and its outward normal; r1..r3 are uniform randoms
static bool WxSurfacePoint(double r1, double r2, double r3, V3& p, V3& n) {
    const WxStrike& s = g_wxStrike;
    if (s.cum.empty()) return false;
    float target = (float)(r1 * s.cum.back());
    size_t i = std::lower_bound(s.cum.begin(), s.cum.end(), target) - s.cum.begin();
    if (i >= s.cum.size()) i = s.cum.size() - 1;
    float u = (float)r2, v = (float)r3;
    if (u + v > 1.0f) { u = 1.0f - u; v = 1.0f - v; }
    p = s.tri[i * 3] * (1.0f - u - v) + s.tri[i * 3 + 1] * u + s.tri[i * 3 + 2] * v;
    n = s.triN[i];
    return true;
}

// Builds the discharge tree for the current strike: sample points on the surface (or the ground), connect near neighbours with a
// cost that prefers staying on one face, run Dijkstra from the impact point and keep the paths to a spread of far points.
static void WxBuildDischargeTree(long long idx, float reach) {
    WxStrike& s = g_wxStrike;
    s.nodes.clear(); s.paths.clear(); s.cnt.clear();
    const int N = 480;
    s.nodes.push_back({v3(s.bottom.x, s.bottom.y + 0.02f, s.bottom.z), s.onObject ? norm(v3(s.bottom.x - s.center.x, s.bottom.y - s.center.y, s.bottom.z - s.center.z)) : v3(0, 1, 0), 0.0f});
    float area = s.cum.empty() ? 3.14159f * reach * reach : s.cum.back();
    for (int i = 0; i < N; ++i) {
        double sd = idx * 71.3 + i * 3.7;
        V3 p, n;
        if (!s.cum.empty()) {
            if (!WxSurfacePoint(WxHash(sd), WxHash(sd + 1.1), WxHash(sd + 2.2), p, n)) break;
            if (len(p - s.bottom) > reach * 1.3f) continue;   // keep the samples near the impact
            p = p + n * 0.02f;
        } else {
            float a = (float)(WxHash(sd) * 6.2831853), r = reach * std::sqrt((float)WxHash(sd + 1.1));
            p = v3(s.bottom.x + std::cos(a) * r, s.bottom.y + 0.04f, s.bottom.z + std::sin(a) * r);
            n = v3(0, 1, 0);
        }
        s.nodes.push_back({p, n, 0.0f});
    }
    int M = (int)s.nodes.size();
    if (M < 8) return;
    float spacing = std::sqrt(std::max(area, 1e-3f) / (float)N);
    float linkR = std::max(3.2f * spacing, reach * 0.06f);
    s.linkR = linkR;
    std::vector<std::vector<std::pair<int, float>>> adj(M);
    for (int a = 0; a < M; ++a)
        for (int b = a + 1; b < M; ++b) {
            float d = len(s.nodes[a].p - s.nodes[b].p);
            if (d > linkR) continue;
            float nd = dot(s.nodes[a].n, s.nodes[b].n);
            if (nd < -0.2f) continue;                                   // not across a thin sheet
            float cost = d * (1.0f + 1.5f * (1.0f - std::max(nd, 0.0f)));   // staying on one face is cheaper than turning a corner
            adj[a].push_back({b, cost});
            adj[b].push_back({a, cost});
        }
    std::vector<float> dist(M, 1e30f);
    std::vector<int> prev(M, -1);
    typedef std::pair<float, int> QE;
    std::priority_queue<QE, std::vector<QE>, std::greater<QE>> pq;
    dist[0] = 0.0f; pq.push({0.0f, 0});
    while (!pq.empty()) {
        auto [d, u] = pq.top(); pq.pop();
        if (d > dist[u]) continue;
        for (auto& [v, w] : adj[u])
            if (d + w < dist[v]) { dist[v] = d + w; prev[v] = u; pq.push({dist[v], v}); }
    }
    float maxD = 0.0f;
    for (int i = 0; i < M; ++i) { s.nodes[i].dist = dist[i]; if (dist[i] < 1e29f) maxD = std::max(maxD, dist[i]); }
    s.maxDist = std::max(maxD, 1e-3f);
    // the branch ends: spread over the far half of what is reachable, with a few closer ones
    std::vector<int> cand;
    for (int i = 1; i < M; ++i) if (dist[i] < 1e29f && dist[i] > 0.3f * maxD) cand.push_back(i);
    for (int k = 0; k < 36 && !cand.empty(); ++k) {
        int pick = cand[(size_t)(WxHash(idx * 13.1 + k * 5.3) * cand.size()) % cand.size()];
        std::vector<int> path;
        for (int v = pick; v >= 0; v = prev[v]) path.push_back(v);
        std::reverse(path.begin(), path.end());
        if (path.size() >= 2) s.paths.push_back(path);
    }
    s.cnt.assign(M, 0);
    for (const auto& path : s.paths)
        for (int v : path) s.cnt[v]++;
}

static void WxPickStrikeLocked(long long idx, V3 center, float R) {
    WxStrike& s = g_wxStrike;
    s.idx = idx;
    s.onObject = false;
    s.entity.clear(); s.tri.clear(); s.triN.clear(); s.cum.clear(); s.nodes.clear(); s.paths.clear(); s.cnt.clear();
    s.center = v3(0, 0, 0); s.extent = v3(0.3f, 0.0f, 0.3f);
    std::vector<const Entity*> cands;
    for (const auto& e : g_vp.entities) {
        if (e.hidden || e.isCamera || e.lightType || e.emissive || e.positions.empty() || e.faces.empty()) continue;
        float dx = e.pos.x - center.x, dz = e.pos.z - center.z;
        if (dx * dx + dz * dz <= R * R) cands.push_back(&e);
    }
    if (!cands.empty() && WxHash(idx * 6.1) < 0.7) {   // most strikes pick something to hit
        const Entity* e = cands[(size_t)(WxHash(idx * 3.7) * cands.size()) % cands.size()];
        M4 M = e->Model();
        V3 best = v3(0, -1e30f, 0);
        size_t n = e->positions.size() / 3, step = std::max<size_t>(1, n / 20000);
        for (size_t i = 0; i < n; i += step) {
            V3 w = XformPoint(M, v3(e->positions[i * 3], e->positions[i * 3 + 1], e->positions[i * 3 + 2]));
            if (w.y > best.y) best = w;
        }
        if (best.y > -1e29f) {
            s.bottom = best; s.onObject = true; s.entity = e->id; s.prevInv = InverseModel(*e);
            // the object's world box and a thinned list of its triangles, for the discharge tree and the sparks
            V3 lo = v3(1e30f, 1e30f, 1e30f), hi = v3(-1e30f, -1e30f, -1e30f);
            for (size_t i = 0; i < n; i += step) {
                V3 w = XformPoint(M, v3(e->positions[i * 3], e->positions[i * 3 + 1], e->positions[i * 3 + 2]));
                lo = v3(std::min(lo.x, w.x), std::min(lo.y, w.y), std::min(lo.z, w.z));
                hi = v3(std::max(hi.x, w.x), std::max(hi.y, w.y), std::max(hi.z, w.z));
            }
            s.center = (lo + hi) * 0.5f; s.extent = (hi - lo) * 0.5f;
            size_t tris = e->faces.size() / 3, tstep = std::max<size_t>(1, tris / 6000);
            float acc = 0.0f;
            for (size_t t = 0; t < tris; t += tstep) {
                V3 q[3];
                bool ok = true;
                for (int k = 0; k < 3; ++k) {
                    int vi = e->faces[t * 3 + k];
                    if (vi < 0 || (size_t)vi * 3 + 2 >= e->positions.size()) { ok = false; break; }
                    q[k] = XformPoint(M, v3(e->positions[vi * 3], e->positions[vi * 3 + 1], e->positions[vi * 3 + 2]));
                }
                if (!ok) continue;
                V3 nn = cross(q[1] - q[0], q[2] - q[0]);
                float area = len(nn) * 0.5f;
                if (area < 1e-8f) continue;
                nn = norm(nn);
                V3 c = (q[0] + q[1] + q[2]) * (1.0f / 3.0f);
                if (dot(nn, c - s.center) < 0.0f) nn = nn * -1.0f;   // point away from the middle of the object
                acc += area;
                s.tri.push_back(q[0]); s.tri.push_back(q[1]); s.tri.push_back(q[2]);
                s.triN.push_back(nn); s.cum.push_back(acc);
            }
            float diag = std::max(len(s.extent) * 2.0f, 1.0f);
            WxBuildDischargeTree(idx, diag * 0.9f);
            return;
        }
    }
    float ang = (float)(WxHash(idx * 1.7) * 6.2831853), rad = R * (0.25f + 0.75f * std::sqrt((float)WxHash(idx * 2.9)));
    s.bottom = v3(center.x + std::cos(ang) * rad, 0.0f, center.z + std::sin(ang) * rad);
    WxBuildDischargeTree(idx, 5.0f);   // open ground: a patch about 5 m around the impact
}

// the screen-space bloom around a bolt (defined with the VFX, viewport_vfx.inc; the weather lightning uses it too)
struct VfxBloomPt { V3 p; float r, w; };   // world position, world radius (m), weight
static void VfxBloomLocked(const M4& vpm, V3 camU, const std::vector<VfxBloomPt>& pts, int nBlobs, V3 col, float amb);

// the ribbon vertex buffer shared by every lightning channel (position, tangent, side, width multiplier, brightness)
static GLuint g_wxRibVao = 0, g_wxRibVbo = 0;
static std::vector<float> g_wxRibCpu;
struct WxLayer { float width, k, r, g, b, a; };

static void WxRibbonPush(const V3& p, const V3& t, float side, float w, float b) {
    g_wxRibCpu.insert(g_wxRibCpu.end(), {p.x, p.y, p.z, t.x, t.y, t.z, side, w, b});
}
// a polyline as a ribbon, two triangles per segment; width and brightness per point
static void WxRibbonPath(const std::vector<V3>& pts, const std::vector<float>& w, const std::vector<float>& b) {
    size_t n = pts.size();
    for (size_t i = 0; i + 1 < n; ++i) {
        V3 t0 = pts[std::min(i + 1, n - 1)] - pts[i > 0 ? i - 1 : 0];
        V3 t1 = pts[std::min(i + 2, n - 1)] - pts[i];
        WxRibbonPush(pts[i], t0, -1.0f, w[i], b[i]); WxRibbonPush(pts[i], t0, 1.0f, w[i], b[i]); WxRibbonPush(pts[i + 1], t1, -1.0f, w[i + 1], b[i + 1]);
        WxRibbonPush(pts[i], t0, 1.0f, w[i], b[i]); WxRibbonPush(pts[i + 1], t1, 1.0f, w[i + 1], b[i + 1]); WxRibbonPush(pts[i + 1], t1, -1.0f, w[i + 1], b[i + 1]);
    }
}
// uploads what was pushed and draws it once per glow layer (the caller sets additive blending)
static void WxRibbonDraw(const M4& vpm, V3 eye, const WxLayer* layers, int nLayers, float alpha, float maxDist = 1.0e9f) {
    if (g_wxRibCpu.empty() || !g_wxRibbon || alpha <= 0.0f) return;
    const GLsizei stride = 9 * sizeof(float);
    if (!g_wxRibVao) {
        p_glGenVertexArrays(1, &g_wxRibVao);
        p_glGenBuffers(1, &g_wxRibVbo);
        p_glBindVertexArray(g_wxRibVao);
        p_glBindBuffer(GL_ARRAY_BUFFER, g_wxRibVbo);
        p_glVertexAttribPointer(0, 3, GL_FLOAT, GL_FALSE, stride, (void*)0);
        p_glEnableVertexAttribArray(0);
        p_glVertexAttribPointer(1, 3, GL_FLOAT, GL_FALSE, stride, (void*)(3 * sizeof(float)));
        p_glEnableVertexAttribArray(1);
        p_glVertexAttribPointer(2, 3, GL_FLOAT, GL_FALSE, stride, (void*)(6 * sizeof(float)));
        p_glEnableVertexAttribArray(2);
    }
    p_glBindVertexArray(g_wxRibVao);
    p_glBindBuffer(GL_ARRAY_BUFFER, g_wxRibVbo);
    p_glBufferData(GL_ARRAY_BUFFER, (GLsizeiptr)(g_wxRibCpu.size() * sizeof(float)), g_wxRibCpu.data(), GL_STREAM_DRAW);
    p_glUseProgram(g_wxRibbon);
    WxM(g_wxRibbon, "uVP", vpm); WxV3(g_wxRibbon, "uCam", eye); WxF(g_wxRibbon, "uMaxDist", maxDist);
    for (int i = 0; i < nLayers; ++i) {
        const WxLayer& L = layers[i];
        WxF(g_wxRibbon, "uWidth", L.width); WxF(g_wxRibbon, "uK", L.k);
        WxV4(g_wxRibbon, "uCol", L.r, L.g, L.b, std::min(1.0f, L.a * alpha));
        glDrawArrays(GL_TRIANGLES, 0, (GLsizei)(g_wxRibCpu.size() / 9));
    }
    p_glBindVertexArray(g_gl.bgVao);
}

// Pushes the discharge tree grown to `grow` (0..1 of its farthest reach). Every tree edge is drawn once (a path starts where it
// leaves the part already drawn), with width and brightness from how many branches the edge feeds: thick bright trunks, thin
// tips, like a Lichtenberg figure. Each edge is split in four with kinks that are mostly stable and partly re-rolled about 30
// times a second (it crackles), and short twigs flicker off the nodes.
static void WxPushDischargeTree(float grow, double crawl) {
    const WxStrike& st = g_wxStrike;
    if (st.paths.empty() || st.cnt.size() != st.nodes.size()) return;
    const float reachD = st.maxDist * grow;
    const float frontW = 0.1f * st.maxDist;
    const float maxCnt = (float)std::max(1, st.cnt[0]);
    std::vector<char> drawn(st.nodes.size(), 0);
    drawn[0] = 1;
    auto W = [&](int i) { return 0.25f + 0.75f * std::sqrt((float)st.cnt[i] / maxCnt); };
    auto B = [&](int i, float d) {
        float b = 0.45f + 0.75f * std::sqrt((float)st.cnt[i] / maxCnt);
        if (grow < 1.0f) b += 1.4f * std::exp(-std::max(reachD - d, 0.0f) / frontW);   // the advancing tips are hottest
        return b;
    };
    std::vector<V3> pts, twig(3);
    std::vector<float> ws, bs, tw(3), tb(3);
    for (size_t pi = 0; pi < st.paths.size(); ++pi) {
        const std::vector<int>& path = st.paths[pi];
        float flick = WxHash(crawl * 3.7 + pi * 1.9) < 0.1 ? 0.3f : 1.0f;   // a branch dims now and then
        size_t k = 1;
        while (k < path.size() && drawn[path[k]]) ++k;                     // the shared trunk is already drawn
        if (k >= path.size()) continue;
        const WxStrike::Pt& first = st.nodes[path[k - 1]];
        if (first.dist >= reachD) continue;
        pts.assign(1, first.p); ws.assign(1, W(path[k - 1])); bs.assign(1, B(path[k - 1], first.dist) * flick);
        for (; k < path.size(); ++k) {
            int ia = path[k - 1], ib = path[k];
            const WxStrike::Pt& A = st.nodes[ia];
            const WxStrike::Pt& Bn = st.nodes[ib];
            if (A.dist >= reachD) break;
            float f = Bn.dist <= reachD ? 1.0f : (reachD - A.dist) / std::max(Bn.dist - A.dist, 1e-5f);
            V3 d = Bn.p - A.p;
            float L = len(d);
            V3 nrm = norm(A.n + Bn.n + v3(1e-4f, 1e-4f, 1e-4f));
            V3 side = norm(cross(d, nrm) + v3(1e-6f, 0.0f, 0.0f));
            int lo = std::min(ia, ib), hi = std::max(ia, ib);
            for (int sb = 1; sb <= 4; ++sb) {
                float u = sb * 0.25f;
                bool cutHere = u > f;
                if (cutHere) u = f;
                V3 q = A.p + d * u;
                if (!cutHere && sb < 4) {
                    double sd = lo * 17.1 + hi * 3.3 + sb * 1.7;
                    float j = 0.7f * (float)(WxHash(sd) - 0.5) + 0.3f * (float)(WxHash(sd + crawl * 0.71) - 0.5);
                    q = q + side * (j * 2.0f * L * 0.22f) + nrm * ((float)WxHash(sd + 5.5) * 0.25f * L * 0.22f);
                }
                pts.push_back(q);
                ws.push_back(W(ia) + (W(ib) - W(ia)) * u);
                bs.push_back(B(ib, A.dist + (Bn.dist - A.dist) * u) * flick);
                if (cutHere) break;
            }
            if (f < 1.0f) break;
            drawn[ib] = 1;
            if (WxHash(ib * 7.3 + crawl * 0.37) < 0.3) {   // a twig: a short flickering spur off this node, along the surface
                V3 rnd = v3((float)WxHash(ib * 1.3 + crawl) - 0.5f, (float)WxHash(ib * 2.9 + crawl) - 0.5f, (float)WxHash(ib * 4.1 + crawl) - 0.5f);
                V3 td = norm(cross(Bn.n, rnd) + v3(1e-5f, 0.0f, 0.0f));
                V3 ts = norm(cross(td, Bn.n) + v3(1e-5f, 0.0f, 0.0f));
                float tl = st.linkR * (0.35f + 0.5f * (float)WxHash(ib * 5.7 + crawl));
                twig[0] = Bn.p;
                twig[1] = Bn.p + td * (tl * 0.5f) + ts * (tl * 0.5f * ((float)WxHash(ib * 6.1 + crawl) - 0.5f));
                twig[2] = Bn.p + td * tl + ts * (tl * 0.7f * ((float)WxHash(ib * 8.3 + crawl) - 0.5f));
                float bb = B(ib, Bn.dist) * 0.55f * flick;
                tw[0] = W(ib) * 0.5f; tw[1] = 0.2f; tw[2] = 0.1f;
                tb[0] = bb; tb[1] = bb * 0.8f; tb[2] = bb * 0.4f;
                WxRibbonPath(twig, tw, tb);
            }
        }
        if (pts.size() >= 2) WxRibbonPath(pts, ws, bs);
    }
}

// The bolt of one strike: the main channel from the cloud base to the struck point, branches (and branches of branches) that die
// out in the air, and the short upward streamers that rise from the struck surface to meet it. s = metres along the channel
// from the cloud, so the leader can be revealed as it descends.
struct WxBoltPath { std::vector<V3> p; std::vector<float> s; float w0 = 1.0f, w1 = 1.0f, bright = 1.0f; int depth = 0; };
struct WxBoltGeo { long long idx = -1; std::vector<WxBoltPath> paths, streamers; float mainLen = 1.0f; };
static WxBoltGeo g_wxBoltGeo;

static void WxArcLength(WxBoltPath& P, float s0) {
    P.s.resize(P.p.size());
    float acc = s0;
    for (size_t i = 0; i < P.p.size(); ++i) { if (i) acc += len(P.p[i] - P.p[i - 1]); P.s[i] = acc; }
}

// The five bolt styles (the Lightning object's Style). levels / roughBig / rough = how the main channel is built (roughBig for
// the first three midpoint passes = the overall wander, rough for the finer ones = the kinks); branches; forks = strands the
// channel splits into near the ground; strands / strandAmp = braided filaments around every channel; beads = bright clumps
// at kinks; layers = the glow (wide bloom, glow, body, core).
struct WxBoltStyle {
    int levels; float roughBig, rough;
    float branchProb; int maxDepth; float branchLen, branchRough, branchCurl;
    int forks;
    int strands; float strandAmp, strandB;
    float beads;
    WxLayer layers[4];
};
static const WxBoltStyle kWxBoltStyles[5] = {
    // 1 Classic: bright cyan-white, fine kinks, splits into a few strands near the ground
    {8, 0.05f, 0.14f, 0.004f, 1, 0.05f, 0.16f, 0.0f, 3, 1, 1.0f, 0.5f, 0.0f,
     {{2.6f, 2.0f, 0.15f, 0.5f, 0.8f, 0.05f}, {0.8f, 3.0f, 0.3f, 0.75f, 1.0f, 0.22f}, {0.28f, 4.0f, 0.6f, 0.9f, 1.0f, 0.7f}, {0.09f, 3.0f, 0.95f, 1.0f, 1.0f, 1.0f}}},
    // 2 Crackle: hot white core, sharp high-frequency jitter, glowing beads at the kinks
    {9, 0.04f, 0.2f, 0.0f, 1, 0.0f, 0.2f, 0.0f, 0, 0, 0.0f, 0.0f, 1.0f,
     {{1.6f, 2.0f, 0.2f, 0.6f, 0.9f, 0.05f}, {0.6f, 3.0f, 0.35f, 0.8f, 1.0f, 0.3f}, {0.34f, 4.0f, 0.75f, 0.95f, 1.0f, 0.85f}, {0.12f, 3.0f, 1.0f, 1.0f, 1.0f, 1.0f}}},
    // 3 Braided: thin steel-blue strands twisted along the whole length, little glow
    {8, 0.05f, 0.12f, 0.0f, 1, 0.0f, 0.15f, 0.0f, 0, 3, 2.6f, 0.75f, 0.0f,
     {{1.8f, 2.0f, 0.12f, 0.35f, 0.6f, 0.04f}, {0.6f, 3.0f, 0.2f, 0.5f, 0.8f, 0.18f}, {0.2f, 4.0f, 0.35f, 0.65f, 0.9f, 0.6f}, {0.07f, 3.0f, 0.6f, 0.85f, 1.0f, 0.8f}}},
    // 4 Branching: a main channel with many thin, dim, curly tendrils (more toward the cloud)
    {8, 0.06f, 0.15f, 0.012f, 2, 0.08f, 0.18f, 0.5f, 0, 1, 0.8f, 0.4f, 0.0f,
     {{2.2f, 2.0f, 0.12f, 0.4f, 0.75f, 0.05f}, {0.7f, 3.0f, 0.25f, 0.6f, 0.95f, 0.2f}, {0.24f, 4.0f, 0.5f, 0.8f, 1.0f, 0.65f}, {0.08f, 3.0f, 0.85f, 0.95f, 1.0f, 1.0f}}},
    // 5 Plasma: smooth, soft, smoky blue with a wide diffuse glow
    {6, 0.05f, 0.08f, 0.0f, 1, 0.0f, 0.1f, 0.0f, 0, 3, 2.2f, 0.45f, 0.0f,
     {{4.0f, 1.5f, 0.15f, 0.35f, 0.6f, 0.06f}, {1.4f, 2.0f, 0.22f, 0.5f, 0.75f, 0.2f}, {0.45f, 3.0f, 0.35f, 0.62f, 0.85f, 0.45f}, {0.14f, 3.0f, 0.55f, 0.8f, 0.95f, 0.5f}}},
};
static const WxBoltStyle& WxStyle() { return kWxBoltStyles[std::clamp(g_weather.ltStyle, 0, 4)]; }

static void WxBranchFrom(WxBoltGeo& g, size_t parent, WxRng& rng, float groundY) {
    const int depth = g.paths[parent].depth + 1;
    const WxBoltStyle& sty = WxStyle();
    if (depth > sty.maxDepth || sty.branchProb <= 0.0f || g.paths.size() >= 60) return;
    const std::vector<V3> pp = g.paths[parent].p;            // copies: push_back below may move the parent
    const std::vector<float> ps = g.paths[parent].s;
    const float pw0 = g.paths[parent].w0, pw1 = g.paths[parent].w1, pb = g.paths[parent].bright;
    const int n = (int)pp.size();
    const float plen = ps.back() - ps.front();
    const float prob = sty.branchProb * (depth == 1 ? 1.0f : 0.6f);
    const int i0 = std::max(2, n / 25), i1 = (int)(n * (depth == 1 ? 0.85f : 0.7f));
    for (int i = i0; i < i1; ++i) {
        float tt = (float)i / (float)(n - 1);
        if (rng.U() > prob * (1.0f + sty.branchCurl * (1.0f - tt) * 2.0f)) continue;   // Branching: more tendrils toward the cloud
        V3 start = pp[i];
        V3 along = norm(pp[std::min(i + 3, n - 1)] - pp[std::max(i - 3, 0)]);
        V3 out = norm(v3(rng.G(), 0.25f * rng.G(), rng.G()));
        V3 dir = norm(along * 0.75f + out * 0.9f + v3(0.0f, -0.3f, 0.0f));
        float L = plen * sty.branchLen * (0.4f + 0.8f * rng.U());
        V3 end = start + dir * L;
        float floorY = groundY + 3.0f + std::max(start.y - groundY, 0.0f) * 0.1f * rng.U();
        if (end.y < floorY) end.y = floorY;                   // branches die out in the air above the ground
        if (len(end - start) < 1.0f) continue;
        WxBoltPath b;
        WxJag(b.p, start, end, depth == 1 ? 6 : 5, sty.branchRough, rng, sty.branchRough * (1.0f + sty.branchCurl));
        for (V3& q : b.p) q.y = std::max(q.y, groundY + 1.0f);
        WxArcLength(b, ps[i]);
        float t = (float)i / (float)(n - 1);
        b.w0 = (pw0 + (pw1 - pw0) * t) * 0.5f; b.w1 = b.w0 * 0.2f;
        b.bright = pb * (sty.branchCurl > 0.0f ? 0.45f : 0.6f); b.depth = depth;
        g.paths.push_back(std::move(b));
        WxBranchFrom(g, g.paths.size() - 1, rng, groundY);
        if (g.paths.size() >= 60) return;
    }
}

static void WxBuildBoltLocked(long long idx, V3 top, V3 bottom) {
    WxBoltGeo& g = g_wxBoltGeo;
    g.idx = idx; g.paths.clear(); g.streamers.clear();
    WxRng rng((unsigned long long)(idx + 1000003) * 2654435761ull);
    float H = std::max(top.y - bottom.y, 10.0f);
    const WxBoltStyle& sty = WxStyle();
    V3 t2 = v3(top.x + rng.S() * 0.05f * H, top.y, top.z + rng.S() * 0.05f * H);   // nearly vertical, leaning a little
    V3 end = v3(bottom.x, bottom.y + 0.02f, bottom.z);
    WxBoltPath m;
    WxJag(m.p, t2, end, sty.levels, sty.rough, rng, sty.roughBig);
    for (size_t i = 0; i + 1 < m.p.size(); ++i) m.p[i].y = std::max(m.p[i].y, bottom.y + 0.15f);   // never under the struck point
    WxArcLength(m, 0.0f);
    m.w0 = 0.85f; m.w1 = 1.1f; m.bright = 1.0f; m.depth = 0;
    g.paths.push_back(std::move(m));
    const WxStrike& st = g_wxStrike;
    float groundY = std::min(st.onObject ? st.center.y - st.extent.y : bottom.y, bottom.y);
    WxBranchFrom(g, 0, rng, groundY);
    g.mainLen = std::max(g.paths[0].s.back(), 1.0f);
    // Classic: near the ground the channel splits into a few strands that reach the ground beside the strike point
    for (int k = 0; k < sty.forks; ++k) {
        const WxBoltPath& M = g.paths[0];
        size_t n = M.p.size();
        size_t i = (size_t)((0.8f + 0.12f * rng.U()) * (n - 1));
        V3 start = M.p[i];
        float drop = std::max(start.y - groundY, 1.0f);
        V3 fe = v3(bottom.x + rng.S() * drop * 0.25f, groundY + 0.02f, bottom.z + rng.S() * drop * 0.25f);
        WxBoltPath f;
        WxJag(f.p, start, fe, 5, sty.rough, rng);
        for (size_t j = 0; j + 1 < f.p.size(); ++j) f.p[j].y = std::max(f.p[j].y, groundY + 0.1f);
        WxArcLength(f, M.s[i]);
        f.w0 = 0.6f; f.w1 = 0.45f; f.bright = 0.75f; f.depth = 1;
        g.paths.push_back(std::move(f));
    }
    // upward streamers from the struck surface near the impact (the discharge tree's nodes close to its root)
    float scale = st.onObject ? std::clamp(len(st.extent), 0.6f, 4.0f) : 1.5f;
    int ns = 3 + (int)(rng.U() * 3.0f);
    for (int k = 0; k < ns; ++k) {
        V3 base = end, nb = v3(0, 1, 0);
        if (st.nodes.size() > 8) {
            for (int tries = 0; tries < 12; ++tries) {
                const WxStrike::Pt& q = st.nodes[1 + (size_t)(rng.U() * (float)(st.nodes.size() - 1)) % (st.nodes.size() - 1)];
                if (q.dist < 0.45f * st.maxDist) { base = q.p; nb = q.n; break; }
            }
        }
        V3 dir = norm(nb * 0.6f + v3(rng.S() * 0.4f, 1.2f, rng.S() * 0.4f));
        WxBoltPath sp;
        WxJag(sp.p, base, base + dir * (scale * (0.6f + 1.2f * rng.U())), 4, 0.22f, rng);
        WxArcLength(sp, 0.0f);
        sp.w0 = 0.45f; sp.w1 = 0.1f; sp.bright = 0.7f; sp.depth = 3;
        g.streamers.push_back(std::move(sp));
    }
}

static double g_wxBoltCrawlForBeads = 0.0;
// pushes one channel revealed up to `front` metres along it; while the leader descends its tips glow hot
static void WxPushChannel(const WxBoltPath& P, float front, float pathB, bool leader, float tipLen) {
    static std::vector<V3> pts;
    static std::vector<float> ws, bs;
    pts.clear(); ws.clear(); bs.clear();
    size_t n = P.p.size();
    for (size_t i = 0; i < n; ++i) {
        float t = n > 1 ? (float)i / (float)(n - 1) : 0.0f;
        V3 q = P.p[i];
        float s = P.s[i];
        bool cutHere = s > front;
        if (cutHere) {
            if (i == 0) break;
            float f = (front - P.s[i - 1]) / std::max(s - P.s[i - 1], 1e-4f);
            q = P.p[i - 1] + (P.p[i] - P.p[i - 1]) * f;
            s = front;
        }
        float b = leader ? pathB * 0.35f + 1.6f * std::exp(-(front - s) / tipLen) : pathB;
        float wv = P.w0 + (P.w1 - P.w0) * t;
        if (WxStyle().beads > 0.0f && i > 0 && i + 1 < n) {   // Crackle: bright fuzzy clumps where the channel kinks hard
            V3 d0 = norm(P.p[i] - P.p[i - 1]), d1 = norm(P.p[i + 1] - P.p[i]);
            float kink = std::clamp((1.0f - dot(d0, d1)) * 3.0f, 0.0f, 1.0f) * (float)WxHash(i * 1.37 + g_wxBoltCrawlForBeads);
            b *= 1.0f + 1.6f * kink * WxStyle().beads; wv *= 1.0f + 1.0f * kink * WxStyle().beads;
        }
        pts.push_back(q); ws.push_back(wv); bs.push_back(b);
        if (cutHere) break;
    }
    if (pts.size() >= 2) WxRibbonPath(pts, ws, bs);
}
// Braided strands: thin filaments twisting around a channel (the plasma is never one clean line). Each strand is the channel
// pushed sideways by a smooth random offset (control points every few vertices, eased in between), pinned to the channel at
// both ends, and re-rolled with `crawl` so the braid crackles.
static double g_wxBoltCrawl = 0.0;
static void WxPushBraid(const WxBoltPath& P, float front, float pathB, bool leader, float tipLen, int strands) {
    size_t n = P.p.size();
    if (n < 8) return;
    static WxBoltPath S;
    const int step = 5;
    for (int k = 0; k < strands; ++k) {
        S.p.resize(n); S.s = P.s;
        S.w0 = P.w0 * 0.45f; S.w1 = P.w1 * 0.45f; S.depth = P.depth;
        double seed = g_wxBoltCrawl * 7.13 + k * 31.7 + P.s.back() * 0.01;
        auto ctrl = [&](size_t c) {
            double sd = seed + c * 3.31;
            return v3((float)WxHash(sd) - 0.5f, (float)WxHash(sd + 1.7) - 0.5f, (float)WxHash(sd + 2.9) - 0.5f);
        };
        for (size_t i = 0; i < n; ++i) {
            size_t c = i / step;
            float f = (float)(i % step) / step;
            f = f * f * (3.0f - 2.0f * f);
            V3 o = ctrl(c) * (1.0f - f) + ctrl(c + 1) * f;
            V3 tg = P.p[std::min(i + 1, n - 1)] - P.p[i > 0 ? i - 1 : 0];
            float seg = len(tg) * 0.5f;
            V3 tn = tg * (1.0f / std::max(len(tg), 1e-6f));
            o = o - tn * dot(o, tn);                                   // sideways only
            float t = (float)i / (float)(n - 1);
            float pin = std::min(1.0f, std::min(t, 1.0f - t) * 12.0f); // meets the channel at the cloud and at the ground
            S.p[i] = P.p[i] + o * (seg * 1.6f * WxStyle().strandAmp * pin);
        }
        WxPushChannel(S, front, pathB * WxStyle().strandB, leader, tipLen);
    }
}

// the bolt (main channel + branches) revealed to `front`; branchB scales the branches
static void WxPushBolt(float front, bool leader, float branchB) {
    const WxBoltGeo& g = g_wxBoltGeo;
    for (const WxBoltPath& P : g.paths) {
        float b = P.depth == 0 ? 1.0f : P.bright * branchB;
        if (b <= 0.01f) continue;
        WxPushChannel(P, front, b, leader, 0.015f * g.mainLen);
        int ns = WxStyle().strands;
        if (ns > 0) WxPushBraid(P, front, b, leader, 0.015f * g.mainLen, P.depth == 0 ? ns : std::min(ns, 1));
    }
}
// the upward streamers grown to `grow` (0..1 of their length) at brightness b
static void WxPushStreamers(float grow, float b) {
    if (grow <= 0.0f || b <= 0.01f) return;
    for (const WxBoltPath& P : g_wxBoltGeo.streamers)
        WxPushChannel(P, grow * P.s.back(), P.bright * b, grow < 1.0f, 0.2f * std::max(P.s.back(), 0.1f));
}

// A struck object that moves (physics, animation, the user dragging it) carries the contact: the change of its transform since the
// last frame is applied to the discharge tree's nodes, the impact point, the streamers, and the bolt's lower part (fading out
// toward the cloud, so the channel bends to follow instead of the whole bolt sliding).
static void WxFollowStruckLocked() {
    WxStrike& s = g_wxStrike;
    if (!s.onObject || s.entity.empty()) return;
    Entity* e = g_vp.Find(s.entity);
    if (!e) return;
    M4 D = Mul(e->Model(), s.prevInv);
    bool moved = false;
    for (int i = 0; i < 16 && !moved; ++i) moved = std::fabs(D.m[i] - ((i % 5 == 0) ? 1.0f : 0.0f)) > 1e-6f;
    if (!moved) return;
    V3 oldBottom = s.bottom;
    auto P = [&](V3 p) { return XformPoint(D, p); };
    auto N = [&](V3 p, V3 n) { return norm(XformPoint(D, p + n) - XformPoint(D, p)); };
    for (auto& nd : s.nodes) { nd.n = N(nd.p, nd.n); nd.p = P(nd.p); }
    s.bottom = P(s.bottom);
    s.center = P(s.center);
    for (size_t i = 0; i < s.tri.size(); ++i) s.tri[i] = P(s.tri[i]);
    for (size_t i = 0; i < s.triN.size(); ++i) s.triN[i] = N(s.tri[i * 3], s.triN[i]);
    s.prevInv = InverseModel(*e);
    // the bolt: full follow at the ground end, none at the cloud
    if (g_wxBoltGeo.idx == s.idx) {
        V3 dv = s.bottom - oldBottom;
        float reach = std::max(g_wxBoltGeo.paths.empty() ? 50.0f : (g_wxBoltGeo.paths[0].p.front().y - oldBottom.y) * 0.25f, 5.0f);
        for (auto& path : g_wxBoltGeo.paths)
            for (V3& q : path.p) { float w = std::clamp(1.0f - (q.y - oldBottom.y) / reach, 0.0f, 1.0f); q = q + dv * (w * w); }
        for (auto& path : g_wxBoltGeo.streamers)
            for (V3& q : path.p) q = P(q);
    }
}

// ═══════════════════════════════════════════════ the frame ═══════════════════════════════════════════════
static void DrawWeatherLocked(const M4& vpm) {
    const WeatherParams& w = g_weather;
    double now = SceneNow();

    // the ground stays wet for a while after the rain: it builds up slowly and dries slowly
    static float s_wet = 0.0f;
    static double s_lastT = 0.0;
    float dtw = (float)std::clamp(now - s_lastT, 0.0, 0.2);
    s_lastT = now;
    float wetTarget = w.rain ? std::clamp(w.rainI * 1.4f, 0.0f, 1.0f) : 0.0f;
    s_wet += std::clamp(wetTarget - s_wet, -0.03f * dtw, 0.06f * dtw);
    if (!w.rain && !w.snow && !w.lightning && !w.fog && s_wet <= 0.002f) return;

    // the Wind object adds its (gusting) speed along its direction to every system's own wind; without it the old diagonal
    V3 gw = WxGlobalWind(now);
    float gws = len(gw);
    float wdx = gws > 1e-3f ? gw.x / gws : 1.0f, wdz = gws > 1e-3f ? gw.z / gws : 0.4f;
    auto windOf = [&](GLuint prog, float own) { WxV2(prog, "uWindDir", wdx, wdz); WxF(prog, "uWind", own + gws); };

    InitWeatherProgramsLocked();
    Viewport& vp = g_vp;
    float t = (float)std::fmod(now, 3600.0);   // wraps hourly so the float clock never loses precision
    V3 eye = vp.Eye(), camR, camU, camF;
    vp.CameraBasis(camR, camU, camF);
    float pix = (float)vp.height / std::max(2.0f * std::tan(vp.fov * kDeg * 0.5f), 1e-3f);   // pixels per world unit at distance 1
    Entity* sunE = vp.Find("LightNode");
    V3 sunDir = sunE ? norm(sunE->pos) : norm(v3(0.4f, 0.8f, -0.5f));
    float sunI = std::clamp(vp.lightIntensity, 0.0f, 9.0f);

    // the collision field every particle samples (rain, snow, impacts, wet ground)
    if (w.rain || w.snow || s_wet > 0.002f) {
        if (WxRenderCollisionLocked(eye)) {
            p_glActiveTexture(0x84C1);
            glBindTexture(GL_TEXTURE_2D, g_wxCol.tex);
            p_glActiveTexture(0x84C0);
        }
    }

    // Rain and snow fill a volume around the camera from the ground up to the cloud base. The volume grows with altitude (so
    // the rain you fly through is not just a thin shell) and fades away as the camera enters the clouds.
    float cloudBase = g_vp.cloudHeight * 1000.0f;   // metres, the bottom of viewport_sky.inc's cloud layer
    float camY = eye.y;
    float fade = 1.0f - WxSmooth(cloudBase, cloudBase + 300.0f, camY);
    float H = std::clamp(60.0f + 0.3f * camY, 60.0f, 500.0f);
    float box = std::clamp(40.0f + 0.25f * camY, 40.0f, 260.0f);
    float lo = std::clamp(camY - H * 0.5f, 0.0f, std::max(cloudBase - H, 0.0f));
    float density = std::clamp((box / 40.0f) * (box / 40.0f) * (H / 60.0f), 1.0f, 6.0f);

    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    glEnable(GL_DEPTH_TEST);
    glDepthMask(GL_FALSE);
    p_glBindVertexArray(g_gl.bgVao);   // attribute-less draws: an empty VAO is all core GL needs

    // rain / snow dim and haze the whole view a little, like real weather does
    auto haze = [&](float r, float g, float b, float a) {
        if (a <= 0.002f || !g_wxFlash) return;
        glDisable(GL_DEPTH_TEST);
        p_glUseProgram(g_wxFlash);
        WxV4(g_wxFlash, "uCol", r, g, b, a);
        glDrawArrays(GL_TRIANGLES, 0, 3);
        glEnable(GL_DEPTH_TEST);
    };

    // wet ground (follows the rain's own build-up, so it is still there after the rain stops)
    if (s_wet > 0.002f && g_wxWet) {
        float groundFade = 1.0f - WxSmooth(150.0f, 600.0f, camY);   // seen from far above it is just ground
        if (groundFade > 0.01f) {
            float skyBright = 0.45f + 0.35f * std::min(sunI, 1.0f);
            p_glUseProgram(g_wxWet);
            WxM(g_wxWet, "uVP", vpm); WxV3(g_wxWet, "uCam", eye); WxF(g_wxWet, "uRange", 400.0f);
            WxV3(g_wxWet, "uSky", v3(0.58f * skyBright, 0.65f * skyBright, 0.76f * skyBright));
            WxF(g_wxWet, "uWet", s_wet); WxF(g_wxWet, "uFade", groundFade);
            WxBindCollision(g_wxWet);
            // the plane lies 4 mm over the ground; with the huge depth range the depth buffer cannot tell them apart beyond ~60 m and the
            // two z-fought (the ground flickered while moving). A polygon offset is measured in depth steps, so it grows with distance.
            glEnable(GL_POLYGON_OFFSET_FILL);
            glPolygonOffset(-2.0f, -16.0f);
            glDrawArrays(GL_TRIANGLES, 0, 6);
            glDisable(GL_POLYGON_OFFSET_FILL);
        }
    }

    // fog: before the particles, so rain / snow / lightning draw over it
    if (w.fog && g_wxFog && w.fogDensity > 0.0f && ResolveDepthForFogLocked()) {
        float clipS = vp.NearClip(), clipE = vp.FarClip();   // the same range as the projection
        float amb = 0.32f + 0.5f * std::min(sunI, 1.2f) * std::clamp(sunDir.y + 0.15f, 0.0f, 1.0f);
        glDisable(GL_DEPTH_TEST);
        p_glUseProgram(g_wxFog);
        p_glActiveTexture(0x84C2);   // unit 2: units 0 / 1 hold the scene copy and the collision map
        glBindTexture(GL_TEXTURE_2D, g_wxFogDepthTex);
        p_glActiveTexture(0x84C0);
        WxI(g_wxFog, "uDepth", 2); WxV2(g_wxFog, "uNearFar", clipS, clipE); WxF(g_wxFog, "uFogFar", std::min(clipE, 4000.0f));
        WxV3(g_wxFog, "uCam", eye); WxV3(g_wxFog, "uCamF", camF); WxV3(g_wxFog, "uCamR", camR); WxV3(g_wxFog, "uCamU", camU);
        WxF(g_wxFog, "uTanH", std::tan(vp.fov * kDeg * 0.5f)); WxF(g_wxFog, "uAspect", vp.height > 0 ? (float)vp.width / vp.height : 1.0f);
        WxV3(g_wxFog, "uSun", sunDir); WxV3(g_wxFog, "uAmb", v3(0.74f * amb, 0.78f * amb, 0.84f * amb));
        float dn = std::clamp(w.fogDensity, 0.0f, 1.0f);
        WxF(g_wxFog, "uDensity", dn * dn * 0.15f + dn * 0.03f);   // 1 = thick: things ~15 m away are nearly gone; 0.5 = about half hidden at 20 m; low values stay subtle
        WxF(g_wxFog, "uHeight", w.fogHeight); WxF(g_wxFog, "uNoise", w.fogNoise); WxF(g_wxFog, "uTime", t);
        windOf(g_wxFog, w.fogWind); WxF(g_wxFog, "uSunI", sunI); WxF(g_wxFog, "uScatter", w.fogScatter);
        glDrawArrays(GL_TRIANGLES, 0, 3);
        glEnable(GL_DEPTH_TEST);
    }

    if (w.rain && g_wxRain && fade > 0.01f) {
        haze(0.34f, 0.38f, 0.44f, 0.16f * std::clamp(w.rainI, 0.0f, 1.0f) * fade);
        // mist banks near the ground
        if (g_wxMist && camY < 250.0f) {
            p_glUseProgram(g_wxMist);
            WxM(g_wxMist, "uVP", vpm); WxV3(g_wxMist, "uCam", eye); WxV3(g_wxMist, "uRight", camR);
            WxF(g_wxMist, "uTime", t); WxF(g_wxMist, "uRange", 120.0f);
            float skyBright = 0.55f + 0.3f * std::min(sunI, 1.0f);
            WxV4(g_wxMist, "uCol", 0.78f * skyBright, 0.82f * skyBright, 0.88f * skyBright, 0.11f * std::clamp(w.rainI, 0.0f, 1.0f) * fade * (1.0f - WxSmooth(100.0f, 250.0f, camY)));
            glDrawArrays(GL_TRIANGLES, 0, 90 * 6);
        }
        int drops = (int)std::min(std::clamp(w.rainI, 0.0f, 1.0f) * 14000.0f * density, 40000.0f);
        p_glUseProgram(g_wxRain);
        WxM(g_wxRain, "uVP", vpm); WxV3(g_wxRain, "uCam", eye); WxV3(g_wxRain, "uSun", sunDir);
        WxF(g_wxRain, "uTime", t); WxF(g_wxRain, "uBox", box); WxF(g_wxRain, "uLo", lo); WxF(g_wxRain, "uHeight", H);
        WxF(g_wxRain, "uSpeed", w.rainSpeed); windOf(g_wxRain, w.rainWind); WxF(g_wxRain, "uPix", pix); WxF(g_wxRain, "uSunI", sunI);
        WxF(g_wxRain, "uLen", w.rainLen * std::clamp(1.0f + camY * 0.01f, 1.0f, 5.0f)); WxF(g_wxRain, "uFade", fade);
        WxV4(g_wxRain, "uCol", 0.74f, 0.8f, 0.92f, w.rainAlpha);
        WxBindCollision(g_wxRain);
        glDrawArrays(GL_TRIANGLES, 0, drops * 6);

        // water drops are lenses and ripples bend what is under them: both need the scene drawn so far
        bool wantImpacts = w.rainReal && lo <= 0.0f && camY < 90.0f;
        bool haveScene = (g_wxBulb || (wantImpacts && g_wxRipple)) && GrabSceneForDropsLocked();
        float viewW = (float)g_gl.fbW, viewH = (float)g_gl.fbH;
        float sb = 0.45f + 0.35f * std::min(sunI, 1.0f);
        V3 skyCol = v3(0.58f * sb, 0.65f * sb, 0.76f * sb);

        // Realistic Rain: impacts where the drops reach their surface (the ground, roofs, tops of objects). Two populations: the
        // visible drops themselves (the first streak ids) and a denser one of small unseen drops in a small box around the camera,
        // so the puddles near you are busy.
        if (wantImpacts) {
            struct Pop { float box, idBase; int count; };
            // world-cell impacts (kWxLand) within 20 m: 0.8 m cells x 4 slots, each slot landing every 5 s (drizzle) .. 0.9 s (downpour)
            const float cell = 0.8f, reach = 20.0f;
            const int cells = (int)std::ceil(2.0f * reach / cell) + 1, perCell = 4;
            float period = 5.0f - 4.1f * std::clamp(w.rainI, 0.0f, 1.0f);
            const Pop pops[1] = {{reach, 0.0f, cells * cells * perCell}};
            auto common = [&](GLuint prog) {
                WxM(prog, "uVP", vpm); WxV3(prog, "uCam", eye); WxV3(prog, "uSun", sunDir); WxV3(prog, "uSky", skyCol);
                WxF(prog, "uTime", t); WxF(prog, "uLo", lo); WxF(prog, "uHeight", H);
                WxF(prog, "uSpeed", w.rainSpeed); windOf(prog, w.rainWind); WxF(prog, "uPix", pix);
                WxF(prog, "uFade", fade); WxF(prog, "uSunI", sunI);
                WxF(prog, "uCell", cell); WxF(prog, "uPeriod", period); WxI(prog, "uCells", cells); WxI(prog, "uPerCell", perCell);
                WxBindCollision(prog);
            };
            // ripple rings on the wet surface: they bend what is under them, mirror the sky on their slopes, glint in the sun
            if (g_wxRipple && g_wxWater && haveScene && ResolveDepthForFogLocked() && BeginRippleAccumLocked(g_wxFogDepthTex)) {
                glBlendFunc(GL_ONE, GL_ONE);                      // the waves add up: interference, not overdraw
                p_glUseProgram(g_wxRipple);
                common(g_wxRipple);
                WxV2(g_wxRipple, "uViewSize", viewW, viewH);
                for (const Pop& P : pops) {
                    WxF(g_wxRipple, "uBox", P.box); WxF(g_wxRipple, "uIdBase", P.idBase);
                    glDrawArrays(GL_TRIANGLES, 0, P.count * 6);
                }
                p_glBindFramebuffer(GL_FRAMEBUFFER, g_gl.msFbo);
                glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
                glDisable(GL_DEPTH_TEST);
                p_glUseProgram(g_wxWater);
                p_glActiveTexture(0x84C3);
                glBindTexture(GL_TEXTURE_2D, g_wxAccTex);
                p_glActiveTexture(0x84C0);
                glBindTexture(GL_TEXTURE_2D, g_wxSceneTex);
                WxI(g_wxWater, "uScene", 0); WxI(g_wxWater, "uAcc", 3); WxV2(g_wxWater, "uViewSize", viewW, viewH);
                WxV3(g_wxWater, "uCamF", camF); WxV3(g_wxWater, "uCamR", camR); WxV3(g_wxWater, "uCamU", camU);
                WxF(g_wxWater, "uTanH", std::tan(vp.fov * kDeg * 0.5f)); WxF(g_wxWater, "uAspect", vp.height > 0 ? (float)vp.width / vp.height : 1.0f);
                WxV3(g_wxWater, "uSun", sunDir); WxV3(g_wxWater, "uSky", skyCol); WxF(g_wxWater, "uSunI", sunI); WxF(g_wxWater, "uWet", s_wet);
                glDrawArrays(GL_TRIANGLES, 0, 3);
                glEnable(GL_DEPTH_TEST);
            }
            // the crown sheets and the droplets they throw
            if (g_wxCrown) {
                p_glUseProgram(g_wxCrown);
                common(g_wxCrown);
                for (const Pop& P : pops) {
                    WxF(g_wxCrown, "uBox", P.box); WxF(g_wxCrown, "uIdBase", P.idBase);
                    glDrawArrays(GL_TRIANGLES, 0, P.count * 16 * 6);
                }
            }
        }

        // the drops close to the camera as water lenses
        if (g_wxBulb && haveScene) {
            int nearCount = (int)(std::clamp(w.rainI, 0.0f, 1.0f) * 900.0f);
            float nearH = 14.0f, nearLo = std::clamp(camY - nearH * 0.5f, 0.0f, std::max(cloudBase - nearH, 0.0f));
            p_glUseProgram(g_wxBulb);
            WxM(g_wxBulb, "uVP", vpm); WxV3(g_wxBulb, "uCam", eye); WxV3(g_wxBulb, "uRight", camR); WxV3(g_wxBulb, "uUp", camU);
            WxF(g_wxBulb, "uTime", t); WxF(g_wxBulb, "uBox", 14.0f); WxF(g_wxBulb, "uLo", nearLo); WxF(g_wxBulb, "uHeight", nearH);
            WxF(g_wxBulb, "uSpeed", w.rainSpeed); windOf(g_wxBulb, w.rainWind); WxF(g_wxBulb, "uPix", pix); WxF(g_wxBulb, "uFade", fade);
            WxV3(g_wxBulb, "uSun", sunDir); WxF(g_wxBulb, "uSunI", sunI); WxV3(g_wxBulb, "uSky", skyCol);
            WxI(g_wxBulb, "uDroplets", 1); WxV4(g_wxBulb, "uCol", 0.85f, 0.9f, 0.98f, 0.9f);
            WxI(g_wxBulb, "uScene", 0); WxV2(g_wxBulb, "uViewSize", viewW, viewH);
            WxBindCollision(g_wxBulb);
            glDrawArrays(GL_TRIANGLES, 0, nearCount * 6);
        }
    }
    if (w.snow && g_wxSnow && fade > 0.01f) {
        haze(0.86f, 0.9f, 0.97f, 0.07f * std::clamp(w.snowI, 0.0f, 1.0f) * fade);
        int flakes = (int)std::min(std::clamp(w.snowI, 0.0f, 1.0f) * 30000.0f * density, 120000.0f);
        p_glUseProgram(g_wxSnow);
        WxM(g_wxSnow, "uVP", vpm); WxV3(g_wxSnow, "uCam", eye); WxV3(g_wxSnow, "uRight", camR); WxV3(g_wxSnow, "uUp", camU);
        WxF(g_wxSnow, "uTime", t); WxF(g_wxSnow, "uBox", box); WxF(g_wxSnow, "uLo", lo); WxF(g_wxSnow, "uHeight", H);
        WxF(g_wxSnow, "uSpeed", w.snowSpeed); windOf(g_wxSnow, w.snowWind); WxF(g_wxSnow, "uSize", w.snowSize);
        WxF(g_wxSnow, "uTurb", w.snowTurb + (w.wind ? w.windTurb : 0.0f)); WxF(g_wxSnow, "uPix", pix); WxF(g_wxSnow, "uFade", fade);
        WxV4(g_wxSnow, "uCol", 0.97f, 0.98f, 1.0f, 1.0f);
        WxBindCollision(g_wxSnow);
        glDrawArrays(GL_TRIANGLES, 0, flakes * 6);
    }
    if (w.lightning && g_wxRibbon && g_wxFlash && g_wxSpark && g_wxGlow) {
        const double lk = GlowDecayK();                // faster glow fall-off in slow motion
        double period = 60.0 / std::clamp(w.ltRate, 0.2f, 120.0f);
        long long idx = (long long)std::floor(now / period);
        double dt = now - (double)idx * period - WxHash((double)idx) * period * 0.6;   // seconds since this strike began
        const double Tl = 0.075;                       // the stepped leader's descent from the cloud
        double ds = dt - Tl;                           // seconds since the return stroke
        float env = 0.0f;                              // the return stroke and two re-strikes down the same channel
        if (ds >= 0.0 && ds < 1.5) {
            env = (float)std::exp(-ds * 14.0 * lk);
            if (ds > 0.11) env = std::max(env, (float)(0.75 * std::exp(-(ds - 0.11) * 9.0 * lk)));
            if (ds > 0.24) env = std::max(env, (float)(0.45 * std::exp(-(ds - 0.24) * 12.0 * lk)));
        }
        float bright = std::clamp(w.ltBright, 0.0f, 2.0f);
        if (dt >= 0.0 && ds < 1.4 && bright > 0.0f) {
            // where it strikes: a fixed spot in the world within the storm radius of the Lightning object - never tied to the view
            Entity* le = vp.Find("LightningNode");
            V3 center = le ? le->pos : v3(0, 0, 0);
            float R = std::clamp(w.ltRadius, 5.0f, 2000.0f);
            if (g_wxStrike.idx != idx) WxPickStrikeLocked(idx, center, R);
            if (g_wxBoltGeo.idx == idx) WxFollowStruckLocked();   // a struck object that moves carries its contact
            const WxStrike& st = g_wxStrike;
            V3 bottom = st.bottom;
            float height = std::min(cloudBase, vp.FarClip() * 0.55f);   // from the cloud base (kept inside the far plane)
            V3 top = v3(bottom.x, std::max(height, bottom.y + 30.0f), bottom.z);
            if (g_wxBoltGeo.idx != idx) WxBuildBoltLocked(idx, top, bottom);
            V3 toBolt = v3(bottom.x - eye.x, std::min(height * 0.3f, 100.0f) - eye.y, bottom.z - eye.z);
            float distToBolt = std::max(len(toBolt), 1.0f);
            float facing = std::max(0.0f, dot(norm(toBolt), camF));   // 1 when looking straight at the strike

            glEnable(GL_DEPTH_TEST);              // buildings in front hide the bolt; the far side of a struck object hides its discharge
            glBlendFunc(GL_SRC_ALPHA, GL_ONE);    // additive: overlapping layers add up to a glow
            // the glow comes from the chosen style (kWxBoltStyles)
            // the chosen style's glow, scaled by Bolt Glow (halo + mid layers) and Outer Glow (the wide atmosphere layer); the core stays
            // the bolt colour: every hard-coded blue is shifted by (colour - the default blue), less so for near-white parts, so the
            // default colour reproduces the original look exactly and the core stays white-hot
            const float lcMax = std::max({w.ltCol[0], w.ltCol[1], w.ltCol[2], 0.001f});
            const float lcD[3] = {w.ltCol[0] / lcMax - 0.55f, w.ltCol[1] / lcMax - 0.75f, w.ltCol[2] / lcMax - 1.0f};
            auto tintRgb = [&](float& r, float& g, float& b, float white) {
                float k = 1.0f - std::clamp(white, 0.0f, 1.0f);
                r = std::clamp(r + lcD[0] * k, 0.0f, 1.0f); g = std::clamp(g + lcD[1] * k, 0.0f, 1.0f); b = std::clamp(b + lcD[2] * k, 0.0f, 1.0f);
            };
            auto glowed = [&](const WxLayer* src, int n, WxLayer* dst) {
                for (int i = 0; i < n; ++i) {
                    dst[i] = src[i];
                    tintRgb(dst[i].r, dst[i].g, dst[i].b, src[i].r);
                    float s = i == 0 ? w.ltOuter : (i < n - 1 ? w.ltGlow : 1.0f);
                    dst[i].width *= 0.4f + 0.6f * std::sqrt(s);
                    dst[i].a *= s;
                }
            };
            WxLayer kBoltLayers[4], kTreeLayers[3];
            glowed(WxStyle().layers, 4, kBoltLayers);
            g_wxBoltCrawl = std::floor(now * 20.0);   // the braid re-rolls ~20 times a second
            g_wxBoltCrawlForBeads = std::floor(now * 25.0);
            static const WxLayer kTreeBase[3] = {{0.7f, 3.0f, 0.25f, 0.65f, 0.95f, 0.18f}, {0.2f, 4.0f, 0.5f, 0.85f, 1.0f, 0.55f},
                                                 {0.06f, 3.0f, 0.85f, 0.97f, 1.0f, 1.0f}};
            glowed(kTreeBase, 3, kTreeLayers);
            if (ds < 0.45) {
                g_wxRibCpu.clear();
                float a;
                if (ds < 0.0) {
                    // the stepped leader: dim branching channels feeling their way down with hot tips; streamers rise to meet it
                    WxPushBolt((float)(dt / Tl) * g_wxBoltGeo.mainLen, true, 1.0f);
                    float sg = (float)std::clamp((dt - (Tl - 0.03)) / 0.03, 0.0, 1.0);
                    WxPushStreamers(sg, 0.8f);
                    a = std::min(1.0f, 0.6f * bright);
                } else {
                    // the return stroke lights the whole main channel; the branches fade fast; re-strikes flicker
                    float flick = ds < 0.12 ? 1.0f : 0.65f + 0.35f * (float)std::sin(ds * 95.0);
                    WxPushBolt(1e30f, false, (float)std::exp(-ds * 9.0 * lk));
                    if (ds < 0.06) WxPushStreamers(1.0f, (float)(1.0 - ds / 0.06) * 0.8f);
                    a = std::min(1.0f, env * bright) * flick;
                }
                // the wide blue layers are blended as a tint (additive light vanishes against a bright day), the inner ones add up to white
                WxLayer soft[2] = {kBoltLayers[0], kBoltLayers[1]};
                for (WxLayer& L : soft) {   // pale blue-white: a dark tint would darken the scene instead of lighting it
                    L.a = std::min(1.0f, L.a * 2.5f);
                    L.r = 0.74f + 0.2f * L.r; L.g = 0.84f + 0.12f * L.g; L.b = 1.0f;
                    tintRgb(L.r, L.g, L.b, 0.5f);
                }
                glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
                WxRibbonDraw(vpm, eye, soft + 1, 1, a);   // the widest layer is left to the screen-space bloom (as a ribbon it beads at every kink)
                glBlendFunc(GL_SRC_ALPHA, GL_ONE);
                WxRibbonDraw(vpm, eye, kBoltLayers + 2, 2, a);
            }

            // the impact, fading over about a second: the discharge tree growing across the surface, sparks, glow
            float imp = (float)ds;
            float impEnv = imp < 0.0f ? 0.0f : std::exp(-imp * 3.2f * (float)lk);
            if (impEnv > 0.01f) {
                double crawl = std::floor(now * 30.0);   // the kinks and twigs re-roll ~30 times a second
                g_wxRibCpu.clear();
                WxPushDischargeTree(std::min(imp / 0.22f, 1.0f), crawl);
                WxRibbonDraw(vpm, eye, kTreeLayers, 3, impEnv * bright, 15.0f);   // the tree keeps its real size from far away

                // sparks from the impact point and from each tip as the discharge reaches it
                float pts4[16 * 4], nrm3[16 * 3];
                int np = 0;
                auto addPt = [&](V3 q, V3 n, float delay) {
                    if (np >= 16) return;
                    pts4[np * 4] = q.x; pts4[np * 4 + 1] = q.y; pts4[np * 4 + 2] = q.z; pts4[np * 4 + 3] = delay;
                    nrm3[np * 3] = n.x; nrm3[np * 3 + 1] = n.y; nrm3[np * 3 + 2] = n.z;
                    ++np;
                };
                addPt(v3(bottom.x, bottom.y + 0.05f, bottom.z), st.nodes.empty() ? v3(0, 1, 0) : st.nodes[0].n, 0.0f);
                for (size_t k = 0; k < st.paths.size() && np < 16; ++k) {
                    const WxStrike::Pt& q = st.nodes[st.paths[k].back()];
                    addPt(q.p, q.n, q.dist / std::max(st.maxDist, 1e-3f) * 0.22f);
                }
                p_glUseProgram(g_wxSpark);
                WxM(g_wxSpark, "uVP", vpm); WxV3(g_wxSpark, "uCam", eye);
                // sparks are left behind in world space: each point's position is frozen the moment it starts throwing sparks,
                // so a struck object that moves on does not drag the sparks already in the air with it
                {
                    static long long s_snapIdx = -1;
                    static bool s_taken[16];
                    static float s_pts[16 * 4], s_nrm[16 * 3];
                    if (s_snapIdx != idx) { s_snapIdx = idx; std::fill(std::begin(s_taken), std::end(s_taken), false); }
                    for (int k = 0; k < np; ++k) {
                        if (!s_taken[k] && imp >= pts4[k * 4 + 3] * 0.8f) {
                            s_taken[k] = true;
                            std::copy(pts4 + k * 4, pts4 + k * 4 + 4, s_pts + k * 4);
                            std::copy(nrm3 + k * 3, nrm3 + k * 3 + 3, s_nrm + k * 3);
                        }
                        if (s_taken[k]) {
                            std::copy(s_pts + k * 4, s_pts + k * 4 + 4, pts4 + k * 4);
                            std::copy(s_nrm + k * 3, s_nrm + k * 3 + 3, nrm3 + k * 3);
                        }
                    }
                }
                p_glUniform4fv(p_glGetUniformLocation(g_wxSpark, "uPts"), np, pts4);
                p_glUniform3fv(p_glGetUniformLocation(g_wxSpark, "uNrm"), np, nrm3);
                WxI(g_wxSpark, "uNPts", np);
                WxF(g_wxSpark, "uAge", imp); WxF(g_wxSpark, "uPix", pix); WxF(g_wxSpark, "uBright", std::min(1.0f, bright * 1.2f));
                WxF(g_wxSpark, "uFloor", std::min(st.onObject ? st.center.y - st.extent.y : bottom.y, bottom.y));
                glDrawArrays(GL_TRIANGLES, 0, 140 * 6);

                // the contact glow: a blue halo and a small white-hot core (light, so it is not hidden by the object)
                glDisable(GL_DEPTH_TEST);
                p_glUseProgram(g_wxGlow);
                WxM(g_wxGlow, "uVP", vpm); WxV3(g_wxGlow, "uRight", camR); WxV3(g_wxGlow, "uUp", camU);
                WxV3(g_wxGlow, "uCenter", v3(bottom.x, bottom.y + 0.15f, bottom.z));
                WxF(g_wxGlow, "uSize", (1.2f + 1.8f * std::exp(-imp * 6.0f)) * (0.4f + 0.6f * std::sqrt(w.ltOuter)));
                float hr = 0.45f, hg = 0.6f, hb = 1.0f; tintRgb(hr, hg, hb, 0.2f);
                WxV4(g_wxGlow, "uCol", hr, hg, hb, std::min(1.0f, 0.45f * impEnv * bright * w.ltOuter));
                glDrawArrays(GL_TRIANGLES, 0, 6);
                WxF(g_wxGlow, "uSize", 0.25f + 0.5f * std::exp(-imp * 10.0f));
                WxV4(g_wxGlow, "uCol", 1.0f, 1.0f, 1.0f, std::min(1.0f, impEnv * bright));
                glDrawArrays(GL_TRIANGLES, 0, 6);
                glEnable(GL_DEPTH_TEST);
            }

            // the cinematic bloom: a wide wash of light over the air, ground and buildings around the whole bolt, hot at the impact
            // (a storm bolt carries far more power than a VFX one, so it reaches farther)
            float bloomEnv = ds < 0.0 ? 0.15f * (float)(dt / Tl) : env;
            if (w.ltOuter > 0.01f && bloomEnv > 0.01f) {
                std::vector<VfxBloomPt> bloom;
                float gwO = 0.4f + 0.6f * std::sqrt(w.ltOuter);
                float dayK = 1.0f - 0.5f * std::min(sunI, 1.0f);   // in daylight the bloom is much weaker (the scene is already bright)
                int nBlobs = 0;
                if (ds >= 0.0) { bloom.push_back({v3(bottom.x, bottom.y + 0.3f, bottom.z), 6.0f * gwO, 0.38f * dayK * std::max(impEnv, 0.5f * env) * bright * w.ltOuter}); nBlobs = 1; }
                if (!g_wxBoltGeo.paths.empty()) {
                    const std::vector<V3>& mp = g_wxBoltGeo.paths[0].p;
                    size_t step = std::max<size_t>((mp.size() + 89) / 90, 1);   // evenly along the whole channel, the ground end included (the bloom takes 96 points at most)
                    for (size_t i = 0; i < mp.size() && bloom.size() < 96; i += step)
                        bloom.push_back({mp[i], 5.0f * gwO, 0.22f * dayK * bloomEnv * bright * w.ltOuter});
                    if ((mp.size() - 1) % step && bloom.size() < 96) bloom.push_back({mp.back(), 5.0f * gwO, 0.22f * dayK * bloomEnv * bright * w.ltOuter});
                }
                float br = 0.62f, bg = 0.78f, bb = 1.0f; tintRgb(br, bg, bb, 0.3f);
                VfxBloomLocked(vpm, camU, bloom, nBlobs, v3(br, bg, bb), 0.0f);
                glBlendFunc(GL_SRC_ALPHA, GL_ONE);
            }

            // the sky flash: a little everywhere, strongest looking toward the strike, weaker the farther away it is; the leader
            // already lights the clouds faintly
            float flashEnv = ds < 0.0 ? 0.08f * (float)(dt / Tl) : env;
            if (flashEnv > 0.01f) {
                float reach = 1.0f / (1.0f + distToBolt / 300.0f);
                float flash = flashEnv * bright * (0.12f + 0.5f * facing) * (0.4f + 0.6f * reach);
                glDisable(GL_DEPTH_TEST);
                p_glUseProgram(g_wxFlash);
                float fr = 0.72f, fg = 0.8f, fb = 1.0f; tintRgb(fr, fg, fb, 0.4f);
                WxV4(g_wxFlash, "uCol", fr, fg, fb, std::min(0.6f, flash * 0.55f));
                glDrawArrays(GL_TRIANGLES, 0, 3);
            }
            glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
            glEnable(GL_DEPTH_TEST);
        }
    }
    glDepthMask(GL_TRUE);
    glEnable(GL_DEPTH_TEST);
}

extern "C" {

// Weather objects' state: which of Rain / Snow / Lightning are on and their settings (see the editor's Weather panel).
// rainReal = Realistic Rain (ground impacts); ltRadius = how far from the Lightning object strikes can land.
__declspec(dllexport) void Aetheris_Viewport_SetWeather(int rain, float rainI, float rainSpeed, float rainWind, float rainLen, float rainAlpha, int rainReal,
                                                        int snow, float snowI, float snowSpeed, float snowWind, float snowSize, float snowTurb,
                                                        int lightning, float ltRate, float ltBright, float ltRadius) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto fin = [](float v, float lo, float hi, float def) { return std::isfinite(v) ? std::clamp(v, lo, hi) : def; };
    WeatherParams& w = g_weather;
    w.rain = rain != 0; w.snow = snow != 0; w.lightning = lightning != 0; w.rainReal = rainReal != 0;
    w.rainI = fin(rainI, 0.0f, 1.0f, 0.6f); w.rainSpeed = fin(rainSpeed, 1.0f, 80.0f, 18.0f); w.rainWind = fin(rainWind, -30.0f, 30.0f, 2.0f);
    w.rainLen = fin(rainLen, 0.05f, 4.0f, 0.7f); w.rainAlpha = fin(rainAlpha, 0.0f, 1.0f, 0.55f);
    w.snowI = fin(snowI, 0.0f, 1.0f, 0.5f); w.snowSpeed = fin(snowSpeed, 0.1f, 20.0f, 1.4f); w.snowWind = fin(snowWind, -20.0f, 20.0f, 0.6f);
    w.snowSize = fin(snowSize, 0.005f, 0.5f, 0.05f); w.snowTurb = fin(snowTurb, 0.0f, 6.0f, 0.6f);
    w.ltRate = fin(ltRate, 0.2f, 120.0f, 6.0f); w.ltBright = fin(ltBright, 0.0f, 2.0f, 1.0f); w.ltRadius = fin(ltRadius, 5.0f, 2000.0f, 80.0f);
}

// The Lightning object's Style: 0 Classic, 1 Crackle, 2 Braided, 3 Branching, 4 Plasma.
__declspec(dllexport) void Aetheris_Viewport_SetLightningStyle(int style) {
    std::lock_guard<std::mutex> lock(g_mutex);
    int s = std::clamp(style, 0, 4);
    if (s != g_weather.ltStyle) { g_weather.ltStyle = s; g_wxBoltGeo.idx = -1; }   // rebuild the current bolt in the new style
}

// The Lightning object's colour (0..1 each; the default 0.55 0.75 1 is the original blue-white bolt).
__declspec(dllexport) void Aetheris_Viewport_SetLightningColor(float r, float g, float b) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_weather.ltCol[0] = std::isfinite(r) ? std::clamp(r, 0.0f, 1.0f) : 0.55f;
    g_weather.ltCol[1] = std::isfinite(g) ? std::clamp(g, 0.0f, 1.0f) : 0.75f;
    g_weather.ltCol[2] = std::isfinite(b) ? std::clamp(b, 0.0f, 1.0f) : 1.0f;
}

// The Lightning object's glow: Bolt Glow (around the channel) and Outer Glow (the wide haze and the contact halo), 0..3, 1 = the style's own.
__declspec(dllexport) void Aetheris_Viewport_SetLightningGlow(float glow, float outer) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_weather.ltGlow = std::isfinite(glow) ? std::clamp(glow, 0.0f, 3.0f) : 1.0f;
    g_weather.ltOuter = std::isfinite(outer) ? std::clamp(outer, 0.0f, 3.0f) : 1.0f;
}

// The Moon object (night): on/off, moonlight intensity and tint, disk size, phase (lit fraction), glow, star density.
__declspec(dllexport) void Aetheris_Viewport_SetMoon(int on, float intensity, float r, float g, float b, float size, float phase, float glow, float stars) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto fin = [](float v, float lo, float hi, float def) { return std::isfinite(v) ? std::clamp(v, lo, hi) : def; };
    g_moon.on = on != 0;
    g_moon.intensity = fin(intensity, 0.0f, 5.0f, 1.0f);
    g_moon.col[0] = fin(r, 0.0f, 1.0f, 0.55f); g_moon.col[1] = fin(g, 0.0f, 1.0f, 0.68f); g_moon.col[2] = fin(b, 0.0f, 1.0f, 1.0f);
    g_moon.size = fin(size, 0.2f, 5.0f, 1.0f);
    g_moon.phase = fin(phase, 0.0f, 1.0f, 0.35f);
    g_moon.glow = fin(glow, 0.0f, 3.0f, 1.0f);
    g_moon.stars = fin(stars, 0.0f, 3.0f, 1.0f);
    ++g_moon.rev;
}

// The Wind object: on/off, speed (m/s), direction (degrees around Y, 0 = +X), gusts 0..1, turbulence 0..2.
__declspec(dllexport) void Aetheris_Viewport_SetWeatherWind(int on, float speed, float dirDeg, float gust, float turb) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto fin = [](float v, float lo, float hi, float def) { return std::isfinite(v) ? std::clamp(v, lo, hi) : def; };
    WeatherParams& w = g_weather;
    w.wind = on != 0;
    w.windSpeed = fin(speed, 0.0f, 60.0f, 5.0f); w.windDir = fin(dirDeg, -720.0f, 720.0f, 0.0f);
    w.windGust = fin(gust, 0.0f, 1.0f, 0.3f); w.windTurb = fin(turb, 0.0f, 2.0f, 0.2f);
}

// The Fog object: on/off, density 0..1, height falloff (m), wisps 0..1, drift (m/s), sun glow 0..1.
__declspec(dllexport) void Aetheris_Viewport_SetWeatherFog(int on, float density, float height, float noise, float wind, float scatter) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto fin = [](float v, float lo, float hi, float def) { return std::isfinite(v) ? std::clamp(v, lo, hi) : def; };
    WeatherParams& w = g_weather;
    w.fog = on != 0;
    w.fogDensity = fin(density, 0.0f, 1.0f, 0.4f); w.fogHeight = fin(height, 0.5f, 500.0f, 12.0f); w.fogNoise = fin(noise, 0.0f, 1.0f, 0.6f);
    w.fogWind = fin(wind, -30.0f, 30.0f, 1.0f); w.fogScatter = fin(scatter, 0.0f, 1.0f, 0.6f);
}

}  // extern "C"
