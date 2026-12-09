/* HENGINE Core - the game script API: the one contract every scripting language (C#, C++, Java) talks to.
 *
 * Plain C, so any runtime can bind it (C# through function pointers / P/Invoke, C++ directly, Java through JNI).
 *
 *   The host -> a runtime   A script runtime is a DLL next to HENGINECore.exe named HENGINEScript*.dll that exports
 *                           `const HzScriptRuntime* HzGetScriptRuntime(const HzScriptApi* api)`. The host calls it once,
 *                           hands over the API table below, and runs the scripts of that runtime's language through it.
 *   A runtime -> the host   Scripts read and change the game through HzScriptApi (objects, physics, input, time, VFX).
 *
 * Everything runs on the GAME thread: a script's Start / Update and every API call it makes happen there, one tick at a time
 * (60 ticks / s, scaled by the Time object). Ids and names are UTF-8. Transforms are 9 floats: position xyz, rotation xyz
 * (degrees, the viewport's Rz*Ry*Rx), scale xyz. "Output buffer" functions return the length they needed (without the 0),
 * so a call with cap 0 asks for the size.
 */
#ifndef HZ_SCRIPT_API_H
#define HZ_SCRIPT_API_H

#ifdef __cplusplus
extern "C" {
#endif

#define HZ_SCRIPT_API_VERSION 1

typedef struct HzScriptApi {
    int version;   /* HZ_SCRIPT_API_VERSION */

    /* ── log: "[tag] message" in the editor's Console ── */
    void (*Log)(const char* tag, const char* message);

    /* ── objects ── */
    int (*ObjectExists)(const char* id);                         /* 1 when the scene has this entity */
    int (*ListObjects)(char* out, int cap);                      /* every entity id, newline-separated */
    int (*GetTransform)(const char* id, float out9[9]);          /* 1 when the entity exists */
    int (*SetTransform)(const char* id, const float in9[9]);

    /* ── game physics (objects with a Rigid Body type in PHYSICS; all 0 / no-op for others) ── */
    int (*HasBody)(const char* id);
    int (*GetVelocity)(const char* id, float out3[3]);           /* m / s */
    int (*SetVelocity)(const char* id, const float v3[3]);       /* Active bodies only */
    int (*GetAngularVelocity)(const char* id, float out3[3]);    /* radians / s, world axes */
    int (*SetAngularVelocity)(const char* id, const float v3[3]);
    int (*AddForce)(const char* id, const float f3[3]);          /* newtons for this tick (call every Update for a steady push) */
    int (*AddImpulse)(const char* id, const float j3[3]);        /* an instant kick: mass * velocity change */
    int (*AddTorque)(const char* id, const float t3[3]);
    int (*GetPhysicsEnabled)(const char* id);
    int (*SetPhysicsEnabled)(const char* id, int on);
    int (*GetCollisions)(const char* id, char* out, int cap);    /* what it touched last tick, newline-separated; "ground" = the ground plane */

    /* ── input (key names: "A".."Z", "0".."9", "LEFT" "UP" "RIGHT" "DOWN" "SPACE" "SHIFT" "CTRL" "ENTER" "ESCAPE" "TAB") ── */
    int (*KeyDown)(const char* name);                            /* held */
    int (*KeyPressed)(const char* name);                         /* went down this tick */
    void (*MouseDelta)(float out2[2]);                           /* pixels moved since the previous tick */
    void (*MousePos)(float out2[2]);                             /* window pixels */
    int (*MouseButton)(int n);                                   /* 0 left, 1 right, 2 middle */
    float (*Scroll)(void);                                       /* wheel steps this tick */
    void (*LockCursor)(int on);                                  /* hide the cursor and hold it in the window (relative mouse) */

    /* ── time ── */
    double (*Time)(void);                                        /* game seconds since Play (the Time object's speed applies) */
    long long (*Frame)(void);                                    /* ticks since Play */
    float (*DeltaTime)(void);                                    /* this tick's dt (1/60 * the Time object's speed) */

    /* ── VFX (by the VFX object's name or id; changes are live only: Stop restores the editor's values) ── */
    int (*VfxStrike)(const char* nameOrId);                      /* fire a Strike / Strand now */
    /* settings as a JSON object: playing, kind ("Lightning" "Fire" "Water" "Wind" or 1-4), mode ("Strike" "Surround" "Dynamic"
       "Statical" "Strand" or 0-4), target / player (entity id, "@camera" or ""), surround_player, color [r, g, b], intensity, size,
       speed, rate, inner_glow, outer_glow. Returns 1 when the VFX exists and every key was known. */
    int (*VfxSet)(const char* nameOrId, const char* settingsJson);
    int (*VfxGet)(const char* nameOrId, char* out, int cap);     /* its current settings as JSON; 0 when there is no such VFX */
} HzScriptApi;

/* A language runtime. Every call that can fail fills err (cap errCap, may be truncated) and *line (0 when unknown). */
typedef struct HzScriptRuntime {
    int version;              /* HZ_SCRIPT_API_VERSION it was built for */
    const char* language;     /* "csharp", "cpp", "java" */
    const char* name;         /* shown in the Console, e.g. "C# (CoreCLR)" */

    /* checks a script without running it (the editor shows the result as it is typed); 1 = ok */
    int (*Check)(const char* asset, const char* source, char* err, int errCap, int* line);
    /* one script attached to one object; null on failure */
    void* (*Create)(const char* entityId, const char* asset, const char* source, char* err, int errCap, int* line);
    int (*Start)(void* instance, char* err, int errCap, int* line);                    /* once, before the first Update */
    int (*Update)(void* instance, float dt, char* err, int errCap, int* line);         /* every tick */
    /* hot reload while playing: switch to the edited source, keeping the state the script built up; 0 keeps the old code */
    int (*Reload)(void* instance, const char* source, char* err, int errCap, int* line);
    void (*Destroy)(void* instance);                                                   /* at Stop */

    /* the editor's scripting console (optional, null when the language has none): runs `source` against the scene snapshot
       (JSON) in mode "exec" (a script) or "eval" (a console line: the value of an expression is printed). Variables persist
       between runs. Returns the length of the result JSON (an "editor_script_result" message: ok, ops, output, error, line),
       which EditorScriptResult then copies into out (cap bytes, 0-terminated). */
    int (*EditorScript)(const char* source, const char* sceneJson, const char* mode);
    int (*EditorScriptResult)(char* out, int cap);
} HzScriptRuntime;

typedef const HzScriptRuntime* (*HzGetScriptRuntimeFn)(const HzScriptApi* api);

#ifdef __cplusplus
}
#endif

#endif /* HZ_SCRIPT_API_H */
