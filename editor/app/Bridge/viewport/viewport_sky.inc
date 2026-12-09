// Realistic sky for Shaded mode - included by hengine_viewport.cpp before InitGL.
//
//  * Atmosphere: single scattering through a planet-sized atmosphere (Rayleigh + Mie + ozone absorption),
//    evaluated per pixel for the sky. The same model runs on the CPU once per sun change to get the sun's
//    colour at the ground, the sky's ambient light, the horizon (fog) colour and the exposure.
//  * Clouds: a raymarched 1.5-4.5 km layer shaped by a baked, tiling 128^3 Perlin-Worley noise volume (baked
//    on a worker thread; the sky shows without clouds until it's ready), lit by the sun with cone-sampled
//    self shadowing, multiple-scattering octaves, a two-lobe phase (silver linings) and sky ambient.
//  * Temporal accumulation: each frame marches the clouds with a new jitter and blends into the previous
//    result, reprojected by view direction (the sky is at infinity, so that's exact enough). Converges to
//    smooth, grain-free clouds with a modest number of steps per frame, like Unreal's volumetric clouds.
//  * Sun shadows: one orthographic shadow map around the camera target, sampled with hardware PCF.
// Sky + clouds render at half resolution and are stretched behind the scene.
// All distances in the atmosphere code are kilometres (float precision near the planet's surface).

#include <atomic>
#include <thread>

#define GL_TEXTURE_3D 0x806F
#define GL_TEXTURE0 0x84C0
#define GL_TEXTURE1 0x84C1
#define GL_TEXTURE2 0x84C2
#define GL_TEXTURE_WRAP_R 0x8072
#define GL_CLAMP_TO_EDGE 0x812F
#define GL_TEXTURE_COMPARE_MODE 0x884C
#define GL_TEXTURE_COMPARE_FUNC 0x884D
#define GL_COMPARE_REF_TO_TEXTURE 0x884E
#define GL_RG 0x8227
#define GL_RG8 0x822B
#define GL_RGBA16F 0x881A
#define GL_HALF_FLOAT 0x140B
#define GL_DEPTH_COMPONENT24_ 0x81A6

extern bool GetTornadoSkyLocked(V3 eye, float* outCenterReach, float* outAnimPower);
extern bool GetTornadoLocked(float* out);

static const char* kFullVS = R"(#version 330 core
out vec2 vUV;
void main() { vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2) * 2.0 - 1.0; vUV = p * 0.5 + 0.5; gl_Position = vec4(p, 0.999, 1.0); })";
// The accumulated sky is stored in HDR; the composite tonemaps it (same curve as the scene).
static const char* kCompHead = "#version 330 core\nin vec2 vUV; uniform sampler2D uTex; out vec4 o;\n";
static const char* kCompMain = R"(
void main() { o = vec4(hzOut(texture(uTex, vUV).rgb), 1.0); })";
static const char* kDepthFS = R"(#version 330 core
void main() {})";

static const char* kSkyHead = "#version 330 core\nin vec2 vUV; out vec4 o;\n"
"uniform vec3 uCamR; uniform vec3 uCamU; uniform vec3 uCamF; uniform float uTanHalf; uniform float uAspect;\n"
"uniform vec3 uPrevR; uniform vec3 uPrevU; uniform vec3 uPrevF; uniform float uPrevTan; uniform float uPrevAspect;\n"
"uniform sampler2D uPrev; uniform float uHistory; uniform float uFrame; uniform float uAnim;\n"
"uniform float uEyeAlt; uniform float uE; uniform float uTime; uniform float uCoverage; uniform float uCloudDen; uniform float uCloudBottom; uniform float uCloudTop;\n"
"uniform sampler3D uNoise; uniform vec3 uGroundAlb; uniform float uNight; uniform float uSkyGain;\n"
"uniform float uMoonOn; uniform float uMoonSize; uniform float uMoonGlow; uniform float uStars; uniform float uMoonPhase; uniform vec3 uMoonCol;\n"
"uniform float uStormOn; uniform float uStormR; uniform float uStormEye; uniform float uStormSpin; uniform float uStormDark; uniform vec2 uStormC;\n"
"uniform vec4 uTornado; uniform vec4 uTornadoAnim;\n";
static const char* kSkyMain1 = R"(
const float Re = 6360.0, Ra = 6460.0;
const vec3 BR = vec3(5.802e-3, 13.558e-3, 33.1e-3);   // Rayleigh scattering, 1/km
const float BM = 3.996e-3, BMX = 4.40e-3;             // Mie scattering / extinction, 1/km
const vec3 BO = vec3(0.650e-3, 1.881e-3, 0.085e-3);   // ozone absorption, 1/km
const float PI = 3.14159265;
#define CB uCloudBottom
#define CT uCloudTop

vec2 raySphere(vec3 ro, vec3 rd, float r) {
    float b = dot(ro, rd), c = dot(ro, ro) - r * r, d = b * b - c;
    if (d < 0.0) return vec2(1e9, -1e9);
    d = sqrt(d);
    return vec2(-b - d, -b + d);
}
vec3 extinction(float h) { return BR * exp(-h / 8.0) + vec3(BMX * exp(-h / 1.2)) + BO * max(0.0, 1.0 - abs(h - 25.0) / 15.0); }
vec3 sunTransmittance(vec3 p, vec3 s) {
    if (raySphere(p, s, Re).x > 0.0) return vec3(0.0);   // behind the planet
    float L = raySphere(p, s, Ra).y, dt = L / 6.0;
    vec3 od = vec3(0.0);
    for (int i = 0; i < 6; i++) { vec3 q = p + s * (dt * (float(i) + 0.5)); od += extinction(length(q) - Re); }
    return exp(-od * dt);
}
float hg(float mu, float g) { float g2 = g * g; return (1.0 - g2) / (4.0 * PI * pow(1.0 + g2 - 2.0 * g * mu, 1.5)); }

// in-scattered light along the view ray up to maxT km (per unit sun illuminance)
vec3 atmosphere(vec3 ro, vec3 rd, vec3 trueRd, vec3 s, float maxT, out vec3 Tview) {
    float L = min(raySphere(ro, rd, Ra).y, maxT);
    float mu = dot(trueRd, s), pr = 3.0 / (16.0 * PI) * (1.0 + mu * mu), pm = hg(mu, 0.8);
    vec3 T = vec3(1.0), acc = vec3(0.0);
    float tPrev = 0.0;
    for (int i = 0; i < 16; i++) {
        float f = (float(i) + 1.0) / 16.0, t1 = L * f * f;   // denser samples near the viewer
        float dt = t1 - tPrev, tm = tPrev + dt * 0.5; tPrev = t1;
        vec3 q = ro + rd * tm;
        float h = max(length(q) - Re, 0.0);
        vec3 e = extinction(h);
        vec3 scat = BR * exp(-h / 8.0) * pr + vec3(BM * exp(-h / 1.2) * pm);
        vec3 stepT = exp(-e * dt);
        acc += T * sunTransmittance(q, s) * scat * (1.0 - stepT) / max(e, vec3(1e-7));
        T *= stepT;
    }
    Tview = T;
    return acc;
}

float remap(float v, float a, float b, float c, float d) { return c + (v - a) / (b - a) * (d - c); }

// The Storm object: 0..1 how much of the storm's cloud mass is at q (km): spiral arms turning around uStormC, thinning out past
// uStormR; stormEye is 1 inside the clear eye
float stormMask(vec3 q) {
    if (uStormOn < 0.5) return 0.0;
    vec2 d = q.xz - uStormC;
    float r = length(d), rr = r / uStormR;
    if (rr > 1.5) return 0.0;
    float arms = 0.5 + 0.5 * cos(3.0 * atan(d.y, d.x) + 9.0 * log(1.0 + rr * 2.5) - uTime * uStormSpin * 0.35);
    float body = smoothstep(1.3, 0.1, rr);
    return body * mix(0.65, 1.0, arms);
}
float stormEye(vec3 q) {
    if (uStormOn < 0.5 || uStormEye < 0.01) return 0.0;
    return 1.0 - smoothstep(uStormEye * 0.6, uStormEye * 1.2, length(q.xz - uStormC));
}

