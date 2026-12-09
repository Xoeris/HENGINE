// HENGINE Core - Edit Mode, Sculpt Mode, Grease Pencil and the offline render (F12), ported from scripts/__boot__.py
// (edit_*, knife_*, sculpt_*, gp_input, render_image and their ipc_* commands).
#include "hz_modes.h"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <map>
#include <string>
#include <thread>
#include <vector>

#include "hz_ipc.h"
#include "hz_nav.h"
#include "hz_state.h"
#include "hz_viewport_api.h"

namespace hz {

using hzjson::Value;

// ── helpers ──
static const char* B(bool v) { return v ? "true" : "false"; }

static std::string Num(double v) {
    char buf[32];
    std::snprintf(buf, sizeof buf, "%.9g", v);
    return buf;
}

// Python's round(v, d) as JSON: fixed decimals, trailing zeros trimmed
static void AppendRounded(std::string& out, double v, int decimals) {
    char buf[48];
    int n = std::snprintf(buf, sizeof buf, "%.*f", decimals, v);
    std::string s(buf, (size_t)std::max(n, 0));
    if (s.find('.') != std::string::npos) {
        while (!s.empty() && s.back() == '0') s.pop_back();
        if (!s.empty() && s.back() == '.') s += '0';
    }
    if (s == "-0.0") s = "0.0";
    out += s;
}

static void GizmoStatus(const std::string& status) { Emit("{\"type\": \"gizmo_status\", \"status\": " + hzjson::Quote(status) + "}"); }

// ════════════════════════════════════════ Edit Mode ════════════════════════════════════════
// The geometry work is in HENGINEViewport.dll (viewport_edit.inc / edit_mesh.cpp); each finished edit goes to the editor as
// "mesh_edited" (the polygon mesh + vertex selection), which records it for undo and project save.

struct EditState {
    std::string id, modal, label, numeric;   // modal: "" | transform | extrude_move | inset | bevel | loopcut | knife
    float mx = 0, my = 0;                    // the last mouse position (tools start here)
    bool down = false, box = false;
    float downX = 0, downY = 0;
    bool mShift = false, mCtrl = false, mAlt = false;
};
static EditState g_edit;

static const std::map<std::string, int> kEditOps = {   // EditOp codes (see viewport_edit.inc)
    {"extrude", 1}, {"inset", 2}, {"bevel", 3}, {"loopcut", 4}, {"subdivide", 5}, {"merge_center", 6}, {"merge_collapse", 7},
    {"merge_distance", 8}, {"delete_verts", 9}, {"delete_edges", 10}, {"delete_faces", 11}, {"delete_only_faces", 12},
    {"dissolve_verts", 13}, {"dissolve_edges", 14}, {"dissolve_faces", 15}, {"fill", 16}, {"flip_normals", 17},
    {"recalc_normals", 18}, {"translate", 19}, {"duplicate", 20}, {"bridge", 21}, {"unsubdivide", 22},
};
static const std::map<std::string, std::string> kOpLabels = {
    {"extrude", "Extrude"}, {"inset", "Inset Faces"}, {"bevel", "Bevel"}, {"loopcut", "Loop Cut"}, {"subdivide", "Subdivide"},
    {"merge_center", "Merge at Center"}, {"merge_collapse", "Merge Collapse"}, {"merge_distance", "Merge by Distance"},
    {"delete_verts", "Delete Vertices"}, {"delete_edges", "Delete Edges"}, {"delete_faces", "Delete Faces"},
    {"delete_only_faces", "Delete Only Faces"}, {"dissolve_verts", "Dissolve Vertices"}, {"dissolve_edges", "Dissolve Edges"},
    {"dissolve_faces", "Dissolve Faces"}, {"fill", "Fill"}, {"flip_normals", "Flip Normals"},
    {"recalc_normals", "Recalculate Normals"}, {"translate", "Move"}, {"duplicate", "Duplicate"}, {"bridge", "Bridge Edge Loops"},
    {"unsubdivide", "Un-Subdivide"},
};

bool EditAvailable() { return g_vp.EnterEditMode != nullptr; }

static void SyncModal() { g_state.editModal = !g_edit.modal.empty(); }

static void EditInfo(int out[9]) {
    for (int i = 0; i < 9; ++i) out[i] = 0;
    if (g_vp.EditGetInfo) g_vp.EditGetInfo(out);
}

static void EditSendState() {
    int i[9];
    EditInfo(i);
    Emit(std::string("{\"type\": \"edit_state\", \"on\": ") + B(i[7] != 0) + ", \"entity_id\": " + hzjson::Quote(g_edit.id) +
         ", \"mode\": " + std::to_string(i[6]) + ", \"modal\": " + hzjson::Quote(g_edit.modal) + ", \"numeric\": " + hzjson::Quote(g_edit.numeric) +
         ", \"verts\": " + std::to_string(i[0]) + ", \"edges\": " + std::to_string(i[1]) + ", \"faces\": " + std::to_string(i[2]) +
         ", \"sel_verts\": " + std::to_string(i[3]) + ", \"sel_edges\": " + std::to_string(i[4]) + ", \"sel_faces\": " + std::to_string(i[5]) + "}");
}

// Sends the edited polygon mesh (and vertex selection) to the editor.
static void EditReport(const std::string& label, const std::string& entityId = "") {
    if (!g_vp.GetEntityPoly) return;
    std::string id = entityId.empty() ? g_edit.id : entityId;
    int vc = 0, fc = 0, ic = 0;
    if (!g_vp.GetEntityPoly(id.c_str(), nullptr, 0, nullptr, 0, nullptr, 0, nullptr, &vc, &fc, &ic)) return;
    std::vector<float> V((size_t)vc * 3 + 1);
    std::vector<int> S((size_t)std::max(fc, 1)), X((size_t)std::max(ic, 1));
    std::vector<unsigned char> sel((size_t)std::max(vc, 1));
    if (!g_vp.GetEntityPoly(id.c_str(), V.data(), vc, S.data(), fc, X.data(), ic, sel.data(), &vc, &fc, &ic)) return;
    std::string out;
    out.reserve((size_t)vc * 40 + (size_t)ic * 8 + 256);
    out += "{\"type\": \"mesh_edited\", \"entity_id\": " + hzjson::Quote(id) + ", \"label\": " + hzjson::Quote(label) + ", \"verts\": [";
    for (int k = 0; k < vc * 3; ++k) { if (k) out += ", "; AppendRounded(out, V[k], 6); }
    out += "], \"face_sizes\": [";
    for (int k = 0; k < fc; ++k) { if (k) out += ", "; out += std::to_string(S[k]); }
    out += "], \"indices\": [";
    for (int k = 0; k < ic; ++k) { if (k) out += ", "; out += std::to_string(X[k]); }
    out += "], \"selection\": [";
    for (int k = 0; k < vc; ++k) { if (k) out += ", "; out += sel[k] ? "1" : "0"; }
    out += "]}";
    Emit(out);
    EditSendState();
}

// the selection is part of the undo state too (Blender's edit-mode undo restores it): reported the same way
static void EditSelectionChanged() { EditReport("Select"); }

// ── Knife (K): click points on the mesh, Enter / Space cuts, Esc / right click cancels, Z cuts through, Backspace removes the
// last point. The viewport draws the polyline and does the cut (EditKnifeCut). ──
static std::vector<float> g_knifePts;   // x, y pairs
static bool g_knifeThrough = false;

static void KnifeShow() {
    if (!g_vp.EditKnifeSet) return;
    float dummy = 0;
    g_vp.EditKnifeSet(g_knifePts.empty() ? &dummy : g_knifePts.data(), (int)(g_knifePts.size() / 2), g_edit.mx, g_edit.my,
                      g_edit.modal == "knife" ? 1 : 0);
}

static void EditBeginModal(const std::string& kind, const std::string& label) {
    g_edit.modal = kind;
    g_edit.label = label;
    g_edit.numeric.clear();
    SyncModal();
    EditSendState();
}

static void KnifeBegin() {
    if (!g_vp.EditKnifeCut) { EmitLog("Knife needs an updated HENGINEViewport library"); return; }
    g_knifePts.clear();
    EditBeginModal("knife", "Knife");
    KnifeShow();
    GizmoStatus(std::string("Knife - click to add cut points, Enter/Space to cut, Z cut through (") + (g_knifeThrough ? "on" : "off") +
                "), Backspace undo point, Esc cancel");
}

static void KnifeEnd(bool confirm) {
    g_edit.modal.clear();
    g_edit.numeric.clear();
    SyncModal();
    float dummy = 0;
    int n = (int)(g_knifePts.size() / 2);
    if (confirm && n >= 2 && g_vp.EditKnifeCut) {
        int cut = g_vp.EditKnifeCut(g_knifePts.data(), n, g_knifeThrough ? 1 : 0);
        g_knifePts.clear();
        if (cut > 0) { EditReport("Knife"); return; }
    }
    if (g_vp.EditKnifeSet) g_vp.EditKnifeSet(g_knifePts.empty() ? &dummy : g_knifePts.data(), 0, 0.0f, 0.0f, 0);
    g_knifePts.clear();
    EditSendState();
}

void EditEndModal(bool confirm) {
    if (g_edit.modal.empty()) return;
    if (g_edit.modal == "knife") { KnifeEnd(confirm); return; }
    std::string kind = g_edit.modal, label = g_edit.label;
    g_edit.modal.clear();
    g_edit.numeric.clear();
    SyncModal();
    if (confirm) {
        if (g_vp.EditModalConfirm) g_vp.EditModalConfirm();
        EditReport(label);
    } else {
        if (g_vp.EditModalCancel) g_vp.EditModalCancel();
        // an extrude / loop cut that's cancelled keeps its new geometry in Blender (cancel only undoes the move / slide): report it
        // so the editor records the topology change
        if (kind == "extrude_move" || kind == "loopcut") EditReport(label);
        else EditSendState();
    }
}

static void EditApplyNumeric() {
    const std::string& t = g_edit.numeric;
    bool has = false;
    float val = 0.0f;
    if (!(t.empty() || t == "-" || t == "." || t == "-.")) {
        try { size_t used = 0; val = std::stof(t, &used); has = used == t.size(); } catch (...) { has = false; }
        if (!has) val = 0.0f;
    }
    if (g_vp.EditModalNumeric) g_vp.EditModalNumeric(val, has ? 1 : 0);
    if (g_vp.EditModalUpdate) g_vp.EditModalUpdate(g_edit.mx, g_edit.my);
    EditSendState();
}

static int EditRunOp(const std::string& name, float a = 0, float b = 0, float c = 0, float d = 0) {
    auto it = kEditOps.find(name);
    if (it == kEditOps.end() || !g_vp.EditOp) return 0;
    int r = g_vp.EditOp(it->second, a, b, c, d);
    if (name == "unsubdivide" && !r) {
        GizmoStatus("Un-Subdivide: select subdivided quad faces (a whole face's ring of 4-sided pieces)");
        return r;
    }
    auto lb = kOpLabels.find(name);
    EditReport(lb != kOpLabels.end() ? lb->second : name);
    return r;
}

// Proportional editing (O) + radius (PageUp / PageDown while transforming)
static bool g_propOn = false;
static float g_propRadius = 1.0f;

static void EditPropPush(float x, float y) {
    if (!g_vp.EditSetProportional) return;
    g_vp.EditSetProportional(g_propOn ? 1 : 0, g_propRadius, x, y);
    std::string status = std::string("Proportional editing ") + (g_propOn ? "on" : "off");
    if (g_propOn) {
        char buf[96];
        std::snprintf(buf, sizeof buf, "  -  radius %.2f (PageUp / PageDown while moving)", g_propRadius);
        status += buf;
    }
    GizmoStatus(status);
}

static void SelectAll(int action) {
    if (g_vp.EditSelectAll) g_vp.EditSelectAll(action);
    EditSelectionChanged();
}

void EditKey(const std::string& key, bool shift, bool ctrl, bool alt) {
    if (!EditAvailable()) return;
    if (g_edit.modal.empty()) {
        float rx, ry;
        if (RealCursor(rx, ry)) { g_edit.mx = rx; g_edit.my = ry; }
    }
    float x = g_edit.mx, y = g_edit.my;
    const std::string modal = g_edit.modal;
    if (modal == "knife") {
        if (key == "Z") {
            g_knifeThrough = !g_knifeThrough;
            GizmoStatus(std::string("Knife - cut through ") + (g_knifeThrough ? "on" : "off"));
            return;
        }
        if (key == "Back") {
            if (g_knifePts.size() >= 2) g_knifePts.resize(g_knifePts.size() - 2);
            KnifeShow();
            return;
        }
    }
    if (!modal.empty()) {
        // while a tool runs: axis keys, typed numbers, confirm / cancel
        if (key == "Escape") EditEndModal(false);
        else if (key == "Return" || key == "Enter" || key == "Space") EditEndModal(true);
        else if ((key == "X" || key == "Y" || key == "Z") && (modal == "transform" || modal == "extrude_move")) {
            if (g_vp.EditTransformAxis) g_vp.EditTransformAxis(key[0] - 'X');
            if (g_vp.EditModalUpdate) g_vp.EditModalUpdate(x, y);
            EditSendState();
        } else if ((key == "PageUp" || key == "Prior" || key == "PageDown" || key == "Next") && modal == "transform" && g_propOn) {
            g_propRadius *= (key == "PageUp" || key == "Prior") ? 1.25f : 0.8f;
            EditPropPush(x, y);
        } else if (key == "Back") {
            if (!g_edit.numeric.empty()) g_edit.numeric.pop_back();
            EditApplyNumeric();
        } else {
            std::string ch;
            if (key == "OemPeriod" || key == "Decimal") ch = ".";
            else if (key == "OemMinus" || key == "Subtract") ch = "-";
            if (key.size() == 2 && key[0] == 'D' && isdigit((unsigned char)key[1])) ch = key.substr(1);
            else if (key.rfind("NumPad", 0) == 0 && key.size() > 6 &&
                     std::all_of(key.begin() + 6, key.end(), [](char c) { return isdigit((unsigned char)c) != 0; }))
                ch = key.substr(6);
            if (!ch.empty()) {
                if (ch == "-") g_edit.numeric = (!g_edit.numeric.empty() && g_edit.numeric[0] == '-') ? g_edit.numeric.substr(1) : "-" + g_edit.numeric;
                else g_edit.numeric += ch;
                EditApplyNumeric();
            }
        }
        return;
    }
    if (key == "O" && !(ctrl || alt || shift)) {
        g_propOn = !g_propOn;
        EditPropPush(x, y);
        return;
    }
    if ((key == "D1" || key == "D2" || key == "D3") && !ctrl) {
        if (g_vp.EditSetSelectMode) g_vp.EditSetSelectMode(key[1] - '1');
        EditSendState();
    } else if (key == "A" && alt) SelectAll(0);
    else if (key == "A") SelectAll(1);
    else if (key == "I" && ctrl) SelectAll(3);
    else if (key == "L" && ctrl) SelectAll(4);
    else if ((key == "OemPlus" || key == "Add") && ctrl) SelectAll(5);
    else if ((key == "OemMinus" || key == "Subtract") && ctrl) SelectAll(6);
    else if ((key == "G" || key == "R" || key == "S") && !ctrl) {
        if (g_vp.EditTransformBegin && g_vp.EditTransformBegin((int)key[0], x, y))
            EditBeginModal("transform", key == "G" ? "Move" : key == "R" ? "Rotate" : "Scale");
    } else if (key == "E" && !ctrl) {
        if (g_vp.EditExtrude && g_vp.EditExtrude(x, y)) EditBeginModal("extrude_move", "Extrude");
    } else if (key == "D" && shift) {
        if (EditRunOp("duplicate") && g_vp.EditTransformBegin && g_vp.EditTransformBegin((int)'G', x, y))
            EditBeginModal("extrude_move", "Duplicate");
    } else if (key == "I" && !ctrl) {
        if (g_vp.EditInsetBegin && g_vp.EditInsetBegin(x, y, 0)) EditBeginModal("inset", "Inset Faces");
    } else if (key == "B" && ctrl) {
        if (g_vp.EditBevelBegin && g_vp.EditBevelBegin(x, y)) EditBeginModal("bevel", "Bevel");
    } else if (key == "K" && !ctrl) {
        KnifeBegin();
    } else if (key == "R" && ctrl) {
        if (g_vp.EditLoopCutBegin && g_vp.EditLoopCutBegin(x, y, 1)) EditBeginModal("loopcut", "Loop Cut and Slide");
    } else if (key == "M") {
        EditRunOp("merge_center");
    } else if ((key == "X" || key == "Delete") && ctrl) {
        int i[9];
        EditInfo(i);
        static const char* ops[] = {"dissolve_verts", "dissolve_edges", "dissolve_faces"};
        EditRunOp(ops[std::min(std::max(i[6], 0), 2)]);
    } else if (key == "X" || key == "Delete") {
        int i[9];
        EditInfo(i);
        static const char* ops[] = {"delete_verts", "delete_edges", "delete_faces"};
        EditRunOp(ops[std::min(std::max(i[6], 0), 2)]);
    } else if (key == "F") {
        EditRunOp("fill");
    } else if (key == "N" && shift) {
        EditRunOp("recalc_normals");
    }
}

void EditMouseDown(float x, float y, bool shift, bool ctrl, bool alt) {
    g_edit.mx = x; g_edit.my = y;
    if (g_edit.modal == "knife") {
        g_knifePts.push_back(x);
        g_knifePts.push_back(y);
        KnifeShow();
        g_edit.down = false;
        return;
    }
    if (!g_edit.modal.empty()) {
        EditEndModal(true);   // left click confirms, like Blender
        g_edit.down = false;
        return;
    }
    g_edit.down = true;
    g_edit.downX = x; g_edit.downY = y;
    g_edit.box = false;
    g_edit.mShift = shift; g_edit.mCtrl = ctrl; g_edit.mAlt = alt;
}

void EditMouseMove(float x, float y, bool dragging) {
    g_edit.mx = x; g_edit.my = y;
    if (g_edit.modal == "knife") { KnifeShow(); return; }
    if (!g_edit.modal.empty()) {
        if (g_vp.EditModalUpdate) g_vp.EditModalUpdate(x, y);
        return;
    }
    if (dragging && g_edit.down) {
        float dx = x - g_edit.downX, dy = y - g_edit.downY;
        if (!g_edit.box && dx * dx + dy * dy > 16) {
            g_edit.box = true;
            if (g_vp.EditBoxBegin) g_vp.EditBoxBegin(g_edit.downX, g_edit.downY);
        }
        if (g_edit.box && g_vp.EditBoxUpdate) g_vp.EditBoxUpdate(x, y);
    }
}

void EditMouseUp(float x, float y) {
    g_edit.mx = x; g_edit.my = y;
    if (!g_edit.down) return;
    if (g_edit.box) { if (g_vp.EditBoxEnd) g_vp.EditBoxEnd(g_edit.mCtrl ? 2 : g_edit.mShift ? 1 : 0); }
    else if (g_vp.EditSelectAt) g_vp.EditSelectAt(x, y, g_edit.mShift ? 1 : 0, g_edit.mAlt ? 1 : 0);
    g_edit.down = false;
    g_edit.box = false;
    EditSelectionChanged();
}

void EditSetMode(bool on, const std::string& entityId) {
    if (!EditAvailable()) { EmitLog("Edit Mode needs HENGINEViewport.dll"); return; }
    if (on) {
        if (g_state.editOn && g_edit.id == entityId) return;
        if (g_state.editOn) EditSetMode(false, g_edit.id);
        if (g_vp.EnterEditMode(entityId.c_str())) {
            g_state.editOn = true;
            g_edit.id = entityId;
            g_edit.modal.clear(); g_edit.numeric.clear();
            g_edit.down = g_edit.box = false;
            SyncModal();
            EditReport("Enter Edit Mode");
        } else {
            EmitLog(entityId + " can't enter Edit Mode");
            EditSendState();
        }
    } else {
        if (!g_state.editOn) return;
        if (!g_edit.modal.empty()) EditEndModal(true);
        std::string id = g_edit.id;
        if (g_vp.ExitEditMode) g_vp.ExitEditMode();
        g_state.editOn = false;
        g_edit.modal.clear();
        g_edit.down = g_edit.box = false;
        SyncModal();
        EditReport("Exit Edit Mode", id);
    }
}

// ════════════════════════════════════════ Sculpt Mode ════════════════════════════════════════
// Set by the editor (ipc_set_sculpt) and Blender's hotkeys; every change is echoed to the editor as "sculpt_state".
// Ctrl inverts, Shift smooths.

static const char* kBrushes[] = {"draw", "draw_sharp", "clay", "clay_strips", "layer", "inflate", "blob", "crease", "smooth",
                                 "flatten", "fill", "scrape", "pinch", "grab", "snake_hook", "mask"};
static const int kBrushCount = (int)(sizeof kBrushes / sizeof kBrushes[0]);
static int BrushIndex(const std::string& name) {
    for (int i = 0; i < kBrushCount; ++i) if (name == kBrushes[i]) return i;
    return -1;
}

struct SculptState {
    int brush = 0, falloff = 0, symmetry = 1;
    float radius = 0.25f, strength = 0.5f, autosmooth = 0.0f;
    bool frontOnly = true;
    float lastX = 0, lastY = 0;
};
static SculptState g_sculpt;
static const float kSculptSpacingPx = 3.0f;

bool SculptAvailable() { return g_vp.SculptStroke != nullptr; }

static void SculptApplyParams() {
    if (!SculptAvailable() || !g_vp.SetSculptParams) return;
    const SculptState& s = g_sculpt;
    g_vp.SetSculptParams(s.brush, s.radius, s.strength, s.falloff, s.symmetry, s.autosmooth, s.frontOnly ? 1 : 0);
}

static void SculptReport() {
    const SculptState& s = g_sculpt;
    Emit(std::string("{\"type\": \"sculpt_state\", \"enabled\": ") + B(g_state.sculptOn) + ", \"brush\": " + std::to_string(s.brush) +
         ", \"radius\": " + Num(s.radius) + ", \"strength\": " + Num(s.strength) + ", \"falloff\": " + std::to_string(s.falloff) +
         ", \"symmetry\": " + std::to_string(s.symmetry) + ", \"autosmooth\": " + Num(s.autosmooth) + ", \"front_only\": " + B(s.frontOnly) +
         ", \"brush_name\": " + hzjson::Quote(kBrushes[std::min(std::max(s.brush, 0), kBrushCount - 1)]) + "}");
}

static float RoundTo(float v, int decimals) {
    double k = std::pow(10.0, decimals);
    return (float)(std::round(v * k) / k);
}

bool SculptKey(const std::string& name, bool shift, bool ctrl, bool alt) {
    if (!SculptAvailable()) return false;
    SculptState& s = g_sculpt;
    if (name == "M" && alt) { if (g_vp.SculptMaskOp) g_vp.SculptMaskOp(0); return true; }   // clear mask
    if (name == "I" && ctrl) { if (g_vp.SculptMaskOp) g_vp.SculptMaskOp(1); return true; }  // invert mask
    if ((name == "OemOpenBrackets" || name == "OemCloseBrackets") && !ctrl) {
        float k = name == "OemOpenBrackets" ? 1.0f / 1.15f : 1.15f;
        if (shift) s.strength = RoundTo(std::min(1.0f, std::max(0.01f, s.strength * k)), 3);
        else s.radius = RoundTo(std::min(20.0f, std::max(0.005f, s.radius * k)), 4);
        SculptApplyParams();
        SculptReport();
        return true;
    }
    // Blender's brush hotkeys (Sculpt Mode keymap)
    static const std::map<std::string, const char*> keys = {
        {"X", "draw"}, {"C", "clay_strips"}, {"L", "layer"}, {"I", "inflate"}, {"S", "smooth"}, {"T", "flatten"},
        {"P", "pinch"}, {"G", "grab"}, {"K", "snake_hook"}, {"M", "mask"}, {"V", "draw_sharp"}, {"B", "blob"}};
    auto it = keys.find(name);
    if (!(ctrl || alt) && it != keys.end()) {
        s.brush = BrushIndex(shift && name == "C" ? "clay" : it->second);
        SculptApplyParams();
        SculptReport();
        return true;
    }
    return false;
}

bool SculptBegin(float x, float y, bool invert, bool smooth) {
    if (!(g_state.sculptOn && SculptAvailable() && !g_state.selected.empty())) return false;
    if (!g_vp.SculptStroke(0, x, y, invert ? 1 : 0, smooth ? 1 : 0)) return false;
    g_state.sculpting = true;
    g_sculpt.lastX = x; g_sculpt.lastY = y;
    return true;
}

void SculptMove(float x, float y) {
    float dx = x - g_sculpt.lastX, dy = y - g_sculpt.lastY;
    if (dx * dx + dy * dy >= kSculptSpacingPx * kSculptSpacingPx) {
        g_vp.SculptStroke(1, x, y, 0, 0);
        g_sculpt.lastX = x; g_sculpt.lastY = y;
    }
    if (g_vp.SetBrushCursor) g_vp.SetBrushCursor(x, y, g_sculpt.radius);
}

void SculptHover(float x, float y) {
    if (g_state.sculptOn && SculptAvailable() && g_vp.SetBrushCursor) g_vp.SetBrushCursor(x, y, g_sculpt.radius);
}

// Ends the stroke and sends the sculpted mesh back to the editor (local space, like ipc_set_mesh).
void SculptEnd() {
    g_state.sculpting = false;
    if (!SculptAvailable()) return;
    g_vp.SculptStroke(2, 0.0f, 0.0f, 0, 0);
    const std::string& id = g_state.selected;
    if (g_sculpt.brush == BrushIndex("mask")) {
        if (g_state.weightOn && g_vp.GetEntityMask) {
            int n = g_vp.GetEntityMask(id.c_str(), nullptr, 0);
            if (n > 0) {
                std::vector<float> buf((size_t)n);
                if (g_vp.GetEntityMask(id.c_str(), buf.data(), n) == n) {
                    std::string out = "{\"type\": \"weights_painted\", \"entity_id\": " + hzjson::Quote(id) + ", \"values\": [";
                    for (int k = 0; k < n; ++k) { if (k) out += ", "; AppendRounded(out, buf[k], 4); }
                    Emit(out + "]}");
                }
            }
        }
        return;   // otherwise the mask lives in the viewport only; the geometry didn't change
    }
    if (!g_vp.GetEntityMesh) return;
    int vc = 0, fc = 0;
    if (!g_vp.GetEntityMesh(id.c_str(), nullptr, 0, nullptr, 0, &vc, &fc)) return;
    std::vector<float> va((size_t)vc * 3 + 1);
    std::vector<int> fa((size_t)fc * 3 + 1);
    if (!g_vp.GetEntityMesh(id.c_str(), va.data(), vc, fa.data(), fc, &vc, &fc)) return;
    std::string out;
    out.reserve((size_t)vc * 40 + (size_t)fc * 24 + 128);
    out += "{\"type\": \"mesh_sculpted\", \"entity_id\": " + hzjson::Quote(id) + ", \"verts\": [";
    for (int k = 0; k < vc * 3; ++k) { if (k) out += ", "; AppendRounded(out, va[k], 6); }
    out += "], \"faces\": [";
    for (int k = 0; k < fc * 3; ++k) { if (k) out += ", "; out += std::to_string(fa[k]); }
    Emit(out + "]}");
}

// ════════════════════════════════════════ Grease Pencil ════════════════════════════════════════
// The editor picks the tool; strokes are built here from the mouse and sent to the editor, which owns them and sends back
// what to show (ipc_gp_strokes).

struct GPState {
    std::string tool = "none";   // none | draw | erase
    int plane = 0;
    float radius = 14.0f;
    bool down = false, haveLast = false;
    float lastX = 0, lastY = 0;
    std::vector<float> stroke;
};
static GPState g_gp;

bool GPInput(UINT msg, LPARAM lp) {
    if (g_gp.tool == "none" || !g_vp.GPPoint || g_state.editOn || g_state.sculptOn || g_state.playing) return false;
    if (msg != WM_LBUTTONDOWN && msg != WM_MOUSEMOVE && msg != WM_LBUTTONUP) return false;
    float x = (float)(short)LOWORD(lp), y = (float)(short)HIWORD(lp);
    if (msg == WM_LBUTTONDOWN) {
        g_gp.down = true;
        g_gp.stroke.clear();
        g_gp.haveLast = false;
    }
    if (!g_gp.down) return msg != WM_MOUSEMOVE;   // hovering: let the viewport do its usual thing
    if (g_gp.tool == "erase") {
        if ((msg == WM_LBUTTONDOWN || msg == WM_MOUSEMOVE) && g_vp.GPHit) {
            int sid = g_vp.GPHit(x, y, g_gp.radius);
            if (sid >= 0) Emit("{\"type\": \"gp_erase\", \"id\": " + std::to_string(sid) + "}");
        }
    } else if (msg != WM_LBUTTONUP) {
        float dx = x - g_gp.lastX, dy = y - g_gp.lastY;
        if (!g_gp.haveLast || dx * dx + dy * dy >= 9) {
            float out[3];
            if (g_vp.GPPoint(x, y, g_gp.plane, out)) {
                for (float v : out) g_gp.stroke.push_back(RoundTo(v, 5));
                g_gp.lastX = x; g_gp.lastY = y; g_gp.haveLast = true;
            }
        }
    }
    if (msg == WM_LBUTTONUP) {
        g_gp.down = false;
        if (g_gp.tool == "draw" && !g_gp.stroke.empty()) {
            std::string out = "{\"type\": \"gp_stroke\", \"points\": [";
            for (size_t k = 0; k < g_gp.stroke.size(); ++k) { if (k) out += ", "; AppendRounded(out, g_gp.stroke[k], 5); }
            Emit(out + "]}");
        }
        g_gp.stroke.clear();
    }
    return true;
}

// ════════════════════════════════════════ offline render (Render Image / F12) ════════════════════════════════════════
// Reports "render_progress", then "render_done" with a raw RGBA file (int32 width, int32 height, rows top-down) the editor turns
// into an image, plus a scene-referred float copy (same header, RGB float32 rows) for "Save as OpenEXR".

static std::atomic<bool> g_renderRunning{false}, g_renderCancel{false};
static std::atomic<int> g_renderGen{0};

static bool WriteRaw(const std::filesystem::path& path, int w, int h, const void* data, size_t bytes) {
    std::ofstream f(path, std::ios::binary);
    if (!f) return false;
    int32_t hdr[2] = {w, h};
    f.write((const char*)hdr, sizeof hdr);
    f.write((const char*)data, (std::streamsize)bytes);
    return (bool)f;
}

static std::string Seconds(double s) {
    char buf[32];
    std::snprintf(buf, sizeof buf, "%.1f", std::round(s * 10.0) / 10.0);
    return buf;
}

static void RenderDone(bool ok, const std::string& error) {
    Emit(std::string("{\"type\": \"render_done\", \"ok\": ") + B(ok) + ", \"error\": " + hzjson::Quote(error) + "}");
}

static void RenderImage(int w, int h, int samples, int bounces, double timeLimit, float rx, float ry, float rw, float rh) {
    if (!g_vp.RenderStart) { RenderDone(false, "the viewport DLL has no Aetheris render engine"); return; }
    if (g_renderRunning) {
        if (g_vp.RenderCancel) g_vp.RenderCancel();
        std::this_thread::sleep_for(std::chrono::milliseconds(200));
    }
    int gen = ++g_renderGen;   // a render still being polled from before stops quietly
    if (!g_vp.RenderStart(w, h, samples, bounces, rx, ry, rw, rh)) { RenderDone(false, "could not start the render"); return; }
    if (rw < 1.0f || rh < 1.0f) {   // a render region: every engine renders (and returns) only the cropped image
        w = std::max(1, (int)(w * rw));
        h = std::max(1, (int)(h * rh));
    }
    g_renderRunning = true;
    g_renderCancel = false;

    std::thread([=]() {
        auto t0 = std::chrono::steady_clock::now();
        auto elapsed = [&]() { return std::chrono::duration<double>(std::chrono::steady_clock::now() - t0).count(); };
        int last = -1, done = 0;
        while (true) {
            if (g_renderGen != gen) return;
            done = g_vp.RenderProgress ? g_vp.RenderProgress() : 0;
            if (done != last) {
                last = done;
                Emit("{\"type\": \"render_progress\", \"samples\": " + std::to_string(done) + ", \"total\": " + std::to_string(samples) +
                     ", \"seconds\": " + Seconds(elapsed()) + "}");
            }
            if (done >= samples || g_renderCancel) break;
            if (timeLimit > 0 && elapsed() >= timeLimit && done > 0) {
                // time limit reached: stop tracing and keep the samples done so far
                if (g_vp.RenderCancel) g_vp.RenderCancel();
                std::this_thread::sleep_for(std::chrono::milliseconds(800));   // GPU renders copy their image back at most every 0.7 s
                if (g_vp.RenderProgress) done = std::max(done, g_vp.RenderProgress());
                break;
            }
            std::this_thread::sleep_for(std::chrono::milliseconds(250));
        }
        if (g_renderGen != gen) return;
        g_renderRunning = false;
        std::vector<unsigned char> buf((size_t)w * h * 4);
        if (done <= 0 || !g_vp.RenderResult || !g_vp.RenderResult(buf.data(), w, h)) {
            RenderDone(false, g_renderCancel ? "cancelled" : "no image");
            return;
        }
        std::error_code ec;
        std::filesystem::path dir = std::filesystem::temp_directory_path(ec) / "HENGINE";
        std::filesystem::create_directories(dir, ec);
        long long ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::system_clock::now().time_since_epoch()).count();
        std::filesystem::path path = dir / ("render_" + std::to_string(ms) + ".rgba");
        if (!WriteRaw(path, w, h, buf.data(), buf.size())) { RenderDone(false, "could not write the image"); return; }
        std::string linearPath;
        if (g_vp.RenderResultLinear) {
            std::vector<float> lin((size_t)w * h * 3);
            if (g_vp.RenderResultLinear(lin.data(), w, h)) {
                std::filesystem::path lp = dir / ("render_" + std::to_string(ms) + ".rgbf");
                if (WriteRaw(lp, w, h, lin.data(), lin.size() * sizeof(float))) linearPath = lp.u8string();
            }
        }
        Emit("{\"type\": \"render_done\", \"ok\": true, \"path\": " + hzjson::Quote(path.u8string()) + ", \"linear_path\": " + hzjson::Quote(linearPath) +
             ", \"width\": " + std::to_string(w) + ", \"height\": " + std::to_string(h) + ", \"samples\": " + std::to_string(done) +
             ", \"seconds\": " + Seconds(elapsed()) + "}");
    }).detach();
}

