// HENGINE Core - Edit Mode, Sculpt Mode, Grease Pencil and the offline render (F12), ported from scripts/__boot__.py.
// The geometry work is in HENGINEViewport.dll (viewport_edit.inc, viewport_sculpt.inc, viewport_gpencil.inc); these map the
// editor's commands and the viewport's mouse / keys to it and report results back ("mesh_edited", "mesh_sculpted", "gp_stroke",
// "render_done", ...). Every function below expects g_stateMutex held (`StateLock`).
#pragma once
#include "hz_platform.h"

#include <string>

namespace hz {

// ── Edit Mode (Blender's edit-mode keymap) ──
bool EditAvailable();
void EditSetMode(bool on, const std::string& entityId);
void EditKey(const std::string& key, bool shift, bool ctrl, bool alt);   // key: an Avalonia key name ("G", "D1", "Escape", ...)
void EditMouseDown(float x, float y, bool shift, bool ctrl, bool alt);
void EditMouseMove(float x, float y, bool dragging);
void EditMouseUp(float x, float y);
void EditEndModal(bool confirm);

// ── Sculpt Mode ──
bool SculptAvailable();
bool SculptKey(const std::string& name, bool shift, bool ctrl, bool alt);   // Blender's Sculpt Mode keys; true when handled
bool SculptBegin(float x, float y, bool invert, bool smooth);               // true when the brush hit the selected mesh
void SculptMove(float x, float y);
void SculptEnd();
void SculptHover(float x, float y);                                         // the brush circle under the cursor

// ── Grease Pencil: left mouse in Draw / Erase; true when handled ──
bool GPInput(UINT msg, LPARAM lp);

void RegisterModeCommands();

}  // namespace hz
