// Display-stage styles that draw over (or instead of) the look output:
// ink outlines in any mode, the Sketch and Blueprint drawings, and the
// backdrop. All work on the premultiplied sRGB RGBA8 display image and leave
// the linear frame and its passes untouched. Everything here is deterministic:
// the same frame and scene always give the same pixels.
#pragma once

#include "backend.h"
#include "diagram.h"

#include <array>

namespace rs::stylize {

// Ink opacity for rs_look_desc.outline in `mode`: 0 = the mode's default
// (1 in LINE, TOON, SKETCH and BLUEPRINT, 0 elsewhere), > 0 = that opacity
// (at most 1), < 0 = none.
float outline_opacity(rs_mode mode, float outline);

// World-space unit vector towards the key light of TOON and SKETCH.
std::array<double, 3> key_light(const SceneSnapshot& scene, rs_toon_light light);

// Unlit modes take their fill from the albedo pass, which the backend leaves
// black where the depth sample missed the model. On a transparent render a
// partly covered pixel can then have alpha but no fill: give it the fill of
// its covered neighbour so silhouettes do not grow a dark or white fringe.
void repair_fringe(const FrameBuffers& frame, std::vector<uint8_t>& display);

// Ink outlines over a finished picture (PHOTO, CLAY, MUTED, AO, TOON, XRAY)
// in the mode's ink colour and weight.
void outlines(const SceneSnapshot& scene, const FrameBuffers& frame, std::vector<uint8_t>& display, rs_mode mode,
              float opacity, float weight);

// Pencil on paper. Builds every display pixel from the passes (depth, normal,
// AO, albedo, object id) and the edge strokes.
void sketch(const diagram::StrokeSet& strokes, const SceneSnapshot& scene, const FrameBuffers& frame,
            rs_toon_light light, float outline_opacity, float weight, std::vector<uint8_t>& display);

// White linework on blueprint blue.
void blueprint(const diagram::StrokeSet& strokes, const SceneSnapshot& scene, const FrameBuffers& frame,
               rs_toon_light light, float outline_opacity, float weight, std::vector<uint8_t>& display);

// Composites the display image over rs_look_desc.backdrop wherever alpha is
// below 255; the output is opaque. No-op for RS_BACKDROP_NONE.
void backdrop(std::vector<uint8_t>& display, uint32_t width, uint32_t height, const rs_look_desc& look);

// sRGB 8-bit encoding of a linear value (IEC 61966-2-1, clamped, rounded).
uint8_t encode_srgb8(float linear);

} // namespace rs::stylize
