// What a C# GAME script sees (HENGINE's own style). A script is a class deriving from Script; the engine makes one per object it is
// attached to, calls OnStart() once and OnUpdate(dt) every tick (60 / s, scaled by the Time object):
//
//     public class Mover : Script
//     {
//         float speed = 3f;
//
//         public override void OnUpdate(float dt)
//         {
//             if (Input.Key(Key.W)) Position += new Vec3(0, 0, -speed * dt);
//             if (Input.Pressed(Key.Space) && Entity.Grounded) Entity.AddImpulse(0, 5, 0);
//             Log("t =", Time.Seconds);
//         }
//     }
//
// Everything here calls the engine's script API (engine-host/hz_script_api.h) on the GAME thread.
using System.Text.Json;
using HENGINE.Scripting;

namespace HENGINE;

/// <summary>A 2D vector (mouse pixels).</summary>
public struct Vec2 : IEquatable<Vec2>
{
    public float X, Y;
    public Vec2(float x, float y) { X = x; Y = y; }

    public static readonly Vec2 Zero = new(0, 0), One = new(1, 1);

    public static Vec2 operator +(Vec2 a, Vec2 b) => new(a.X + b.X, a.Y + b.Y);
    public static Vec2 operator -(Vec2 a, Vec2 b) => new(a.X - b.X, a.Y - b.Y);
    public static Vec2 operator -(Vec2 a) => new(-a.X, -a.Y);
    public static Vec2 operator *(Vec2 a, float k) => new(a.X * k, a.Y * k);
    public static Vec2 operator *(float k, Vec2 a) => a * k;
    public static Vec2 operator /(Vec2 a, float k) => new(a.X / k, a.Y / k);
    public static bool operator ==(Vec2 a, Vec2 b) => a.Equals(b);
    public static bool operator !=(Vec2 a, Vec2 b) => !a.Equals(b);

    public float Length => MathF.Sqrt(X * X + Y * Y);
    public Vec2 Normalized { get { float l = Length; return l > 1e-9f ? this / l : Zero; } }

    public bool Equals(Vec2 o) => X == o.X && Y == o.Y;
    public override bool Equals(object? o) => o is Vec2 v && Equals(v);
    public override int GetHashCode() => HashCode.Combine(X, Y);
    public override string ToString() => $"Vec2({X:0.000}, {Y:0.000})";
}

/// <summary>A 3D vector (metres, or degrees for rotations).</summary>
public struct Vec3 : IEquatable<Vec3>
{
    public float X, Y, Z;
    public Vec3(float x, float y, float z) { X = x; Y = y; Z = z; }

    public static readonly Vec3 Zero = new(0, 0, 0), One = new(1, 1, 1), Up = new(0, 1, 0), Right = new(1, 0, 0), Forward = new(0, 0, -1);

    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3 operator -(Vec3 a) => new(-a.X, -a.Y, -a.Z);
    public static Vec3 operator *(Vec3 a, float k) => new(a.X * k, a.Y * k, a.Z * k);
    public static Vec3 operator *(float k, Vec3 a) => a * k;
    public static Vec3 operator /(Vec3 a, float k) => new(a.X / k, a.Y / k, a.Z / k);
    public static bool operator ==(Vec3 a, Vec3 b) => a.Equals(b);
    public static bool operator !=(Vec3 a, Vec3 b) => !a.Equals(b);
    public static implicit operator Vec3((float x, float y, float z) t) => new(t.x, t.y, t.z);

    public float Length => MathF.Sqrt(X * X + Y * Y + Z * Z);
    public Vec3 Normalized { get { float l = Length; return l > 1e-9f ? this / l : Zero; } }
    public static float Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public static Vec3 Cross(Vec3 a, Vec3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public static float Distance(Vec3 a, Vec3 b) => (a - b).Length;
    public static Vec3 Lerp(Vec3 a, Vec3 b, float t) => a + (b - a) * t;

    public bool Equals(Vec3 o) => X == o.X && Y == o.Y && Z == o.Z;
    public override bool Equals(object? o) => o is Vec3 v && Equals(v);
    public override int GetHashCode() => HashCode.Combine(X, Y, Z);
    public override string ToString() => $"Vec3({X:0.000}, {Y:0.000}, {Z:0.000})";

    internal static unsafe Vec3 From(float* p) => new(p[0], p[1], p[2]);
}

/// <summary>Keyboard keys for Input.Key / Input.Pressed.</summary>
public enum Key
{
    A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    D0, D1, D2, D3, D4, D5, D6, D7, D8, D9,
    Left, Up, Right, Down, Space, Shift, Ctrl, Enter, Escape, Tab,
}

/// <summary>A scene object: its transform, and its game physics when it has a Rigid Body type in PHYSICS.</summary>
public sealed unsafe class Entity : IEquatable<Entity>
{
    public string Id { get; }
    internal Entity(string id) { Id = id; }

    float[] Get()
    {
        var t = new float[9];
        fixed (byte* id = Native.Z(Id)) fixed (float* p = t) Native.Api->GetTransform(id, p);
        return t;
    }

