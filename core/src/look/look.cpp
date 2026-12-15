// Look pipeline implementation. See docs/look.md for the stages and tuning.
//
// AgX view transform: written for rhinoscape (MIT) from the published
// description of the image formation used by Blender's "AgX" view (Blender
// 4.0 and later), so that a render looks the same here as in Blender:
//  - AgX by Troy Sobotka (github.com/sobotka/AgX); the version shipped in
//    Blender by Zijun Eary Zhou, Mark Faderbauer and Sakari Kapanen
//    (github.com/EaryChow/AgX). The sigmoid is Jed Smith's tunable sigmoid.
//  - Formation in Rec.2020: lower guard rail (negative-value offset with
//    luminance compensation) -> inset matrix (primaries rotated and pulled
//    towards white) -> log2 over -10..+6.5 stops around 0.18 -> sigmoid
//    (pivot at middle grey, slope 2.4, toe/shoulder power 1.5) -> power 2.4
//    -> 40% of the pre-formation HSV hue restored -> outset matrix -> Rec.709
//    -> sRGB lower guard rail -> clip. The display encodes that with the
//    sRGB OETF.
//  - Blender applies the formation as a 57^3 3D LUT addressed by a log2
//    encoding (-10..+15 stops around 0.18) of FilmLight E-Gamut, with
//    tetrahedral interpolation of values encoded with a 2.4 power. agx()
//    builds the same LUT from our own formation at first use, so it also
//    reproduces the LUT's interpolation. Against Blender 5.2's OCIO output
//    the mean error is about 1e-4 and 99% of colours are within 1/255
//    (core/tests/agx_blender_reference.py measures it).
//  Only numeric parameters (matrices, primaries, luminance weights, ranges)
//  were taken from the published configuration; no code or LUT data from
//  Blender (GPL) or the AgX repositories is used or shipped.
//
// White balance: CCT -> CIE xy with the Planckian-locus cubic approximation of
// Kang et al. (2002, J. Korean Phys. Soc. 41), then a Bradford von Kries
// adaptation from that white to the 6500 K white of the same locus, so 6500 K
// is exactly the identity.
#include "look.h"

#include "../parallel.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <vector>

