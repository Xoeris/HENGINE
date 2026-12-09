package hengine;

import java.util.Locale;

/** A 3D vector (metres, or degrees for rotations). Immutable. */
public final class Vec3 {
    public final float x, y, z;

    public static final Vec3 ZERO = new Vec3(0, 0, 0), ONE = new Vec3(1, 1, 1), UP = new Vec3(0, 1, 0),
            RIGHT = new Vec3(1, 0, 0), FORWARD = new Vec3(0, 0, -1);

    public Vec3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }

    public Vec3 add(Vec3 o) { return new Vec3(x + o.x, y + o.y, z + o.z); }
    public Vec3 add(float dx, float dy, float dz) { return new Vec3(x + dx, y + dy, z + dz); }
    public Vec3 sub(Vec3 o) { return new Vec3(x - o.x, y - o.y, z - o.z); }
    public Vec3 mul(float k) { return new Vec3(x * k, y * k, z * k); }
    public Vec3 div(float k) { return new Vec3(x / k, y / k, z / k); }
    public Vec3 neg() { return new Vec3(-x, -y, -z); }

    public float length() { return (float) Math.sqrt(x * x + y * y + z * z); }
    public Vec3 normalized() { float l = length(); return l > 1e-9f ? div(l) : ZERO; }
    public static float dot(Vec3 a, Vec3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
    public static Vec3 cross(Vec3 a, Vec3 b) { return new Vec3(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x); }
    public static float distance(Vec3 a, Vec3 b) { return a.sub(b).length(); }
    public static Vec3 lerp(Vec3 a, Vec3 b, float t) { return a.add(b.sub(a).mul(t)); }

    @Override public boolean equals(Object o) { return o instanceof Vec3 v && v.x == x && v.y == y && v.z == z; }
    @Override public int hashCode() { return Float.hashCode(x) * 31 * 31 + Float.hashCode(y) * 31 + Float.hashCode(z); }
    @Override public String toString() { return String.format(Locale.ROOT, "Vec3(%.3f, %.3f, %.3f)", x, y, z); }
}
