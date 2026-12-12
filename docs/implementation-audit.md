# Rhinoscape implementation audit

12 December 2026 · Windows 11 · Rhino 8.36 · branch `m0-spike` at `e2755f3` plus the local fixes below

**Keep the architecture.** This audit records the initial small-scene tests. The subsequent [M0 report](bench/2026-12-12-m0.md) closes the real-file gate and supersedes the open timing, clipping and recovery items below.

The [v0 implementation notes](v0.md) supersede the initial findings on diagram rendering, export and packaging.

The [design](design-doc.md) describes the intended product. The later [M0 plan](m0.md) narrows the first test to Windows, Rhino 8 and CPU/HIP. It leaves the choice of a diagram-first or photo-first v0 open. This audit keeps that decision open.

## What changed during the audit

| Problem reproduced | Fix and evidence |
| --- | --- |
| A publish outside the repository could not load the renderer. The development DLL search hid the omission inside the checkout. | [App build](../app/src/Rhinoscape.App/Rhinoscape.App.csproj) now stages the core, dependency DLLs and kernel through build and publish. The isolated publish ran on HIP. It still requires .NET 10 and an existing native build. |
| The first live test produced gray frames with zero geometry hits despite six instances. Rhino reported a target about 13 m away with clip distances of 0.143–0.149 m. | [Camera conversion](../plugin/src/Rhinoscape.Plugin.Core/CameraMath.cs) keeps the projection and uses the core's open depth range when a forward target is outside the supplied interval. This heuristic can also relax an intentionally tight range. It does not implement Rhino section planes. |
| Hiding a parent layer sometimes sent only layer updates. Both the incremental scene and a reconnect still contained the hidden sphere. | [Plugin store](../plugin/src/Rhinoscape.Plugin.Core/SceneStore.cs) checks effective layer visibility, removes hidden instances and restores retained sources on show. The Rhino test now goes from four instances to three on hide and back to six after two undos. Deferred instances also keep their assigned material on first use. |
| White geometry nearly disappeared against the uniform environment even after fixing clipping. | [Overcast soft](../app/src/Rhinoscape.App/Look/Presets.cs) now uses sky lighting with the direct sun disabled. This is a provisional approximation awaiting the curated HDRI. |
| The pipe smoke test raced the initial snapshot with zero deltas and restarted rendering for its final image. Async renderer errors could leave the UI waiting. | [Pipe smoke](../app/src/Rhinoscape.App/Smoke/PipeSmokeRunner.cs) waits for the actual live revision. [Managed interop](../app/src/Rhinoscape.App/Interop/CoreSession.cs) now reads API 0.3 render errors for preview, high-resolution export and smoke runs. API 0.2 retains the old timeout behavior. No GPU fault was forced through the GUI. |

## Test evidence

The [published-app test](../plugin/tests/rhino-smoke/run-render.ps1) created an unsaved millimetre scene in Rhino with a box, sphere, mirrored and nested blocks, hidden geometry and a parent/child layer hierarchy. Six instances shared three meshes with 16,152 triangles. The test moved the box up one metre and changed the camera 20 times. The [initial image](bench/rhino-8-live/frame-1.png) and [moved box](bench/rhino-8-live/frame-2.png) show the same camera. All 22 denoised bitmaps were distinct and contained finite positive depth.

| Last run | Measurement |
| --- | --- |
| Immediately before RhinoscapeOpen to first denoised bitmap | 8.54 s |
| Box move to updated bitmap | 326 ms |
| 20 camera edits, nearest-rank p95 / maximum | 379 ms / 630 ms |
| Image and device | 1224 × 791, 1 sample, Cycles HIP, GPU OIDN, Radeon 8060S, driver 32.0.32029.2010 |
| Peak app working set observed through the last capture | 644 MiB, excludes separate GPU allocations and Rhino |

[Raw measurements](bench/rhino-8-live/steps.txt) list step, milliseconds, capture name, dimensions, sample count, backend, device, denoiser, pixels with geometry and device name. The timer stops when the view model receives the bitmap, before writing the PNG. The test forces a flush with RhinoscapeStatus and waits for each result. It does not measure sustained camera motion, monitor presentation time, opening a file from disk or cold installation. The viewport follows Rhino's aspect ratio. These timings cannot establish the 1280 × 720 real-project target.

Other checks passed on this machine.