// density at q (km, planet-centred); lod = true skips the detail erosion (light samples)
float cloudDensity(vec3 q, float h, bool lod) {
    float hn = (h - CB) / (CT - CB);
    if (hn <= 0.0 || hn >= 1.0) return 0.0;
    vec3 p = q - vec3(0.0, Re, 0.0) + vec3(uTime * 0.010, 0.0, uTime * 0.004);   // wind ~10 m/s

    // Tornado cyclonic vortex: physically swirl the 3D noise coordinates around the tornado axis
    if (uTornadoAnim.w > 0.5) {
        vec2 td = p.xz - uTornado.xz;
        float tr = length(td);
        if (tr < uTornado.y) {
            float tinfl = 1.0 - smoothstep(0.0, uTornado.y, tr);
            float rotAngle = (tinfl * tinfl * 7.5 + tinfl * 2.8) + uTornadoAnim.x * (1.2 + 2.0 * tinfl);
            float cr = cos(rotAngle), sr = sin(rotAngle);
            vec2 swirled = vec2(td.x * cr - td.y * sr, td.x * sr + td.y * cr);
            p.xz = uTornado.xz + mix(td, swirled, tinfl * 0.95);
        }
    }

    vec3 uvw = p * vec3(0.09, 0.2, 0.09);                                         // ~11 km tiles: cells ~1-2 km
    float n = texture(uNoise, uvw).r;
    // weather: large-scale variation of the coverage (clusters and clear patches)
    float weather = smoothstep(0.3, 0.75, texture(uNoise, vec3(uvw.x, 0.5, uvw.z) * 0.11 + vec3(0.37, 0.0, 0.71)).r);
    float cov = clamp(uCoverage * mix(0.35, 1.25, weather), 0.0, 1.0);
    float sm = stormMask(q);   // the Storm object: its spiral fills the sky with cloud, its eye clears it
    cov = clamp(mix(cov, 1.0, sm * 0.95) * (1.0 - stormEye(q)), 0.0, 1.0);

    float tDist = length(q.xz - uTornado.xz);
    float tInfl = 0.0;
    if (uTornadoAnim.w > 0.5 && tDist < uTornado.y) {
        tInfl = (1.0 - smoothstep(0.0, uTornado.y, tDist)) * clamp(uTornadoAnim.y, 0.0, 1.0);
        // Tornado mesocyclone creates a dense cloud shield above it:
        cov = clamp(mix(cov, 1.0, tInfl * 0.96), 0.0, 1.0);
    }

    // taller domes in the middle of a cell: the cell strength decides how high the cloud reaches
    float cell = clamp(remap(n, 1.0 - cov, 1.0, 0.0, 1.0), 0.0, 1.0);
    float top = mix(0.25, 1.0, cell);
    top = mix(top, 1.0, sm * 0.8);   // storm clouds tower
    if (tInfl > 0.0) top = mix(top, 1.0, tInfl * 0.88); // supercell cloud towers high

    float prof = smoothstep(0.0, 0.06, hn) * (1.0 - smoothstep(top * 0.55, top, hn));
    
    if (tInfl > 0.0) {
        // Logarithmic spiral arms in the cloud density for visible rotating bands:
        vec2 d = q.xz - uTornado.xz;
        float normD = tDist / uTornado.y;
        float spiral = 0.5 + 0.5 * cos(3.0 * atan(d.y, d.x) + 7.5 * log(1.0 + normD * 3.5) - uTornadoAnim.x * 2.8);
        
        // Wall cloud / funnel collar dip: dense cloud down to cloud base hn = 0.0
        float wallBase = tInfl * (1.0 - smoothstep(top * 0.7, top, hn));
        prof = max(prof, wallBase);
        cell = max(cell, tInfl * mix(0.75, 1.0, spiral));
    }

    float base = clamp(remap(cell * prof, 0.05, 1.0, 0.0, 1.0), 0.0, 1.0);
    if (lod || base <= 0.0) return base;
    float det = texture(uNoise, uvw * 5.1 - vec3(uTime * 0.003, 0.0, 0.0)).g;
    det = mix(det, 1.0 - det, clamp(hn * 4.0, 0.0, 1.0));   // wispy bottoms, billowy tops
    return clamp(remap(base, det * 0.35, 1.0, 0.0, 1.0), 0.0, 1.0);
}

float ign(vec2 px) { return fract(52.9829189 * fract(dot(px, vec2(0.06711056, 0.00583715)))); }
)";
static const char* kSkyMain2 = R"(

// Night (Sun Light intensity 0): a dark blue gradient with stars, a faint Milky Way and a moon, in the same radiance units as the
// rest (the exposure is fixed high). s = the below-horizon sun; the moon rides the opposite side of the sky.
float nHash(vec3 p) { return fract(sin(dot(p, vec3(12.9898, 78.233, 37.719))) * 43758.5453); }
float nNoise(vec3 p) {
    vec3 i = floor(p), f = fract(p); f = f * f * (3.0 - 2.0 * f);
    return mix(mix(mix(nHash(i), nHash(i + vec3(1,0,0)), f.x), mix(nHash(i + vec3(0,1,0)), nHash(i + vec3(1,1,0)), f.x), f.y),
               mix(mix(nHash(i + vec3(0,0,1)), nHash(i + vec3(1,0,1)), f.x), mix(nHash(i + vec3(0,1,1)), nHash(i + vec3(1,1,1)), f.x), f.y), f.z);
}
vec3 nightSky(vec3 rd, vec3 s) {
    float t = 1.0 - exp(-3.0 * max(rd.y, 0.0));
    vec3 c = mix(vec3(0.00040, 0.00050, 0.00070), vec3(0.00004, 0.00005, 0.00012), t) * step(0.0001, uStars + uMoonOn);   // no moon, no stars: black
    float up = smoothstep(-0.02, 0.04, rd.y);
    // the Milky Way: a hazy band across the sky, broken up by dark dust
    vec3 mwN = normalize(vec3(0.35, 0.75, 0.55));
    float band = exp(-pow(dot(rd, mwN) * 5.0, 2.0));
    float dust = nNoise(rd * 9.0) * 0.6 + nNoise(rd * 23.0) * 0.4;
    c += vec3(0.00035, 0.00042, 0.00065) * band * smoothstep(0.3, 0.85, dust) * up;
    // stars: many faint ones, fewer bright ones, with a little colour
    for (int L = 0; L < 3; L++) {
        float grid = L == 0 ? 420.0 : (L == 1 ? 210.0 : 95.0);
        float thr0 = L == 0 ? 0.992 : (L == 1 ? 0.996 : 0.9993);
        float thr = 1.0 - (1.0 - thr0) * uStars;   // the Moon object's Stars
        float amp = L == 0 ? 0.010 : (L == 1 ? 0.025 : 0.06);
        vec3 p = rd * grid + float(L) * 17.3, ip = floor(p), f = fract(p);
        float h = nHash(ip);
        if (h > thr) {
            vec3 j = vec3(fract(h * 91.7), fract(h * 53.3), fract(h * 17.9));
            float d = length(f - (0.25 + 0.5 * j));
            float mag = (h - thr) / (1.0 - thr);
            vec3 tint = mix(vec3(0.8, 0.88, 1.0), vec3(1.0, 0.88, 0.7), fract(h * 7.1));
            c += tint * amp * (0.35 + mag) * smoothstep(0.22, 0.0, d) * up;
        }
    }
    // the moon: a lit disk with soft maria, a phase and a wide glow
    vec3 md = normalize(s);   // s = the moon's direction (the light that shines at night)
    float cm = dot(rd, md);
    if (cm > 0.0 && uMoonOn > 0.5) {
        c += uMoonCol * 0.0011 * uMoonGlow * exp(-(1.0 - cm) * 700.0 / max(uMoonSize, 0.2)) * up;   // a soft glow around the moon
        float MR = 0.013 * uMoonSize;                                         // angular radius (a little larger than life)
        vec3 mr = normalize(cross(md, vec3(0.0, 1.0, 0.0))), mu2 = cross(mr, md);
        vec2 q = vec2(dot(rd, mr), dot(rd, mu2)) / MR;
        float r2 = dot(q, q);
        if (r2 < 1.0) {
            vec3 n = vec3(q, sqrt(1.0 - r2));
            float lit = smoothstep(0.0, 0.22, dot(n, normalize(vec3(sin(uMoonPhase) * 0.97, sin(uMoonPhase) * 0.22, cos(uMoonPhase)))));   // the phase: where the sun is relative to the moon
            float maria = smoothstep(0.35, 0.65, nNoise(vec3(q * 2.6, 3.0)) * 0.65 + nNoise(vec3(q * 7.0, 9.0)) * 0.35);
            float alb = mix(1.0, 0.62, maria);
            float edge = smoothstep(1.0, 0.94, r2);
            c = mix(c, mix(vec3(1.0), uMoonCol, 0.4) * 0.06 * alb * (0.012 + lit), edge);
        }
    }
    return c;
}

