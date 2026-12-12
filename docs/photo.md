# Photo and live editing in 0.1.0

This is a private Windows candidate for Rhino 8. The plugin and app require
protocol 2. The app requires native API 0.5. Update them together.

See the [Windows validation report](bench/2026-12-12-photo.md) for results,
package hashes and the outstanding Raytraced comparison.

## Render the current view

1. Run `RhinoscapeOpen` in Rhino. The app follows the active viewport.
2. Choose **Photo**. Live sessions start with **Rhino sun**. Select **Preset lighting**
   for Overcast soft, Morning sun, Golden hour, Gallery white or Dusk interior.
   The demo starts with Overcast soft. [Six panoramas](lighting.md) are included.
3. Use **Exposure** to adjust the result. The [look pipeline](look.md) applies
   an AgX transform, white balance, depth haze, glare and grain according to the preset.
4. Use **Advanced** to set maximum samples and resolution. Use **Export** to
   save the preview, render a larger PNG or write [multi-channel EXR](v0.md).
   The preview is progressively denoised. A larger export renders at its own size.

## Workspace

The top toolbar contains the five render modes, Materials, Advanced and
Export. The panel button beside the Rhinoscape mark hides the look controls
for a larger preview. On narrow windows the inspector temporarily takes
their place. Escape closes the inspector.

The bottom strip shows connection status, sample count, image size and
camera lock. Choose **Dark** or **Light** at the right edge to switch themes.
The first launch uses light. The app remembers the preference on this
computer, independently of Rhino documents and named views. Switching themes
keeps the render settings and exported pixels unchanged.

## Edit the model

- Open **Materials** in the top toolbar for the [32 library materials](library.md).
  Apply to the Rhino selection or choose a layer by full path. You can also
  drag a swatch onto a layer. The plugin writes PBR materials to the
  document in an undo record. Save the document in Rhino to retain them. Keep
  the image files with the project when moving a model to another machine.
- **Ghost layer as glass** temporarily overrides a single layer in the app.
  Select **No override** to restore its finish. Line retains its ink treatment.
- **Advanced → Named view settings** saves a look for a [named view](named-views.md).
  It stores the mode, preset, light source, time,
  rotation, exposure, shadow and transparency switches, sample count and scale.
  Saving does not write the file to disk. Ghosting and the three document
  lighting switches below are session controls.
- The [material translation notes](materials.md) describe texture channels,
  mapping and limits. Rhino can change material attributes without sending a
  ChangeQueue delta. The plugin checks the affected top-level objects on the
  next flush. Block leaves still use the queue's material resolution.

## Lighting in Advanced

**Rhino lights** follows enabled, visible point, spot, rectangular, linear and
directional lights in Photo, Clay and Paper. This is independent of the selected
sky. Explicit watts are multiplied by Rhino intensity. The fallback is 60 for
local emitters and 3 for distant lights. Linear lights use a 20 mm strip.
Only the first 4,096 active lights are sent. IES profiles are outside this build.

**Window portals** guides Photo sampling through glazing. The renderer considers
visible objects with at least 40% transmission or a layer path containing
“glass” or “glazing”. It projects the mesh onto its largest triangle’s plane,
discards thick, nearly horizontal or very small candidates and uses at most
24 large openings. Paired portals handle reversed normals. Empty openings
without a mesh are not detected. Their effect on noise varies with the scene.

**Rhino ground plane** is opt-in for Photo. It follows the document's enabled
state, manual elevation or automatic altitude and shadow-only setting. A
transparent export uses a shadow catcher. The generated floor has a neutral
finish and uses ID zero. Custom ground materials are not translated.

## Verification and release boundaries

Run `pwsh -File packaging/build.ps1 -RequireNotices` after the
[Cycles build](cycles-build.md). Pass its verification directory to the
following checks. Each Rhino run opens a separate process with temporary files.

```powershell
pwsh -File tools/m0/writeback.ps1 -PackageVerificationDir $verified
pwsh -File tools/m0/run.ps1 -House $house -Tower $tower -PackageVerificationDir $verified -Case all
foreach ($case in 'photos','diagrams','sun','lamps') {
    pwsh -File tools/m0/run.ps1 -House $house -PackageVerificationDir $verified -Case $case
}
python tools/m0/check_lighting.py $verified --device hip
pwsh -File plugin/tests/rhino-materials/run-materials.ps1 -Model $house -Configuration Release
```

The writeback test uses a dedicated protocol client and a newly created box.
It checks assignment, texture channels, WCS scale, save, manual recall, file
reopen, automatic recall and removal of settings. The material test exercises
selection, layer and ray targets, reuse, rejected requests and undo. These
tests do not simulate mouse gestures in the Avalonia drawer.

See the [device matrix](devices.md) and [public release checklist](v0.md#before-public-distribution).
The private Windows build does not establish Rhino 9 support, macOS packaging,
cross-vendor GPU operation, clean installation or preference over Rhino
Raytraced. Public distribution still needs the licensing review and the
publisher's signing arrangements. No preference study has been conducted.
