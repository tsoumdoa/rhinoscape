#include "stylize.h"

#include "../parallel.h"
#include "../key_light.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstring>
#include <unordered_set>


namespace rs::stylize {
namespace {

// ---- deterministic noise ----

inline uint32_t hash32(uint32_t h) {
    h ^= h >> 16;
    h *= 0x7feb352du;
    h ^= h >> 15;
    h *= 0x846ca68bu;
    h ^= h >> 16;
    return h;
}
inline uint32_t hash2(uint32_t a, uint32_t b) { return hash32(a ^ hash32(b + 0x9E3779B9u)); }
inline uint32_t hash3(uint32_t a, uint32_t b, uint32_t c) { return hash2(hash2(a, b), c); }
inline float u01(uint32_t h) { return float(h >> 8) * (1.f / 16777216.f); }
inline float s11(uint32_t h) { return u01(h) * 2.f - 1.f; }
inline float smooth01(float t) { return t * t * (3.f - 2.f * t); }
inline float smoothstep(float e0, float e1, float x) { return smooth01(std::clamp((x - e0) / (e1 - e0), 0.f, 1.f)); }

// 1D value noise in [-1, 1].
float noise1(uint32_t seed, float x) {
    const float fl = std::floor(x);
    const int32_t i = int32_t(fl);
    const float t = smooth01(x - fl);
    const float a = s11(hash2(seed, uint32_t(i))), b = s11(hash2(seed, uint32_t(i + 1)));
    return a + (b - a) * t;
}

// 2D value noise in [-1, 1].
float noise2(uint32_t seed, float x, float y) {
    const float fx = std::floor(x), fy = std::floor(y);
    const int32_t ix = int32_t(fx), iy = int32_t(fy);
    const float tx = smooth01(x - fx), ty = smooth01(y - fy);
    const uint32_t r0 = hash2(seed, uint32_t(iy)), r1 = hash2(seed, uint32_t(iy + 1));
    const float a = s11(hash2(r0, uint32_t(ix))), b = s11(hash2(r0, uint32_t(ix + 1)));
    const float c = s11(hash2(r1, uint32_t(ix))), d = s11(hash2(r1, uint32_t(ix + 1)));
    const float top = a + (b - a) * tx, bottom = c + (d - c) * tx;
    return top + (bottom - top) * ty;
}

inline uint8_t to8(float v) { return uint8_t(std::clamp(v, 0.f, 255.f) + 0.5f); }

inline void atomic_max(uint8_t& cell, uint8_t v) {
    std::atomic_ref<uint8_t> ref(cell);
    uint8_t cur = ref.load(std::memory_order_relaxed);
    while (v > cur && !ref.compare_exchange_weak(cur, v, std::memory_order_relaxed)) {
    }
}

struct Vec3 {
    double x, y, z;
    Vec3 operator-(Vec3 o) const { return {x - o.x, y - o.y, z - o.z}; }
    Vec3 operator+(Vec3 o) const { return {x + o.x, y + o.y, z + o.z}; }
    Vec3 operator*(double a) const { return {x * a, y * a, z * a}; }
    double dot(Vec3 o) const { return x * o.x + y * o.y + z * o.z; }
    Vec3 cross(Vec3 o) const { return {y * o.z - z * o.y, z * o.x - x * o.z, x * o.y - y * o.x}; }
    Vec3 unit() const {
        const double l = std::sqrt(dot(*this));
        return l > 0 ? *this * (1 / l) : Vec3{0, 0, 0};
    }
};

// Camera basis and per-pixel view rays, matching diagram.cpp's projection.
struct CameraRays {
    Vec3 forward, right, up;
    bool ortho;
    double inv_scale, cx, cy;
    CameraRays(const Camera& c, uint32_t w, uint32_t h) {
        const Vec3 eye{c.eye[0], c.eye[1], c.eye[2]};
        forward = (Vec3{c.target[0], c.target[1], c.target[2]} - eye).unit();
        right = forward.cross(Vec3{c.up[0], c.up[1], c.up[2]}).unit();
        up = right.cross(forward);
        ortho = c.projection == RS_PROJ_PARALLEL;
        const double scale = h / (ortho ? c.ortho_height : 2 * std::tan(c.fov_y_deg * 0.008726646259971648));
        inv_scale = 1.0 / scale;
        cx = w * 0.5 - h * c.lens_shift[0];
        cy = h * 0.5 + h * c.lens_shift[1];
    }
    // Unit direction from the camera through the pixel centre (world).
    Vec3 ray(double px, double py) const {
        if (ortho) return forward;
        return (forward + right * ((px - cx) * inv_scale) - up * ((py - cy) * inv_scale)).unit();
    }
};

// Same-object box blur of the occlusion (1 - AO), so the AO pass's sampling
// noise does not make hatching flicker. Background is 0.
std::vector<float> blurred_occlusion(const FrameBuffers& f, int radius) {
    const uint32_t w = f.width, h = f.height;
    const size_t n = size_t(w) * h;
    std::vector<float> occl(n, 0.f);
    if (f.ao.size() != n || f.depth.size() != n) return occl;
    const bool has_oid = f.object_id.size() == n;
    const float* oid = has_oid ? f.object_id.data() : nullptr;
    const float* depth = f.depth.data();
    parallel_for(h, [&](uint32_t y) {
        for (uint32_t x = 0; x < w; ++x) {
            const size_t i = size_t(y) * w + x;
            const float a = f.ao[i];
            occl[i] = std::isfinite(depth[i]) && std::isfinite(a) ? 1.f - std::clamp(a, 0.f, 1.f) : 0.f;
        }
    }, 0, 16);
    if (radius < 1) return occl;
    std::vector<float> tmp(n);
    auto pass = [&](const std::vector<float>& src, std::vector<float>& dst, bool vertical) {
        parallel_for(h, [&](uint32_t y) {
            for (uint32_t x = 0; x < w; ++x) {
                const size_t i = size_t(y) * w + x;
                if (!std::isfinite(depth[i])) {
                    dst[i] = 0.f;
                    continue;
                }
                const float id = oid ? oid[i] : 0.f;
                float sum = 0.f;
                int cnt = 0;
                const int c = vertical ? int(y) : int(x), len = vertical ? int(h) : int(w);
                const int q0 = std::max(0, c - radius), q1 = std::min(len - 1, c + radius);
                for (int q = q0; q <= q1; ++q) {
                    const size_t j = vertical ? size_t(q) * w + x : size_t(y) * w + q;
                    if (!std::isfinite(depth[j]) || (oid && oid[j] != id)) continue;
                    sum += src[j];
                    ++cnt;
                }
                dst[i] = cnt ? sum / float(cnt) : src[i];
            }
        }, 0, 8);
    };
    pass(occl, tmp, false);
    pass(tmp, occl, true);
    return occl;
}

// Near and far geometry distance of the frame (10th and 90th percentile).
std::pair<float, float> depth_range(const FrameBuffers& f) {
    std::vector<float> d;
    const size_t n = f.depth.size();
    d.reserve(n / 37 + 1);
    for (size_t i = 0; i < n; i += 37)
        if (std::isfinite(f.depth[i])) d.push_back(f.depth[i]);
    if (d.size() < 8) return {0.f, 1.f};
    auto pick = [&](double q) {
        auto it = d.begin() + ptrdiff_t(q * (d.size() - 1));
        std::nth_element(d.begin(), it, d.end());
        return *it;
    };
    const float a = pick(0.1), b = pick(0.9);
    return {a, std::max(b, a * 1.05f + 1e-3f)};
}

inline float frame_alpha(const FrameBuffers& f, size_t i) {
    if (f.color.size() < (i + 1) * 4) return 1.f;
    const float a = f.color[i * 4 + 3];
    return std::isfinite(a) ? std::clamp(a, 0.f, 1.f) : 1.f;
}

// World-space normal turned towards the camera (single-sided and back faces).
inline bool view_normal(const FrameBuffers& f, const CameraRays& cam, size_t i, uint32_t x, uint32_t y, Vec3& n) {
    if (f.normal.size() < (i + 1) * 4) return false;
    const float* p = &f.normal[i * 4];
    n = Vec3{p[0], p[1], p[2]};
    const double l2 = n.dot(n);
    if (!(l2 > 1e-8)) return false;
    n = n * (1 / std::sqrt(l2));
    if (n.dot(cam.ray(x + 0.5, y + 0.5)) > 0) n = n * -1.0;
    return true;
}

inline float albedo_luma(const FrameBuffers& f, size_t i) {
    if (f.albedo.size() < (i + 1) * 4) return 0.6f;
    const float* a = &f.albedo[i * 4];
    const float alpha = frame_alpha(f, i);
    const float l = 0.2126f * a[0] + 0.7152f * a[1] + 0.0722f * a[2];
    return alpha > 0.01f ? std::clamp(l / alpha, 0.f, 1.f) : 0.6f;
}

// ---- stroke rasterizer ----

struct StrokeStyle {
    float radius_outline = 1, radius_crease = 0.7f; // half width in pixels at full pressure
    float ink_outline = 1, ink_crease = 1;          // intensity
    float wobble = 0, wavelength = 50;              // hand wobble amplitude and wavelength, pixels
    float bow = 0;                                  // bow of long strokes, pixels
    float overshoot = 0;                            // past free ends, pixels
    float taper = 0;                                // fade at free ends, pixels
    float pressure = 0;                             // 0..1 pressure variation
    float split = 0;                                // longer strokes are drawn as two overlapping ones
    float step = 4;                                 // sample spacing, pixels
    // Hidden edges (behind the same object): dashed, in their own buffer.
    bool hidden = false;
    float hidden_radius = 0.5f, hidden_ink = 0.5f, dash_on = 8, dash_off = 6;
    // Intensity fades by up to fade_amount from distance fade_near to fade_far.
    float fade_near = 0, fade_far = 1, fade_amount = 0;
};

struct Sample {
    float x, y;    // displaced centre
    double w;      // depth attribute of the undisplaced path
    float r, ink;  // radius, intensity
    float slack;   // displacement from the true edge, pixels (widens the depth test)
    bool inside;   // on the edge itself (not overshoot)
    bool dash;     // hidden dash on
};

struct Raster {
    const diagram::StrokeSet& set;
    const FrameBuffers& f;
    const StrokeStyle& st;
    uint8_t* visible;
    uint8_t* hidden;
    const float* depth;
    const float* oid;