    void Set(float[] t)
    {
        fixed (byte* id = Native.Z(Id)) fixed (float* p = t) Native.Api->SetTransform(id, p);
    }

    Vec3 Part(int k) { var t = Get(); return new Vec3(t[k], t[k + 1], t[k + 2]); }
    void Part(int k, Vec3 v) { var t = Get(); t[k] = v.X; t[k + 1] = v.Y; t[k + 2] = v.Z; Set(t); }

    public Vec3 Position { get => Part(0); set => Part(0, value); }
    /// <summary>Degrees, XYZ Euler.</summary>
    public Vec3 Rotation { get => Part(3); set => Part(3, value); }
    public Vec3 Scale { get => Part(6); set => Part(6, value); }

    public void Move(float dx, float dy, float dz) => Position += new Vec3(dx, dy, dz);
    public void Move(Vec3 d) => Position += d;
    public void Rotate(float dx, float dy, float dz) => Rotation += new Vec3(dx, dy, dz);
    public void Rotate(Vec3 d) => Rotation += d;

    // ── game physics ──
    int Call(delegate* unmanaged<byte*, float*, int> fn, Vec3 v)
    {
        float* p = stackalloc float[3] { v.X, v.Y, v.Z };
        fixed (byte* id = Native.Z(Id)) return fn(id, p);
    }

    Vec3 Read(delegate* unmanaged<byte*, float*, int> fn)
    {
        float* p = stackalloc float[3];
        fixed (byte* id = Native.Z(Id)) fn(id, p);
        return Vec3.From(p);
    }

    public bool HasPhysics { get { fixed (byte* id = Native.Z(Id)) return Native.Api->HasBody(id) != 0; } }
    /// <summary>m / s. Setting it works on Active bodies.</summary>
    public Vec3 Velocity { get => Read(Native.Api->GetVelocity); set => Call(Native.Api->SetVelocity, value); }
    /// <summary>Radians / s, world axes.</summary>
    public Vec3 AngularVelocity { get => Read(Native.Api->GetAngularVelocity); set => Call(Native.Api->SetAngularVelocity, value); }
    /// <summary>Newtons for this tick (call it every OnUpdate for a steady push).</summary>
    public void AddForce(Vec3 f) => Call(Native.Api->AddForce, f);
    public void AddForce(float x, float y, float z) => AddForce(new Vec3(x, y, z));
    /// <summary>An instant kick (mass * velocity change), e.g. a jump.</summary>
    public void AddImpulse(Vec3 j) => Call(Native.Api->AddImpulse, j);
    public void AddImpulse(float x, float y, float z) => AddImpulse(new Vec3(x, y, z));
    public void AddTorque(Vec3 t) => Call(Native.Api->AddTorque, t);
    public void AddTorque(float x, float y, float z) => AddTorque(new Vec3(x, y, z));

    public bool PhysicsEnabled
    {
        get { fixed (byte* id = Native.Z(Id)) return Native.Api->GetPhysicsEnabled(id) != 0; }
        set { fixed (byte* id = Native.Z(Id)) Native.Api->SetPhysicsEnabled(id, value ? 1 : 0); }
    }

    /// <summary>Ids of what this object touched in the last tick ("ground" for the ground plane).</summary>
    public string[] Collisions
    {
        get
        {
            byte[] id = Native.Z(Id);
            return Native.Read((b, n) => { fixed (byte* p = id) return Native.Api->GetCollisions(p, (byte*)b, n); })
                         .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
    }

    public bool IsTouching() => Collisions.Length > 0;
    public bool IsTouching(Entity other) => Collisions.Contains(other.Id);
    public bool IsTouching(string id) => Collisions.Contains(id);
    public bool Grounded => Collisions.Contains("ground");

    public bool Equals(Entity? o) => o is not null && o.Id == Id;
    public override bool Equals(object? o) => o is Entity g && Equals(g);
    public override int GetHashCode() => Id.GetHashCode();
    public override string ToString() => $"Entity(\"{Id}\")";
}

/// <summary>The scene: finding objects.</summary>
public static unsafe class Scene
{
    /// <summary>The object with this id, or null.</summary>
    public static Entity? Find(string id)
    {
        fixed (byte* p = Native.Z(id)) return Native.Api->ObjectExists(p) != 0 ? new Entity(id) : null;
    }

    /// <summary>Every object in the scene.</summary>
    public static Entity[] All =>
        Native.Read((b, n) => Native.Api->ListObjects((byte*)b, n)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(i => new Entity(i)).ToArray();
}

/// <summary>A script: derive from it, override OnStart / OnUpdate. The engine makes one per object it is attached to.</summary>
public abstract class Script
{
    /// <summary>The object this script is attached to.</summary>
    public Entity Entity { get; private set; } = null!;
    internal void Attach(string id) => Entity = new Entity(id);

    /// <summary>Once, when Play starts (after every script was created).</summary>
    public virtual void OnStart() { }
    /// <summary>Every tick; dt is the tick's seconds (1/60 scaled by the Time object).</summary>
    public virtual void OnUpdate(float dt) { }
    /// <summary>After a hot reload swapped in edited code while the game runs.</summary>
    public virtual void OnReload() { }

