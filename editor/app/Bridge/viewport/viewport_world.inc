// World tiles (included by hengine_viewport.cpp after viewport_storm.inc): procedural Ocean, Mountain and Landscape tiles.
//
// A tile is an attribute-less grid (N x N quads, generated from gl_VertexID) whose height comes from a function in the vertex shader;
// the fragment shader recomputes the height around each pixel for a per-pixel normal, so the lighting is finer than the mesh.
//   Landscape  rolling plains and highlands: broad shapes (a low-frequency mask) carrying fractal noise whose detail is damped on
//              steep slopes by the gradient accumulated octave by octave (Inigo Quilez's "erosion" fbm), which reads as eroded relief
//   Mountain   1..12 peaks (a single central one, or a scattered range) with domain-warped footprints, ridged + eroded detail on the
//              flanks, foothills; snow above the snow line, rock on steep faces, grass and forest low down
//   Ocean      six travelling waves with sharpened crests, fresnel mirror of the sky, sun glints, foam on the crests, deep / shallow
//              colour; the tile edge fades out so the water thins to a shore instead of ending in a wall
// The materials go through the scene's own lighting (hzShade / hzFog / hzOut), so the sun, the moon at night, shadows from objects,
// fog and the exposure all apply. Tiles are positioned by their object's icon; they are viewport geometry (the path tracers of the
// Rendered view do not know them: they are drawn over the traced image, hidden by nearer objects through the depth buffer).

struct WorldTile {
    int kind = 3;                       // 1 Ocean, 2 Mountain, 3 Landscape
    int seed = 1, count = 1, blend = 1; // blend: Landscape fades to the ground at its edges
    bool visible = true;
    float size = 1000, height = 100, scale = 300, rough = 0.5f, erosion = 0.5f, spread = 0.6f, snow = 0.62f, veg = 0.6f;
    float speed = 1, foam = 1, level = 1;
    float deep[3] = {0.02f, 0.10f, 0.16f}, shallow[3] = {0.06f, 0.34f, 0.38f};
};
static std::map<std::string, WorldTile> g_world;

static const char* kWorldVS1 = R"(#version 330 core
out vec3 vN; out vec3 vW; out vec3 vL; out vec2 vUV;
uniform mat4 uVP; uniform float uTime, uLevel;
)";
static const char* kWorldCommon = R"(
uniform vec3 uOrigin; uniform float uSize, uSeed, uHeight, uScale, uRugged, uEros, uSpread, uSnow, uVeg, uSpeed;
uniform int uCount, uBlend, uN;
uniform vec4 uTornado;

