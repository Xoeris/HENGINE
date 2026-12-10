// HENGINE Core - game physics (real time, GAME mode), ported from scripts/__boot__.py (GamePhysics, _PBody).
//
// Two kinds of physics share the objects' PHYSICS settings but never each other's state:
//  * Animation physics: the editor bakes the timeline's frame range ahead of time (Bridge/Physics.cs) and the timeline plays
//    that cache back. Deterministic, scrubbable, no scripts involved.
//  * Game physics (this): a live world stepped every game tick after the scripts' Update, so scripts can push bodies
//    (AddForce / AddImpulse / velocity) and react to what happens. Nothing is cached; Stop restores the scene.
// The editor sends the bodies with ipc_set_game_physics just before ipc_play. Same solver as the bake (impulses with friction
// and restitution, box-box by separating axes), Active = simulated, Passive / Collision = solid obstacles that follow their
// transform (so a script can move a platform or a player and it still pushes things). The Ocean floats bodies, the Tornado
// lifts them, and the Time object slows, pauses and rewinds them.
#pragma once
#include <deque>
#include <map>
#include <set>
#include <string>
#include <utility>
#include <vector>

#include "hz_json.h"

namespace hz {

struct V3 {
    double x = 0, y = 0, z = 0;
    V3() = default;
    V3(double a, double b, double c) : x(a), y(b), z(c) {}
    double operator[](int i) const { return i == 0 ? x : i == 1 ? y : z; }
    double& operator[](int i) { return i == 0 ? x : i == 1 ? y : z; }
};
inline V3 operator+(V3 a, V3 b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
inline V3 operator-(V3 a, V3 b) { return {a.x - b.x, a.y - b.y, a.z - b.z}; }
inline V3 operator*(V3 a, double k) { return {a.x * k, a.y * k, a.z * k}; }
double Dot(V3 a, V3 b);
V3 Cross(V3 a, V3 b);
double Len(V3 a);

struct Quat { double x = 0, y = 0, z = 0, w = 1; };

struct Body {
    std::string id;
    bool dynamic = false, sphere = false, hull = false, enabled = true;
    V3 half0{0.25, 0.25, 0.25}, center0, half, offset;
    double radius = 0;
    V3 x, v, w, force, torque;          // centre of mass, linear / angular velocity, this tick's force / torque
    Quat q;
    V3 euler;                           // the last Euler triple written (degrees), so rotations stay continuous
    V3 scale;
    bool haveScale = false;
    double mass = 1, invMass = 0, friction = 0.5, bounce = 0.1, linDamp = 0.04, angDamp = 0.1;
    V3 invInertia;
    bool haveWritten = false;
    float written[9] = {};              // the transform last written to the viewport (a different one = a script moved it)
    std::vector<V3> hullPts0;           // Convex Hull: the model's hull points and triangles
    std::vector<int> hullFaces;
    std::vector<V3> hpts;               // ... at the current scale
    std::vector<std::pair<V3, double>> hplanes;   // outward planes (n . p <= d); empty = not a hull

    V3 ApplyInvInertia(V3 v) const;
    V3 VelAt(V3 p) const;
    void SetShape(V3 s);
    void SetTransform(const float t[9]);
    void Transform(float out[9]);
    std::vector<V3> Corners() const;
    void Axes(V3 out[3]) const;
    V3 Local(V3 p) const;
    V3 Closest(V3 p) const;
    bool Inside(V3 p, double slop) const;
};

class GamePhysics {
public:
    static constexpr int SUBSTEPS = 4, ITERATIONS = 8;

    void Configure(const hzjson::Value& payload);      // ipc_set_game_physics
    void Start(const std::set<std::string>& ids);       // Play: bodies from the defs, at the objects' current transforms
    void Step(double dt, double speed);                 // one game tick, after the scripts
    void Clear();                                       // Stop
    double TimeSpeed();                                 // the Time object: 1 real time, 0 paused, < 0 rewinding

    Body* Find(const std::string& id);
    size_t BodyCount() const { return bodies_.size(); }
    std::vector<std::pair<std::string, std::string>> collisions;   // (a, b) touching last tick; b "" = the ground

private:
    struct Contact { Body* a; Body* b; V3 p, n; double depth; };
    struct Snap { Body* b; V3 x; Quat q; V3 v, w, euler; };

    void EnvSetup();
    V3 EnvAccel(Body& b, double h, const double* tor);
    void Snapshot(const std::vector<Body*>& dyn);
    void Rewind(double ticks);
    static bool PointIn(const Body& b, V3 p, V3& n, double& depth);
    void HullCollide(Body& a, Body& b, std::vector<Contact>& cs);
    void Collide(Body& a, Body& b, std::vector<Contact>& cs);
    void BoxBox(Body& a, Body& b, std::vector<Contact>& cs);
    void Ground(Body& a, std::vector<Contact>& cs);
    void Solve(std::vector<Contact>& cs, double dt);

    std::map<std::string, Body> bodies_;
    hzjson::Value defs_;
    double gravity_ = -9.81, groundY_ = 0, fric_ = 1.0;
    bool ground_ = true;
    V3 wind_;
    int envReady_ = -1;                                 // -1 not checked, 0 no sea / tornado queries, 1 ready
    std::deque<std::vector<Snap>> history_;             // one snapshot of the dynamic bodies per forward tick (max 3600)
    double rew_ = 0;
};

// the viewport's transforms
bool GetEntityTransform(const std::string& id, float out[9]);
void SetEntityTransform(const std::string& id, const float t[9]);

}  // namespace hz
