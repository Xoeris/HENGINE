package hengine;

/**
 * A Java GAME script (HENGINE's own style, the same as C#): extend it, override onStart / onUpdate. The engine makes one per
 * object it is attached to, calls onStart() once and onUpdate(dt) every tick (60 / s, scaled by the Time object).
 * `import hengine.*` and `log(...)` are there for you:
 *
 * <pre>
 * public class Movement extends Script {
 *     public float speed = 3f;
 *
 *     &#64;Override public void onUpdate(float dt) {
 *         rotate(0, 45 * dt, 0);
 *         if (Input.key(Key.W)) move(0, 0, -speed * dt);
 *         if (Input.pressed(Key.SPACE) &amp;&amp; entity.isGrounded()) entity.addImpulse(0, 5, 0);
 *         log("t =", Time.seconds());
 *     }
 * }
 * </pre>
 */
public abstract class Script {
    /** The object this script is attached to. */
    public Entity entity;

    /** Once, when Play starts. */
    public void onStart() {}
    /** Every tick; dt is the tick's seconds (1/60 scaled by the Time object). */
    public void onUpdate(float dt) {}
    /** After a hot reload swapped in edited code while the game runs. */
    public void onReload() {}

    public Vec3 getPosition() { return entity.getPosition(); }
    public void setPosition(Vec3 v) { entity.setPosition(v); }
    public Vec3 getRotation() { return entity.getRotation(); }
    public void setRotation(Vec3 v) { entity.setRotation(v); }
    public Vec3 getScale() { return entity.getScale(); }
    public void setScale(Vec3 v) { entity.setScale(v); }
    public void move(float dx, float dy, float dz) { entity.move(dx, dy, dz); }
    public void rotate(float dx, float dy, float dz) { entity.rotate(dx, dy, dz); }
}