// integer hashes: the old fract(p * 456.21) hash lost its precision far from the origin and drew blocks (the "pixelated" sea)
uint wU(uint h) { h ^= h >> 16; h *= 0x7feb352du; h ^= h >> 15; h *= 0x846ca68bu; h ^= h >> 16; return h; }
float wh21(vec2 p) { ivec2 i = ivec2(floor(p + 0.5)); return float(wU(uint(i.x) * 0x9e3779b1u ^ wU(uint(i.y) + 0x85ebca6bu)) & 0xffffffu) / 16777216.0; }
vec2 wh22i(float n) { uint u = floatBitsToUint(n); return vec2(float(wU(u) & 0xffffffu), float(wU(u ^ 0x9e3779b9u) & 0xffffffu)) / 16777216.0; }
vec2 wh22(float n) { return vec2(fract(sin(n * 12.9898) * 43758.5453), fract(sin(n * 78.233 + 1.7) * 24634.6345)); }
// value noise and its derivatives (quintic): (value, d/dx, d/dy)
vec3 wnoise(vec2 x) {
    vec2 i = floor(x), f = fract(x);
    vec2 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0), du = 30.0 * f * f * (f * (f - 2.0) + 1.0);
    float a = wh21(i), b = wh21(i + vec2(1.0, 0.0)), c = wh21(i + vec2(0.0, 1.0)), d = wh21(i + vec2(1.0, 1.0));
    return vec3(a + (b - a) * u.x + (c - a) * u.y + (a - b - c + d) * u.x * u.y,
                du * (vec2(b - a, c - a) + (a - b - c + d) * u.yx));
}
// fractal noise whose detail fades on slopes the lower octaves already made steep (erosion look): (value 0..1, gradient). Every
// octave is rotated, so the lattice of the value noise never lines up into a visible grid.
vec3 wfbm(vec2 p, int oct, float pers, float eros) {
    const mat2 R = mat2(0.8, -0.6, 0.6, 0.8);
    mat2 Rc = mat2(1.0);
    float a = 0.0, b = 1.0, tot = 0.0, f = 1.0;
    vec2 d = vec2(0.0), g = vec2(0.0);
    for (int i = 0; i < 8; i++) {
        if (i >= oct) break;
        vec3 n = wnoise(Rc * p * f + float(i) * 17.31);
        vec2 gp = f * (transpose(Rc) * n.yz);                 // the octave's gradient back in the unrotated space
        d += gp * b;
        float damp = 1.0 / (1.0 + eros * dot(d, d));
        a += b * n.x * damp;
        g += b * gp * damp;
        tot += b; b *= pers; f *= 2.03; Rc = R * Rc;
    }
    return vec3(a / tot, g / tot);
}
float wsoft(vec2 p) { return wfbm(p, 3, 0.5, 0.0).x; }            // a smooth, patchy 0..1 field (material patches)
float edgeDist(vec2 w) { vec2 g = (w - uOrigin.xz) / uSize; return 0.5 - max(abs(g.x), abs(g.y)); }
)";
static const char* kWorldLandscapeH = R"(
float worldH(vec2 w) {
    vec2 p = w / uScale + vec2(uSeed * 7.13, uSeed * 3.71);
    float mass = smoothstep(0.30, 0.62, wfbm(p * 0.3, 3, 0.5, 0.0).x);          // broad rises and basins
    float f = wfbm(p, 7, mix(0.32, 0.56, uRugged), uEros * 6.0).x;
    float hills = smoothstep(0.24, 0.72, f);
    float h = uHeight * (0.10 + 0.9 * mass) * (0.25 + 0.95 * hills);
    return h * mix(1.0, smoothstep(0.0, 0.14, edgeDist(w)), float(uBlend));
}
)";
static const char* kWorldMountainH = R"(
float worldH(vec2 w) {
    vec2 g = (w - uOrigin.xz) / uSize;
    int n = clamp(uCount, 1, 12);
    float acc = 0.0;
    for (int i = 0; i < 12; i++) {
        if (i >= n) break;
        vec2 r = wh22(uSeed * 31.7 + float(i) * 5.31);
        vec2 c = n == 1 ? vec2(0.0) : (r - 0.5) * uSpread * 0.9;
        float hh = n == 1 ? 1.0 : 0.55 + 0.45 * wh22(uSeed + float(i) * 9.1).x;
        float rad = (n == 1 ? 0.30 : 0.16 + 0.10 * r.x) * (0.8 + 0.4 * hh);
        vec3 wn = wnoise(w / (uSize * 0.18) + float(i) * 3.3);                 // an irregular footprint
        float d = length(g - c + (wn.yz - 0.5) * 0.04) / rad;
        float cone = pow(max(1.0 - d, 0.0), 1.55);
        acc += pow(cone * hh, 4.0);
    }
    float base = pow(acc, 0.25);
    vec3 f = wfbm(w / (uSize * 0.045) + uSeed * 5.1, 7, mix(0.35, 0.56, uRugged), uEros * 8.0);
    float ridge = 1.0 - abs(2.0 * f.x - 1.0);
    float h = base * (0.55 + 0.6 * mix(f.x, ridge, 0.5));
    float foot = wfbm(w / (uSize * 0.25) + uSeed, 4, 0.5, 0.0).x;
    h = max(h, 0.07 * foot * smoothstep(0.5, 0.15, length(g)));                 // foothills
    return uHeight * 0.8 * h * smoothstep(0.0, 0.16, edgeDist(w));
}
)";
static const char* kWorldVS2 = R"(
void main() {
    int quad = gl_VertexID / 6, ck = gl_VertexID % 6;
    int ix = quad % uN, iz = quad / uN;
    int cx = (ck == 1 || ck == 2 || ck == 4) ? 1 : 0, cz = (ck == 2 || ck == 4 || ck == 5) ? 1 : 0;
    vec2 g = vec2(float(ix + cx), float(iz + cz)) / float(uN) - 0.5;
    vec2 w = uOrigin.xz + g * uSize;
    vec3 p = vec3(w.x, uOrigin.y + WORLDY(w), w.y);
    vN = vec3(0.0, 1.0, 0.0); vW = p; vL = p; vUV = g + 0.5;
    gl_Position = uVP * vec4(p, 1.0);
}
)";
// Gerstner-like waves: six travelling sine waves in different directions, each a little shorter and lower than the last
static const char* kWorldOceanH = R"(
float waves(vec2 p, float t) {
    float h = 0.0;
    p += 4.0 * vec2(sin(p.y * 0.043 + t * 0.21), cos(p.x * 0.037 - t * 0.17));   // bends the crests: no ruler-straight lines
    for (int i = 0; i < 6; i++) {
        float a = 0.9 + (wh22i(uSeed + float(i) * 1.7).x - 0.5) * 2.0 + float(i) * 0.12;   // directions fan out around the main swell
        vec2 dir = vec2(cos(a), sin(a));
        float k = 6.2832 / (uScale * pow(0.62, float(i)));
        float ph = dot(dir, p) * k - sqrt(9.81 * k) * t * uSpeed;
        float s = sin(ph) * 0.5 + 0.5;
        h += uHeight * 0.5 * pow(0.58, float(i)) * (pow(s, 1.0 + uRugged * 1.6) * 2.0 - 1.0);
    }
    return h;
}
float worldH(vec2 w) { 
    if (uTornado.y > 0.0) {
        vec2 d = w - uTornado.xz;
        float dist = length(d);
        float reach = uTornado.y * 3.0 + 8.0;
        if (dist < reach) {
            float infl = 1.0 - smoothstep(0.0, reach, dist);
            float angle = infl * uTornado.w * 4.0; 
            float c = cos(angle), s = sin(angle);
            w = uTornado.xz + vec2(d.x * c - d.y * s, d.x * s + d.y * c);
            float h = waves(w, uTime); 
            h += uTornado.w * 15.0 * pow(infl, 1.5);
            return h;
        }
    }
    return waves(w, uTime); 
}
)";
static const char* kWorldTerrainFS = R"(
void main() {
    vec2 w = vW.xz;
    float eps = max(uSize / float(uN) * 0.6, 0.25);
    float h0 = worldH(w), hx = worldH(w + vec2(eps, 0.0)), hz = worldH(w + vec2(0.0, eps));
    vec3 N = normalize(vec3(h0 - hx, eps, h0 - hz));
    float slope = 1.0 - N.y;
    float hf = h0 / max(uHeight, 1.0);
    float dist = length(uEye - vW);
    float near = 1.0 - smoothstep(60.0, 900.0, dist);                                // fine detail only where it can be resolved
    float p1 = wsoft(w * 0.0035 + 3.0), p2 = wsoft(w * 0.02 + 9.0), fine = mix(0.5, wnoise(w * 3.0).x, near);
    vec3 rock = mix(vec3(0.27, 0.25, 0.23), vec3(0.45, 0.40, 0.34), p1) * (0.85 + 0.3 * fine);
    float strata = wnoise(vec2(vW.y * 0.09 + p2 * 3.0, p1 * 11.0)).x;                            // layered bands in the cliffs, noise-driven (no sine)
    rock *= mix(1.0, 0.93 + 0.14 * strata, smoothstep(0.3, 0.6, slope));
    vec3 grass = mix(vec3(0.11, 0.18, 0.05), vec3(0.25, 0.29, 0.10), p2) * (0.9 + 0.2 * fine);
    vec3 forest = vec3(0.04, 0.085, 0.035), dirt = vec3(0.33, 0.27, 0.19), snow = vec3(0.90, 0.92, 0.96);
    float wRock = smoothstep(0.22, 0.46, slope + 0.08 * (p1 - 0.5));
    float wSnow = smoothstep(uSnow, uSnow + 0.12, hf + 0.07 * (p2 - 0.5)) * (1.0 - smoothstep(0.55, 0.85, slope));   // snow clings to all but the sheerest faces
    float wGreen = (1.0 - smoothstep(0.45, 0.8, hf)) * uVeg;
    vec3 alb = mix(dirt, grass, wGreen);
    alb = mix(alb, forest, wGreen * smoothstep(0.5, 0.7, p1) * (1.0 - wRock) * 0.85);
    alb = mix(alb, rock, wRock);
    alb = mix(alb, snow, wSnow);
    vec3 V = normalize(uEye - vW);
    vec3 col;
    if (uReal == 1) col = hzOut(hzFog(hzShade(alb, vW, N, V, mix(0.9, 0.55, wSnow)), vW, uEye));
    else col = alb * (0.35 + 0.65 * (0.5 + 0.5 * N.y));
    o = vec4(col, 1.0);
}
)";
static const char* kWorldOceanFS = R"(
uniform vec3 uDeep, uShallow; uniform float uFoam, uUnder;   // uUnder: 0..1, how far the camera is below the sea surface
// a smooth 0..1 pattern from crossing sine waves (no lattice, so no flat cells, and no precision loss far from the origin)
float oN(vec2 p, float t) {
    float a = sin(p.x + 0.7 * sin(p.y * 0.8 + t * 0.5)) + sin(p.y * 1.3 + 0.9 * sin(p.x * 0.6 - t * 0.4))
            + sin((p.x + p.y) * 0.7 + t * 0.3) + sin((p.x - p.y) * 1.7 - t * 0.6);
    return 0.5 + 0.125 * a;
}
void main() {
    vec2 w = vW.xz;
    float t = uTime;
    float dist = length(uEye - vW);
    float eps = 0.5 + dist * 0.004;                                              // a wider stencil far away: no shimmer
    float h0 = worldH(w), hx = worldH(w + vec2(eps, 0.0)), hz = worldH(w + vec2(0.0, eps));
    vec3 N = normalize(vec3(h0 - hx, eps * 0.9, h0 - hz));
    vec2 pr = (w - uOrigin.xz) * 2.2;
    float r0 = oN(pr, t);
    vec2 rg = vec2(oN(pr + vec2(0.3, 0.0), t) - r0, oN(pr + vec2(0.0, 0.3), t) - r0) / 0.3;
    N = normalize(N + vec3(rg.x, 0.0, rg.y) * 0.05 / (1.0 + dist * 0.02));       // fine ripples fade with distance
    vec3 V = normalize(uEye - vW);
    float ndv = clamp(dot(N, V), 0.0, 1.0);
    float fres = 0.02 + 0.98 * pow(1.0 - ndv, 5.0);
    vec3 R = reflect(-V, N);
    vec3 skyR = mix(uFogCol * 0.6, uSkyUp * 1.25, smoothstep(0.0, 0.32, max(R.y, 0.0))) + uFogSun * pow(max(dot(R, uSunDir), 0.0), 8.0);
    float depthK = clamp(0.5 + h0 / max(uHeight, 0.1) * 0.6, 0.0, 1.0);
    vec3 body = mix(uDeep, uShallow, depthK * 0.65 + (1.0 - ndv) * 0.2);
    float hn = h0 / max(uHeight * 1.14, 0.05);                                    // wave height as a fraction of the tallest crest
    float slopeL = length(vec2(h0 - hx, h0 - hz)) / eps;
    float foam = smoothstep(0.55, 0.95, hn + 0.5 * slopeL) * smoothstep(0.35, 0.8, hn) * uFoam;
    foam *= 0.45 + 0.55 * smoothstep(0.3, 0.7, oN((w - uOrigin.xz) * 1.3, t * 0.3));
    vec3 col;
    if (uReal == 1) {
        vec3 lit = hzShade(body, vW, N, V, 0.06);                              // sun glints and sky ambient on the water body
        // light scattered through the thin crests turns them a glowing teal
        vec3 sss = uShallow * (uSkyUp * 0.5 + uSunCol * 0.15) * 2.0 * smoothstep(0.3, 1.0, hn) * clamp(dot(N, uSunDir) + 0.5, 0.0, 1.0);
        col = mix(lit + sss, skyR, fres * 0.8) + hzShade(vec3(0.8), vW, N, V, 0.8) * foam;
        col = hzOut(hzFog(col, vW, uEye));
    } else col = mix(body * 2.0, vec3(0.6, 0.7, 0.8), fres) + vec3(foam);
    // the underside is seen when the camera is under the sea (uUnder) or simply looks at a surface from below it (the sea is a slab when
    // its level is above the ground and the camera stands outside its tile, or at the waterline: the crests still show their top)
    float us = max(uUnder, smoothstep(0.04, -0.04, dot(N, V)));
    if (us > 0.001) {   // seen from below: the sky through Snell's window (about 48 degrees round the vertical), a dark mirror of the deep outside it
        vec3 Vd = normalize(vW - uEye);
        vec3 Ns = normalize(mix(vec3(0.0, 1.0, 0.0), N, 0.3));            // the underside is seen smooth: the wave detail only softly bends it
        float cs = clamp(dot(Vd, Ns), 0.0, 1.0);
        float win = pow(smoothstep(0.25, 0.95, cs), 1.5);                  // a long soft fall-off to the window's edge, not a ring
        // the surface is drawn in the water's own veil colour (the same the underwater pass fades everything into, in display space, no
        // exposure), a little lighter inside the window: it blends into the water around it instead of standing out as a sheet
        float dep = max(vW.y - uEye.y, 0.0), sunK = exp(-dep * 0.05);
        vec3 vl = mix(uDeep, uShallow, sunK) * (0.3 + 0.5 * sunK) + vec3(0.0, 0.008, 0.014);
        vec3 skyW = vl * 1.5 + uFogSun * pow(max(dot(Vd, uSunDir), 0.0), 80.0) * 0.12;
        col = mix(col, mix(vl * 0.9, skyW, win), us);
    }
    o = vec4(col, smoothstep(0.0, 0.07, edgeDist(w)));
}
)";

