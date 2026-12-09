# HENGINE - Blender-Style Keyboard Shortcuts Guide

## Overview
The HENGINE features Blender-inspired keyboard shortcuts for efficient 3D object manipulation. This guide explains all available shortcuts and how to use them.

---

## Core Transform Shortcuts

### Selection Mode (Q)
**Shortcut:** `Q`  
**Purpose:** Activate selection mode to pick objects without transforming  
**How to use:**
1. Press `Q` to enter selection mode
2. Click on objects in the viewport to select them
3. Use the hierarchy panel to see/manage selected objects

### Move/Translate Mode (G)
**Shortcut:** `G`  
**Purpose:** Activate move (grab) mode to translate objects  
**How to use:**
1. Select an object (left-click)
2. Press `G` to enter move mode
3. **Option A (Constrained):** Press `X`, `Y`, or `Z` to lock movement to that axis, then move mouse
4. **Option B (Free):** Just move mouse freely in all directions
5. Click or press `Enter` to confirm the transformation
6. Press `ESC` to cancel and revert changes

### Rotate Mode (R)
**Shortcut:** `R`  
**Purpose:** Activate rotate mode to spin objects  
**How to use:**
1. Select an object (left-click)
2. Press `R` to enter rotate mode
3. Press `X`, `Y`, or `Z` to lock rotation to that axis (optional)
4. Move mouse to rotate around the selected axis
5. Click or press `Enter` to confirm
6. Press `ESC` to cancel

### Scale Mode (S)
**Shortcut:** `S`  
**Purpose:** Activate scale mode to resize objects  
**How to use:**
1. Select an object (left-click)
2. Press `S` to enter scale mode
3. Press `X`, `Y`, or `Z` to lock scaling to that axis (optional)
4. Move mouse to scale the object
5. Click or press `Enter` to confirm
6. Press `ESC` to cancel

---

## Axis Constraint Shortcuts

When in any transform mode (G, R, or S), press these keys to constrain to specific axes:

| Key | Axis | Behavior |
|-----|------|----------|
| **X** | X-Axis (Red) | Locks transformation to X-axis only. Press again to toggle off |
| **Y** | Y-Axis (Green) | Locks transformation to Y-axis only. Press again to toggle off |
| **Z** | Z-Axis (Blue) | Locks transformation to Z-axis only. Press again to toggle off |

**Note:** Only works when in a transform mode (G/R/S). Pressing it outside transform mode has no effect.

---

## Transform Confirmation Shortcuts

| Shortcut | Action |
|----------|--------|
| **Enter** / **LMB Click** | Confirm the current transformation |
| **ESC** | Cancel the transformation and revert to original state |

---

## Viewport Navigation Shortcuts

### View Presets
Navigate to preset camera angles instantly:

| Shortcut | View |
|----------|------|
| **1** or **NumPad 1** | Front view |
| **Ctrl + 1** | Back view |
| **3** or **NumPad 3** | Right view |
| **Ctrl + 3** | Left view |
| **7** or **NumPad 7** | Top view |
| **Ctrl + 7** | Bottom view |

### Mouse Camera Controls
While **NOT** in a transform mode:

| Control | Action |
|---------|--------|
| **Middle Mouse Drag** | Orbit camera around the scene |
| **Shift + Middle Drag** | Pan camera (sideways movement) |
| **Ctrl + Middle Drag** | Zoom camera (zoom along drag direction) |
| **Mouse Wheel** | Zoom in/out |
| **Ctrl + Right Drag** | Circle select multiple objects |

---

## Complete Workflow Examples

### Example 1: Move an Object Along X-Axis
```
1. Click on the Cube in viewport → Object selected
2. Press G → "Gizmo Mode: MOVE" message appears
3. Press X → "Gizmo Axis: X (Constrained)" message appears
4. Move mouse left/right → Object moves along X-axis only
5. Click to confirm → Transformation applied
```

### Example 2: Rotate an Object on Y-Axis
```
1. Click on the Light → Object selected
2. Press R → "Gizmo Mode: ROTATE" message appears
3. Press Y → "Gizmo Axis: Y (Constrained)" message appears
4. Move mouse horizontally → Object rotates around Y-axis
5. Press Enter → Transformation confirmed
```

### Example 3: Scale an Object Uniformly
```
1. Click on the Camera → Object selected
2. Press S → "Gizmo Mode: SCALE" message appears
3. (Skip axis constraint for uniform scaling)
4. Move mouse up to scale up, down to scale down
5. Press Enter → Transformation confirmed
```

