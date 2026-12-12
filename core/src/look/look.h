// Look pipeline: scene-linear Rec.709 RGBA32F -> display sRGB RGBA8.
// Stages, in order (docs/look.md):
//   exposure (auto + EV) -> white balance (Kelvin) -> aerial haze (depth pass)
//   -> highlight glare -> vignette -> view transform (AgX or plain sRGB)
//   -> contrast/saturation -> grain -> encode, premultiplied by the frame's alpha.
#pragma once

#include <rhinoscape/core.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <vector>

namespace rs::look {

using Mat3 = std::array<float, 9>; // row-major, column vectors

constexpr float kMiddleGrey = 0.18f;
constexpr float kAutoExposureMinEv = -16.0f; // clamp of the metered correction
constexpr float kAutoExposureMaxEv = 16.0f;
// AgX image formation range: 10 stops below to 6.5 stops above middle grey.
constexpr float kAgxMinEv = -12.47393f; // log2(0.18) - 10
constexpr float kAgxMaxEv = 4.026069f;  // log2(0.18) + 6.5
// Glare spreads the part of the exposed image above this level (scene-linear,
// after exposure, where 0.18 is middle grey: about 2.5 stops above it).
constexpr float kGlareThreshold = 1.0f;

// Log-average luminance of an RGBA buffer (subsampled, deterministic).
float log_average_luminance(const float* rgba, uint32_t width, uint32_t height, size_t stride_floats);
// Linear multiplier applied before the view transform.
float exposure_scale(const rs_look_desc& look, float log_avg_luminance);

// Chromaticity (CIE 1931 xy) of a Planckian radiator, 1667..25000 K.
std::array<double, 2> planckian_xy(double kelvin);
// Rec.709-linear matrix that neutralises an illuminant of `kelvin` (camera
// white-balance convention: a higher setting makes the image warmer).
// Exactly identity at 6500 K.
Mat3 white_balance_matrix(float kelvin);

// AgX, matching Blender's "AgX" view on an sRGB display (Blender 4.x/5.x
// colour management). `agx_curve` is the per-channel sigmoid on the
// normalised log2 value (0..1 in, 0..1 out, display = out^2.4).
// `agx_formation` is the analytic transform: scene-linear Rec.709 in,
// display-linear Rec.709 (0..1) out. `agx` is the fast path used for images:
// the same transform sampled into a 57^3 LUT over a log2 encoding of E-Gamut,
// interpolated tetrahedrally, exactly as Blender's OCIO config applies it.
float agx_curve(float x);
std::array<float, 3> agx_formation(const std::array<float, 3>& rgb);
std::array<float, 3> agx(const std::array<float, 3>& rgb);

float srgb_encode(float linear);              // IEC 61966-2-1 OETF
float contrast_curve(float v, float contrast); // on display-encoded values, fixes 0, 0.5, 1

// Aerial haze resolved for one frame. A pixel at camera distance d moves
// towards `color` (scene-linear, before exposure) by
//   strength * (1 - exp(-max(0, d - near) / length));
// background pixels (no depth) by `strength`.
struct Haze {
    bool active = false;
    float strength = 0, near = 0, length = 1;
    std::array<float, 3> color{0, 0, 0};
    float factor(float depth) const;
};
// `depth` may be null (then haze is off). `associated`: rgba has associated alpha.
Haze resolve_haze(const rs_look_desc& look, const float* rgba, const float* depth, uint32_t width,
                  uint32_t height, bool associated, float log_avg_luminance);

// Applies the whole look. `out` receives premultiplied sRGB RGBA8; alpha is
// copied from the input unchanged. `depth` (camera distance per pixel, +inf
// for background, nullable) drives the haze.
void apply(const float* rgba, uint32_t width, uint32_t height, const rs_look_desc& look,
           uint8_t* out, size_t out_stride_bytes, uint32_t threads = 0, bool associated = false,
           const float* depth = nullptr);

} // namespace rs::look