static std::string WorldVS(int kind) {
    std::string h = kind == 1 ? kWorldOceanH : kind == 2 ? kWorldMountainH : kWorldLandscapeH;
    std::string main = kWorldVS2;
    std::string ys = kind == 1 ? "uLevel + worldH(w)" : "worldH(w)";
    size_t at = main.find("WORLDY(w)");
    main.replace(at, 9, ys);
    return std::string(kWorldVS1) + kWorldCommon + h + main;
}
static std::string WorldFS(int kind) {
    std::string h = kind == 1 ? kWorldOceanH : kind == 2 ? kWorldMountainH : kWorldLandscapeH;
    return std::string(kFSHead) + kLitGLSL + "uniform float uTime, uLevel;\n" + kWorldCommon + h + (kind == 1 ? kWorldOceanFS : kWorldTerrainFS);
}

static GLuint g_worldProgs[4] = {0, 0, 0, 0};
static GLuint WorldProgOf(int kind) {
    kind = std::clamp(kind, 1, 3);
    if (!g_worldProgs[kind]) {
        std::string vs = WorldVS(kind);
        if (kind == 1) {
            // the sea is drawn in a window that follows the camera (a real sea is hundreds of km across): the grid is dense around the
            // window's centre and stretches out towards its edge when the window is big (uWarp); the tile's own bounds stay in uOrigin / uSize
            auto rep = [&](const char* a, const std::string& b) { size_t at = vs.find(a); if (at != std::string::npos) vs.replace(at, strlen(a), b); };
            rep("uniform mat4 uVP; uniform float uTime, uLevel;", "uniform mat4 uVP; uniform float uTime, uLevel; uniform vec2 uWinC2; uniform float uWinSize2, uWarp;");
            rep("vec2 w = uOrigin.xz + g * uSize;", "vec2 gq = 2.0 * g * abs(g); vec2 w = uWinC2 + mix(g, gq, uWarp) * uWinSize2;");
        }
        g_worldProgs[kind] = Link(vs.c_str(), WorldFS(kind).c_str());
    }
    return g_worldProgs[kind];
}