### Example 4: Cancel a Transformation
```
1. Click on object and press G → Move mode active
2. Press X → X-axis constrained
3. Move mouse to reposition object
4. Press ESC → "Transformation cancelled" message appears
5. Object reverts to original position
```

---

## UI Indicators

The HENGINE Editor provides visual feedback in multiple ways:

### Log Messages
- **"Gizmo Mode: MOVE"** - Move mode is active
- **"Gizmo Axis: X (Constrained)"** - X-axis is constrained
- **"Gizmo Axis: FREE"** - Free movement (no constraint)
- **"Transformation confirmed"** - Changes applied
- **"Transformation cancelled"** - Changes reverted

### Radio Buttons (Top Right)
- **Select** - Selection mode (default)
- **Move (G)** - Move mode
- **Rotate (R)** - Rotate mode
- **Scale (S)** - Scale mode

### Gizmo Visualization
- **Red line** - X-axis
- **Green line** - Y-axis
- **Blue line** - Z-axis
- **White square** - Origin point

---

## Tips & Tricks

### Toggle Axis Constraint
Press the same axis key (X/Y/Z) twice to toggle the constraint on/off:
```
G + X + X = Enter move mode, constrain to X, then release X constraint
```

### Precise Control
- Move mouse **slowly** near the object for fine adjustments
- Move mouse **far** from the object for coarse adjustments
- Distance-based scaling automatically adjusts sensitivity

### Transform While Viewing
- You can orbit the camera (middle mouse) while in a transform mode
- Switch between axis constraints on-the-fly (press X, then Y while dragging)

### Undo Warning
- Currently, transformations do NOT support traditional undo (Ctrl+Z)
- Use ESC to cancel the current transformation before confirming

---

## Keyboard Layout Quick Reference

```
        1   2   3   4   5   6   7   8   9   0
        ─────────────────────────────────────
    Q   | Transform Mode Selection |
    W   | (Unassigned)             |
    E   | (Unassigned)             |
    R   | ROTATE MODE              |
    T   | (Unassigned)             |
    Y   | Y-AXIS CONSTRAINT        |
    U   | (Unassigned)             |
    I   | (Unassigned)             |
    O   | (Unassigned)             |
    P   | (Unassigned)             |
        
    A   | (Unassigned)             |
    S   | SCALE MODE               |
    D   | (Unassigned)             |
    F   | (Unassigned)             |
    G   | MOVE/GRAB MODE           |
    H   | (Unassigned)             |
    J   | (Unassigned)             |
    K   | (Unassigned)             |
    L   | (Unassigned)             |
        
    Z   | Z-AXIS CONSTRAINT        |
    X   | X-AXIS CONSTRAINT        |
    C   | (Unassigned)             |
    V   | (Unassigned)             |
    B   | (Unassigned)             |
    N   | (Unassigned)             |
    M   | (Unassigned)             |

Special Keys:
    Enter       = Confirm transformation
    ESC         = Cancel transformation
    NumPad 1-7  = View presets
```

---

## Troubleshooting

### "Shortcuts don't work"
- ✓ Make sure viewport is focused (click on it)
- ✓ Ensure an object is selected first
- ✓ Check that you're not typing in a text field

### "Mouse movement not transforming"
- ✓ Press the transform key (G/R/S) first
- ✓ For constrained movement, press the axis key (X/Y/Z) after the mode key
- ✓ Try clicking once on the object to initiate the gizmo

### "Object reverted unexpectedly"
- ✓ You may have pressed ESC or the escape key
- ✓ Use Enter or click to confirm changes

### "Can't switch axis during drag"
- ✓ Press ESC to cancel the current operation
- ✓ Start fresh: G (or R/S), then X/Y/Z, then drag

---

## Advanced: Customization

To customize these shortcuts, edit the following files:
- **Keyboard bindings:** [ThreeDEditorWindow.xaml.cs](hengine/engine/app/ui/ThreeDEditorWindow.xaml.cs#L560-L620)
- **Gizmo logic:** [aetheris_realtime_viewport.cpp](hengine/engine/intern/aetheris/aetheris_realtime_viewport.cpp)
- **IPC messages:** [__boot__.py](hengine/engine/app/ui/scripts/__boot__.py)

---

## Version Information

- **Engine:** HENGINE
- **Shortcut System:** Blender-Compatible v2.0
- **Last Updated:** 2026-05-19

---

*For questions or issues, refer to the main [README.md](README.md) or contact the development team.*
