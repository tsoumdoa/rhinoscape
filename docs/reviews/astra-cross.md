# Astra cross-review · 12 December 2026

## What both reviews would change

Both reviews would fund a four-week experiment. Neither found enough evidence for the month-four release commitment. We agree on three tests worth doing immediately. Put the same office file through Rhino’s existing workflows to establish the baseline. Measure the packaged renderer on the developer’s 8060S while Rhino is open. Watch an architect revise and export a view unaided. Each test can change a product decision that a successful render of a moving mesh would leave unresolved.

## Where I changed my mind

**Ship one photo look first.** My clay-and-line pilot reduced material-translation work, but I underestimated what a credible drawing costs. A clipped axon needs the correct section boundary, line weights and treatment of glazing. Rhino already offers Arctic, Pen and Technical in the viewport. Reimplementing a subset delays the first test of the architect-developer’s distinctive contribution: lighting and exposure that produce a client-ready still on opening a model. Keep one clipped drawing in the corpus. Reopen diagram development when an office can identify a specific sheet it struggles to produce in Rhino. Fable’s proposed photo-plus-clay release still spends effort on a second acceptance test. I would ship photo alone. [Rhino display modes](https://docs.mcneel.com/rhino/8/help/en-us/toolbarmap/display_toolbar.htm)

Fable identified two omissions I now consider consequential. Two-point perspective must survive a round trip, because losing vertical alignment can spoil an otherwise excellent interior. Batch export makes saved views valuable, but a single named view must first survive a revision and reopen. I also agree with trying the look on Rhino Render output before writing C++. If a supported host interface supplies the required linear pixels and reproduces the shot, it could carry the pilot. Fable’s vector claim needs qualification: ViewCapture produces a bitmap. Captured Rhino edges may print beautifully, but editable linework requires a separate geometry or vector-output path. [McNeel capture reference](https://docs.mcneel.com/rhino/8/help/en-us/commands/viewcapture.htm)

## What the sources change

Fable correctly identified a version gap. McNeel documented the Rhino 9 WIP’s Raytraced and Rhino Render upgrade from Cycles 3.5 to 4.4. Blender 5.2 LTS shipped in July 2026. Following the CCSycles wrapper *pattern* does not require porting the wrapper. Inspect reusable translation code and build the most promising pin first. Spend time on a second build only if the first exposes a concrete compatibility or maintenance cost. [McNeel engine announcement](https://discourse.mcneel.com/t/render-engine-update-in-rhino-9-wip/214303) · [Blender 5.2 LTS](https://www.blender.org/releases/5-2/)

The hardware evidence is better than either review reported. AMD lists Windows HIP SDK support for gfx1151, an RDNA 3.5 target. Blender 5.2.0 names it in the Cycles HIP binary target list and configures HIP RT separately. OIDN 2.5.1 explicitly accepts gfx1151 during HIP device enumeration. Fable’s older discrete-GPU requirements therefore understate upstream support. The remaining question is whether the exact Windows binaries and driver render and denoise correctly and quickly together. Keep CPU denoising available and record which device actually ran. [AMD Windows matrix](https://rocm.docs.amd.com/projects/install-on-windows/en/latest/reference/system-requirements.html) · [Blender 5.2 build configuration](https://github.com/blender/blender/blob/v5.2.0/CMakeLists.txt) · [OIDN device selection](https://github.com/RenderKit/oidn/blob/v2.5.1/devices/hip/hip_device.cpp)

Fable is right to benchmark the office’s usual renderer. Its pricing argument needs correction. Twinmotion offers free commercial use below its $1 million annual gross revenue threshold. D5 Community limits use to personal, non-commercial purposes. A small practice delivering paid work cannot assume both are free. [Twinmotion licensing](https://www.twinmotion.com/license?lang=en-US) · [D5 terms](https://www.d5render.com/service-agreement)

## What I would retain from my review

An image preference vote cannot catch a stale wall after undo or a missing material after reopening. Give each document and snapshot an identity, number updates, and request a fresh snapshot after a gap. Compare incremental results against a fresh load. Track mesh storage separately from per-instance memory. Keep the PNG display transform and scene-linear EXR contract explicit. Recruit NVIDIA testers now, but add OptiX to the support list only after a clean installation, edit and export on their hardware.

## Eight changes, ranked

1. Move Overcast soft into v0 and defer all four diagram modes.
2. Prototype the look on three office files before committing to an embedded engine.
3. Limit release support to one tested Windows/Rhino configuration and verified render devices.
4. Replace the moving-mesh gate with timed cold-start, revision and export tests.
5. Version the sync protocol and recover missed updates through full snapshots.
6. Test camera projection, inherited materials and mapped glass against approved views.
7. Require an unaided revision-and-reopen session alongside matched blind image comparisons.
8. Reconcile roadmap gates, pin dependency revisions and inventory licences from the staged installer.

## Revised v0 and M0 checklist

- **v0** — Pilot Rhino 8 on Windows with one overcast HDRI, automatic exposure, AgX, camera lock, saved named-view settings and high-resolution PNG.
- **Week 1** — Match framing and output size across Rhino Render, a Blender look prototype and each office’s usual tool on three permitted files.
- **Week 2** — Package the chosen path. Log driver, devices, peak memory and cold-start times for CPU, HIP and HIP RT with CPU/GPU denoising where available.
- **Week 3** — Exercise mirrored blocks, layer visibility, camera changes, undo and reconnect. Compare each result with a fresh snapshot.
- **Week 4** — On a clean machine, target a readable 720p frame within ten seconds and p95 settled preview within one second over twenty edits per file.
- **Decision** — Ask five architects to revise and re-export a named view unaided. Advance if four finish and accept the sheet. If only latency fails, retest demand for explicit still export.
