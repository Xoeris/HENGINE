// HENGINE Core - HENGINEViewport.dll, loaded once and its exports resolved by name (the Python host used ctypes the same way:
// an export the DLL does not have stays null and is skipped, so an older DLL still runs).
#pragma once
#include "hz_platform.h"

#include <string>

namespace hz {

// X(return type, short name, parameter list): the member is `name`, the export is "Aetheris_Viewport_<name>"
#define HZ_VIEWPORT_EXPORTS(X)                                                                                              \
    /* window / frame */                                                                                                     \
    X(void, Attach, (void* hwnd, int width, int height))                                                                     \
    X(void, AttachOffscreen, (int width, int height))                                                                        \
    X(int, RenderOffscreen, (unsigned char* rgba, int width, int height))                                                    \
    X(void, RenderFrame, ())                                                                                                 \
    X(void, Present, ())                                                                                                     \
    X(int, FramesPresented, (int* width, int* height))                                                                       \
    X(void, GetViewportSize, (int* width, int* height))                                                                      \
    /* view */                                                                                                               \
    X(void, PanCamera, (float dx, float dy))                                                                                 \
    X(void, OrbitCamera, (float dyaw, float dpitch))                                                                         \
    X(void, ZoomCamera, (float amount))                                                                                      \
    X(void, SetViewPreset, (int preset))                                                                                     \
    X(void, SetCamera, (const float* in8))                                                                                   \
    X(void, GetCamera, (float* out8))                                                                                        \
    X(void, SetFov, (float degrees))                                                                                         \
    X(void, SetLightIntensity, (float k))                                                                                    \
    X(void, SetViewLens, (float focalMm, float clipStart, float clipEnd))                                                    \
    X(void, SetRenderMode, (int mode))                                                                                       \
    X(void, SetRenderScale, (float scale))                                                                                   \
    X(void, SetUVChecker, (int on))                                                                                          \
    X(void, SetOrbitAroundSelection, (int on))                                                                               \
    X(int, FocusEntity, (const char* id))                                                                                    \
    X(void, SetShowGrid, (bool enabled))                                                                                     \
    X(void, SetCloudAnimation, (bool enabled))                                                                               \
    /* scene camera */                                                                                                       \
    X(int, SetCameraView, (int mode))                                                                                        \
    X(int, GetCameraView, ())                                                                                                \
    X(void, CameraToView, ())                                                                                                \
    X(int, ConsumeCameraMoved, ())                                                                                           \
    X(void, SetCameraParams, (float focal, float sensor, float clipStart, float clipEnd, int dof, float fstop, float focus, int resX, int resY)) \
    X(void, SetCameraParamsFor, (const char* id, float focal, float sensor, float clipStart, float clipEnd, int dof, float fstop, float focus, int resX, int resY)) \
    X(void, SetCameraLock, (int on))                                                                                         \
    X(void, SetActiveCamera, (const char* id))                                                                               \
    /* selection / transform / gizmo */                                                                                      \
    X(void, PickEntity, (float x, float y, char* outId, int maxLen))                                                         \
    X(void, SelectEntity, (const char* id))                                                                                  \
    X(void, SetSelection, (const char* idsNewlineSeparated))                                                                 \
    X(int, GetSelection, (char* out, int cap))                                                                               \
    X(void, ObjectBoxSet, (float x0, float y0, float x1, float y1, int on))                                                  \
    X(int, ObjectBoxEnd, (char* out, int cap))                                                                               \
    X(void, GetTransform, (const char* id, float* px, float* py, float* pz, float* rx, float* ry, float* rz, float* sx, float* sy, float* sz)) \
    X(void, SetTransform, (const char* id, float px, float py, float pz, float rx, float ry, float rz, float sx, float sy, float sz)) \
    X(bool, CheckGizmoHit, (float x, float y))                                                                               \
    X(bool, CheckOrientationGizmoHit, (float x, float y))                                                                    \
    X(void, SetGizmoMode, (const char* mode))                                                                                \
    X(void, SetGizmoAxis, (const char* axis))                                                                                \
    X(void, DragGizmo, (float x, float y))                                                                                   \
    X(void, ReleaseGizmo, ())                                                                                                \
    X(void, CancelGizmo, ())                                                                                                 \
    X(void, ConfirmGizmo, ())                                                                                                \
    X(void, StartKeyboardTransform, (const char* axis, float x, float y))                                                    \
    X(void, SetSnap, (int active, float move, float rotDeg, float scale))                                                    \
    X(void, SetPrecision, (int active))                                                                                      \
    /* time / world */                                                                                                       \
    X(void, SetSceneTime, (double seconds))                                                                                  \
    X(void, ResetScene, ())                                                                                                  \
    X(void, ResetTornado, ())                                                                                                \
    X(void, SetFog, (float density, float* rgb))                                                                             \
    X(int, GetRenderDevice, (char* out, int cap)) \
    /* entities: meshes, materials, textures, rig */ \
    X(int, GetEntityCount, ()) \
    X(int, GetEntityId, (int index, char* outId, int maxLen)) \
    X(int, RemoveEntity, (const char* id)) \
    X(int, SetEntityColor, (const char* id, float r, float g, float b)) \
    X(void, SetParent, (const char* childId, const char* parentId)) \
    X(int, SetEntityHidden, (const char* id, int hidden)) \
    X(int, SetEntityIconHidden, (const char* id, int hidden)) \
    X(int, SetEntityRenderHidden, (const char* id, int hidden)) \
    X(int, SetEntityPoly, (const char* id, const float* verts, int vcount, const int* faceSizes, int fcount, const int* indices, const unsigned char* vsel)) \
    X(int, SetEntityMesh, (const char* id, const float* verts, int vcount, const int* faces, int fcount)) \
    X(int, SetEntityUVs, (const char* id, const float* uv, int count)) \
    X(int, SetEntityTexture, (const char* id, int slot, int w, int h, const unsigned char* rgba)) \
    X(int, SetEntityMaterial, (const char* id, const char* glsl)) \
    X(int, GetMaterialStatus, (const char* id, char* errBuf, int errLen)) \
    X(void, SetEntityPTMaterial, (const char* id, int set, float r, float g, float b, float metal, float rough, float er, float eg, float eb, int texSlot, float transmission, float ior)) \
    X(void, SetEntityPTMaterialEx, (const char* id, float sheen, float lustre, float micro, float sss, float coat, float coatRough, float aniso, float alpha, float clip, int alphaTex)) \
    X(int, SetEntitySkin, (const char* id, const int* idx4, const float* w4, int vcount)) \
    X(void, ClearEntitySkin, (const char* id)) \
    X(int, SetEntityPose, (const char* id, const float* mats, int bones)) \
    X(void, SetEntityBones, (const char* id, const float* segs, int count, int active)) \
    X(int, SetEntityMask, (const char* id, const float* values, int count)) \
    X(void, SetWeightViz, (int on)) \
    X(void, SetXRay, (bool enabled)) \
    /* lights, VFX, world, weather, sky, time, particles */ \
    X(void, SetLight, (const char* id, int type, float r, float g, float b, float power, float radius, float spotDeg, float blend)) \
    X(void, SetLightIcon, (int kind, const unsigned char* rgba, int w, int h)) \
    X(void, SetVfx, (const char* id, int kind, int mode, const char* target, float r, float g, float b, float intensity, float size, float speed, float rate, int playing, const char* source, int aura, float innerGlow, float outerGlow)) \
    X(void, VfxStrike, (const char* id)) \
    X(void, SetWorld, (const char* id, int kind, int seed, int count, int blend, int visible, const float* params)) \
    X(void, SetSkyParams, (float coverage, float density, float speed, int enabled)) \
    X(void, SetCloudHeight, (float heightKm)) \
    X(void, SetWeather, (int rain, float rainI, float rainSpeed, float rainWind, float rainLen, float rainAlpha, int rainReal, int snow, float snowI, float snowSpeed, float snowWind, float snowSize, float snowTurb, int lightning, float ltRate, float ltBright, float ltRadius)) \
    X(void, SetLightningStyle, (int style)) \
    X(void, SetLightningGlow, (float glow, float outer)) \
    X(void, SetLightningColor, (float r, float g, float b)) \
    X(void, SetWeatherWind, (int on, float speed, float dirDeg, float gust, float turb)) \
    X(void, SetMoon, (int on, float intensity, float r, float g, float b, float size, float phase, float glow, float stars)) \
    X(void, SetTornado, (int on, float radius, float height, float speed, float debris, float intensity)) \
    X(void, SetTornadoExt, (int follow, float travel, float power, float cr, float cg, float cb, float windX, float windZ)) \
    X(void, SetStorm, (int on, int type, float size, float eye, float intensity, float spin, float dark, float x, float z)) \
    X(void, SetWeatherFog, (int on, float density, float height, float noise, float wind, float scatter)) \
    X(void, SetTime, (int on, float scale, int paused, int reverse, int loop, float duration, const float* pts, int n)) \
    X(void, SetEmitterParams, (float rate, float speed, float spread, float gravity, float lifetime, float size, const float* colorStart, const float* colorEnd, int additive, int collide)) \
    X(void, SetEmitterPosition, (float x, float y, float z)) \
    X(void, SetEmitterState, (int enabled, int playing)) \
    X(void, ResetParticles, ()) \
    X(int, GetParticleStats, (float* minXYZ, float* maxXYZ)) \
    X(void, SetParticleCloud, (int slot, const float* data, int count, int additive)) \
    /* mesh readback (Edit Mode, Sculpt, weight paint) */ \
    X(int, GetEntityPoly, (const char* id, float* verts, int vcap, int* faceSizes, int fcap, int* indices, int icap, unsigned char* vsel, int* vcount, int* fcount, int* icount)) \
    X(int, GetEntityMesh, (const char* id, float* verts, int vcap, int* faces, int fcap, int* vcount, int* fcount)) \
    X(int, GetEntityMask, (const char* id, float* out, int cap)) \
    /* Edit Mode */ \
    X(int, EnterEditMode, (const char* id)) \
    X(void, ExitEditMode, ()) \
    X(int, EditGetInfo, (int* out9)) \
    X(void, EditSetSelectMode, (int mode)) \
    X(int, EditSelectAt, (float x, float y, int extend, int loop)) \
    X(void, EditBoxBegin, (float x, float y)) \
    X(void, EditBoxUpdate, (float x, float y)) \
    X(int, EditBoxEnd, (int mode)) \
    X(void, EditSelectAll, (int action)) \
    X(int, EditTransformBegin, (int key, float x, float y)) \
    X(void, EditTransformAxis, (int axis)) \
    X(void, EditModalNumeric, (float value, int on)) \
    X(void, EditModalUpdate, (float x, float y)) \
    X(void, EditModalConfirm, ()) \
    X(void, EditModalCancel, ()) \
    X(int, EditExtrude, (float x, float y)) \
    X(int, EditInsetBegin, (float x, float y, int individual)) \
    X(int, EditBevelBegin, (float x, float y)) \
    X(int, EditLoopCutBegin, (float x, float y, int cuts)) \
    X(int, EditOp, (int code, float a, float b, float c, float d)) \
    X(void, EditKnifeSet, (const float* pts, int count, float mx, float my, int active)) \
    X(int, EditKnifeCut, (const float* pts, int count, int through)) \
    X(void, EditSetProportional, (int on, float radius, float x, float y)) \
    /* Sculpt */ \
    X(void, SetSculptParams, (int brush, float radius, float strength, int falloff, int symmetry, float autosmooth, int frontOnly)) \
    X(int, SculptStroke, (int phase, float x, float y, int invert, int smooth)) \
    X(int, SculptMaskOp, (int op)) \
    X(int, SetBrushCursor, (float x, float y, float radius)) \
    X(void, SetSculptMode, (int on)) \
    /* Grease Pencil */ \
    X(int, GPPoint, (float x, float y, int plane, float* out3)) \
    X(int, GPHit, (float x, float y, float radius)) \
    X(void, SetGPStrokes, (const float* data, int count)) \
    /* offline render (F12) */ \
    X(int, RenderStart, (int w, int h, int samples, int bounces, float rx, float ry, float rw, float rh)) \
    X(int, RenderProgress, ()) \
    X(void, RenderCancel, ()) \
    X(int, RenderResult, (void* rgba, int w, int h)) \
    X(int, RenderResultLinear, (void* rgbf, int w, int h)) \
    /* GAME: the sea, the tornado and the Time object as game physics sees them */ \
    X(int, QueryWater, (float x, float z, float* surfaceY)) \
    X(int, GetTornado, (float* out8)) \
    X(float, GetTimeSpeed, ()) \
    /* read-only state for the HENGINE renderer (E2) */ \
    X(int, GetEntityState, (const char* id, float* out24)) \
    X(int, GetEntityDrawData, (const char* id, float* out, int cap)) \
    X(void, GetViewState, (float* out48)) \
    X(int, GetEntityExtra, (const char* id, float* out16)) \
    X(int, GetLightIcon, (int kind, unsigned char* rgba, int cap, int* w, int* h)) \
    X(void, GetOverlayState, (float* out24)) \
    X(void, GetSkyState, (float* out64)) \
    X(int, GetSkyNoise, (unsigned char* rgba, int cap, int* dim)) \
    X(void, GetShadowState, (float* out20)) \
    X(int, GetEntityTexture, (const char* id, int slot, unsigned char* rgba, int cap, int* w, int* h, unsigned int* rev))

struct ViewportApi {
    LibHandle dll = nullptr;
#define HZ_VP_MEMBER(ret, name, params) ret(*name) params = nullptr;
    HZ_VIEWPORT_EXPORTS(HZ_VP_MEMBER)
#undef HZ_VP_MEMBER

    bool Loaded() const { return dll != nullptr; }
    // any export by its full name (Volcane_Viewport_*, HENGINE_Viewport_*, or commands ported later); null when missing
#ifdef _WIN32
    template <class F> F Get(const char* name) const { return dll ? reinterpret_cast<F>(GetProcAddress(dll, name)) : nullptr; }
#else
    template <class F> F Get(const char* name) const { return dll ? reinterpret_cast<F>(FindSym(dll, name)) : nullptr; }
#endif
};

extern ViewportApi g_vp;

// Loads HENGINEViewport.dll from the host's own folder (the editor's Binaries) the first time; true when it is loaded.
bool LoadViewportApi(std::string* err = nullptr);

// E5 native mode: fills the table from libHENGINERender's HR_Vp_<name> exports instead (HENGINEViewport is never loaded).
// Frame exports stay null: native frames are drawn by HR_Render.
void BindNativeViewportApi(LibHandle renderLib);

}  // namespace hz