    float fade(double w, double px, double py) const {
        if (st.fade_amount <= 0) return 1.f;
        const double d = set.distance(px, py, w);
        const float t = std::clamp(float((d - st.fade_near) / (st.fade_far - st.fade_near)), 0.f, 1.f);
        return 1.f - st.fade_amount * t;
    }

    void capsule(const Sample& a, const Sample& b, uint32_t object) const {
        const float rmax = std::max(a.r, b.r) + 1.f;
        const int x0 = std::max(0, int(std::floor(std::min(a.x, b.x) - rmax)));
        const int x1 = std::min(int(f.width) - 1, int(std::ceil(std::max(a.x, b.x) + rmax)));
        const int y0 = std::max(0, int(std::floor(std::min(a.y, b.y) - rmax)));
        const int y1 = std::min(int(f.height) - 1, int(std::ceil(std::max(a.y, b.y) + rmax)));
        if (x0 > x1 || y0 > y1) return;
        const float dx = b.x - a.x, dy = b.y - a.y;
        const float len2 = dx * dx + dy * dy;
        const float inv_len2 = len2 > 1e-12f ? 1.f / len2 : 0.f;
        for (int y = y0; y <= y1; ++y) {
            const float py = y + 0.5f;
            for (int x = x0; x <= x1; ++x) {
                const float px = x + 0.5f;
                const float t = std::clamp(((px - a.x) * dx + (py - a.y) * dy) * inv_len2, 0.f, 1.f);
                const float ex = px - (a.x + dx * t), ey = py - (a.y + dy * t);
                const float dist = std::sqrt(ex * ex + ey * ey);
                const float r = a.r + (b.r - a.r) * t;
                const float cov = std::clamp(r + 0.5f - dist, 0.f, std::min(1.f, 2.f * r));
                const bool want_hidden = hidden && (t < 0.5f ? a : b).inside && (t < 0.5f ? a : b).dash;
                if (cov <= 0.f && !want_hidden) continue;
                const size_t k = size_t(y) * f.width + x;
                const double w = a.w + (b.w - a.w) * t;
                const double distance = set.distance(px, py, w);
                const float slack = std::max(a.slack, b.slack);
                const double bias = set.bias(w, 1.5 + r + slack);
                if (distance <= double(depth[k]) + bias) {
                    if (cov > 0.f) {
                        const float ink = cov * (a.ink + (b.ink - a.ink) * t);
                        const uint8_t v = uint8_t(std::min(255.f, ink * 255.f + 0.5f));
                        if (v && v > std::atomic_ref<uint8_t>(visible[k]).load(std::memory_order_relaxed))
                            atomic_max(visible[k], v);
                    }
                } else if (want_hidden && oid && oid[k] == float(object)) {
                    const float hr = st.hidden_radius;
                    const float hcov = std::clamp(hr + 0.5f - dist, 0.f, std::min(1.f, 2.f * hr));
                    const uint8_t v = uint8_t(std::min(255.f, hcov * st.hidden_ink * 255.f + 0.5f));
                    if (v) atomic_max(hidden[k], v);
                }
            }
        }
    }

    // Draws arc length [s0, s1] of the stroke's polyline (extrapolated along
    // the end tangents outside [0, L]).
    void part(const diagram::Stroke& s, const std::vector<float>& arc, double s0, double s1, bool free0, bool free1,
              uint32_t seed) const {
        const diagram::StrokePoint* p = set.points.data() + s.begin;
        const uint32_t n = s.count;
        const double L = arc[n - 1];
        const double span = s1 - s0;
        if (!(span > 1e-3)) return;
        const int count = std::max(1, int(std::ceil(span / st.step)));
        const float bow_amp = st.bow * std::min(1.f, float(span) / (60.f * st.step)) * s11(hash2(seed, 7));
        const float sil_ink = st.ink_outline, crease_ink = st.ink_crease;
        uint32_t seg = 0;
        Sample prev{};
        for (int k = 0; k <= count; ++k) {
            const double s_ = s0 + span * k / count;
            // Locate the polyline segment.
            while (seg + 2 < n && arc[seg + 1] < s_) ++seg;
            const diagram::StrokePoint& a = p[seg];
            const diagram::StrokePoint& b = p[seg + 1];
            const double seg_len = arc[seg + 1] - arc[seg];
            const double tx = seg_len > 1e-9 ? (double(b.x) - a.x) / seg_len : 1.0;
            const double ty = seg_len > 1e-9 ? (double(b.y) - a.y) / seg_len : 0.0;
            double bx, by, w;
            if (s_ <= 0) {
                bx = p[0].x + tx * s_, by = p[0].y + ty * s_, w = p[0].w;
            } else if (s_ >= L) {
                bx = p[n - 1].x + tx * (s_ - L), by = p[n - 1].y + ty * (s_ - L), w = p[n - 1].w;
            } else {
                const double t = seg_len > 1e-9 ? (s_ - arc[seg]) / seg_len : 0.0;
                bx = a.x + (b.x - a.x) * t, by = a.y + (b.y - a.y) * t, w = a.w + (b.w - a.w) * t;
            }
            // Hand: low-frequency wobble across the stroke and a slight bow.
            const float u = float((s_ - s0) / std::max(1e-6, span));
            float off = 0.f;
            if (st.wobble > 0) {
                const float q = float(s_) / st.wavelength;
                off = st.wobble * (0.75f * noise1(seed, q) + 0.25f * noise1(seed ^ 0x51ED27u, 2.7f * q + 3.1f));
            }
            off += bow_amp * std::sin(3.14159265f * u);
            const float x = float(bx - ty * off), y = float(by + tx * off);
            // Pressure and tapered free ends.
            float pr = 1.f;
            if (st.pressure > 0) pr = 1.f - st.pressure * 0.5f * (1.f + noise1(seed ^ 0xA5A5u, float(s_) / (2.3f * st.wavelength)));
            if (st.taper > 0) {
                const float d0 = float(s_ - s0), d1 = float(s1 - s_);
                if (free0) pr *= 0.3f + 0.7f * smoothstep(0.f, st.taper, d0);
                if (free1) pr *= 0.3f + 0.7f * smoothstep(0.f, st.taper * 1.6f, d1);
            }
            const float o = a.outline;
            const float r = (o > 0.5f ? st.radius_outline : st.radius_crease) * (0.75f + 0.25f * pr);
            const float ink = (o > 0.5f ? sil_ink : crease_ink) * pr * fade(w, bx, by);
            Sample cur{x, y, w, r, ink, std::abs(off), s_ >= 0 && s_ <= L, false};
            if (st.hidden) cur.dash = std::fmod(float(s_) + st.dash_on * u01(hash2(seed, 3)), st.dash_on + st.dash_off) < st.dash_on;
            if (k > 0) capsule(prev, cur, s.object);
            prev = cur;
        }
    }

