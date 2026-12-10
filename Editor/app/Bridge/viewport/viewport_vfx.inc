// VFX objects (included by hengine_viewport.cpp after viewport_weather.inc, whose ribbon / glow programs it reuses).
//
// A VFX object is an effect - 1 Lightning, 2 Fire, 3 Water, 4 Wind - in a mode - 0 Strike, 1 Surround, 2 Dynamic, 3 Statical,
// 4 Strand (thrown from the Player slot to the Target) -
// connected to a Target (any entity, or "@camera" = the player's view). Its entity is an icon (like a light) the user places;
// the effect itself is drawn here every frame:
//   Fire / Water / Wind  GPU particles computed from the particle id and the clock (no simulation state): flames + smoke,
//                        droplets, wind streaks + dust. Positions come from the target's world bounds, the VFX object's own
//                        transform (Statical) or a short history of the target's positions (Dynamic trails).
//   Lightning            jagged arcs built on the CPU (midpoint displacement, re-rolled ~16 times a second) drawn with the
//                        weather's glow ribbons, plus sparks and a glow sprite; Strike brings a bolt down from the sky.
// Strike: a one-shot effect, repeating at Rate strikes / minute and fired at any time by VfxStrike (the editor's Strike Now,
// scripts' vfx_strike(name)).

struct VfxState {
    int kind = 1, mode = 1;
    std::string target;
    std::string source;                         // Strand: the Player slot - where the power is thrown from (entity id / "@camera")
    bool aura = false;                          // Strand: the Player wears a Surround aura of the same power while throwing it
    float col[3] = {0.55f, 0.75f, 1.0f};
    float intensity = 1, size = 1, speed = 1, rate = 12;
    float innerGlow = 1, outerGlow = 1;         // Lightning: glow hugging the channel / wide haze + flash sprite (0..3)
    bool playing = true;
    double manualStrike = -1e9;                 // last Strike Now / script strike (clock seconds)
    std::vector<std::pair<V3, double>> hist;    // target positions, newest last (Dynamic trails)
};
static std::map<std::string, VfxState> g_vfx;
static GLuint g_vfxProg = 0;

// F12: the VFX are drawn once more from the render camera into an offscreen float target and laid over the traced image.
// There the alpha channel must hold COVERAGE: glowing (additive) layers add light but cover nothing, smoke / water cover what
// is behind them. VfxBlend picks the matching separate alpha factors in that pass.
static bool g_vfxOverlay = false;
typedef void (APIENTRY* PFN_VfxBlendSep)(GLenum, GLenum, GLenum, GLenum);
static PFN_VfxBlendSep p_vfxBlendSep = nullptr;
static void VfxBlend(GLenum s, GLenum d) {
    if (g_vfxOverlay && p_vfxBlendSep) {
        bool add = d == GL_ONE;
        p_vfxBlendSep(s, d, add ? GL_ZERO : GL_ONE, add ? GL_ONE : GL_ONE_MINUS_SRC_ALPHA);
    } else glBlendFunc(s, d);
}
struct VfxBounds { int64_t rev = -1; V3 lo, hi; };
static double g_vfxClockNow = 0;   // the VFX clock (seconds), shared by the draw and VfxStrike
static std::map<std::string, VfxBounds> g_vfxBounds;   // local-space AABB per entity (by mesh revision)

