// HENGINE Core - selection, transform and camera helpers (ported from scripts/__boot__.py: emit_selection, set_selection,
// click_select, obj_box_*, obj_tf_*, emit_transform, apply_snap, camera_key / camera_poll, real_cursor).
#include "hz_state.h"

#include <cstdio>

#include "hz_viewport_api.h"

namespace hz {

EditorState g_state;
std::recursive_mutex g_stateMutex;

#ifdef _WIN32
bool KeyDown(int vk) { return (GetKeyState(vk) & 0x8000) != 0; }
void SetVirtualInput(const std::vector<int>&, int, int, bool, bool) {}
#else
static std::mutex g_vInputMutex;
static std::vector<int> g_vKeys;
static int g_vMouseX = 0, g_vMouseY = 0;
static bool g_vMouseInside = false;

void SetVirtualInput(const std::vector<int>& keys, int x, int y, bool hasPos, bool inside) {
    std::lock_guard<std::mutex> lock(g_vInputMutex);
    g_vKeys = keys;
    if (hasPos) {
        g_vMouseX = x;
        g_vMouseY = y;
        g_vMouseInside = inside;
    }
}

bool KeyDown(int vk) {
    std::lock_guard<std::mutex> lock(g_vInputMutex);
    for (int k : g_vKeys) {
        if (k == vk) return true;
        if (k == VK_CONTROL && (vk == VK_LCONTROL || vk == VK_RCONTROL)) return true;
    }
    return false;
}
#endif

static std::string Num(float v) {
    char buf[32];
    std::snprintf(buf, sizeof buf, "%.9g", (double)v);
    return buf;
}

void EmitEntityTransform(const char* type, const std::string& id) {
    float v[9] = {0, 0, 0, 0, 0, 0, 1, 1, 1};
    if (g_vp.GetTransform) g_vp.GetTransform(id.c_str(), &v[0], &v[1], &v[2], &v[3], &v[4], &v[5], &v[6], &v[7], &v[8]);
    static const char* keys[9] = {"px", "py", "pz", "rx", "ry", "rz", "sx", "sy", "sz"};
    std::string o = std::string("{\"type\": \"") + type + "\", \"entity_id\": " + hzjson::Quote(id);
    for (int i = 0; i < 9; ++i) o += std::string(", \"") + keys[i] + "\": " + Num(v[i]);
    Emit(o + "}");
}

static std::vector<std::string> SplitLines(const std::string& s) {
    std::vector<std::string> out;
    size_t a = 0;
    while (a <= s.size()) {
        size_t b = s.find('\n', a);
        if (b == std::string::npos) b = s.size();
        if (b > a) out.push_back(s.substr(a, b - a));
        a = b + 1;
    }
    return out;
}

std::vector<std::string> GetSelection() {
    if (!g_vp.GetSelection) return g_state.selected.empty() ? std::vector<std::string>{} : std::vector<std::string>{g_state.selected};
    std::string buf(8192, '\0');
    g_vp.GetSelection(&buf[0], (int)buf.size());
    buf.resize(std::char_traits<char>::length(buf.c_str()));
    return SplitLines(buf);
}

void SetSelection(const std::vector<std::string>& ids) {
    std::string active = ids.empty() ? "" : ids[0];
    g_state.selected = active;
    if (!g_vp.SetSelection) {   // an older viewport: one selected object
        if (g_vp.SelectEntity) g_vp.SelectEntity(active.c_str());
        EmitEntityTransform("selection_update", active);
        return;
    }
    std::string joined;
    for (size_t i = 0; i < ids.size(); ++i) joined += (i ? "\n" : "") + ids[i];
    g_vp.SetSelection(joined.c_str());
    EmitEntityTransform("selection_update", active);
    std::string list = "[";
    for (size_t i = 0; i < ids.size(); ++i) list += (i ? ", " : "") + hzjson::Quote(ids[i]);
    Emit("{\"type\": \"selection_multi\", \"ids\": " + list + "]}");
}

std::string ClickSelect(const std::string& picked, bool shift) {
    std::vector<std::string> cur = GetSelection(), ids;
    if (!shift) {
        if (!picked.empty()) ids.push_back(picked);
    } else if (picked.empty()) {
        ids = cur;
    } else if (!cur.empty() && cur[0] == picked) {
        ids.assign(cur.begin() + 1, cur.end());   // Shift+click on the active one removes it
    } else {
        ids.push_back(picked);                    // Shift+click adds it and makes it active
        for (const auto& c : cur) if (c != picked) ids.push_back(c);
    }
    SetSelection(ids);
    return ids.empty() ? "" : ids[0];
}

void EmitExtraTransforms() {
    if (!g_vp.SetSelection) return;
    auto sel = GetSelection();
    for (size_t i = 1; i < sel.size(); ++i) EmitEntityTransform("transform_record", sel[i]);
}

void EmitTransform() {
    EmitExtraTransforms();
    if (!g_state.selected.empty()) EmitEntityTransform("transform_update", g_state.selected);
}

void ApplySnap() {
    if (!g_vp.SetSnap) return;
    if (g_vp.SetPrecision) g_vp.SetPrecision(KeyDown(VK_SHIFT) ? 1 : 0);   // Shift = precision (a tenth of the movement)
    bool active = g_state.snapOn != KeyDown(VK_CONTROL);                     // Blender: Ctrl inverts the snap setting
    g_vp.SetSnap(active ? 1 : 0, g_state.snapMove, g_state.snapRot, g_state.snapScale);
}

bool ObjectTransformBegin(const char* tool, float x, float y) {
    if (!g_vp.SetGizmoMode || g_state.selected.empty()) return false;
    if (g_state.keyboardTransform) g_vp.CancelGizmo();   // another of G / R / S: restart from the original transform
    else g_state.tfPrevTool = g_state.gizmoTool;
    g_vp.SetGizmoMode(tool);
    g_vp.SetGizmoAxis("");
    g_vp.StartKeyboardTransform("VIEW", x, y);
    g_state.keyboardTransform = true;
    std::string up = tool;
    for (char& c : up) c = (char)toupper((unsigned char)c);
    Emit("{\"type\": \"gizmo_status\", \"status\": " + hzjson::Quote(up + " - X/Y/Z to lock an axis, click/Enter to confirm, Esc/right click to cancel") + "}");
    return true;
}

bool ObjectTransformEnd(bool confirm) {
    if (!g_state.keyboardTransform) return false;
    g_state.keyboardTransform = false;
    if (g_vp.SetGizmoMode) {
        if (confirm) g_vp.ConfirmGizmo(); else g_vp.CancelGizmo();
        g_vp.SetGizmoMode(g_state.tfPrevTool.c_str());
        g_vp.SetGizmoAxis("");
    }
    EmitTransform();
    return true;
}

bool BoxSelectMove(int x, int y) {
    if (!g_state.boxDown || !g_vp.ObjectBoxEnd) return false;
    int dx = x - g_state.boxX, dy = y - g_state.boxY;
    if (!g_state.boxOn && dx * dx + dy * dy > 16) g_state.boxOn = true;
    if (g_state.boxOn) g_vp.ObjectBoxSet((float)g_state.boxX, (float)g_state.boxY, (float)x, (float)y, 1);
    return g_state.boxOn;
}

bool BoxSelectEnd() {
    bool wasOn = g_state.boxOn;
    g_state.boxDown = g_state.boxOn = false;
    if (!wasOn || !g_vp.ObjectBoxEnd) return false;
    std::string buf(4096, '\0');
    int n = g_vp.ObjectBoxEnd(&buf[0], (int)buf.size());
    buf.resize(std::char_traits<char>::length(buf.c_str()));
    std::vector<std::string> ids = n > 0 ? SplitLines(buf) : std::vector<std::string>{};
    if (KeyDown(VK_SHIFT)) {   // Shift+box adds to the selection; the active object stays
        std::vector<std::string> cur = GetSelection();
        for (const auto& id : ids) {
            bool have = false;
            for (const auto& c : cur) if (c == id) { have = true; break; }
            if (!have) cur.push_back(id);
        }
        ids = cur;
    }
    SetSelection(ids);
    if (ids.size() > 1) EmitLog("[EDITOR] Box select: " + std::to_string(ids.size()) + " objects (active: " + ids[0] + ")");
    return true;
}

void CameraPoll() {
    if (!g_vp.SetCameraView || !g_vp.ConsumeCameraMoved || !g_vp.GetCameraView) return;
    if (g_vp.ConsumeCameraMoved()) EmitEntityTransform("transform_update", "CameraNode");
    bool on = g_vp.GetCameraView() != 0;
    StateLock lock(g_stateMutex);
    if (on != g_state.cameraView) {
        g_state.cameraView = on;
        Emit(std::string("{\"type\": \"camera_view\", \"on\": ") + (on ? "true" : "false") + "}");
    }
}

void CameraKey(bool ctrl, bool alt) {
    if (!g_vp.SetCameraView) return;
    if (ctrl && alt) {
        if (g_vp.CameraToView) g_vp.CameraToView();
        EmitEntityTransform("transform_update", "CameraNode");
        EmitLog("[EDITOR] Camera aligned to the view");
    } else {
        int on = g_vp.SetCameraView(2);
        EmitLog(on ? "[EDITOR] Camera view" : "[EDITOR] Left camera view");
    }
    CameraPoll();
}

bool RealCursor(float& x, float& y) {
#ifdef _WIN32
    HWND hwnd = g_window.hwnd;
    POINT pt;
    if (!hwnd || !GetCursorPos(&pt) || WindowFromPoint(pt) != hwnd) return false;
    ScreenToClient(hwnd, &pt);
    x = (float)pt.x; y = (float)pt.y;
    return true;
#else
    std::lock_guard<std::mutex> lock(g_vInputMutex);
    if (!g_vMouseInside) return false;
    x = (float)g_vMouseX; y = (float)g_vMouseY;
    return true;
#endif
}

}  // namespace hz