    void stroke(const diagram::Stroke& s, std::vector<float>& arc) const {
        if (s.count < 2) return;
        const diagram::StrokePoint* p = set.points.data() + s.begin;
        arc.resize(s.count);
        arc[0] = 0.f;
        for (uint32_t k = 1; k < s.count; ++k) {
            const float dx = p[k].x - p[k - 1].x, dy = p[k].y - p[k - 1].y;
            arc[k] = arc[k - 1] + std::sqrt(dx * dx + dy * dy);
        }
        const float L = arc[s.count - 1];
        if (!(L > 0.05f)) return;
        const bool closed = (s.flags & diagram::Stroke::kClosed) != 0;
        const bool free0 = !closed && !(s.flags & diagram::Stroke::kCutStart);
        const bool free1 = !closed && !(s.flags & diagram::Stroke::kCutEnd);
        auto over = [&](uint32_t salt) {
            return st.overshoot > 0 ? std::min(0.35f * L, st.overshoot * (0.35f + 0.9f * u01(hash2(s.seed, salt)))) : 0.f;
        };
        const float o0 = free0 ? over(11) : 0.f, o1 = free1 ? over(13) : 0.f;
        if (st.split > 0 && L > st.split && !closed) {
            // Lift the pencil once on a long line: two strokes that overlap a little.
            const float at = L * (0.35f + 0.3f * u01(hash2(s.seed, 17)));
            const float lap = std::min(0.04f * L, 3.f * st.step);
            part(s, arc, -o0, at + lap, free0, true, s.seed);
            part(s, arc, at - lap, L + o1, true, free1, hash2(s.seed, 19));
        } else {
            part(s, arc, -o0, L + o1, free0, free1, s.seed);
        }
    }

