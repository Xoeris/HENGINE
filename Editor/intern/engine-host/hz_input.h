// HENGINE Core - viewport input (hz_input.cpp).
#pragma once
#include "hz_platform.h"

#include <string>

namespace hz {

// The viewport window's input messages. True when the message was handled (result is what the window procedure returns);
// false: let DefWindowProc have it. lp may be rewritten (continuous grab coordinates).
bool HandleViewportInput(HWND hwnd, UINT msg, WPARAM wp, LPARAM& lp, LRESULT& result);

// virtual key -> the editor's key name ("A".."Z", "D0".."D9", "NumPad0".., "Escape", "F12", ...)
std::string VkName(int vk);

}  // namespace hz
