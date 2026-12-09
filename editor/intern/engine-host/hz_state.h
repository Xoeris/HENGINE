// HENGINE Core - the editing state shared by the viewport window (input, main thread) and the editor's commands (command thread):
// selection, the gizmo / G-R-S transform, box select, snapping, the left+right pan chord, the scene camera's view state.
// One mutex guards it (the Python host had the GIL); every helper below expects it held (`StateLock`).
#pragma once
#include <mutex>
#include <string>
#include <vector>

#include "hz_host.h"

namespace hz {

struct EditorState {
    // mouse
    int lastX = 0, lastY = 0;
    bool mDown = false, lDown = false, rDown = false;
    // selection and transforms
    std::string selected;              // the active entity ("" = none)
    bool draggingGizmo = false;        // a gizmo handle is being dragged
    bool keyboardTransform = false;    // G / R / S running
    std::string gizmoTool = "none";    // the editor's gizmo tool (move / rotate / scale / none)
    std::string tfPrevTool = "none";   // gizmo tool to restore when G / R / S ends
    bool boxDown = false, boxOn = false;
    int boxX = 0, boxY = 0;
    bool panChord = false;             // left + right held: pan
    // settings from the editor
    bool snapOn = false;
    float snapMove = 1.0f, snapRot = 15.0f, snapScale = 0.1f;
    bool emulateNumpad = false;        // Preferences > Input > Emulate Numpad
    // modes (hz_modes.cpp; GAME is a later part of the port): while false these inputs go to Object Mode
    bool editOn = false, editModal = false, sculptOn = false, sculpting = false, gpActive = false, playing = false;
    bool weightOn = false;             // Weight Paint: mask strokes are reported back as the active bone's weights
    // the scene camera
    bool cameraView = false;
};

extern EditorState g_state;
extern std::recursive_mutex g_stateMutex;
using StateLock = std::lock_guard<std::recursive_mutex>;

bool KeyDown(int vk);                 // GetKeyState
// "selection_update" / "transform_update" / "transform_record" with the entity's transform
void EmitEntityTransform(const char* type, const std::string& id);
std::vector<std::string> GetSelection();                   // active first
void SetSelection(const std::vector<std::string>& ids);    // selects in the viewport and reports to the editor
std::string ClickSelect(const std::string& picked, bool shift);   // Blender click rules; returns the new active id
void EmitExtraTransforms();           // the other selected objects moved with the active one
void EmitTransform();                 // the extras, then the active object's transform_update
void ApplySnap();                     // before a gizmo / G-R-S drag step: snap = setting XOR Ctrl, Shift = precision
bool ObjectTransformBegin(const char* tool, float x, float y);   // G / R / S
bool ObjectTransformEnd(bool confirm);                          // click / Enter confirms, Esc / right click cancels
bool BoxSelectMove(int x, int y);     // left button held: shows the rectangle once the mouse moved a little
bool BoxSelectEnd();                  // left button up: finishes a box select (true) or nothing for a plain click
void CameraKey(bool ctrl, bool alt);  // Numpad 0: camera view toggle; Ctrl+Alt: camera to view
void CameraPoll();                    // render loop: camera moves made in the viewport, camera-view changes
bool RealCursor(float& x, float& y);  // the cursor in viewport pixels when it is over the viewport

}  // namespace hz
