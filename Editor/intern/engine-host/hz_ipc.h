// HENGINE Core - the command table: each module registers the "ipc_*" commands it ports.
#pragma once
#include <functional>

#include "hz_json.h"

// HIPC protocol version. Bump on any incompatible message change; must equal HENGINEController.HipcProtocolVersion
// (tests/hipc_version.sh checks both sides, Rule 18).
#define HIPC_PROTOCOL_VERSION 1

namespace hz {

using Handler = std::function<void(const hzjson::Value& msg)>;
void Register(const char* type, Handler fn);

void RegisterViewCommands();    // hz_cmd_view.cpp
void RegisterSceneCommands();   // hz_cmd_scene.cpp
void RegisterModeCommands();    // hz_modes.cpp
void RegisterGameCommands();    // hz_game.cpp

}  // namespace hz