static const WorldTile* UnderwaterTile(V3 eye, float& surf);
// how much of the underwater look applies at `below` metres under the surface: nothing at the surface, all of it 0.5 m down (smooth, not a switch)
static float UnderwaterAmount(float below) { float k = std::clamp(below / 0.5f, 0.0f, 1.0f); return k * k * (3.0f - 2.0f * k); }
static void DrawWorldTilesLocked(const M4& vpm, const LitParams& lit, V3 eye) {
    if (g_world.empty()) return;
    float t = (float)std::fmod(SceneNow(), 3600.0);
    float surfAtEye = 0;
    const float under = UnderwaterTile(eye, surfAtEye) ? UnderwaterAmount(surfAtEye - eye.y) : 0.0f;
    bool any = false;
    for (auto it = g_world.begin(); it != g_world.end();) {
        Entity* self = g_vp.Find(it->first);
        if (!self) { it = g_world.erase(it); continue; }
        const WorldTile& w = it->second;
        ++it;
        if (self->hidden || !w.visible) continue;
        GLuint prog = WorldProgOf(w.kind);
        if (!prog) continue;
        if (!any) {
            any = true;
            glEnable(GL_DEPTH_TEST);
            glDepthMask(GL_TRUE);
            glDisable(GL_CULL_FACE);
            glEnable(GL_POLYGON_OFFSET_FILL);
            glPolygonOffset(-2.0f, -16.0f);   // lying on the ground plane at the tile edges: win the depth test there
            p_glBindVertexArray(g_gl.bgVao);   // attribute-less draw
        }
        p_glUseProgram(prog);
        SetLitUniforms(prog, lit);
        auto loc = [&](const char* n) { return p_glGetUniformLocation(prog, n); };
        float ev[3] = {eye.x, eye.y, eye.z};
        p_glUniform3fv(loc("uEye"), 1, ev);
        p_glUniformMatrix4fv(loc("uVP"), 1, GL_FALSE, vpm.m);
        int N = std::clamp((int)(w.size / 2.6f), 128, 384);
        float org[3] = {self->pos.x, self->pos.y, self->pos.z};
        float winC[2] = {self->pos.x, self->pos.z}, winSize = w.size, warp = 0.0f;
        if (w.kind == 1 && w.size > 4000.0f) {
            // a big sea: a window of about 4 km (more from a height) round the camera, kept inside the tile, its centre snapped to 4 m
            winSize = std::min(w.size, std::min(4000.0f + 20.0f * std::max(eye.y - (self->pos.y + w.level), 0.0f), 120000.0f));
            float half = (w.size - winSize) * 0.5f;
            winC[0] = std::clamp(std::round(eye.x / 4.0f) * 4.0f, self->pos.x - half, self->pos.x + half);
            winC[1] = std::clamp(std::round(eye.z / 4.0f) * 4.0f, self->pos.z - half, self->pos.z + half);
            warp = 1.0f; N = 384;
        }
        p_glUniform3fv(loc("uOrigin"), 1, org);
        WxI(prog, "uN", N); WxI(prog, "uCount", w.count); WxI(prog, "uBlend", w.blend);
        WxF(prog, "uSize", w.size); WxF(prog, "uSeed", (float)w.seed); WxF(prog, "uHeight", w.height); WxF(prog, "uScale", w.scale);
        WxF(prog, "uRugged", w.rough); WxF(prog, "uEros", w.erosion); WxF(prog, "uSpread", w.spread); WxF(prog, "uSnow", w.snow);
        WxF(prog, "uVeg", w.veg); WxF(prog, "uSpeed", w.speed); WxF(prog, "uTime", t); WxF(prog, "uLevel", w.level);
        if (w.kind == 1) {
            WxF(prog, "uFoam", w.foam); WxF(prog, "uUnder", under);
            p_glUniform2fv(loc("uWinC2"), 1, winC); WxF(prog, "uWinSize2", winSize); WxF(prog, "uWarp", warp);
            p_glUniform3fv(loc("uDeep"), 1, w.deep); p_glUniform3fv(loc("uShallow"), 1, w.shallow);
            if (g_tornado.on) {
                Entity* te = g_vp.Find("TornadoNode");
                if (te && !te->hidden) {
                    float cx, cz, fade;
                    TornadoCenterAt(*te, SceneNow() - g_tornado.t0, cx, cz, fade);
                    float tw = fade * g_tornado.power * std::max(g_tornado.intensity, 0.5f);
                    float tData[4] = { cx, g_tornado.radius, cz, tw };
                    p_glUniform4fv(loc("uTornado"), 1, tData);
                } else { float t0[4] = {0,0,0,0}; p_glUniform4fv(loc("uTornado"), 1, t0); }
            } else { float t0[4] = {0,0,0,0}; p_glUniform4fv(loc("uTornado"), 1, t0); }
            glEnable(GL_BLEND);
            glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
        } else glDisable(GL_BLEND);
        glDrawArrays(GL_TRIANGLES, 0, N * N * 6);
    }
    if (any) {
        glDisable(GL_POLYGON_OFFSET_FILL);
        glEnable(GL_BLEND);
        glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
        p_glUseProgram(g_gl.prog);
    }
}

