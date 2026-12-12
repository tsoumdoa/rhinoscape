// Look pipeline: scene-linear Rec.709 RGBA32F -> display sRGB RGBA8.
// Stages: exposure (auto + EV) -> white balance (Kelvin) -> vignette ->
// view transform (AgX or plain sRGB) -> contrast/saturation -> grain -> encode.
#pragma once

#include <rhinoscape/core.h>

#include <array>
#include <cstddef>
#include <cstdint>

namespace rs::look {

using Mat3 = std::array<float, 9>; // row-major, column vectors

constexpr float kMiddleGrey = 0.18f;
constexpr float kAutoExposureMinEv = -16.0f; // clamp of the metered correction
constexpr float kAutoExposureMaxEv = 16.0f;
// AgX log2 encoding range relative to middle grey (the standard AgX range).
constexpr float kAgxMinEv = -12.47393f;
constexpr float kAgxMaxEv = 4.026069f;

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

// AgX. `agx_curve` is the per-channel sigmoid on the normalised log2 value
// (0..1 in, 0..1 out). `agx` maps scene-linear Rec.709 to display-linear
// Rec.709 in 0..1.
float agx_curve(float x);
std::array<float, 3> agx(const std::array<float, 3>& rgb);

float srgb_encode(float linear);              // IEC 61966-2-1 OETF
float contrast_curve(float v, float contrast); // on display-encoded values, fixes 0, 0.5, 1

// Applies the whole look. `out` receives premultiplied sRGB RGBA8.
void apply(const float* rgba, uint32_t width, uint32_t height, const rs_look_desc& look,
           uint8_t* out, size_t out_stride_bytes, uint32_t threads = 0, bool associated = false);

} // namespace rs::look
