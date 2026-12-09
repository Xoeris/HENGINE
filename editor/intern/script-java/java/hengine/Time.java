package hengine;

/** Game time. */
public final class Time {
    private Time() {}

    /** Game seconds since Play (the Time object's speed applies). */
    public static double seconds() { return Native.time(); }
    /** Ticks since Play. */
    public static long frame() { return Native.frame(); }
    /** This tick's seconds. */
    public static float deltaTime() { return Native.deltaTime(); }
}
