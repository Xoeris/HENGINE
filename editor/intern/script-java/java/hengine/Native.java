package hengine;

/**
 * The engine's script API (hz_script_api.h). HENGINEScriptJava.dll binds these to the engine (RegisterNatives) before any
 * script runs. Everything runs on the GAME thread.
 */
final class Native {
    private Native() {}

    static native void log(String tag, String message);

    static native boolean exists(String id);
    static native String list();                                   // every entity id, newline-separated
    static native boolean getTransform(String id, float[] out9);
    static native void setTransform(String id, float[] in9);

    static native boolean hasBody(String id);
    static native boolean getVec(int which, String id, float[] out3);   // 0 velocity, 1 angular velocity
    static native boolean setVec(int which, String id, float[] in3);    // 0 velocity, 1 angular velocity, 2 force, 3 impulse, 4 torque
    static native boolean getPhysicsEnabled(String id);
    static native void setPhysicsEnabled(String id, boolean on);
    static native String collisions(String id);                    // newline-separated, "ground" = the ground plane

    static native boolean keyDown(String name);
    static native boolean keyPressed(String name);
    static native void mouse(int which, float[] out2);             // 0 delta, 1 position
    static native boolean mouseButton(int n);
    static native float scroll();
    static native void lockCursor(boolean on);

    static native double time();
    static native long frame();
    static native float deltaTime();

    static native boolean vfxStrike(String name);
    static native boolean vfxSet(String name, String json);
    static native String vfxGet(String name);
}
