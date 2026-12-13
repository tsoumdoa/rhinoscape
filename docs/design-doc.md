# Rhinoscape design

Rhinoscape helps architects and interior designers turn a Rhino view into a
presentation still or diagram. Open the renderer, refine the model in Rhino
and export the same composition. The first preview should be useful before
the user adjusts anything.

The current candidate is private. We have tested Rhino 8 on Windows x64
with a Radeon 8060S and the CPU. The [release plan](plan.md) separates
verified work from targets for other hosts, GPUs and distribution.

## The working session

1. Run `RhinoscapeOpen` in Rhino. A separate window follows the active view.
   Opening it leaves the document unchanged. A broken connection requires a
   fresh scene before export. Closing the session intentionally closes its window.
2. Start in **Photo** with Rhino sun. In **Look**, choose **Preset lighting** to see
   Overcast soft, Morning sun, Golden hour, Gallery white and Dusk interior.
   Alternatively, choose and rotate one of six panoramas. Exposure is in EV.
3. Change modes without rebuilding the model by hand. **Clay** studies mass
   and shadow. **Line** uses layer colours and projected edges. **Paper** adds
   texture. **Muted** softens the model's colours under overcast light.
4. Use **Sync** to follow Rhino or **Free** to [walk or fly](photo.md#navigate-the-model)
   in the renderer. **Camera lock** holds the composition during model edits.
   Adjust pitch, perspective field of view and Line weight in **Look**.
5. Use **Materials** to edit a Rhino selection or layer. Use **Advanced** for
   named-view settings, lighting options, layer ghosting, sample limits,
   preview scale and device information. The [workspace](photo.md#workspace)
   opens with a single toolbar. One optional panel fits beside the preview.
   Changing panels preserves framing and accumulated samples.
6. **Export** saves the displayed PNG or renders at a chosen width while
   preserving proportions. OpenEXR exports include linear and display colour,
   depth, object ID, normals, albedo and AO. Interrupted writes preserve the
   previous file.

## Who owns each change

| Owner | Responsibilities |
|---|---|
| Rhino document | Geometry, instances, layer visibility, camera, sun, lights, material assignments and explicitly saved named-view settings |
| Renderer session | Preview quality, local camera, camera lock, movement speed, line weight, display mode, look, temporary glass override and export choices |
| User | Choose when to apply a material, save or forget named-view settings and save the edited model in Rhino |

Library assignments create or reuse a Rhino PBR material and use a Rhino
undo record. Textures remain external files. Image drops are deferred because
a preview can lag the model. A layer target must match both its identifier
and full path. Named-view recall changes render settings only. Ambiguous
camera poses require manual recall.

## Architecture and failure handling

- The **RhinoCommon plugin** uses ChangeQueue outside a display mode. It
  translates geometry, instance transforms, camera and lights. Repeated
  blocks share meshes. The current section implementation handles one infinite
  plane. Closed section loops within each mesh receive caps. Per-object
  filters and depth limits remain unsupported.
- The **protocol** carries control messages over a Windows named pipe and bulk
  mesh data through mapped files. The plugin serves one document session.
  A new session starts with a snapshot. Revision gaps request a replacement.
  Both processes require [protocol 2](protocol.md).
- The **Avalonia app** stages edits, applies the local look, shows progressive
  bitmaps and handles export. The plugin alone edits the document. The
  app and plugin are separate so the renderer can restart independently.
- The **native core** exposes C API 0.6. It wraps a pinned Cycles build,
  Open Image Denoise and the look and diagram stages. HIP with BVH2 is
  the interactive default on the 8060S. The [project benchmark](bench/2026-12-12-rhino-project-blender.md)
  measured high HIP RT rebuild costs on many small objects. CPU fallback
  keeps the app usable when the required GPU backend is unavailable.

The [look pipeline](look.md) implements an AgX approximation with an internal
lookup table. The [lighting guide](photo.md#lighting-in-advanced) documents
portal heuristics and ground-plane limits. See [material translation](materials.md)
for supported channels and [the library](library.md) for asset provenance.

## Requirements and boundaries

These identifiers retain the original design priorities. A target can span several releases.

| ID | Target | Current boundary |
|---|---|---|
| F1, N5 | Live Rhino 8 and 9 editing with shared instances | Rhino 8 verified. Rhino 9 pending |
| F2, N2 | Progressive Photo, first preview within 10 s and camera p95 within 1 s | Measured on three 720p fixtures. Cold starts vary |
| F3, F7 | Four diagram modes and PNG/EXR output | Raster edges. Print checks remain open |
| F4, F5 | Sun, sky, panoramas and finished looks | Six HDRIs, five presets and a separate Rhino sun mode |
| F6 | PBR and legacy material translation | Mapping and shader coverage have documented limits |
| F8–F10 | Curated materials, automatic portals and saved settings per named view | 32 materials, glazing-based portals and explicit document writes |
| F11 | Temporary diagram overrides | One layer as glass. Wireframe deferred |
| N1, N3 | CPU fallback, prebuilt GPU kernels and simple installation | Windows MSI and Yak built. See the [device matrix](devices.md) |
| N4 | Keep common controls visible and secondary controls out of the image | One toolbar, a shared side panel and F11 focus view. Tested down to 720 × 420 |

The first release focuses on stills. Walkthroughs, VR, animation, panoramic
output, entourage assets, Grasshopper preview geometry and a node editor
are outside scope. Rhino remains the material and modelling editor.
