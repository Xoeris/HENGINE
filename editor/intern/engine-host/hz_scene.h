// HENGINE Core - scene data the host keeps beside the viewport (hz_cmd_scene.cpp): the VFX objects by name (scripts address them
// by name or id) and their last settings, for the GAME runtime ported later.
#pragma once
#include <map>
#include <mutex>
#include <string>

#include "hz_json.h"

namespace hz {

struct SceneRegistry {
    std::mutex mutex;
    std::map<std::string, std::string> vfxIdByName;    // VFX name -> id
    std::map<std::string, hzjson::Value> vfxSettings;  // id -> the last ipc_set_vfx payload
};
extern SceneRegistry g_scene;

void RegisterSceneCommands();   // hz_cmd_scene.cpp
// Records one VFX's settings (the ipc_set_vfx fields) and sends them to the viewport; GAME scripts change VFX through it too.
void PushVfx(const hzjson::Value& settings);

}  // namespace hz