namespace rs::look {
namespace {

using Mat3d = std::array<double, 9>;
using Vec3d = std::array<double, 3>;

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

Vec3d apply3(const Mat3d& m, const Vec3d& v) {
    return {m[0] * v[0] + m[1] * v[1] + m[2] * v[2], m[3] * v[0] + m[4] * v[1] + m[5] * v[2],
            m[6] * v[0] + m[7] * v[1] + m[8] * v[2]};
}

constexpr Mat3d kRec709ToXyz = {0.4124564, 0.3575761, 0.1804375,
                                0.2126729, 0.7151522, 0.0721750,
                                0.0193339, 0.1191920, 0.9503041};
constexpr Mat3d kBradford = {0.8951, 0.2664, -0.1614,
                             -0.7502, 1.7135, 0.0367,
                             0.0389, -0.0685, 1.0296};

// ---- AgX constants -------------------------------------------------------

struct Xy {
    double x, y;
};
constexpr Xy kD65{0.3127, 0.3290};
constexpr Xy kRec709Primaries[3] = {{0.64, 0.33}, {0.30, 0.60}, {0.15, 0.06}};
constexpr Xy kRec2020Primaries[3] = {{0.708, 0.292}, {0.170, 0.797}, {0.131, 0.046}};
constexpr Xy kEGamutPrimaries[3] = {{0.8, 0.3177}, {0.18, 0.9}, {0.065, -0.0805}}; // FilmLight E-Gamut, D65

// Inset of the Blender AgX formation, in Rec.2020 (generated from primaries
// rotated by [2.13976149, -1.22827335, -3.05174246] degrees and pulled towards
// white by [0.32965205, 0.28051336, 0.12475368]; published as the "AgX Log"
// matrix of Blender's OCIO configuration).
constexpr Mat3d kAgxInset2020 = {0.856627153315983, 0.0951212405381588, 0.0482516061458583,
                                 0.137318972929847, 0.761241990602591, 0.101439036467562,
                                 0.11189821299995, 0.0767994186031903, 0.811302368396859};
// Outset: inverse of Rec.2020 primaries pulled towards white by these
// amounts, without rotation.
constexpr double kAgxOutsetScale[3] = {0.32317438, 0.28325605, 0.0374326};
// Rec.2020 luminance weights used by the guard rails (CIE 2015 observer, D65).
constexpr Vec3d kGuardLuma = {0.2589235355689848, 0.6104985346066525, 0.13057792982436284};
constexpr double kAgxHueMix = 0.4;       // share of the post-formation hue kept
constexpr int kLutSize = 57;             // as in Blender's AgX_Base_sRGB LUT
constexpr double kLutMinStops = -10.0;   // LUT carrier: log2 E-Gamut, stops around 0.18
constexpr double kLutRangeStops = 25.0;  // -10..+15
constexpr double kAgxSpanStops = 16.5;   // formation: -10..+6.5

Mat3d rgb_to_xyz(const Xy (&p)[3], Xy w) {
    const Mat3d P = {p[0].x / p[0].y, p[1].x / p[1].y, p[2].x / p[2].y,
                     1.0, 1.0, 1.0,
                     (1 - p[0].x - p[0].y) / p[0].y, (1 - p[1].x - p[1].y) / p[1].y, (1 - p[2].x - p[2].y) / p[2].y};
    const Vec3d s = apply3(inverse(P), {w.x / w.y, 1.0, (1 - w.x - w.y) / w.y});
    return {P[0] * s[0], P[1] * s[1], P[2] * s[2],
            P[3] * s[0], P[4] * s[1], P[5] * s[2],
            P[6] * s[0], P[7] * s[1], P[8] * s[2]};
}

struct AgxConstants {
    Mat3d rec709_to_2020, rec2020_to_709, rec709_to_egamut, egamut_to_2020, outset;
    std::array<float, 9> rec709_to_egamut_f{};
    // Sigmoid parameters in the normalised log domain.
    double pivot_x = -kLutMinStops / kAgxSpanStops;
    double pivot_y = std::pow(0.18, 1.0 / 2.4); // middle grey lands on 0.18 display-linear
    double slope = 2.4;
    double power = 1.5;
    double scale_lo = 0, scale_hi = 0;
    AgxConstants() {
        const Mat3d m709 = rgb_to_xyz(kRec709Primaries, kD65);
        const Mat3d m2020 = rgb_to_xyz(kRec2020Primaries, kD65);
        const Mat3d meg = rgb_to_xyz(kEGamutPrimaries, kD65);
        rec709_to_2020 = mul(inverse(m2020), m709);
        rec2020_to_709 = inverse(rec709_to_2020);
        rec709_to_egamut = mul(inverse(meg), m709);
        egamut_to_2020 = mul(inverse(m2020), meg);
        for (int i = 0; i < 9; ++i) rec709_to_egamut_f[i] = float(rec709_to_egamut[i]);
        Xy pulled[3];
        for (int i = 0; i < 3; ++i)
            pulled[i] = {kD65.x + (kRec2020Primaries[i].x - kD65.x) * (1 - kAgxOutsetScale[i]),
                         kD65.y + (kRec2020Primaries[i].y - kD65.y) * (1 - kAgxOutsetScale[i])};
        outset = inverse(mul(inverse(m2020), rgb_to_xyz(pulled, kD65)));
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

inline double max3(const Vec3d& v) { return std::max({v[0], v[1], v[2]}); }
inline double min3(const Vec3d& v) { return std::min({v[0], v[1], v[2]}); }
inline double dot3(const Vec3d& a, const Vec3d& b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }

// Lower guard rail: offsets negative values away and scales the result so its
// luminance (with the luminance of the opponent colour) is not raised.
// `luma` gives the luminance of a colour in the working primaries; `soften`
// (sRGB variant) eases the opponent compensation in for very dark colours.
template <class Luma>
Vec3d guard_low(const Vec3d& c, Luma luma, bool soften) {
    const double off = std::max(-min3(c), 0.0);
    if (off <= 0) return c; // nothing negative: unchanged
    auto target = [&](const Vec3d& v) {
        const Vec3d inv = {max3(v) - v[0], max3(v) - v[1], max3(v) - v[2]};
        const double y = luma(v);
        const double opp = max3(inv) - luma(inv) + y;
        if (!soften) return opp;
        const double t = y > 0 ? std::clamp(std::pow(y, 0.08), 0.0, 1.0) : 0.0;
        return opp + (y - opp) * t;
    };
    const double y_ref = target(c);
    const Vec3d o = {c[0] + off, c[1] + off, c[2] + off};
    const double y_new = target(o);
    const double k = y_new > y_ref ? y_ref / std::max(y_new, 1e-100) : 1.0;
    return {o[0] * k, o[1] * k, o[2] * k};
}

double hsv_hue(const Vec3d& c) {
    const double mx = max3(c), mn = min3(c), d = mx - mn;
    if (!(d > 0)) return 0.0;
    double h;
    if (c[0] == mx)
        h = (c[1] - c[2]) / d;
    else if (c[1] == mx)
        h = 2.0 + (c[2] - c[0]) / d;
    else
        h = 4.0 + (c[0] - c[1]) / d;
    h /= 6.0;
    return h - std::floor(h);
}

Vec3d with_hue(const Vec3d& c, double hue) {
    const double v = max3(c), mn = min3(c);
    if (!(v > 0) || !(v > mn)) return c;
    const double s = (v - mn) / v;
    const double h6 = (hue - std::floor(hue)) * 6.0;
    const int i = std::min(int(h6), 5);
    const double f = h6 - i;
    const double p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));
    switch (i) {
    case 0: return {v, t, p};
    case 1: return {q, v, p};
    case 2: return {p, v, t};
    case 3: return {p, q, v};
    case 4: return {t, p, v};
    default: return {v, p, q};
    }
}

double sigmoid(double x) {
    const auto& c = agxc();
    x = std::clamp(x, 0.0, 1.0);
    auto h = [&](double t) { return t / std::pow(1.0 + std::pow(t, c.power), 1.0 / c.power); };
    double y;
    if (x >= c.pivot_x)
        y = c.pivot_y + c.scale_hi * h(c.slope * (x - c.pivot_x) / c.scale_hi);
    else
        y = c.pivot_y - c.scale_lo * h(c.slope * (c.pivot_x - x) / c.scale_lo);
    return std::clamp(y, 0.0, 1.0);
}

// The formation from scene-linear Rec.2020 to display-linear Rec.709, 0..1.
Vec3d formation_rec2020(Vec3d c) {
    const auto& k = agxc();
    c = guard_low(c, [](const Vec3d& v) { return dot3(v, kGuardLuma); }, false);
    c = apply3(kAgxInset2020, c);
    const double hue_before = hsv_hue(c);
    for (auto& ch : c) {
        const double l = ch > 0 ? (std::log2(ch / 0.18) - kLutMinStops) / kAgxSpanStops : 0.0;
        ch = std::pow(sigmoid(l), 2.4);
    }
    double hue_after = hsv_hue(c);
    // Shortest way round the hue circle, then move 40% of the way to the new hue.
    if (hue_after - hue_before > 0.5) hue_after -= 1.0;
    else if (hue_after - hue_before < -0.5) hue_after += 1.0;
    c = with_hue(c, hue_before + kAgxHueMix * (hue_after - hue_before));
    c = apply3(k.rec2020_to_709, apply3(k.outset, c));
    c = guard_low(c, [&](const Vec3d& v) { return dot3(apply3(k.rec709_to_2020, v), kGuardLuma); }, true);
    for (auto& ch : c) ch = std::clamp(ch, 0.0, 1.0);
    return c;
}

// The formation sampled like Blender's OCIO config: nodes over log2 E-Gamut,
// values encoded with a 2.4 power. Index (r * N + g) * N + b.
struct AgxLut {
    static constexpr int N = kLutSize;
    std::vector<float> v; // N^3 * 3
    AgxLut() : v(size_t(N) * N * N * 3) {
        const auto& k = agxc();
        parallel_for(uint32_t(N), [&](uint32_t r) {
            for (int g = 0; g < N; ++g)
                for (int b = 0; b < N; ++b) {
                    Vec3d e;
                    const int idx[3] = {int(r), g, b};
                    for (int i = 0; i < 3; ++i)
                        e[i] = 0.18 * std::exp2(double(idx[i]) / (N - 1) * kLutRangeStops + kLutMinStops);
                    const Vec3d o = formation_rec2020(apply3(k.egamut_to_2020, e));
                    float* dst = &v[((size_t(r) * N + g) * N + b) * 3];
                    for (int i = 0; i < 3; ++i) dst[i] = float(std::pow(o[i], 1.0 / 2.4));
                }
        });
    }
    const float* at(int r, int g, int b) const { return &v[((size_t(r) * N + g) * N + b) * 3]; }
};

const AgxLut& agx_lut() {
    static const AgxLut lut;
    return lut;
}

inline float fast_log2f(float x) {
    // Exact to ~4e-8 for positive finite normal floats: decompose x = 2^e * m
    // with m in [sqrt(0.5), sqrt(2)], then evaluate the rapid-converging
    // atanh series log2(m) = (2/ln2) * t * (1 + t^2/3 + t^4/5 + t^6/7).
    uint32_t bits;
    std::memcpy(&bits, &x, sizeof bits);
    int e = int((bits >> 23) & 0xFFu) - 127;
    bits = (bits & 0x007FFFFFu) | 0x3F800000u; // m in [1, 2)
    float m;
    std::memcpy(&m, &bits, sizeof m);
    if (m >= 1.41421356237f) {
        m *= 0.5f;
        ++e;
    }
    const float t = (m - 1.0f) / (m + 1.0f);
    const float t2 = t * t;
    constexpr float kTwoOverLn2 = 2.88539008178f;
    const float poly = 1.0f + t2 * (0.333333333f + t2 * (0.2f + t2 * 0.142857143f));
    return float(e) + (kTwoOverLn2 * t) * poly;
}

// Precomputed 1D curves for fast per-pixel tone/OETF evaluation (< 1e-6 error).
struct TransferLuts {
    static constexpr int kPowSize = 4096;
    static constexpr int kSrgbSize = 4096;
    static constexpr int kAgxToeSize = 256;
    // Encoded value whose 2.4 power is the sRGB toe break 0.0031308: at this v
    // 12.92 * v^2.4 and 1.055 * v - 0.055 meet, so the two branches are continuous.
    static constexpr float kAgxToeMax = 0.0904738456f; // 0.0031308^(1/2.4)
    float pow24[kPowSize + 1]{};
    float srgb_sqrt[kSrgbSize + 1]{}; // srgb_encode(x^2) for x = sqrt(l) in [0, 1]
    float agx_toe[kAgxToeSize + 1]{}; // 12.92 * v^2.4 for v in [0, kAgxToeMax]