// hzOut's curve (exposure applied, no bloom / dither) and its inverse: the ground below is defined by the colours it should show on screen
vec3 toneFwd(vec3 x) {
    x = clamp((x * (2.51 * x + vec3(0.03))) / (x * (2.43 * x + vec3(0.59)) + vec3(0.14)), vec3(0.0), vec3(1.0));
    x = x * x * (vec3(3.0) - 2.0 * x) * 0.15 + x * 0.85;
    return pow(x, vec3(1.0 / 2.2));
}
vec3 toneInv(vec3 d) {
    vec3 lo = vec3(0.0), hi = vec3(8.0);
    for (int i = 0; i < 14; i++) {
        vec3 m = 0.5 * (lo + hi);
        vec3 up = step(toneFwd(m), d);   // 1 where the curve is still below the wanted colour
        lo = mix(lo, m, up); hi = mix(m, hi, up);
    }
    return 0.5 * (lo + hi);
}

vec3 gCL = vec3(0.0); float gCT = 1.0;   // the clouds' own light and transmittance (the night sky reuses them)
vec3 skyColor(vec3 rd, vec3 s) {
    gCL = vec3(0.0); gCT = 1.0;
    vec3 ro = vec3(0.0, Re + uEyeAlt, 0.0);
    float mu = dot(rd, s);

    // Below the horizon, like Blender 5's Realistic Sky: a soft blue-grey gradient from a light haze under the horizon line down into a deep
    // blue-grey. The colours are Blender's own display values (fitted to a render: c = A + (233 - A) * exp(-depression / 7.25 deg), A = 53 66 82),
    // run through the inverse of this viewport's display curve, so the band looks the same at any sun height or exposure.
    if (rd.y < 0.0) {
        float th = degrees(asin(clamp(-rd.y, 0.0, 1.0)));   // degrees below the horizon
        vec3 A = vec3(53.5, 66.3, 82.3);
        vec3 disp = (A + (vec3(233.0) - A) * exp(-th / 7.25)) / 255.0;
        vec3 groundHdr = toneInv(disp) / max(uExposure, 1e-4);
        vec3 Tv;
        vec3 atLine = atmosphere(ro, normalize(vec3(rd.x, 0.0008, rd.z)), normalize(vec3(rd.x, 0.0008, rd.z)), s, 1e9, Tv) * uE * uSkyGain;   // the sky's own colour at the line
        return mix(atLine, groundHdr, smoothstep(0.0, 0.5, th));   // the first half degree blends in from the sky side
    }

    // the stretch of the ray inside the cloud shell
    vec2 sB = raySphere(ro, rd, Re + CB), sT = raySphere(ro, rd, Re + CT);
    float t0 = sB.y, t1 = min(sT.y, t0 + 80.0);

    // clouds
    float Tc = 1.0, tFirst = -1.0;
    vec3 cc = vec3(0.0);
    if ((uCoverage > 0.001 || uStormOn > 0.5 || uTornadoAnim.w > 0.5) && t1 > t0) {
        const int CS = 72;   // more steps: the animated sky keeps less history, so each frame must be cleaner
        float dt = (t1 - t0) / float(CS);
        float jitter = fract(ign(gl_FragCoord.xy) + uFrame * 0.6180339);
        float ph1 = hg(mu, 0.8), ph2 = hg(mu, -0.2);
        vec3 sunAt = sunTransmittance(vec3(0.0, Re + 3.0, 0.0), s) * uE;   // sunlight at cloud height
        vec3 ambTop = uSkyUp * 1.6, ambBot = uSkyUp * 0.6 + uSkyDown * 0.8;
        const float SIG = 60.0;   // extinction per km at density 1
        for (int i = 0; i < CS; i++) {
            float t = t0 + dt * (float(i) + jitter);
            vec3 q = ro + rd * t;
            float h = length(q) - Re;
            float d = cloudDensity(q, h, false) * uCloudDen;
            if (d < 0.002) continue;
            if (tFirst < 0.0) tFirst = t;
            // self shadowing: 6 samples toward the sun with growing steps (~2.5 km)
            float od = 0.0, stepL = 0.06;
            vec3 lq = q;
            for (int j = 0; j < 6; j++) {
                lq += s * stepL;
                od += cloudDensity(lq, length(lq) - Re, j > 2) * stepL;
                stepL *= 1.6;
            }
            od *= uCloudDen * SIG * 0.35;   // light path: forward scattering keeps it brighter than the view path
            // multiple scattering approximated by octaves of weaker extinction and flatter phase
            float ms = 0.0, a = 1.0, b = 1.0, c = 1.0;
            for (int k = 0; k < 3; k++) {
                ms += a * exp(-od * b) * mix(ph2, ph1, 0.7 * c);
                a *= 0.5; b *= 0.25; c *= 0.5;
            }
            float powder = 1.0 - exp(-d * SIG * 0.12);
            float hn = clamp((h - CB) / (CT - CB), 0.0, 1.0);
            vec3 S = sunAt * ms * mix(0.5, 1.0, powder) * 4.0 * PI * 0.4 + mix(ambBot, ambTop, hn);
            S *= 1.0 - clamp(stormMask(q) * 0.7 * uStormDark, 0.0, 0.93);   // storm clouds are dark
            if (uTornadoAnim.w > 0.5) {
                float td = length(q.xz - uTornado.xz);
                if (td < uTornado.y) {
                    float tinfl = 1.0 - smoothstep(0.0, uTornado.y, td);
                    S *= 1.0 - clamp(tinfl * 0.85 * uTornadoAnim.z, 0.0, 0.92);
                }
            }
            float st = exp(-d * SIG * dt);
            cc += Tc * S * (1.0 - st);
            Tc *= st;
            if (Tc < 0.01) break;
        }
    }
    gCL = cc; gCT = Tc;
    // Atmosphere in front of the clouds, and behind them (seen through gaps)
    vec3 Tv, Tn;
    vec3 far = atmosphere(ro, rd, rd, s, 1e9, Tv) * uE;
    float disk = smoothstep(0.99994, 0.99997, mu);   // ~0.5 degree sun (in true sun direction)
    float corona = pow(max(mu, 0.0), 380.0) * 16.0 + pow(max(mu, 0.0), 40.0) * 2.8 + pow(max(mu, 0.0), 6.0) * 0.35;
    far += uE * Tv * (vec3(disk * 800.0) + uSunCol * corona);
    far *= uSkyGain;   // the Realistic Sky look: brighter and paler than the scene's lighting (see kSkyLookGain)

    if (tFirst < 0.0 || Tc >= 0.999) return far;
    vec3 near = atmosphere(ro, rd, rd, s, tFirst, Tn) * uE * uSkyGain;
    // clouds sit behind 'near' (haze grows with distance) and hide part of 'far'
    float edgeGlow = pow(max(mu, 0.0), 12.0) * smoothstep(0.02, 0.95, Tc) * (1.0 - Tc) * 1.8;
    vec3 crepuscular = uSunCol * edgeGlow * uE;
    return near + Tn * cc + far * Tc + crepuscular;
}

void main() {
    vec2 nd = vUV * 2.0 - 1.0;
    vec3 rd = normalize(uCamF + uCamR * (nd.x * uTanHalf * uAspect) + uCamU * (nd.y * uTanHalf));
    vec3 col = skyColor(rd, uSunDir);
    // night: the stars and the moon sit behind the Sky Atmosphere's clouds, which are lit faintly by the moon and hide what is behind them
    if (uNight > 0.5) col = nightSky(rd, uSunDir) * gCT + gCL * vec3(0.75, 0.85, 1.0);
    // temporal accumulation: find this direction in last frame's image across all 360 degrees
    float h = 0.0;
    float z = dot(rd, uPrevF);
    if (uHistory > 0.0 && z > 1e-3 && rd.y > -0.01) {
        vec2 pu = vec2(dot(rd, uPrevR) / (z * uPrevTan * uPrevAspect), dot(rd, uPrevU) / (z * uPrevTan)) * 0.5 + 0.5;
        if (all(greaterThan(pu, vec2(0.002))) && all(lessThan(pu, vec2(0.998)))) {
            vec3 prev = texture(uPrev, pu).rgb;
            if (uAnim > 0.5) {   // moving clouds: the per-frame grain is hidden by a small blur of the history
                vec2 tx = 0.75 / vec2(textureSize(uPrev, 0));
                vec3 bl = (texture(uPrev, pu + vec2(tx.x, tx.y)).rgb + texture(uPrev, pu + vec2(-tx.x, tx.y)).rgb
                         + texture(uPrev, pu + vec2(tx.x, -tx.y)).rgb + texture(uPrev, pu + vec2(-tx.x, -tx.y)).rgb) * 0.25;
                prev = mix(prev, bl, 0.7);
            }
            // clamp against extreme history (sun moved, disocclusions) by relative difference
            float dl = abs(dot(prev - col, vec3(0.3, 0.6, 0.1))) / (dot(col, vec3(0.3, 0.6, 0.1)) + 1e-3);
            h = uHistory * (1.0 - smoothstep(1.5, 4.0, dl));
            col = mix(col, prev, h);
        }
    }
    o = vec4(col, 1.0);
})";

