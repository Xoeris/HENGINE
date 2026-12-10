package hengine;

import java.util.Arrays;
import java.util.stream.Collectors;

/** The editor's Console. log("hello", x) works anywhere in a script (System.out and System.err land there too). */
public final class Debug {
    private Debug() {}

    static final ThreadLocal<String> TAG = ThreadLocal.withInitial(() -> "Java");

    public static void log(Object... values) {
        Native.log(TAG.get(), Arrays.stream(values).map(String::valueOf).collect(Collectors.joining(" ")));
    }
}
