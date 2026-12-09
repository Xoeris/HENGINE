// Volcane - vector maths, random numbers and sampling helpers.
// The HENGINE viewport uses this V3 as its own vector type, so scenes pass between them without conversion.
#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <type_traits>

namespace volcane {

constexpr float kPi = 3.14159265358979f;

struct V3 {
    float x = 0, y = 0, z = 0;

    V3() = default;
    constexpr V3(float x_, float y_, float z_) : x(x_), y(y_), z(z_) {}

    template<typename T, typename std::enable_if<std::is_class<T>::value && !std::is_same<T, V3>::value, int>::type = 0>
    V3(const T& o) : x(static_cast<float>(o.x)), y(static_cast<float>(o.y)), z(static_cast<float>(o.z)) {}

    template<typename T, typename std::enable_if<std::is_class<T>::value && !std::is_same<T, V3>::value, int>::type = 0>
    V3& operator=(const T& o) {
        x = static_cast<float>(o.x);
        y = static_cast<float>(o.y);
        z = static_cast<float>(o.z);
        return *this;
    }

    template<typename T, typename std::enable_if<std::is_class<T>::value && !std::is_same<T, V3>::value, int>::type = 0>
    operator T() const {
        T o{};
        o.x = x;
        o.y = y;
        o.z = z;
        return o;
    }
};

inline V3 v3(float x, float y, float z) { return {x, y, z}; }
inline V3 operator+(V3 a, V3 b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
inline V3 operator-(V3 a, V3 b) { return {a.x - b.x, a.y - b.y, a.z - b.z}; }
inline V3 operator*(V3 a, float s) { return {a.x * s, a.y * s, a.z * s}; }
inline float dot(V3 a, V3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
inline V3 cross(V3 a, V3 b) { return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x}; }
inline float len(V3 a) { return std::sqrt(dot(a, a)); }
inline V3 norm(V3 a) { float l = len(a); return l > 1e-12f ? a * (1.0f / l) : a; }

inline V3 mulv(V3 a, V3 b) { return {a.x * b.x, a.y * b.y, a.z * b.z}; }
inline float lum(V3 c) { return 0.2126f * c.x + 0.7152f * c.y + 0.0722f * c.z; }
inline float maxc(V3 c) { return std::max(c.x, std::max(c.y, c.z)); }
inline V3 vmin(V3 a, V3 b) { return {std::min(a.x, b.x), std::min(a.y, b.y), std::min(a.z, b.z)}; }
inline V3 vmax(V3 a, V3 b) { return {std::max(a.x, b.x), std::max(a.y, b.y), std::max(a.z, b.z)}; }
inline float srgb2lin(float c) { return std::pow(std::clamp(c, 0.0f, 1.0f), 2.2f); }

// Orthonormal tangent frame around n.
inline void Basis(V3 n, V3& t, V3& b) {
    t = norm(cross(std::fabs(n.y) < 0.99f ? v3(0, 1, 0) : v3(1, 0, 0), n));
    b = cross(n, t);
}

// PCG32: small, fast, good enough for Monte Carlo; one per pixel sample.
struct Rng {
    uint64_t s;
    explicit Rng(uint64_t seed) : s(seed * 6364136223846793005ull + 1442695040888963407ull) {}
    float next() {
        uint64_t old = s;
        s = old * 6364136223846793005ull + 1442695040888963407ull;
        uint32_t x = (uint32_t)(((old >> 18u) ^ old) >> 27u), rot = (uint32_t)(old >> 59u);
        uint32_t r = (x >> rot) | (x << ((~rot + 1u) & 31));
        return (r >> 8) * (1.0f / 16777216.0f);
    }
};

// Cosine-weighted direction in the hemisphere around n.
inline V3 SampleCosine(V3 n, float u1, float u2) {
    V3 t, b; Basis(n, t, b);
    float r = std::sqrt(u1), ph = 2 * kPi * u2;
    return norm(t * (r * std::cos(ph)) + b * (r * std::sin(ph)) + n * std::sqrt(std::max(0.0f, 1 - r * r)));
}

// Uniform point on the unit sphere.
inline V3 SampleSphere(float u1, float u2) {
    float z = 1 - 2 * u1, rr = std::sqrt(std::max(0.0f, 1 - z * z)), ph = 2 * kPi * u2;
    return v3(rr * std::cos(ph), rr * std::sin(ph), z);
}

}  // namespace volcane
