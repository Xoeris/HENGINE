// HENGINE - the C++ GAME script API (HENGINE's own style, the same as C#). Every C++ script sees this (it is included for you). A
// script is a class deriving from Script; the engine makes one per object it is attached to, calls OnStart() once and
// OnUpdate(dt) every tick (60 / s, scaled by the Time object):
//
//     class Movement : public Script {
//     public:
//         float speed = 3.0f;
//
//         void OnUpdate(float dt) override {
//             Rotate(0, 45 * dt, 0);
//             if (Input::Key(Key::W)) Move(0, 0, -speed * dt);
//             if (Input::Pressed(Key::Space) && entity.Grounded()) entity.AddImpulse(0, 5, 0);
//             Log("t =", Time::Seconds());
//         }
//     };
//
// Everything here calls the engine's script API (hz_script_api.h) on the GAME thread. Each script compiles to its own DLL
// (MSVC, C++17, /EHsc); a crash or an uncaught exception stops that script and is reported, the game keeps running.
// Hot reload: the edited script replaces the object's script with a fresh one (OnStart() runs again, then OnReload()).
#pragma once
#include <cmath>
#include <cstdio>
#include <cstring>
#include <sstream>
#include <string>
#include <vector>

#include "hz_script_api.h"

namespace hz {

inline const HzScriptApi* g_api = nullptr;   // set by the engine before the script is created
inline std::string g_tag = "C++";            // "[object:script]" for Log

// ── output-buffer calls: ask for the size, then fill ──
template <class F>
inline std::string ReadString(F call) {
    int n = call(nullptr, 0);
    if (n <= 0) return {};
    std::string s((size_t)n + 1, '\0');
    call(s.data(), n + 1);
    s.resize((size_t)n);
    return s;
}

inline std::vector<std::string> SplitLines(const std::string& s) {
    std::vector<std::string> out;
    std::string cur;
    for (char c : s) {
        if (c == '\n') { if (!cur.empty()) out.push_back(cur); cur.clear(); }
        else cur += c;
    }
    if (!cur.empty()) out.push_back(cur);
    return out;
}

/// A 2D vector (mouse pixels).
struct Vec2 {
    float x = 0, y = 0;
    Vec2() = default;
    Vec2(float x_, float y_) : x(x_), y(y_) {}
    Vec2 operator+(Vec2 o) const { return {x + o.x, y + o.y}; }
    Vec2 operator-(Vec2 o) const { return {x - o.x, y - o.y}; }
    Vec2 operator*(float k) const { return {x * k, y * k}; }
    float Length() const { return std::sqrt(x * x + y * y); }
};

/// Keyboard keys for Input::Key / Input::Pressed.
enum class Key {
    A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    D0, D1, D2, D3, D4, D5, D6, D7, D8, D9,
    Left, Up, Right, Down, Space, Shift, Ctrl, Enter, Escape, Tab,
};
inline std::string KeyName(Key k) {
    static const char* names[] = {"A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L", "M", "N", "O", "P", "Q", "R", "S", "T", "U", "V", "W", "X", "Y", "Z",
                                  "0", "1", "2", "3", "4", "5", "6", "7", "8", "9", "LEFT", "UP", "RIGHT", "DOWN", "SPACE", "SHIFT", "CTRL", "ENTER", "ESCAPE", "TAB"};
    return names[(int)k];
}

/// A 3D vector (metres, or degrees for rotations).
struct Vec3 {
    float x = 0, y = 0, z = 0;
    Vec3() = default;
    Vec3(float x_, float y_, float z_) : x(x_), y(y_), z(z_) {}

    Vec3 operator+(Vec3 o) const { return {x + o.x, y + o.y, z + o.z}; }
    Vec3 operator-(Vec3 o) const { return {x - o.x, y - o.y, z - o.z}; }
    Vec3 operator-() const { return {-x, -y, -z}; }
    Vec3 operator*(float k) const { return {x * k, y * k, z * k}; }
    Vec3 operator/(float k) const { return {x / k, y / k, z / k}; }
    Vec3& operator+=(Vec3 o) { x += o.x; y += o.y; z += o.z; return *this; }
    Vec3& operator-=(Vec3 o) { x -= o.x; y -= o.y; z -= o.z; return *this; }
    Vec3& operator*=(float k) { x *= k; y *= k; z *= k; return *this; }
    bool operator==(Vec3 o) const { return x == o.x && y == o.y && z == o.z; }
    bool operator!=(Vec3 o) const { return !(*this == o); }

