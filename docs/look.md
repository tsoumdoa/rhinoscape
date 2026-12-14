# Look pipeline

The look stage (F5) turns the linear render into the display image. The same C++ code
(`core/src/look/look.cpp`) runs for the viewport and for PNG export, so what you see is what
you export. The linear readback and EXR export never include the look.

## Stages

| # | Stage | Control (`rs_look_desc`) | Notes |
| --- | --- | --- | --- |
| 1 | Exposure | `auto_exposure`, `exposure_ev` | Meters the frame (see below), then adds the EV offset |
| 2 | White balance | `white_balance_k` | Bradford adaptation along the Planckian locus. 6500 K = identity; higher = warmer |
| 3 | Aerial haze | `haze`, `haze_distance`, `haze_color` | Driven by the depth pass, see below |
| 4 | Glare | `glare` | Soft glow around highlights, see below |
| 5 | Vignette | `vignette` | |
| 6 | Tone contrast | `contrast` | On scene-linear luminance, around middle grey, see below |
| 7 | View transform | `view` | AgX (default), or plain sRGB for debugging and Line |
| 8 | Saturation | `saturation` | On the display image |
| 9 | Grain | `grain` | Deterministic per pixel |

The output is sRGB RGBA8 with premultiplied alpha. Alpha passes through the look unchanged.
Haze and glare only add light to covered pixels, so transparent backgrounds stay transparent.

## Exposure

Photo and Muted use auto exposure. Line uses the EV offset alone. The meter reads positive
luminance from covered pixels in two steps (`meter_frame`, `exposure_scale`).

