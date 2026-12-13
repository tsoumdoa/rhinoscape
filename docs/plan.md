# Release plan

**Current focus** — try the [new camera and line controls](photo.md#navigate-the-model)
in private beta.3. The [navigation and section results](bench/2026-12-13-beta3.md)
complement the [beta.2 recovery checks](bench/2026-12-13-beta2.md).

| Milestone | Decision | Evidence |
|---|---|---|
| M0 feasibility | Passed on Rhino 8 and AMD | [Scope and exit criteria](m0.md) · [Two measured runs](bench/2026-12-12-m0.md) |
| Private Windows candidate | Built and tested | [Diagram checks](v0.md) · [Photo, editing and package checks](bench/2026-12-12-photo.md) |
| Public v0 | Open | Resolve the remaining performance, print and distribution checks below |
| Public v1 | Open | Meet the remaining platform targets and validate Photo preference |

## 1. Check the working session

Use copies of a real house and a repeated-block project. Run the
[verification commands](photo.md#verification-and-release-boundaries) on
the paired app and plugin. Keep models, captures and local file paths out
of the repository.

- [x] On Rhino 8.36, two Open and Close cycles each produced one linked
  renderer with a denoised frame and no remaining process on close. The
  document stayed unmodified and the staged file retained its hash.
- [x] Repeat the 75-frame regression after the UI changes. All eight recovery
  comparisons passed. The slowest first preview took 5.42 s and the highest
  camera p95 was 580 ms. Locked-layer refusal left the material count unchanged.
- [x] Keep locked exports running during camera motion. Cancel on a geometry
  change and preserve the previous destination. Check stale frame rejection
  with a reused revision in native tests and recovery in live sessions.
- [x] Walk in Free, change pitch and perspective field of view, then switch
  back to the latest Rhino camera. Check exports from both views.
- [x] Check keyboard mode changes, locking, export, focus, accessible names,
  status and layer paths at minimum size and 200% scaling in Avalonia tests.
- [x] Verify selection and layer assignment with undo in Rhino, save and
  reopen a material fixture in metres and millimetres, and test duplicate
  poses, unsaved look edits and unreadable settings.

## 2. Verify GPU rendering and CPU fallback on Windows

- [x] The [0.1.0 candidate](bench/2026-12-12-photo.md) includes 15 AMD HIP
  kernels. Live Rhino 8 previews used Cycles HIP and GPU denoising on the
  Radeon 8060S (gfx1151). The other 14 targets still need hardware tests.
- [x] Verify automatic device selection in the installed beta.2 app. All 456
  files passed package verification. The 640 × 360, 8-sample Photo demo used HIP
  and GPU denoising. A separate copy without `kernel_gfx1151.fatbin.zst`
  reported the missing kernel and finished on CPU with CPU denoising.
- [x] Check locked export, resync and recovery on HIP and forced CPU.
  Compare the **Advanced** device and denoising values with the session
  and surface the CPU fallback reason.
- [x] Measure first launch and repeat opens on a 5,568-instance stress fixture
  with matched camera edits, exports and recovery checks on HIP and CPU.
- [x] Measure continuous Free navigation on projects with 630 unique meshes
  and 355,540 triangles respectively. Reduce the motion preview workload
  and check restoration of full resolution.
- [ ] Recheck CPU p95 for individual synced edits with controlled cache states.
  Investigate the intermittent exit on the earlier CPU build.

## 3. Clear public v0 distribution

- [x] Compare all four 3840 × 2160 diagrams with Rhino Pen and Shaded at
  native resolution. Fix the reversed cut and check thin lines and seams.
  Verify transparent sky and shadow switches in each demo mode.
- [x] Fill closed mesh sections and preserve holes. Verify the wall and post
  cuts on the house and test open edges and nested loops.
- [ ] Review a physical proof, especially fine slats and section fills.
- [ ] On a clean Windows account, install both packages, open the plugin
  through Yak, render without the source tree, upgrade and uninstall.
  Include a mismatched app/plugin pair and a missing GPU kernel.
- [x] Include upstream AMD HIP, CLR, device library and LLVM notices. Check
  the source index against the full configured inventory during packaging.
- [ ] Resolve the [notices inventory](../notices/index.txt) questions on
  libheif in OpenImageIO, Cycles atomic headers and AMD device code.
  Confirm the project name, intended MIT licence and distribution terms.
- [x] Add optional timestamped publisher signing and certificate checks for
  the split MSI and Yak build. Reject missing credentials.
- [ ] Sign the packages, validate signatures and repeat extraction, hashes,
  CPU and HIP smoke tests on the exact distribution files.

## 4. Expand GPU coverage and validate v1 Photo and platform support

Track builds and hardware results in the [device matrix](devices.md). For
each target, check live preview, PNG and EXR export, denoising and recovery.
Confirm the active device so a CPU fallback cannot count as a GPU pass.

- [ ] Test the remaining AMD HIP targets on matching hardware.
- [ ] Build and package NVIDIA CUDA and OptiX kernels. Test both backends
  and automatic fallback from OptiX to CUDA and then CPU.
- [ ] Complete Intel oneAPI linking, package the runtime libraries and
  notices, and verify rendering on an Intel GPU.
- [ ] Build and test the macOS plugin, transport, Metal backend and signed
  app on Apple Silicon. Verify Rhino 9 separately on each supported platform.

- [ ] Obtain genuine Rhino Raytraced references with matching models,
  cameras and image sizes. Run the [masked comparison](bench/2026-12-12-photo.md#human-comparison-remains-open)
  with human reviewers. Record wins, ties and losses by view. The design
  requires reviewers to prefer Rhinoscape. Practice results do not count.
- [ ] Check representative Rhino PBR and legacy materials, thin glass,
  mapped blocks, lighting presets and portals against project references.

## Deferred work

Restore material drops on a rendered object only when the displayed camera,
session and scene revision can be validated again in Rhino. Keep explicit
selection and layer assignment available. Revisit vector edges, section
fill styling, IES profiles and wireframe overrides after the release checks.
See the [design](design-doc.md) for the longer-term scope.