struct SkyGL {
    bool ok = false;
    GLuint skyProg = 0, compProg = 0, depthProg = 0;
    GLuint noiseTex = 0, shadowTex = 0, shadowFbo = 0;
    GLuint skyTex[2] = {0, 0}, skyFbo[2] = {0, 0};
    int cur = 0;            // skyTex[cur] holds this frame's sky
    GLuint skyTexCur = 0;   // = skyTex[cur], what the composite draws
    int skyW = 0, skyH = 0;
    GLint dMVP = -1;
    bool noiseReady = false;
    // camera + sun of the previous sky frame (history reprojection / invalidation)
    bool hasPrev = false;
    V3 pr, pu, pf, psun;
    int pmoon = -1, pstorm = -1;
    float ptan = 1, paspect = 1, pcov = -1, pden = -1, palt = -1, pheight = -1;
    unsigned frame = 0;
    static const int kShadow = 4096;
};
static SkyGL g_sky;

// ── baked cloud noise: RG8 128^3, tiling. R = Perlin-Worley (shape), G = Worley fbm (detail) ────────
static float SkyHash(int x, int y, int z, uint32_t seed) {
    uint32_t h = (uint32_t)x * 374761393u + (uint32_t)y * 668265263u + (uint32_t)z * 2246822519u + seed * 3266489917u;
    h = (h ^ (h >> 13)) * 1274126177u;
    h ^= h >> 16;
    return (h & 0xFFFFFF) / 16777215.0f;
}
static int Wrap(int i, int p) { return ((i % p) + p) % p; }
// tiling gradient (Perlin) noise, period P cells, returns ~0..1
static float PerlinT(float x, float y, float z, int P, uint32_t seed) {
    int xi = (int)std::floor(x), yi = (int)std::floor(y), zi = (int)std::floor(z);
    float fx = x - xi, fy = y - yi, fz = z - zi;
    auto sm = [](float t) { return t * t * t * (t * (t * 6 - 15) + 10); };
    auto G = [&](int a, int b, int c) {
        int wx = Wrap(xi + a, P), wy = Wrap(yi + b, P), wz = Wrap(zi + c, P);
        float gx = SkyHash(wx, wy, wz, seed) * 2 - 1, gy = SkyHash(wx, wy, wz, seed + 1) * 2 - 1, gz = SkyHash(wx, wy, wz, seed + 2) * 2 - 1;
        float l = std::sqrt(gx * gx + gy * gy + gz * gz) + 1e-6f;
        return (gx * (fx - a) + gy * (fy - b) + gz * (fz - c)) / l;
    };
    auto L = [](float a, float b, float t) { return a + (b - a) * t; };
    float u = sm(fx), v = sm(fy), w = sm(fz);
    float n = L(L(L(G(0, 0, 0), G(1, 0, 0), u), L(G(0, 1, 0), G(1, 1, 0), u), v),
                L(L(G(0, 0, 1), G(1, 0, 1), u), L(G(0, 1, 1), G(1, 1, 1), u), v), w);
    return n * 0.8f + 0.5f;
}
static float WorleyT(float x, float y, float z, int P, uint32_t seed) {
    int xi = (int)std::floor(x), yi = (int)std::floor(y), zi = (int)std::floor(z);
    float best = 9;
    for (int a = -1; a <= 1; ++a)
        for (int b = -1; b <= 1; ++b)
            for (int c = -1; c <= 1; ++c) {
                int cx = xi + a, cy = yi + b, cz = zi + c;
                int wx = Wrap(cx, P), wy = Wrap(cy, P), wz = Wrap(cz, P);
                float px = cx + SkyHash(wx, wy, wz, seed), py = cy + SkyHash(wx, wy, wz, seed + 1), pz = cz + SkyHash(wx, wy, wz, seed + 2);
                float d = (px - x) * (px - x) + (py - y) * (py - y) + (pz - z) * (pz - z);
                best = std::min(best, d);
            }
    return std::min(1.0f, std::sqrt(best));
}
static const int kNoiseN = 128;
static std::vector<uint8_t> g_noiseData;
static std::atomic<bool> g_noiseBaked{false};
static std::atomic<bool> g_noiseStarted{false};
static void BakeCloudNoise() {
    const int N = kNoiseN;
    std::vector<uint8_t> out((size_t)N * N * N * 2);
    auto slab = [&](int k0, int k1) {
        for (int k = k0; k < k1; ++k)
            for (int j = 0; j < N; ++j)
                for (int i = 0; i < N; ++i) {
                    float u = (i + 0.5f) / N, v = (j + 0.5f) / N, w = (k + 0.5f) / N;
                    float per = (0.55f * PerlinT(u * 4, v * 4, w * 4, 4, 11) + 0.3f * PerlinT(u * 8, v * 8, w * 8, 8, 14)
                               + 0.15f * PerlinT(u * 16, v * 16, w * 16, 16, 17));
                    float wor = 1 - (0.625f * WorleyT(u * 4, v * 4, w * 4, 4, 21) + 0.25f * WorleyT(u * 8, v * 8, w * 8, 8, 24)
                                   + 0.125f * WorleyT(u * 16, v * 16, w * 16, 16, 27));
                    // Perlin-Worley: Perlin remapped by the Worley billows (Schneider, "Nubis")
                    float pw = std::clamp((per - (wor - 1)) / (2 - wor), 0.0f, 1.0f);   // remap(perlin, worley - 1, 1, 0, 1)
                    pw = std::clamp((pw - 0.5f) * 1.5f + 0.5f, 0.0f, 1.0f);
                    float det = 1 - (0.625f * WorleyT(u * 8, v * 8, w * 8, 8, 31) + 0.25f * WorleyT(u * 16, v * 16, w * 16, 16, 34)
                                   + 0.125f * WorleyT(u * 32, v * 32, w * 32, 32, 37));
                    size_t o = ((size_t)k * N * N + (size_t)j * N + i) * 2;
                    out[o] = (uint8_t)std::lround(pw * 255);
                    out[o + 1] = (uint8_t)std::lround(std::clamp(det, 0.0f, 1.0f) * 255);
                }
    };
    unsigned hw = std::max(2u, std::min(8u, std::thread::hardware_concurrency()));
    std::vector<std::thread> ts;
    for (unsigned t = 0; t < hw; ++t) ts.emplace_back(slab, (int)(N * t / hw), (int)(N * (t + 1) / hw));
    for (auto& t : ts) t.join();
    g_noiseData = std::move(out);
    g_noiseBaked = true;
}
static void StartCloudNoiseBakeOnce() {
    if (!g_noiseStarted.exchange(true)) std::thread(BakeCloudNoise).detach();
}

static bool InitSkyGL() {
    g_sky.skyProg = Link(kFullVS, (std::string(kSkyHead) + kLitGLSL + kSkyMain1 + kSkyMain2).c_str());
    g_sky.compProg = Link(kFullVS, (std::string(kCompHead) + kLitGLSL + kCompMain).c_str());
    g_sky.depthProg = Link(kVS, kDepthFS);
    if (!g_sky.skyProg || !g_sky.compProg || !g_sky.depthProg) return false;
    g_sky.dMVP = p_glGetUniformLocation(g_sky.depthProg, "uMVP");

    glGenTextures(1, &g_sky.noiseTex);
    StartCloudNoiseBakeOnce();   // uploaded by the render thread once baked

    // sun shadow map (depth texture with hardware comparison), kept bound on texture unit 1
    glGenTextures(1, &g_sky.shadowTex);
    p_glActiveTexture(GL_TEXTURE1);
    glBindTexture(GL_TEXTURE_2D, g_sky.shadowTex);
    glTexImage2D(GL_TEXTURE_2D, 0, GL_DEPTH_COMPONENT24_, SkyGL::kShadow, SkyGL::kShadow, 0, GL_DEPTH_COMPONENT, GL_FLOAT, nullptr);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_COMPARE_MODE, GL_COMPARE_REF_TO_TEXTURE);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_COMPARE_FUNC, GL_LEQUAL);
    p_glActiveTexture(GL_TEXTURE0);
    p_glGenFramebuffers(1, &g_sky.shadowFbo);
    p_glBindFramebuffer(GL_FRAMEBUFFER, g_sky.shadowFbo);
    p_glFramebufferTexture2D(GL_FRAMEBUFFER, GL_DEPTH_ATTACHMENT, GL_TEXTURE_2D, g_sky.shadowTex, 0);
    glDrawBuffer(GL_NONE);
    glReadBuffer(GL_NONE);
    bool fboOk = p_glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE;
    p_glBindFramebuffer(GL_FRAMEBUFFER, 0);
    return fboOk;
}

