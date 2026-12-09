// HENGINE Core - viewport input in Object Mode (ported from scripts/__boot__.py: wnd_proc, viewport_key, grab_wrap,
// pan_chord_input, _mouse_orbit).
//
//   middle drag      orbit (0.4 deg / px), Shift = pan, Ctrl = zoom; left + right drag = pan
//   wheel            mouse notches: eased zoom glide; precision touchpad: two fingers orbit, Shift pans, Ctrl / pinch zooms
//   left click       pick / select (Shift adds), gizmo drag, box select; double click flies to the object
//   G / R / S        move / rotate / scale with the mouse, X / Y / Z lock an axis, click / Enter confirm, Esc / right click cancel
//   numpad           view presets (Ctrl = opposite side), 0 = camera view, Ctrl+Alt+0 = camera to view
//   editor keys      Tab, Ctrl+Z/Y/S/O, Ctrl+P, Space, F12, I and the arrows, Delete, Ctrl/Shift+D go to the editor ("editor_shortcut")
//
//   Edit Mode        left click selects (Shift extends, Alt loops), drag box selects, keys go to EditKey (hz_modes.cpp)
//   Sculpt Mode      left drag strokes the brush (Ctrl inverts, Shift smooths), Blender's brush keys
//   Grease Pencil    left drag draws / erases while the editor's Draw / Erase tool is on
//
//   GAME (playing)   keys go to the scripts (Ctrl+P stops, Numpad 0 toggles the camera), the wheel counts for input.scroll
#include "hz_input.h"

#include <cmath>
#include <cstdio>

#include "hz_game.h"
#include "hz_modes.h"
#include "hz_nav.h"
#include "hz_state.h"
#include "hz_viewport_api.h"