1. **Average to middle grey.** The darkest 5% and brightest 20% are dropped and the rest is
   averaged in log space, so a bright window has little say over an interior. With a depth
   pass, a pixel of the model counts twice as much as a background pixel (sky, backdrop, the
   world's ground). The sky and ground of a sunny exterior still hold the exposure down, as
   they do in a camera, but a small model on a large backdrop is not lost.
2. **Lift dull highlights.** If the brightest 5% of the frame would still sit below 0.6 (1.7
   stops above middle grey), the frame is exposed up until they reach that level. A pale
   model, a white room or an overcast day is then rendered light instead of grey. A frame that
   already has highlights (a room with bright windows, a view with deep shade) is not changed
   by this step.

A flat frame with nothing brighter in it therefore comes out light (0.6), not middle grey.

Exposure scale on the three reference frames of the house under Morning sun, before the
preset's own −0.3 EV:

| View | Plain average | With the model weighted twice | With the highlight step |
| --- | --- | --- | --- |
| Aerial exterior | 1.15 | 1.33 | 1.86 |
| Eye-level exterior | 1.74 | 2.16 | 2.16 |
| Interior | 59 | 60 | 60 |

The meter cannot tell a white wall in shade from a grey wall in sun. Metering the
illumination (luminance divided by the albedo pass) would fix that, but the albedo pass is not
passed to the look stage today.

## Tone contrast

AgX keeps 6.5 stops above middle grey, so a sunlit white wall (2.3 stops above) lands at 76%
of display white and reads as light grey. That is the right base for grading, and it is the
reason an ungraded render looks flat. Blender ships contrast looks for the same reason.

`contrast` moves each pixel away from middle grey in log2 space, before the view transform:

    stops' = stops × (lo + (hi − lo) / (1 + exp(−stops)))
    hi = 1 + 1.5 × (contrast − 1)      lo = 1 + 0.3 × (contrast − 1)

`stops` is the pixel's luminance relative to 0.18. The pixel's colour is scaled by the gain
that gives it the new luminance, so hue and chroma ratios are kept and AgX still handles the
path to white. Highlights move five times as far as shadows: whites brighten while shade stays
open. Middle grey is a fixed point. `contrast = 1` skips the stage, and the output is then
exactly Blender's AgX.

Display value (sRGB, 0 to 255) of a grey at each scene level after exposure:

| Scene level | Stops from middle grey | AgX alone | Contrast 1.3 | Contrast 1.45 |
| --- | --- | --- | --- | --- |
| 0.0225 | −3 | 35 | 29 | 27 |
| 0.09 | −1 | 82 | 76 | 73 |
| 0.18 | 0 | 118 | 118 | 118 |
| 0.36 | +1 | 154 | 166 | 171 |
| 0.72 | +2 | 185 | 204 | 212 |
| 0.9 (white in sun) | +2.3 | 193 | 214 | 222 |
| 1.44 | +3 | 208 | 231 | 239 |
| 2.88 | +4 | 226 | 248 | 255 |

The stage replaces the old display-space contrast curve, which pivoted on 50% and darkened
shadows as much as it lifted highlights.

## AgX

Rhinoscape's AgX matches Blender's **AgX** view on an **sRGB** display (Blender 4.0 and
later; checked against Blender 5.2):

- The image formation is the published one from Blender's AgX: working in Rec.2020, a lower
  guard rail for negative values, the inset matrix, log2 over −10 to +6.5 stops around 0.18,
  Jed Smith's tunable sigmoid (slope 2.4, toe and shoulder power 1.5), a 2.4 power, 40% of the
  original hue restored, the outset matrix, and the guard rail for sRGB.
- Blender applies this formation as a 57³ 3D LUT in a log2 encoding of E-Gamut, interpolated
  tetrahedrally. Rhinoscape builds the same LUT from its own formation code at first use
  (about 25 ms, once per process), so it reproduces the LUT's interpolation too.
- Accuracy against Blender 5.2's OCIO output: greys within 4·10⁻⁵, colours on average within
  10⁻⁴, and 99% of colours within 1/255. Very saturated colours can differ by up to about
  2/100 in one channel. `core/tests/agx_blender_reference.py` regenerates the reference values
  that `test_look.cpp` checks.

**Why not OpenColorIO at runtime?** OCIO 2.5 already ships with Cycles, but it has no built-in
AgX. Matching Blender through OCIO would mean bundling Blender's `config.ocio` and its AgX LUTs.
Those files ship under Blender's GPL licence, and the AgX repositories have no licence of their
own, so we can't redistribute them in an MIT app. The built-in transform uses only published
numbers (primaries, matrices, luminance weights, ranges) and code we wrote ourselves. No
packaging or notices change is needed. If a future build needs bit-exact Blender output, the
code could load a Blender installation's own `config.ocio` through OCIO without shipping it.

Credits: AgX by Troy Sobotka. The Blender version is by Zijun Eary Zhou, Mark Faderbauer and
Sakari Kapanen. The tunable sigmoid is by Jed Smith.

## Aerial haze

A pixel at camera distance `d` moves towards the haze colour by

    haze × (1 − exp(−max(0, d − near) / length))

and the background (sky) moves by `haze`, so distant geometry fades into the horizon without a
fringe at the silhouette.

- `haze_distance = 0` (auto, used by the presets): `near` is the 5th percentile of the frame's
  geometry depth. The 95th percentile normally gets ¾ of the horizon haze. A minimum
  span of 30 metres keeps short interior views clear.
- `haze_distance > 0`: physical mode. Haze reaches 63% of `haze` at that many world units
  (metres), starting at the camera.
- Colour: the visible sky's average, with the sun disk capped. A non-black `haze_color` sets
  only the hue. Brightness is capped at eight times the scene meter so a sunny window
  cannot wash out a dim interior. With no sky in view (interiors,
  transparent background), the brightness is two times the metered scene brightness.
- Haze is applied in scene-linear before exposure. Exposure and white balance are linear, so
  this gives the same result as the design doc's order.

## Glare

Light above 2.0 after exposure (3.5 stops above middle grey) is spread by three Gaussians
of 0.4%, 1.6% and 6% of the frame diagonal (weights 0.55, 0.3, 0.15). It is then added back
with gain `0.6 × glare`. A sunlit white wall is below the threshold and does not glow.

The light one pixel can spread is limited to 4.0: `4 × x / (1 + x)` with `x = (L − 2) / 4`.
Seen from a room, a window is hundreds of times brighter than the walls, and without the limit
its glow covered the frame.

The blur runs on a grid at most 384 pixels wide, and the sizes are relative to the frame.
Preview and full-resolution frames therefore glow the same. A frame without highlights is
unchanged.

The whole look with the Morning sun preset (haze, glare, vignette, tone contrast, saturation)
takes about 24 ms at 1280 × 720 and 30 to 38 ms at 1920 × 1080, multithreaded, on the
eye-level house frame. The preset's previous look took 21 ms and about 30 ms on the same
frames.

## Presets and modes

Presets set the light and the look together. The UI exposes only the preset, time of day and
exposure (`app/src/Rhinoscape.App/Look/Presets.cs`).

The light of each preset is described in [lighting](lighting.md#preset-lighting).

| Preset | EV | Contrast | Saturation | White balance | Haze | Glare | Vignette | Grain |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Morning sun (default) | −0.3 | 1.45 | 1.15 | 7000 K | 0.04 | 0.10 | 0.12 | 0 |
| Overcast soft | 0 | 1.3 | 1.1 | 6500 K | 0.05 | 0 | 0.10 | 0 |
| Golden hour | −0.2 | 1.45 | 1.2 | 7000 K | 0.22, warm tint (1, 0.78, 0.55) | 0.25 | 0.20 | 0.04 |
| Gallery white | +0.8 | 1.45 | 1.0 | 6500 K | 0 | 0 | 0 | 0 |
| Dusk interior | −0.8 | 1.3 | 1.0 | 7500 K | 0 | 0.20 | 0.20 | 0 |

Why these values:

- **Morning sun** is the default: a clear sky, defined shadows, and whites in sun at 215 to
  230 of 255 with no clipped pixels on the exterior frames. The −0.3 EV keeps the sky and the
  sunlit ground from washing out. 7000 K takes the blue of the skylight out of sunlit surfaces
  and leaves some in the shade.
- **Overcast soft** has no shadows to give it depth, so it is kept bright and clean, with
  less contrast than the sunny presets.
- **Golden hour** takes its warmth from the low sun itself. Its white balance only removes
  the sky's blue.
- **Gallery white** needs the positive EV for the backdrop to read as white (228 of 255). A
  room rendered with this preset is bright for the same reason.
- **Dusk interior** is held 0.8 EV under the meter. Auto exposure otherwise brings twilight
  up to daylight brightness.

The default preset's look is also used when the lighting is Rhino's sun, a panorama or a scene
file (`MainViewModel`), so those sources get −0.3 EV and 7000 K as well.

Line turns the look off. Muted uses +0.35 EV with `contrast = 1` and no grain, vignette, haze
or glare (`Presets.ComposeLook`). The core also never applies haze or glare in `RS_MODE_LINE`,
because its fills are unlit layer colours.

Display luminance (0 to 255) of each preset on the reference house at 128 samples and
1280 × 720. "White" is the share of pixels at 250 or above in all three channels.

| Frame | 2% | Median | 98% | 99.8% | White |
| --- | --- | --- | --- | --- | --- |
| Aerial, Morning sun, before this tuning | 61 | 122 | 168 | 202 | 0% |
| Aerial, Morning sun | 38 | 148 | 201 | 231 | 0% |
| Aerial, Overcast soft | 51 | 179 | 200 | 203 | 0% |
| Aerial, Golden hour | 36 | 127 | 202 | 251 | 0% |
| Aerial, Gallery white | 40 | 228 | 228 | 229 | 0% |
| Aerial, Dusk interior | 28 | 103 | 218 | 225 | 0% |
| Eye level, Morning sun, before this tuning | 28 | 139 | 190 | 201 | 0% |
| Eye level, Morning sun | 19 | 151 | 214 | 220 | 0% |
| Eye level, Overcast soft | 31 | 173 | 224 | 225 | 0% |
| Interior, Morning sun | 17 | 120 | 255 | 255 | 5.2% |
| Interior, Overcast soft | 23 | 138 | 255 | 255 | 3.4% |
| Interior, Golden hour | 29 | 127 | 255 | 255 | 3.9% |
| Interior, Gallery white | 28 | 184 | 255 | 255 | 9.7% |
| Interior, Dusk interior | 10 | 100 | 235 | 255 | 1.2% |

The white pixels of the interior frames are the view out through the open door and the low
glazing. The room is exposed for itself, and the sunlit garden is five to seven stops brighter
than the room's average.

## ABI

`haze`, `haze_distance`, `haze_color[3]` and `glare` were appended to `rs_look_desc` in API
0.5, taking the struct from 36 to 60 bytes. `rs_look_set` still accepts the 0.4 size; the new
fields are then 0. `haze` and `glare` are clamped to 0..1. A negative `haze_distance`, a
negative `haze_color`, or any non-finite value is rejected with `RS_ERR_INVALID_ARG`.

API 0.6 appends `line_weight` to `rs_look_desc` (64 bytes). A zero value
or an older descriptor selects 1×. The accepted range is 0.25× to 4×.
The display pass updates stroke coverage without restarting sampling.

## Tuning still to do

The preset values were tuned on one model, the reference house, in three views. They need
checking against other projects, above all a plain white massing model and a white-walled
room. The highlight step of the meter is meant for those, and neither was rendered here.

Interiors still clip the view out of an opening. A local highlight compression (exposing the
window region down, as a photographer would blend two exposures) would keep that view.
