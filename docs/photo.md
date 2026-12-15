# Photo and live editing in 0.1.0

This is a private Windows candidate for Rhino 8. The plugin and app require
protocol 2. The beta.3 app requires native API 0.6. Update them together.

See the [Windows validation report](bench/2026-12-12-photo.md) for results,
package hashes and the outstanding Raytraced comparison.

## Render the current view

1. Run `RhinoscapeOpen` in Rhino. The app follows the active viewport.
2. Choose **Photo**. Live sessions and the demo start with **Morning sun**.
   Open **Look** to change the preset or follow **Rhino sun** in a live session. [Six panoramas](lighting.md) are included.
   The toolbar also offers Line, AO and Toon, and **More** lists [all eight modes](modes.md).
3. Use **Exposure** to adjust the automatic meter in EV. The [look pipeline](look.md) applies
   an AgX transform, white balance, depth haze, glare and grain according to the preset.
4. Use **Advanced** to set maximum samples and resolution. Use **Export** to
   save the preview, render a larger PNG or write [multi-channel EXR](v0.md).
   The preview is progressively denoised. A larger export renders at its own size.

## Workspace

The window opens with a single toolbar above the preview. **Look**,
**Materials** and **Advanced** share one panel on the right. Select the
active tool again or press **Esc** to close the panel. The preview fits the
available space without cropping or restarting sampling.

- Click the status readout for the full document name, sample count, image
  size and any export message. Narrow windows show abbreviated details.
- The camera icon locks the view. The half-circle switches between light
  and dark. Light is the default. The app saves this choice on the computer,
  independently of Rhino documents and named views.
- Press **F11** or click the four corners to hide the toolbar and panel.
  Press **Esc** or **F11** to return. Double-clicking an object still frames it.
  Focus view stays inside the window. It is unavailable during export.

## Navigate the model

[Watch the 30-second navigation demo](demo/navigation.mp4?raw=true) or [view the animated preview](demo/navigation.webp).

**Sync** follows Rhino’s active viewport. Drag, zoom or choose a different
view to switch to **Free**. Geometry keeps updating and the Rhino viewport
stays unchanged. Click **Free** to resume Sync. To copy the latest Rhino camera
once and keep exploring, choose **Match Rhino view** from the projection menu
in Free. The camera lock holds the current composition.

Use the **view cube** to snap to a face, edge or isometric corner. Drag it to
orbit. The projection menu at the top left of the view lists the six world
views and an isometric view. These shortcuts use parallel projection. The same
menu switches between **Parallel** (orthographic), **Perspective** and
**Two-point perspective**.
Two-point keeps verticals parallel. Drag up or down to shift the lens.

| Control | Action |
|---|---|
| Double-click an object | Frame the object and set the orbit target |
| Fit or F with the viewport focused | Zoom to visible model extents |
| Wheel | Zoom about the pointer on the target plane |
| Left drag | Use Orbit, Pan or Look from the toolbar |
| Middle, right or Shift + left drag | Pan |
| Alt + left drag | Orbit the target |
| W / S and A / D in Free | Move forward / back and strafe left / right |
| E / Q | Rise / descend |
| Space | Switch between Fly and Walk |
| Shift or Ctrl while moving | Move at 4× or ¼× speed |

During motion, **Shaded** draws the mesh geometry with simple material colours.
Small, detailed objects can use simplified meshes in dense scenes. Picking
always uses the original mesh. Textures and the selected render style return when
the camera settles. The app waits 180 ms after the last movement before
restarting the full render. **As shown** requires a fresh rendered preview.
Larger exports use the latest camera and the same frame proportions as the view.

Press Space in the viewport to enter Free and switch to Walk. The camera moves
to 1.65 m above the first visible surface directly below it, keeping its viewing
direction. With no surface below, the height stays unchanged. Forward movement
stays level. Walk does not continuously follow terrain or prevent collisions. In Free, use **Look → Camera** for speed, pitch, vertical field of
view (5–150° in perspective) and vertical shift in two-point.

In **Line**, open **Look → Line weight** to set the stroke width from
0.25× to 4×. The preview, PNG and Display channels in EXR reflect the change.
Local camera controls and line weight apply to this session. Saving a named
view look does not store them.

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
directional lights in Photo. This is independent of the selected
sky. Explicit watts are multiplied by Rhino intensity. The fallback is 60 for
local emitters and 3 for distant lights. Linear lights use a 20 mm strip.
Only the first 4,096 active lights are sent. IES profiles are outside this build.

**Window portals** guides Photo sampling through glazing. The renderer considers
visible objects with at least 40% transmission or a layer path containing
“glass” or “glazing”. It projects the mesh onto its largest triangle’s plane,
discards thick, nearly horizontal or very small candidates and uses at most
24 large openings. Paired portals handle reversed normals. Empty openings
without a mesh are not detected. Their effect on noise varies with the scene.

**Ground plane** is opt-in for Photo. It follows the document's enabled
state, manual elevation or automatic altitude and shadow-only setting. A
transparent export uses a shadow catcher. The generated floor has a neutral
finish and uses ID zero. Custom ground materials are not translated.

With a transparent background, or a colour or gradient backdrop, the ground
itself is invisible: only its shadow stays, as dark semi-transparent pixels in
the frame's alpha, so it darkens the backdrop and a transparent PNG or EXR
keeps it. The same holds for the ground of AO (its contact occlusion) and Toon
(its hard cast shadow). The shadow fades out between about three and seven
times the model's size from its centre, so it never ends at the plane's edge.
In that case the switch also works without a Rhino ground plane: it puts a
shadow-only ground at the model's base, so a model without a site does not
float on the backdrop. The ground is in no pass: no depth, object ID, normal
or outline.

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