namespace hz {

static int XOf(LPARAM lp) { return (int)(short)LOWORD(lp); }
static int YOf(LPARAM lp) { return (int)(short)HIWORD(lp); }

// ── continuous grab (Blender): while the mouse drives a tool or the camera, the cursor wraps at the viewport edge and the
// handlers see "virtual" coordinates that keep going ──
static int g_grabOffX = 0, g_grabOffY = 0;
static bool g_warpPending = false, g_warpHaveV = false;
static int g_warpToX = 0, g_warpToY = 0, g_warpVX = 0, g_warpVY = 0;
static double g_warpT = 0.0;

static bool GrabActive() {
    return g_state.mDown || g_state.panChord || g_state.keyboardTransform || g_state.draggingGizmo || (g_state.editOn && g_state.editModal);
}

static void GrabWrap(HWND hwnd, int& x, int& y) {
#ifdef _WIN32
    if (!GrabActive()) {
        g_grabOffX = g_grabOffY = 0;
        g_warpPending = g_warpHaveV = false;
        return;
    }
    RECT rc;
    GetClientRect(hwnd, &rc);
    // after a warp, moves already queued still carry the old edge position: skip them until the move from the new place arrives
    if (g_warpPending) {
        bool stale = std::abs(x - g_warpToX) > rc.right / 2 || std::abs(y - g_warpToY) > rc.bottom / 2;
        if (!stale || NowSeconds() - g_warpT > 0.05) g_warpPending = false;
        else if (g_warpHaveV) { x = g_warpVX; y = g_warpVY; return; }
    }
    int w = rc.right, h = rc.bottom, nx = x, ny = y;
    if (w > 16) { if (x <= 1) nx = w - 3; else if (x >= w - 2) nx = 2; }
    if (h > 16) { if (y <= 1) ny = h - 3; else if (y >= h - 2) ny = 2; }
    if (nx != x || ny != y) {
        POINT pt{nx, ny};
        ClientToScreen(hwnd, &pt);
        SetCursorPos(pt.x, pt.y);
        g_grabOffX -= nx - x;
        g_grabOffY -= ny - y;
        g_warpPending = true; g_warpToX = nx; g_warpToY = ny; g_warpT = NowSeconds();
    }
    // the grab-space position is the one at the cursor's new place: the step across the wrap is zero
    g_warpVX = nx + g_grabOffX; g_warpVY = ny + g_grabOffY; g_warpHaveV = true;
    x = g_warpVX; y = g_warpVY;
#else
    (void)hwnd; (void)x; (void)y;
#endif
}

#ifndef _WIN32
static inline void SetCapture(HWND) {}
static inline void ReleaseCapture() {}
#endif

// left + right held together and dragged = pan; whatever the first button started is cancelled
static bool PanChordInput(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    bool both = (wp & (MK_LBUTTON | MK_RBUTTON)) == (MK_LBUTTON | MK_RBUTTON);
    if ((msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN) && both && !g_state.panChord) {
        g_state.panChord = true;
        g_state.lastX = XOf(lp); g_state.lastY = YOf(lp);
        if (g_state.draggingGizmo) {
            if (g_vp.CancelGizmo) g_vp.CancelGizmo();
            g_state.draggingGizmo = false;
            EmitTransform();
        }
        ObjectTransformEnd(false);
        g_state.lDown = g_state.rDown = false;
        SetCapture(hwnd);
        return true;
    }
    if (!g_state.panChord) return false;
    if (msg == WM_MOUSEMOVE) {
        int x = XOf(lp), y = YOf(lp);
        if (both && g_vp.PanCamera) g_vp.PanCamera((x - g_state.lastX) * 0.005f, -(y - g_state.lastY) * 0.005f);
        g_state.lastX = x; g_state.lastY = y;
        return true;
    }
    if (msg == WM_LBUTTONUP || msg == WM_RBUTTONUP || msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN) {
        if ((wp & (MK_LBUTTON | MK_RBUTTON)) == 0 && (msg == WM_LBUTTONUP || msg == WM_RBUTTONUP)) {
            g_state.panChord = false;
            ReleaseCapture();
        }
        return true;
    }
    return false;
}

std::string VkName(int vk) {
    if (vk >= 0x41 && vk <= 0x5A) return std::string(1, (char)vk);
    if (vk >= 0x30 && vk <= 0x39) return std::string("D") + (char)vk;
    if (vk >= 0x60 && vk <= 0x69) return "NumPad" + std::to_string(vk - 0x60);
    switch (vk) {
    case 0x1B: return "Escape"; case 0x0D: return "Return"; case 0x20: return "Space"; case 0x08: return "Back";
    case 0x2E: return "Delete"; case 0x09: return "Tab"; case 0xBE: return "OemPeriod"; case 0xBD: return "OemMinus";
    case 0xBB: return "OemPlus"; case 0x6E: return "Decimal"; case 0x6D: return "Subtract"; case 0x6B: return "Add";
    case 0xDB: return "OemOpenBrackets"; case 0xDD: return "OemCloseBrackets"; case 0x7B: return "F12";
    case 0x25: return "Left"; case 0x26: return "Up"; case 0x27: return "Right"; case 0x28: return "Down";
    }
    return "";
}

static void EditorShortcut(const std::string& key, bool shift, bool ctrl, bool alt) {
    Emit("{\"type\": \"editor_shortcut\", \"key\": " + hzjson::Quote(key) + ", \"shift\": " + (shift ? "true" : "false") +
         ", \"ctrl\": " + (ctrl ? "true" : "false") + ", \"alt\": " + (alt ? "true" : "false") + "}");
}

// Keys the editor owns (undo, save, playback, Tab, ...) go to it as "editor_shortcut"; true when handled here.
static bool ViewportKey(int vk) {
    std::string name = VkName(vk);
    bool shift = KeyDown(VK_SHIFT), ctrl = KeyDown(VK_CONTROL), alt = KeyDown(VK_MENU);
    bool modal = g_state.editModal;
    if (name == "F12") { EditorShortcut("F12", shift, ctrl, alt); return true; }
    if (ctrl && alt && name == "Q" && !modal) { EditorShortcut("Q", shift, true, true); return true; }
    if (alt && name == "P" && !modal) { EditorShortcut("P", shift, ctrl, true); return true; }
    if (ctrl && name == "P" && !alt && !modal) { EditorShortcut("P", shift, true, false); return true; }   // GAME playback / Set Parent
    if (name == "Space" && !(ctrl || alt || shift) && !modal) { EditorShortcut("Space", false, false, false); return true; }
    if (name == "Tab" && !(ctrl || alt)) { EditorShortcut("Tab", shift, false, false); return true; }
    if (ctrl && (name == "Z" || name == "Y" || name == "S" || name == "O") && !modal) { EditorShortcut(name, shift, true, alt); return true; }
    if (!g_state.editOn && g_state.sculptOn && SculptAvailable() && !name.empty() && SculptKey(name, shift, ctrl, alt)) return true;
    if (!g_state.editOn && !g_state.sculptOn && !ctrl &&
        (name == "I" || name == "Space" || name == "Left" || name == "Right" || name == "Up" || name == "Down")) {
        EditorShortcut(name, shift, ctrl, alt);   // Blender's animation keys belong to the editor
        return true;
    }
    if (!g_state.editOn) {
        if (((ctrl || shift) && name == "D") || (name == "Delete" && !(ctrl || alt || shift))) {
            EditorShortcut(name, shift, name == "D" ? true : ctrl, alt);
            return true;
        }
        return false;
    }
    // Edit Mode: the numpad keeps its view presets (emulated top-row digits too) unless a tool is reading typed numbers
    bool numpad = name.rfind("NumPad", 0) == 0 ||
                  (g_state.emulateNumpad && name.size() == 2 && name[0] == 'D' && isdigit((unsigned char)name[1]));
    if (name.empty() || (numpad && !modal)) return false;
    EditKey(name, shift, ctrl, alt);
    return true;
}

static bool IsNumpad(int vk, int digit) { return vk == 0x60 + digit || (g_state.emulateNumpad && vk == 0x30 + digit); }

static void ViewPreset(int preset, const char* name) {
    if (g_vp.SetViewPreset) g_vp.SetViewPreset(preset);
    EmitLog(std::string("[EDITOR] Viewpoint preset: ") + name);
}

static bool IsBuiltinNode(const std::string& id) {
    static const char* ids[] = {"SceneRoot", "CameraNode", "LightNode", "SkyNode", "RainNode", "SnowNode", "LightningNode", "FogNode",
                                "WindNode", "MoonNode", "GravityNode", "TornadoNode", "StormNode", "TimeNode"};
    for (const char* b : ids) if (id == b) return true;
    return false;
}

static void PickAndSelect(int x, int y) {
    char out[128] = {};
    if (g_vp.PickEntity) g_vp.PickEntity((float)x, (float)y, out, (int)sizeof out);
    g_state.selected = ClickSelect(out, KeyDown(VK_SHIFT));
    EmitEntityTransform("selection_update", g_state.selected);
}

static void GizmoDragStep(int x, int y) {
    if (!g_vp.DragGizmo || g_state.selected.empty()) return;
    ApplySnap();
    g_vp.DragGizmo((float)x, (float)y);
    EmitEntityTransform("transform_update", g_state.selected);
}

bool HandleViewportInput(HWND hwnd, UINT msg, WPARAM wp, LPARAM& lp, LRESULT& result) {
    if (!g_vp.Loaded()) return false;
    StateLock lock(g_stateMutex);
    result = 0;

    if (msg == WM_MOUSEMOVE) {   // continuous grab: the handlers below see grab-space coordinates
        int x = XOf(lp), y = YOf(lp);
        GrabWrap(hwnd, x, y);
        lp = MAKELPARAM((WORD)(short)x, (WORD)(short)y);
    }

    if (msg == WM_LBUTTONDBLCLK) {   // arrives instead of the second button down: the click itself, then fly to the object
        LRESULT r;
        HandleViewportInput(hwnd, WM_LBUTTONDOWN, wp, lp, r);
        const std::string& id = g_state.selected;
        if (g_vp.FocusEntity && !g_state.editOn && !g_state.sculpting && !g_state.sculptOn && !g_state.draggingGizmo && !g_state.panChord &&
            !g_state.playing && !id.empty() && !IsBuiltinNode(id) &&
            g_vp.FocusEntity(id.c_str()))
            Emit("{\"type\": \"gizmo_status\", \"status\": " + hzjson::Quote("View: " + id) + "}");
        return true;
    }

    if ((msg == WM_MOUSEMOVE || msg == WM_LBUTTONDOWN || msg == WM_LBUTTONUP || msg == WM_RBUTTONDOWN || msg == WM_RBUTTONUP) &&
        !g_state.playing && PanChordInput(hwnd, msg, wp, lp))
        return true;
    if (g_state.playing && GameWindowInput(msg, wp, lp, result)) return true;   // keys for scripts, the hidden cursor, the wheel

    if (g_state.gpActive && (msg == WM_MOUSEMOVE || msg == WM_LBUTTONDOWN || msg == WM_LBUTTONUP) && GPInput(msg, lp)) {
        if (msg == WM_LBUTTONDOWN) SetCapture(hwnd);
        else if (msg == WM_LBUTTONUP) ReleaseCapture();
        return true;
    }

    // ── Edit Mode mouse (the middle button still navigates) ──
    if (g_state.editOn && EditAvailable()) {
        if (msg == WM_LBUTTONDOWN) {
            int x = XOf(lp), y = YOf(lp);
            g_state.lastX = x; g_state.lastY = y;
            g_state.lDown = true;
            SetCapture(hwnd);
            EditMouseDown((float)x, (float)y, (wp & MK_SHIFT) != 0, (wp & MK_CONTROL) != 0, KeyDown(VK_MENU));
            return true;
        }
        if (msg == WM_LBUTTONUP) {
            g_state.lDown = false;
            ReleaseCapture();
            EditMouseUp((float)XOf(lp), (float)YOf(lp));
            return true;
        }
        if (msg == WM_MOUSEMOVE && !g_state.mDown && !g_state.rDown) {
            int x = XOf(lp), y = YOf(lp);
            EditMouseMove((float)x, (float)y, g_state.lDown);
            g_state.lastX = x; g_state.lastY = y;
            return true;
        }
    }
    if (g_state.editOn && g_state.editModal && msg == WM_RBUTTONDOWN) { EditEndModal(false); return true; }   // right click cancels the tool

    switch (msg) {
    case WM_KEYDOWN:
    case WM_SYSKEYDOWN: {
        int vk = (int)wp;
        if (ViewportKey(vk)) return true;
        if (msg == WM_SYSKEYDOWN) {
            if (IsNumpad(vk, 0)) { CameraKey(KeyDown(VK_CONTROL), true); return true; }   // Alt(+Ctrl)+Numpad 0
            return false;
        }
        bool ctrl = KeyDown(VK_CONTROL);
        if (IsNumpad(vk, 0)) { CameraKey(ctrl, KeyDown(VK_MENU)); return true; }
        if (IsNumpad(vk, 1)) { ViewPreset(ctrl ? 2 : 1, ctrl ? "BACK" : "FRONT"); return true; }
        if (IsNumpad(vk, 3)) { ViewPreset(ctrl ? 6 : 5, ctrl ? "LEFT" : "RIGHT"); return true; }
        if (IsNumpad(vk, 7)) { ViewPreset(ctrl ? 4 : 3, ctrl ? "BOTTOM" : "TOP"); return true; }
        if (vk == 'G' || vk == 'R' || vk == 'S') {
            float cx, cy;
            if (!RealCursor(cx, cy)) { cx = (float)g_state.lastX; cy = (float)g_state.lastY; }
            g_state.lastX = (int)cx; g_state.lastY = (int)cy;
            ObjectTransformBegin(vk == 'G' ? "move" : vk == 'R' ? "rotate" : "scale", cx, cy);
            return true;
        }
        if (vk == 'Q') {
            if (g_vp.SetGizmoMode) g_vp.SetGizmoMode("none");
            g_state.keyboardTransform = false;
            ReleaseCapture();
            Emit("{\"type\": \"gizmo_mode_update\", \"mode\": \"none\"}");
            return true;
        }
        if (vk == 'X' || vk == 'Y' || vk == 'Z') {
            char axis[2] = {(char)vk, 0};
            if (g_vp.SetGizmoAxis) g_vp.SetGizmoAxis(axis);
            return true;
        }
        if (vk == VK_ESCAPE) { ObjectTransformEnd(false); return true; }
        if (vk == VK_RETURN) { ObjectTransformEnd(true); return true; }
        return false;
    }

    case WM_MBUTTONDOWN:
        g_state.mDown = true;
        g_state.lastX = XOf(lp); g_state.lastY = YOf(lp);
        SetCapture(hwnd);
        return true;
    case WM_MBUTTONUP:
        g_state.mDown = false;
        ReleaseCapture();
        return true;

    case WM_LBUTTONDOWN: {
        int x = XOf(lp), y = YOf(lp);
        g_state.lastX = x; g_state.lastY = y;
        if (ObjectTransformEnd(true)) return true;
        if (SculptBegin((float)x, (float)y, (wp & MK_CONTROL) != 0, (wp & MK_SHIFT) != 0)) {   // Ctrl inverts, Shift smooths
            SetCapture(hwnd);
            return true;
        }
        g_state.lDown = true;
        SetCapture(hwnd);
        if (g_vp.CheckOrientationGizmoHit && g_vp.CheckOrientationGizmoHit((float)x, (float)y)) {
            g_state.lDown = false;
            ReleaseCapture();
            return true;
        }
        if (g_vp.CheckGizmoHit && g_vp.CheckGizmoHit((float)x, (float)y)) {
            g_state.draggingGizmo = true;
            Emit("{\"type\": \"gizmo_status\", \"status\": \"Gizmo Drag Active\"}");
        } else {
            g_state.draggingGizmo = false;
            g_state.boxDown = true; g_state.boxOn = false; g_state.boxX = x; g_state.boxY = y;   // a drag from here becomes a box select
            PickAndSelect(x, y);
        }
        return true;
    }

    case WM_LBUTTONUP:
        g_state.lDown = false;
        ReleaseCapture();
        if (g_state.sculpting) { SculptEnd(); return true; }
        if (!g_state.draggingGizmo && BoxSelectEnd()) return true;
        if (g_state.draggingGizmo) {
            if (g_vp.ReleaseGizmo) g_vp.ReleaseGizmo();
            EmitExtraTransforms();
            g_state.draggingGizmo = false;
            if (!g_state.selected.empty()) EmitEntityTransform("transform_update", g_state.selected);
        }
        return true;

    case WM_RBUTTONDOWN:
        g_state.lastX = XOf(lp); g_state.lastY = YOf(lp);
        if (ObjectTransformEnd(false)) return true;
        g_state.rDown = true;
        SetCapture(hwnd);
        return true;
    case WM_RBUTTONUP:
        g_state.rDown = false;
        ReleaseCapture();
        return true;

    case WM_MOUSEMOVE: {
        int x = XOf(lp), y = YOf(lp);
        if (g_state.sculpting) {
            SculptMove((float)x, (float)y);
            g_state.lastX = x; g_state.lastY = y;
            return true;
        }
        SculptHover((float)x, (float)y);
        if (g_state.mDown || (wp & MK_MBUTTON)) {
            int dx = x - g_state.lastX, dy = y - g_state.lastY;
            g_state.lastX = x; g_state.lastY = y;
            if (wp & MK_SHIFT) { if (g_vp.PanCamera) g_vp.PanCamera(dx * 0.005f, -dy * 0.005f); }
            else if (wp & MK_CONTROL) { if (g_vp.ZoomCamera) g_vp.ZoomCamera(-dy * 0.02f); }
            else NavFeed(0.0f, 0.0f, -dx * 0.4f, -dy * 0.4f);   // 0.4 deg per pixel: Blender's turntable sensitivity
        } else if (g_state.keyboardTransform) {
            GizmoDragStep(x, y);
            g_state.lastX = x; g_state.lastY = y;
        } else if (g_state.lDown && !g_state.draggingGizmo && BoxSelectMove(x, y)) {
            g_state.lastX = x; g_state.lastY = y;
        } else {
            if (g_state.lDown && g_state.draggingGizmo) GizmoDragStep(x, y);
            g_state.lastX = x; g_state.lastY = y;
        }
        return true;
    }

    case WM_INPUT:
        TouchpadInput(lp);
        return false;   // DefWindowProc must still see WM_INPUT

    case WM_MOUSEWHEEL:
    case WM_MOUSEHWHEEL: {
        int delta = GET_WHEEL_DELTA_WPARAM(wp);
        bool ctrl = (wp & MK_CONTROL) != 0, shift = (wp & MK_SHIFT) != 0;   // a trackpad pinch arrives as Ctrl + wheel
        bool trackpad = delta % 120 != 0;    // a mouse wheel steps in multiples of 120; a precision trackpad sends in-between deltas
        // the raw touchpad contacts move the view: these scroll messages are the same swipe again (and Windows' momentum)
        if (trackpad && !ctrl && TouchpadHasRaw()) return true;
        if (trackpad && NowSeconds() - TouchpadLastPanTime() < 0.3) return true;
        if (shift && !ctrl) {
            if (msg == WM_MOUSEHWHEEL) NavFeed(-delta * 0.004f, 0.0f);   // two-finger sideways
            else NavFeed(0.0f, -delta * 0.004f);                         // two-finger up / down
        } else if (msg == WM_MOUSEHWHEEL) {
            if (!ctrl) NavFeed(0.0f, 0.0f, delta * 0.1f, 0.0f);          // two-finger sideways: orbit left / right
        } else if (trackpad && !ctrl) {
            NavFeed(0.0f, 0.0f, 0.0f, -delta * 0.1f);                    // two-finger up / down: orbit up / down
        } else if (trackpad) {
            NavFeed(0.0f, 0.0f, 0.0f, 0.0f, delta * 0.03f);              // Ctrl + trackpad: 1:1 per refresh
        } else {
            WheelZoomFeed(delta * 0.005f);                               // mouse wheel notch: 180 ms ease-out glide
        }
        return true;
    }
    }
    return false;
}

}  // namespace hz
