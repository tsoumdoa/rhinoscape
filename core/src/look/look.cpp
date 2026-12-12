// Look pipeline implementation.
//
// AgX view transform: written for rhinoscape (MIT) from published math only.
//  - Structure (inset matrix -> log2 encoding over a fixed EV range around
//    middle grey -> per-channel sigmoid -> outset matrix -> 2.2 power) follows
//    Troy Sobotka's AgX as described publicly and in Benjamin Wrensch,
//    "Minimal AgX Implementation" (iolite-engine.com, 2023).
//  - The inset matrix coefficients are the published AgX inset values quoted
//    in that article. The outset matrix is simply the inverse of the inset.
//  - The sigmoid is our own closed-form construction (see agx_curve): two
//    power-hyperbolic halves meeting at the middle-grey pivot with a shared
//    slope, scaled analytically so the curve passes through (0,0) and (1,1).
//    It does not reproduce Blender's AgX LUT exactly.
//  No code from Blender (GPL) or its OCIO configuration was used.
//
// White balance: CCT -> CIE xy with the Planckian-locus cubic approximation of
// Kang et al. (2002, J. Korean Phys. Soc. 41), then a Bradford von Kries
// adaptation from that white to the 6500 K white of the same locus, so 6500 K
// is exactly the identity.
#include "look.h"

#include "../parallel.h"

#include <algorithm>
#include <cmath>

