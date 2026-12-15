# Render modes

The toolbar has buttons for Photo, Line, AO and Toon. **More** lists all nine. Each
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
| Resin | The model cast in frosted, tinted, translucent resin, in Photo's light | Lighting preset or panorama, Surface, Opacity, Soft edges, Ink outlines |

Photo, Muted and Resin meter the exposure automatically. The other modes are display-ready
pictures in plain sRGB, and **Exposure** is a brightness offset.

## Surface: material, clay or layer

Photo, AO, Toon, X-ray and Resin have a **Surface** choice (`rs_surface` in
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
Resin, Line, Sketch and Blueprint ignore it. Glass stays see-through (its faint tint follows the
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

## Resin

Resin shows the model as if cast in coloured, frosted resin or acrylic, like a resin
massing model. It is lit like Photo, with the same lighting presets, panoramas and
exposure.

- **Opacity** (5% to 100%, default 50%) sets how solid the resin is: clear jelly at the
  low end, solid matte plastic at 100%.
- The colour works like a pigment. Each surface tints what is seen through it, so the
  colour deepens and darkens where parts stack, and edges seen at a glancing angle look
  denser.
- The finish is matte and frosted. Surfaces have no gloss and no reflections, and what
  is seen through the resin is hazy: the further behind a surface something lies, the
  more it blurs.
- **Surface**: Material tints each object by its material colour or texture, Layer by its
  layer colour, and Clay casts the whole model in one resin colour: Aqua (the default),
  Milky white, Amber, Rose, Mint or Violet. The resin colour is its own setting, apart
  from the matte clay colour of the other modes.
- Glass stays clearer and paler than other materials at every setting, and still lets
  the view through at 100%, where every other material is solid. Cut-outs stay open and
  ghosted layers stay ghosts.
- Resin casts no shadows. Light soaks through a resin cast, so the model stays bright
  and readable inside. The Shadows switch, the ground plane and window portals do not
  apply.
- The default background is a plain white sheet behind the model. The other presets are
  soft grey, black and two pale gradients. A background colour or gradient takes the
  colour of the resin it is seen through, like an object behind it.
- The picture has a little more colour than Photo's, and no aerial haze or vignette.

## Sketch and Blueprint

Both are drawn in the display stage over the render's passes
(`core/src/look/stylize.cpp`), so changing the line weight or the sheet does not restart
the render. The background of these two modes is the sheet itself, and the medium
follows its lightness: graphite on light paper, chalk on dark paper, white lines on a
dark blueprint and blue lines on a white one.

## Options shared by several modes

- **Ink outlines** draws outlines from the model's edges over Photo, Muted, AO and
  Resin. Line, Toon, Sketch and Blueprint always draw them.
- **Ambient occlusion** multiplies soft contact shading over Photo, Muted and Toon. It
  uses the AO Distance and Strength.
- **Soft edges** rounds hard edges by a few millimetres in Photo and Resin so they catch
  the light.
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

- The reference backend (no Cycles) approximates AO, Toon, X-ray and Resin. Use the
  Cycles backend for final pictures.
- Resin blurs what lies behind each surface but does not bend it like a lens: there is
  no refraction and no thickness to the resin. A detailed model has many stacked
  surfaces, so it looks denser than a simple massing model at the same opacity.
- The frosted haze settles more slowly than the rest of the picture. At the default 256
  samples a fine grain remains where a bright background shows through several resin
  surfaces. More samples clear it.
- Seen through a resin surface, objects beyond the camera's far clipping distance are
  not cut off.
- Resin takes about two to three times Photo's render time for the same number of
  samples, because every ray passes through many surfaces. On the test house at 256
  samples and 1280 x 720, the aerial view took 18 s against 6 s and the interior 48 s
  against 21 s.
- Ink outlines over Resin follow the outer surfaces only.
- A Resin picture saved with a transparent background holds a plain alpha. Placed over
  another background elsewhere, that background shows through the resin without its
  colour.
- Toon's tone edges can curve across large flat walls indoors with four or five steps,
  because the Camera key light is a point light there.
- Toon's ground over a colour, gradient or transparent background shows only its
  shadow, and that shadow adds render time.
- The app remembers each mode's background for the session only. Save a named view to
  keep it.
