// HENGINE Core - game physics (see hz_physics.h), ported line for line from scripts/__boot__.py (GamePhysics, _PBody).
#include "hz_physics.h"

#include <algorithm>
#include <cmath>
#include <cstring>

#include "hz_host.h"
#include "hz_viewport_api.h"

namespace hz {

static const double kPi = 3.14159265358979323846;
static double Rad(double d) { return d * kPi / 180.0; }
static double Deg(double r) { return r * 180.0 / kPi; }

double Dot(V3 a, V3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
V3 Cross(V3 a, V3 b) { return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x}; }
double Len(V3 a) { return std::sqrt(Dot(a, a)); }

// ── quaternions (x, y, z, w) ──
static Quat QMul(Quat a, Quat b) {
    return {a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y, a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
            a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w, a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z};
}
static Quat QConj(Quat q) { return {-q.x, -q.y, -q.z, q.w}; }
static Quat QNorm(Quat q) {
    double l = std::sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
    if (l == 0) l = 1.0;
    return {q.x / l, q.y / l, q.z / l, q.w / l};
}
static V3 QRot(Quat q, V3 v) {
    double tx = 2 * (q.y * v.z - q.z * v.y), ty = 2 * (q.z * v.x - q.x * v.z), tz = 2 * (q.x * v.y - q.y * v.x);
    return {v.x + q.w * tx + q.y * tz - q.z * ty, v.y + q.w * ty + q.z * tx - q.x * tz, v.z + q.w * tz + q.x * ty - q.y * tx};
}
static Quat QAxis(V3 axis, double deg) {
    double h = Rad(deg) * 0.5, s = std::sin(h);
    return {axis.x * s, axis.y * s, axis.z * s, std::cos(h)};
}
static Quat QFromEuler(double rx, double ry, double rz) {   // Rz*Ry*Rx, degrees (the viewport's convention)
    return QMul(QMul(QAxis({0, 0, 1}, rz), QAxis({0, 1, 0}, ry)), QAxis({1, 0, 0}, rx));
}
static V3 QToEuler(Quat qin) {
    Quat q = QNorm(qin);
    double x = q.x, y = q.y, z = q.z, w = q.w;
    double r00 = 1 - 2 * (y * y + z * z), r10 = 2 * (x * y + w * z), r20 = 2 * (x * z - w * y);
    double r21 = 2 * (y * z + w * x), r22 = 1 - 2 * (x * x + y * y);
    double b = std::asin(std::max(-1.0, std::min(1.0, -r20))), a, c;
    if (std::fabs(r20) < 0.9999) {
        a = std::atan2(r21, r22);
        c = std::atan2(r10, r00);
    } else {
        double r01 = 2 * (x * y - w * z), r11 = 1 - 2 * (x * x + z * z);
        a = std::atan2(-r01 * (-r20 >= 0 ? 1 : -1), r11);
        c = 0.0;
    }
    return {Deg(a), Deg(b), Deg(c)};
}

// The rotation q as the Euler triple (Rz*Ry*Rx, degrees) nearest to `prev`. A plain conversion keeps Y within +-90 and, at
// exactly +-90 (gimbal lock), returns arbitrary roll / twist - a body that a script turns about Y then stalled at 90 degrees and
// flickered between poses. Choosing the equivalent triple closest to the last one keeps every angle continuous.
static V3 QToEulerNear(Quat qin, V3 prev) {
    Quat q = QNorm(qin);
    V3 e0 = QToEuler(q);
    std::vector<V3> cands;
    if (std::fabs(2 * (q.x * q.z - q.w * q.y)) < 0.9999) {
        cands = {e0, {e0.x + 180.0, 180.0 - e0.y, e0.z + 180.0}};
    } else {   // at the lock only one combination of roll and twist is fixed: keep the twist, solve the roll
        for (double eb : {e0.y, 180.0 - e0.y}) {
            double ec = prev.z;
            Quat qx = QMul(QMul(QConj(QAxis({0, 1, 0}, eb)), QConj(QAxis({0, 0, 1}, ec))), q);
            if (std::fabs(qx.y) < 3e-3 && std::fabs(qx.z) < 3e-3) cands.push_back({Deg(2.0 * std::atan2(qx.x, qx.w)), eb, ec});
        }
        if (cands.empty()) cands.push_back(e0);
    }
    bool have = false;
    double bestCost = 0;
    V3 best;
    for (V3 cand : cands) {
        V3 e;
        for (int i = 0; i < 3; ++i) e[i] = cand[i] - 360.0 * std::nearbyint((cand[i] - prev[i]) / 360.0);
        double cost = std::fabs(e.x - prev.x) + std::fabs(e.y - prev.y) + std::fabs(e.z - prev.z);
        if (!have || cost < bestCost) { have = true; bestCost = cost; best = e; }
    }
    return best;
}

bool GetEntityTransform(const std::string& id, float t[9]) {
    for (int i = 0; i < 9; ++i) t[i] = i >= 6 ? 1.0f : 0.0f;
    if (!g_vp.GetTransform) return false;
    g_vp.GetTransform(id.c_str(), &t[0], &t[1], &t[2], &t[3], &t[4], &t[5], &t[6], &t[7], &t[8]);
    return true;
}

void SetEntityTransform(const std::string& id, const float t[9]) {
    if (g_vp.SetTransform) g_vp.SetTransform(id.c_str(), t[0], t[1], t[2], t[3], t[4], t[5], t[6], t[7], t[8]);
}

// ════════════════════════════════════════ Body ════════════════════════════════════════

V3 Body::ApplyInvInertia(V3 vv) const {
    if (!dynamic) return {};
    V3 l = QRot(QConj(q), vv);
    return QRot(q, {l.x * invInertia.x, l.y * invInertia.y, l.z * invInertia.z});
}

V3 Body::VelAt(V3 p) const { return v + Cross(w, p - x); }

void Body::SetShape(V3 s) {
    scale = s;
    haveScale = true;
    for (int i = 0; i < 3; ++i) {
        half[i] = std::max(std::fabs(half0[i] * s[i]), 0.01);
        offset[i] = center0[i] * s[i];
    }
    if (sphere) {
        double r = std::max(half.x, std::max(half.y, half.z));
        radius = r;
        half = {r, r, r};
    } else {
        radius = Len(half);
    }
    hpts.clear();
    hplanes.clear();
    if (hull) {
        // Convex Hull shape: the model's hull at this scale (points around the box centre), as outward planes (n . p <= d)
        std::vector<V3> pts;
        V3 cen;
        for (const V3& p : hullPts0) { pts.push_back({p.x * s.x, p.y * s.y, p.z * s.z}); cen = cen + pts.back(); }
        if (!pts.empty()) cen = cen * (1.0 / (double)pts.size());
        std::vector<std::pair<V3, double>> planes;
        for (size_t k = 0; k + 2 < hullFaces.size(); k += 3) {
            int ia = hullFaces[k], ib = hullFaces[k + 1], ic = hullFaces[k + 2];
            if (ia < 0 || ib < 0 || ic < 0 || ia >= (int)pts.size() || ib >= (int)pts.size() || ic >= (int)pts.size()) continue;
            V3 a = pts[ia], b2 = pts[ib], c = pts[ic];
            V3 n = Cross(b2 - a, c - a);
            double l = Len(n);
            if (l < 1e-12) continue;
            n = n * (1.0 / l);
            if (Dot(n, cen - a) > 0) n = n * -1.0;
            planes.push_back({n, Dot(n, a)});
        }
        if (planes.size() >= 4) {
            hpts = pts;
            hplanes = planes;
            radius = 0;
            for (const V3& p : pts) radius = std::max(radius, Len(p));
        } else {
            hull = false;
        }
    }
    if (dynamic) {
        double m = mass;
        if (sphere) {
            double k = 1.0 / (0.4 * m * radius * radius);
            invInertia = {k, k, k};
        } else {
            double sx = 4 * half.x * half.x, sy = 4 * half.y * half.y, sz = 4 * half.z * half.z;
            invInertia = {12.0 / (m * (sy + sz)), 12.0 / (m * (sx + sz)), 12.0 / (m * (sx + sy))};
        }
    }
}

void Body::SetTransform(const float t[9]) {
    euler = {t[3], t[4], t[5]};
    q = QFromEuler(t[3], t[4], t[5]);
    V3 s{t[6], t[7], t[8]};
    if (!haveScale || s.x != scale.x || s.y != scale.y || s.z != scale.z) SetShape(s);
    x = V3{t[0], t[1], t[2]} + QRot(q, offset);
}

void Body::Transform(float out[9]) {
    V3 p = x - QRot(q, offset);
    euler = QToEulerNear(q, euler);
    float vals[9] = {(float)p.x, (float)p.y, (float)p.z, (float)euler.x, (float)euler.y, (float)euler.z,
                     (float)scale.x, (float)scale.y, (float)scale.z};
    std::memcpy(out, vals, sizeof vals);
}

std::vector<V3> Body::Corners() const {
    std::vector<V3> out;
    if (!hplanes.empty()) {
        for (const V3& p : hpts) out.push_back(x + QRot(q, p));
        return out;
    }
    for (int i = 0; i < 8; ++i)
        out.push_back(x + QRot(q, {(i & 1) ? half.x : -half.x, (i & 2) ? half.y : -half.y, (i & 4) ? half.z : -half.z}));
    return out;
}

void Body::Axes(V3 out[3]) const {
    out[0] = QRot(q, {1, 0, 0});
    out[1] = QRot(q, {0, 1, 0});
    out[2] = QRot(q, {0, 0, 1});
}

V3 Body::Local(V3 p) const { return QRot(QConj(q), p - x); }

V3 Body::Closest(V3 p) const {
    V3 d = Local(p), c;
    for (int i = 0; i < 3; ++i) c[i] = std::max(-half[i], std::min(half[i], d[i]));
    return x + QRot(q, c);
}

bool Body::Inside(V3 p, double slop) const {
    V3 d = Local(p);
    return std::fabs(d.x) <= half.x + slop && std::fabs(d.y) <= half.y + slop && std::fabs(d.z) <= half.z + slop;
}

// ════════════════════════════════════════ GamePhysics ════════════════════════════════════════

void GamePhysics::Configure(const hzjson::Value& p) {
    defs_ = p["bodies"];
    gravity_ = p.Num("gravity", -9.81);
    ground_ = p.Truthy("ground", true);
    groundY_ = p.Num("ground_height", 0.0);
    const hzjson::Value& w = p["wind"];
    wind_ = {w.IsArray() && w.arr.size() > 0 ? w.arr[0].Num(0) : 0.0, w.IsArray() && w.arr.size() > 1 ? w.arr[1].Num(0) : 0.0,
             w.IsArray() && w.arr.size() > 2 ? w.arr[2].Num(0) : 0.0};
    fric_ = p.Num("friction_scale", 1.0);
}

void GamePhysics::EnvSetup() {
    if (envReady_ >= 0 || !g_vp.Loaded()) return;
    envReady_ = (g_vp.QueryWater && g_vp.GetTornado) ? 1 : 0;
}

double GamePhysics::TimeSpeed() {
    if (!g_vp.GetTimeSpeed) return 1.0;
    EnvSetup();
    double s = g_vp.GetTimeSpeed();
    return std::isfinite(s) ? s : 1.0;
}

static double SmoothStep(double e0, double e1, double v) {
    double k = std::max(0.0, std::min(1.0, (v - e0) / (e1 - e0)));
    return k * k * (3.0 - 2.0 * k);
}

// What the Ocean and the Tornado do to a dynamic body for one substep: an acceleration, plus water drag applied to it.
V3 GamePhysics::EnvAccel(Body& b, double h, const double* tor) {
    V3 a;
    float qy = 0;
    if (envReady_ == 1 && g_vp.QueryWater((float)b.x.x, (float)b.x.z, &qy)) {
        double surf = qy, ext;
        if (b.sphere) {
            ext = b.radius;
        } else {
            V3 ax[3];
            b.Axes(ax);
            ext = b.half.x * std::fabs(ax[0].y) + b.half.y * std::fabs(ax[1].y) + b.half.z * std::fabs(ax[2].y);
        }
        double sub = std::max(0.0, std::min(1.0, (surf - (b.x.y - ext)) / std::max(2.0 * ext, 1e-3)));
        if (sub > 0.0) {
            double vol = b.sphere ? 4.0 / 3.0 * kPi * b.radius * b.radius * b.radius : 8.0 * b.half.x * b.half.y * b.half.z;
            double up = std::min(1000.0 * vol * sub * std::fabs(gravity_) / b.mass, 80.0);   // Archimedes: the weight of the water it pushes aside
            a = {0.0, up, 0.0};
            // allow a floating-like bobbing effect according to mass/volume
            double k = 1.0 - std::max(0.0, std::min(0.9, 1.5 * std::max(sub, 0.1) * h));
            b.v = b.v * k;
            b.w = b.w * (1.0 - std::max(0.0, std::min(0.9, 3.0 * std::max(sub, 0.1) * h)));
        }
    }
    if (tor) {
        double cx = tor[0], cz = tor[1], fade = tor[2], radius = tor[3], height = tor[4], power = tor[5], speed = tor[6];
        if (fade >= 0.01 && b.x.y <= height) {
            double dx = b.x.x - cx, dz = b.x.z - cz;
            double dist = std::sqrt(dx * dx + dz * dz);
            double reach = radius * 3.0 + 8.0;
            if (dist < reach) {
                double infl = 1.0 - SmoothStep(0.0, reach, dist);
                double hf = 1.0 - SmoothStep(0.6 * height, height, b.x.y);
                double liftMass = 6.0 * std::max(power, 0.01) * std::sqrt(std::max(radius, 1.0) / 30.0);
                double qq = b.mass / liftMass;
                double k = infl * hf * (1.0 / (1.0 + qq * qq)) * fade * (0.5 + 0.5 * power);
                V3 inward, tang;
                if (dist > 1e-3) { inward = {-dx / dist, 0.0, -dz / dist}; tang = {-dz / dist, 0.0, dx / dist}; }
                a = a + V3{inward.x * 14.0 * k + tang.x * 22.0 * k * speed, 20.0 * k * std::sqrt(infl),
                           inward.z * 14.0 * k + tang.z * 22.0 * k * speed};
            }
        }
    }
    return a;
}

void GamePhysics::Snapshot(const std::vector<Body*>& dyn) {
    std::vector<Snap> s;
    s.reserve(dyn.size());
    for (Body* b : dyn) s.push_back({b, b->x, b->q, b->v, b->w, b->euler});
    history_.push_back(std::move(s));
    while (history_.size() > 3600) history_.pop_front();
}

// Runs the dynamic bodies backwards through what they did (the Time object, negative speed): `ticks` ticks' worth.
void GamePhysics::Rewind(double ticks) {
    rew_ += ticks;
    while (rew_ >= 1.0 && !history_.empty()) {
        rew_ -= 1.0;
        std::vector<Snap> snap = std::move(history_.back());
        history_.pop_back();
        for (Snap& s : snap) {
            Body& b = *s.b;
            b.x = s.x; b.q = s.q; b.v = s.v; b.w = s.w; b.euler = s.euler;
            b.Transform(b.written);
            SetEntityTransform(b.id, b.written);
            b.haveWritten = true;
        }
    }
    if (history_.empty()) rew_ = 0.0;
}

void GamePhysics::Start(const std::set<std::string>& ids) {
    bodies_.clear();
    history_.clear();
    rew_ = 0.0;
    collisions.clear();
    EnvSetup();
    if (g_vp.ResetScene) g_vp.ResetScene();
    if (!defs_.IsArray()) return;
    for (const hzjson::Value& d : defs_.arr) {
        std::string eid = d.Str("id", ""), type = d.Str("type", "");
        if (!ids.count(eid) || (type != "Active" && type != "Passive" && type != "Collision")) continue;
        Body b;
        b.id = eid;
        b.dynamic = type == "Active";
        std::string shape = d.Str("shape", "");
        b.sphere = shape == "Sphere";
        const hzjson::Value &hp = d["hull_pts"], &hf = d["hull_faces"];
        b.hull = shape == "Convex Hull" && hp.IsArray() && !hp.arr.empty() && hf.IsArray() && !hf.arr.empty();
        if (b.hull) {
            for (size_t i = 0; i + 2 < hp.arr.size(); i += 3) b.hullPts0.push_back({hp.arr[i].Num(0), hp.arr[i + 1].Num(0), hp.arr[i + 2].Num(0)});
            for (const hzjson::Value& f : hf.arr) b.hullFaces.push_back(f.Int(0));
        }
        const hzjson::Value &half = d["half"], &center = d["center"];
        for (int i = 0; i < 3; ++i) {
            if (half.IsArray() && (size_t)i < half.arr.size()) b.half0[i] = half.arr[i].Num(0.25);
            if (center.IsArray() && (size_t)i < center.arr.size()) b.center0[i] = center.arr[i].Num(0);
        }
        b.mass = std::max(d.Num("mass", 1.0), 1e-9);
        b.invMass = b.dynamic ? 1.0 / b.mass : 0.0;
        b.friction = d.Num("friction", 0.5);
        b.bounce = d.Num("bounciness", 0.1);
        b.linDamp = d.Num("linear_damping", 0.04);
        b.angDamp = d.Num("angular_damping", 0.1);
        float t[9];
        GetEntityTransform(eid, t);
        b.SetShape({t[6], t[7], t[8]});
        b.SetTransform(t);
        std::memcpy(b.written, t, sizeof t);
        b.haveWritten = true;
        bodies_[eid] = std::move(b);
    }
}

void GamePhysics::Clear() {
    bodies_.clear();
    collisions.clear();
    history_.clear();
}

Body* GamePhysics::Find(const std::string& id) {
    auto it = bodies_.find(id);
    return it == bodies_.end() ? nullptr : &it->second;
}

// ── contacts ──
// (outward normal, depth) when the point is inside body b (box, sphere or hull)
bool GamePhysics::PointIn(const Body& b, V3 p, V3& nOut, double& depth) {
    const double slop = 0.01;
    V3 d = b.Local(p);
    if (!b.hplanes.empty()) {
        double best = -1e30;
        V3 bn;
        for (const auto& pl : b.hplanes) {
            double sd = Dot(pl.first, d) - pl.second;
            if (sd > slop) return false;
            if (sd > best) { best = sd; bn = pl.first; }
        }
        nOut = QRot(b.q, bn);
        depth = std::max(-best, 0.0);
        return true;
    }
    if (b.sphere) {
        double l = Len(d);
        if (l > b.radius + slop) return false;
        V3 n = l > 1e-6 ? d * (1.0 / l) : V3{0, 1, 0};
        nOut = QRot(b.q, n);
        depth = std::max(b.radius - l, 0.0);
        return true;
    }
    double pen[3];
    for (int i = 0; i < 3; ++i) pen[i] = b.half[i] + slop - std::fabs(d[i]);
    int k = 0;
    for (int i = 1; i < 3; ++i) if (pen[i] < pen[k]) k = i;
    if (pen[k] <= 0) return false;
    V3 ln;
    ln[k] = d[k] >= 0 ? 1.0 : -1.0;
    nOut = QRot(b.q, ln);
    depth = std::max(pen[k] - slop, 0.0);
    return true;
}

// Convex Hull against anything: vertices (or box corners) of one body inside the other; a sphere against the hull's faces.
void GamePhysics::HullCollide(Body& a, Body& b, std::vector<Contact>& cs) {
    if (a.sphere || b.sphere) {
        Body& s = a.sphere ? a : b;
        Body& h = a.sphere ? b : a;
        if (h.hplanes.empty()) return;
        V3 d = h.Local(s.x), bn;
        double best = -1e30;
        bool have = false;
        for (const auto& pl : h.hplanes) {
            double sd = Dot(pl.first, d) - pl.second;
            if (sd > best) { best = sd; bn = pl.first; have = true; }
        }
        if (!have || best >= s.radius) return;
        V3 nw = QRot(h.q, bn);
        cs.push_back({&a, &b, s.x - nw * best, a.sphere ? nw : nw * -1.0, s.radius - best});
        return;
    }
    V3 n;
    double depth;
    for (const V3& c : a.Corners()) if (PointIn(b, c, n, depth)) cs.push_back({&a, &b, c, n, depth});
    for (const V3& c : b.Corners()) if (PointIn(a, c, n, depth)) cs.push_back({&a, &b, c, n * -1.0, depth});
}

void GamePhysics::Collide(Body& a, Body& b, std::vector<Contact>& cs) {
    if (Len(a.x - b.x) > a.radius + b.radius) return;
    if (!a.hplanes.empty() || !b.hplanes.empty()) { HullCollide(a, b, cs); return; }
    if (a.sphere && b.sphere) {
        V3 d = a.x - b.x;
        double l = Len(d), pen = a.radius + b.radius - l;
        if (pen > 0) {
            V3 n = l > 1e-6 ? d * (1.0 / l) : V3{0, 1, 0};
            cs.push_back({&a, &b, b.x + n * b.radius, n, pen});
        }
    } else if (a.sphere || b.sphere) {
        Body& s = a.sphere ? a : b;
        Body& bx = a.sphere ? b : a;
        V3 q = bx.Closest(s.x), d = s.x - q, n;
        double l = Len(d), pen;
        if (l > 1e-6) {
            n = d * (1.0 / l);
            pen = s.radius - l;
        } else {
            n = s.x - bx.x;
            double ln = Len(n);
            if (ln == 0) ln = 1.0;
            n = n * (1.0 / ln);
            pen = s.radius + std::min(bx.half.x, std::min(bx.half.y, bx.half.z));
        }
        if (pen > 0) cs.push_back({&a, &b, q, a.sphere ? n : n * -1.0, pen});
    } else {
        BoxBox(a, b, cs);
    }
}

void GamePhysics::BoxBox(Body& a, Body& b, std::vector<Contact>& cs) {
    V3 aa[3], ba[3];
    a.Axes(aa);
    b.Axes(ba);
    V3 d = a.x - b.x;
    double best = 1e30;
    V3 bestN{0, 1, 0};
    auto proj = [](const Body& body, const V3* ax, V3 n) {
        return body.half.x * std::fabs(Dot(ax[0], n)) + body.half.y * std::fabs(Dot(ax[1], n)) + body.half.z * std::fabs(Dot(ax[2], n));
    };
    std::vector<std::pair<V3, bool>> cand;
    for (int i = 0; i < 3; ++i) cand.push_back({aa[i], true});
    for (int i = 0; i < 3; ++i) cand.push_back({ba[i], true});
    for (int i = 0; i < 3; ++i)
        for (int j = 0; j < 3; ++j) cand.push_back({Cross(aa[i], ba[j]), false});
    for (auto& c : cand) {
        V3 n = c.first;
        double l = Len(n);
        if (l < 1e-5) continue;
        n = n * (1.0 / l);
        double ov = proj(a, aa, n) + proj(b, ba, n) - std::fabs(Dot(d, n));
        if (ov <= 0) return;   // separating axis
        if (ov < (c.second ? best : best * 0.95 - 1e-4)) {
            best = ov;
            bestN = Dot(d, n) >= 0 ? n : n * -1.0;
        }
    }
    size_t n0 = cs.size();
    for (const V3& c : a.Corners()) if (b.Inside(c, 0.01)) cs.push_back({&a, &b, c, bestN, best});
    for (const V3& c : b.Corners()) if (a.Inside(c, 0.01)) cs.push_back({&a, &b, c, bestN, best});
    if (cs.size() == n0) {
        V3 pa = a.Closest(b.x), pb = b.Closest(pa);
        cs.push_back({&a, &b, (pa + pb) * 0.5, bestN, best});
    }
}

void GamePhysics::Ground(Body& a, std::vector<Contact>& cs) {
    double gy = groundY_;
    if (a.x.y - a.radius > gy) return;
    if (a.sphere) {
        double pen = gy - (a.x.y - a.radius);
        if (pen > 0) cs.push_back({&a, nullptr, {a.x.x, gy, a.x.z}, {0, 1, 0}, pen});
        return;
    }
    for (const V3& c : a.Corners())
        if (c.y < gy) cs.push_back({&a, nullptr, c, {0, 1, 0}, gy - c.y});
}

static void ApplyImpulse(Body* a, Body* b, V3 j, V3 ra, V3 rb) {
    if (a->dynamic) {
        a->v = a->v + j * a->invMass;
        a->w = a->w + a->ApplyInvInertia(Cross(ra, j));
    }
    if (b && b->dynamic) {
        b->v = b->v - j * b->invMass;
        b->w = b->w - b->ApplyInvInertia(Cross(rb, j));
    }
}

void GamePhysics::Solve(std::vector<Contact>& cs, double dt) {
    struct Prep { Body* a; Body* b; V3 p, n, ra, rb; double target, jn; };
    std::vector<Prep> prep;
    prep.reserve(cs.size());
    for (const Contact& c : cs) {
        V3 ra = c.p - c.a->x, rb = c.b ? c.p - c.b->x : V3{};
        double vn = Dot(c.a->VelAt(c.p) - (c.b ? c.b->VelAt(c.p) : V3{}), c.n);
        double e = std::max(c.a->bounce, c.b ? c.b->bounce : 0.3);
        double bounce = vn < -1.0 ? -e * vn : 0.0;
        double bias = std::min(0.2 / dt * std::max(c.depth - 0.002, 0.0), 4.0);
        prep.push_back({c.a, c.b, c.p, c.n, ra, rb, std::max(bounce, bias), 0.0});
    }
    for (int it = 0; it < ITERATIONS; ++it) {
        for (Prep& c : prep) {
            Body *a = c.a, *b = c.b;
            V3 vrel = a->VelAt(c.p) - (b ? b->VelAt(c.p) : V3{});
            double vn = Dot(vrel, c.n);
            double k = a->invMass + Dot(Cross(a->ApplyInvInertia(Cross(c.ra, c.n)), c.ra), c.n);
            if (b && b->dynamic) k += b->invMass + Dot(Cross(b->ApplyInvInertia(Cross(c.rb, c.n)), c.rb), c.n);
            if (k <= 1e-9) continue;
            double nw = std::max(c.jn + (c.target - vn) / k, 0.0), dj = nw - c.jn;
            c.jn = nw;
            ApplyImpulse(a, b, c.n * dj, c.ra, c.rb);
            vrel = a->VelAt(c.p) - (b ? b->VelAt(c.p) : V3{});
            V3 vt = vrel - c.n * Dot(vrel, c.n);
            double vtl = Len(vt);
            if (vtl < 1e-6) continue;
            V3 t = vt * (1.0 / vtl);
            double kt = a->invMass + Dot(Cross(a->ApplyInvInertia(Cross(c.ra, t)), c.ra), t);
            if (b && b->dynamic) kt += b->invMass + Dot(Cross(b->ApplyInvInertia(Cross(c.rb, t)), c.rb), t);
            if (kt <= 1e-9) continue;
            double mu = std::sqrt(a->friction * (b ? b->friction : 0.6)) * fric_;
            double jt = std::min(vtl / kt, mu * nw);
            ApplyImpulse(a, b, t * -jt, c.ra, c.rb);
        }
    }
}

// ── one game tick (after the scripts) ──
void GamePhysics::Step(double dt, double speed) {
    if (bodies_.empty()) return;
    if (speed <= 0.0) {
        if (speed < 0.0) Rewind(-speed);   // the scene runs backwards: one recorded tick per tick at -1
        return;
    }
    dt *= speed;
    std::vector<Body*> bodies;
    for (auto& kv : bodies_) if (kv.second.enabled) bodies.push_back(&kv.second);
    // scripts may have moved anything: kinematic bodies follow (with the velocity that implies), a dynamic body a script
    // teleported restarts from there
    for (Body* b : bodies) {
        float t[9];
        GetEntityTransform(b->id, t);
        bool same = b->haveWritten;
        for (int i = 0; same && i < 9; ++i) same = std::fabs(t[i] - b->written[i]) < 1e-5;
        if (same) {
            if (!b->dynamic) b->v = {};
            continue;
        }
        V3 before = b->x;
        b->SetTransform(t);
        if (!b->dynamic) b->v = (b->x - before) * (1.0 / dt);
        std::memcpy(b->written, t, sizeof t);
        b->haveWritten = true;
    }
    std::vector<Body*> dyn;
    for (Body* b : bodies) if (b->dynamic) dyn.push_back(b);
    if (dyn.empty()) return;
    V3 g{wind_.x, gravity_, wind_.z};
    double h = dt / SUBSTEPS;
    std::set<std::pair<std::string, std::string>> touching;
    Snapshot(dyn);
    double torv[7];
    const double* tor = nullptr;
    float t8[8] = {};
    if (envReady_ == 1 && g_vp.GetTornado(t8)) {
        for (int i = 0; i < 7; ++i) torv[i] = t8[i];
        tor = torv;
    }
    std::vector<Contact> cs;
    for (int s = 0; s < SUBSTEPS; ++s) {
        for (Body* b : dyn) {
            V3 acc = g + b->force * b->invMass;
            if (envReady_ == 1) acc = acc + EnvAccel(*b, h, tor);
            b->v = b->v + acc * h;
            b->w = b->w + b->ApplyInvInertia(b->torque * h);
            b->v = b->v * (1.0 - std::min(std::max(b->linDamp, 0.0), 1.0) * h);
            b->w = b->w * (1.0 - std::min(std::max(b->angDamp, 0.0), 1.0) * h);
        }
        cs.clear();
        for (size_t i = 0; i < bodies.size(); ++i) {
            Body* a = bodies[i];
            if (!a->dynamic) continue;
            if (ground_) Ground(*a, cs);
            for (size_t j = 0; j < bodies.size(); ++j) {
                Body* b = bodies[j];
                if (b == a || (b->dynamic && j < i)) continue;
                Collide(*a, *b, cs);
            }
        }
        if (!cs.empty()) {
            Solve(cs, h);
            for (const Contact& c : cs) touching.insert({c.a->id, c.b ? c.b->id : std::string()});
        }
        for (Body* b : dyn) {
            b->x = b->x + b->v * h;
            V3 w = b->w;
            if (Dot(w, w) > 1e-12) {
                Quat dq = QMul({w.x * 0.5 * h, w.y * 0.5 * h, w.z * 0.5 * h, 0.0}, b->q);
                b->q = QNorm({b->q.x + dq.x, b->q.y + dq.y, b->q.z + dq.z, b->q.w + dq.w});
            }
        }
    }
    for (Body* b : dyn) {
        b->force = {};
        b->torque = {};   // forces last one tick, like Unity's AddForce
        b->Transform(b->written);
        SetEntityTransform(b->id, b->written);
        b->haveWritten = true;
    }
    collisions.assign(touching.begin(), touching.end());
}

}  // namespace hz
