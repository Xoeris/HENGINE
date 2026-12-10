Please don't modify or update this file automatically by AI agents if any modification accurs!

This is for developers only!

This file should be updated in real time as developers make changes to the project, so that developers can always see the latest navigation references to implement.

## HENGINE ENGINE — NAVIGATION REFERENCES


**BLENDER NAVIGATION REFERENCES**

---

### TRACKPAD — Basic Navigation

Drag left = View rotates to the right (scene spins clockwise horizontally)
Drag right = View rotates to the left (scene spins counter-clockwise horizontally)
Drag up = View tilts down (you look more from above)
Drag down = View tilts up (you look more from below)
Two-finger drag left = View pans right (scene shifts to the right)
Two-finger drag right = View pans left (scene shifts to the left)
Two-finger drag up = View pans down (scene shifts upward)
Two-finger drag down = View pans up (scene shifts downward)
Pinch fingers together = Zoom out (scene gets smaller, you pull away)
Spread fingers apart = Zoom in (scene gets bigger, you move closer)
Two-finger scroll up = Zoom in (move closer to the scene)
Two-finger scroll down = Zoom out (move away from the scene)

**TRACKPAD — With Keyboard Modifiers**

Shift + Drag left = Pan view to the right
Shift + Drag right = Pan view to the left
Shift + Drag up = Pan view downward
Shift + Drag down = Pan view upward
Ctrl + Drag up = Zoom in smoothly
Ctrl + Drag down = Zoom out smoothly
Alt + Drag = Orbits around wherever your cursor is pointing, not the scene center

---

**MOUSE — Middle Mouse Drag (Orbit)**

Middle Mouse drag left = View rotates right, scene appears to spin clockwise when looking from above
Middle Mouse drag right = View rotates left, scene appears to spin counter-clockwise when looking from above
Middle Mouse drag up = Camera tilts downward, you start looking at the scene from above
Middle Mouse drag down = Camera tilts upward, you start looking at the scene from below
Middle Mouse drag diagonally = Combines both horizontal and vertical rotation at the same time

**MOUSE — Shift + Middle Mouse Drag (Pan)**

Shift + Middle Mouse drag left = Scene slides to the right on screen
Shift + Middle Mouse drag right = Scene slides to the left on screen
Shift + Middle Mouse drag up = Scene slides downward on screen
Shift + Middle Mouse drag down = Scene slides upward on screen

**MOUSE — Ctrl + Middle Mouse Drag (Zoom)**

Ctrl + Middle Mouse drag up = Zooms in, camera moves closer to the scene
Ctrl + Middle Mouse drag down = Zooms out, camera moves further away from the scene

**MOUSE — Scroll Wheel (Zoom)**

Scroll up = Zooms in toward wherever your cursor is pointing
Scroll down = Zooms out away from wherever your cursor is pointing
Ctrl + Scroll up = Zooms in one fixed step at a time
Ctrl + Scroll down = Zooms out one fixed step at a time

**MOUSE — Clicking**

Left Click on empty space = Moves the 3D cursor to that exact point
Left Click on an object = Selects that object (highlights it orange)
Left Click on selected object = Does nothing, object stays selected
Shift + Left Click on another object = Adds that object to the current selection (both turn orange)
Shift + Left Click on already selected object = Deselects just that object
Alt + Left Click on an edge = Selects the entire edge loop running in that direction
Alt + Left Click on a face = Selects the entire face loop running in that direction
Double Click Middle Mouse = Recenters the view on the point you double-clicked

---

**NUMPAD — View Angles**

Numpad 1 = Jumps to exact front view, you look straight at the front of the scene (along the Y axis)
Ctrl + Numpad 1 = Jumps to exact back view, you look straight at the back of the scene
Numpad 3 = Jumps to exact right side view, you look from the right (along the X axis)
Ctrl + Numpad 3 = Jumps to exact left side view, you look from the left
Numpad 7 = Jumps to exact top view, you look straight down at the scene (along the Z axis)
Ctrl + Numpad 7 = Jumps to exact bottom view, you look straight up at the scene
Numpad 0 = Switches to camera view, you see exactly what the active camera will render
Numpad 5 = Toggles between Perspective (objects look 3D with depth) and Orthographic (no depth distortion, everything appears flat and to scale)
Numpad . = Zooms and centers the view to fit your currently selected object perfectly on screen

**NUMPAD — Orbit**

Numpad 4 = Rotates the view 15 degrees to the left
Numpad 6 = Rotates the view 15 degrees to the right
Numpad 8 = Rotates the view 15 degrees upward (camera tilts down)
Numpad 2 = Rotates the view 15 degrees downward (camera tilts up)
Ctrl + Numpad 4 = Pans the view left instead of rotating
Ctrl + Numpad 6 = Pans the view right instead of rotating
Ctrl + Numpad 8 = Pans the view up instead of rotating
Ctrl + Numpad 2 = Pans the view down instead of rotating

**NUMPAD — Zoom**

Numpad + = Zooms in one step toward the center of the view
Numpad - = Zooms out one step away from the center of the view

---

**TIPS**

Orbit always rotates around a fixed pivot point in the center of the view, not around your cursor, unless you enable "Orbit Around Selection" in Preferences → Navigation, which makes it orbit around whatever is selected instead.

Zooming with the scroll wheel always zooms toward your mouse cursor position, so where you place your cursor before scrolling controls what you zoom into.

In Camera view (Numpad 0), panning and orbiting moves the camera itself in the scene rather than just changing your viewport angle.

If you zoom in too far and get stuck inside an object, go to View → Frame All (or press Home key) to reset the view and see everything again.

---

