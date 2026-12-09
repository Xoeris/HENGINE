package hengine;

import java.util.Arrays;

/** The scene: finding objects. */
public final class Scene {
    private Scene() {}

    /** The object with this id, or null. */
    public static Entity find(String id) { return id != null && Native.exists(id) ? new Entity(id) : null; }

    /** Every object in the scene. */
    public static Entity[] all() {
        return Arrays.stream(Native.list().split("\n")).filter(s -> !s.isEmpty()).map(Entity::new).toArray(Entity[]::new);
    }
}