// ════════════════════════════════════════ commands ════════════════════════════════════════

void RegisterModeCommands() {
    // ── Edit Mode ──
    Register("ipc_edit_mode", [](const Value& m) {
        const Value& d = m["data"];
        StateLock lock(g_stateMutex);
        EditSetMode(d.Truthy("on", false), d.Str("entity_id", ""));
    });
    Register("ipc_edit_key", [](const Value& m) {
        const Value& d = m["data"];
        StateLock lock(g_stateMutex);
        if (!(g_state.editOn && EditAvailable())) return;
        if (d.Has("x")) { g_edit.mx = (float)d.Num("x", 0); g_edit.my = (float)d.Num("y", 0); }
        EditKey(d.Str("key", ""), d.Truthy("shift", false), d.Truthy("ctrl", false), d.Truthy("alt", false));
    });
    Register("ipc_edit_select_mode", [](const Value& m) {
        StateLock lock(g_stateMutex);
        if (!(g_state.editOn && EditAvailable())) return;
        if (g_vp.EditSetSelectMode) g_vp.EditSetSelectMode(m["data"].Int("mode", 0));
        EditSendState();
    });
    Register("ipc_edit_op", [](const Value& m) {   // menu-driven operators: {"op": name, "a": .., "b": .., "c": .., "d": ..}
        const Value& d = m["data"];
        StateLock lock(g_stateMutex);
        if (!(g_state.editOn && EditAvailable() && g_edit.modal.empty())) return;
        std::string name = d.Str("op", "");
        float x = g_edit.mx, y = g_edit.my;
        if (name == "extrude") {
            if (g_vp.EditExtrude && g_vp.EditExtrude(x, y)) EditBeginModal("extrude_move", "Extrude");
        } else if (name == "inset_modal") {
            if (g_vp.EditInsetBegin && g_vp.EditInsetBegin(x, y, d.Truthy("individual", false) ? 1 : 0)) EditBeginModal("inset", "Inset Faces");
        } else if (name == "bevel_modal") {
            if (g_vp.EditBevelBegin && g_vp.EditBevelBegin(x, y)) EditBeginModal("bevel", "Bevel");
        } else if (name == "loopcut_modal") {
            int cuts = d.Int("a", 1);
            if (g_vp.EditLoopCutBegin && g_vp.EditLoopCutBegin(x, y, cuts ? cuts : 1)) EditBeginModal("loopcut", "Loop Cut and Slide");
        } else if (name == "knife") {
            KnifeBegin();
        } else if (name == "select_all" || name == "select_none" || name == "select_invert" || name == "select_linked" ||
                   name == "select_more" || name == "select_less") {
            static const std::map<std::string, int> acts = {{"select_none", 0}, {"select_all", 1}, {"select_invert", 3},
                                                            {"select_linked", 4}, {"select_more", 5}, {"select_less", 6}};
            SelectAll(acts.at(name));
        } else {
            EditRunOp(name, (float)d.Num("a", 0), (float)d.Num("b", 0), (float)d.Num("c", 0), (float)d.Num("d", 0));
        }
    });
    Register("ipc_gizmo_hover", [](const Value& m) {   // the editor's own mouse over the viewport (Edit Mode tools follow it)
        StateLock lock(g_stateMutex);
        if (g_state.editOn) EditMouseMove((float)m.Num("x", 0), (float)m.Num("y", 0), false);
    });

    // ── Sculpt ──
    // {"enabled", "brush" (index or name), "radius", "strength", "falloff", "symmetry" (bits XYZ), "autosmooth", "front_only"};
    // the old {"mode": 0-3} (draw / inflate / smooth / flatten) still works
    Register("ipc_set_sculpt", [](const Value& m) {
        const Value& p = m.DataOrSelf();
        StateLock lock(g_stateMutex);
        SculptState& s = g_sculpt;
        if (p.Has("mode") && !p.Has("brush")) {
            static const int legacy[] = {0, 5, 8, 9};
            s.brush = legacy[std::min(3, std::max(0, p.Int("mode", 0)))];
        }
        if (const Value* b = p.Find("brush")) {
            if (b->type == Value::String) { int i = BrushIndex(b->s); if (i >= 0) s.brush = i; }
            else s.brush = std::min(kBrushCount - 1, std::max(0, b->Int(s.brush)));
        }
        if (p.Has("enabled")) g_state.sculptOn = p.Truthy("enabled", false);
        if (p.Has("radius")) s.radius = (float)p.Num("radius", s.radius);
        if (p.Has("strength")) s.strength = (float)p.Num("strength", s.strength);
        if (p.Has("falloff")) s.falloff = p.Int("falloff", s.falloff);
        if (p.Has("symmetry")) s.symmetry = p.Int("symmetry", s.symmetry);
        if (p.Has("autosmooth")) s.autosmooth = (float)p.Num("autosmooth", s.autosmooth);
        if (p.Has("front_only")) s.frontOnly = p.Truthy("front_only", s.frontOnly);
        if (!SculptAvailable()) { EmitLog("ipc_set_sculpt ignored: loaded viewport DLL has no sculpt brush"); return; }
        if (g_vp.SetSculptMode) g_vp.SetSculptMode(g_state.sculptOn ? 1 : 0);
        SculptApplyParams();
        EmitLog(std::string("Sculpt ") + (g_state.sculptOn ? "on" : "off") + ": " + kBrushes[s.brush] + ", radius " + Num(s.radius) +
                ", strength " + Num(s.strength));
    });
    Register("ipc_sculpt_key", [](const Value& m) {
        const Value& d = m["data"];
        StateLock lock(g_stateMutex);
        if (g_state.sculptOn && SculptAvailable())
            SculptKey(d.Str("key", ""), d.Truthy("shift", false), d.Truthy("ctrl", false), d.Truthy("alt", false));
    });
    Register("ipc_sculpt_mask", [](const Value& m) {
        if (!SculptAvailable() || !g_vp.SculptMaskOp) return;
        static const std::map<std::string, int> ops = {{"clear", 0}, {"invert", 1}, {"fill", 2}, {"smooth", 3}};
        auto it = ops.find(m.Str("op", ""));
        g_vp.SculptMaskOp(it != ops.end() ? it->second : -1);
    });

    // ── Grease Pencil ──
    Register("ipc_gp_mode", [](const Value& m) {
        const Value& d = m["data"];
        StateLock lock(g_stateMutex);
        g_gp.tool = d.Str("tool", "none");
        g_gp.plane = d.Int("plane", 0);
        g_gp.radius = (float)d.Num("radius", 14);
        g_gp.down = false;
        g_state.gpActive = g_gp.tool != "none";
    });
    Register("ipc_gp_strokes", [](const Value& m) {
        if (!g_vp.GPPoint || !g_vp.SetGPStrokes) return;
        const Value& arr = m["data"]["data"];
        std::vector<float> vals;
        if (arr.IsArray()) for (const Value& v : arr.arr) vals.push_back((float)v.Num(0));
        float dummy = 0;
        g_vp.SetGPStrokes(vals.empty() ? &dummy : vals.data(), (int)vals.size());
    });

    // ── offline render ──
    Register("ipc_render_image", [](const Value& m) {
        const Value& d = m.DataOrSelf();
        double limit = d.Num("time_limit", 0);
        RenderImage(d.Int("width", 1280), d.Int("height", 720), d.Int("samples", 64), d.Int("bounces", 6), limit > 0 ? limit : 0.0,
                    (float)d.Num("rx", 0.0), (float)d.Num("ry", 0.0), (float)d.Num("rw", 1.0), (float)d.Num("rh", 1.0));
    });
    Register("ipc_render_cancel", [](const Value&) {
        g_renderCancel = true;
        if (g_vp.RenderCancel) g_vp.RenderCancel();
    });
}

}  // namespace hz