    void run() const {
        parallel_for(uint32_t(set.strokes.size()), [&](uint32_t i) {
            thread_local std::vector<float> arc;
            stroke(set.strokes[i], arc);
        }, 0, 64);
    }
};

void rasterize(const diagram::StrokeSet& set, const FrameBuffers& f, const StrokeStyle& st, std::vector<uint8_t>& visible,
               std::vector<uint8_t>* hidden) {
    const size_t n = size_t(f.width) * f.height;
    visible.assign(n, 0);
    if (hidden) hidden->assign(n, 0);
    if (f.depth.size() != n || set.width != f.width || set.height != f.height) return;
    const bool has_oid = f.object_id.size() == n;
    StrokeStyle style = st;
    style.hidden = st.hidden && hidden && has_oid;
    Raster r{set, f, style, visible.data(), hidden ? hidden->data() : nullptr, f.depth.data(),
             has_oid ? f.object_id.data() : nullptr};
    r.run();
}

// Soft glow of a byte image: averaged down 2x, two separable box-blur passes
// (close to a Gaussian), returned at the half resolution (0..1).
struct Glow {
    uint32_t w = 0, h = 0;
    std::vector<float> v;
    float at(uint32_t x, uint32_t y) const { // bilinear, full-resolution pixel centre
        const float fx = std::clamp((x + 0.5f) * 0.5f - 0.5f, 0.f, float(w - 1));
        const float fy = std::clamp((y + 0.5f) * 0.5f - 0.5f, 0.f, float(h - 1));
        const uint32_t x0 = uint32_t(fx), y0 = uint32_t(fy);
        const uint32_t x1 = std::min(x0 + 1, w - 1), y1 = std::min(y0 + 1, h - 1);
        const float tx = fx - x0, ty = fy - y0;
        const float a = v[size_t(y0) * w + x0] + (v[size_t(y0) * w + x1] - v[size_t(y0) * w + x0]) * tx;
        const float b = v[size_t(y1) * w + x0] + (v[size_t(y1) * w + x1] - v[size_t(y1) * w + x0]) * tx;
        return a + (b - a) * ty;
    }
};
Glow glow_of(const std::vector<uint8_t>& src, uint32_t fw, uint32_t fh, int radius) {
    Glow g;
    g.w = std::max(1u, fw / 2), g.h = std::max(1u, fh / 2);
    const uint32_t w = g.w, h = g.h;
    const size_t n = size_t(w) * h;
    std::vector<float> a(n), b(n);
    parallel_for(h, [&](uint32_t y) {
        for (uint32_t x = 0; x < w; ++x) {
            const uint32_t sx = std::min(2 * x, fw - 1), sy = std::min(2 * y, fh - 1);
            const uint32_t sx1 = std::min(sx + 1, fw - 1), sy1 = std::min(sy + 1, fh - 1);
            a[size_t(y) * w + x] = (src[size_t(sy) * fw + sx] + src[size_t(sy) * fw + sx1] + src[size_t(sy1) * fw + sx] +
                                    src[size_t(sy1) * fw + sx1]) * (1.f / 1020.f);
        }
    }, 0, 16);
    radius = std::max(1, radius);
    const float norm = 1.f / float(2 * radius + 1);
    auto horizontal = [&](const std::vector<float>& in, std::vector<float>& out) {
        parallel_for(h, [&](uint32_t y) {
            const float* row = in.data() + size_t(y) * w;
            float* o = out.data() + size_t(y) * w;
            float sum = 0.f;
            for (int q = -radius; q <= radius; ++q) sum += row[std::clamp(q, 0, int(w) - 1)];
            for (uint32_t x = 0; x < w; ++x) {
                o[x] = sum * norm;
                sum += row[std::min(int(w) - 1, int(x) + radius + 1)] - row[std::max(0, int(x) - radius)];
            }
        }, 0, 8);
    };
    // Vertical: blocks of columns sweep down the rows with running sums.
    auto vertical = [&](const std::vector<float>& in, std::vector<float>& out) {
        constexpr uint32_t kCols = 64;
        parallel_for((w + kCols - 1) / kCols, [&](uint32_t blk) {
            const uint32_t x0 = blk * kCols, x1 = std::min(w, x0 + kCols);
            float sum[kCols] = {};
            for (int q = -radius; q <= radius; ++q) {
                const float* row = in.data() + size_t(std::clamp(q, 0, int(h) - 1)) * w;
                for (uint32_t x = x0; x < x1; ++x) sum[x - x0] += row[x];
            }
            for (uint32_t y = 0; y < h; ++y) {
                const float* add = in.data() + size_t(std::min(int(h) - 1, int(y) + radius + 1)) * w;
                const float* sub = in.data() + size_t(std::max(0, int(y) - radius)) * w;
                float* o = out.data() + size_t(y) * w;
                for (uint32_t x = x0; x < x1; ++x) {
                    o[x] = sum[x - x0] * norm;
                    sum[x - x0] += add[x] - sub[x];
                }
            }
        }, 0, 1);
    };
    for (int it = 0; it < 2; ++it) {
        horizontal(a, b);
        vertical(b, a);
    }
    g.v = std::move(a);
    return g;
}

// Ink colour, weights and default opacity of outlines drawn over a picture.
struct OutlineStyle {
    uint8_t rgb[3];
    float outline_radius, crease_radius;
};
OutlineStyle outline_style(rs_mode mode) {
    switch (mode) {
    // Toon: a soft black, a firm contour and fine creases, so roof tiles,
    // lattices and fences read as texture rather than black masses.
    case RS_MODE_TOON: return {{34, 34, 38}, 0.7f, 0.28f};
    case RS_MODE_XRAY: return {{214, 236, 255}, 0.62f, 0.4f};  // light on the dark ground
    case RS_MODE_AO: return {{40, 40, 44}, 0.62f, 0.4f};       // graphite on white clay
    case RS_MODE_CLAY: return {{48, 46, 44}, 0.62f, 0.4f};
    case RS_MODE_MUTED: return {{40, 42, 46}, 0.62f, 0.4f};
    default: return {{24, 26, 30}, 0.62f, 0.4f};                // PHOTO
    }
}

} // namespace

uint8_t encode_srgb8(float v) {
    if (!(v > 0.f)) return 0;
    if (v >= 1.f) return 255;
    const float e = v <= 0.0031308f ? 12.92f * v : 1.055f * std::pow(v, 1.f / 2.4f) - 0.055f;
    return uint8_t(e * 255.f + 0.5f);
}

float outline_opacity(rs_mode mode, float outline) {
    if (outline < 0 || !std::isfinite(outline)) return 0.f;
    if (outline > 0) return std::min(outline, 1.f);
    switch (mode) {
    case RS_MODE_LINE:
    case RS_MODE_TOON:
    case RS_MODE_SKETCH:
    case RS_MODE_BLUEPRINT: return 1.f;
    default: return 0.f;
    }
}

std::array<double, 3> key_light(const SceneSnapshot& scene, rs_toon_light light) {
    // The direction Toon's backends use (key_light.h), so Sketch's hatching
    // and Toon's tones follow the same light.
    return keylight::key_light(scene, light, false).direction;
}

void repair_fringe(const FrameBuffers& f, std::vector<uint8_t>& out) {
    const uint32_t w = f.width, h = f.height;
    const size_t n = size_t(w) * h;
    if (f.depth.size() != n || out.size() < n * 4) return;
    const float* depth = f.depth.data();
    uint8_t* px = out.data();
    parallel_for(h, [&](uint32_t y) {
        for (uint32_t x = 0; x < w; ++x) {
            const size_t i = size_t(y) * w + x;
            uint8_t* p = px + i * 4;
            if (std::isfinite(depth[i]) || p[3] == 0 || p[3] == 255) continue;
            // Only covered (finite-depth) neighbours are read, and only
            // background pixels are written: no race between rows.
            int best = -1, best_a = 0;
            for (int dy = -1; dy <= 1; ++dy) {
                const int yy = int(y) + dy;
                if (yy < 0 || yy >= int(h)) continue;
                for (int dx = -1; dx <= 1; ++dx) {
                    const int xx = int(x) + dx;
                    if (xx < 0 || xx >= int(w) || (dx == 0 && dy == 0)) continue;
                    const size_t j = size_t(yy) * w + xx;
                    if (!std::isfinite(depth[j])) continue;
                    if (px[j * 4 + 3] > best_a) best_a = px[j * 4 + 3], best = int(j);
                }
            }
            if (best < 0) continue;
            const uint8_t* q = px + size_t(best) * 4;
            for (int c = 0; c < 3; ++c) p[c] = uint8_t(std::min<int>(p[3], (q[c] * p[3] + best_a / 2) / best_a));
        }
    }, 0, 16);
}

void outlines(const SceneSnapshot& scene, const FrameBuffers& f, std::vector<uint8_t>& out, rs_mode mode, float opacity,
              float weight) {
    if (!(opacity > 0)) return;
    const OutlineStyle style = outline_style(mode);
    const std::vector<uint8_t> cov = diagram::edge_coverage(scene, f, weight, style.outline_radius, style.crease_radius);
    if (cov.empty()) return;
    const int scale = int(std::clamp(opacity, 0.f, 1.f) * 256.f + 0.5f);
    const uint32_t w = f.width, h = f.height;
    parallel_for(h, [&](uint32_t y) {
        for (uint32_t x = 0; x < w; ++x) {
            const size_t i = size_t(y) * w + x;
            const int ink = (cov[i] * scale + 128) >> 8;
            if (!ink) continue;
            uint8_t* p = out.data() + i * 4;
            const int inv = 255 - ink;
            for (int c = 0; c < 3; ++c) p[c] = uint8_t((p[c] * inv + style.rgb[c] * ink + 127) / 255);
            p[3] = uint8_t(ink + (p[3] * inv + 127) / 255);
        }
    }, 0, 16);
}

// ---------------------------------------------------------------- Sketch ----

namespace {

struct HatchLayer {
    float angle;     // radians, direction of the strokes in image space (y down)
    float spacing;   // between stroke centres, pixels
    float length;    // stroke (patch) length, pixels
    int lines;       // strokes per patch
    float threshold; // tone at which the layer starts
    float ink;
    uint32_t seed;
};

// Draws one hatching layer into `out` (max coverage, 0..255). Strokes come in
// patches, as drawn by hand: a few parallel strokes of similar length with
// roughly aligned ends, each patch turned a few degrees and shifted against
// its neighbours (patches overlap a little, so no lattice shows), each stroke
// with its own slant, offset, pressure and a heavier start and lighter tip.
// Whether a stroke shows is decided by the tone under its own centre line, so
// strokes end at tone boundaries but are never cut lengthwise. Strokes live
// in screen space: fixed for a given frame size, they never swim as samples
// accumulate. Only geometry pixels receive ink.
void hatch_layer(const HatchLayer& L, const std::vector<float>& tone, uint32_t w, uint32_t h, float half_width,
                 float step, const std::vector<float>& block_max, uint32_t blk, std::vector<uint8_t>& out) {
    const uint32_t bw = (w + blk - 1) / blk, bh = (h + blk - 1) / blk;
    const float ca = std::cos(L.angle), sa = std::sin(L.angle);
    float umin = INFINITY, umax = -INFINITY, vmin = INFINITY, vmax = -INFINITY;
    for (int corner = 0; corner < 4; ++corner) {
        const float x = (corner & 1) ? float(w) : 0.f, y = (corner & 2) ? float(h) : 0.f;
        const float u = x * ca + y * sa, v = -x * sa + y * ca;
        umin = std::min(umin, u), umax = std::max(umax, u), vmin = std::min(vmin, v), vmax = std::max(vmax, v);
    }
    const float band = L.spacing * float(L.lines);
    const int b_lo = int(std::floor(vmin / band)) - 1, b_hi = int(std::ceil(vmax / band)) + 1;
    const float* T = tone.data();
    uint8_t* dst = out.data();

    auto tone_max = [&](float x, float y, float r) {
        const int bx0 = std::max(0, int((x - r) / float(blk))), bx1 = std::min(int(bw) - 1, int((x + r) / float(blk)));
        const int by0 = std::max(0, int((y - r) / float(blk))), by1 = std::min(int(bh) - 1, int((y + r) / float(blk)));
        float m = -1.f;
        for (int by = by0; by <= by1; ++by)
            for (int bx = bx0; bx <= bx1; ++bx) m = std::max(m, block_max[size_t(by) * bw + bx]);
        return m;
    };
    auto tone_at = [&](float x, float y) {
        const int ix = int(std::floor(x)), iy = int(std::floor(y));
        if (ix < 0 || iy < 0 || ix >= int(w) || iy >= int(h)) return -1.f;
        return T[size_t(iy) * w + ix];
    };
    struct S {
        float x, y, r, ink;
    };
    auto segment = [&](const S& a, const S& b) {
        if (a.ink <= 0.f && b.ink <= 0.f) return;
        const float rmax = std::max(a.r, b.r) + 1.f;
        const int x0 = std::max(0, int(std::floor(std::min(a.x, b.x) - rmax)));
        const int x1 = std::min(int(w) - 1, int(std::ceil(std::max(a.x, b.x) + rmax)));
        const int y0 = std::max(0, int(std::floor(std::min(a.y, b.y) - rmax)));
        const int y1 = std::min(int(h) - 1, int(std::ceil(std::max(a.y, b.y) + rmax)));
        const float dx = b.x - a.x, dy = b.y - a.y, len2 = dx * dx + dy * dy;
        const float inv = len2 > 1e-12f ? 1.f / len2 : 0.f;
        for (int y = y0; y <= y1; ++y)
            for (int x = x0; x <= x1; ++x) {
                const size_t k = size_t(y) * w + x;
                if (T[k] < 0.f) continue;
                const float px = x + 0.5f, py = y + 0.5f;
                const float t = std::clamp(((px - a.x) * dx + (py - a.y) * dy) * inv, 0.f, 1.f);
                const float ex = px - a.x - dx * t, ey = py - a.y - dy * t;
                const float r = a.r + (b.r - a.r) * t;
                const float cov = std::clamp(r + 0.5f - std::sqrt(ex * ex + ey * ey), 0.f, std::min(1.f, 2.f * r));
                if (cov <= 0.f) continue;
                const float v = cov * (a.ink + (b.ink - a.ink) * t);
                const uint8_t q = uint8_t(std::min(255.f, v * 255.f + 0.5f));
                if (q) atomic_max(dst[k], q);
            }
    };

    parallel_for(uint32_t(b_hi - b_lo + 1), [&](uint32_t bi) {
        const int b = b_lo + int(bi);
        const uint32_t hb = hash2(L.seed, uint32_t(b));
        const float shift = L.length * u01(hb);
        const int c_lo = int(std::floor((umin + shift) / L.length)) - 1;
        const int c_hi = int(std::ceil((umax + shift) / L.length)) + 1;
        for (int c = c_lo; c <= c_hi; ++c) {
            const uint32_t hp = hash2(hb, uint32_t(c));
            const float pu = (float(c) + 0.5f) * L.length - shift + 0.1f * L.length * s11(hash2(hp, 1));
            const float pv = (float(b) + 0.5f) * band + 0.25f * L.spacing * s11(hash2(hp, 2));
            const float cx = pu * ca - pv * sa, cy = pu * sa + pv * ca;
            const float half_len = 0.5f * L.length * (0.98f + 0.14f * u01(hash2(hp, 4)));
            const float reach = half_len * 1.15f + 0.6f * band + 2.f;
            if (cx < -reach || cy < -reach || cx > w + reach || cy > h + reach) continue;
            const float thr_patch = L.threshold + 0.06f * s11(hash2(hp, 6));
            if (tone_max(cx, cy, reach) < thr_patch - 0.05f) continue;
            const float turn = 0.11f * s11(hash2(hp, 3));
            const float ax = std::cos(L.angle + turn), ay = std::sin(L.angle + turn); // along
            const float nx = -ay, ny = ax;                                             // across
            const float sp = L.spacing * (0.9f + 0.2f * u01(hash2(hp, 5)));
            for (int j = 0; j < L.lines; ++j) {
                const uint32_t hs = hash2(hp, uint32_t(j) + 16u);
                const float e0 = -half_len * (1.f + 0.12f * s11(hash2(hs, 1)));
                const float e1 = half_len * (1.f + 0.12f * s11(hash2(hs, 2)));
                const float off = (float(j) + 0.5f - 0.5f * float(L.lines)) * sp + 0.12f * sp * s11(hash2(hs, 3));
                const float slant = 0.04f * s11(hash2(hs, 4));
                const float thr = thr_patch + 0.04f * s11(hash2(hs, 6));
                const float pressure = (0.62f + 0.38f * u01(hash2(hs, 7)));
                const float r = half_width * (0.8f + 0.4f * u01(hash2(hs, 5)));
                const int n = std::max(1, int(std::ceil((e1 - e0) / step)));
                S prev{};
                for (int k = 0; k <= n; ++k) {
                    const float lu = e0 + (e1 - e0) * float(k) / float(n);
                    const float tau = float(k) / float(n);
                    const float o = off + slant * (lu - 0.5f * (e0 + e1));
                    const float x = cx + ax * lu + nx * o, y = cy + ay * lu + ny * o;
                    const float tv = tone_at(x, y);
                    const float show = tv < 0.f ? 0.f : smoothstep(thr, thr + 0.12f, tv);
                    const float tip = std::min(1.f, std::min(tau * 9.f, (1.f - tau) * 3.5f));
                    const S cur{x, y, r * (0.85f + 0.15f * tip), show * pressure * (0.3f + 0.7f * tip) * L.ink};
                    if (k > 0) segment(prev, cur);
                    prev = cur;
                }
            }
        }
    }, 0, 1);
}

} // namespace

// The sheet: its colour per row, its luma and what is drawn on it.
namespace {

inline float enc255(float v) {
    if (!(v > 0.f)) return 0.f;
    if (v >= 1.f) return 255.f;
    return 255.f * (v <= 0.0031308f ? 12.92f * v : 1.055f * std::pow(v, 1.f / 2.4f) - 0.055f);
}
inline float luma255(const float* c) { return (0.2126f * c[0] + 0.7152f * c[1] + 0.0722f * c[2]) * (1.f / 255.f); }

// Median of the non-negative values of `v` (every 29th), or -1 with too few.
float median_of(const std::vector<float>& v) {
    std::vector<float> sample;
    sample.reserve(v.size() / 29 + 1);
    for (size_t i = 0; i < v.size(); i += 29)
        if (v[i] >= 0.f) sample.push_back(v[i]);
    if (sample.size() <= 64) return -1.f;
    auto mid = sample.begin() + ptrdiff_t(sample.size() / 2);
    std::nth_element(sample.begin(), mid, sample.end());
    return *mid;
}

// Darkest tone per block, so hatching patches over blank areas are skipped.
std::vector<float> block_maxima(const std::vector<float>& tone, uint32_t w, uint32_t h, uint32_t blk) {
    const uint32_t bw = (w + blk - 1) / blk, bh = (h + blk - 1) / blk;
    std::vector<float> block_max(size_t(bw) * bh, -1.f);
    parallel_for(bh, [&](uint32_t by) {
        for (uint32_t bx = 0; bx < bw; ++bx) {
            float m = -1.f;
            for (uint32_t y = by * blk; y < std::min(h, (by + 1) * blk); ++y)
                for (uint32_t x = bx * blk; x < std::min(w, (bx + 1) * blk); ++x) m = std::max(m, tone[size_t(y) * w + x]);
            block_max[size_t(by) * bw + bx] = m;
        }
    }, 0, 4);
    return block_max;
}

// "Over" in premultiplied colour: col at opacity o over (rgb, alpha).
inline void over(float* rgb, float& alpha, const float* col, float o) {
    if (o <= 0.f) return;
    for (int c = 0; c < 3; ++c) rgb[c] = col[c] * o + rgb[c] * (1.f - o);
    alpha = o + alpha * (1.f - o);
}

} // namespace

std::array<float, 3> Sheet::at(uint32_t y, uint32_t height) const {
    if (top == bottom || height < 2) return top;
    const float t = float(y) / float(height - 1);
    return {top[0] + (bottom[0] - top[0]) * t, top[1] + (bottom[1] - top[1]) * t, top[2] + (bottom[2] - top[2]) * t};
}

Sheet sheet_of(const rs_look_desc& look, bool transparent_render) {
    Sheet s;
    if (look.backdrop == RS_BACKDROP_SOLID || look.backdrop == RS_BACKDROP_GRADIENT) {
        s.kind = Sheet::Colour;
        const bool gradient = look.backdrop == RS_BACKDROP_GRADIENT;
        for (int c = 0; c < 3; ++c) {
            s.top[c] = enc255(look.backdrop_color[c]);
            s.bottom[c] = enc255(gradient ? look.backdrop_color2[c] : look.backdrop_color[c]);
        }
        s.luma = 0.5f * (luma255(s.top.data()) + luma255(s.bottom.data()));
    } else {
        s.kind = transparent_render ? Sheet::None : Sheet::Own;
    }
    return s;
}

void sketch(const diagram::StrokeSet& strokes, const SceneSnapshot& scene, const FrameBuffers& f, rs_toon_light light,
            float opacity, float weight, std::vector<uint8_t>& out, const Sheet& sheet) {
    const uint32_t w = f.width, h = f.height;
    const size_t n = size_t(w) * h;
    out.resize(n * 4);
    const float k = h / 1080.f; // everything scales with the image height
    const bool has_depth = f.depth.size() == n;
    const CameraRays cam(scene.camera, w, h);
    const auto kl = key_light(scene, light);
    const Vec3 key{kl[0], kl[1], kl[2]};
    const auto [near_d, far_d] = has_depth ? depth_range(f) : std::pair<float, float>{0.f, 1.f};

    // Warm off-white paper, soft graphite and white chalk.
    constexpr float paper[3] = {246.f, 243.f, 235.f};
    constexpr float graphite[3] = {56.f, 58.f, 64.f};
    constexpr float chalk[3] = {246.f, 244.f, 238.f};
    const bool own = sheet.kind != Sheet::Colour;
    const float L = own ? luma255(paper) : sheet.luma;
    // The medium suits the sheet: graphite shading on light and mid-tone
    // sheets, white chalk for the light on mid-tone and dark ones (toned-paper
    // drawing), chalk only on near-black. Outlines in whichever reads.
    const float graphite_w = smoothstep(0.2f, 0.4f, L);
    const float chalk_w = 1.f - smoothstep(0.62f, 0.8f, L);
    const float toned = smoothstep(0.2f, 0.42f, L); // 1: chalk for highlights only; 0: chalk draws all light
    const float outline_dark = smoothstep(0.22f, 0.36f, L);
    // On a mid-tone sheet the pencil is pressed harder (a softer, darker lead)
    // so the shade still reads against the paper.
    const float soft_lead = 1.f - smoothstep(0.55f, 0.8f, L);
    float lead[3], line_col[3];
    for (int c = 0; c < 3; ++c) {
        lead[c] = graphite[c] + (30.f - graphite[c]) * soft_lead;
        line_col[c] = lead[c] * outline_dark + chalk[c] * (1.f - outline_dark);
    }

    // Tone: 0 = blank paper .. 1 = darkest; -1 = no surface. Light: how much
    // chalk a surface takes, on the same scale.
    const std::vector<float> occl = blurred_occlusion(f, std::max(1, int(std::lround(2.f * k))));
    std::vector<float> tone(n, -1.f), lightness;
    if (chalk_w > 0.f) lightness.assign(n, -1.f);
    if (has_depth) {
        parallel_for(h, [&](uint32_t y) {
            for (uint32_t x = 0; x < w; ++x) {
                const size_t i = size_t(y) * w + x;
                if (!std::isfinite(f.depth[i])) continue;
                Vec3 nrm;
                float shade = 0.3f, lit = 0.5f;
                if (view_normal(f, cam, i, x, y, nrm)) {
                    const float ndl = float(nrm.dot(key));
                    shade = smoothstep(0.55f, -0.35f, ndl);
                    // Chalk models form, not only the sun: faces turned to
                    // the viewer catch some of it too.
                    const float facing = float(-nrm.dot(cam.ray(x + 0.5, y + 0.5)));
                    lit = 0.72f * smoothstep(-0.2f, 0.9f, ndl) + 0.28f * std::clamp(facing, 0.f, 1.f);
                }
                const float o = smoothstep(0.08f, 0.8f, occl[i]);
                const float al = albedo_luma(f, i);
                const float dark = std::max(0.f, 0.55f - al);
                const float fade = std::clamp((f.depth[i] - near_d) / (far_d - near_d), 0.f, 1.f);
                tone[i] = std::clamp((0.5f * shade + 0.7f * o + 0.3f * dark) * (1.f - 0.25f * fade), 0.f, 1.f);
                if (!lightness.empty()) {
                    const float b = lit * (1.f - 0.85f * o) * (0.6f + 0.4f * std::min(1.f, al / 0.7f));
                    const float highlight = 0.78f * smoothstep(0.3f, 0.85f, b);
                    const float drawn = 0.12f + 0.85f * b;
                    lightness[i] = std::clamp((highlight * toned + drawn * (1.f - toned)) * (1.f - 0.3f * fade), 0.f, 1.f);
                }
            }
        }, 0, 8);
        // Keep most of the sheet light, as a draughtsman would: when more than
        // half the surfaces would be hatched, lift the whole tone a little.
        // Chalk on a dark sheet likewise keeps to the lit half of the drawing.
        auto lift = [&](std::vector<float>& t, float keep) {
            const float mid = median_of(t);
            const float d = std::max(0.f, mid - keep) * 0.7f;
            if (d > 0.f)
                parallel_for(h, [&](uint32_t y) {
                    for (size_t i = size_t(y) * w, e = i + w; i < e; ++i)
                        if (t[i] >= 0.f) t[i] = std::max(0.f, t[i] - d);
                }, 0, 16);
        };
        lift(tone, 0.2f);
        if (!lightness.empty()) lift(lightness, 0.45f);
    }

    // Pencil (or chalk) strokes along the edges.
    std::vector<uint8_t> ink;
    if (opacity > 0 && has_depth) {
        StrokeStyle st;
        st.radius_outline = std::max(0.45f, 0.95f * k * weight);
        st.radius_crease = std::max(0.35f, 0.62f * k * weight);
        st.ink_outline = 0.92f * opacity;
        st.ink_crease = 0.7f * opacity;
        st.wobble = 0.9f * k;
        st.wavelength = 70.f * k;
        st.bow = 1.6f * k;
        st.overshoot = 9.f * k;
        st.taper = 14.f * k;
        st.pressure = 0.4f;
        st.split = 420.f * k;
        st.step = std::max(1.5f, 6.f * k);
        st.fade_near = near_d;
        st.fade_far = far_d;
        st.fade_amount = 0.3f;
        rasterize(strokes, f, st, ink, nullptr);
    }

    const float d2r = 0.017453292f;
    const HatchLayer layers[3] = {
        {-52.f * d2r, 7.2f * k, 70.f * k, 7, 0.3f, 0.6f, 0x1234567u},
        {-142.f * d2r, 6.6f * k, 60.f * k, 6, 0.55f, 0.58f, 0x89ABCDEu},
        {-97.f * d2r, 6.0f * k, 52.f * k, 6, 0.78f, 0.6f, 0x2468ACEu},
    };
    // Chalk is laid in a little broader and lighter, crossing the graphite.
    const HatchLayer chalk_layers[3] = {
        {-38.f * d2r, 7.6f * k, 64.f * k, 6, 0.22f, 0.72f, 0x7C4A1D3u},
        {-8.f * d2r, 7.0f * k, 56.f * k, 6, 0.5f, 0.7f, 0x3E91B57u},
        {-128.f * d2r, 6.4f * k, 50.f * k, 6, 0.74f, 0.72f, 0x51F0C29u},
    };
    const float hatch_hw = std::max(0.32f, 0.5f * k);
    const uint32_t blk = 16;
    std::vector<uint8_t> hatching[3], chalking[3];
    if (graphite_w > 0.f && has_depth) {
        const std::vector<float> block_max = block_maxima(tone, w, h, blk);
        for (int l = 0; l < 3; ++l) {
            hatching[l].assign(n, 0);
            hatch_layer(layers[l], tone, w, h, hatch_hw, std::max(1.5f, 4.f * k), block_max, blk, hatching[l]);
        }
    }
    if (!lightness.empty() && has_depth) {
        const std::vector<float> block_max = block_maxima(lightness, w, h, blk);
        for (int l = 0; l < 3; ++l) {
            chalking[l].assign(n, 0);
            hatch_layer(chalk_layers[l], lightness, w, h, hatch_hw * 1.15f, std::max(1.5f, 4.f * k), block_max, blk,
                        chalking[l]);
        }
    }
    const float inv_k = 1.f / std::max(k, 1e-3f);
    const bool sheet_drawn = sheet.kind != Sheet::None;
    // Paper texture shows as light on a dark sheet, as shade on a light one.
    const float texture_add = 10.f * (1.f - smoothstep(0.15f, 0.6f, L));

    parallel_for(h, [&](uint32_t y) {
        const std::array<float, 3> row = own ? std::array<float, 3>{paper[0], paper[1], paper[2]} : sheet.at(y, h);
        for (uint32_t x = 0; x < w; ++x) {
            const size_t i = size_t(y) * w + x;
            uint8_t* p = out.data() + i * 4;
            const float fx = x * inv_k, fy = y * inv_k; // texture space: same drawing at any size
            // Paper: fine tooth, a softer medium grain and broad mottling.
            const float tooth = noise2(0xC0FFEEu, fx * 0.75f, fy * 0.75f);
            const float catch_ = 0.78f + 0.22f * (0.5f + 0.5f * tooth); // graphite catches the tooth
            const float chalk_catch = 0.62f + 0.38f * (0.5f + 0.5f * tooth); // chalk skips the pits more
            float rgb[3] = {0.f, 0.f, 0.f}, alpha = 0.f;
            if (sheet_drawn) {
                const float grain = noise2(0xBEEF01u, fx * 0.16f, fy * 0.11f);
                const float mottle = noise2(0x5EED02u, fx * 0.006f, fy * 0.006f);
                const float paper_l = 1.f + 0.011f * tooth + 0.008f * grain + 0.012f * mottle;
                const float add = texture_add * (0.6f * tooth + 0.25f * grain + 0.35f * mottle);
                for (int c = 0; c < 3; ++c) rgb[c] = std::clamp(row[c] * paper_l + add, 0.f, 255.f);
                alpha = 1.f;
            }
            if (has_depth && tone[i] >= 0.f) {
                if (!hatching[0].empty()) {
                    float clear = 1.f;
                    for (const auto& hl : hatching) clear *= 1.f - hl[i] * (1.f / 255.f);
                    over(rgb, alpha, lead, (1.f - clear) * catch_ * graphite_w);
                }
                if (!chalking[0].empty()) {
                    float clear = 1.f;
                    for (const auto& hl : chalking) clear *= 1.f - hl[i] * (1.f / 255.f);
                    over(rgb, alpha, chalk, (1.f - clear) * chalk_catch * chalk_w);
                }
            }
            // Edge strokes over the sheet, also past a silhouette.
            const float g = ink.empty() ? 0.f : ink[i] * (1.f / 255.f) * (outline_dark > 0.5f ? catch_ : chalk_catch);
            over(rgb, alpha, line_col, g);
            p[3] = to8(255.f * alpha);
            for (int c = 0; c < 3; ++c) p[c] = to8(std::min(rgb[c], 255.f * alpha));
        }
    }, 0, 8);
}

// ------------------------------------------------------------- Blueprint ----

void blueprint(const diagram::StrokeSet& strokes, const SceneSnapshot& scene, const FrameBuffers& f,
               rs_toon_light light, float opacity, float weight, std::vector<uint8_t>& out, const Sheet& sheet) {
    const uint32_t w = f.width, h = f.height;
    const size_t n = size_t(w) * h;
    out.resize(n * 4);
    const float k = h / 1080.f;
    const bool has_depth = f.depth.size() == n;
    const CameraRays cam(scene.camera, w, h);
    const auto kl = key_light(scene, light);
    const Vec3 key{kl[0], kl[1], kl[2]};
    const std::vector<float> occl = blurred_occlusion(f, std::max(1, int(std::lround(1.5f * k))));

    // Deep blueprint blue, its lighter surfaces, white ink; blue ink on a light sheet.
    constexpr float blue_ground[3] = {20.f, 62.f, 128.f};
    constexpr float blue_surface[3] = {44.f, 96.f, 164.f};
    constexpr float white[3] = {236.f, 244.f, 255.f};
    constexpr float blue_ink[3] = {26.f, 66.f, 142.f};
    const bool own = sheet.kind != Sheet::Colour;
    const bool dark = own || sheet.luma < 0.5f;
    const float* ink_col = dark ? white : blue_ink;

    std::vector<uint8_t> ink, hidden;
    Glow glow;
    if (opacity > 0 && has_depth) {
        // Fine, crisp lines: a technical pen, not a light tube.
        StrokeStyle st;
        st.radius_outline = std::max(0.42f, 0.62f * k * weight);
        st.radius_crease = std::max(0.32f, 0.4f * k * weight);
        st.ink_outline = 1.f;
        st.ink_crease = 0.8f;
        st.step = std::max(2.f, 6.f * k);
        st.hidden = true;
        st.hidden_radius = std::max(0.3f, 0.36f * k * weight);
        st.hidden_ink = 0.4f;
        st.dash_on = 9.f * k;
        st.dash_off = 7.f * k;
        rasterize(strokes, f, st, ink, &hidden);
        // A hint of bloom on dark sheets only, so white lines do not look cut out.
        if (dark && sheet.kind != Sheet::None) glow = glow_of(ink, w, h, std::max(1, int(std::lround(1.f * k))));
    }

    const float inv_k = 1.f / std::max(k, 1e-3f);
    const float minor = 30.f * k, major = 5.f * minor;
    const float grid_hw = std::max(0.3f, 0.5f * k);
    const float gx0 = w * 0.5f, gy0 = h * 0.5f;
    auto grid_line = [&](float coord, float origin, float spacing) {
        const float q = (coord - origin) / spacing;
        const float d = std::abs(q - std::round(q)) * spacing;
        return std::clamp(grid_hw + 0.5f - d, 0.f, std::min(1.f, 2.f * grid_hw));
    };
    const bool sheet_drawn = sheet.kind != Sheet::None;
    const float uneven_amp = dark ? 1.f : 0.35f;

    parallel_for(h, [&](uint32_t y) {
        float ground[3], surface[3];
        if (own) {
            std::copy(blue_ground, blue_ground + 3, ground);
            std::copy(blue_surface, blue_surface + 3, surface);
        } else {
            const auto s = sheet.at(y, h);
            for (int c = 0; c < 3; ++c) {
                ground[c] = s[c];
                // Dark sheets: surfaces a little lighter in the sheet's own hue.
                // Light sheets: shading is a faint wash of the ink (below).
                surface[c] = dark ? std::min(255.f, s[c] * 1.3f + (white[c] - s[c]) * 0.07f) : s[c];
            }
        }
        for (uint32_t x = 0; x < w; ++x) {
            const size_t i = size_t(y) * w + x;
            uint8_t* p = out.data() + i * 4;
            const float line = ink.empty() ? 0.f : ink[i] * (1.f / 255.f) * opacity;
            const float hid = hidden.empty() ? 0.f : hidden[i] * (1.f / 255.f) * opacity;
            const float gl = glow.v.empty() ? 0.f : std::min(1.f, 1.2f * glow.at(x, y)) * 0.09f * opacity;
            float rgb[3] = {0.f, 0.f, 0.f}, alpha = 0.f;
            const bool geo = has_depth && std::isfinite(f.depth[i]);
            if (sheet_drawn) {
                const float fx = x * inv_k, fy = y * inv_k;
                const float uneven = 1.f + uneven_amp * (0.05f * noise2(0x00B1Eu, fx * 0.004f, fy * 0.004f) +
                                                         0.02f * noise2(0xB1E2u, fx * 0.03f, fy * 0.03f) +
                                                         0.012f * noise2(0xB1E3u, fx * 0.6f, fy * 0.6f));
                // Fine grid: minor lines and every fifth one heavier. It is the
                // sheet, so it shows faintly through the surfaces too.
                const float gm = std::max(grid_line(x + 0.5f, gx0, minor), grid_line(y + 0.5f, gy0, minor));
                const float gM = std::max(grid_line(x + 0.5f, gx0, major), grid_line(y + 0.5f, gy0, major));
                const float gg = std::max(0.07f * gm, 0.17f * gM) * (dark ? 1.f : 0.75f);
                if (geo) {
                    // Surfaces: shaded by the key light, the facing ratio and occlusion.
                    float lit = 0.5f;
                    Vec3 nrm;
                    if (view_normal(f, cam, i, x, y, nrm)) {
                        const float ndl = float(nrm.dot(key));
                        const float facing = float(-nrm.dot(cam.ray(x + 0.5, y + 0.5)));
                        lit = std::clamp(0.62f * (0.5f + 0.5f * ndl) + 0.38f * facing, 0.f, 1.f);
                    }
                    const float o = occl[i];
                    const float gs = 0.35f * gg;
                    if (dark) {
                        const float m = (0.72f + 0.42f * lit) * (1.f - 0.5f * o);
                        for (int c = 0; c < 3; ++c)
                            rgb[c] = (ground[c] + (surface[c] - ground[c]) * m) * uneven * (1.f - gs) + ink_col[c] * gs;
                    } else {
                        const float wash = std::clamp(0.04f + 0.1f * (1.f - lit) + 0.24f * o, 0.f, 0.4f);
                        for (int c = 0; c < 3; ++c)
                            rgb[c] = (ground[c] * uneven * (1.f - wash) + ink_col[c] * wash) * (1.f - gs) + ink_col[c] * gs;
                    }
                } else {
                    for (int c = 0; c < 3; ++c) rgb[c] = ground[c] * uneven * (1.f - gg) + ink_col[c] * gg;
                }
                for (int c = 0; c < 3; ++c) rgb[c] = std::min(rgb[c], 255.f);
                alpha = 1.f;
            }
            // Hidden dashes, glow, then the crisp line, each "over" (premultiplied).
            over(rgb, alpha, ink_col, hid);
            over(rgb, alpha, ink_col, gl);
            over(rgb, alpha, ink_col, line);
            p[3] = to8(255.f * alpha);
            for (int c = 0; c < 3; ++c) p[c] = to8(std::min(rgb[c], 255.f * alpha));
        }
    }, 0, 8);
}

// -------------------------------------------------------------- Backdrop ----

void backdrop(std::vector<uint8_t>& out, uint32_t w, uint32_t h, const rs_look_desc& look, const float* transmit) {
    if (look.backdrop != RS_BACKDROP_SOLID && look.backdrop != RS_BACKDROP_GRADIENT) return;
    if (out.size() < size_t(w) * h * 4 || w == 0 || h == 0) return;
    auto enc = [](float v) {
        if (!(v > 0.f)) return 0.f;
        if (v >= 1.f) return 1.f;
        return v <= 0.0031308f ? 12.92f * v : 1.055f * std::pow(v, 1.f / 2.4f) - 0.055f;
    };
    // sRGB 8-bit -> linear, for the tinted blend.
    static const std::array<float, 256> decode = [] {
        std::array<float, 256> t{};
        for (int i = 0; i < 256; ++i) {
            const float v = float(i) / 255.f;
            t[size_t(i)] = v <= 0.04045f ? v / 12.92f : std::pow((v + 0.055f) / 1.055f, 2.4f);
        }
        return t;
    }();
    const bool gradient = look.backdrop == RS_BACKDROP_GRADIENT;
    float top[3], bottom[3];
    for (int c = 0; c < 3; ++c) {
        top[c] = enc(look.backdrop_color[c]) * 255.f;
        bottom[c] = enc(gradient ? look.backdrop_color2[c] : look.backdrop_color[c]) * 255.f;
    }
    parallel_for(h, [&](uint32_t y) {
        // The gradient runs in sRGB-encoded values (even steps to the eye).
        const float t = h > 1 ? float(y) / float(h - 1) : 0.f;
        float row[3];
        for (int c = 0; c < 3; ++c) row[c] = top[c] + (bottom[c] - top[c]) * t;
        for (uint32_t x = 0; x < w; ++x) {
            uint8_t* p = out.data() + (size_t(y) * w + x) * 4;
            const int a = p[3];
            if (a == 255) continue;
            const int inv = 255 - a;
            // Dither only a gradient: a solid colour stays exactly its encoding.
            const float dither = gradient ? u01(hash2(x * 0x9E3779B1u, y)) - 0.5f : 0.f;
            // Tinted: only where something holds part of the backdrop back
            // (a pixel nothing covers shows the backdrop as it is).
            const float* tr = transmit && a > 0 ? transmit + (size_t(y) * w + x) * 3 : nullptr;
            const float mean = tr ? (tr[0] + tr[1] + tr[2]) * (1.f / 3.f) : 0.f;
            if (tr && mean > 1e-4f && std::isfinite(mean)) {
                const float through = float(inv) / (255.f * mean);
                for (int c = 0; c < 3; ++c) {
                    const int bg = std::clamp(int(std::floor(row[c] + dither + 0.5f)), 0, 255);
                    // Each channel is covered by what it does not let through:
                    // the picture's own colour there, the backdrop in the rest,
                    // in linear light. With a grey transmittance this is the
                    // plain "over"; it never leaves the range of the two.
                    const float share = std::clamp(tr[c] * through, 0.f, 1.f);
                    const float own = decode[size_t(std::min(255, (p[c] * 255 + a / 2) / a))];
                    const float mixed = own * (1.f - share) + decode[size_t(bg)] * share;
                    p[c] = uint8_t(std::clamp(int(enc(mixed) * 255.f + 0.5f), 0, 255));
                }
                p[3] = 255;
                continue;
            }
            for (int c = 0; c < 3; ++c) {
                const int bg = std::clamp(int(std::floor(row[c] + dither + 0.5f)), 0, 255);
                p[c] = uint8_t(std::min(255, p[c] + (bg * inv + 127) / 255));
            }
            p[3] = 255;
        }
    }, 0, 16);
}

// ------------------------------------------------------------ AO overlay ----

bool takes_ao_overlay(rs_mode mode) { return mode == RS_MODE_PHOTO || mode == RS_MODE_MUTED || mode == RS_MODE_TOON; }

void ao_overlay(const SceneSnapshot& scene, const FrameBuffers& f, float distance, float strength,
                std::vector<uint8_t>& out) {
    const uint32_t w = f.width, h = f.height;
    const size_t n = size_t(w) * h;
    if (n == 0 || f.ao.size() != n || f.depth.size() != n || out.size() < n * 4) return;
    distance = distance > 0 && std::isfinite(distance) ? distance : 1.f;
    strength = std::clamp(strength > 0 && std::isfinite(strength) ? strength : 1.f, 0.25f, 4.f);
    const bool has_oid = f.object_id.size() == n, has_normal = f.normal.size() == n * 4;

    // Glass stays clean: its AO is of the pane, not of what is seen through it.
    // So do translucent and glowing surfaces.
    std::unordered_set<uint32_t> glass;
    if (has_oid)
        for (const auto& [id, inst] : scene.instances) {
            bool see_through = false;
            const auto l = scene.layers.find(inst.layer_id);
            if (l != scene.layers.end() && (l->second.glazing || l->second.ghost)) see_through = true;
            const auto m = scene.materials.find(inst.material_id);
            // Glass, translucent paper (shoji, frosted panels), cut-outs and
            // lamps: they are lit from behind or glow, and AO only greys them.
            // A texture can drive transmission or alpha where the scalar says opaque.
            if (m != scene.materials.end() &&
                (m->second.transmission > 0.1f || m->second.alpha < 0.9f || m->second.emission_strength > 0.f ||
                 std::any_of(m->second.textures.begin(), m->second.textures.end(), [](const Texture& t) {
                     return t.slot == RS_TEX_TRANSMISSION || t.slot == RS_TEX_ALPHA;
                 })))
                see_through = true;
            if (see_through) glass.insert(inst.object_index);
        }

    // Per pixel: position (camera space), normal towards the camera, the
    // footprint of one pixel at that depth, and whether it is a surface the
    // overlay shades.
    const CameraRays cam(scene.camera, w, h);
    std::vector<float> pos(n * 3), nrm(n * 3), foot(n), ao(n), tmp(n);
    std::vector<uint8_t> valid(n);
    parallel_for(h, [&](uint32_t y) {
        for (uint32_t x = 0; x < w; ++x) {
            const size_t i = size_t(y) * w + x;
            const float d = f.depth[i];
            bool ok = std::isfinite(d) && d > 0.f;
            if (ok && has_oid) {
                const float id = f.object_id[i];
                // The pass stores ids as floats: the largest ids round up past uint32_t.
                ok = id >= 0.f && !(id < 4294967296.f && glass.count(uint32_t(id)));
            }
            valid[i] = ok;
            const float a = f.ao[i];
            ao[i] = ok && std::isfinite(a) ? std::clamp(a, 0.f, 1.f) : 1.f;
            if (!ok) continue;
            const double px = (x + 0.5 - cam.cx) * cam.inv_scale, py = (y + 0.5 - cam.cy) * cam.inv_scale;
            Vec3 p;
            if (cam.ortho) p = cam.right * px - cam.up * py + cam.forward * double(d);
            else p = cam.ray(x + 0.5, y + 0.5) * double(d);
            pos[i * 3] = float(p.x), pos[i * 3 + 1] = float(p.y), pos[i * 3 + 2] = float(p.z);
            foot[i] = float(cam.ortho ? cam.inv_scale : d * cam.inv_scale);
            Vec3 nv;
            if (!(has_normal && view_normal(f, cam, i, x, y, nv))) nv = cam.ray(x + 0.5, y + 0.5) * -1.0;
            nrm[i * 3] = float(nv.x), nrm[i * 3 + 1] = float(nv.y), nrm[i * 3 + 2] = float(nv.z);
        }
    }, 0, 16);

    auto plane_gap = [&](size_t i, size_t j) {
        const float* a = &pos[i * 3];
        const float* b = &pos[j * 3];
        const float* m = &nrm[i * 3];
        return std::abs(m[0] * (b[0] - a[0]) + m[1] * (b[1] - a[1]) + m[2] * (b[2] - a[2]));
    };
    // Silhouette pixels: the background or a nearer object covers part of
    // them, so their AO is diluted. They are not used as sources and take the
    // value of their own surface.
    std::vector<uint8_t> trusted(n);
    parallel_for(h, [&](uint32_t y) {
        for (uint32_t x = 0; x < w; ++x) {
            const size_t i = size_t(y) * w + x;
            if (!valid[i]) continue;
            bool ok = true;
            const int dx[4] = {-1, 1, 0, 0}, dy[4] = {0, 0, -1, 1};
            for (int q = 0; q < 4 && ok; ++q) {
                const int xx = int(x) + dx[q], yy = int(y) + dy[q];
                if (xx < 0 || yy < 0 || xx >= int(w) || yy >= int(h)) continue;
                const size_t j = size_t(yy) * w + xx;
                if (!std::isfinite(f.depth[j])) ok = false; // background: diluted
                else if (valid[j] && plane_gap(i, j) > 3.f * foot[i] && f.depth[j] < f.depth[i]) ok = false;
                else if (!valid[j] && f.depth[j] < f.depth[i]) ok = false; // behind glass edge
            }
            trusted[i] = ok;
        }
    }, 0, 16);

    // Few samples mean more noise: a wider kernel. The kernel stays inside a
    // fraction of the projected AO distance, so distant contact shading is
    // not smeared into the open.
    const float scale = h / 720.f;
    const float noise = std::clamp(std::sqrt(32.f / float(std::max(1u, f.samples))), 1.f, 2.2f);
    const int rmax = std::clamp(int(std::lround(5.f * scale * noise)), 2, 32);
    std::vector<float> gauss(size_t(rmax + 1) * (rmax + 1));
    for (int r = 1; r <= rmax; ++r) {
        const float s = std::max(1.f, 0.55f * r);
        for (int q = 0; q <= r; ++q) gauss[size_t(r) * (rmax + 1) + q] = std::exp(-0.5f * q * q / (s * s));
    }
    // Each pass carries a confidence: silhouette pixels start almost
    // untrusted, and a pixel filtered only from such pixels stays so, so a
    // row of silhouette pixels cannot pass its diluted AO on.
    std::vector<float> conf(n), conf2(n);
    for (size_t i = 0; i < n; ++i) conf[i] = trusted[i] ? 1.f : 0.02f;
    auto pass = [&](const std::vector<float>& src, const std::vector<float>& csrc, std::vector<float>& dst,
                    std::vector<float>& cdst, bool vertical) {
        parallel_for(h, [&](uint32_t y) {
            for (uint32_t x = 0; x < w; ++x) {
                const size_t i = size_t(y) * w + x;
                if (!valid[i]) {
                    dst[i] = 1.f, cdst[i] = 0.f;
                    continue;
                }
                // Clamp as a float: a huge distance over a tiny footprint does not fit an int.
                const float rf = 0.45f * distance / foot[i];
                const int r = rf >= 1.f ? int(std::min(rf, float(rmax))) : 1; // NaN and <= 0 give 1
                const float* g = &gauss[size_t(r) * (rmax + 1)];
                const float* ni = &nrm[i * 3];
                float sum = 0.f, wsum = 0.f, wall = 0.f;
                const int c = vertical ? int(y) : int(x), len = vertical ? int(h) : int(w);
                const int q0 = std::max(0, c - r), q1 = std::min(len - 1, c + r);
                for (int q = q0; q <= q1; ++q) {
                    const size_t j = vertical ? size_t(q) * w + x : size_t(y) * w + q;
                    if (!valid[j]) continue;
                    const int off = std::abs(q - c);
                    const float tol = foot[i] * (1.f + 0.5f * off);
                    const float gap = plane_gap(i, j) / tol;
                    if (gap > 3.f) continue;
                    const float* nj = &nrm[j * 3];
                    float nd = std::max(0.f, ni[0] * nj[0] + ni[1] * nj[1] + ni[2] * nj[2]);
                    nd *= nd, nd *= nd, nd *= nd; // ^8
                    const float wt = g[off] * std::exp(-gap * gap) * nd;
                    const float we = wt * csrc[j];
                    sum += we * src[j];
                    wsum += we;
                    wall += wt;
                }
                dst[i] = wsum > 1e-9f ? sum / wsum : src[i];
                cdst[i] = wall > 1e-9f ? wsum / wall : csrc[i];
            }
        }, 0, 8);
    };
    pass(ao, conf, tmp, conf2, false);
    pass(tmp, conf2, ao, conf, true);
    // A second round evens out what one separable pass leaves.
    pass(ao, conf, tmp, conf2, false);
    pass(tmp, conf2, ao, conf, true);

    // Multiply, as an AO layer is laid over a picture (display-encoded values).
    parallel_for(h, [&](uint32_t y) {
        for (uint32_t x = 0; x < w; ++x) {
            const size_t i = size_t(y) * w + x;
            if (!valid[i]) continue;
            // Contact shading, not a dirty room: the curve lets the broad, mild
            // occlusion of a whole interior fade and keeps the deep occlusion
            // of contacts and corners; never a black crevice.
            const float occl = 1.f - std::pow(std::clamp(ao[i], 0.f, 1.f), strength);
            const float m = 1.f - 0.75f * occl * std::sqrt(occl);
            if (m >= 0.999f) continue;
            uint8_t* p = out.data() + i * 4;
            for (int c = 0; c < 3; ++c) p[c] = uint8_t(p[c] * m + 0.5f);
        }
    }, 0, 16);
}

} // namespace rs::stylize