static const char* kVfxVS = R"(#version 330 core
uniform mat4 uVP; uniform vec3 uCam, uCamR, uCamU;
uniform float uTime, uSpeed, uSize, uIntensity, uRadius, uHeight, uBase, uAge, uTravel;
uniform vec3 uSrc;   // Strand: where the power is thrown from (the player's hand); it flies for uTravel seconds, then hits
uniform vec3 uThrowEnd;   // where the throw flies to: the target (Strand) or up into the sky (Strike summoned by a Player)
uniform int uKind, uMode, uLayer, uHistN, uChannel;   // uChannel 1: the Player -> target stream (Surround with a Player)
uniform vec3 uCenter, uColor, uFwd, uWindV;   // uWindV: the global wind (Wind object), world m/s
uniform vec4 uHist[16];   // xyz + clock, newest first
out vec2 vUV; out vec4 vCol; flat out int vShape;
float h(float n) { return fract(sin(n * 12.9898 + 78.233) * 43758.5453); }
vec3 sph(float a, float b) { float z = 2.0 * a - 1.0, r = sqrt(max(1.0 - z * z, 0.0)), t = 6.2832 * b; return vec3(r * cos(t), z, r * sin(t)); }
vec3 histAt(float ts) {   // where the target was at clock time ts
    if (uHistN <= 1) return uCenter;
    for (int i = 0; i < 15; ++i) {
        if (i + 1 >= uHistN) break;
        vec4 a = uHist[i], b = uHist[i + 1];
        if (ts >= b.w) return mix(b.xyz, a.xyz, clamp((ts - b.w) / max(a.w - b.w, 1e-4), 0.0, 1.0));
    }
    return uHist[uHistN - 1].xyz;
}
void main() {
    int ck = gl_VertexID % 6;
    vec2 c = vec2((ck == 1 || ck == 2 || ck == 4) ? 1.0 : -1.0, (ck == 2 || ck == 4 || ck == 5) ? 1.0 : -1.0);
    float id = float(gl_VertexID / 6) + float(uLayer) * 7919.0;
    float r1 = h(id), r2 = h(id + 1.7), r3 = h(id + 3.1), r4 = h(id + 4.3), r5 = h(id + 5.9), r6 = h(id + 7.7);
    vUV = c; vCol = vec4(0.0); vShape = 0;
    gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
    float T = uTime * uSpeed;
    bool strike = uMode == 0 || uMode == 4, statical = uMode == 3, dynamic = uMode == 2;
    vec3 up = vec3(0.0, 1.0, 0.0);
    float R = max(uRadius, 0.15), H = max(uHeight, 0.3);
    float s0 = statical ? uSize : max(R * 0.55, 0.25) * uSize;   // the effect's scale
    vec3 p = uCenter, vel = vec3(0.0);
    float size = 0.1, alpha = 0.0;
    vec3 col = uColor;
    float ground = uBase;
    float drift = 0.0;   // seconds this particle has been carried by the wind

    if (uChannel == 1) {   // ── channelling: a continuous stream from the Player (uSrc) into the target ──
        if (uKind == 1) return;   // lightning channels with arcs (CPU)
        vec3 dir = uCenter - uSrc;
        float L = max(length(dir), 1e-3);
        vec3 d0 = dir / L, sd = normalize(cross(d0, abs(d0.y) > 0.95 ? vec3(1.0, 0.0, 0.0) : up)), su = cross(sd, d0);
        float a = fract(T * (1.2 + 0.6 * r6) * 18.0 / max(L, 2.0) + r1);   // flow speed ~ 20 m/s whatever the distance
        float ang = r2 * 6.2832 + a * L * (uKind == 3 ? 2.5 : 1.2);          // a spiralling stream
        float spread = max(s0, 0.25) * (0.12 + 0.35 * a) * sqrt(r3);       // fans out toward the target
        vec3 P = uSrc + d0 * (a * L) + (sd * cos(ang) + su * sin(ang)) * spread;
        float fadeIn = smoothstep(0.0, 0.06, a), fadeOut = 1.0 - smoothstep(0.85, 1.0, a);
        if (uKind == 2) {          // flamethrower: white-hot at the hand, orange, smoke at the far end
            bool smoke = uLayer == 1;
            p = P + up * a * a * 0.4 * max(s0, 0.3);
            size = max(s0, 0.3) * (smoke ? 0.35 + 0.5 * a : 0.12 + 0.3 * a) * (0.6 + 0.6 * r5);
            col = smoke ? vec3(0.1) : mix(vec3(1.0, 0.95, 0.8), uColor, smoothstep(0.0, 0.5, a));
            alpha = (smoke ? 0.18 * a : 0.85 * (1.0 - a * 0.6)) * fadeIn * fadeOut;
            vShape = 0;
        } else if (uKind == 3) {   // water stream: dense droplets
            if (uLayer == 1) return;
            p = P;
            size = 0.06 * max(s0, 0.3) * (0.5 + r5);
            alpha = 0.9 * fadeIn * fadeOut; vShape = 1;
        } else {                   // wind jet: streaks along the stream
            vec3 p0 = P, p1 = P - d0 * (0.5 + 0.6 * r4) * max(s0, 0.4);
            if (uLayer == 1) { p = mix(p0, p1, r6); size = 0.025 * max(s0, 0.3); col = vec3(0.6, 0.55, 0.45); alpha = 0.35 * fadeIn * fadeOut; vShape = 0; }
            else {
                vec3 view = 0.5 * (p0 + p1) - uCam;
                vec3 side = normalize(cross(p0 - p1, view) + vec3(1e-6));
                gl_Position = uVP * vec4((c.y > 0.0 ? p0 : p1) + side * c.x * 0.02 * max(s0, 0.4), 1.0);
                vCol = vec4(mix(uColor, vec3(1.0), 0.35), 0.6 * fadeIn * fadeOut * uIntensity);
                vShape = 2;
                return;
            }
        }
        if (alpha <= 0.001) return;
        p.y = max(p.y + uWindV.y * a * 0.15, 0.01) - uWindV.y * a * 0.15;   // the ground is solid
        gl_Position = uVP * vec4(p + uWindV * a * 0.15 + (uCamR * c.x + uCamU * c.y) * size, 1.0);
        vCol = vec4(col, clamp(alpha * uIntensity, 0.0, 4.0));
        return;
    }
)"   // (split: MSVC caps one string literal at 16 KB; adjacent literals are joined)
R"(
    if (strike && uAge >= 0.0 && uAge < uTravel && uKind != 1) {   // ── the throw: player -> target ──
        float u = uAge / max(uTravel, 1e-3);
        float lag = r1 * r1 * 0.35;                                  // the trail: particles a little behind the head
        float uu = clamp(u - lag, 0.0, 1.0);
        vec3 dir = uThrowEnd - uSrc;
        float L = length(dir);
        vec3 P = mix(uSrc, uThrowEnd, uu) + up * sin(uu * 3.1416) * L * 0.06;   // a slight arc
        float head = 1.0 - lag / 0.35;                               // 1 at the head, 0 at the tail
        float rad = max(s0, 0.25) * 0.35 * (0.3 + 0.7 * head);
        p = P + sph(r2, r3) * rad * pow(r4, 0.5);
        if (uKind == 2) {          // fireball: white-hot core, orange flames, smoke at the tail
            bool smoke = uLayer == 1;
            size = (smoke ? 0.5 : 0.35) * max(s0, 0.3) * (0.4 + 0.6 * head) * (0.6 + 0.6 * r5);
            col = smoke ? vec3(0.1) : mix(uColor, vec3(1.0, 0.96, 0.8), head * head);
            alpha = smoke ? 0.25 * (1.0 - head) : 0.6 + 0.4 * head;
            vShape = 0;
        } else if (uKind == 3) {   // water bolt: droplets streaming behind a dense head
            if (uLayer == 1) return;
            size = 0.08 * max(s0, 0.3) * (0.5 + r5) * (0.5 + head);
            alpha = 0.95; vShape = 1;
        } else {                   // wind: a gust of streaks
            vec3 d0 = normalize(dir + vec3(1e-4));
            vec3 p0 = p, p1 = p - d0 * (0.6 + 0.8 * head) * max(s0, 0.4);
            if (uLayer == 1) { p = mix(p0, p1, r6); size = 0.03 * max(s0, 0.3); col = vec3(0.6, 0.55, 0.45); alpha = 0.4 * head; vShape = 0; }
            else {
                vec3 view = 0.5 * (p0 + p1) - uCam;
                vec3 side = normalize(cross(p0 - p1, view) + vec3(1e-6));
                gl_Position = uVP * vec4((c.y > 0.0 ? p0 : p1) + side * c.x * 0.025 * max(s0, 0.4), 1.0);
                vCol = vec4(mix(uColor, vec3(1.0), 0.35), 0.7 * head * uIntensity);
                vShape = 2;
                return;
            }
        }
        p.y = max(p.y, 0.01);   // the ground is solid
        vec3 qq = p + (uCamR * c.x + uCamU * c.y) * size;
        gl_Position = uVP * vec4(qq, 1.0);
        vCol = vec4(col, clamp(alpha * uIntensity, 0.0, 4.0));
        return;
    }
    if (uKind == 2) {   // ── FIRE ──
        bool smoke = uLayer == 1;
        if (strike) {
            float s = uAge - uTravel, dur = smoke ? 2.4 : 1.3;
            if (s < 0.0 || s > dur) return;
            float u = s / dur;
            vec3 d = sph(r1, r2);
            if (!smoke && fract(id / 8.0) < 0.125) {   // the shockwave ring along the ground
                float rr = R * (0.6 + 9.0 * s * uSpeed) * uSize;
                float a = r1 * 6.2832;
                p = vec3(uCenter.x + cos(a) * rr, ground + 0.05, uCenter.z + sin(a) * rr);
                size = 0.18 * s0; col = mix(vec3(1.0, 0.9, 0.6), uColor, 0.5); alpha = (1.0 - smoothstep(0.0, 0.5, s)) * 0.8;
            } else {
                float dist = R * uSize * 2.4 * (1.0 - exp(-s * 7.0 * uSpeed * (0.4 + r3))) * (0.5 + 0.5 * r4);
                p = uCenter + d * dist + up * (s * s * (smoke ? 2.2 : 1.2) * uSize);
                drift = s * (smoke ? 0.8 : 0.25);
                size = s0 * (smoke ? (0.5 + 1.6 * u) : (1.3 * (1.0 - u) + 0.15)) * (0.6 + 0.6 * r5);
                if (smoke) { col = vec3(0.10, 0.09, 0.085); alpha = 0.35 * smoothstep(0.05, 0.25, u) * (1.0 - u); }
                else {
                    col = mix(mix(vec3(1.0, 0.97, 0.85), uColor, smoothstep(0.0, 0.25, u)), vec3(0.55, 0.06, 0.02), smoothstep(0.35, 0.9, u));
                    alpha = (1.0 - u * u);
                }
            }
        } else {
            float L = (smoke ? 2.6 : 0.85) * (0.75 + 0.5 * r6);
            float a = fract(T / L + r1);
            vec3 S;
            float rise;
            if (statical) {
                float ang = r2 * 6.2832, rr = sqrt(r3) * 0.35 * uSize;
                S = uCenter + vec3(cos(ang) * rr, 0.0, sin(ang) * rr);
                rise = 1.5 * uSize;
            } else if (dynamic) {
                float ts = uTime - a * L / max(uSpeed, 0.05);
                S = histAt(ts) + sph(r2, r3) * R * 0.55 * uSize;
                rise = (0.6 + H * 0.4) * uSize;
            } else {
                float ang = r2 * 6.2832;
                S = vec3(uCenter.x + cos(ang) * R * 0.85, uBase + r3 * H * 0.75, uCenter.z + sin(ang) * R * 0.85);
                rise = (H * 0.55 + 0.5) * uSize;
            }
            float ri = smoke ? rise * 1.9 : rise;
            vec3 wob = vec3(sin(T * 3.1 + r4 * 31.0 + a * 6.0), 0.0, cos(T * 2.7 + r5 * 29.0 + a * 5.0)) * 0.18 * a * s0;
            p = S + up * (a * 0.75 + a * a * 0.35) * ri + wob;
            drift = a * L * (smoke ? 0.9 : 0.35) / max(uSpeed, 0.05);
            if (!statical && !dynamic) p.xz = mix(p.xz, uCenter.xz + (p.xz - uCenter.xz) * 0.82, a);   // flames lean in over the top
            if (smoke) {
                size = s0 * (0.35 + 1.1 * a) * (0.6 + 0.5 * r5);
                col = vec3(0.09, 0.085, 0.08); alpha = 0.22 * sin(3.1416 * a) * smoothstep(0.0, 0.2, a);
            } else {
                size = s0 * (0.42 * (1.0 - a) * (0.55 + 0.7 * r5) + 0.04);
                col = mix(mix(vec3(1.0, 0.96, 0.75), uColor, smoothstep(0.05, 0.4, a)), vec3(0.6, 0.07, 0.02), smoothstep(0.45, 1.0, a));
                alpha = pow(1.0 - a, 1.3) * smoothstep(0.0, 0.06, a);
                if (r6 > 0.94) { size *= 0.18; col = vec3(1.0, 0.7, 0.3); alpha = 1.0 - a; p += up * a * ri * 0.8; }   // embers
            }
        }
        vShape = 0;
    } else if (uKind == 3) {   // ── WATER ──
        if (uLayer == 1) return;
        float g = -9.81 * clamp(uSize, 0.3, 3.0);
        vShape = 1;
        size = s0 * 0.09 * (0.5 + r5);
        alpha = 0.95;
        if (strike) {
            float s = (uAge - uTravel) * uSpeed;
            if (s < 0.0 || s > 2.0) return;
            vec3 base = vec3(uCenter.x, ground, uCenter.z);
            if (fract(id / 4.0) < 0.25) {   // the column
                float v0 = (6.0 + 4.0 * r3) * sqrt(uSize);
                p = base + vec3((r1 - 0.5) * 0.4, 0.0, (r2 - 0.5) * 0.4) * R + up * (v0 * s + 0.5 * g * s * s);
                size *= 1.4;
            } else {                       // the crown
                float ang = r1 * 6.2832;
                vec3 v = vec3(cos(ang), 0.0, sin(ang)) * (2.0 + 3.5 * r3) * sqrt(uSize) + up * (2.5 + 4.0 * r4) * sqrt(uSize);
                p = base + vec3(cos(ang), 0.0, sin(ang)) * R * 0.8 + v * s + 0.5 * vec3(0.0, g, 0.0) * s * s;
            }
            if (p.y < ground - 0.01) return;
            drift = s * 0.25;
            alpha *= 1.0 - smoothstep(1.4, 2.0, s);
            vel = vec3(0.0, 1.0, 0.0);
        } else if (statical) {   // fountain
            float L = 1.7;
            float a = fract(T / L + r1), t = a * L;
            float ang = r2 * 6.2832, spread = 0.18 + 0.25 * r3;
            vec3 v0 = (vec3(cos(ang) * spread, 1.0, sin(ang) * spread) * (5.0 + 1.5 * r4)) * sqrt(uSize);
            p = uCenter + v0 * t + 0.5 * vec3(0.0, g, 0.0) * t * t;
            if (p.y < uCenter.y - 0.02) return;
            drift = t * 0.3;
        } else if (dynamic) {   // spray left behind
            float L = 1.1;
            float a = fract(T / L + r1), t = a * L;
            vec3 S = histAt(uTime - t / max(uSpeed, 0.05)) + sph(r2, r3) * R * 0.6 * uSize;
            vec3 v0 = sph(r4, r5) * 1.6 + up * 1.2;
            p = S + v0 * t + 0.5 * vec3(0.0, g, 0.0) * t * t;
            if (p.y < ground) return;
            drift = t * 0.3;
            alpha *= 1.0 - a;
        } else {   // surround: orbiting rings + a rising spiral
            if (r4 < 0.75) {
                float k = floor(r5 * 3.0);
                float dirn = mod(k, 2.0) < 0.5 ? 1.0 : -1.0;
                float th = r1 * 6.2832 + T * (1.6 + 0.4 * k) * dirn;
                float y = uBase + H * (0.25 + 0.28 * k) + sin(th * 2.0 + T + k) * 0.12 * H;
                float rr = R * (1.12 + 0.05 * sin(th * 3.0 + T * 2.0)) * uSize;
                p = vec3(uCenter.x + cos(th) * rr, y, uCenter.z + sin(th) * rr);
                size *= 0.8 + 0.6 * smoothstep(0.6, 1.0, sin(th * 5.0 + T * 3.0));
            } else {
                float a = fract(T * 0.45 + r1);
                float th = r2 * 6.2832 + a * 9.0;
                float rr = R * (1.25 - 0.3 * a) * uSize;
                p = vec3(uCenter.x + cos(th) * rr, uBase + a * H * 1.3, uCenter.z + sin(th) * rr);
                alpha *= sin(3.1416 * a);
            }
        }
    } else if (uKind == 4) {   // ── WIND ──
        bool dust = uLayer == 1;
        vec3 p0, p1;   // a streak from p1 (behind) to p0
        float a = 0.0;
        if (strike) {
            float s = (uAge - uTravel) * uSpeed;
            if (s < 0.0 || s > 1.1) return;
            float ang = r1 * 6.2832;
            vec3 d = normalize(vec3(cos(ang), (r2 - 0.4) * 0.5, sin(ang)));
            float rr = R * uSize * (0.6 + 9.0 * s * (0.6 + 0.6 * r3));
            float yy = uBase + r4 * H;
            p0 = vec3(uCenter.x, yy, uCenter.z) + d * rr;
            p1 = vec3(uCenter.x, yy, uCenter.z) + d * rr * 0.72;
            a = s / 1.1;
            alpha = (1.0 - a) * 0.7;
        } else if (statical) {   // wind zone along the object's -Z
            vec3 fwd = normalize(uFwd), side = normalize(cross(fwd, up));
            float Lz = 7.0 * uSize, W = 2.5 * uSize, Hh = 1.8 * uSize;
            a = fract(T * 0.55 / max(uSize, 0.2) + r1);
            float lat = (r2 - 0.5) * W, yy = r3 * Hh + sin(T * 2.0 + r4 * 20.0) * 0.08 * uSize;
            vec3 b = uCenter + side * lat + up * yy - fwd * (Lz * 0.5);
            p0 = b + fwd * (a * Lz) + side * sin(a * 9.0 + r5 * 10.0) * 0.1 * uSize;
            p1 = b + fwd * (max(a - 0.09, 0.0) * Lz) + side * sin((a - 0.09) * 9.0 + r5 * 10.0) * 0.1 * uSize;
            alpha = sin(3.1416 * a) * 0.55;
        } else {   // vortex (Surround) / following swirl (Dynamic)
            a = fract(T * 0.55 + r1);
            vec3 C = dynamic ? histAt(uTime - a * 1.5 / max(uSpeed, 0.05)) : uCenter;
            float bottom = dynamic ? C.y - H * 0.5 : uBase;
            float w = T * 4.5 * (1.25 - a * 0.5);
            float th0 = r2 * 6.2832 + w, th1 = th0 - 0.32;
            float rr = R * uSize * (0.95 + 0.6 * a + 0.12 * sin(T * 2.0 + r3 * 10.0)) * (dynamic ? 0.8 + a : 1.0);
            float y0 = bottom - 0.05 + a * (H * 1.4 + 0.5), y1 = y0 - 0.06 * H;
            p0 = vec3(C.x + cos(th0) * rr, y0, C.z + sin(th0) * rr);
            p1 = vec3(C.x + cos(th1) * rr, y1, C.z + sin(th1) * rr);
            alpha = sin(3.1416 * a) * 0.6;
        }
        vec3 carry = uWindV * (a * 1.2);   // gusts carry the streaks
        p0 += carry; p1 += carry * 0.9;
        p0.y = max(p0.y, 0.01); p1.y = max(p1.y, 0.01);   // the ground is solid
        if (dust) {
            p = mix(p0, p1, r6);
            size = s0 * 0.035 * (0.5 + r5);
            col = vec3(0.55, 0.5, 0.42); alpha *= 0.55;
            vShape = 0;
        } else {
            vShape = 2;
            vec3 axis = p0 - p1, view = 0.5 * (p0 + p1) - uCam;
            vec3 side = normalize(cross(axis, view) + vec3(1e-6));
            float wdt = 0.025 * s0 * (0.6 + 0.8 * r5);
            vec3 q = (c.y > 0.0 ? p0 : p1) + side * c.x * wdt;
            gl_Position = uVP * vec4(q, 1.0);
            vCol = vec4(mix(uColor, vec3(1.0), 0.35), alpha * uIntensity * 0.6);
            return;
        }
    } else {   // ── LIGHTNING sparks (the arcs are ribbons drawn on the CPU side) ──
        if (uLayer == 1) return;
        float L = 0.45;
        float a, t;
        vec3 S;
        if (strike) {
            float s = uAge - uTravel;
            if (s < 0.0 || s > 0.9) return;
            a = s / 0.9; t = s;
            S = vec3(uCenter.x, uBase + H, uCenter.z);
        } else {
            a = fract(T / L + r1); t = a * L;
            if (statical) S = uCenter;
            else if (dynamic) S = histAt(uTime - t) + sph(r2, r3) * R * 0.8;
            else S = uCenter + sph(r2, r3) * vec3(R, H * 0.5, R);
        }
        vec3 v0 = sph(r4, r5) * (2.5 + 3.0 * r6) * sqrt(uSize) + up * 1.5;
        p = S + v0 * t + 0.5 * vec3(0.0, -9.81, 0.0) * t * t;
        drift = t * 0.2;
        size = 0.03 * max(s0, 0.4);
        col = mix(vec3(1.0), uColor, 0.4);
        alpha = (1.0 - a);
        vShape = 0;
    }
    if (alpha <= 0.001) return;
    p += uWindV * drift;
    p.y = max(p.y, 0.01);   // the ground is solid: nothing sinks through it
    vec3 q = p + (uCamR * c.x + uCamU * c.y) * size;
    gl_Position = uVP * vec4(q, 1.0);
    vCol = vec4(col, clamp(alpha * uIntensity, 0.0, 4.0));
})";
static const char* kVfxFS = R"(#version 330 core
in vec2 vUV; in vec4 vCol; flat in int vShape; uniform int uAdd; out vec4 o;
void main() {
    float d = dot(vUV, vUV);
    if (d > 1.0) discard;
    if (vShape == 1) {   // a water droplet: a lit bead with a bright rim and a sun glint
        float z = sqrt(1.0 - d);
        float rim = pow(1.0 - z, 2.0), spec = pow(max(dot(normalize(vec3(vUV, z)), normalize(vec3(-0.4, 0.5, 0.8))), 0.0), 24.0);
        vec3 c = vCol.rgb * (0.35 + 0.5 * z) + vec3(0.8, 0.9, 1.0) * rim * 0.6 + vec3(1.0) * spec * 1.2;
        o = vec4(c, vCol.a * (0.55 + 0.45 * rim + spec));
        return;
    }
    float g = vShape == 2 ? exp(-vUV.x * vUV.x * 4.0) : exp(-d * 4.0) * (1.0 - d);
    o = uAdd == 1 ? vec4(vCol.rgb * vCol.a * g, 1.0) : vec4(vCol.rgb, vCol.a * g);
})";