    public Vec3 Position { get => Entity.Position; set => Entity.Position = value; }
    public Vec3 Rotation { get => Entity.Rotation; set => Entity.Rotation = value; }
    public Vec3 Scale { get => Entity.Scale; set => Entity.Scale = value; }
    public void Move(float dx, float dy, float dz) => Entity.Move(dx, dy, dz);
    public void Rotate(float dx, float dy, float dz) => Entity.Rotate(dx, dy, dz);
}

/// <summary>Keyboard and mouse.</summary>
public static unsafe class Input
{
    static string Name(Key k) => k switch
    {
        >= HENGINE.Key.D0 and <= HENGINE.Key.D9 => ((int)k - (int)HENGINE.Key.D0).ToString(),   // (qualified: inside Input, `Key` is the method)
        _ => k.ToString().ToUpperInvariant(),
    };

    /// <summary>True while the key is held.</summary>
    public static bool Key(Key key) => Key(Name(key));
    /// <summary>The same with a name: "A".."Z", "0".."9", "LEFT" "UP" "RIGHT" "DOWN" "SPACE" "SHIFT" "CTRL" "ENTER" "ESCAPE" "TAB".</summary>
    public static bool Key(string name) { fixed (byte* p = Native.Z(name)) return Native.Api->KeyDown(p) != 0; }
    /// <summary>True on the tick the key went down.</summary>
    public static bool Pressed(Key key) => Pressed(Name(key));
    public static bool Pressed(string name) { fixed (byte* p = Native.Z(name)) return Native.Api->KeyPressed(p) != 0; }
    /// <summary>Pixels the mouse moved since the previous tick (not multiplied by dt).</summary>
    public static Vec2 MouseDelta() { float* p = stackalloc float[2]; Native.Api->MouseDelta(p); return new Vec2(p[0], p[1]); }
    /// <summary>The mouse in window pixels.</summary>
    public static Vec2 MousePosition() { float* p = stackalloc float[2]; Native.Api->MousePos(p); return new Vec2(p[0], p[1]); }
    /// <summary>0 left, 1 right, 2 middle.</summary>
    public static bool MouseButton(int n) => Native.Api->MouseButton(n) != 0;
    /// <summary>Wheel steps this tick.</summary>
    public static float Scroll() => Native.Api->Scroll();
    /// <summary>Hides the cursor and holds it in the game window (relative mouse: turning never stops at the screen edge). The
    /// cursor is let go by itself when Play stops, the window loses focus or the Time object pauses the scene.</summary>
    public static void LockCursor(bool on = true) => Native.Api->LockCursor(on ? 1 : 0);
}

/// <summary>Game time.</summary>
public static unsafe class Time
{
    /// <summary>Game seconds since Play (the Time object's speed applies).</summary>
    public static double Seconds => Native.Api->Time();
    /// <summary>Ticks since Play.</summary>
    public static long Frame => Native.Api->Frame();
    /// <summary>This tick's seconds.</summary>
    public static float DeltaTime => Native.Api->DeltaTime();
}

/// <summary>VFX objects, by name or id. Changes are live only: Stop restores the editor's values.</summary>
public static unsafe class Vfx
{
    /// <summary>Fires a Strike / Strand now.</summary>
    public static bool Strike(string name) { fixed (byte* p = Native.Z(name)) return Native.Api->VfxStrike(p) != 0; }
    public static bool Play(string name) => Set(name, new { playing = true });
    public static bool Stop(string name) => Set(name, new { playing = false });

    /// <summary>Changes settings, e.g. Vfx.Set("Bolt", new { intensity = 2, color = new[] { 1f, .4f, .2f }, mode = "Strand" }).
    /// Keys: playing, kind, mode, target, player, surround_player, color, intensity, size, speed, rate, inner_glow, outer_glow.
    /// A JSON string works too. True when the VFX exists and every key was known.</summary>
    public static bool Set(string name, object settings)
    {
        string json = settings as string ?? JsonSerializer.Serialize(settings);
        fixed (byte* n = Native.Z(name)) fixed (byte* j = Native.Z(json)) return Native.Api->VfxSet(n, j) != 0;
    }

    /// <summary>The VFX's current settings, or null when there is no such VFX.</summary>
    public static JsonElement? Get(string name)
    {
        byte[] n = Native.Z(name);
        string json = Native.Read((b, cap) => { fixed (byte* p = n) return Native.Api->VfxGet(p, (byte*)b, cap); });
        if (json.Length == 0) return null;
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}

/// <summary>The editor's Console. Log("hello", x) works anywhere in a script.</summary>
public static class Debug
{
    [ThreadStatic] static string? _tag;

    public static void Log(params object?[] values) => Native.Log(_tag ?? "C#", string.Join(" ", values.Select(v => v?.ToString() ?? "null")));

    internal static IDisposable Scope(string tag) => new TagScope(tag);

    sealed class TagScope : IDisposable
    {
        readonly string? _prev;
        public TagScope(string tag) { _prev = _tag; _tag = tag; }
        public void Dispose() => _tag = _prev;
    }
}
