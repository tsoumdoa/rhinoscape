# Backgrounds per mode and the AO overlay

## Background presets

Each mode offers its own backgrounds in the Look panel. The mode's own background
comes first, then Custom colour, Custom gradient and Transparent
(`app/src/Rhinoscape.App/Look/BackgroundPresets.cs`). The app remembers the choice
for each mode for the rest of the session. Saved views store the colours in `bg=`
(see [named-views.md](named-views.md)). On the command line, `--background` also
takes a preset id of the chosen mode, such as `--mode sketch --background kraft`.

| Mode | Presets |
| --- | --- |
| Photo, Muted | Sky, White, Warm grey, Soft light (gradient), Dark slate (gradient) |
| AO | White, Light grey, Warm paper, Charcoal |
| Toon | Pale sky, Cream, Sky blue, Mint, Peach, Night |
| Line | White, Cream, Light grey |
| Sketch | Drawing paper, Cream, Kraft, Grey pastel, Black |
| Blueprint | Classic blue, Dark navy, Black, White sheet |
| X-ray | Dark navy, Black, Charcoal, Deep teal, Midnight (gradient) |
| Resin | Studio white, Soft grey, Black, Pale studio (gradient), Mist (gradient) |

Resin's own background, Studio white, is a white sheet behind the model, not the sky.
The sky still lights the scene. In Resin a colour or gradient takes the colour of the
resin it is seen through: the render keeps what each colour channel lets through
(`FrameBuffers::transmit`), which alpha alone does not hold.

## Sheets in Sketch and Blueprint

In Sketch and Blueprint the background is the sheet the drawing is on, so it fills
the whole frame, not only the empty sky (`Sheet` and `sheet_of` in
`core/src/look/stylize.h`). It uses the existing look fields:

| `backdrop` | Sheet |
| --- | --- |
| `RS_BACKDROP_NONE` | the mode's own sheet (drawing paper, classic blue) |
| `RS_BACKDROP_SOLID` | that colour, with the paper texture |
| `RS_BACKDROP_GRADIENT` | top to bottom down the sheet, with the paper texture |
| `RS_BACKDROP_NONE` and `RS_RENDER_TRANSPARENT` | no sheet: only the marks, over transparency |

The medium follows the sheet's lightness:

- **Sketch:** graphite on light paper, white chalk on dark paper, and a toned-paper
  drawing in between (graphite shading with chalk highlights, as on kraft or grey pastel).
- **Blueprint:** white lines on dark sheets, blue lines with a light wash on light sheets.
  The glow only appears on dark sheets.

## Ambient occlusion overlay

`RS_RENDER_AO_OVERLAY` (API 0.7, `256u`) multiplies soft contact shading over the
display image of Photo, Muted and Toon. Other modes ignore it. The Look panel shows an
**Ambient occlusion** switch in those modes; the Distance and Strength controls then
apply to it. It is off by default; `--ao-overlay` turns it on from the command line.

How it is computed (`ao_overlay` in `core/src/look/stylize.cpp`):

1. The Cycles backend also writes the AO, position, normal and object-id passes,
   including in preview and motion renders. The AO pass is taken at the first hit with
   the integrator `ao_distance` and draws from the same random stream as the BSDF, so the
   linear render is unchanged.
2. A cross-bilateral filter (two rounds of horizontal and vertical passes) smooths the AO
   over each surface. Neighbours are weighted by distance along the normal (the plane gap)
   and by `dot(n, n')^8`, so it does not blur across edges. The radius grows when there are
   few samples and is capped at the projected AO distance.
3. Silhouette pixels, where the AO pass is diluted by the background, start with almost no
   confidence. The filter refills them from the surface behind, so no dark halo forms.
4. `occlusion = 1 - ao^strength` and the pixel is multiplied by
   `1 - 0.75 * occlusion^1.5`. Glass, glazing, translucent materials (transmission above
   0.1, alpha below 0.9) and emissive surfaces are left alone, as is the background.

Cost at 1280×720, 64 spp on the test GPU: the display pass takes about 24 ms more per
update, and a preview render takes about 17% longer because of the extra passes. The
measured time of a final render did not change.
