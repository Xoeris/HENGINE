package hengine;

/** Keyboard keys for Input.key / Input.pressed. */
public enum Key {
    A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    D0, D1, D2, D3, D4, D5, D6, D7, D8, D9,
    LEFT, UP, RIGHT, DOWN, SPACE, SHIFT, CTRL, ENTER, ESCAPE, TAB;

    /** The engine's name for the key ("W", "1", "SPACE"). */
    String engineName() {
        int o = ordinal();
        return o >= D0.ordinal() && o <= D9.ordinal() ? String.valueOf(o - D0.ordinal()) : name();
    }
}
