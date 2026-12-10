package hengine;

/** VFX objects, by name or id. Changes are live only: Stop restores the editor's values. */
public final class Vfx {
    private Vfx() {}

    /** Fires a Strike / Strand now. */
    public static boolean strike(String name) { return Native.vfxStrike(name); }

    /**
     * Changes settings, given as JSON: Vfx.set("Bolt", "{\"intensity\": 2, \"mode\": \"Strand\"}"). Keys: playing, kind, mode,
     * target, player, surround_player, color, intensity, size, speed, rate, inner_glow, outer_glow. True when the VFX exists
     * and every key was known.
     */
    public static boolean set(String name, String json) { return Native.vfxSet(name, json); }
    public static boolean play(String name) { return set(name, "{\"playing\": true}"); }
    public static boolean stop(String name) { return set(name, "{\"playing\": false}"); }
    /** The current settings as JSON, or "" when there is no such VFX. */
    public static String get(String name) { return Native.vfxGet(name); }
}
