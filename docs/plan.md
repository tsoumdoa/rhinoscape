# Release plan

**Current focus** — deliver the complete Cycles renderer in one Windows
Yak package that a tester can install, upgrade and remove in Rhino.
The [beta build](../packaging/README.md#single-package-yak-beta) also
offers a smaller CPU preview with simplified materials.

### Windows beta evidence

Both packages built from `90cfc17` were extracted outside the checkout.
Each launched its own renderer from Rhino 8.36 without path overrides.
The same house fixture produced 21 distinct frames per package. The CPU
preview used no denoiser. Cycles used HIP and GPU OIDN on the Radeon 8060S.
Both met the interior timing targets. Neither run exercised Yak registration
or an upgrade on a clean machine.

### Next development goal

1. Build OpenImageIO without libheif and test supported textures and HDRIs.
   Check the Cycles atomic code with upstream or replace the dependency.
   Ninja recorded 79 inclusions of `third_party/atomic/atomic_ops.h` in
   the Windows HIP build. Review AMD device code notices and use a clean
   build path for native dependencies.
2. Protect saved material maps across Yak upgrades and uninstalls. Reopen
   a textured project after removing the old package directory and check for
   missing references.
3. Sign the Windows binaries. On a clean account, install through Yak, render,
   export, upgrade and uninstall. Confirm CPU fallback on a non-AMD device.

### Milestones

| Milestone | Decision | Evidence |
|---|---|---|
| M0 feasibility | Passed on Rhino 8 and AMD | [Scope and exit criteria](m0.md) · [Two measured runs](bench/2026-12-12-m0.md) |
| Private Windows candidate | Built and tested | [Diagram checks](v0.md) · [Photo, editing and package checks](bench/2026-12-12-photo.md) |
| Public v0 | Open | Complete the distribution and diagram checks below |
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
- [ ] Navigate during a locked export. Camera movement alone should leave
  the export running. A geometry change must cancel safely. Disconnect and
  reconnect with the same revision number and check for stale images.
- [ ] At minimum window size and at high display scaling, use the keyboard
  to change mode, lock the camera and export. Verify names, focus order,
  status messages and the full selected layer path.
- [ ] In Rhino, assign a material to a selection and to a layer, undo each
  and reopen the file. Check texture scale in metres and millimetres.
  Verify duplicate view poses, unsaved look edits and unreadable settings.
- [ ] Repeat the M0 timing and recovery checks on a larger project. Record
  cold and warm results separately, including any failed runs.

## 2. Clear public v0 distribution

- [ ] Compare all four diagrams with a reference drawing at print size.
  Check fine lines, coplanar boundaries, section cuts, alpha and shadows.
- [ ] On a clean Windows account, install both packages, open the plugin
  through Yak, render without the source tree, upgrade and uninstall.
  Include a mismatched app/plugin pair and a missing GPU kernel.
- [ ] Resolve the [notices inventory](../notices/index.txt) questions on
  libheif in OpenImageIO, Cycles atomic headers and AMD device code.
  Confirm the project name, intended MIT licence and distribution terms.
- [ ] Sign the packages, validate signatures and repeat extraction, hashes,
  CPU and HIP smoke tests on the exact distribution files.

## 3. Validate v1 Photo and platform support

- [ ] Obtain genuine Rhino Raytraced references with matching models,
  cameras and image sizes. Run the [masked comparison](bench/2026-12-12-photo.md#human-comparison-remains-open)
  with human reviewers. Record wins, ties and losses by view. The design
  requires reviewers to prefer Rhinoscape. Practice results do not count.
- [ ] Check representative Rhino PBR and legacy materials, thin glass,
  mapped blocks, lighting presets and portals against project references.
- [ ] Verify Rhino 9, other AMD architectures, NVIDIA and Intel on hardware.
  Build and test the macOS plugin, transport, Metal backend and signed app
  on Apple Silicon before advertising those targets.

## Deferred work

Restore material drops on a rendered object only when the displayed camera,
session and scene revision can be validated again in Rhino. Keep explicit
selection and layer assignment available. Revisit vector edges, section
caps, IES profiles and wireframe overrides after the release checks.
See the [design](design-doc.md) for the longer-term scope.