// ── the same waves on the CPU (physics: things float on the sea) ──
static uint32_t WorldU(uint32_t h) { h ^= h >> 16; h *= 0x7feb352du; h ^= h >> 15; h *= 0x846ca68bu; h ^= h >> 16; return h; }
static float WorldWaveH(const WorldTile& w, float x, float z, float t) {
    float px = x + 4.0f * std::sin(z * 0.043f + t * 0.21f), pz = z + 4.0f * std::cos(x * 0.037f - t * 0.17f);
    float h = 0.0f;
    for (int i = 0; i < 6; ++i) {
        float n = (float)w.seed + (float)i * 1.7f; uint32_t u; std::memcpy(&u, &n, 4);
        float r = (float)(WorldU(u) & 0xffffffu) / 16777216.0f;
        float a = 0.9f + (r - 0.5f) * 2.0f + (float)i * 0.12f;
        float k = 6.2832f / (w.scale * std::pow(0.62f, (float)i));
        float ph = (std::cos(a) * px + std::sin(a) * pz) * k - std::sqrt(9.81f * k) * t * w.speed;
        float s = std::sin(ph) * 0.5f + 0.5f;
        h += w.height * 0.5f * std::pow(0.58f, (float)i) * (std::pow(s, 1.0f + w.rough * 1.6f) * 2.0f - 1.0f);
    }
    return h;
}