static void UploadNoiseIfReady() {
    if (g_sky.noiseReady || !g_noiseBaked) return;
    const int N = kNoiseN;
    glBindTexture(GL_TEXTURE_3D, g_sky.noiseTex);
    p_glTexImage3D(GL_TEXTURE_3D, 0, GL_RG8, N, N, N, 0, GL_RG, GL_UNSIGNED_BYTE, g_noiseData.data());
    glTexParameteri(GL_TEXTURE_3D, GL_TEXTURE_WRAP_S, GL_REPEAT);
    glTexParameteri(GL_TEXTURE_3D, GL_TEXTURE_WRAP_T, GL_REPEAT);
    glTexParameteri(GL_TEXTURE_3D, GL_TEXTURE_WRAP_R, GL_REPEAT);
    glTexParameteri(GL_TEXTURE_3D, GL_TEXTURE_MIN_FILTER, GL_LINEAR_MIPMAP_LINEAR);
    glTexParameteri(GL_TEXTURE_3D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
    p_glGenerateMipmap(GL_TEXTURE_3D);
    glBindTexture(GL_TEXTURE_3D, 0);
    // keep g_noiseData around so HRENDER (GetSkyNoise) can also upload it to Vulkan
    g_sky.noiseReady = true;
    g_sky.hasPrev = false;   // clouds appear: don't blend with the cloudless history
}

static void EnsureSkyTarget(int w, int h) {
    // the sky and clouds are traced at the view's own resolution (up to about 1080p worth of pixels; bigger views get less, down to half):
    // at half resolution the cloud edges came out as visible stair-steps and blocks
    float sc = std::clamp(2.1e6f / std::max((float)w * (float)h, 1.0f), 0.5f, 1.0f);
    w = std::max(1, (int)(w * sc)); h = std::max(1, (int)(h * sc));
    if (w == g_sky.skyW && h == g_sky.skyH && g_sky.skyFbo[0]) return;
    for (int i = 0; i < 2; ++i) {
        if (!g_sky.skyTex[i]) glGenTextures(1, &g_sky.skyTex[i]);
        glBindTexture(GL_TEXTURE_2D, g_sky.skyTex[i]);
        glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA16F, w, h, 0, GL_RGBA, GL_HALF_FLOAT, nullptr);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        if (!g_sky.skyFbo[i]) p_glGenFramebuffers(1, &g_sky.skyFbo[i]);
        p_glBindFramebuffer(GL_FRAMEBUFFER, g_sky.skyFbo[i]);
        p_glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, g_sky.skyTex[i], 0);
    }
    glBindTexture(GL_TEXTURE_2D, 0);
    g_sky.skyW = w; g_sky.skyH = h;
    g_sky.hasPrev = false;
}

