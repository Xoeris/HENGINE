// HENGINE Core - GAME mode: Play / Stop, the 60 Hz game loop (scripts, then game physics), script input and time, the script
// store (assets, attach lists) and the language runtimes that run them through the script API (hz_script_api.h).
// Ported from scripts/__boot__.py (game_play / game_stop / _game_loop, GameInput, GameTime, Pyrelume's hot reload).
#pragma once
#include "hz_platform.h"

#include <string>

namespace hz {

bool GamePlaying();
// While playing: the transform the entity had when Play started (project save stores the pre-play scene). False otherwise.
bool GameSnapshotTransform(const std::string& id, float out[9]);
// Viewport window messages while playing (called with g_stateMutex held): keys for scripts, Ctrl+P, Numpad 0, the hidden
// cursor, the wheel. True when handled.
bool GameWindowInput(UINT msg, WPARAM wp, LPARAM lp, LRESULT& result);
// Numpad 0 during play: toggles the camera view (Ctrl+Alt: camera to view), debounced against the several delivery paths.
void PlayCameraToggle(bool ctrlAlt);

void RegisterGameCommands();

}  // namespace hz
