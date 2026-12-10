// HENGINE Core - smooth view navigation (ported from scripts/__boot__.py: _pan_feed, _wheel_zoom_feed, _nav_step, the raw
// touchpad reader _tp_*).
//
//  * mouse / touchpad movement only adds to a pending amount; the render loop spends it once per DRAWN frame (NavStep), resampled
//    over ~24 ms, so the view moves in step with the display instead of with the input's own report rate (that was the judder);
//  * wheel notches (multiples of 120) start a 180 ms cubic ease-out zoom glide that a new notch extends;
//  * two fingers on a precision touchpad are read from its raw HID contacts (WM_INPUT): their centroid gives the true diagonal
//    motion that Windows' wheel messages lock to one axis. Plain = orbit, Shift = pan; Ctrl (pinch) stays on the wheel messages.
#pragma once
#include "hz_platform.h"

namespace hz {

void NavFeed(float panX, float panY, float yaw = 0.0f, float pitch = 0.0f, float zoom = 0.0f);
void WheelZoomFeed(float amount);
void NavStep();                       // render thread, right before each frame is drawn

void TouchpadSetup(HWND hwnd);        // registers the window for raw touchpad input
void TouchpadInput(LPARAM lparam);    // WM_INPUT
bool TouchpadHasRaw();                // the touchpad's raw contacts are being read (its wheel messages are then the same swipe again)
double TouchpadLastPanTime();         // seconds (steady clock) of the last raw two-finger move
double NowSeconds();

}  // namespace hz
