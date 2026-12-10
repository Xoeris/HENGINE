package hengine;

import java.util.Arrays;

/** A scene object: its transform, and its game physics when it has a Rigid Body type in PHYSICS. */
public final class Entity {
    private final String id;

    Entity(String id) { this.id = id; }

    public String getId() { return id; }

    private float[] get() { float[] t = new float[9]; Native.getTransform(id, t); return t; }
    private Vec3 part(int k) { float[] t = get(); return new Vec3(t[k], t[k + 1], t[k + 2]); }
    private void part(int k, Vec3 v) { float[] t = get(); t[k] = v.x; t[k + 1] = v.y; t[k + 2] = v.z; Native.setTransform(id, t); }

    public Vec3 getPosition() { return part(0); }
    public void setPosition(Vec3 v) { part(0, v); }
    /** Degrees, XYZ Euler. */
    public Vec3 getRotation() { return part(3); }
    public void setRotation(Vec3 v) { part(3, v); }
    public Vec3 getScale() { return part(6); }
    public void setScale(Vec3 v) { part(6, v); }

    public void move(float dx, float dy, float dz) { setPosition(getPosition().add(dx, dy, dz)); }
    public void move(Vec3 d) { setPosition(getPosition().add(d)); }
    public void rotate(float dx, float dy, float dz) { setRotation(getRotation().add(dx, dy, dz)); }
    public void rotate(Vec3 d) { setRotation(getRotation().add(d)); }

    // ── game physics ──
    private Vec3 vec(int which) { float[] v = new float[3]; Native.getVec(which, id, v); return new Vec3(v[0], v[1], v[2]); }
    private void vec(int which, Vec3 v) { Native.setVec(which, id, new float[] {v.x, v.y, v.z}); }

    public boolean hasPhysics() { return Native.hasBody(id); }
    /** m / s; setting works on Active bodies. */
    public Vec3 getVelocity() { return vec(0); }
    public void setVelocity(Vec3 v) { vec(0, v); }
    /** Radians / s, world axes. */
    public Vec3 getAngularVelocity() { return vec(1); }
    public void setAngularVelocity(Vec3 v) { vec(1, v); }
    /** Newtons for this tick (call it every update for a steady push). */
    public void addForce(Vec3 f) { vec(2, f); }
    public void addForce(float x, float y, float z) { addForce(new Vec3(x, y, z)); }
    /** An instant kick (mass * velocity change), e.g. a jump. */
    public void addImpulse(Vec3 j) { vec(3, j); }
    public void addImpulse(float x, float y, float z) { addImpulse(new Vec3(x, y, z)); }
    public void addTorque(Vec3 t) { vec(4, t); }
    public void addTorque(float x, float y, float z) { addTorque(new Vec3(x, y, z)); }
    public boolean isPhysicsEnabled() { return Native.getPhysicsEnabled(id); }
    public void setPhysicsEnabled(boolean on) { Native.setPhysicsEnabled(id, on); }

    /** Ids of what this object touched in the last tick ("ground" for the ground plane). */
    public String[] getCollisions() { return Arrays.stream(Native.collisions(id).split("\n")).filter(s -> !s.isEmpty()).toArray(String[]::new); }
    public boolean isTouching() { return getCollisions().length > 0; }
    public boolean isTouching(String other) { return Arrays.asList(getCollisions()).contains(other); }
    public boolean isTouching(Entity other) { return other != null && isTouching(other.id); }
    public boolean isGrounded() { return isTouching("ground"); }

    @Override public boolean equals(Object o) { return o instanceof Entity g && g.id.equals(id); }
    @Override public int hashCode() { return id.hashCode(); }
    @Override public String toString() { return "Entity(\"" + id + "\")"; }
}