// ── CPU atmosphere (same model as the shader; double precision, kilometres) ─────────────────────────
namespace hzsky {
struct D3 { double x, y, z; };
static D3 d3(double x, double y, double z) { return {x, y, z}; }
static D3 add(D3 a, D3 b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
static D3 mul(D3 a, double s) { return {a.x * s, a.y * s, a.z * s}; }
static D3 mulv(D3 a, D3 b) { return {a.x * b.x, a.y * b.y, a.z * b.z}; }
static D3 expv(D3 a) { return {std::exp(a.x), std::exp(a.y), std::exp(a.z)}; }
static double dotd(D3 a, D3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
static const double Re = 6360, Ra = 6460, PI = 3.14159265358979;
static const D3 BR = {5.802e-3, 13.558e-3, 33.1e-3}, BO = {0.650e-3, 1.881e-3, 0.085e-3};
static const double BM = 3.996e-3, BMX = 4.40e-3;

static bool RaySphere(D3 ro, D3 rd, double r, double& t0, double& t1) {
    double b = dotd(ro, rd), c = dotd(ro, ro) - r * r, d = b * b - c;
    if (d < 0) return false;
    d = std::sqrt(d);
    t0 = -b - d; t1 = -b + d;
    return true;
}
static D3 Ext(double h) {
    double r = std::exp(-h / 8), m = std::exp(-h / 1.2), o = std::max(0.0, 1 - std::fabs(h - 25) / 15);
    return add(add(mul(BR, r), d3(BMX * m, BMX * m, BMX * m)), mul(BO, o));
}
static D3 SunT(D3 p, D3 s) {
    double t0, t1;
    if (RaySphere(p, s, Re, t0, t1) && t0 > 0) return d3(0, 0, 0);
    RaySphere(p, s, Ra, t0, t1);
    double dt = t1 / 12;
    D3 od = d3(0, 0, 0);
    for (int i = 0; i < 12; ++i) {
        D3 q = add(p, mul(s, dt * (i + 0.5)));
        od = add(od, Ext(std::sqrt(dotd(q, q)) - Re));
    }
    return expv(mul(od, -dt));
}
static double HG(double mu, double g) { double g2 = g * g; return (1 - g2) / (4 * PI * std::pow(1 + g2 - 2 * g * mu, 1.5)); }
static D3 Atmos(D3 ro, D3 rd, D3 s) {
    double t0, L;
    RaySphere(ro, rd, Ra, t0, L);
    double mu = dotd(rd, s), pr = 3 / (16 * PI) * (1 + mu * mu), pm = HG(mu, 0.8);
    D3 T = d3(1, 1, 1), acc = d3(0, 0, 0);
    double prev = 0;
    for (int i = 0; i < 24; ++i) {
        double f = (i + 1) / 24.0, t1 = L * f * f, dt = t1 - prev, tm = prev + dt / 2;
        prev = t1;
        D3 q = add(ro, mul(rd, tm));
        double h = std::max(0.0, std::sqrt(dotd(q, q)) - Re);
        D3 e = Ext(h), st = expv(mul(e, -dt)), Ts = SunT(q, s);
        double r = std::exp(-h / 8) * pr, m = BM * std::exp(-h / 1.2) * pm;
        D3 scat = add(mul(BR, r), d3(m, m, m));
        D3 k = {(1 - st.x) / std::max(e.x, 1e-9), (1 - st.y) / std::max(e.y, 1e-9), (1 - st.z) / std::max(e.z, 1e-9)};
        acc = add(acc, mulv(mulv(mulv(T, Ts), scat), k));
        T = mulv(T, st);
    }
    return acc;
}
}  // namespace hzsky

// Per-frame lighting derived from the sky (recomputed only when the sun or the camera height changes).
struct SkyFrame {
    V3 sun = v3(0, 1, 0);   // the light that shines: the sun, or the moon at night
    V3 keySun = v3(0, 1, 0);   // the sun direction this frame was computed for (UpdateSkyFrame's cache key)
    float lightI = -1, altKm = -1;
    float E = 20;          // sun illuminance (arbitrary units; exposure normalises)
    V3 sunCol, skyUp, skyDown, fogCol, fogSun;
    float exposure = 1;
    bool night = false;    // Sun Light intensity 0: the sky is a night sky
    bool dark = false;     // night with no moon and no stars (the Moon deleted, Stars 0): fully dark, no ambient
    V3 keyMoon = v3(0, 1, 0);   // the moon direction this frame was computed for (cache key)
    int moonRev = -1;
};
static SkyFrame g_skyFrame;
static bool g_aoOn = false;   // ambient occlusion computed this frame (viewport_ao.inc), read by SetLitUniforms
// The sky is shown brighter than the scene's lighting says: a Blender 'Realistic Sky' is pale (near-white at the horizon, soft blue overhead)
// where a plain single-scattering sky tonemaps to a deep, saturated blue. Fitted against Blender 5.0 (Nishita sky, AgX) renders at several
// sun heights; the factor multiplies the displayed atmosphere and the horizon fog, never the lighting or the clouds' own shading.
static const float kSkyLookGain = 4.0f;

// The Moon object (viewport_weather.inc exports Aetheris_Viewport_SetMoon): the night sky's moon, and the light it casts
struct MoonParams { bool on = true; float intensity = 1, col[3] = {0.55f, 0.68f, 1.0f}, size = 1, phase = 0.35f, glow = 1, stars = 1; int rev = 0; };
static MoonParams g_moon;

// The Storm object (viewport_storm.inc exports Aetheris_Viewport_SetStorm): a storm system the sky's clouds are shaped by - a rotating
// spiral of heavy cloud (hurricane: with a clear eye) around a centre, in km from the viewer
struct StormParams { bool on = false; int type = 1; float size = 25, eye = 0, intensity = 0.8f, spin = 1, dark = 1, x = 0, z = 0; int rev = 0; };
static StormParams g_storm;

static V3 ToV3d(hzsky::D3 d) { return v3((float)d.x, (float)d.y, (float)d.z); }
static float Lum(V3 c) { return 0.2126f * c.x + 0.7152f * c.y + 0.0722f * c.z; }

// With the Sun Light at intensity 0 the sky is night: the sun sits below the horizon, whatever the Directional Light's position.
static bool SkyIsNight(float lightI) { return lightI < 0.001f; }
static V3 NightSky(V3 d) {   // the night sky's radiance (the gradient; the raster sky adds stars)
    float t = 1.0f - std::exp(-3.0f * std::max(d.y, 0.0f));
    return v3(0.00040f + (0.00004f - 0.00040f) * t, 0.00050f + (0.00005f - 0.00050f) * t, 0.00070f + (0.00012f - 0.00070f) * t);
}

static const SkyFrame& UpdateSkyFrame(V3 sun, float lightI, float altKm) {
    SkyFrame& F = g_skyFrame;
    if (SkyIsNight(lightI)) sun = norm(v3(sun.x, -0.55f, sun.z));
    // the moon hangs in the direction of the Moon object's icon from the origin (without the object: opposite the sun's azimuth)
    V3 md = norm(v3(-sun.x, std::fabs(sun.y) * 0.9f + 0.2f, -sun.z));
    if (Entity* me = g_vp.Find("MoonNode"); me && len(me->pos) > 1e-3f) md = norm(me->pos);
    if (md.y < 0.03f) md = norm(v3(md.x, 0.03f, md.z));   // never under the horizon
    if (len(sun - F.keySun) < 1e-4f && len(md - F.keyMoon) < 1e-4f && F.moonRev == g_moon.rev && std::fabs(lightI - F.lightI) < 1e-4f && std::fabs(altKm - F.altKm) < 5e-4f) return F;
    using namespace hzsky;
    F.sun = sun; F.keySun = sun; F.keyMoon = md; F.moonRev = g_moon.rev; F.lightI = lightI; F.altKm = altKm;
    D3 s = d3(sun.x, sun.y, sun.z), ro = d3(0, Re + altKm, 0);
    V3 sunE = ToV3d(SunT(ro, s)) * F.E;
    // sky irradiance / pi over the upper hemisphere (so ambient = albedo * skyUp)
    D3 up = d3(0, 0, 0);
    const int NE = 4, NA = 8;
    for (int ie = 0; ie < NE; ++ie)
        for (int ia = 0; ia < NA; ++ia) {
            double el = (ie + 0.5) * (PI / 2) / NE, az = (ia + 0.5) * 2 * PI / NA;
            D3 d = d3(std::cos(el) * std::cos(az), std::sin(el), std::cos(el) * std::sin(az));
            double wgt = std::sin(el) * std::cos(el) * (PI / 2 / NE) * (2 * PI / NA) / PI;
            up = add(up, mul(Atmos(ro, d, s), wgt));
        }
    V3 skyUp = ToV3d(up) * F.E;
    // horizon colour (fog) and the extra glow toward the sun
    D3 fog = d3(0, 0, 0);
    const double el0 = 0.6 * PI / 180;
    for (int ia = 0; ia < NA; ++ia) {
        double az = (ia + 0.5) * 2 * PI / NA;
        fog = add(fog, mul(Atmos(ro, d3(std::cos(el0) * std::cos(az), std::sin(el0), std::cos(el0) * std::sin(az)), s), 1.0 / NA));
    }
    V3 fogCol = ToV3d(fog) * F.E;
    double hs = std::sqrt(s.x * s.x + s.z * s.z);
    D3 toSun = hs > 1e-6 ? d3(std::cos(el0) * s.x / hs, std::sin(el0), std::cos(el0) * s.z / hs) : d3(std::cos(el0), std::sin(el0), 0);
    V3 sunward = ToV3d(Atmos(ro, toSun, s)) * F.E;
    F.fogSun = v3(std::max(0.0f, sunward.x - fogCol.x), std::max(0.0f, sunward.y - fogCol.y), std::max(0.0f, sunward.z - fogCol.z));
    F.fogCol = fogCol * kSkyLookGain;   // the horizon fog matches the displayed sky
    F.fogSun = F.fogSun * kSkyLookGain;
    F.skyUp = skyUp;
    float sy = std::max(sun.y, 0.0f);
    F.skyDown = skyUp * 0.75f + sunE * (sy / 3.14159265f) * 0.25f;
    // auto exposure: an 18% grey surface in full light lands around 40% on screen, leaving room for
    // bright surfaces and clouds (Unreal's default is similarly conservative)
    float key = Lum((sunE * (sy / 3.14159265f) + skyUp) * 0.18f);
    F.exposure = std::clamp(0.16f / std::max(key, 1e-5f), 0.05f, 40.0f);
    F.sunCol = sunE * lightI;
    F.night = SkyIsNight(lightI);
    if (F.night) {   // moonlight: a dim cool directional light from the moon; a dim blue ambient; fixed exposure (auto exposure would brighten it back to a day look)
        F.sun = md;   // the moon is the light
        F.sunCol = g_moon.on ? v3(g_moon.col[0], g_moon.col[1], g_moon.col[2]) * (0.028f * g_moon.intensity) : v3(0, 0, 0);   // no Moon object: starlight only
        F.skyUp = v3(0.00045f, 0.00055f, 0.00085f);   // a dim cool ambient
        F.skyDown = F.skyUp * 0.3f;
        F.fogCol = v3(0.00030f, 0.00038f, 0.00055f);
        F.fogSun = v3(0, 0, 0);
        F.exposure = 40.0f;
        F.dark = !g_moon.on && g_moon.stars <= 0.0f;
        if (F.dark) { F.skyUp = v3(0, 0, 0); F.skyDown = v3(0, 0, 0); F.fogCol = v3(0, 0, 0); F.fogSun = v3(0, 0, 0); }
    }
    return F;
}

static M4 Ortho(float l, float r, float b, float t, float n, float f) {
    M4 m = Identity();
    m.m[0] = 2 / (r - l); m.m[5] = 2 / (t - b); m.m[10] = -2 / (f - n);
    m.m[12] = -(r + l) / (r - l); m.m[13] = -(t + b) / (t - b); m.m[14] = -(f + n) / (f - n);
    return m;
}

// Lighting uniforms shared by the scene shader and material shaders (kLitGLSL).
struct LitParams { bool real; const SkyFrame* F; M4 lightVP; float shadowBias; };
static void SetLitUniforms(GLuint prog, const LitParams& P) {
    auto loc = [&](const char* n) { return p_glGetUniformLocation(prog, n); };
    p_glUniform1i(loc("uReal"), P.real ? 1 : 0);
    p_glUniform1i(loc("uShadow"), 1);
    p_glUniform1i(loc("uAOTex"), 8);   // always set: an unset sampler would share unit 0 with the 3D noise / material textures
    p_glUniform1i(loc("uAOOn"), (P.real && g_aoOn) ? 1 : 0);
    // re-bind the sun's shadow map on unit 1 every time: other passes (the weather's collision map) use that unit too, and a
    // stale texture there turned into stray shadow streaks that slid with the view
    p_glActiveTexture(0x84C1);
    glBindTexture(GL_TEXTURE_2D, g_sky.shadowTex);
    p_glActiveTexture(0x84C0);
    p_glUniform1i(loc("uGroundVar"), 0);
    {   // scene lights (both looks)
        int n = (int)g_lights.size();
        float lp[24], ld[24], lc[24], ls[24], lx[32];
        for (int i = 0; i < n; ++i) {
            const auto& L = g_lights[i];
            lp[i * 3] = L.pos.x; lp[i * 3 + 1] = L.pos.y; lp[i * 3 + 2] = L.pos.z;
            ld[i * 3] = L.dir.x; ld[i * 3 + 1] = L.dir.y; ld[i * 3 + 2] = L.dir.z;
            lc[i * 3] = L.colReal.x; lc[i * 3 + 1] = L.colReal.y; lc[i * 3 + 2] = L.colReal.z;
            ls[i * 3] = L.colStudio.x; ls[i * 3 + 1] = L.colStudio.y; ls[i * 3 + 2] = L.colStudio.z;
            lx[i * 4] = L.type; lx[i * 4 + 1] = L.cosO; lx[i * 4 + 2] = L.cosI; lx[i * 4 + 3] = L.radius;
        }
        p_glUniform1i(loc("uNL"), n);
        if (n > 0) {
            p_glUniform3fv(loc("uLP"), n, lp); p_glUniform3fv(loc("uLD"), n, ld);
            p_glUniform3fv(loc("uLC"), n, lc); p_glUniform3fv(loc("uLS"), n, ls);
            p_glUniform4fv(loc("uLX"), n, lx);
        }
        SetLightShadowUniforms(prog);
    }
    if (!P.real || !P.F) return;
    const SkyFrame& F = *P.F;
    auto v = [&](const char* n, V3 c) { float a[3] = {c.x, c.y, c.z}; p_glUniform3fv(loc(n), 1, a); };
    v("uSunDir", F.sun); v("uSunCol", F.sunCol); v("uSkyUp", F.skyUp); v("uSkyDown", F.skyDown);
    v("uFogCol", F.fogCol); v("uFogSun", F.fogSun);
    p_glUniform1f(loc("uFogDen"), 1.0f / 14000.0f);
    p_glUniform1f(loc("uExposure"), F.exposure);
    p_glUniform1f(loc("uRough"), 0.6f);
    p_glUniform1f(loc("uShadowTexel"), 1.0f / SkyGL::kShadow);
    p_glUniform1f(loc("uShadowBias"), P.shadowBias);
    p_glUniformMatrix4fv(loc("uLightVP"), 1, GL_FALSE, P.lightVP.m);
    if (g_hdri.on && !g_hdri.rgb.empty()) {
        // HDRI world: its ambient and brightest spot replace the physical sky and sun. Shadows still come
        // from the scene's sun light, so place that light roughly where the HDRI's sun is.
        UpdateHdriLight();
        v("uSkyUp", g_hdriLight.up); v("uSkyDown", g_hdriLight.down);
        v("uSunDir", g_hdriLight.sunDir); v("uSunCol", g_hdriLight.sunCol);
        p_glUniform1f(loc("uExposure"), 1.0f);
    }
}

// Shadow map + half-resolution sky (accumulated). Leaves the framebuffer for the caller to rebind.
static void RenderSkyPassesLocked(Viewport& vp, const SkyFrame& F, const M4& lightVP, float timeSec) {
    UploadNoiseIfReady();

    // shadow map
    p_glBindFramebuffer(GL_FRAMEBUFFER, g_sky.shadowFbo);
    glViewport(0, 0, SkyGL::kShadow, SkyGL::kShadow);
    glDisable(GL_MULTISAMPLE);
    glEnable(GL_DEPTH_TEST);
    glDepthMask(GL_TRUE);
    glClear(GL_DEPTH_BUFFER_BIT);
    if (F.sun.y > 0.0f) {
        p_glUseProgram(g_sky.depthProg);
        glEnable(GL_POLYGON_OFFSET_FILL);
        glPolygonOffset(2.0f, 4.0f);
        for (auto& e : vp.entities) {
            if (e.hidden || !e.vao || e.gpuVerts <= 0 || e.emissive || e.isCamera) continue;
            M4 mvp = Mul(lightVP, e.Model());
            p_glUniformMatrix4fv(g_sky.dMVP, 1, GL_FALSE, mvp.m);
            p_glBindVertexArray(e.vao);
            glDrawArrays(GL_TRIANGLES, 0, e.gpuVerts);
        }
        glDisable(GL_POLYGON_OFFSET_FILL);
    }

    // sky + clouds (see EnsureSkyTarget for the resolution), blended with last frame's
    EnsureSkyTarget(vp.width, vp.height);
    V3 r, u, f;
    vp.CameraBasis(r, u, f);
    float tanHalf = std::tan(vp.fov * kDeg * 0.5f), aspect = vp.height > 0 ? (float)vp.width / vp.height : 1.0f;
    float cov = g_sky.noiseReady ? vp.cloudCoverage : 0.0f;
    float tCenter[4] = {0,0,0,0};
    float tAnim[4] = {0,0,0,0};
    bool tornadoActive = GetTornadoSkyLocked(vp.Eye(), tCenter, tAnim);
    if (tornadoActive) cov = std::max(cov, 0.65f);

    bool history = g_sky.hasPrev && len(F.sun - g_sky.psun) < 1e-4f && g_moon.rev == g_sky.pmoon && g_storm.rev == g_sky.pstorm && std::fabs(cov - g_sky.pcov) < 1e-4f
                   && std::fabs(vp.cloudDensity - g_sky.pden) < 1e-4f
                   && std::fabs(vp.cloudHeight - g_sky.pheight) < 1e-4f
                   && std::fabs(F.altKm - g_sky.palt) < 5e-4f;   // flying up or down: last frame's clouds are the wrong ones, they would trail behind
    // cloud clock: advances only while Animate Clouds is on or dynamic Tornado is running
    float dtc = timeSec - vp.cloudLastT;
    vp.cloudLastT = timeSec;
    if ((vp.cloudAnimate || tornadoActive) && dtc > 0.0f && dtc < 0.5f) {
        vp.cloudClock += dtc * (vp.cloudAnimate ? 15.0f : 5.0f);
    }
    int prev = g_sky.cur, next = 1 - g_sky.cur;

    p_glBindFramebuffer(GL_FRAMEBUFFER, g_sky.skyFbo[next]);
    glViewport(0, 0, g_sky.skyW, g_sky.skyH);
    glDisable(GL_DEPTH_TEST);
    glDisable(GL_BLEND);
    GLuint sp = g_sky.skyProg;
    p_glUseProgram(sp);
    LitParams lp{true, &F, lightVP, 0};
    SetLitUniforms(sp, lp);
    auto v = [&](const char* n, V3 c) { float a[3] = {c.x, c.y, c.z}; p_glUniform3fv(p_glGetUniformLocation(sp, n), 1, a); };
    auto f1 = [&](const char* n, float x) { p_glUniform1f(p_glGetUniformLocation(sp, n), x); };
    v("uCamR", r); v("uCamU", u); v("uCamF", f);
    v("uPrevR", g_sky.pr); v("uPrevU", g_sky.pu); v("uPrevF", g_sky.pf);
    f1("uTanHalf", tanHalf); f1("uAspect", aspect);
    f1("uPrevTan", g_sky.ptan); f1("uPrevAspect", g_sky.paspect);
    f1("uHistory", history ? ((vp.cloudAnimate || tornadoActive) ? 0.70f : 0.9f) : 0.0f);
    f1("uAnim", (vp.cloudAnimate || tornadoActive) ? 1.0f : 0.0f);
    f1("uFrame", (float)(g_sky.frame++ % 64));
    v("uGroundAlb", v3(0.58f, 0.55f, 0.50f));
    f1("uEyeAlt", F.altKm);
    f1("uE", F.night ? 0.0015f : F.E * F.lightI);   // night: the clouds are lit by the moon, far dimmer than any sun
    f1("uNight", F.night ? 1.0f : 0.0f);
    f1("uSkyGain", F.night ? 1.0f : kSkyLookGain);
    f1("uMoonOn", g_moon.on ? 1.0f : 0.0f); f1("uMoonSize", g_moon.size); f1("uMoonGlow", g_moon.glow); f1("uStars", g_moon.stars);
    f1("uMoonPhase", std::acos(std::clamp(2.0f * g_moon.phase - 1.0f, -1.0f, 1.0f)));
    v("uMoonCol", v3(g_moon.col[0], g_moon.col[1], g_moon.col[2]));
    {   // the Storm: centred on its icon plus the offset (km); the sky is drawn from the viewer, so these are km from where you stand
        Entity* se = g_vp.Find("StormNode");
        bool on = g_storm.on && se && !se->hidden;
        float c[2] = {g_storm.x + (se ? se->pos.x / 1000.0f : 0.0f), g_storm.z + (se ? se->pos.z / 1000.0f : 0.0f)};
        f1("uStormOn", on ? 1.0f : 0.0f); f1("uStormR", std::max(g_storm.size, 1.0f)); f1("uStormEye", g_storm.eye);
        f1("uStormSpin", g_storm.spin); f1("uStormDark", g_storm.dark);
        p_glUniform2fv(p_glGetUniformLocation(sp, "uStormC"), 1, c);
    }
    {
        p_glUniform4fv(p_glGetUniformLocation(sp, "uTornado"), 1, tCenter);
        p_glUniform4fv(p_glGetUniformLocation(sp, "uTornadoAnim"), 1, tAnim);
    }
    f1("uTime", vp.cloudClock * vp.cloudSpeed);
    f1("uCoverage", cov);
    f1("uCloudDen", vp.cloudDensity);
    float cb = std::max(vp.cloudHeight, 0.05f);
    float ct = cb + 3.0f;
    f1("uCloudBottom", cb);
    f1("uCloudTop", ct);
    p_glUniform1i(p_glGetUniformLocation(sp, "uNoise"), 0);
    p_glUniform1i(p_glGetUniformLocation(sp, "uPrev"), 2);
    glBindTexture(GL_TEXTURE_3D, g_sky.noiseTex);
    p_glActiveTexture(GL_TEXTURE2);
    glBindTexture(GL_TEXTURE_2D, g_sky.skyTex[prev]);
    p_glActiveTexture(GL_TEXTURE0);
    p_glBindVertexArray(g_gl.bgVao);
    glDrawArrays(GL_TRIANGLES, 0, 3);
    glBindTexture(GL_TEXTURE_3D, 0);
    p_glActiveTexture(GL_TEXTURE2);
    glBindTexture(GL_TEXTURE_2D, 0);
    p_glActiveTexture(GL_TEXTURE0);

    g_sky.cur = next;
    g_sky.skyTexCur = g_sky.skyTex[next];
    g_sky.hasPrev = true;
    g_sky.pr = r; g_sky.pu = u; g_sky.pf = f; g_sky.psun = F.sun; g_sky.pmoon = g_moon.rev; g_sky.pstorm = g_storm.rev;
    g_sky.ptan = tanHalf; g_sky.paspect = aspect; g_sky.pcov = cov; g_sky.pden = vp.cloudDensity; g_sky.palt = F.altKm; g_sky.pheight = vp.cloudHeight;
}

// HDRI world background: each pixel's view ray looks up the equirect image (same (u, v) layout as the
// path tracers' environment, so the Rendered and Shaded views agree).
static const char* kHdriHead = R"(#version 330 core
in vec2 vUV; uniform sampler2D uHdri; uniform vec3 uCamR, uCamU, uCamF;
uniform float uTanHalf, uAspect, uRot, uStrength; out vec4 o;
)";
static const char* kHdriMain = R"(
void main() {
    vec2 p = vUV * 2.0 - 1.0;
    vec3 d = normalize(uCamF + uCamR * (p.x * uTanHalf * uAspect) + uCamU * (p.y * uTanHalf));
    float u = atan(d.z, d.x) / 6.2831853 + 0.5 + uRot;
    float v = acos(clamp(d.y, -1.0, 1.0)) / 3.1415927;
    o = vec4(hzOut(texture(uHdri, vec2(u, v)).rgb * uStrength), 1.0);
})";
static struct { GLuint prog = 0, tex = 0; uint64_t rev = ~0ull; bool failed = false; } g_hdriBg;

