package hengine;

/** Keyboard and mouse. Key names: "A".."Z", "0".."9", "LEFT" "UP" "RIGHT" "DOWN" "SPACE" "SHIFT" "CTRL" "ENTER" "ESCAPE" "TAB". */
public final class Input {
    private Input() {}

    /** True while the key is held. */
    public static boolean key(Key key) { return Native.keyDown(key.engineName()); }
    /** The same with a name: "A".."Z", "0".."9", "LEFT" "UP" "RIGHT" "DOWN" "SPACE" "SHIFT" "CTRL" "ENTER" "ESCAPE" "TAB". */
    public static boolean key(String name) { return Native.keyDown(name); }
    /** True on the tick the key went down. */
    public static boolean pressed(Key key) { return Native.keyPressed(key.engineName()); }
    public static boolean pressed(String name) { return Native.keyPressed(name); }
    /** Pixels the mouse moved since the previous tick (not multiplied by dt). */
    public static Vec2 mouseDelta() { float[] v = new float[2]; Native.mouse(0, v); return new Vec2(v[0], v[1]); }
    /** The mouse in window pixels. */
    public static Vec2 mousePosition() { float[] v = new float[2]; Native.mouse(1, v); return new Vec2(v[0], v[1]); }
    /** 0 left, 1 right, 2 middle. */
    public static boolean mouseButton(int n) { return Native.mouseButton(n); }
    /** Wheel steps this tick. */
    public static float scroll() { return Native.scroll(); }
    /** Hides the cursor and holds it in the window (relative mouse); let go by itself at Stop, focus loss or pause. */
    public static void lockCursor(boolean on) { Native.lockCursor(on); }
}
