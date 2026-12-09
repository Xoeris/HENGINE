Please don't modify or update this file automatically by AI agents if any modification accurs!

This is for developers only!

This file should be updated in real time as developers make changes to the project, so that developers can always see the latest bugs to fix.

# HENGINE ENGINE — BUGS TO FIX

1. the World Transform (Orbit, Pan, Zoom) not working as it should be. First the default should be Orbit (if not in Orbit, the engine should try to calculate the closest entity's transform to switch to Orbit mode). The world transform should be as follows:

    a. Double finger drag left and right should rotate view

    b. Double finger drag up and down should zoom view

    c. Double finger pinch out should zoom in view

    d. Double finger pinch in should zoom out view

    e. Shift + Double finger drag up/down/left/right should pan view

    f. Middle Click Mouse drag up/down/left/right should rotate viewa

    g. Middle Scroll Wheel Mouse should zoom view

    h. Shift + Middle Click Mouse drag up/down/left/right should pan view

    i. Ctrl + Middle Click Mouse drag up/down should zoom view

    j. Left Click Mouse drag should rectangle select

    k. Ctrl + Right Click Mouse drag should circle select

---

2. Object Transform not working as it should be. First the default should be Free Transform (if not in Free Transform, the engine should try to calculate the closest entity's transform to switch to Free Transform mode). The object transform should be as follows:

    a. Use 3D XYZ Arrow Axis for Position
    
    b. Use 3D XYZ Circle Rotation Axis for Rotation

    c. Use 3D XYZ Scale Axis for Scale