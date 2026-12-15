# Render modes

The toolbar has buttons for Photo, Line, AO and Toon. **More** lists all eight. Each
mode keeps its own controls in the **Look** panel, and its own background (see
[backgrounds and the AO overlay](backgrounds-and-ao-overlay.md)).

| Mode | What it shows | Own controls |
| --- | --- | --- |
| Photo | Physical light, sky and materials | Lighting preset or panorama, Surface, Soft edges, Ambient occlusion, Ink outlines |
| Muted | Material colours under soft, even light | Ambient occlusion, Ink outlines |
| AO | Contact shading only, without light | Surface, Colour, Distance, Strength, Ground, Ink outlines |
| Toon | Flat tone steps from one key light, with ink outlines | Surface, Colour, Tone steps, Key light, Ground, Ambient occlusion, Line weight |
| Line | Layer colours and crisp outlines for diagrams | Line weight |
| Sketch | Pencil hatching and loose lines on paper | Key light, Line weight |
| Blueprint | White linework on blueprint blue | Line weight |
| X-ray | See-through shells with glowing edges | Surface |

Photo and Muted meter the exposure automatically. The other modes are display-ready
pictures in plain sRGB, and **Exposure** is a brightness offset.

## Surface: material, clay or layer

Photo, AO, Toon and X-ray have a **Surface** choice (`rs_surface` in
`core/include/rhinoscape/core.h`).

- **Material** uses each assigned material's base colour and texture. AO multiplies the
  occlusion over it, and Toon steps it into flat tones.
- **Clay** paints every surface one matte colour. Six colours are offered, from warm
  white to slate. A light clay in Photo gets up to +0.8 EV, so a white model looks white
  and not grey.
- **Layer** uses the Rhino layer colour.

In AO and Toon, Material and Layer lay their colour over the clay colour, like a
collage: the clay model with the colour on top at the **Colour** amount, as a layer's
opacity in an image editor. The default is 50%; 100% is the full colour. The Clay chips
then pick the base colour. The blend is done in display values, so dark materials fade
evenly and do not wash out (`color_amount` in `rs_render_settings`). Photo, Muted, X-ray,
Line, Sketch and Blueprint ignore it. Glass stays see-through (its faint tint follows the
faded colour), and cut-outs and the ground are unchanged.

Glass and cut-outs stay see-through in all three. In X-ray the surface colour tints the
glowing edges.

## AO

- **Distance** is how far away a surface still darkens its neighbours. By default it
  follows the model: one eighth of the model's diagonal, between 0.1 and 5 m (3 m for a
  house on its plot). Moving the slider sets your own distance, and **Distance from
  model size** returns to the automatic one.
- **Strength** is an exponent on the occlusion, from 0.25 to 4 (default 1.2). Higher
  values darken corners and contacts more.
- **Ground** puts a ground under the model that takes its occlusion.

## Toon

- **Tone steps** sets two to five flat tones (default three).
- **Key light** is **Camera** (over your left shoulder, follows the view, and works
  indoors) or **Sun** (follows the time of day, outdoors only).
- **Ground** takes the hard cast shadow.

## Sketch and Blueprint

Both are drawn in the display stage over the render's passes
(`core/src/look/stylize.cpp`), so changing the line weight or the sheet does not restart
the render. The background of these two modes is the sheet itself, and the medium
follows its lightness: graphite on light paper, chalk on dark paper, white lines on a
dark blueprint and blue lines on a white one.

## Options shared by several modes

- **Ink outlines** draws outlines from the model's edges over Photo, Muted and AO.
  Line, Toon, Sketch and Blueprint always draw them.
- **Ambient occlusion** multiplies soft contact shading over Photo, Muted and Toon. It
  uses the AO Distance and Strength.
- **Soft edges** rounds hard edges by a few millimetres in Photo so they catch the light.
- **Background** replaces what is seen behind the model with a colour, a gradient or
  transparency. The sky or panorama still lights the scene.
- **Ground plane** (Advanced, Photo) uses Rhino's ground plane. Over a colour, gradient
  or transparent background only its shadow shows, and a model without a ground plane
  still gets that shadow. See [Photo](photo.md#lighting-in-advanced).

## Saved views and the command line

A [named view](named-views.md) stores the mode and every control above that differs from
its default. The app takes the same settings on the command line; run it with `--help`
for the list. For example:

```powershell
Rhinoscape.App.exe --scene house.rsscene --mode toon --surface clay --background peach --smoke toon.png --size 1280x720 --samples 96
```

## Limits

- The reference backend (no Cycles) approximates AO, Toon and X-ray. Use the Cycles
  backend for final pictures.
- Toon's tone edges can curve across large flat walls indoors with four or five steps,
  because the Camera key light is a point light there.
- Toon's ground over a colour, gradient or transparent background shows only its
  shadow, and that shadow adds render time.
- The app remembers each mode's background for the session only. Save a named view to
  keep it.
