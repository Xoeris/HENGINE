package hengine;

import java.util.Locale;

/** A 2D vector (mouse pixels). Immutable. */
public final class Vec2 {
    public final float x, y;

    public static final Vec2 ZERO = new Vec2(0, 0), ONE = new Vec2(1, 1);

    public Vec2(float x, float y) { this.x = x; this.y = y; }

    public Vec2 add(Vec2 o) { return new Vec2(x + o.x, y + o.y); }
    public Vec2 sub(Vec2 o) { return new Vec2(x - o.x, y - o.y); }
    public Vec2 mul(float k) { return new Vec2(x * k, y * k); }
    public float length() { return (float) Math.sqrt(x * x + y * y); }

    @Override public boolean equals(Object o) { return o instanceof Vec2 v && v.x == x && v.y == y; }
    @Override public int hashCode() { return Float.hashCode(x) * 31 + Float.hashCode(y); }
    @Override public String toString() { return String.format(Locale.ROOT, "Vec2(%.3f, %.3f)", x, y); }
}