- The Cycles build passed both CTest targets, including 30 doctest cases and the DLL smoke test.
- 216 managed tests passed with no skips across the plugin (60), protocol (59) and app (97). The baseline build emitted nine xUnit1031 warnings about blocking calls in protocol regression tests.
- The [Rhino protocol test](../plugin/tests/rhino-smoke/run-smoke.ps1) passed all seven steps, including clean disconnect. Rhino itself lingered after the test and the runner closed its test process. A fresh client snapshot reads the same plugin store, so this checks transport consistency. An independent document reload is still needed.
- The simulator deliberately skipped a revision. The published app requested a new snapshot, applied six deltas with zero failed commits and exported the denoised live revision at 640 × 360. Two intermediate commits had no separate frame.

## Product coverage

| Design requirement | Current implementation and remaining work |
| --- | --- |
| F1 live link | Rhino 8 ChangeQueue, revisioned pipe, mapped mesh buffers, camera lock, layer and instance changes. Rhino sun data reaches the app but [the sink](../app/src/Rhinoscape.App/Sync/ProtocolSceneSink.cs) uses preset lighting. Artificial lights are counted only. Rhino 9 is unverified. |
| F2 photo | Progressive rendering and denoising work. [Cycles](../core/src/backends/cycles/cycles_backend.cpp) uses fixed sampling. No automatic lower-resolution motion preview or settled refinement policy. |
| F3 diagrams | Clay overrides materials. Line supplies layer colour and AO without linework. Paper shares Clay and Muted shares Photo without a distinct finishing treatment. The five mode labels overstate what is implemented. |
| F4–F6 lighting, looks and materials | Physical sky, five preset definitions, exposure, white balance, custom AgX approximation, grain and vignette. Basic PBR/legacy translation and base-colour texture path. Missing curated HDRIs, location-driven controls, haze, glare, full texture channels and visual parity tests. |
| F7 export | Current frame and higher-resolution PNG paths exist. Depth, normal, object ID, AO and albedo are readable in the core. No EXR or separate-pass export UI. [High-resolution export](../app/src/Rhinoscape.App/Rendering/RenderController.cs) accepts newer revisions while rendering, so a concurrent Rhino edit can change the saved shot. |
| F8–F11 | No curated material library or write-back, automatic portals, named-view settings or layer ghosting. The persisted document ID is separate from view settings. |
| N1–N3 hardware, speed and delivery | CPU and HIP work here. The Blender benchmark includes HIP RT, which the embedded build excludes. Other GPUs, Mac, clean-machine installation and real-project timing are unverified. No Yak package, signed installer, CI workflow or release licence bundle in the checkout. |
| N4–N5 UI and instancing | Compact controls with an Advanced drawer. The core shares mesh data for matching mesh and shader pairs. [Cycles object sync](../core/src/backends/cycles/cycles_backend.cpp) recreates objects on relevant edits. Measure this cost and differently shaded blocks at scale. |

## Recommended order

1. **Completed.** [M0 on three prepared files](bench/2026-12-12-m0.md) includes independent document reloads and 20 settled edits per fixture.
2. **PNG updated.** [High-resolution exports](v0.md) now cancel on scene changes. Device-loss testing during live preview and export remains open.
3. **Choose the first public workflow.** If diagram-first, validate Rhino-derived linework and one complete Clay/Line export before Paper and Muted. If photo-first, prioritize mapped glazing, overcast light and preset fidelity. Keep distribution private until the chosen workflow, installer and notices are tested.

## Repeat the checks

Use the [README build steps](../README.md#run-the-windows-prototype) first. The two integration tests require PowerShell 7.4+, a space-free temporary path and licensed Rhino 8. Run them separately. Each launches its own Rhino session and creates a temporary evidence folder. The render test publishes outside the checkout and expects an AMD HIP device with GPU denoising.

```powershell
pwsh -File plugin/tests/rhino-smoke/run-smoke.ps1 -Configuration Release
pwsh -File plugin/tests/rhino-smoke/run-render.ps1
```

For the simulator, run the first command in one terminal and the second in another. Stop the simulator with Ctrl+C.

```powershell
dotnet run --project tools/sim -c Release --no-build -- --pipe rs-audit --inject-gap --rate 0.7
dotnet run --project app/src/Rhinoscape.App -c Release --no-build -- --pipe rs-audit --backend cycles --device hip --smoke artifacts/sim.png --size 640x360 --samples 4 --deltas 6
```
