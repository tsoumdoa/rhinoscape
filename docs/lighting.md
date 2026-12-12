# Lighting in Windows build 0.0.2

Choose **Photo**, **Clay** or **Paper**. In the left rail, open **Lighting**. **Preset lighting** starts with Overcast soft. Choosing another source keeps the current exposure adjustment. Returning to preset lighting restores the selected preset and its time of day. Line uses layer colours and Muted keeps its fixed overcast light.

## Follow the document sun

In a live Rhino session choose **Rhino sun**. Change the sun in Rhino, using manual direction or the document’s location, north, date and time. Rhino computes the direction. The plugin passes it and the intensity to Cycles, which uses a physical sky and a separate directional light. Disabling the sun in Rhino changes the environment to a uniform sky. If the initial snapshot has no usable sun data, the app falls back to Overcast soft.

The app keeps the latest document light even during local lighting edits. Switching to Rhino sun applies that light immediately. A new document snapshot replaces the previous light. Camera lock leaves lighting updates enabled. As with other scene changes, a Rhino edit during a fresh export cancels the render.

The current strength scale is 3 times Rhino’s intensity. This is an artistic starting point. Photometric agreement with Rhino Raytraced has not been measured. The app follows the sun only. It does not load environment paths from incoming scene messages.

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