// ── depth-only draw of the tiles into the rain's collision map: a window of the tile around the camera ──
static GLuint g_worldDepthProgs[4] = {0, 0, 0, 0};
static GLuint WorldDepthProgOf(int kind) {
    kind = std::clamp(kind, 1, 3);
    if (!g_worldDepthProgs[kind]) {
        std::string vs = WorldVS(kind);
        auto rep = [&](const char* a, const std::string& b) { size_t at = vs.find(a); if (at != std::string::npos) vs.replace(at, strlen(a), b); };
        rep("uniform mat4 uVP; uniform float uTime, uLevel;", "uniform mat4 uVP; uniform float uTime, uLevel; uniform vec2 uWinC; uniform float uWinSize;");
        rep("vec2 w = uOrigin.xz + g * uSize;", "vec2 w = uWinC + g * uWinSize;");
        rep("vN = vec3(0.0, 1.0, 0.0);", "if (edgeDist(w) < 0.0) p.y = -1.0e4; vN = vec3(0.0, 1.0, 0.0);");
        g_worldDepthProgs[kind] = Link(vs.c_str(), "#version 330 core\nvoid main() {}\n");
    }
    return g_worldDepthProgs[kind];
}

static void DrawWorldDepthLocked(const M4& m, float cx, float cz, float R) {
    if (g_world.empty()) return;
    float t = (float)std::fmod(SceneNow(), 3600.0);
    bool any = false;
    for (auto& kv : g_world) {
        Entity* self = g_vp.Find(kv.first);
        const WorldTile& w = kv.second;
        if (!self || self->hidden || !w.visible) continue;
        // tiles far from the window can not reach it
        if (std::fabs(self->pos.x - cx) > w.size * 0.5f + R || std::fabs(self->pos.z - cz) > w.size * 0.5f + R) continue;
        GLuint prog = WorldDepthProgOf(w.kind);
        if (!prog) continue;
        if (!any) { any = true; p_glBindVertexArray(g_gl.bgVao); }
        p_glUseProgram(prog);
        auto loc = [&](const char* n) { return p_glGetUniformLocation(prog, n); };
        p_glUniformMatrix4fv(loc("uVP"), 1, GL_FALSE, m.m);
        float org[3] = {self->pos.x, self->pos.y, self->pos.z};
        p_glUniform3fv(loc("uOrigin"), 1, org);
        const int N = 160;
        WxI(prog, "uN", N); WxI(prog, "uCount", w.count); WxI(prog, "uBlend", w.blend);
        WxF(prog, "uSize", w.size); WxF(prog, "uSeed", (float)w.seed); WxF(prog, "uHeight", w.height); WxF(prog, "uScale", w.scale);
        WxF(prog, "uRugged", w.rough); WxF(prog, "uEros", w.erosion); WxF(prog, "uSpread", w.spread); WxF(prog, "uSnow", w.snow);
        WxF(prog, "uVeg", w.veg); WxF(prog, "uSpeed", w.speed); WxF(prog, "uTime", t); WxF(prog, "uLevel", w.level);
        WxV2(prog, "uWinC", cx, cz); WxF(prog, "uWinSize", 2.0f * R);
        if (w.kind == 1) {
            if (g_tornado.on) {
                Entity* te = g_vp.Find("TornadoNode");
                if (te && !te->hidden) {
                    float tcx, tcz, fade;
                    TornadoCenterAt(*te, SceneNow() - g_tornado.t0, tcx, tcz, fade);
                    float tw = fade * g_tornado.power * std::max(g_tornado.intensity, 0.5f);
                    float tData[4] = { tcx, g_tornado.radius, tcz, tw };
                    p_glUniform4fv(loc("uTornado"), 1, tData);
                } else { float t0[4] = {0,0,0,0}; p_glUniform4fv(loc("uTornado"), 1, t0); }
            } else { float t0[4] = {0,0,0,0}; p_glUniform4fv(loc("uTornado"), 1, t0); }
        }
        glDrawArrays(GL_TRIANGLES, 0, N * N * 6);
    }
    if (any) p_glUseProgram(g_gl.prog);
}


