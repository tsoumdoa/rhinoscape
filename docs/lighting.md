# Lighting in Windows build 0.1.0

Choose **Photo**. Open **Look** and choose a lighting source. **Preset lighting** starts with Morning sun. Choosing another source keeps the current exposure adjustment. Returning to preset lighting restores the selected preset and its time of day. Line uses layer colours and Muted keeps its fixed overcast light.

## Preset lighting

A preset sets the light and the [look](look.md#presets-and-modes) together. The time slider moves the sun along one fixed path: the equinox at 36° N by local solar time, with north along Rhino's +Y. The sun rises due east at 6:00, stands 54° high in the south at noon and sets due west at 18:00.

| Preset | Starts at | Sun | Sky | Character |
| --- | --- | --- | --- | --- |
| Morning sun (default) | 9:00 | 35° high in the east-south-east (azimuth 120°), strength 3, disk 0.6° | Clear, strength 1 | Sunny, with defined shadows |
| Overcast soft | 12:00 | None | Overcast, strength 0.35 to 1.1 with the time of day | Soft and even, no cast shadows |
| Golden hour | 6:54 | 11° high in the east (azimuth 98°), strength 2.5, disk 1.2° | Clear, strength 0.9 | Low warm sun, long shadows, haze |
| Gallery white | 12:00 | None | Uniform white backdrop, strength 0.9 to 1.4 | Studio, high key |
| Dusk interior | 18:15 | 3° below the horizon in the west, strength 1 | Clear twilight, strength 1 | Dark blue evening |

Rhino's default perspective view looks towards the north-north-west. A morning sun in the east-south-east therefore lights the faces the camera sees from the side and throws shadows across the view. The previous path put the 9:00 sun 11° off the camera's axis, which lit the model flat from the front. Golden hour is a morning golden hour for the same reason: an evening sun would leave the default view in shade.

### Clear and overcast sky

Cycles renders a sun-and-sky environment as a physical sky (multiple scattering) plus a separate sun lamp. With the strengths of Morning sun (sun 3, sky 1), a grey card facing the sun receives 6.4 times the light that the sky gives level ground at 35° elevation, 5.7 times at 50° and 10.3 times at 5°. That is in the range of a clear day, so the balance between sun and sky was left as it was.

A sky without a sun is an overcast sky. The physical sky with its sun removed is a deep blue dome, which tinted Overcast soft and Muted blue. The sky now blends by `sun_strength`:

- At 1 or above the sky is clear.
- At 0 it is the CIE standard overcast sky: neutral grey, three times brighter at the zenith than at the horizon. At strength 1 it lights level ground as much as the clear sky does under a sun at 40°.
- In between it is a mix of the two, a sun behind thin cloud.

This also applies to Rhino sun. Solar strength is three times Rhino's intensity, so a document sun with an intensity below 0.33 gets a partly overcast sky.

### The ground of the world

Below the horizon the physical sky is dark. A model without a site used to stand on a dark band that also darkened every soffit. The world now has level ground there with the reflectance of gravel or weathered concrete (0.27, 0.26, 0.245). Its brightness follows the light of the preset: reflectance × (sky + sun on level ground) ÷ π. It fades into the sky within a few degrees below the horizon. The world's ground lights the model from below, as real ground does.

The world's ground is part of the background, so it receives no shadows. A model that brings its own site or slab has contact shadows on it. A model without one appears to float. The generated ground plane (`RS_RENDER_GROUND`, see [Photo](photo.md)) adds shadows but is off by default, is a white square of eight times the model's size, and shows its edge against the world's ground.

### Daylight through glazing and screens

Caustics are off. A glass or paper surface then blocks the sun and sky, and a room was lit only through its open gaps: dark, noisy, with coloured blotches in the preview. Materials with transmission now let daylight through:

- A matte transmissive sheet (roughness 0.75 or more, such as shoji paper) is a thin translucent surface. It glows with the light that falls on its other side and no longer shows the view behind it.
- A pane with no refraction (IOR 1.01 or less) is a thin sheet. Light passes straight through it.
- Any other transmissive material stays as it was for the camera and for reflections. Shadow rays pass through it tinted by its colour.

An opaque material with an IOR of 1.01 or less is rendered with 1.5. Rhino's custom materials store 1.0, which removes every reflection, also from plaster, wood and stone. All 27 materials of the reference house had it.

Glass with an IOR of 1.0 still has no reflections, because 1.0 is a valid value for a pane (air).

## Follow the document sun

Live sessions start with **Morning sun**. Select **Rhino sun** to follow the document. Change the sun in Rhino with manual direction or the document’s location, north, date and time. Rhino computes the direction. Cycles uses a physical sky and a separate directional light. Disabling the sun in Rhino changes the environment to a uniform sky. When no sun data arrives, the app uses Morning sun.

The app keeps the latest document light even during local lighting edits. Switching to Rhino sun applies that light immediately. A new document snapshot replaces the previous light. Camera lock leaves lighting updates enabled. As with other scene changes, a Rhino edit during a fresh export cancels the render.

Solar strength is three times Rhino’s intensity. Photometric agreement with Rhino Raytraced has not been measured. [Document lamps, portals and ground](photo.md) are controlled separately. The app does not load environment paths from incoming scene messages.

## Use a panorama

The six [Poly Haven assets](https://polyhaven.com/license) ship as 1K Radiance HDR files. The [asset inventory](../assets/environments.txt) includes the creators, source links and SHA-256 hashes. No download is needed at render time. The slider rotates both the lighting and the visible environment around the vertical axis. Enable **Transparent sky** to retain the lighting without showing the panorama. The 1K images are suited to lighting and reflections. A large print may need a separate background.

| Lighting menu | Command-line ID | Character |
| --- | --- | --- |
| Overcast sky | `cloudy` | Soft, diffuse daylight |
| Midday clouds | `midday` | Bright sun and defined shadows |
| Venice sunset | `sunset` | Warm low sun and water reflections |
| Dusk sky | `dusk` | Gentle contrast at twilight |
| Soft studio | `studio` | Studio illumination for material studies |
| Warehouse | `warehouse` | Cool overhead lighting and a warm side window |

Panoramas require Cycles. Both CPU and HIP rendering support them. The reference backend hides these choices. The demo omits Rhino sun because it has no live document.

## Packaged verification on 12 December 2026

The private 0.0.2 MSI and Rhino 8 Yak were built from commit `58c5245`. All 329 extracted files matched the build payload. The [notice checker](../tools/notices/collect.py) verified every panorama against the published inventory. In a temporary test copy it detected a missing panorama, a changed one and an unlisted file. The managed Release build passed 274 tests with warnings treated as errors.

Both [Cycles HIP on the Radeon 8060S](bench/2026-12-12-lighting-hip.json) and [Cycles CPU](bench/2026-12-12-lighting-cpu.json) rendered all six panoramas at 640 × 400 and eight samples, plus a second sunset rotated by 120°. With the sky transparent, all seven renders had identical coverage. The comparison measured only the 199,248 fully opaque pixels. Every pair gave different lighting. Rotating the sunset changed the average RGB channel by 9.48 levels on HIP and 9.47 on CPU on a scale of 0 to 255.

In [the first packaged sun run](bench/2026-12-12-lighting-sun.json), Rhino 8.36 loaded the extracted plugin and drove the extracted app. The camera and geometry stayed fixed. Reversing the sun, dimming it, switching it off and restoring it matched Rhino’s light direction and intensity mapping. The first preview took 10.61 s, exceeding the 10 s target. The process took 7.08 s from launch to pipe connection. Two Blender processes were active at the time. This run does not establish the cause. The four edits took 177 to 954 ms.

The [repeat sun test](bench/2026-12-12-lighting-sun-repeat.json) on the same binaries completed the first preview in 5.22 s. Edits took 130 to 846 ms. The [full regression](bench/2026-12-12-lighting-regression.json) passed 75 frame checks and eight scene comparisons. The slowest first preview took 6.52 s, with a maximum camera edit p95 of 324 ms across the three fixtures.

All four [diagram exports](bench/2026-12-12-lighting-diagrams.json) matched their previews pixel for pixel. The independent decoder read the 17 float channels in the Line EXR. Depth and object IDs agreed across 770,729 foreground pixels.

## Repeat the checks

After the [release build](../README.md#run-the-windows-prototype), try a rotated environment without opening Rhino.

```powershell
dotnet run --project app/src/Rhinoscape.App -c Release --no-build -- --demo --lighting sunset --rotation 120
```

Use the [packaging script](../packaging/README.md) with `-RequireNotices`. Set `$verified` to its verification directory. The panorama check requires Python with Pillow. The sun test uses a temporary model copy and the Radeon 8060S fixture described in [M0](bench/2026-12-12-m0.md). Keep the temporary evidence private.

```powershell
python tools/m0/check_lighting.py $verified --device hip
python tools/m0/check_lighting.py $verified --device cpu
pwsh -File tools/m0/run.ps1 -PackageVerificationDir $verified -Case sun -House $house
```