namespace rs::look {
namespace {

using Mat3d = std::array<double, 9>;

Mat3d mul(const Mat3d& a, const Mat3d& b) {
    Mat3d r{};
    for (int i = 0; i < 3; ++i)
        for (int j = 0; j < 3; ++j)
            r[i * 3 + j] = a[i * 3 + 0] * b[0 * 3 + j] + a[i * 3 + 1] * b[1 * 3 + j] + a[i * 3 + 2] * b[2 * 3 + j];
    return r;
}

Mat3d inverse(const Mat3d& m) {
    const double a = m[0], b = m[1], c = m[2], d = m[3], e = m[4], f = m[5], g = m[6], h = m[7], i = m[8];
    const double A = e * i - f * h, B = -(d * i - f * g), C = d * h - e * g;
    const double det = a * A + b * B + c * C;
    const double s = 1.0 / det;
    return {A * s, -(b * i - c * h) * s, (b * f - c * e) * s,
            B * s, (a * i - c * g) * s, -(a * f - c * d) * s,
            C * s, -(a * h - b * g) * s, (a * e - b * d) * s};
}

std::array<double, 3> apply3(const Mat3d& m, const std::array<double, 3>& v) {
    return {m[0] * v[0] + m[1] * v[1] + m[2] * v[2], m[3] * v[0] + m[4] * v[1] + m[5] * v[2],
            m[6] * v[0] + m[7] * v[1] + m[8] * v[2]};
}

constexpr Mat3d kRec709ToXyz = {0.4124564, 0.3575761, 0.1804375,
                                0.2126729, 0.7151522, 0.0721750,
                                0.0193339, 0.1191920, 0.9503041};
constexpr Mat3d kBradford = {0.8951, 0.2664, -0.1614,
                             -0.7502, 1.7135, 0.0367,
                             0.0389, -0.0685, 1.0296};

// AgX inset (row-major, applied as M * rgb), Rec.709 primaries.
constexpr Mat3d kAgxInset = {0.842479062253094, 0.0784335999999992, 0.0792237451477643,
                             0.0423282422610123, 0.878468636469772, 0.0791661274605434,
                             0.0423756549057051, 0.0784336, 0.879142973793104};

struct AgxConstants {
    Mat3d inset = kAgxInset;
    Mat3d outset = inverse(kAgxInset);
    // Sigmoid parameters in the normalised log domain.
    double pivot_x = (std::log2(0.18) - kAgxMinEv) / (kAgxMaxEv - kAgxMinEv);
    double pivot_y = std::pow(0.18, 1.0 / 2.2); // middle grey lands on 0.18 display-linear
    double slope = 2.4;
    double power = 1.5;
    double scale_lo = 0, scale_hi = 0;
    AgxConstants() {
        // Half-curve y = pivot +/- k * h(slope * dx / k), h(t) = t / (1 + t^p)^(1/p).
        // Requiring the end point (span, rise) gives k = a / ((a / rise)^p - 1)^(1/p)
        // with a = slope * span.
        auto solve = [&](double span, double rise) {
            const double a = slope * span;
            return a / std::pow(std::pow(a / rise, power) - 1.0, 1.0 / power);
        };
        scale_hi = solve(1.0 - pivot_x, 1.0 - pivot_y);
        scale_lo = solve(pivot_x, pivot_y);
    }
};

const AgxConstants& agxc() {
    static const AgxConstants c;
    return c;
}

inline float luminance(float r, float g, float b) { return 0.2126f * r + 0.7152f * g + 0.0722f * b; }

inline uint32_t hash32(uint32_t x) {
    x ^= x >> 16;
    x *= 0x7feb352dU;
    x ^= x >> 15;
    x *= 0x846ca68bU;
    x ^= x >> 16;
    return x;
}

inline uint8_t to_u8(float v) {
    v = std::clamp(v, 0.0f, 1.0f);
    return static_cast<uint8_t>(v * 255.0f + 0.5f);
}

} // namespace

float log_average_luminance(const float* rgba, uint32_t width, uint32_t height, size_t stride_floats) {
    if (!rgba || width == 0 || height == 0) return 0.0f;
    const double pixels = double(width) * height;
    const uint32_t step = std::max<uint32_t>(1, uint32_t(std::sqrt(pixels / 65536.0)));
    double sum = 0;
    uint64_t n = 0;
    for (uint32_t y = step / 2; y < height; y += step) {
        const float* row = rgba + size_t(y) * stride_floats;
        for (uint32_t x = step / 2; x < width; x += step) {
            const float* p = row + size_t(x) * 4;
            if (!(p[3] > 0)) continue;
            float l = luminance(p[0], p[1], p[2]);
            if (!std::isfinite(l)) continue;
            l = std::clamp(l, 1e-6f, 1e6f);
            sum += std::log(double(l));
            ++n;
        }
    }
    return n ? float(std::exp(sum / double(n))) : 0.0f;
}

float exposure_scale(const rs_look_desc& look, float log_avg) {
    float ev = look.exposure_ev;
    if (look.auto_exposure) {
        float meter_ev = log_avg > 0 ? std::log2(kMiddleGrey / log_avg) : kAutoExposureMaxEv;
        ev += std::clamp(meter_ev, kAutoExposureMinEv, kAutoExposureMaxEv);
    }
    return std::exp2(ev);
}

std::array<double, 2> planckian_xy(double t) {
    t = std::clamp(t, 1667.0, 25000.0);
    const double t2 = t * t, t3 = t2 * t;
    double x;
    if (t <= 4000.0)
        x = -0.2661239e9 / t3 - 0.2343589e6 / t2 + 0.8776956e3 / t + 0.179910;
    else
        x = -3.0258469e9 / t3 + 2.1070379e6 / t2 + 0.2226347e3 / t + 0.240390;
    const double x2 = x * x, x3 = x2 * x;
    double y;
    if (t <= 2222.0)
        y = -1.1063814 * x3 - 1.34811020 * x2 + 2.18555832 * x - 0.20219683;
    else if (t <= 4000.0)
        y = -0.9549476 * x3 - 1.37418593 * x2 + 2.09137015 * x - 0.16748867;
    else
        y = 3.0817580 * x3 - 5.87338670 * x2 + 3.75112997 * x - 0.37001483;
    return {x, y};
}

Mat3 white_balance_matrix(float kelvin) {
    auto xyz = [](std::array<double, 2> xy) {
        return std::array<double, 3>{xy[0] / xy[1], 1.0, (1.0 - xy[0] - xy[1]) / xy[1]};
    };
    const auto src = apply3(kBradford, xyz(planckian_xy(kelvin)));
    const auto dst = apply3(kBradford, xyz(planckian_xy(6500.0)));
    const Mat3d diag = {dst[0] / src[0], 0, 0, 0, dst[1] / src[1], 0, 0, 0, dst[2] / src[2]};
    const Mat3d adapt = mul(inverse(kBradford), mul(diag, kBradford));
    const Mat3d m = mul(inverse(kRec709ToXyz), mul(adapt, kRec709ToXyz));
    Mat3 r{};
    for (int i = 0; i < 9; ++i) r[i] = float(m[i]);
    if (std::fabs(double(kelvin) - 6500.0) < 1e-3) r = {1, 0, 0, 0, 1, 0, 0, 0, 1};
    return r;
}

float agx_curve(float xf) {
    const auto& c = agxc();
    const double x = std::clamp(double(xf), 0.0, 1.0);
    auto h = [&](double t) { return t / std::pow(1.0 + std::pow(t, c.power), 1.0 / c.power); };
    double y;
    if (x >= c.pivot_x)
        y = c.pivot_y + c.scale_hi * h(c.slope * (x - c.pivot_x) / c.scale_hi);
    else
        y = c.pivot_y - c.scale_lo * h(c.slope * (c.pivot_x - x) / c.scale_lo);
    return float(std::clamp(y, 0.0, 1.0));
}

namespace {
// The sigmoid sampled into a table; agx() interpolates it (the analytic
// agx_curve stays the reference and is what the tests check).
struct CurveLut {
    static constexpr int N = 4096;
    float v[N + 1];
    CurveLut() {
        for (int i = 0; i <= N; ++i) v[i] = agx_curve(float(i) / N);
    }
    float operator()(float x) const {
        x = std::clamp(x, 0.0f, 1.0f) * N;
        const int i = std::min(int(x), N - 1);
        const float f = x - float(i);
        return v[i] + (v[i + 1] - v[i]) * f;
    }
};
const CurveLut& curve_lut() {
    static const CurveLut lut;
    return lut;
}
} // namespace

std::array<float, 3> agx(const std::array<float, 3>& rgb) {
    const auto& c = agxc();
    const auto& lut = curve_lut();
    const float r = std::max(0.0f, rgb[0]), g = std::max(0.0f, rgb[1]), b = std::max(0.0f, rgb[2]);
    float v[3];
    for (int i = 0; i < 3; ++i) {
        const float ch = float(c.inset[i * 3]) * r + float(c.inset[i * 3 + 1]) * g + float(c.inset[i * 3 + 2]) * b;
        float l = std::log2(std::max(ch, 1e-10f));
        l = std::clamp(l, kAgxMinEv, kAgxMaxEv);
        v[i] = lut((l - kAgxMinEv) * (1.0f / (kAgxMaxEv - kAgxMinEv)));
    }
    std::array<float, 3> out{};
    for (int i = 0; i < 3; ++i) {
        const float o = float(c.outset[i * 3]) * v[0] + float(c.outset[i * 3 + 1]) * v[1] + float(c.outset[i * 3 + 2]) * v[2];
        out[i] = std::pow(std::clamp(o, 0.0f, 1.0f), 2.2f);
    }
    return out;
}

float srgb_encode(float l) {
    if (!(l > 0.0f)) return 0.0f;
    if (l >= 1.0f) return 1.0f;
    return l <= 0.0031308f ? 12.92f * l : 1.055f * std::pow(l, 1.0f / 2.4f) - 0.055f;
}

float contrast_curve(float v, float contrast) {
    v = std::clamp(v, 0.0f, 1.0f);
    if (contrast == 1.0f) return v;
    const float a = std::pow(v, contrast), b = std::pow(1.0f - v, contrast);
    return a + b > 0 ? a / (a + b) : v;
}

void apply(const float* rgba, uint32_t w, uint32_t h, const rs_look_desc& look, uint8_t* out,
           size_t out_stride, uint32_t threads, bool associated) {
    if (!rgba || !out || w == 0 || h == 0) return;
    const float log_avg = look.auto_exposure ? log_average_luminance(rgba, w, h, size_t(w) * 4) : 0.18f;
    const float exposure = exposure_scale(look, log_avg);
    Mat3 m = white_balance_matrix(look.white_balance_k);
    for (auto& e : m) e *= exposure;
    const bool use_agx = look.view == RS_VIEW_AGX;
    const float contrast = look.contrast > 0 ? look.contrast : 1.0f;
    const float sat = std::max(0.0f, look.saturation);
    const float grain = std::clamp(look.grain, 0.0f, 1.0f);
    const float vignette = std::clamp(look.vignette, 0.0f, 1.0f);
    const float aspect = float(w) / float(h);

    parallel_for(h, [&](uint32_t y) {
        const float* src = rgba + size_t(y) * w * 4;
        uint8_t* dst = out + size_t(y) * out_stride;
        const float v = (2.0f * (y + 0.5f) / h - 1.0f);
        for (uint32_t x = 0; x < w; ++x) {
            const float* p = src + size_t(x) * 4;
            float r = std::isfinite(p[0]) ? p[0] : 0.0f;
            float g = std::isfinite(p[1]) ? p[1] : 0.0f;
            float b = std::isfinite(p[2]) ? p[2] : 0.0f;
            float a = std::isfinite(p[3]) ? std::clamp(p[3], 0.0f, 1.0f) : 1.0f;
            // Apply the nonlinear transform to straight colour, then restore coverage.
            if (associated && a > 0 && a < 1) { r /= a; g /= a; b /= a; }
            std::array<float, 3> c = {m[0] * r + m[1] * g + m[2] * b, m[3] * r + m[4] * g + m[5] * b,
                                      m[6] * r + m[7] * g + m[8] * b};
            if (vignette > 0) {
                const float u = (2.0f * (x + 0.5f) / w - 1.0f);
                const float r2 = (u * u * aspect * aspect + v * v) / (aspect * aspect + 1.0f);
                const float f = 1.0f - 0.5f * r2;
                const float k = 1.0f + vignette * (f * f - 1.0f);
                for (auto& ch : c) ch *= k;
            }
            if (use_agx) {
                c = agx(c);
            } else {
                for (auto& ch : c) ch = std::clamp(ch, 0.0f, 1.0f);
            }
            if (sat != 1.0f) {
                const float l = luminance(c[0], c[1], c[2]);
                for (auto& ch : c) ch = std::clamp(l + (ch - l) * sat, 0.0f, 1.0f);
            }
            float n = 0.0f;
            if (grain > 0) n = (float(hash32(x * 0x9E3779B1u ^ hash32(y + 0x632BE5ABu)) >> 8) * (1.0f / 16777216.0f) - 0.5f) * grain * 0.12f;
            for (int i = 0; i < 3; ++i) {
                float e = contrast_curve(srgb_encode(c[i]), contrast);
                if (grain > 0) e += n * (0.25f + e * (1.0f - e) * 3.0f);
                dst[x * 4 + i] = to_u8(e * a); // premultiplied
            }
            dst[x * 4 + 3] = to_u8(a);
        }
    }, threads, 8);
}

} // namespace rs::look
