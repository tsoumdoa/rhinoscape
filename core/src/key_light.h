#pragma once

// The key light of RS_MODE_TOON and RS_MODE_SKETCH, shared by both backends
// (Toon shading) and the display stage (Sketch hatching), so the light the
// tones and the hatching follow is decided once.
//
// RS_TOON_LIGHT_SUN: the scene sun when it is meaningfully above the horizon.
// Lower suns rake everything into the darkest band, so they (and scenes
// without a sun) fall back to the camera light.
//
// RS_TOON_LIGHT_CAMERA: over the viewer's left shoulder. Seen from outside it
// is a distant light. Inside a room a distant light would be shadowed by the
// room's own walls and ceiling, so under a roof (something straight above the
// viewer) it becomes a point light over the shoulder, 70% of the way to the
// first surface behind the viewer (so it stays in the room), with
// distance-independent intensity so the tones stay flat. Bands follow N.L
// to that point, so they bend into gentle curves on large walls and floors.

#include "backend.h"

#include <algorithm>
#include <array>
#include <cmath>

namespace rs::keylight {


struct V3 {
    double x = 0, y = 0, z = 0;
    V3 operator+(const V3& o) const { return {x + o.x, y + o.y, z + o.z}; }
    V3 operator-(const V3& o) const { return {x - o.x, y - o.y, z - o.z}; }
    V3 operator*(double s) const { return {x * s, y * s, z * s}; }
    double dot(const V3& o) const { return x * o.x + y * o.y + z * o.z; }
    V3 cross(const V3& o) const { return {y * o.z - z * o.y, z * o.x - x * o.z, x * o.y - y * o.x}; }
    double len() const { return std::sqrt(dot(*this)); }
    V3 unit() const {
        const double l = len();
        return l > 0 && std::isfinite(l) ? *this * (1.0 / l) : V3{};
    }
};
inline V3 v3(const std::array<double, 3>& a) { return {a[0], a[1], a[2]}; }

struct KeyLight {
    // Unit vector towards the light: from the scene (distant light) or from
    // the camera eye (point light).
    std::array<double, 3> direction{0, 0, 1};
    bool point = false;                 // a point light at `position`
    std::array<double, 3> position{};
};

// The sun, when it is used: above ~10 degrees.
inline bool sun_key(const Environment& e, V3& dir) {
    if (e.kind != RS_ENV_SUN_SKY) return false;
    const V3 d = v3(e.sun_direction);
    const double l = d.len();
    if (!(std::isfinite(l) && l > 1e-6 && d.z / l > 0.17)) return false;
    dir = d * (1.0 / l);
    return true;
}

// Over the camera's left shoulder: behind the viewer, to the left, about 32
// degrees up (higher lights put facades under deep eaves wholly in shadow),
// from the horizontal view direction so aerial views light the same way.
inline V3 shoulder_direction(const Camera& c, double up = 0.45, double left = 0.55) {
    const V3 f = v3(c.target) - v3(c.eye);
    V3 fh{f.x, f.y, 0};
    if (fh.len() < 1e-4 * std::max(f.len(), 1e-20)) { // looking straight down or up
        const V3 u = v3(c.up);
        fh = V3{u.x, u.y, 0} * (f.z < 0 ? 1.0 : -1.0);
    }
    if (!(fh.len() > 1e-12)) fh = {0, 1, 0};
    fh = fh.unit();
    const V3 rh{fh.y, -fh.x, 0}; // right of the view
    return (fh * -0.45 + rh * -left + V3{0, 0, up}).unit();
}

// Whether the backends render this instance: visible itself and on a visible
// layer. Geometry on a hidden layer must not move or shadow the key light.
template <class Inst>
inline bool is_rendered(const SceneSnapshot& s, const Inst& inst) {
    if (!inst.visible) return false;
    const auto layer = s.layers.find(inst.layer_id);
    return layer == s.layers.end() || layer->second.visible;
}

// World bounds of the visible instances (false when there are none).
inline bool scene_bounds(const SceneSnapshot& s, V3& lo, V3& hi) {
    bool any = false;
    lo = {INFINITY, INFINITY, INFINITY};
    hi = {-INFINITY, -INFINITY, -INFINITY};
    for (const auto& [id, inst] : s.instances) {
        if (!is_rendered(s, inst)) continue;
        auto it = s.meshes.find(inst.mesh_id);
        if (it == s.meshes.end() || !it->second) continue;
        const MeshBounds& b = it->second->local_bounds();
        if (!b.valid) continue;
        const auto& m = inst.transform;
        for (int k = 0; k < 8; ++k) {
            const double x = (k & 1) ? b.max[0] : b.min[0], y = (k & 2) ? b.max[1] : b.min[1],
                         z = (k & 4) ? b.max[2] : b.min[2];
            const V3 p{m[0] * x + m[1] * y + m[2] * z + m[3], m[4] * x + m[5] * y + m[6] * z + m[7],
                       m[8] * x + m[9] * y + m[10] * z + m[11]};
            if (!std::isfinite(p.x) || !std::isfinite(p.y) || !std::isfinite(p.z)) continue;
            lo = {std::min(lo.x, p.x), std::min(lo.y, p.y), std::min(lo.z, p.z)};
            hi = {std::max(hi.x, p.x), std::max(hi.y, p.y), std::max(hi.z, p.z)};
            any = true;
        }
    }
    return any;
}

// Distance along a ray to the nearest shadow-casting visible surface, or
// tmax. Brute force with a per-instance box test: it runs once per camera
// change, and most instances are rejected by their box.
inline double clearance(const SceneSnapshot& s, V3 o, V3 d, double tmax) {
    double best = tmax;
    for (const auto& [id, inst] : s.instances) {
        if (!is_rendered(s, inst) || !inst.cast_shadows) continue;
        auto it = s.meshes.find(inst.mesh_id);
        if (it == s.meshes.end() || !it->second) continue;
        const Mesh& mesh = *it->second;
        const MeshBounds& b = mesh.local_bounds();
        if (!b.valid) continue;
        // Ray into object space: invert the affine part.
        const auto& m = inst.transform;
        const V3 c0{m[0], m[4], m[8]}, c1{m[1], m[5], m[9]}, c2{m[2], m[6], m[10]};
        const double det = c0.dot(c1.cross(c2));
        if (!(std::abs(det) > 1e-30) || !std::isfinite(det)) continue;
        const V3 r0 = c1.cross(c2) * (1.0 / det), r1 = c2.cross(c0) * (1.0 / det), r2 = c0.cross(c1) * (1.0 / det);
        const V3 po = o - V3{m[3], m[7], m[11]};
        const V3 lo_{r0.dot(po), r1.dot(po), r2.dot(po)};
        const V3 ld{r0.dot(d), r1.dot(d), r2.dot(d)};
        // Slab test (t is the same parameter in both spaces).
        double t0 = 0, t1 = best;
        const double oo[3] = {lo_.x, lo_.y, lo_.z}, dd[3] = {ld.x, ld.y, ld.z};
        bool miss = false;
        for (int a = 0; a < 3 && !miss; ++a) {
            const double inv = 1.0 / dd[a];
            double ta = (b.min[a] - oo[a]) * inv, tb = (b.max[a] - oo[a]) * inv;
            if (std::isnan(ta) || std::isnan(tb)) { // parallel to the slab, on its plane
                if (oo[a] < b.min[a] || oo[a] > b.max[a]) miss = true;
                continue;
            }
            if (ta > tb) std::swap(ta, tb);
            t0 = std::max(t0, ta);
            t1 = std::min(t1, tb);
            if (t0 > t1) miss = true;
        }
        if (miss) continue;
        const auto& P = mesh.positions;
        const auto& I = mesh.indices;
        const size_t nv = P.size() / 3;
        for (size_t t = 0; t + 2 < I.size(); t += 3) {
            if (I[t] >= nv || I[t + 1] >= nv || I[t + 2] >= nv) continue;
            const V3 a{P[I[t] * 3], P[I[t] * 3 + 1], P[I[t] * 3 + 2]};
            const V3 e1 = V3{P[I[t + 1] * 3], P[I[t + 1] * 3 + 1], P[I[t + 1] * 3 + 2]} - a;
            const V3 e2 = V3{P[I[t + 2] * 3], P[I[t + 2] * 3 + 1], P[I[t + 2] * 3 + 2]} - a;
            const V3 pv = ld.cross(e2);
            const double dt = e1.dot(pv);
            if (std::abs(dt) < 1e-20) continue;
            const double inv = 1.0 / dt;
            const V3 tv = lo_ - a;
            const double u = tv.dot(pv) * inv;
            if (u < 0 || u > 1) continue;
            const V3 qv = tv.cross(e1);
            const double v = ld.dot(qv) * inv;
            if (v < 0 || u + v > 1) continue;
            const double th = e2.dot(qv) * inv;
            if (th > 1e-6 && th < best) best = th;
        }
    }
    return best;
}

// The key light. `place` false skips the clearance search: the caller only
// needs the direction (Sketch's hatching, drawn per pixel from the normal).
inline KeyLight key_light(const SceneSnapshot& s, rs_toon_light mode, bool place = true) {
    KeyLight k;
    V3 dir;
    if (mode == RS_TOON_LIGHT_SUN && sun_key(s.environment, dir)) {
        k.direction = {dir.x, dir.y, dir.z};
        return k;
    }
    const Camera& c = s.camera;
    dir = shoulder_direction(c);
    k.direction = {dir.x, dir.y, dir.z};
    if (!place || c.projection == RS_PROJ_PARALLEL) return k;
    // Rays reach about the model's size beyond its far side.
    V3 lo, hi;
    if (!scene_bounds(s, lo, hi)) return k;
    const V3 eye = v3(c.eye);
    const V3 centre = (lo + hi) * 0.5;
    const double radius = (hi - lo).len() * 0.5;
    const double reach = (centre - eye).len() + radius * 2.0;
    if (!(reach > 0) || !std::isfinite(reach)) return k;
    // Indoors the light sits higher and nearer the view axis than the distant
    // one: the floor takes fewer band edges and side walls cast no long shadows.
    const V3 pdir = shoulder_direction(c, 0.6, 0.4);
    const double tmax = 2.0 * reach;
    const double hit = clearance(s, eye, pdir, tmax);
    // Under the open sky, or nothing behind the viewer: the distant light.
    // Only under a roof (something straight above) is the viewer indoors.
    if (!(hit < tmax) || !(clearance(s, eye, V3{0, 0, 1}, tmax) < tmax)) return k;
    const V3 p = eye + pdir * std::max(0.7 * hit, 1e-3);
    k.point = true;
    k.position = {p.x, p.y, p.z};
    return k;
}

} // namespace rs::keylight

