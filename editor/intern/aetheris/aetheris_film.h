// Aetheris - film: turning accumulated linear radiance into a displayable image.
#pragma once

#include "aetheris_api.h"

#include <algorithm>
#include <vector>

namespace aetheris {

// ACES filmic curve (Narkowicz fit), per channel.
inline float Aces(float x) { return std::clamp((x * (2.51f * x + 0.03f)) / (x * (2.43f * x + 0.59f) + 0.14f), 0.0f, 1.0f); }

// Linear RGB (w*h*3, rows top-down) -> tonemapped sRGB RGBA8 (alpha 255), with the scene exposure.
AETHERIS_API void ToneMapRGBA8(const std::vector<float>& linearRgb, int w, int h, float exposure, unsigned char* rgba);

}  // namespace aetheris
