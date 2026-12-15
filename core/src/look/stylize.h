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

// The sheet a drawing (SKETCH, BLUEPRINT) is made on. In those modes the
// look's backdrop is not composited behind the picture: it becomes the sheet
// itself, so the paper texture, the grid and the drawing medium follow it.
//   RS_BACKDROP_SOLID     a sheet of backdrop_color
//   RS_BACKDROP_GRADIENT  a sheet toned from backdrop_color (top) to backdrop_color2
//   RS_BACKDROP_NONE      the mode's own sheet (warm drawing paper, blueprint blue);
//                         on a transparent render there is no sheet at all: only
//                         the marks, with their coverage as alpha
// The medium suits the sheet: on a light sheet graphite (Sketch) or blue ink
// (Blueprint); on a dark sheet white chalk or white ink; on a mid-tone sheet
// Sketch draws as on toned paper, graphite for shade and white chalk for light.
struct Sheet {
    enum Kind { Own, Colour, None };
    Kind kind = Own;
    std::array<float, 3> top{0, 0, 0}, bottom{0, 0, 0}; // Colour: sRGB-encoded, 0..255
    float luma = 0;                                     // Colour: mean encoded luma, 0..1
    std::array<float, 3> at(uint32_t y, uint32_t height) const;
};
Sheet sheet_of(const rs_look_desc& look, bool transparent_render);

// Pencil on paper. Builds every display pixel from the passes (depth, normal,
// AO, albedo, object id) and the edge strokes.
void sketch(const diagram::StrokeSet& strokes, const SceneSnapshot& scene, const FrameBuffers& frame,
            rs_toon_light light, float outline_opacity, float weight, std::vector<uint8_t>& display,
            const Sheet& sheet = {});

// Linework on a blueprint: white on blueprint blue (or any dark sheet), blue
// on a light sheet.
void blueprint(const diagram::StrokeSet& strokes, const SceneSnapshot& scene, const FrameBuffers& frame,
               rs_toon_light light, float outline_opacity, float weight, std::vector<uint8_t>& display,
               const Sheet& sheet = {});

// Modes that take RS_RENDER_AO_OVERLAY (PHOTO, MUTED, TOON).
bool takes_ao_overlay(rs_mode mode);

// The AO overlay: multiplies the display image (premultiplied sRGB) by
// 1 - 0.75 o^1.5 with o = 1 - ao^strength, the AO pass after smoothing it along surfaces (same plane
// and normal, never across silhouettes) over a radius that grows when samples
// are few and stays well inside the projected `distance`. Silhouette pixels,
// whose AO the background or a nearer object dilutes, take their value from
// the surface they belong to. Background, glass and translucent or glowing
// surfaces (transmission > 0.1, alpha < 0.9, emission, glazing and ghosted
// layers) are left alone. Needs the AO and depth passes.
void ao_overlay(const SceneSnapshot& scene, const FrameBuffers& frame, float distance, float strength,
                std::vector<uint8_t>& display);

// Composites the display image over rs_look_desc.backdrop wherever alpha is
// below 255; the output is opaque. No-op for RS_BACKDROP_NONE.
//
// `transmit` (FrameBuffers::transmit: width x height RGB, or null) tints the
// backdrop by what each channel lets through, so a sheet behind amber resin
// shows amber. Its hue is used and its amount follows the display's alpha
// (denoised, and reduced by ink): each channel takes transmit / mean(transmit)
// of (1 - alpha), and the picture's own colour the rest of that channel. Those
// pixels are blended in linear light, as the render tints a white object
// behind the same resin.
void backdrop(std::vector<uint8_t>& display, uint32_t width, uint32_t height, const rs_look_desc& look,
              const float* transmit = nullptr);

// sRGB 8-bit encoding of a linear value (IEC 61966-2-1, clamped, rounded).
uint8_t encode_srgb8(float linear);

} // namespace rs::stylize