// ═══════════════════════════════════════════════ underwater ═══════════════════════════════════════════════
// With the camera below an Ocean tile's surface the whole view is seen through water: the picture wobbles (refraction), colours are absorbed
// with distance (red first, blue last) and fade into a veil of the water's own colour that darkens with depth, sunlight dapples the
// surfaces below (caustics) and falls in soft shafts, and the sea surface seen from underneath is Snell's window (the sky through a cone
// straight above, a dark mirror outside it; kWorldOceanFS). One full-screen pass over the finished scene, reading its colour and depth.
static const char* kUwFS = R"(#version 330 core
in vec2 vNdc;
uniform sampler2D uScene, uDepth;
uniform vec2 uNearFar; uniform float uTanH, uAspect, uTime, uDepthBelow, uSunI, uAmt;
uniform vec3 uCam, uCamF, uCamR, uCamU, uDeep, uShallow, uSun;
out vec4 o;
void main() {
    vec2 uv = vNdc * 0.5 + 0.5;
    vec3 rd = normalize(uCamF + uCamR * (vNdc.x * uTanH * uAspect) + uCamU * (vNdc.y * uTanH));
    // the refraction wobble: two octaves of slow swirling offsets
    vec2 w1 = vec2(sin(uv.y * 23.0 + uTime * 1.3) + 0.5 * sin(uv.y * 57.0 - uTime * 2.1 + uv.x * 9.0),
                   cos(uv.x * 19.0 + uTime * 1.1) + 0.5 * cos(uv.x * 47.0 + uTime * 1.9 + uv.y * 7.0));
    vec2 suv = clamp(uv + w1 * 0.0032 * uAmt, vec2(0.003), vec2(0.997));
    vec3 scene = texture(uScene, suv).rgb;
    float d = texelFetch(uDepth, ivec2(gl_FragCoord.xy), 0).r;
    float n = uNearFar.x, f = uNearFar.y;
    float zv = 2.0 * n * f / (f + n - (2.0 * d - 1.0) * (f - n));
    bool sky = d >= 0.99999;
    float D = sky ? 400.0 : min(zv / max(dot(rd, uCamF), 1e-3), 400.0);
    float sunK = exp(-uDepthBelow * 0.05) * min(uSunI, 1.2);           // how much sunlight reaches this depth
    // caustics: bright net-like dapples where the surface focuses the sun, on what the sun still reaches
    vec3 wp = uCam + rd * D;
    float c1 = sin(wp.x * 1.7 + uTime * 1.1 + 2.0 * sin(wp.z * 1.3 - uTime * 0.7)) * sin(wp.z * 1.9 - uTime * 0.9 + 2.0 * sin(wp.x * 1.1 + uTime * 0.5));
    float c2 = sin(wp.x * 0.8 - uTime * 0.6 + 1.5 * sin(wp.z * 0.9 + uTime * 0.4)) * sin(wp.z * 0.7 + uTime * 0.5 + 1.5 * sin(wp.x * 0.6 - uTime * 0.3));
    float caustic = pow(clamp(0.5 + 0.5 * (0.6 * c1 + 0.4 * c2), 0.0, 1.0), 5.0);
    float onFloor = smoothstep(-0.5, -4.0, wp.y - uCam.y);               // only what lies below the camera is dappled, not the sea surface above it
    if (!sky) scene *= 1.0 + caustic * sunK * 1.4 * exp(-D * 0.04) * onFloor;
    // absorption per colour channel and the water's veil
    vec3 T = exp(-vec3(0.30, 0.075, 0.05) * D * 0.55);
    vec3 veil = mix(uDeep, uShallow, clamp(sunK, 0.0, 1.0)) * (0.3 + 0.5 * sunK) + vec3(0.0, 0.008, 0.014);
    vec3 col = scene * T + veil * (1.0 - T);
    // shafts of sunlight slanting down from the surface, strongest looking toward the sun
    float toSun = max(dot(rd, uSun), 0.0);
    float shaft = pow(toSun, 5.0) * (0.55 + 0.45 * sin(rd.x * 38.0 + rd.z * 23.0 + uTime * 0.35)) * (0.55 + 0.45 * sin(rd.x * 17.0 - rd.z * 29.0 - uTime * 0.25));
    col += vec3(0.30, 0.55, 0.60) * shaft * sunK * 0.45 * (1.0 - exp(-D * 0.03));
    col *= 1.0 - 0.22 * dot(vNdc, vNdc);                                 // the edge of the view falls off
    o = vec4(mix(scene, col, uAmt), 1.0);
}
)";
static GLuint g_uwProg = 0;

// the Ocean tile the camera sits in, if the camera is below its surface: (surface height there, the tile)
static const WorldTile* UnderwaterTile(V3 eye, float& surf) {
    float t = (float)std::fmod(SceneNow(), 3600.0), best = -1e30f;
    const WorldTile* hit = nullptr;
    for (auto& kv : g_world) {
        const WorldTile& w = kv.second;
        if (w.kind != 1 || !w.visible) continue;
        Entity* self = g_vp.Find(kv.first);
        if (!self || self->hidden) continue;
        if (std::fabs(eye.x - self->pos.x) > w.size * 0.5f || std::fabs(eye.z - self->pos.z) > w.size * 0.5f) continue;
        float y = self->pos.y + w.level + WorldWaveH(w, eye.x, eye.z, t);
        if (!hit || y > best) { best = y; hit = &w; }
    }
    surf = best;
    return hit && eye.y < best ? hit : nullptr;
}