namespace rs::toon {


// The darkest band (shade, and cast shadow) as a share of the surface colour.
// 0.6 keeps white plaster in shade a light grey (0.79 in display space):
// architecture always has large areas in shade, which must read by themselves.
inline float shade_level() { return 0.6f; }
// Shade is slightly cool, as open shade under a sky: per-channel multiplier
// of the darkest band, fading to none at the brightest.
inline std::array<float, 3> shade_tint() {
    return {0.93f, 0.97f, 1.06f};
}

// Tone of band k (0 = shade .. bands-1 = fully lit) per channel, relative to
// the surface colour: even steps in display (gamma 2.2) space from the shade
// level to 1, the shade tint fading out towards the top band.
inline std::array<float, 3> level(uint32_t bands, uint32_t k) {
    bands = std::clamp(bands, 2u, 5u);
    k = std::min(k, bands - 1);
    if (k + 1 == bands) return {1, 1, 1};
    const float lo = std::pow(shade_level(), 1.0f / 2.2f);
    const float f = float(k) / float(bands - 1);
    const float l = std::pow(lo + (1.0f - lo) * f, 2.2f);
    const auto t = shade_tint();
    std::array<float, 3> out;
    for (int c = 0; c < 3; ++c) out[c] = l * (t[c] + (1.0f - t[c]) * f);
    return out;
}

// N.L above which band k (1..bands-1) is lit: band 1 starts at the
// terminator, the others split the lit side evenly.
inline float threshold(uint32_t bands, uint32_t k) {
    bands = std::clamp(bands, 2u, 5u);
    return float(k - 1) / float(bands - 1);
}

} // namespace rs::toon