static bool DrawHdriBackgroundLocked(const LitParams& lit) {
    if (!g_hdri.on || g_hdri.rgb.empty() || g_hdriBg.failed) return false;
    if (!g_hdriBg.prog) {
        g_hdriBg.prog = Link(kFullVS, (std::string(kHdriHead) + kLitGLSL + kHdriMain).c_str());
        if (!g_hdriBg.prog) { g_hdriBg.failed = true; return false; }
    }
    if (g_hdriBg.rev != g_hdri.rev) {   // (re)upload after a new file / strength / rotation
        if (!g_hdriBg.tex) glGenTextures(1, &g_hdriBg.tex);
        glBindTexture(GL_TEXTURE_2D, g_hdriBg.tex);
        glTexImage2D(GL_TEXTURE_2D, 0, 0x8815 /*GL_RGB32F*/, g_hdri.w, g_hdri.h, 0, GL_RGB, GL_FLOAT, g_hdri.rgb.data());
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_REPEAT);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, 0x812F /*GL_CLAMP_TO_EDGE*/);
        g_hdriBg.rev = g_hdri.rev;
    }
    V3 r, u, f;
    g_vp.CameraBasis(r, u, f);
    float tanHalf = std::tan(g_vp.fov * kDeg * 0.5f), aspect = (float)std::max(g_vp.width, 1) / std::max(g_vp.height, 1);
    GLuint pr = g_hdriBg.prog;
    p_glUseProgram(pr);
    SetLitUniforms(pr, lit);
    p_glUniform3fv(p_glGetUniformLocation(pr, "uCamR"), 1, &r.x);
    p_glUniform3fv(p_glGetUniformLocation(pr, "uCamU"), 1, &u.x);
    p_glUniform3fv(p_glGetUniformLocation(pr, "uCamF"), 1, &f.x);
    p_glUniform1f(p_glGetUniformLocation(pr, "uTanHalf"), tanHalf);
    p_glUniform1f(p_glGetUniformLocation(pr, "uAspect"), aspect);
    p_glUniform1f(p_glGetUniformLocation(pr, "uRot"), g_hdri.rotDeg / 360.0f);
    p_glUniform1f(p_glGetUniformLocation(pr, "uStrength"), g_hdri.strength);
    p_glUniform1i(p_glGetUniformLocation(pr, "uHdri"), 0);
    glBindTexture(GL_TEXTURE_2D, g_hdriBg.tex);
    p_glBindVertexArray(g_gl.bgVao);
    glDrawArrays(GL_TRIANGLES, 0, 3);
    glBindTexture(GL_TEXTURE_2D, 0);
    return true;
}

