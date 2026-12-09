// Aetheris - tone mapping to 8-bit images.
#include <algorithm>
#include <cmath>

#include "aetheris_film.h"

namespace aetheris {

void ToneMapRGBA8(const std::vector<float>& lin, int w, int h, float exposure, unsigned char* rgba) {
    for (int y = 0; y < h; ++y)
        for (int x = 0; x < w; ++x) {
            size_t i = (size_t)y * w + x;
            for (int c = 0; c < 3; ++c) {
                float v = std::pow(Aces(std::max(lin[i * 3 + c] * exposure, 0.0f)), 1.0f / 2.2f);
                rgba[i * 4 + c] = (unsigned char)std::lround(std::clamp(v, 0.0f, 1.0f) * 255);
            }
            rgba[i * 4 + 3] = 255;
        }
}

}  // namespace aetheris