    TransferLuts() {
        for (int i = 0; i <= kPowSize; ++i)
            pow24[i] = float(std::pow(double(i) / kPowSize, 2.4));
        for (int i = 0; i <= kSrgbSize; ++i) {
            const double x = double(i) / kSrgbSize;
            const double l = x * x;
            srgb_sqrt[i] = float(l <= 0.0031308 ? 12.92 * l : 1.055 * std::pow(l, 1.0 / 2.4) - 0.055);
        }
        for (int i = 0; i <= kAgxToeSize; ++i) {
            const double v = (double(i) / kAgxToeSize) * double(kAgxToeMax);
            agx_toe[i] = float(12.92 * std::pow(v, 2.4));
        }
    }
};

const TransferLuts& transfer_luts() {
    static const TransferLuts luts;
    return luts;
}

inline float pow24_fast(float v, const TransferLuts& luts) {
    if (!(v > 0.0f)) return 0.0f;
    if (v >= 1.0f) return 1.0f;
    const float pos = v * float(TransferLuts::kPowSize);
    const int i = int(pos);
    const float f = pos - float(i);
    return luts.pow24[i] + (luts.pow24[i + 1] - luts.pow24[i]) * f;
}

inline float srgb_encode_fast(float l, const TransferLuts& luts) {
    if (!(l > 0.0f)) return 0.0f;
    if (l >= 1.0f) return 1.0f;
    if (l <= 0.0031308f) return 12.92f * l;
    const float pos = std::sqrt(l) * float(TransferLuts::kSrgbSize);
    const int i = std::min(int(pos), TransferLuts::kSrgbSize - 1);
    const float f = pos - float(i);
    return luts.srgb_sqrt[i] + (luts.srgb_sqrt[i + 1] - luts.srgb_sqrt[i]) * f;
}

// Fused srgb_encode(pow(clamp(v, 0, 1), 2.4)): above the sRGB linear toe the
// 2.4 and 1/2.4 powers cancel algebraically to 1.055 * v - 0.055.
inline float agx_v_to_srgb(float v, const TransferLuts& luts) {
    if (!(v > 0.0f)) return 0.0f;
    if (v >= 1.0f) return 1.0f;
    if (v > TransferLuts::kAgxToeMax) return 1.055f * v - 0.055f;
    const float pos = v * (float(TransferLuts::kAgxToeSize) / TransferLuts::kAgxToeMax);
    const int i = std::min(int(pos), TransferLuts::kAgxToeSize - 1);
    const float f = pos - float(i);
    return luts.agx_toe[i] + (luts.agx_toe[i + 1] - luts.agx_toe[i]) * f;
}

// Tetrahedral lookup in the AgX 3D LUT. Writes raw 2.4-encoded values `v` in [0, 1].
inline void agx_lut_sample(const float m[9], const AgxLut& lut, float r, float g, float b, float out[3]) {
    constexpr int N = AgxLut::N;
    constexpr float kMinE = 0.18f / 1024.0f;   // 0.18 * 2^-10
    constexpr float kMaxE = 0.18f * 32768.0f;  // 0.18 * 2^+15
    constexpr float kLogScale = float(N - 1) / float(kLutRangeStops);
    // enc = (log2(e / 0.18) - kLutMinStops) * kLogScale = log2(e) * kLogScale + kLogBias.
    constexpr double kLog2Of018 = -2.473931188332412; // log2(0.18)
    constexpr float kLogBias = float((-kLog2Of018 - kLutMinStops) * double(kLogScale));
    float f[3];
    int i0[3];
    const float e0 = m[0] * r + m[1] * g + m[2] * b;
    const float e1 = m[3] * r + m[4] * g + m[5] * b;
    const float e2 = m[6] * r + m[7] * g + m[8] * b;
    const float es[3] = {e0, e1, e2};
    for (int i = 0; i < 3; ++i) {
        const float e = es[i];
        if (!(e > kMinE)) {
            i0[i] = 0;
            f[i] = 0.0f;
        } else if (e >= kMaxE) {
            i0[i] = N - 2;
            f[i] = 1.0f;
        } else {
            const float enc = std::clamp(fast_log2f(e) * kLogScale + kLogBias, 0.0f, float(N - 1));
            const int idx = std::min(int(enc), N - 2);
            i0[i] = idx;
            f[i] = enc - float(idx);
        }
    }
    const int R = i0[0], G = i0[1], B = i0[2];
    const float fr = f[0], fg = f[1], fb = f[2];
    const float* c000 = lut.at(R, G, B);
    const float* c111 = lut.at(R + 1, G + 1, B + 1);
    const float *ca, *cb;
    float w0, wa, wb, w1;
    if (fr > fg) {
        if (fg > fb) {
            ca = lut.at(R + 1, G, B), cb = lut.at(R + 1, G + 1, B);
            w0 = 1 - fr, wa = fr - fg, wb = fg - fb, w1 = fb;
        } else if (fr > fb) {
            ca = lut.at(R + 1, G, B), cb = lut.at(R + 1, G, B + 1);
            w0 = 1 - fr, wa = fr - fb, wb = fb - fg, w1 = fg;
        } else {
            ca = lut.at(R, G, B + 1), cb = lut.at(R + 1, G, B + 1);
            w0 = 1 - fb, wa = fb - fr, wb = fr - fg, w1 = fg;
        }
    } else {
        if (fb > fg) {
            ca = lut.at(R, G, B + 1), cb = lut.at(R, G + 1, B + 1);
            w0 = 1 - fb, wa = fb - fg, wb = fg - fr, w1 = fr;
        } else if (fb > fr) {
            ca = lut.at(R, G + 1, B), cb = lut.at(R, G + 1, B + 1);
            w0 = 1 - fg, wa = fg - fb, wb = fb - fr, w1 = fr;
        } else {
            ca = lut.at(R, G + 1, B), cb = lut.at(R + 1, G + 1, B);
            w0 = 1 - fg, wa = fg - fr, wb = fr - fb, w1 = fb;
        }
    }
    for (int i = 0; i < 3; ++i)
        out[i] = w0 * c000[i] + wa * ca[i] + wb * cb[i] + w1 * c111[i];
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

// Straight (un-associated) finite colour and alpha of pixel i.
inline float straight(const float* p, bool associated, float c[3]) {
    float a = std::isfinite(p[3]) ? std::clamp(p[3], 0.0f, 1.0f) : 1.0f;
    for (int k = 0; k < 3; ++k) c[k] = std::isfinite(p[k]) ? p[k] : 0.0f;
    if (associated && a > 0 && a < 1)
        for (int k = 0; k < 3; ++k) c[k] /= a;
    return a;
}

// ---- glare ---------------------------------------------------------------

// Sum of three Gaussians, sigma as a fraction of the frame diagonal, so the
// glare looks the same at preview and full resolution.
constexpr float kGlareSigma[3] = {0.004f, 0.016f, 0.06f};
constexpr float kGlareWeight[3] = {0.55f, 0.3f, 0.15f};
constexpr float kGlareGain = 0.6f;  // share of the over-threshold light spread at glare = 1
constexpr uint32_t kGlareGrid = 384; // glare is computed on a grid this wide at most

struct GlareGrid {
    uint32_t w = 0, h = 0, s = 1;
    std::vector<float> rgb;
    void sample(float px, float py, float out[3]) const {
        const float gx = std::clamp((px + 0.5f) / float(s) - 0.5f, 0.0f, float(w - 1));
        const float gy = std::clamp((py + 0.5f) / float(s) - 0.5f, 0.0f, float(h - 1));
        const uint32_t x0 = uint32_t(gx), y0 = uint32_t(gy);
        const uint32_t x1 = std::min(x0 + 1, w - 1), y1 = std::min(y0 + 1, h - 1);
        const float fx = gx - float(x0), fy = gy - float(y0);
        const float* a = &rgb[(size_t(y0) * w + x0) * 3];
        const float* b = &rgb[(size_t(y0) * w + x1) * 3];
        const float* c = &rgb[(size_t(y1) * w + x0) * 3];
        const float* d = &rgb[(size_t(y1) * w + x1) * 3];
        for (int k = 0; k < 3; ++k)
            out[k] = (a[k] * (1 - fx) + b[k] * fx) * (1 - fy) + (c[k] * (1 - fx) + d[k] * fx) * fy;
    }
};

void blur_axis(const std::vector<float>& src, std::vector<float>& dst, uint32_t w, uint32_t h, bool vertical,
               const std::vector<float>& kernel, uint32_t threads) {
    const int r = int(kernel.size() / 2);
    const uint32_t lines = vertical ? w : h, len = vertical ? h : w;
    parallel_for(lines, [&](uint32_t line) {
        for (uint32_t i = 0; i < len; ++i) {
            float acc[3] = {0, 0, 0};
            const int lo = std::max(0, int(i) - r), hi = std::min(int(len) - 1, int(i) + r);
            for (int j = lo; j <= hi; ++j) {
                const float wgt = kernel[size_t(j - int(i) + r)];
                const size_t at = vertical ? (size_t(j) * w + line) : (size_t(line) * w + j);
                for (int k = 0; k < 3; ++k) acc[k] += wgt * src[at * 3 + k];
            }
            const size_t at = vertical ? (size_t(i) * w + line) : (size_t(line) * w + i);
            for (int k = 0; k < 3; ++k) dst[at * 3 + k] = acc[k];
        }
    }, threads, 4);
}

// One pass over a subsampled frame. With a depth pass, a background pixel (no
// geometry: sky, backdrop, the world's ground) counts 1/kMeterGeometryWeight
// as much as a pixel of the model.
Metering meter(const float* rgba, const float* depth, uint32_t width, uint32_t height, size_t stride_floats) {
    Metering m;
    if (!rgba || width == 0 || height == 0) return m;
    const double pixels = double(width) * height;
    const uint32_t step = std::max<uint32_t>(1, uint32_t(std::sqrt(pixels / 65536.0)));
    // Quarter-stop bins retain exact log sums, including for a uniform frame.
    struct Bin { double sum = 0; uint64_t count = 0; };
    std::array<Bin, 160> bins{};
    uint64_t n = 0;
    for (uint32_t y = step / 2; y < height; y += step) {
        const float* row = rgba + size_t(y) * stride_floats;
        const float* drow = depth ? depth + size_t(y) * width : nullptr;
        for (uint32_t x = step / 2; x < width; x += step) {
            const float* p = row + size_t(x) * 4;
            if (!(p[3] > 0)) continue;
            float l = luminance(p[0], p[1], p[2]);
            if (!std::isfinite(l) || l <= 0) continue;
            const uint64_t weight = drow && std::isfinite(drow[x]) ? kMeterGeometryWeight : 1;
            const double ev = std::log2(double(std::clamp(l, 1e-6f, 1e6f)));
            auto& bin = bins[size_t((ev + 20) * 4)];
            bin.sum += ev * double(weight);
            bin.count += weight;
            n += weight;
        }
    }
    if (!n) return m;
    // Trim deep shadows and bright windows before averaging the room in EV.
    const uint64_t first = n / 20, last = n - n / 5;
    const uint64_t high = n - 1 - (n - 1) / 20; // rank of the highlight percentile
    double sum = 0;
    uint64_t start = 0;
    for (const auto& bin : bins) {
        const uint64_t end = start + bin.count;
        const auto lo = std::max(start, first), hi = std::min(end, last);
        if (hi > lo) sum += bin.sum * double(hi - lo) / double(bin.count);
        if (high >= start && high < end) m.highlight = float(std::exp2(bin.sum / double(bin.count)));
        start = end;
    }
    m.average = float(std::exp2(sum / double(last - first)));
    return m;
}

} // namespace

float log_average_luminance(const float* rgba, uint32_t width, uint32_t height, size_t stride_floats) {
    return meter(rgba, nullptr, width, height, stride_floats).average;
}

Metering meter_frame(const float* rgba, const float* depth, uint32_t width, uint32_t height) {
    return meter(rgba, depth, width, height, size_t(width) * 4);
}

float ToneContrast::gain(float lum) const {
    if (!active || !(lum > kMinLum)) return 1.0f;
    const float pos = std::clamp((fast_log2f(lum) - kLog2MiddleGrey - kMinStops) * kStepsPerStop, 0.0f, float(kSize - 1));
    const int i = std::min(int(pos), kSize - 2);
    const float f = pos - float(i);
    return table[size_t(i)] + (table[size_t(i) + 1] - table[size_t(i)]) * f;
}

ToneContrast tone_contrast(float contrast) {
    ToneContrast t;
    if (!(contrast > 0) || !std::isfinite(contrast) || contrast == 1.0f) return t;
    const float hi = std::max(0.1f, 1.0f + kContrastHighlights * (contrast - 1.0f));
    const float lo = std::max(0.1f, 1.0f + kContrastShadows * (contrast - 1.0f));
    for (int i = 0; i < ToneContrast::kSize; ++i) {
        const float s = ToneContrast::kMinStops + float(i) / ToneContrast::kStepsPerStop; // stops from middle grey
        const float blend = 1.0f / (1.0f + std::exp(-s / kContrastBlendStops));
        t.table[size_t(i)] = std::exp2(s * (lo + (hi - lo) * blend) - s);
    }
    t.active = true;
    return t;
}

float exposure_scale(const rs_look_desc& look, float log_avg) {
    return exposure_scale(look, Metering{log_avg, 0.0f});
}

float exposure_scale(const rs_look_desc& look, const Metering& m) {
    float ev = look.exposure_ev;
    if (look.auto_exposure) {
        float meter_ev = m.average > 0 ? std::log2(kMiddleGrey / m.average) : kAutoExposureMaxEv;
        // A frame whose highlights would stay dull (a pale model, a white
        // room, an overcast day) is exposed up until they reach kAnchorWhite.
        if (m.average > 0 && m.highlight > 0) meter_ev = std::max(meter_ev, std::log2(kAnchorWhite / m.highlight));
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

float agx_curve(float x) { return float(sigmoid(double(x))); }

std::array<float, 3> agx_formation(const std::array<float, 3>& rgb) {
    const auto& k = agxc();
    Vec3d c = {std::isfinite(rgb[0]) ? rgb[0] : 0.0, std::isfinite(rgb[1]) ? rgb[1] : 0.0,
               std::isfinite(rgb[2]) ? rgb[2] : 0.0};
    const Vec3d o = formation_rec2020(apply3(k.rec709_to_2020, c));
    return {float(o[0]), float(o[1]), float(o[2])};
}

std::array<float, 3> agx(const std::array<float, 3>& rgb) {
    const auto& k = agxc();
    const auto& lut = agx_lut();
    const auto& tl = transfer_luts();
    float v[3];
    agx_lut_sample(k.rec709_to_egamut_f.data(), lut, rgb[0], rgb[1], rgb[2], v);
    return {pow24_fast(v[0], tl), pow24_fast(v[1], tl), pow24_fast(v[2], tl)};
}

float srgb_encode(float l) {
    if (!(l > 0.0f)) return 0.0f;
    if (l >= 1.0f) return 1.0f;
    return l <= 0.0031308f ? 12.92f * l : 1.055f * std::pow(l, 1.0f / 2.4f) - 0.055f;
}

float Haze::factor(float d) const {
    if (!active) return 0.0f;
    if (!std::isfinite(d)) return strength;
    return strength * (1.0f - std::exp(-std::max(0.0f, d - near) / length));
}

Haze resolve_haze(const rs_look_desc& look, const float* rgba, const float* depth, uint32_t w, uint32_t h,
                  bool associated, float log_avg) {
    Haze hz;
    const float strength = std::isfinite(look.haze) ? std::clamp(look.haze, 0.0f, 1.0f) : 0.0f;
    if (!rgba || !depth || w == 0 || h == 0 || !(strength > 0)) return hz;

    // Subsample like the exposure meter: geometry depths and the visible sky.
    const uint32_t step = std::max<uint32_t>(1, uint32_t(std::sqrt(double(w) * h / 65536.0)));
    std::vector<float> geo;
    std::vector<std::array<float, 3>> sky;
    uint64_t samples = 0;
    for (uint32_t y = step / 2; y < h; y += step)
        for (uint32_t x = step / 2; x < w; x += step) {
            const size_t i = size_t(y) * w + x;
            float c[3];
            const float a = straight(rgba + i * 4, associated, c);
            if (!(a > 0)) continue;
            ++samples;
            const float d = depth[i];
            if (std::isfinite(d)) {
                if (d >= 0) geo.push_back(d);
            } else if (c[0] >= 0 && c[1] >= 0 && c[2] >= 0) {
                sky.push_back({c[0], c[1], c[2]});
            }
        }
    if (geo.empty()) return hz; // nothing to put haze in front of

    if (std::isfinite(look.haze_distance) && look.haze_distance > 0) {
        hz.near = 0;
        hz.length = look.haze_distance;
    } else {
        // Auto: clear in front of the nearest geometry, three quarters of the
        // horizon's haze at the far end of the scene, whatever the model's scale.
        auto pct = [&](double q) {
            const size_t k = std::min(geo.size() - 1, size_t(q * double(geo.size() - 1) + 0.5));
            std::nth_element(geo.begin(), geo.begin() + std::ptrdiff_t(k), geo.end());
            return geo[k];
        };
        const float far_d = pct(0.95), near_d = pct(0.05);
        hz.near = near_d;
        // Depth is in metres. A short room should not have as much aerial
        // perspective as a city block just because both fill the viewport.
        hz.length = std::max({far_d - near_d, 0.05f * far_d, 30.0f}) / std::log(4.0f);
    }

    // Colour: the visible sky (bright outliers such as the sun disk capped),
    // else the metered scene brightness; a non-black haze_color sets the tint.
    std::array<float, 3> sky_mean{0, 0, 0};
    const bool have_sky = sky.size() >= std::max<uint64_t>(16, samples / 500);
    if (have_sky) {
        double log_sum = 0;
        for (auto& c : sky) log_sum += std::log(std::clamp(double(luminance(c[0], c[1], c[2])), 1e-6, 1e6));
        const double cap = 4.0 * std::exp(log_sum / double(sky.size()));
        double acc[3] = {0, 0, 0};
        for (auto& c : sky) {
            const double l = luminance(c[0], c[1], c[2]);
            const double s = l > cap ? cap / l : 1.0;
            for (int k = 0; k < 3; ++k) acc[k] += c[k] * s;
        }
        for (int k = 0; k < 3; ++k) sky_mean[k] = float(acc[k] / double(sky.size()));
    }
    const float sky_lum = luminance(sky_mean[0], sky_mean[1], sky_mean[2]);
    // In a dim room, even the median window pixel can be thousands of
    // times brighter than the walls. Bound scattered light in exposure space.
    const float meter = log_avg > 0 ? log_avg : kMiddleGrey;
    const float ref = have_sky && sky_lum > 0 ? std::min(sky_lum, 8.0f * meter) : 2.0f * meter;
    const float tint[3] = {std::isfinite(look.haze_color[0]) ? std::max(0.0f, look.haze_color[0]) : 0.0f,
                           std::isfinite(look.haze_color[1]) ? std::max(0.0f, look.haze_color[1]) : 0.0f,
                           std::isfinite(look.haze_color[2]) ? std::max(0.0f, look.haze_color[2]) : 0.0f};
    const float tint_lum = luminance(tint[0], tint[1], tint[2]);
    if (tint_lum > 1e-6f)
        for (int k = 0; k < 3; ++k) hz.color[k] = tint[k] * (ref / tint_lum);
    else if (have_sky && sky_lum > 0)
        for (int k = 0; k < 3; ++k) hz.color[k] = sky_mean[k] * (ref / sky_lum);
    else
        hz.color = {ref, ref, ref};
    hz.strength = strength;
    hz.active = true;
    return hz;
}

void apply(const float* rgba, uint32_t w, uint32_t h, const rs_look_desc& look, uint8_t* out,
           size_t out_stride, uint32_t threads, bool associated, const float* depth) {
    if (!rgba || !out || w == 0 || h == 0) return;
    const float haze_in = std::isfinite(look.haze) ? look.haze : 0.0f;
    const bool want_haze = depth && haze_in > 0;
    const Metering metering = (look.auto_exposure || want_haze) ? meter_frame(rgba, depth, w, h) : Metering{0.18f, 0.0f};
    const float log_avg = metering.average;
    const float exposure = exposure_scale(look, metering);
    Mat3 m = white_balance_matrix(look.white_balance_k);
    for (auto& e : m) e *= exposure;
    const Haze haze = resolve_haze(look, rgba, depth, w, h, associated, log_avg);
    const bool use_agx = look.view == RS_VIEW_AGX;
    const ToneContrast tone = tone_contrast(look.contrast);
    const float sat = std::max(0.0f, look.saturation);
    const float grain = std::clamp(look.grain, 0.0f, 1.0f);
    const float vignette = std::clamp(look.vignette, 0.0f, 1.0f);
    const float glare = std::isfinite(look.glare) ? std::clamp(look.glare, 0.0f, 1.0f) : 0.0f;
    const float aspect = float(w) / float(h);
    const AgxConstants& agx_const = agxc();
    const AgxLut* agx_table = use_agx ? &agx_lut() : nullptr; // build once, in parallel, before the pixel loop
    const TransferLuts& tl = transfer_luts();

    // Fast path: default AgX with no haze, glare, vignette, grain, saturation or contrast edits.
    // Combine exposure*WB with Rec.709->E-Gamut into a single 3x3 matrix and cancel pow(2.4)/pow(1/2.4).
    if (use_agx && !haze.active && glare == 0.0f && vignette == 0.0f && grain == 0.0f && sat == 1.0f &&
        !tone.active) {
        const auto& eg = agx_const.rec709_to_egamut_f;
        float me[9];
        for (int i = 0; i < 3; ++i)
            for (int j = 0; j < 3; ++j)
                me[i * 3 + j] = eg[i * 3 + 0] * m[0 * 3 + j] + eg[i * 3 + 1] * m[1 * 3 + j] +
                                eg[i * 3 + 2] * m[2 * 3 + j];
        parallel_for(h, [&](uint32_t y) {
            const float* src_row = rgba + size_t(y) * w * 4;
            uint8_t* dst = out + size_t(y) * out_stride;
            for (uint32_t x = 0; x < w; ++x) {
                const float* p = src_row + size_t(x) * 4;
                float a = std::isfinite(p[3]) ? std::clamp(p[3], 0.0f, 1.0f) : 1.0f;
                float r = std::isfinite(p[0]) ? p[0] : 0.0f;
                float g = std::isfinite(p[1]) ? p[1] : 0.0f;
                float b = std::isfinite(p[2]) ? p[2] : 0.0f;
                if (associated && a > 0.0f && a < 1.0f) {
                    const float inv_a = 1.0f / a;
                    r *= inv_a;
                    g *= inv_a;
                    b *= inv_a;
                }
                float v[3];
                agx_lut_sample(me, *agx_table, r, g, b, v);
                if (a >= 1.0f) {
                    dst[x * 4 + 0] = to_u8(agx_v_to_srgb(v[0], tl));
                    dst[x * 4 + 1] = to_u8(agx_v_to_srgb(v[1], tl));
                    dst[x * 4 + 2] = to_u8(agx_v_to_srgb(v[2], tl));
                    dst[x * 4 + 3] = 255;
                } else {
                    dst[x * 4 + 0] = to_u8(agx_v_to_srgb(v[0], tl) * a);
                    dst[x * 4 + 1] = to_u8(agx_v_to_srgb(v[1], tl) * a);
                    dst[x * 4 + 2] = to_u8(agx_v_to_srgb(v[2], tl) * a);
                    dst[x * 4 + 3] = to_u8(a);
                }
            }
        }, threads, 16);
        return;
    }

    // Exposed, white-balanced, hazed straight colour of pixel i; returns alpha.
    auto shade = [&](size_t i, float c[3]) {
        const float a = straight(rgba + i * 4, associated, c);
        if (haze.active) {
            const float f = haze.factor(depth[i]);
            for (int k = 0; k < 3; ++k) c[k] += (haze.color[k] - c[k]) * f;
        }
        const float r = c[0], g = c[1], b = c[2];
        c[0] = m[0] * r + m[1] * g + m[2] * b;
        c[1] = m[3] * r + m[4] * g + m[5] * b;
        c[2] = m[6] * r + m[7] * g + m[8] * b;
        return a;
    };

    GlareGrid grid;
    if (glare > 0) {
        grid.s = std::max<uint32_t>(1, (std::max(w, h) + kGlareGrid - 1) / kGlareGrid);
        grid.w = (w + grid.s - 1) / grid.s;
        grid.h = (h + grid.s - 1) / grid.s;
        std::vector<float> bright(size_t(grid.w) * grid.h * 3, 0.0f);
        // Light above the threshold, averaged into grid cells (associated, so
        // transparent pixels add nothing). Hue is kept: the excess is a scaled
        // copy of the pixel colour.
        parallel_for(grid.h, [&](uint32_t gy) {
            for (uint32_t gx = 0; gx < grid.w; ++gx) {
                double acc[3] = {0, 0, 0};
                uint32_t n = 0;
                for (uint32_t y = gy * grid.s; y < std::min(h, (gy + 1) * grid.s); ++y)
                    for (uint32_t x = gx * grid.s; x < std::min(w, (gx + 1) * grid.s); ++x, ++n) {
                        float c[3];
                        const float a = shade(size_t(y) * w + x, c);
                        const float l = luminance(c[0], c[1], c[2]);
                        if (!(l > kGlareThreshold) || !std::isfinite(l)) continue;
                        // The light a source can spread saturates, so a window a
                        // thousand times brighter than the room glows, not floods.
                        const float over = (l - kGlareThreshold) / kGlareKnee;
                        const float k = a * kGlareKnee * (over / (1.0f + over)) / l;
                        for (int j = 0; j < 3; ++j) acc[j] += std::max(0.0f, c[j]) * k;
                    }
                float* dst = &bright[(size_t(gy) * grid.w + gx) * 3];
                for (int j = 0; j < 3; ++j) dst[j] = n ? float(acc[j] / n) : 0.0f;
            }
        }, threads, 4);
        grid.rgb.assign(bright.size(), 0.0f);
        std::vector<float> tmp(bright.size()), blurred(bright.size());
        const float diag = std::sqrt(float(w) * w + float(h) * h) / float(grid.s);
        for (int s = 0; s < 3; ++s) {
            const float sigma = std::max(0.5f, kGlareSigma[s] * diag);
            const int r = std::max(1, int(std::ceil(3.0f * sigma)));
            std::vector<float> kernel(size_t(2 * r + 1));
            float sum = 0;
            for (int i = -r; i <= r; ++i) sum += kernel[size_t(i + r)] = std::exp(-0.5f * float(i * i) / (sigma * sigma));
            for (auto& k : kernel) k /= sum;
            blur_axis(bright, tmp, grid.w, grid.h, false, kernel, threads);
            blur_axis(tmp, blurred, grid.w, grid.h, true, kernel, threads);
            const float wgt = kGlareWeight[s] * kGlareGain * glare;
            for (size_t i = 0; i < blurred.size(); ++i) grid.rgb[i] += wgt * blurred[i];
        }
    }

    const bool fused_agx_srgb = use_agx && sat == 1.0f;
    const float* eg_m = agx_const.rec709_to_egamut_f.data();
    const float inv_aspect2_plus1 = 1.0f / (aspect * aspect + 1.0f);
    const float aspect2 = aspect * aspect;

    parallel_for(h, [&](uint32_t y) {
        uint8_t* dst = out + size_t(y) * out_stride;
        const float v = (2.0f * (y + 0.5f) / h - 1.0f);
        const float v2 = v * v;
        const uint32_t hy = grain > 0 ? hash32(y + 0x632BE5ABu) : 0u;
        for (uint32_t x = 0; x < w; ++x) {
            float cf[3];
            const float a = shade(size_t(y) * w + x, cf);
            if (glare > 0) {
                float g[3];
                grid.sample(float(x), float(y), g);
                for (int k = 0; k < 3; ++k) cf[k] += g[k];
            }
            if (vignette > 0) {
                const float u = (2.0f * (x + 0.5f) / w - 1.0f);
                const float r2 = (u * u * aspect2 + v2) * inv_aspect2_plus1;
                const float f = 1.0f - 0.5f * r2;
                const float k = 1.0f + vignette * (f * f - 1.0f);
                for (int i = 0; i < 3; ++i) cf[i] *= k;
            }
            if (tone.active) {
                const float k = tone.gain(luminance(cf[0], cf[1], cf[2]));
                for (int i = 0; i < 3; ++i) cf[i] *= k;
            }
            float enc[3];
            if (fused_agx_srgb) {
                float av[3];
                agx_lut_sample(eg_m, *agx_table, cf[0], cf[1], cf[2], av);
                for (int i = 0; i < 3; ++i) enc[i] = agx_v_to_srgb(av[i], tl);
            } else {
                if (use_agx) {
                    float av[3];
                    agx_lut_sample(eg_m, *agx_table, cf[0], cf[1], cf[2], av);
                    for (int i = 0; i < 3; ++i) cf[i] = pow24_fast(av[i], tl);
                } else {
                    for (int i = 0; i < 3; ++i) cf[i] = std::clamp(cf[i], 0.0f, 1.0f);
                }
                if (sat != 1.0f) {
                    const float l = luminance(cf[0], cf[1], cf[2]);
                    for (int i = 0; i < 3; ++i) cf[i] = std::clamp(l + (cf[i] - l) * sat, 0.0f, 1.0f);
                }
                for (int i = 0; i < 3; ++i) enc[i] = srgb_encode_fast(cf[i], tl);
            }
            float n = 0.0f;
            if (grain > 0) n = (float(hash32(x * 0x9E3779B1u ^ hy) >> 8) * (1.0f / 16777216.0f) - 0.5f) * grain * 0.12f;
            for (int i = 0; i < 3; ++i) {
                float e = enc[i];
                if (grain > 0) e += n * (0.25f + e * (1.0f - e) * 3.0f);
                dst[x * 4 + i] = to_u8(e * a); // premultiplied
            }
            dst[x * 4 + 3] = to_u8(a);
        }
    }, threads, 16);
}

} // namespace rs::look
