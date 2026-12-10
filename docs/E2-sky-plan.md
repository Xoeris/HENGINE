# E2 step 3 — porting the Shaded sky to HRENDER (analysis, 2026-11-28)

Source: `Editor/app/Bridge/viewport/viewport_sky.inc` (981 lines). The dark slate "ground" is the same sky shader below
the horizon (`rd.y < 0`, Blender-fitted colours through the inverse display curve), not a mesh.

## What the legacy sky does
- Fragment shader kSkyMain1/2 (~330 lines GLSL): single-scattering atmosphere (Rayleigh/Mie/ozone), raymarched cloud
  layer (72 steps, 6 light samples, 3 multiple-scattering octaves) over a baked 128^3 RG8 Perlin-Worley noise volume,
  night sky (stars, Milky Way, moon), storm/tornado shaping.
- Rendered at half resolution into RGBA16F ping-pong textures with temporal accumulation (history reprojected by view
  direction, uHistory 0.9 / 0.7 animated), then composited with the tonemap `hzOut`.
- CPU per sun change (`UpdateSkyFrame`, double precision): sunCol, skyUp, skyDown, fogCol, fogSun, exposure, night.
- Uniform sources: `RenderSkyPassesLocked` (viewport_sky.inc ~758-866).

## Needed to port it
1. HSL 1.1 (spec first): `texture3D` + `sample(texture3D, float3)`; `out` parameters; `break` / `continue`;
   builtins `asin acos atan(y[,x]) degrees radians`, fragment-only `frag_coord()`; maybe `texture_size()`.
   Rewritable without language changes: ternaries, globals (gCL/gCT -> out params), all(greaterThan()).
2. HHAL: 3D textures (RG8 noise -> RGBA8 is fine); later render-to-texture + RGBA16F for accumulation.
3. Legacy read-only exports: `GetSkyState` (UpdateSkyFrame values + the uniforms above, incl. moon/storm/tornado)
   and `GetSkyNoise` (the baked volume once `noiseReady`).
4. HRENDER sky pass: full-screen HSL sky, tonemapped inline (toneFwd / hzOut), behind the grid; first without
   accumulation (static ign() jitter), then half-res + history.
5. After the sky: Shaded "real" lighting for meshes (kLitGLSL: GGX sun, sky ambient, fog, ACES), sun shadow map
   (depth pass + comparison sampler -> HSL shadow texture type), AO. Then step 4 (materials) and step 5 (default on).
