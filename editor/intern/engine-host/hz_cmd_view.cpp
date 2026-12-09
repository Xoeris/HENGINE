// HENGINE Core - the editor's view, navigation, selection, gizmo and scene camera commands (ported from scripts/__boot__.py).
#include <cmath>
#include <cstdio>
#include <string>

#include "hz_input.h"
#include "hz_game.h"
#include "hz_hrender.h"
#include "hz_ipc.h"
#include "hz_modes.h"
#include "hz_nav.h"
#include "hz_state.h"
#include "hz_viewport_api.h"

namespace hz {

using hzjson::Value;

static std::string Num(double v) {
    char buf[32];
    std::snprintf(buf, sizeof buf, "%.9g", v);
    return buf;
}

void RegisterViewCommands() {
    // ── navigation forwarded by the editor (its own mouse / touch handling) ──
    Register("ipc_mouse_pan", [](const Value& m) {
        if (g_vp.PanCamera) g_vp.PanCamera((float)(m.Num("dx", 0) * 0.005), (float)(-m.Num("dy", 0) * 0.005));
    });
    Register("ipc_mouse_rotate", [](const Value& m) {   // drag right -> the scene turns right, like Blender
        if (g_vp.OrbitCamera) g_vp.OrbitCamera((float)(-m.Num("dx", 0) * 0.2), (float)(-m.Num("dy", 0) * 0.2));
    });
    Register("ipc_touch_pan", [](const Value& m) {
        if (g_vp.PanCamera) g_vp.PanCamera((float)(m.Num("dx", 0) * 0.005), (float)(-m.Num("dy", 0) * 0.005));
    });
    Register("ipc_touch_rotate", [](const Value& m) {
        if (g_vp.OrbitCamera) g_vp.OrbitCamera((float)(-m.Num("dx", 0) * 0.2), 0.0f);
    });
    Register("ipc_touch_zoom_drag", [](const Value& m) { if (g_vp.ZoomCamera) g_vp.ZoomCamera((float)(-m.Num("dy", 0) * 0.02)); });
    Register("ipc_mouse_zoom_drag", [](const Value& m) { if (g_vp.ZoomCamera) g_vp.ZoomCamera((float)(-m.Num("dy", 0) * 0.02)); });
    Register("ipc_touch_pinch", [](const Value& m) { if (g_vp.ZoomCamera) g_vp.ZoomCamera((float)(m.Num("span_delta", 0) * 0.05)); });
    Register("ipc_mouse_zoom", [](const Value& m) {
        double delta = m.Num("delta", 0);
        if (std::fmod(delta, 120.0) == 0.0) WheelZoomFeed((float)(delta * 0.005));   // wheel notches: the 180 ms ease-out glide
        else NavFeed(0.0f, 0.0f, 0.0f, 0.0f, (float)(delta * 0.005));               // precision wheel / touchpad: 1:1 per refresh
    });

    // ── gizmo ──
    Register("ipc_gizmo_mode", [](const Value& m) {
        std::string mode = m.Str("mode", "none");
        {
            StateLock lock(g_stateMutex);
            g_state.gizmoTool = (mode == "move" || mode == "rotate" || mode == "scale") ? mode : "none";
        }
        if (g_vp.SetGizmoMode) g_vp.SetGizmoMode(mode.c_str());
        std::string up = mode;
        for (char& c : up) c = (char)toupper((unsigned char)c);
        Emit("{\"type\": \"gizmo_status\", \"status\": " + hzjson::Quote("Gizmo Active: " + up) + "}");
    });
    Register("ipc_gizmo_axis", [](const Value& m) { if (g_vp.SetGizmoAxis) g_vp.SetGizmoAxis(m.Str("axis", "").c_str()); });
    Register("ipc_gizmo_cancel", [](const Value&) {
        if (!g_vp.CancelGizmo) return;
        g_vp.CancelGizmo();
        StateLock lock(g_stateMutex);
        if (!g_state.selected.empty()) EmitEntityTransform("transform_update", g_state.selected);
    });
    Register("ipc_gizmo_confirm", [](const Value&) { if (g_vp.ConfirmGizmo) g_vp.ConfirmGizmo(); });
    Register("ipc_gizmo_mode_drag", [](const Value& m) {   // a direct gizmo drag without a click first
        StateLock lock(g_stateMutex);
        if (!g_vp.DragGizmo || g_state.selected.empty()) return;
        ApplySnap();
        g_vp.DragGizmo((float)m.Num("x", 0), (float)m.Num("y", 0));
        EmitEntityTransform("transform_update", g_state.selected);
    });

    // ── left / right mouse forwarded by the editor (Object Mode) ──
    Register("ipc_left_mouse_down", [](const Value& m) {
        StateLock lock(g_stateMutex);
        float x = (float)m.Num("x", 0), y = (float)m.Num("y", 0);
        if (g_state.editOn) { EditMouseDown(x, y, m.Truthy("shift", false), m.Truthy("ctrl", false), m.Truthy("alt", false)); return; }
        if (g_state.keyboardTransform) { ObjectTransformEnd(true); return; }
        if (SculptBegin(x, y, m.Truthy("ctrl", false), m.Truthy("shift", false))) return;
        if (g_vp.CheckOrientationGizmoHit && g_vp.CheckOrientationGizmoHit(x, y)) return;
        if (g_vp.CheckGizmoHit && g_vp.CheckGizmoHit(x, y)) {
            g_state.draggingGizmo = true;
            Emit("{\"type\": \"gizmo_status\", \"status\": \"Gizmo Drag Active\"}");
            return;
        }
        g_state.draggingGizmo = false;
        g_state.boxDown = true;
        g_state.boxOn = false;
        g_state.boxX = (int)x;
        g_state.boxY = (int)y;
        char out[128] = {};
        if (g_vp.PickEntity) g_vp.PickEntity(x, y, out, (int)sizeof out);
        g_state.selected = ClickSelect(out, m.Truthy("shift", false));
        EmitEntityTransform("selection_update", g_state.selected);
    });
    Register("ipc_left_mouse_move", [](const Value& m) {
        StateLock lock(g_stateMutex);
        float x = (float)m.Num("x", 0), y = (float)m.Num("y", 0);
        if (g_state.editOn) { EditMouseMove(x, y, true); return; }
        if (g_state.sculpting) { SculptMove(x, y); return; }
        if (!g_state.draggingGizmo) {
            if (g_state.boxDown) BoxSelectMove((int)x, (int)y);
            return;
        }
        if (!g_vp.DragGizmo || g_state.selected.empty()) return;
        ApplySnap();
        g_vp.DragGizmo(x, y);
        EmitEntityTransform("transform_update", g_state.selected);
    });
    Register("ipc_left_mouse_up", [](const Value& m) {
        StateLock lock(g_stateMutex);
        if (g_state.editOn) { EditMouseUp((float)m.Num("x", 0), (float)m.Num("y", 0)); return; }
        if (g_state.sculpting) { SculptEnd(); return; }
        if (!g_state.draggingGizmo) {
            BoxSelectEnd();
            return;
        }
        if (g_vp.ReleaseGizmo) g_vp.ReleaseGizmo();
        EmitExtraTransforms();
        g_state.draggingGizmo = false;
        if (!g_state.selected.empty()) EmitEntityTransform("transform_update", g_state.selected);
    });
    Register("ipc_right_mouse_down", [](const Value&) {
        StateLock lock(g_stateMutex);
        if (g_state.editOn) EditEndModal(false);   // right click cancels a running tool
        else ObjectTransformEnd(false);            // ... or G / R / S
    });

    // ── selection / transform ──
    Register("ipc_select_entity", [](const Value& m) {
        std::string ids = m.Str("entity_id", "");
        StateLock lock(g_stateMutex);
        g_state.selected = ids;
        if (g_vp.SetSelection) g_vp.SetSelection(ids.c_str());
        else if (g_vp.SelectEntity) g_vp.SelectEntity(ids.c_str());
        if (ids.empty()) return;
        size_t nl = ids.find('\n');
        std::string active = nl == std::string::npos ? ids : ids.substr(0, nl);
        g_state.selected = active;
        EmitEntityTransform("selection_update", active);
        if (nl != std::string::npos || g_vp.SetSelection) {
            std::string list = "[";
            size_t a = 0;
            bool first = true;
            while (a <= ids.size()) {
                size_t b = ids.find('\n', a);
                if (b == std::string::npos) b = ids.size();
                list += std::string(first ? "" : ", ") + hzjson::Quote(ids.substr(a, b - a));
                first = false;
                a = b + 1;
            }
            Emit("{\"type\": \"selection_multi\", \"ids\": " + list + "]}");
        }
    });
    Register("ipc_set_transform", [](const Value& m) {
        std::string id = m.Str("entity_id", "");
        double v[9] = {m.Num("px", 0), m.Num("py", 0), m.Num("pz", 0), m.Num("rx", 0), m.Num("ry", 0), m.Num("rz", 0),
                       m.Num("sx", 1), m.Num("sy", 1), m.Num("sz", 1)};
        if (g_vp.SetTransform)
            g_vp.SetTransform(id.c_str(), (float)v[0], (float)v[1], (float)v[2], (float)v[3], (float)v[4], (float)v[5], (float)v[6], (float)v[7], (float)v[8]);
        // echo back so the editor's last-known transforms stay in sync (inspector edits don't trigger gizmo updates)
        static const char* keys[9] = {"px", "py", "pz", "rx", "ry", "rz", "sx", "sy", "sz"};
        std::string o = "{\"type\": \"transform_update\", \"entity_id\": " + hzjson::Quote(id);
        for (int i = 0; i < 9; ++i) o += std::string(", \"") + keys[i] + "\": " + Num(v[i]);
        Emit(o + "}");
    });
    Register("ipc_orbit_around_selection", [](const Value& m) {
        if (g_vp.SetOrbitAroundSelection) g_vp.SetOrbitAroundSelection(m.Truthy("enabled", true) ? 1 : 0);
    });

    // ── view settings ──
    Register("ipc_set_view", [](const Value& m) {   // {"fov"?, "light_intensity"?, "camera": [tx, ty, tz, yaw, pitch, dist, fov, 0]?, "lens"?}
        const Value& d = m["data"];
        const Value& cam = d["camera"];
        float c[8] = {};
        bool hasCam = cam.IsArray() && cam.arr.size() >= 7;
        if (hasCam) {
            for (size_t i = 0; i < 8 && i < cam.arr.size(); ++i) c[i] = (float)cam.arr[i].Num(0);
            if (g_vp.SetCamera) g_vp.SetCamera(c);
        }
        float fov = d.Has("fov") ? (float)d.Num("fov", 50) : -1.0f;
        float lightI = d.Has("light_intensity") ? (float)d.Num("light_intensity", 1) : -1.0f;
        const Value& lens = d["lens"];   // [focal mm, clip start m, clip end m]
        float lensMm = -1.0f, clipStart = 0.01f, clipEnd = 1000.0f;
        if (lens.IsArray() && lens.arr.size() >= 3) {
            lensMm = (float)lens.arr[0].Num(50);
            clipStart = (float)lens.arr[1].Num(0.01);
            clipEnd = (float)lens.arr[2].Num(1000);
        }
        HrNativeSetView(hasCam ? c : nullptr, fov, lightI, lensMm, clipStart, clipEnd);
        if (fov > 0.0f && g_vp.SetFov) g_vp.SetFov(fov);
        if (lightI >= 0.0f && g_vp.SetLightIntensity) g_vp.SetLightIntensity(lightI);
        if (lensMm > 0.0f && g_vp.SetViewLens) g_vp.SetViewLens(lensMm, clipStart, clipEnd);
    });
    Register("ipc_set_view_preset", [](const Value& m) { if (g_vp.SetViewPreset) g_vp.SetViewPreset(m.Int("preset", 1)); });
    Register("ipc_set_render_mode", [](const Value& m) {
        int mode = m.Int("mode", 1);
        HrNativeSetRenderMode(mode);
        if (g_vp.SetRenderMode) g_vp.SetRenderMode(mode);
    });
    Register("ipc_set_render_scale", [](const Value& m) { if (g_vp.SetRenderScale) g_vp.SetRenderScale((float)m.Num("scale", 0.5)); });
    Register("ipc_set_uv_checker", [](const Value& m) { if (g_vp.SetUVChecker) g_vp.SetUVChecker(m.Truthy("on", false) ? 1 : 0); });
    Register("ipc_set_fog", [](const Value& m) {
        float rgb[3] = {1, 1, 1};
        const Value& c = m["color"];
        for (size_t i = 0; i < 3 && c.IsArray() && i < c.arr.size(); ++i) rgb[i] = (float)c.arr[i].Num(1);
        float density = (float)m.Num("density", 0.0);
        if (g_vp.SetFog) g_vp.SetFog(density, rgb);
        float rgb2[3] = {rgb[0], rgb[1], rgb[2]};
        if (auto f = g_vp.Get<void (*)(float, float*)>("Volcane_Viewport_SetFog")) f(density, rgb2);
    });
    Register("ipc_set_snap", [](const Value& m) {
        StateLock lock(g_stateMutex);
        if (m.Has("on")) g_state.snapOn = m.Truthy("on", false);
        if (m.Has("move")) g_state.snapMove = (float)m.Num("move", 1);
        if (m.Has("rot")) g_state.snapRot = (float)m.Num("rot", 15);
        if (m.Has("scale")) g_state.snapScale = (float)m.Num("scale", 0.1);
    });
    Register("ipc_set_input", [](const Value& m) {
        StateLock lock(g_stateMutex);
        if (m.Has("emulate_numpad")) g_state.emulateNumpad = m.Truthy("emulate_numpad", false);
    });
    // a key the editor received while the viewport did not have focus: handled as if pressed in the viewport
    Register("ipc_viewport_key", [](const Value& m) {
        int vk = m.Int("vk", 0);
        bool editOn;
        { StateLock lock(g_stateMutex); editOn = g_state.editOn; }
        if (!vk || editOn) return;
#ifdef _WIN32
        if (g_window.hwnd) PostMessageW(g_window.hwnd, WM_KEYDOWN, (WPARAM)vk, 0);
#else
        LPARAM lp = 0;
        LRESULT res = 0;
        HandleViewportInput(g_window.hwnd, WM_KEYDOWN, (WPARAM)vk, lp, res);
#endif
    });

    // ── the scene camera ──
    Register("ipc_set_camera", [](const Value& m) {
        const Value& d = m["data"];
        if (!g_vp.SetCameraView) return;
        float focal = (float)d.Num("focal", 50), sensor = (float)d.Num("sensor", 36), cs = (float)d.Num("clip_start", 0.1),
              ce = (float)d.Num("clip_end", 1000), fstop = (float)d.Num("fstop", 2.8), focus = (float)d.Num("focus", 5);
        int dof = d.Truthy("dof", false) ? 1 : 0, rx = d.Int("res_x", 1920), ry = d.Int("res_y", 1080);
        if (g_vp.SetCameraParamsFor) g_vp.SetCameraParamsFor(d.Str("id", "CameraNode").c_str(), focal, sensor, cs, ce, dof, fstop, focus, rx, ry);
        else if (g_vp.SetCameraParams) g_vp.SetCameraParams(focal, sensor, cs, ce, dof, fstop, focus, rx, ry);
        if (g_vp.SetCameraLock) g_vp.SetCameraLock(d.Truthy("lock", false) ? 1 : 0);
    });
    Register("ipc_set_active_camera", [](const Value& m) {
        if (g_vp.SetActiveCamera) g_vp.SetActiveCamera(m["data"].Str("id", "CameraNode").c_str());
    });
    Register("ipc_camera_view", [](const Value& m) {
        if (GamePlaying()) { PlayCameraToggle(false); return; }   // Numpad 0 toggles during play (debounced against the other paths)
        if (!g_vp.SetCameraView) return;
        g_vp.SetCameraView(m["data"].Int("mode", 2));
        CameraPoll();
    });
    Register("ipc_camera_to_view", [](const Value&) {
        StateLock lock(g_stateMutex);
        CameraKey(true, true);
    });
}

}  // namespace hz