// Composite: stretch the accumulated sky behind the scene (tonemapped like everything else).
static void DrawSkyBackgroundLocked(const LitParams& lit) {
    if (DrawHdriBackgroundLocked(lit)) return;
    p_glUseProgram(g_sky.compProg);
    SetLitUniforms(g_sky.compProg, lit);
    p_glUniform1i(p_glGetUniformLocation(g_sky.compProg, "uTex"), 0);
    glBindTexture(GL_TEXTURE_2D, g_sky.skyTexCur);
    p_glBindVertexArray(g_gl.bgVao);
    glDrawArrays(GL_TRIANGLES, 0, 3);
    glBindTexture(GL_TEXTURE_2D, 0);
}

// Half-size of the sun shadow map's square. It follows the view distance, but grows to take in the objects around the orbit target
// (up to 128 m), so a big object seen from close by still gets its whole shadow instead of one cut off at the map's edge.
static float SunShadowRadius(const Viewport& vp) {
    float R = std::clamp(vp.dist * 1.3f, 8.0f, 60.0f), reach = 0;
    for (auto& e : const_cast<Viewport&>(vp).entities) {
        if (e.hidden || e.isCamera || e.lightType || e.emissive || e.positions.size() < 3) continue;
        if (e.bbRev != e.rev || e.bbN != e.positions.size()) {
            V3 lo = v3(e.positions[0], e.positions[1], e.positions[2]), hi = lo;
            for (size_t i = 0; i + 2 < e.positions.size(); i += 3) {
                lo = v3(std::min(lo.x, e.positions[i]), std::min(lo.y, e.positions[i + 1]), std::min(lo.z, e.positions[i + 2]));
                hi = v3(std::max(hi.x, e.positions[i]), std::max(hi.y, e.positions[i + 1]), std::max(hi.z, e.positions[i + 2]));
            }
            e.bbMin = lo; e.bbMax = hi; e.bbRev = e.rev; e.bbN = e.positions.size();
        }
        M4 M = e.Model();
        V3 wlo{1e30f, 1e30f, 1e30f}, whi{-1e30f, -1e30f, -1e30f};
        for (int k = 0; k < 8; ++k) {
            V3 p = XformPoint(M, v3((k & 1) ? e.bbMax.x : e.bbMin.x, (k & 2) ? e.bbMax.y : e.bbMin.y, (k & 4) ? e.bbMax.z : e.bbMin.z));
            wlo = v3(std::min(wlo.x, p.x), std::min(wlo.y, p.y), std::min(wlo.z, p.z));
            whi = v3(std::max(whi.x, p.x), std::max(whi.y, p.y), std::max(whi.z, p.z));
        }
        V3 c = (wlo + whi) * 0.5f, h = (whi - wlo) * 0.5f;
        float r = std::sqrt(h.x * h.x + h.y * h.y + h.z * h.z);
        V3 d = c - vp.target;
        float reachHere = std::sqrt(d.x * d.x + d.y * d.y + d.z * d.z) + r;
        if (reachHere < 128.0f) reach = std::max(reach, reachHere);
    }
    // steady size: a power of two that only grows when needed and shrinks only once much smaller is enough, so the map's resolution,
    // bias and texel snapping don't change from frame to frame while the view moves (the shadows used to crawl and change shape)
    float need = std::clamp(std::max(R, reach), 8.0f, 128.0f), step = 8.0f;
    while (step < need) step *= 2.0f;
    static float cur = 0;
    if (step > cur || step < cur * 0.45f) cur = step;
    return cur;
}

static M4 SunLightVP(const Viewport& vp, V3 sun) {
    float R = SunShadowRadius(vp);
    V3 c = vp.target;
    V3 up = std::fabs(sun.y) > 0.95f ? v3(0, 0, 1) : v3(0, 1, 0);
    // snap the centre to shadow-map texels so the shadows don't shimmer while the camera moves
    M4 lv = LookAt(c + sun * (R * 3), c, up);
    float texel = 2 * R / SkyGL::kShadow;
    V3 cl = XformPoint(lv, c);
    float ox = std::round(cl.x / texel) * texel - cl.x, oy = std::round(cl.y / texel) * texel - cl.y;
    M4 lp = Ortho(-R + ox, R + ox, -R + oy, R + oy, 0.1f, R * 6);
    return Mul(lp, lv);
}