static void DrawUnderwaterLocked(const M4& vpm, V3 eye) {
    (void)vpm;
    if (g_world.empty()) return;
    float surf = 0;
    const WorldTile* tile = UnderwaterTile(eye, surf);
    if (!tile) return;
    float below = surf - eye.y;
    float amt = UnderwaterAmount(below);                // eased in over the first 50 cm below the surface
    if (amt <= 0.001f) return;
    if (!g_uwProg) g_uwProg = Link(kWxFogVS, kUwFS);
    if (!g_uwProg || !GrabSceneForDropsLocked() || !ResolveDepthForFogLocked()) return;
    Viewport& vp = g_vp;
    V3 camR, camU, camF;
    vp.CameraBasis(camR, camU, camF);
    Entity* light = vp.Find("LightNode");
    V3 sunDir = light ? norm(light->pos) : norm(v3(0.4f, 0.8f, -0.5f));
    glDisable(GL_DEPTH_TEST);
    glDisable(GL_BLEND);
    p_glBindVertexArray(g_gl.bgVao);
    p_glUseProgram(g_uwProg);
    p_glActiveTexture(0x84C2);
    glBindTexture(GL_TEXTURE_2D, g_wxFogDepthTex);
    p_glActiveTexture(0x84C0);
    glBindTexture(GL_TEXTURE_2D, g_wxSceneTex);
    WxI(g_uwProg, "uScene", 0); WxI(g_uwProg, "uDepth", 2);
    WxV2(g_uwProg, "uNearFar", vp.NearClip(), vp.FarClip());
    WxF(g_uwProg, "uTanH", std::tan(vp.fov * kDeg * 0.5f)); WxF(g_uwProg, "uAspect", vp.height > 0 ? (float)vp.width / vp.height : 1.0f);
    WxF(g_uwProg, "uTime", (float)std::fmod(SceneNow(), 3600.0)); WxF(g_uwProg, "uDepthBelow", below);
    WxF(g_uwProg, "uSunI", std::clamp(vp.lightIntensity, 0.0f, 9.0f)); WxF(g_uwProg, "uAmt", amt);
    WxV3(g_uwProg, "uCam", eye); WxV3(g_uwProg, "uCamF", camF); WxV3(g_uwProg, "uCamR", camR); WxV3(g_uwProg, "uCamU", camU);
    WxV3(g_uwProg, "uDeep", v3(tile->deep[0], tile->deep[1], tile->deep[2])); WxV3(g_uwProg, "uShallow", v3(tile->shallow[0], tile->shallow[1], tile->shallow[2]));
    WxV3(g_uwProg, "uSun", sunDir);
    glDrawArrays(GL_TRIANGLES, 0, 3);
    glEnable(GL_DEPTH_TEST);
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    p_glUseProgram(g_gl.prog);
}

extern "C" {

// The sea surface at (x, z): the highest Ocean tile under it. Returns 1 and the height (world y, waves included) or 0 when there is no water.
__declspec(dllexport) int Aetheris_Viewport_QueryWater(float x, float z, float* surfaceY) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!surfaceY) return 0;
    float t = (float)std::fmod(SceneNow(), 3600.0), best = -1e30f;
    bool hit = false;
    for (auto& kv : g_world) {
        const WorldTile& w = kv.second;
        if (w.kind != 1 || !w.visible) continue;
        Entity* self = g_vp.Find(kv.first);
        if (!self || self->hidden) continue;
        if (std::fabs(x - self->pos.x) > w.size * 0.5f || std::fabs(z - self->pos.z) > w.size * 0.5f) continue;
        float y = self->pos.y + w.level + WorldWaveH(w, x, z, t);
        if (!hit || y > best) { best = y; hit = true; }
    }
    if (hit) *surfaceY = best;
    return hit ? 1 : 0;
}

// Creates / updates a World tile entity: kind 1 Ocean 2 Mountain 3 Landscape. params (17 floats): size, height, scale, roughness,
// erosion, spread, snow line, vegetation, speed, foam, water level, deep colour (3), shallow colour (3).
__declspec(dllexport) void Aetheris_Viewport_SetWorld(const char* id, int kind, int seed, int count, int blend, int visible, const float* params) {
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    if (!id || !*id || !params) return;
    Entity* e = g_vp.Find(id);
    if (!e) {
        Entity n;
        n.id = id;
        n.pos = v3(0, 0, 0);
        std::vector<float> vv; std::vector<int> f;
        AppendSphere(vv, f, 0.15f, 10);
        n.SetMesh(vv.data(), (int)vv.size() / 3, f.data(), (int)f.size() / 3);
        g_vp.entities.push_back(n);
        e = &g_vp.entities.back();
    }
    auto fin = [](float x, float lo, float hi, float def) { return std::isfinite(x) ? std::clamp(x, lo, hi) : def; };
    e->emissive = true;
    e->vfxKind = 4 + std::clamp(kind, 1, 3);   // the editor's icon: 5 Ocean, 6 Mountain, 7 Landscape
    WorldTile& w = g_world[id];
    w.kind = std::clamp(kind, 1, 3);
    w.seed = seed; w.count = std::clamp(count, 1, 12); w.blend = blend != 0 ? 1 : 0; w.visible = visible != 0;
    w.size = fin(params[0], 50.0f, 20000.0f, 1000.0f);
    w.height = fin(params[1], 0.05f, 6000.0f, 100.0f);
    w.scale = fin(params[2], 2.0f, 5000.0f, 300.0f);
    w.rough = fin(params[3], 0.0f, 1.5f, 0.5f);
    w.erosion = fin(params[4], 0.0f, 1.0f, 0.5f);
    w.spread = fin(params[5], 0.0f, 1.0f, 0.6f);
    w.snow = fin(params[6], 0.0f, 3.0f, 0.62f);
    w.veg = fin(params[7], 0.0f, 1.0f, 0.6f);
    w.speed = fin(params[8], 0.0f, 6.0f, 1.0f);
    w.foam = fin(params[9], 0.0f, 3.0f, 1.0f);
    w.level = fin(params[10], -50.0f, 100.0f, 1.0f);
    for (int i = 0; i < 3; ++i) { w.deep[i] = fin(params[11 + i], 0.0f, 1.0f, 0.1f); w.shallow[i] = fin(params[14 + i], 0.0f, 1.0f, 0.3f); }
}

}  // extern "C"