    float Length() const { return std::sqrt(x * x + y * y + z * z); }
    Vec3 Normalized() const { float l = Length(); return l > 1e-9f ? *this / l : Vec3(); }
    static float Dot(Vec3 a, Vec3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
    static Vec3 Cross(Vec3 a, Vec3 b) { return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x}; }
    static float Distance(Vec3 a, Vec3 b) { return (a - b).Length(); }
    static Vec3 Lerp(Vec3 a, Vec3 b, float t) { return a + (b - a) * t; }
};
inline Vec3 operator*(float k, Vec3 v) { return v * k; }
inline std::ostream& operator<<(std::ostream& o, Vec3 v) {
    char buf[96];
    std::snprintf(buf, sizeof buf, "Vec3(%.3f, %.3f, %.3f)", v.x, v.y, v.z);
    return o << buf;
}

/// The editor's Console: Log("hello", x, pos) - values separated by spaces.
template <class... A>
inline void Log(const A&... values) {
    std::ostringstream s;
    s.imbue(std::locale::classic());
    s << std::boolalpha;
    bool first = true;
    ((s << (first ? "" : " ") << values, first = false), ...);
    g_api->Log(g_tag.c_str(), s.str().c_str());
}

/// A scene object: its transform, and its game physics when it has a Rigid Body type in PHYSICS.
class Entity {
public:
    Entity() = default;
    explicit Entity(std::string id) : id_(std::move(id)) {}
    const std::string& Id() const { return id_; }
    bool operator==(const Entity& o) const { return id_ == o.id_; }

    /// false for the empty Entity that Scene::Find returns when there is no such object
    bool Valid() const { return !id_.empty(); }

    Vec3 Position() const { return Part(0); }
    void Position(Vec3 v) const { Part(0, v); }
    /// Degrees, XYZ Euler.
    Vec3 Rotation() const { return Part(3); }
    void Rotation(Vec3 v) const { Part(3, v); }
    Vec3 Scale() const { return Part(6); }
    void Scale(Vec3 v) const { Part(6, v); }
    void Move(float dx, float dy, float dz) const { Position(Position() + Vec3(dx, dy, dz)); }
    void Move(Vec3 d) const { Position(Position() + d); }
    void Rotate(float dx, float dy, float dz) const { Rotation(Rotation() + Vec3(dx, dy, dz)); }
    void Rotate(Vec3 d) const { Rotation(Rotation() + d); }

    // ── game physics ──
    bool HasPhysics() const { return g_api->HasBody(id_.c_str()) != 0; }
    /// m / s; setting works on Active bodies
    Vec3 Velocity() const { return Get3(g_api->GetVelocity); }
    void Velocity(Vec3 v) const { Set3(g_api->SetVelocity, v); }
    /// radians / s, world axes
    Vec3 AngularVelocity() const { return Get3(g_api->GetAngularVelocity); }
    void AngularVelocity(Vec3 v) const { Set3(g_api->SetAngularVelocity, v); }
    /// newtons for this tick (call it every Update for a steady push)
    void AddForce(Vec3 f) const { Set3(g_api->AddForce, f); }
    void AddForce(float x, float y, float z) const { AddForce(Vec3(x, y, z)); }
    /// an instant kick (mass * velocity change), e.g. a jump
    void AddImpulse(Vec3 j) const { Set3(g_api->AddImpulse, j); }
    void AddImpulse(float x, float y, float z) const { AddImpulse(Vec3(x, y, z)); }
    void AddTorque(Vec3 t) const { Set3(g_api->AddTorque, t); }
    void AddTorque(float x, float y, float z) const { AddTorque(Vec3(x, y, z)); }
    bool PhysicsEnabled() const { return g_api->GetPhysicsEnabled(id_.c_str()) != 0; }
    void PhysicsEnabled(bool on) const { g_api->SetPhysicsEnabled(id_.c_str(), on ? 1 : 0); }
    /// ids of what this object touched in the last tick ("ground" for the ground plane)
    std::vector<std::string> Collisions() const {
        const char* id = id_.c_str();
        return SplitLines(ReadString([id](char* b, int n) { return g_api->GetCollisions(id, b, n); }));
    }
    bool IsTouching() const { return !Collisions().empty(); }
    bool IsTouching(const std::string& other) const { for (auto& c : Collisions()) if (c == other) return true; return false; }
    bool IsTouching(const Entity& other) const { return IsTouching(other.id_); }
    bool Grounded() const { return IsTouching("ground"); }

private:
    std::string id_;
    Vec3 Part(int k) const {
        float t[9] = {};
        g_api->GetTransform(id_.c_str(), t);
        return {t[k], t[k + 1], t[k + 2]};
    }
    void Part(int k, Vec3 v) const {
        float t[9] = {};
        g_api->GetTransform(id_.c_str(), t);
        t[k] = v.x; t[k + 1] = v.y; t[k + 2] = v.z;
        g_api->SetTransform(id_.c_str(), t);
    }
    Vec3 Get3(int (*fn)(const char*, float*)) const { float v[3] = {}; fn(id_.c_str(), v); return {v[0], v[1], v[2]}; }
    void Set3(int (*fn)(const char*, const float*), Vec3 v) const { float a[3] = {v.x, v.y, v.z}; fn(id_.c_str(), a); }
};

/// The scene: finding objects.
namespace Scene {
/// the object with this id; check Valid() (an empty Entity when there is none)
inline Entity Find(const std::string& id) { return g_api->ObjectExists(id.c_str()) ? Entity(id) : Entity(); }
inline std::vector<Entity> All() {
    std::vector<Entity> out;
    for (auto& id : SplitLines(ReadString([](char* b, int n) { return g_api->ListObjects(b, n); }))) out.emplace_back(id);
    return out;
}
}  // namespace Scene

/// A script: derive from it, override OnStart / OnUpdate.
class Script {
public:
    virtual ~Script() = default;
    /// once, when Play starts
    virtual void OnStart() {}
    /// every tick; dt is the tick's seconds (1/60 scaled by the Time object)
    virtual void OnUpdate(float dt) { (void)dt; }
    /// after a hot reload swapped in edited code (the new object's OnStart() has run)
    virtual void OnReload() {}

