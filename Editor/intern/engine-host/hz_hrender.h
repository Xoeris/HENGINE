// HENGINE Core - the HRENDER editor viewport (ARCHITECTURE §26.9 E2-E5).
// In native mode (default, E5), HENGINECore loads only libHENGINERender (backed by HScene + HSL + HHAL) and never
// loads the legacy HENGINEViewport library. Set HENGINE_RENDERER=legacy to use HENGINEViewport.
#pragma once
#include <cstdint>
#include <string>

namespace hz {
bool HrStartNative(int width, int height);
bool HrNativeActive();
void HrNativeResize(int width, int height);
void HrNativeSetLightIcon(int kind, const unsigned char* rgba, int w, int h);
void HrNativeSetShowGrid(bool on);
void HrNativeSetRenderMode(int mode);
void HrNativeSetView(const float* cam7, float fov, float lightIntensity, float lensMm, float clipStart, float clipEnd);
bool HrNativeLoadHzProj(const std::string& path, std::string& err);
bool HrNativeCompileHsl(const std::string& hsl, std::string& err);

// Draws the frame with libHENGINERender. Render thread only.
bool HrRenderOffscreen(uint8_t* rgba, int width, int height);
}  // namespace hz