// ── lightning bloom: a screen-space pass around the bolt and its impact ──
// Tail = a wide, long-tailed wash of pale blue light over everything around the bolt (the lit air, the lit ground and buildings);
// hot = the tight white-blue bloom around the core and the impact. Plus a flash that tints the whole view.
static const char* kVfxBloomVS = R"(#version 330 core
out vec2 vNdc;
void main() { vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2) * 2.0 - 1.0; vNdc = p; gl_Position = vec4(p, 0.0, 1.0); })";
static const char* kVfxBloomFS = R"(#version 330 core
in vec2 vNdc; uniform vec4 uPts[96]; uniform int uN, uNB, uPass; uniform float uAspect, uAmb; uniform vec3 uCol; out vec4 o;
void main() {
    // the first uNB points are round blobs (the impact); the rest are a polyline (the bolt), glowing as one continuous tube of light
    float tail = 0.0, hot = 0.0, lt = 0.0, lh = 0.0;
    vec2 asp = vec2(uAspect, 1.0), P = vNdc * asp;
    for (int i = 0; i < 96; ++i) {
        if (i >= uN) break;
        if (i < uNB) {
            vec2 d = P - uPts[i].xy * asp;
            float q = dot(d, d) / max(uPts[i].z * uPts[i].z, 1e-6);   // 1 at one radius out
            tail += uPts[i].w / (1.0 + q * 1.5);                       // long soft tails: the cinematic bloom
            hot += uPts[i].w * exp(-q * 5.0);                          // tight hot bloom
        } else if (i > uNB && uPts[i].w > 0.0) {   // a negative weight starts a new strip (the points before it were off screen)
            vec2 A = uPts[i - 1].xy * asp, B = uPts[i].xy * asp, AB = B - A;
            float t = clamp(dot(P - A, AB) / max(dot(AB, AB), 1e-8), 0.0, 1.0);
            vec2 d = P - (A + AB * t);
            float r = mix(uPts[i - 1].z, uPts[i].z, t), w = mix(abs(uPts[i - 1].w), uPts[i].w, t);
            float q = dot(d, d) / max(r * r, 1e-6);
            lt = max(lt, w / (1.0 + q * 1.5));
            lh = max(lh, w * exp(-q * 5.0));
        }
    }
    tail += lt; hot += lh * 0.6;
    if (uPass == 0) o = vec4(uCol, clamp(tail * 0.6 + uAmb, 0.0, 0.7));
    else o = vec4(vec3(0.75, 0.88, 1.0) * clamp(hot * 0.9, 0.0, 1.0), 1.0);
})";
static GLuint g_vfxBloomProg = 0;
// nBlobs: how many of the first points are round blobs; the points after them are joined into one polyline
static void VfxBloomLocked(const M4& vpm, V3 camU, const std::vector<VfxBloomPt>& pts, int nBlobs, V3 col, float amb) {
    if (pts.empty()) return;
    if (!g_vfxBloomProg) { g_vfxBloomProg = Link(kVfxBloomVS, kVfxBloomFS); if (!g_vfxBloomProg) return; }
    auto proj = [&](V3 q, float& x, float& y, float& w) {
        const float* m = vpm.m;
        x = m[0] * q.x + m[4] * q.y + m[8] * q.z + m[12];
        y = m[1] * q.x + m[5] * q.y + m[9] * q.z + m[13];
        w = m[3] * q.x + m[7] * q.y + m[11] * q.z + m[15];
    };
    float data[96 * 4] = {};
    int n = 0, nb = 0;
    bool brk = true;
    for (size_t k = 0; k < pts.size(); ++k) {
        const VfxBloomPt& b = pts[k];
        if (n >= 96) break;
        float x, y, w, x2, y2, w2;
        proj(b.p, x, y, w);
        if (w < 0.1f) { brk = true; continue; }   // behind the camera
        proj(b.p + camU * b.r, x2, y2, w2);
        if (w2 < 0.1f) w2 = w;
        float r = std::hypot(x2 / w2 - x / w, y2 / w2 - y / w);   // the world radius as NDC height
        data[n * 4] = x / w; data[n * 4 + 1] = y / w; data[n * 4 + 2] = std::clamp(r, (int)k < nBlobs ? 0.02f : 0.035f, (int)k < nBlobs ? 0.3f : 0.14f);   // never thinner than a soft glow, even far away   // a bolt close to the camera must not wash the whole screen
        data[n * 4 + 3] = (int)k >= nBlobs && brk ? -std::max(b.w, 1e-4f) : b.w;   // negative: this point starts a new strip
        brk = false;
        ++n;
        if ((int)k < nBlobs) ++nb;
    }
    if (!n) return;
    GLint vp4[4];
    glGetIntegerv(GL_VIEWPORT, vp4);
    // the glow only reaches a few radii past the bolt: shade just that part of the screen (unless a whole-view flash is wanted)
    bool scissor = amb < 0.001f;
    GLboolean wasScissor = glIsEnabled(GL_SCISSOR_TEST);
    GLint prevSc[4] = {0, 0, 0, 0};
    if (scissor) {
        float asp = (float)vp4[2] / (float)std::max(vp4[3], 1);
        float x0 = 1e9f, y0 = 1e9f, x1 = -1e9f, y1 = -1e9f;
        for (int i = 0; i < n; ++i) {
            float r = data[i * 4 + 2] * 5.0f;
            x0 = std::min(x0, data[i * 4] - r / asp); x1 = std::max(x1, data[i * 4] + r / asp);
            y0 = std::min(y0, data[i * 4 + 1] - r);   y1 = std::max(y1, data[i * 4 + 1] + r);
        }
        x0 = std::clamp(x0, -1.0f, 1.0f); x1 = std::clamp(x1, -1.0f, 1.0f); y0 = std::clamp(y0, -1.0f, 1.0f); y1 = std::clamp(y1, -1.0f, 1.0f);
        if (x1 <= x0 || y1 <= y0) return;
        glGetIntegerv(GL_SCISSOR_BOX, prevSc);
        glEnable(GL_SCISSOR_TEST);
        glScissor(vp4[0] + (GLint)((x0 * 0.5f + 0.5f) * vp4[2]), vp4[1] + (GLint)((y0 * 0.5f + 0.5f) * vp4[3]),
                  (GLsizei)((x1 - x0) * 0.5f * vp4[2]) + 1, (GLsizei)((y1 - y0) * 0.5f * vp4[3]) + 1);
    }
    glDisable(GL_DEPTH_TEST);
    p_glUseProgram(g_vfxBloomProg);
    p_glUniform4fv(p_glGetUniformLocation(g_vfxBloomProg, "uPts"), 96, data);
    WxI(g_vfxBloomProg, "uN", n); WxI(g_vfxBloomProg, "uNB", nb);
    WxF(g_vfxBloomProg, "uAspect", (float)vp4[2] / (float)std::max(vp4[3], 1)); WxF(g_vfxBloomProg, "uAmb", amb);
    WxV3(g_vfxBloomProg, "uCol", col);
    p_glBindVertexArray(g_gl.bgVao);
    WxI(g_vfxBloomProg, "uPass", 0);
    VfxBlend(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    glDrawArrays(GL_TRIANGLES, 0, 3);
    WxI(g_vfxBloomProg, "uPass", 1);
    VfxBlend(GL_ONE, GL_ONE);
    glDrawArrays(GL_TRIANGLES, 0, 3);
    glEnable(GL_DEPTH_TEST);
    if (scissor) {
        glScissor(prevSc[0], prevSc[1], prevSc[2], prevSc[3]);
        if (!wasScissor) glDisable(GL_SCISSOR_TEST);
    }
}

// ── target ──
static bool VfxTargetLocked(const VfxState& v, Entity* self, V3& center, float& radius, float& height, float& base) {
    Viewport& vp = g_vp;
    if (v.mode == 3 || v.target.empty()) {   // Statical (or no target yet): where the VFX object stands
        if (!self) return false;
        center = self->pos; radius = 0.5f; height = 1.0f; base = self->pos.y;
        return true;
    }
    if (v.target == "@camera") {   // the player's view: just in front of and below the eye
        V3 r, u, f;
        vp.CameraBasis(r, u, f);
        center = vp.Eye() + f * 1.4f - u * 0.35f; radius = 0.35f; height = 0.7f; base = center.y - 0.35f;
        return true;
    }
    Entity* e = vp.Find(v.target);
    if (!e || e->hidden) return false;
    auto& b = g_vfxBounds[e->id];
    if (b.rev != (int64_t)e->rev) {
        b.rev = (int64_t)e->rev;
        b.lo = v3(1e30f, 1e30f, 1e30f); b.hi = v3(-1e30f, -1e30f, -1e30f);
        for (size_t i = 0; i + 2 < e->positions.size(); i += 3) {
            V3 q = v3(e->positions[i], e->positions[i + 1], e->positions[i + 2]);
            b.lo = v3(std::min(b.lo.x, q.x), std::min(b.lo.y, q.y), std::min(b.lo.z, q.z));
            b.hi = v3(std::max(b.hi.x, q.x), std::max(b.hi.y, q.y), std::max(b.hi.z, q.z));
        }
        if (b.lo.x > b.hi.x) { b.lo = v3(-0.5f, -0.5f, -0.5f); b.hi = v3(0.5f, 0.5f, 0.5f); }
    }
    M4 M = e->Model();
    V3 lo = v3(1e30f, 1e30f, 1e30f), hi = v3(-1e30f, -1e30f, -1e30f);
    for (int k = 0; k < 8; ++k) {
        V3 q = XformPoint(M, v3(k & 1 ? b.hi.x : b.lo.x, k & 2 ? b.hi.y : b.lo.y, k & 4 ? b.hi.z : b.lo.z));
        lo = v3(std::min(lo.x, q.x), std::min(lo.y, q.y), std::min(lo.z, q.z));
        hi = v3(std::max(hi.x, q.x), std::max(hi.y, q.y), std::max(hi.z, q.z));
    }
    center = (lo + hi) * 0.5f;
    radius = std::max(0.5f * std::max(hi.x - lo.x, hi.z - lo.z), 0.15f);
    height = std::max(hi.y - lo.y, 0.2f);
    base = lo.y;
    return true;
}

// ── lightning arcs ──
// decay: how much of the sideways displacement is kept at each finer level (0.92 = rough and crackling, 0.6 = smooth detail)
static void VfxJag(std::vector<V3>& out, V3 a, V3 b, float disp, int depth, WxRng& rng, float decay = 0.92f) {
    if (depth == 0) { out.push_back(b); return; }
    V3 m = (a + b) * 0.5f;
    V3 d = b - a;
    float L = len(d);
    V3 rnd = v3(rng.U() - 0.5f, rng.U() - 0.5f, rng.U() - 0.5f);
    V3 off = rnd - d * (dot(rnd, d) / std::max(L * L, 1e-6f));   // sideways only
    m = m + off * (L * disp);
    VfxJag(out, a, m, disp * decay, depth - 1, rng, decay);
    VfxJag(out, m, b, disp * decay, depth - 1, rng, decay);
}
static void VfxArc(V3 a, V3 b, float disp, int depth, WxRng& rng, float width, float bright) {
    std::vector<V3> pts{a};
    VfxJag(pts, a, b, disp, depth, rng);
    for (V3& q : pts) q.y = std::max(q.y, 0.03f);   // the ground is solid: an arc lies along it instead of passing through
    std::vector<float> w(pts.size()), br(pts.size());
    for (size_t i = 0; i < pts.size(); ++i) {
        float t = pts.size() > 1 ? (float)i / (pts.size() - 1) : 0;
        w[i] = width * (1.0f - 0.55f * t);
        br[i] = bright * (0.75f + 0.25f * std::sin(t * 9.0f + rng.U() * 6.0f));
    }
    WxRibbonPath(pts, w, br);
}

static void VfxLightningLocked(const VfxState& v, const M4& vpm, V3 eye, V3 camR, V3 camU, V3 C, float R, float H, float base,
                               double now, float strikeAge, V3 src) {
    WxRng rng((unsigned long long)(std::floor(now * 16.0 * std::max(v.speed, 0.1f))) * 2654435761ull + std::hash<std::string>{}(v.target) + v.mode * 97);
    float I = std::clamp(v.intensity, 0.0f, 3.0f), S = std::max(v.size, 0.1f);
    const float lk = GlowDecayK();   // faster glow fall-off in slow motion
    float r = v.col[0], g = v.col[1], b = v.col[2];
    const float oG = std::clamp(v.outerGlow, 0.0f, 3.0f), iG = std::clamp(v.innerGlow, 0.0f, 3.0f);
    auto gw = [](float k) { return 0.4f + 0.6f * std::sqrt(k); };   // glow slider -> width, like the weather's Bolt / Outer Glow
    // a real bolt: white-hot core, a tight inner glow, then a wide soft bloom that fades out smoothly. The first four layers are
    // blended normally in a pale blue-white (additive light vanishes against a bright day scene; a tint does not, but its colour must
    // stay bright or it darkens the scene like a multiply); the body
    // and the core are additive and burn to white.
    const WxLayer layers[6] = {{8.0f * S * gw(oG), 4.5f, 0.72f + r * 0.2f, 0.82f + g * 0.12f, 1.0f, 0.10f * oG},     // bloom (Outer Glow)
                               {3.0f * S * gw(oG), 5.0f, 0.74f + r * 0.2f, 0.84f + g * 0.12f, 1.0f, 0.24f * oG},   // halo (Outer Glow)
                               {1.3f * S * gw(iG), 5.0f, 0.8f + r * 0.15f, 0.88f + g * 0.1f, 1.0f, 0.5f * iG},                 // inner glow
                               {0.55f * S * gw(iG), 4.5f, 0.7f + r * 0.2f, 0.82f + g * 0.15f, 1.0f, std::min(0.85f * iG, 1.0f)},   // tight glow
                               {0.19f * S, 4.0f, 0.9f + r * 0.1f, 0.92f + g * 0.08f, 1.0f, 1.0f},                              // body
                               {0.07f * S, 3.0f, 1.0f, 1.0f, 1.0f, 1.0f}};                                                      // core
    std::vector<V3> haze;   // points along the channel that light the air (rain, mist) around them
    float hazeA = 0.0f;
    g_wxRibCpu.clear();
    float flick = 0.75f + 0.25f * rng.U();
    float alpha = 0.0f;
    V3 glowAt = C;
    float glowSize = 0.0f;
    if (v.mode == 0 || v.mode == 4) {   // Strike: a bolt from the sky onto the target; Strand: from the Player into the target
        // Strike summoned by a Player: an arc leaps from the hand up into the clouds, and the bolt comes down a moment later
        const float summon = 0.3f;
        bool summoned = v.mode == 0 && !v.source.empty();
        if (summoned && strikeAge >= 0.0f && strikeAge < summon + 0.1f) {
            WxRng srng((unsigned long long)(v.manualStrike * 1000.0) + 7919ull + (unsigned long long)std::floor(now * 16.0));
            float k = std::clamp(strikeAge / summon, 0.0f, 1.0f);
            V3 sky = src + v3((srng.U() - 0.5f) * 6.0f, 40.0f * (0.3f + 0.7f * k), (srng.U() - 0.5f) * 6.0f);
            VfxArc(src, sky, 0.22f, 6, srng, 1.0f, 1.2f);
            glowAt = src; glowSize = 0.6f * S;
            alpha = std::min(1.0f, I);
        }
        if (summoned) strikeAge -= summon;
        if ((strikeAge < 0.0f || strikeAge > 1.1f) && alpha <= 0.0f) return;
        bool strand = v.mode == 4;
        V3 hit = strand ? C : v3(C.x, base + H, C.z);
        hit.y = std::max(hit.y, 0.05f);   // a target sunk into the ground: the bolt hits the ground, not under it
        src.y = std::max(src.y, 0.05f);
        WxRng brng((unsigned long long)(v.manualStrike * 1000.0) + std::hash<std::string>{}(v.target) + (unsigned long long)std::floor((now - strikeAge) * 10.0));
        V3 top = strand ? src : hit + v3((brng.U() - 0.5f) * 14.0f, 45.0f + 15.0f * brng.U(), (brng.U() - 0.5f) * 14.0f);
        float env = strikeAge < 0.0f || strikeAge > 1.1f ? 0.0f : std::exp(-strikeAge * 7.0f * lk);
        if (strikeAge > 0.12f && strikeAge <= 1.1f) env = std::max(env, 0.7f * std::exp(-(strikeAge - 0.12f) * 9.0f * lk));
        if (env > 0.02f) {
            std::vector<V3> main{top};
            VfxJag(main, top, hit, strand ? 0.18f : 0.32f, 7, brng, 0.62f);   // smooth at the fine scale: sharp little kinks folded the glow ribbons over themselves into beads
            for (V3& q : main) q.y = std::max(q.y, 0.03f);   // never through the ground
            std::vector<float> w(main.size(), 1.6f), br(main.size(), 1.4f);
            WxRibbonPath(main, w, br);
            {   // evenly along the WHOLE channel, end included (the bloom takes at most 96 points: stepping by size/80 used up all of them before the far end)
                size_t step = std::max<size_t>((main.size() + 89) / 90, 1);
                for (size_t i = 0; i < main.size(); i += step) haze.push_back(main[i]);
                if ((main.size() - 1) % step) haze.push_back(main.back());
            }
            hazeA = env;
            for (int k = 0; k < 3; ++k) {   // branches peeling off the upper part
                size_t i = (size_t)(brng.U() * main.size() * 0.6f);
                V3 a = main[std::min(i, main.size() - 1)];
                V3 e;
                if (strand) {   // forks reaching toward the target
                    float bl = len(hit - top) * (0.15f + 0.15f * brng.U());
                    e = a + norm(hit - a + v3(brng.S(), brng.S(), brng.S()) * len(hit - a) * 0.6f) * bl;
                } else e = a + v3((brng.U() - 0.5f) * 16.0f, -(6.0f + 10.0f * brng.U()), (brng.U() - 0.5f) * 16.0f);   // down from the sky
                VfxArc(a, e, 0.35f, 5, brng, 0.8f, 0.8f);
            }
        }
        // the target crackles once hit (a summoned strike has not landed while strikeAge < 0)
        if (strikeAge >= 0.0f && strikeAge < 1.0f)
            for (int k = 0; k < 4; ++k) {
                V3 a = C + v3((rng.U() - 0.5f) * 2 * R, (rng.U() - 0.5f) * H, (rng.U() - 0.5f) * 2 * R);
                V3 e = C + v3((rng.U() - 0.5f) * 2 * R, (rng.U() - 0.5f) * H, (rng.U() - 0.5f) * 2 * R);
                VfxArc(a, e, 0.3f, 4, rng, 0.45f, 0.9f);
            }
        if (strikeAge >= 0.0f) {   // landed: the bolt's flash at the target (before that, the summon's glow at the hand stays)
            alpha = std::max(alpha, std::min(1.0f, I) * std::max(env, strikeAge < 1.0f ? 0.5f * std::max(1.0f - strikeAge * lk, 0.0f) : 0.0f) * flick);
            glowAt = hit; glowSize = (strand ? 1.2f + 2.5f * env : 2.5f + 4.0f * env) * S;
        }
        if (strand && g_wxGlow && env > 0.05f) {   // the spark at the player's hand
            glDisable(GL_DEPTH_TEST);
            VfxBlend(GL_SRC_ALPHA, GL_ONE);
            p_glUseProgram(g_wxGlow);
            WxM(g_wxGlow, "uVP", vpm); WxV3(g_wxGlow, "uRight", camR); WxV3(g_wxGlow, "uUp", camU);
            WxV3(g_wxGlow, "uCenter", src); WxF(g_wxGlow, "uSize", 0.35f * S);
            WxV4(g_wxGlow, "uCol", 0.8f + 0.2f * r, 0.8f + 0.2f * g, 1.0f, std::min(1.0f, env * I));
            glDrawArrays(GL_TRIANGLES, 0, 6);
            glEnable(GL_DEPTH_TEST);
        }
    } else {
        int n = 3 + (int)(4.0f * I);
        if (v.mode >= 1 && v.mode <= 3 && !v.source.empty())   // channelled by the Player: crackling arcs from the hand into the target (Statical: into its spot)
            for (int k = 0; k < 2 + (int)I; ++k) {
                V3 e = C + v3((rng.U() - 0.5f) * R, (rng.U() - 0.5f) * H * 0.6f, (rng.U() - 0.5f) * R);
                VfxArc(src, e, 0.2f, 6, rng, 0.7f, 1.1f);
            }
        auto onBody = [&](V3 c) { V3 d = norm(v3(rng.U() - 0.5f, rng.U() - 0.5f, rng.U() - 0.5f)); return c + v3(d.x * R, d.y * H * 0.5f, d.z * R) * (0.9f + 0.2f * rng.U()); };
        for (int k = 0; k < n; ++k) {
            V3 a, e;
            if (v.mode == 3) {   // tesla point: arcs lashing out to the ground and the air around it
                a = C;
                float ang = rng.U() * 6.2832f, rr = (1.0f + 2.5f * rng.U()) * S;
                e = rng.U() < 0.6f ? v3(C.x + std::cos(ang) * rr, base, C.z + std::sin(ang) * rr)
                                   : C + norm(v3(rng.U() - 0.5f, rng.U() * 0.8f, rng.U() - 0.5f)) * rr;
                VfxArc(a, e, 0.3f, 5, rng, 0.7f, 1.0f);
                continue;
            }
            a = onBody(C);
            if (rng.U() < 0.3f) e = a + norm(a - C + v3(0, 0.3f, 0)) * (R * (0.8f + rng.U()) * S);   // leaping off the body
            else e = onBody(C);
            VfxArc(a, e, 0.28f, 4, rng, 0.45f, 0.95f);
        }
        if (v.mode == 2 && v.hist.size() > 2)   // Dynamic: a crackling wake between recent positions
            for (size_t i = v.hist.size() - 1; i > 0 && i + 6 > v.hist.size(); --i)
                VfxArc(v.hist[i].first, v.hist[i - 1].first, 0.35f, 3, rng, 0.35f, 0.7f * (float)(i + 6 - v.hist.size()) / 6.0f);
        alpha = std::min(1.0f, I) * flick;
        glowAt = C; glowSize = (v.mode == 3 ? 1.2f : R * 1.4f) * S * (0.8f + 0.4f * rng.U());
    }
    if (alpha <= 0.01f) return;
    VfxBlend(GL_SRC_ALPHA, GL_ONE);
    const float ribMax = v.mode == 0 || v.mode == 4 ? 1.0e9f : 15.0f;   // small arcs keep their real size from far away
    VfxBlend(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    // the two widest layers (bloom, halo) are left to the screen-space bloom: as ribbons they fold over themselves at every kink of
    // the channel and the overlaps stack into beads
    WxRibbonDraw(vpm, eye, layers + 2, 2, alpha, ribMax);
    VfxBlend(GL_SRC_ALPHA, GL_ONE);
    WxRibbonDraw(vpm, eye, layers + 4, 2, alpha, ribMax);
    if (oG > 0.01f) {   // Outer Glow: the light the bolt throws over the air, the ground and the scene around it
        std::vector<VfxBloomPt> bloom;
        int nBlobs = 0;
        const float oW = std::min(oG, 1.5f);   // Outer Glow widens the light; its strength stops at 1.5 (more only burns the whole channel to a white tube)
        if (glowSize > 0) { bloom.push_back({glowAt, glowSize * 2.0f * gw(oG), std::min(0.55f, 0.32f * alpha * I * oW)}); nBlobs = 1; }
        for (const V3& hp : haze) if (bloom.size() < 96) bloom.push_back({hp, 3.5f * S * gw(oG), 0.30f * hazeA * I * oW});
        bool oneShot = v.mode == 0 || v.mode == 4;
        VfxBloomLocked(vpm, camU, bloom, nBlobs, v3(0.6f + 0.4f * r, 0.72f + 0.28f * g, 1.0f), (oneShot ? 0.10f : 0.03f) * alpha * oW);
        VfxBlend(GL_SRC_ALPHA, GL_ONE);
    }
    if (g_wxGlow && glowSize > 0) {
        glDisable(GL_DEPTH_TEST);
        p_glUseProgram(g_wxGlow);
        WxM(g_wxGlow, "uVP", vpm); WxV3(g_wxGlow, "uRight", camR); WxV3(g_wxGlow, "uUp", camU);
        WxV3(g_wxGlow, "uCenter", glowAt); WxF(g_wxGlow, "uSize", glowSize);
        WxV4(g_wxGlow, "uCol", r, g, b, std::min(0.5f, 0.35f * alpha * I * std::min(oG, 1.5f)));   // capped: an additive disc at full strength is a flat white blob
        glDrawArrays(GL_TRIANGLES, 0, 6);
        glEnable(GL_DEPTH_TEST);
    }
}

static void DrawVfxCoreLocked(const M4& vpm, V3 eye, V3 camR, V3 camU);
static void DrawVfxLocked(const M4& vpm) {
    V3 eye = g_vp.Eye(), camR, camU, camF;
    g_vp.CameraBasis(camR, camU, camF);
    DrawVfxCoreLocked(vpm, eye, camR, camU);
}

static void DrawVfxCoreLocked(const M4& vpm, V3 eye, V3 camR, V3 camU) {
    if (g_vfx.empty()) return;
    Viewport& vp = g_vp;
    InitWeatherProgramsLocked();
    if (!g_vfxProg) { g_vfxProg = Link(kVfxVS, kVfxFS); if (!g_vfxProg) return; }
    double now = SceneNow();
    g_vfxClockNow = now;
    float t = (float)std::fmod(now, 3600.0);
    glEnable(GL_BLEND);
    glEnable(GL_DEPTH_TEST);
    glDepthMask(GL_FALSE);
    for (auto it = g_vfx.begin(); it != g_vfx.end();) {
        Entity* self = vp.Find(it->first);
        if (!self) { it = g_vfx.erase(it); continue; }   // the object was deleted
        VfxState& v = it->second;
        ++it;
        if (self->hidden || !v.playing) continue;
        V3 C; float R, H, base;
        if (!VfxTargetLocked(v, self, C, R, H, base)) continue;
        // Dynamic trails: remember where the target has been (~1.5 s)
        if (v.hist.empty() || len(v.hist.back().first - C) > 0.02f || now - v.hist.back().second > 0.1)
            v.hist.push_back({C, now});
        while (v.hist.size() > 16 || (!v.hist.empty() && now - v.hist.front().second > 1.6)) v.hist.erase(v.hist.begin());
        // Strike: the latest strike, automatic (Rate / minute) or fired by hand
        float strikeAge = -1.0f;
        if (v.mode == 0 || v.mode == 4) {
            double last = v.manualStrike;
            if (v.rate > 0.01f) {
                double period = 60.0 / v.rate;
                last = std::max(last, std::floor(now / period) * period);
            }
            strikeAge = (float)(now - last);
        }
        // Strand: thrown by the Player slot - an object (from its centre) or the active camera (from the hand: a little right,
        // down and ahead of the eye) - flying for a time set by the distance and Speed, then hitting the target.
        // Strike comes down from the sky and hits at once.
        V3 src = C + v3(0, 30.0f, 0);
        float travel = 0.0f;
        bool channel = v.mode >= 1 && v.mode <= 3 && !v.source.empty();   // Surround / Dynamic / Statical + Player: the Player channels it into the target (Statical: its spot)
        bool summoned = v.mode == 0 && !v.source.empty();                  // Strike + Player: the Player calls it down from the sky
        if (v.mode == 4 || channel || summoned) {
            if (v.source == "@camera" || v.source.empty()) src = eye + camR * 0.35f - camU * 0.3f + norm(C - eye + v3(0, 1e-4f, 0)) * 0.6f;
            else {
                VfxState probe; probe.mode = 1; probe.target = v.source;
                V3 sc; float sr, sh, sb;
                if (VfxTargetLocked(probe, self, sc, sr, sh, sb)) src = sc + norm(C - sc + v3(0, 1e-4f, 0)) * sr;   // from its surface facing the target
            }
            if (v.kind != 1 && v.mode == 4) travel = std::clamp(len(C - src) / (30.0f * std::max(v.speed, 0.05f)), 0.12f, 1.5f);
            if (summoned) travel = v.kind == 1 ? 0.3f : 0.45f / std::max(v.speed, 0.05f);   // the burst skyward, then the impact
        }
        V3 throwEnd = summoned ? src + v3(0, 25.0f, 0) : C;
        if (v.kind == 1) {
            VfxLightningLocked(v, vpm, eye, camR, camU, C, R, H, base, now, strikeAge, src);
            glDepthMask(GL_FALSE);
            glEnable(GL_DEPTH_TEST);
        }
        p_glUseProgram(g_vfxProg);
        WxM(g_vfxProg, "uVP", vpm); WxV3(g_vfxProg, "uCam", eye); WxV3(g_vfxProg, "uCamR", camR); WxV3(g_vfxProg, "uCamU", camU);
        WxF(g_vfxProg, "uTime", t); WxF(g_vfxProg, "uSpeed", std::max(v.speed, 0.05f)); WxF(g_vfxProg, "uSize", std::max(v.size, 0.05f));
        WxF(g_vfxProg, "uIntensity", v.intensity); WxF(g_vfxProg, "uRadius", R); WxF(g_vfxProg, "uHeight", H); WxF(g_vfxProg, "uBase", base);
        WxF(g_vfxProg, "uAge", strikeAge); WxF(g_vfxProg, "uTravel", travel); WxV3(g_vfxProg, "uSrc", src); WxV3(g_vfxProg, "uThrowEnd", throwEnd);
        WxI(g_vfxProg, "uKind", v.kind); WxI(g_vfxProg, "uMode", v.mode);
        WxV3(g_vfxProg, "uCenter", C); WxV3(g_vfxProg, "uColor", v3(v.col[0], v.col[1], v.col[2]));
        WxV3(g_vfxProg, "uFwd", norm(XformPoint(EntityRot(*self), v3(0, 0, -1))));
        WxV3(g_vfxProg, "uWindV", WxGlobalWind(SceneNow()));
        WxI(g_vfxProg, "uChannel", 0);
        float hist[16 * 4] = {};
        int hn = (int)std::min<size_t>(v.hist.size(), 16);
        for (int i = 0; i < hn; ++i) {
            const auto& hp = v.hist[v.hist.size() - 1 - i];
            hist[i * 4] = hp.first.x; hist[i * 4 + 1] = hp.first.y; hist[i * 4 + 2] = hp.first.z;
            hist[i * 4 + 3] = (float)std::fmod(hp.second, 3600.0);
        }
        p_glUniform4fv(p_glGetUniformLocation(g_vfxProg, "uHist"), 16, hist);
        WxI(g_vfxProg, "uHistN", hn);
        p_glBindVertexArray(g_gl.bgVao);   // attribute-less draw
        float I = std::clamp(v.intensity, 0.0f, 3.0f);
        int count = (int)((v.kind == 2 ? 900 : v.kind == 3 ? 1100 : v.kind == 4 ? 520 : 220) * std::max(I, 0.25f));
        // the second layer (smoke / dust) blends normally, under the glowing first layer
        if (v.kind == 2 || v.kind == 4) {
            VfxBlend(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
            WxI(g_vfxProg, "uLayer", 1); WxI(g_vfxProg, "uAdd", 0);
            glDrawArrays(GL_TRIANGLES, 0, (v.kind == 2 ? count / 2 : count / 3) * 6);
        }
        bool additive = v.kind != 3;   // fire, sparks and wind light up; water is a solid liquid
        VfxBlend(additive ? GL_ONE : GL_SRC_ALPHA, additive ? GL_ONE : GL_ONE_MINUS_SRC_ALPHA);
        WxI(g_vfxProg, "uLayer", 0); WxI(g_vfxProg, "uAdd", additive ? 1 : 0);
        glDrawArrays(GL_TRIANGLES, 0, count * 6);
        if (channel && v.kind != 1) {   // the stream from the Player, drawn the same two ways (smoke / dust under, glow on top)
            int sc = (int)((v.kind == 3 ? 700 : 500) * std::max(I, 0.25f));
            WxI(g_vfxProg, "uChannel", 1);
            if (v.kind == 2 || v.kind == 4) {
                VfxBlend(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
                WxI(g_vfxProg, "uLayer", 1); WxI(g_vfxProg, "uAdd", 0);
                glDrawArrays(GL_TRIANGLES, 0, sc / 3 * 6);
            }
            VfxBlend(additive ? GL_ONE : GL_SRC_ALPHA, additive ? GL_ONE : GL_ONE_MINUS_SRC_ALPHA);
            WxI(g_vfxProg, "uLayer", 0); WxI(g_vfxProg, "uAdd", additive ? 1 : 0);
            glDrawArrays(GL_TRIANGLES, 0, sc * 6);
            WxI(g_vfxProg, "uChannel", 0);
        }
        // Strand + Surround Player: the thrower wears the power as a Surround aura (the camera player: around the hand),
        // flaring up just before each throw
        if (v.mode == 4 && v.aura) {
            VfxState pa = v;
            pa.mode = 1; pa.target = v.source.empty() ? "@camera" : v.source; pa.source.clear();
            V3 PC; float PR, PH, PB;
            if (VfxTargetLocked(pa, self, PC, PR, PH, PB)) {
                if (pa.target == "@camera") { PC = src; PR = 0.25f; PH = 0.45f; PB = src.y - 0.22f; }   // around the hand
                float flare = strikeAge >= 0.0f && strikeAge < 0.4f ? 1.0f + 1.5f * (1.0f - strikeAge / 0.4f) : 1.0f;
                pa.intensity = std::min(v.intensity * 0.7f * flare, 3.0f);
                if (v.kind == 1) {
                    VfxLightningLocked(pa, vpm, eye, camR, camU, PC, PR, PH, PB, now, -1.0f, PC);
                    glDepthMask(GL_FALSE);
                    glEnable(GL_DEPTH_TEST);
                }
                p_glUseProgram(g_vfxProg);
                WxI(g_vfxProg, "uMode", 1); WxI(g_vfxProg, "uChannel", 0);
                WxV3(g_vfxProg, "uCenter", PC); WxF(g_vfxProg, "uRadius", PR); WxF(g_vfxProg, "uHeight", PH); WxF(g_vfxProg, "uBase", PB);
                WxF(g_vfxProg, "uIntensity", pa.intensity); WxF(g_vfxProg, "uAge", -1.0f);
                int ac = count * 2 / 3;
                if (v.kind == 2 || v.kind == 4) {
                    VfxBlend(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
                    WxI(g_vfxProg, "uLayer", 1); WxI(g_vfxProg, "uAdd", 0);
                    glDrawArrays(GL_TRIANGLES, 0, ac / 3 * 6);
                }
                VfxBlend(additive ? GL_ONE : GL_SRC_ALPHA, additive ? GL_ONE : GL_ONE_MINUS_SRC_ALPHA);
                WxI(g_vfxProg, "uLayer", 0); WxI(g_vfxProg, "uAdd", additive ? 1 : 0);
                glDrawArrays(GL_TRIANGLES, 0, ac * 6);
                // back to this VFX's own settings for what follows
                WxI(g_vfxProg, "uMode", v.mode); WxV3(g_vfxProg, "uCenter", C); WxF(g_vfxProg, "uRadius", R); WxF(g_vfxProg, "uHeight", H);
                WxF(g_vfxProg, "uBase", base); WxF(g_vfxProg, "uIntensity", v.intensity); WxF(g_vfxProg, "uAge", strikeAge);
            }
        }
        // fire and a fresh strike light the scene around them a little: a soft glow sprite
        if (v.kind == 2 && g_wxGlow) {
            float fl = 0.85f + 0.15f * std::sin(t * 17.0f) * std::sin(t * 7.3f);
            bool oneShot = v.mode == 0 || v.mode == 4;
            float a = (oneShot ? (strikeAge >= travel ? std::max(0.0f, 1.0f - (strikeAge - travel) / 1.2f) : 0.0f) : 0.35f) * fl * std::min(I, 1.5f);
            if (a > 0.01f) {
                VfxBlend(GL_SRC_ALPHA, GL_ONE);
                p_glUseProgram(g_wxGlow);
                WxM(g_wxGlow, "uVP", vpm); WxV3(g_wxGlow, "uRight", camR); WxV3(g_wxGlow, "uUp", camU);
                WxV3(g_wxGlow, "uCenter", v.mode == 3 ? C + v3(0, 0.5f * v.size, 0) : C);
                WxF(g_wxGlow, "uSize", (v.mode == 3 ? 2.0f * v.size : R * 3.0f * v.size) * (oneShot ? 1.5f : 1.0f));
                WxV4(g_wxGlow, "uCol", v.col[0], v.col[1] * 0.8f, v.col[2] * 0.5f, std::min(1.0f, a * 0.4f));
                glDrawArrays(GL_TRIANGLES, 0, 6);
            }
        }
    }
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    glDepthMask(GL_TRUE);
    p_glUseProgram(g_gl.prog);
}

// ── F12 overlay ──
struct VfxRenderReq { bool want = false, ready = false; int w = 0, h = 0; V3 eye, r, u, f; float tanHalf = 0.4f, aspect = 1; std::vector<float> rgba; };
static VfxRenderReq g_vfxRender;

// RenderStart (both engines): draw the VFX for this render camera on the next frame (GL thread)
static void RequestVfxRenderLocked(V3 eye, V3 r, V3 u, V3 f, float tanHalf, float aspect, int w, int h) {
    g_vfxRender.ready = false;
    g_vfxRender.rgba.clear();
    bool any = false;
    for (auto& [id, v] : g_vfx) { Entity* e = g_vp.Find(id); if (e && !e->hidden && !e->renderHidden && v.playing) any = true; }
    g_vfxRender.want = any;
    g_vfxRender.w = w; g_vfxRender.h = h; g_vfxRender.eye = eye; g_vfxRender.r = r; g_vfxRender.u = u; g_vfxRender.f = f;
    g_vfxRender.tanHalf = tanHalf; g_vfxRender.aspect = aspect;
}

// The render camera as a GL view-projection: the tracer's ray through pixel (fx, fy) is f + r*fx*tanHalf*aspect + u*fy*tanHalf
// (r / u / f may be scaled and shifted for a render region), so clip = inverse([r*tanHalf*aspect, u*tanHalf, f]) * (p - eye).
static M4 VfxRenderVP(const VfxRenderReq& q) {
    V3 a = q.r * (q.tanHalf * q.aspect), b = q.u * q.tanHalf, c = q.f;
    float det = dot(a, cross(b, c));
    if (std::fabs(det) < 1e-12f) det = 1e-12f;
    V3 r0 = cross(b, c) * (1.0f / det), r1 = cross(c, a) * (1.0f / det), r2 = cross(a, b) * (1.0f / det);   // rows of the inverse
    const float n = 0.05f, F = 8000.0f, A = (F + n) / (F - n), Bz = -2.0f * F * n / (F - n);
    M4 m{};
    V3 rows[3] = {r0, r1, r2};
    for (int i = 0; i < 2; ++i) {
        m.m[0 * 4 + i] = rows[i].x; m.m[1 * 4 + i] = rows[i].y; m.m[2 * 4 + i] = rows[i].z; m.m[3 * 4 + i] = -dot(rows[i], q.eye);
    }
    m.m[0 * 4 + 2] = A * r2.x; m.m[1 * 4 + 2] = A * r2.y; m.m[2 * 4 + 2] = A * r2.z; m.m[3 * 4 + 2] = -A * dot(r2, q.eye) + Bz;
    m.m[0 * 4 + 3] = r2.x; m.m[1 * 4 + 3] = r2.y; m.m[2 * 4 + 3] = r2.z; m.m[3 * 4 + 3] = -dot(r2, q.eye);
    return m;
}

// Each frame (GL thread): a pending F12 request is drawn offscreen - the scene's depth first so objects hide the effects
// behind them, then the VFX - and read back for CompositeVfxRender.
static void VfxRenderTickLocked() {
    VfxRenderReq& q = g_vfxRender;
    if (!q.want || q.ready) return;
    q.want = false;
    int W = q.w, H = q.h;
    if (W <= 0 || H <= 0 || !p_glFramebufferTexture2D || !g_sky.depthProg) return;
    // needed on every platform: without it additive layers write coverage, which blacks out the render behind them
    if (!p_vfxBlendSep) p_vfxBlendSep = (PFN_VfxBlendSep)wglGetProcAddress("glBlendFuncSeparate");
    GLint prevFbo = 0, prevVp[4] = {0, 0, 0, 0};
    glGetIntegerv(GL_FRAMEBUFFER_BINDING_, &prevFbo);
    glGetIntegerv(GL_VIEWPORT, prevVp);
    GLuint col = 0, dep = 0, fbo = 0;
    glGenTextures(1, &col);
    glBindTexture(GL_TEXTURE_2D, col);
    glTexImage2D(GL_TEXTURE_2D, 0, 0x881A /*GL_RGBA16F*/, W, H, 0, GL_RGBA, GL_FLOAT, nullptr);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    glGenTextures(1, &dep);
    glBindTexture(GL_TEXTURE_2D, dep);
    glTexImage2D(GL_TEXTURE_2D, 0, GL_DEPTH_COMPONENT24_, W, H, 0, GL_DEPTH_COMPONENT, GL_FLOAT, nullptr);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_COMPARE_MODE, 0);
    p_glGenFramebuffers(1, &fbo);
    p_glBindFramebuffer(GL_FRAMEBUFFER, fbo);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, 0x8CE0 /*GL_COLOR_ATTACHMENT0*/, GL_TEXTURE_2D, col, 0);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, GL_DEPTH_ATTACHMENT, GL_TEXTURE_2D, dep, 0);
    if (p_glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE) {
        glViewport(0, 0, W, H);
        GLboolean wasMs = glIsEnabled(GL_MULTISAMPLE), wasCull = glIsEnabled(GL_CULL_FACE);
        glDisable(GL_MULTISAMPLE);
        glDisable(GL_CULL_FACE);
        glClearColor(0, 0, 0, 0);
        glDepthMask(GL_TRUE);
        glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT);
        M4 vpm = VfxRenderVP(q);
        // the traced objects' depth (and the ground plane at y = 0, as a big quad)
        glEnable(GL_DEPTH_TEST);
        glColorMask(GL_FALSE, GL_FALSE, GL_FALSE, GL_FALSE);
        glDisable(GL_BLEND);
        p_glUseProgram(g_sky.depthProg);
        for (auto& e : g_vp.entities) {
            if (e.hidden || e.renderHidden || !e.vao || e.gpuVerts <= 0 || e.emissive || e.isCamera || e.lightType != 0) continue;
            M4 mvp = Mul(vpm, e.Model());
            p_glUniformMatrix4fv(g_sky.dMVP, 1, GL_FALSE, mvp.m);
            p_glBindVertexArray(e.vao);
            glDrawArrays(GL_TRIANGLES, 0, e.gpuVerts);
        }
        if (g_gl.groundVao) {
            p_glUniformMatrix4fv(g_sky.dMVP, 1, GL_FALSE, vpm.m);
            p_glBindVertexArray(g_gl.groundVao);
            glDrawArrays(GL_TRIANGLES, 0, 6);
        }
        glColorMask(GL_TRUE, GL_TRUE, GL_TRUE, GL_TRUE);
        V3 rN = norm(q.r), uN = norm(q.u);
        g_vfxOverlay = true;
        DrawVfxCoreLocked(vpm, q.eye, rN, uN);
        g_vfxOverlay = false;
        q.rgba.assign((size_t)W * H * 4, 0.0f);
        std::vector<float> tmp((size_t)W * H * 4);
        glReadPixels(0, 0, W, H, GL_RGBA, GL_FLOAT, tmp.data());
        for (int y = 0; y < H; ++y)   // GL rows bottom-up -> image rows top-down
            std::memcpy(&q.rgba[(size_t)y * W * 4], &tmp[(size_t)(H - 1 - y) * W * 4], (size_t)W * 4 * sizeof(float));
        q.ready = true;
        if (wasMs) glEnable(GL_MULTISAMPLE);
        if (wasCull) glEnable(GL_CULL_FACE);
    }
    p_glBindFramebuffer(GL_FRAMEBUFFER, (GLuint)prevFbo);
    p_glDeleteFramebuffers(1, &fbo);
    glDeleteTextures(1, &col);
    glDeleteTextures(1, &dep);
    glViewport(prevVp[0], prevVp[1], prevVp[2], prevVp[3]);
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
}

// RenderResult (both engines): lay the VFX over the tonemapped image - out = image * (1 - coverage) + vfx light
static void CompositeVfxRender(unsigned char* rgba, int w, int h) {
    std::lock_guard<std::mutex> lock(g_mutex);
    const VfxRenderReq& q = g_vfxRender;
    if (!q.ready || q.w != w || q.h != h || q.rgba.size() != (size_t)w * h * 4) return;
    for (size_t i = 0, n = (size_t)w * h; i < n; ++i) {
        const float* s = &q.rgba[i * 4];
        float cov = std::clamp(s[3], 0.0f, 1.0f);
        if (cov <= 0.0f && s[0] <= 0.0f && s[1] <= 0.0f && s[2] <= 0.0f) continue;
        for (int k = 0; k < 3; ++k) {
            float v = rgba[i * 4 + k] / 255.0f * (1.0f - cov) + std::max(s[k], 0.0f);
            rgba[i * 4 + k] = (unsigned char)std::lround(std::clamp(v, 0.0f, 1.0f) * 255.0f);
        }
    }
}

extern "C" {

// Creates / updates a VFX object: kind 1 Lightning 2 Fire 3 Water 4 Wind; mode 0 Strike 1 Surround 2 Dynamic 3 Statical 4 Strand;
// target / source (Strand's Player) = an entity id, "@camera" (the player's view) or "" (none).
__declspec(dllexport) void Aetheris_Viewport_SetVfx(const char* id, int kind, int mode, const char* target, float r, float g, float b,
                                                    float intensity, float size, float speed, float rate, int playing, const char* source, int aura,
                                                    float innerGlow, float outerGlow) {
    std::lock_guard<std::mutex> lock(g_mutex);
    InitSceneLocked();
    if (!id || !*id) return;
    Entity* e = g_vp.Find(id);
    if (!e) {
        Entity n;
        n.id = id;
        n.pos = v3(0, 1, 0);
        std::vector<float> vv; std::vector<int> f;
        AppendSphere(vv, f, 0.15f, 10);
        n.SetMesh(vv.data(), (int)vv.size() / 3, f.data(), (int)f.size() / 3);
        g_vp.entities.push_back(n);
        e = &g_vp.entities.back();
    }
    auto fin = [](float x, float lo, float hi, float def) { return std::isfinite(x) ? std::clamp(x, lo, hi) : def; };
    e->emissive = true;
    e->vfxKind = std::clamp(kind, 1, 4);
    VfxState& v = g_vfx[id];
    v.kind = e->vfxKind;
    v.mode = std::clamp(mode, 0, 4);
    v.target = target ? target : "";
    v.source = source ? source : "";
    v.aura = aura != 0;
    v.col[0] = fin(r, 0, 1, 1); v.col[1] = fin(g, 0, 1, 1); v.col[2] = fin(b, 0, 1, 1);
    v.intensity = fin(intensity, 0, 3, 1); v.size = fin(size, 0.05f, 10, 1); v.speed = fin(speed, 0.05f, 6, 1); v.rate = fin(rate, 0, 240, 12);
    v.innerGlow = fin(innerGlow, 0, 3, 1); v.outerGlow = fin(outerGlow, 0, 3, 1);
    v.playing = playing != 0;
    float bright = std::max({v.col[0], v.col[1], v.col[2], 0.001f});
    e->color[0] = v.col[0] / bright; e->color[1] = v.col[1] / bright; e->color[2] = v.col[2] / bright;
}

// Fires a VFX object's Strike now (Strike Now in the editor, vfx_strike(name) in scripts).
__declspec(dllexport) void Aetheris_Viewport_VfxStrike(const char* id) {
    std::lock_guard<std::mutex> lock(g_mutex);
    auto it = g_vfx.find(id ? id : "");
    if (it == g_vfx.end()) return;
    it->second.manualStrike = g_vfxClockNow;
}

}  // extern "C"
