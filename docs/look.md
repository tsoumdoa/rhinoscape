# Look pipeline

The look stage (F5) turns the linear render into the display image. The same C++ code
(`core/src/look/look.cpp`) runs for the viewport and for PNG export, so what you see is what
you export. The linear readback and EXR export never include the look.

## Stages

| # | Stage | Control (`rs_look_desc`) | Notes |
| --- | --- | --- | --- |
| 1 | Exposure | `auto_exposure`, `exposure_ev` | Meters the log-average luminance to middle grey, then adds the EV offset |
| 2 | White balance | `white_balance_k` | Bradford adaptation along the Planckian locus. 6500 K = identity; higher = warmer |
| 3 | Aerial haze | `haze`, `haze_distance`, `haze_color` | Driven by the depth pass, see below |
| 4 | Glare | `glare` | Soft glow around highlights, see below |
| 5 | Vignette | `vignette` | |
| 6 | View transform | `view` | AgX (default), or plain sRGB for debugging and Line |
| 7 | Contrast and saturation | `contrast`, `saturation` | On the display image |
| 8 | Grain | `grain` | Deterministic per pixel |

The output is sRGB RGBA8 with premultiplied alpha. Alpha passes through the look unchanged.
Haze and glare only add light to covered pixels, so transparent backgrounds stay transparent.

Photo and Muted meter positive luminance from covered pixels. The meter drops
the darkest 5% and brightest 20% before averaging in log space so bright windows
have less influence on interior exposure. Line uses the EV offset alone.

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

Light above 1.0 after exposure (about 2.5 stops above middle grey) is spread by three Gaussians
of 0.4%, 1.6% and 6% of the frame diagonal (weights 0.55, 0.3, 0.15). It is then added back
with gain `0.6 × glare`. The blur runs on a grid at most 384 pixels wide, and the sizes are
relative to the frame. Preview and full-resolution frames therefore glow the same. On a
1080p frame the whole look takes about 27 ms, or about 51 ms with haze and glare (multithreaded). A frame without
highlights is unchanged.

## Presets and modes

Presets set the light and the look together. The UI exposes only the preset, time of day and
exposure (`app/src/Rhinoscape.App/Look/Presets.cs`).

| Preset | Haze | Glare | Other |
| --- | --- | --- | --- |
| Overcast soft | 0.12, sky colour | 0 | Contrast 0.9, saturation 0.95 |
| Morning sun | 0.10, sky colour | 0.15 | 6900 K |
| Golden hour | 0.35, warm tint (1, 0.78, 0.55) | 0.45 | 7800 K, grain 0.05 |
| Gallery white | 0 | 0 | High key, neutral |
| Dusk interior | 0 | 0.35 (lamps) | 7200 K |

Line and Muted turn off grain, vignette, haze and glare (`Presets.ComposeLook`).
The core also never applies haze or glare in `RS_MODE_LINE`, because its fills are unlit layer
colours.

## ABI

`haze`, `haze_distance`, `haze_color[3]` and `glare` were appended to `rs_look_desc` in API
0.5, taking the struct from 36 to 60 bytes. `rs_look_set` still accepts the 0.4 size; the new
fields are then 0. `haze` and `glare` are clamped to 0..1. A negative `haze_distance`, a
negative `haze_color`, or any non-finite value is rejected with `RS_ERR_INVALID_ARG`.

API 0.6 appends `line_weight` to `rs_look_desc` (64 bytes). A zero value
or an older descriptor selects 1×. The accepted range is 0.25× to 4×.
The display pass updates stroke coverage without restarting sampling.

## Tuning still to do

The preset values above are first settings, chosen on test scenes. Tuning them against real
projects in the live app is the main v1 task: haze strength per preset, the glare threshold
and gain, and contrast and saturation now that AgX matches Blender.