    /// the object this script is attached to
    Entity entity;

    Vec3 Position() const { return entity.Position(); }
    void Position(Vec3 v) const { entity.Position(v); }
    Vec3 Rotation() const { return entity.Rotation(); }
    void Rotation(Vec3 v) const { entity.Rotation(v); }
    Vec3 Scale() const { return entity.Scale(); }
    void Scale(Vec3 v) const { entity.Scale(v); }
    void Move(float dx, float dy, float dz) const { entity.Move(dx, dy, dz); }
    void Rotate(float dx, float dy, float dz) const { entity.Rotate(dx, dy, dz); }
};

/// Keyboard and mouse. Key names: "A".."Z", "0".."9", "LEFT" "UP" "RIGHT" "DOWN" "SPACE" "SHIFT" "CTRL" "ENTER" "ESCAPE" "TAB".
namespace Input {
inline bool Key(const char* name) { return g_api->KeyDown(name) != 0; }
inline bool Key(hz::Key key) { return Key(KeyName(key).c_str()); }
inline bool Pressed(const char* name) { return g_api->KeyPressed(name) != 0; }
inline bool Pressed(hz::Key key) { return Pressed(KeyName(key).c_str()); }
/// pixels the mouse moved since the previous tick (not multiplied by dt)
inline Vec2 MouseDelta() { float v[2] = {}; g_api->MouseDelta(v); return {v[0], v[1]}; }
/// the mouse in window pixels
inline Vec2 MousePosition() { float v[2] = {}; g_api->MousePos(v); return {v[0], v[1]}; }
/// 0 left, 1 right, 2 middle
inline bool MouseButton(int n) { return g_api->MouseButton(n) != 0; }
/// wheel steps this tick
inline float Scroll() { return g_api->Scroll(); }
/// hide the cursor and hold it in the window (relative mouse); let go by itself at Stop, focus loss or pause
inline void LockCursor(bool on = true) { g_api->LockCursor(on ? 1 : 0); }
}  // namespace Input

/// Game time.
namespace Time {
inline double Seconds() { return g_api->Time(); }
inline long long Frame() { return g_api->Frame(); }
inline float DeltaTime() { return g_api->DeltaTime(); }
}  // namespace Time

/// VFX objects, by name or id. Changes are live only: Stop restores the editor's values.
namespace Vfx {
inline bool Strike(const char* name) { return g_api->VfxStrike(name) != 0; }
/// settings as JSON, e.g. Vfx::Set("Bolt", R"({"intensity": 2, "mode": "Strand"})")
inline bool Set(const char* name, const char* json) { return g_api->VfxSet(name, json) != 0; }
inline bool Play(const char* name) { return Set(name, "{\"playing\": true}"); }
inline bool Stop(const char* name) { return Set(name, "{\"playing\": false}"); }
/// the current settings as JSON ("" when there is no such VFX)
inline std::string Get(const char* name) { return ReadString([name](char* b, int n) { return g_api->VfxGet(name, b, n); }); }
}  // namespace Vfx

}  // namespace hz

using namespace hz;
