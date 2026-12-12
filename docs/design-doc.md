# Rhino open-source renderer — design doc

Dec 11, 2026

## Summary

Rhiscape (working name) is an open-source renderer that runs as its own app, live-linked to Rhino 8 and 9. It turns a model into a tasteful realistic still or a clean diagram with almost no setup. It is for architects and interior designers who find Enscape costly (about US$575/year for Solo), cluttered, and short on lighting and colour quality.

The core is Cycles, the Apache-2.0 path tracer behind Blender and Rhino's own Raytraced mode. Around it sit our own look pipeline, diagram compositor and a minimal Avalonia UI. The quality comes from physically correct light plus curated presets, not from more settings.

The project stays private until v0 ships, then goes public under the MIT licence. It is built by one developer working with Claude.

## Goals and non-goals

The test of success: open Rhiscape from Rhino and get an image you would put in a presentation, without touching a setting.

**Goals**

- **Light that reads as real:** correct bounce light, soft contact shadows, interiors that are bright and clean rather than flat or gamey.
- **Colour and mood that need no Photoshop:** AgX tone mapping, white balance, auto exposure and named looks.
- **Four diagram looks from the same scene:** clay + AO, line + AO + flat colour, paper/grain, muted material.
- **Minimal setup:** Rhino's own materials, sun and views work as they are, with a small curated library on top.
- **Every common GPU:** NVIDIA, AMD and Intel GPUs on Windows, plus Apple Silicon on Mac.

**Non-goals for v1**

- 60 fps walkthroughs, animation, 360 panoramas, VR
- An entourage library (trees, people, furniture, cars)
- Grasshopper preview geometry
- A node material editor, or exposing every engine setting
- Replacing Rhino's material editor; Rhino stays the place materials live

## Requirements

Requirements marked Must define v1. Time targets are proposals, to be checked against real projects during the M0 spike.

| ID | Requirement | Priority |
| --- | --- | --- |
| F1 | Live sync from Rhino 8 and 9: meshes, block instances, layers and visibility, materials, camera, sun | Must |
| F2 | Photo mode: progressive path tracing, with a denoised preview about 1 s after the camera stops | Must |
| F3 | Diagram modes: clay + AO, line + AO + flat colour, paper/grain, muted material | Must |
| F4 | Physical sun and sky from Rhino's location, date and time, plus 6 to 8 curated HDRIs | Must |
| F5 | Look presets with AgX tone mapping, exposure, white balance, haze, grain | Must |
| F6 | Faithful translation of Rhino PBR and legacy material types | Must |
| F7 | High-res still export (PNG, EXR), with AO, depth, ID and normal passes for post | Must |
| F8 | Curated CC0 material library of about 30 materials, applied by drag and drop | Should |
| F9 | Automatic light portals on window openings, for clean interiors | Should |
| F10 | Settings remembered per Rhino named view, stored in the .3dm | Should |
| F11 | Ghost a layer as glass or wireframe, for diagrams | Could |
| N1 | GPU backends: OptiX (NVIDIA), HIP (AMD), oneAPI (Intel), Metal (Mac), CPU fallback | Must |
| N2 | First image within 10 s of opening on a typical architectural model (target) | Must |
| N3 | Install as one Rhino package plus one app installer; no GPU kernel compile on first launch | Must |
| N4 | Default UI shows at most about 8 controls; everything else sits behind Advanced | Must |
| N5 | Repeated blocks rendered as instances, so furniture repeats cost no extra memory | Must |

## Architecture overview

Rhiscape runs in two processes: a thin plugin inside Rhino, and the Rhiscape app, which loads the native render core as a library.

[Diagram: Rhino 8/9 → Rhiscape plugin (C#, RhinoCommon, ChangeQueue) → IPC (named pipe / Unix socket for messages, memory-mapped files for mesh buffers) → Rhiscape app (Avalonia C#: Scene store, UI) → rhiscape-core (C++ via C API / P/Invoke: Cycles → OIDN → Look & diagram stage) → pixels back to UI]

Changes flow down from Rhino to the core, and finished pixels flow back up to the UI. Material picks from the library travel back over the same link, so Rhino's .3dm file always holds the full design.

## Rhino plugin and live sync

The plugin is a thin C# RhinoCommon plugin. It reads changes from Rhino's ChangeQueue and streams them to the app. The .3dm file stays the single source of truth: materials picked from the library are written back into the document as Rhino PBR materials.

- **Change tracking:** RhinoCommon's `ChangeQueue` already delivers render meshes, block instances, materials, lights and environment changes incrementally. It is the same mechanism Rhino's Raytraced mode uses (https://developer.rhino3d.com/guides/rhinocommon/render-engine-integration-changequeue/). M0 confirms that it works outside a viewport display mode.
- **Transport:** a named pipe on Windows, or a Unix socket on Mac, carries small control messages. Mesh buffers travel through memory-mapped files. Meshes are keyed by content hash, so unchanged geometry is never sent twice.
- **Shared protocol:** a `Rhiscape.Protocol` C# library is used by both the plugin and the app, so the two can never disagree on the message format.
- **Camera:** it follows Rhino's active viewport by default. A lock button freezes the shot while you keep modelling.
- **Rhino versions:** one codebase, built for both Rhino 8's and Rhino 9's .NET runtimes.
- **In Rhino itself:** one toolbar button, Open Rhiscape. No panels; everything else lives in the app.

## Render core: Cycles, Embree, OIDN

The render core is `rhiscape-core`, a native C++ library that wraps Cycles and Intel's denoiser (OIDN) behind a small C API, called from the C# app. It follows the pattern of McNeel's CCSycles wrapper (https://github.com/mcneel/CCSycles). We pin one Cycles version and only upgrade on purpose, because its C++ API is undocumented and changes between releases (https://developer.blender.org/docs/features/cycles/standalone/).

| GPU | Cycles backend | Ray tracing |
| --- | --- | --- |
| AMD (dev machine: Radeon 8060S, gfx1151) | HIP | HIP RT on RDNA2+ |
| NVIDIA | CUDA / OptiX | RT cores |
| Intel Arc | oneAPI | Embree GPU |
| Apple Silicon | Metal | Hardware RT on M3 and later |
| Any CPU | CPU | Embree |

- **Embree** is used inside Cycles for the CPU path and Intel GPUs. Calling it directly is unnecessary, because it only finds where rays hit; it has no materials, lights or sampling.
- **Denoising:** OIDN 2.x on the GPU (CUDA, HIP, SYCL, Metal), guided by albedo and normal passes, with the CPU as fallback.
- **Progressive rendering:** while the camera moves, it renders at reduced resolution, about 1 sample per pixel, denoised. Once the camera stops, it refines at full resolution with adaptive sampling. The light tree keeps scenes with many lights affordable.
- **Strix Halo.** The [Blender benchmark](bench/2026-12-12-rhino-project-blender.md) confirmed HIP, HIP RT and GPU OIDN on the 8060S. Use HIP with BVH2 for interactive rendering. Building the HIP RT acceleration structure took several seconds on a project with many small objects.

## Look pipeline and presets

The look pipeline is where Rhiscape differs from Rhino's Raytraced mode, which also runs on Cycles. It turns the raw linear render into a finished image, and the same C++ code runs for the preview and the export, so what you see is what you export.

Its stages, in order:

1. Exposure: automatic from the image's luminance, plus an EV offset
2. White balance in Kelvin
3. Haze and aerial perspective, driven by the depth pass
4. Gentle glare on bright highlights
5. AgX tone mapping through OpenColorIO, using the same view transform as Blender
6. A per-look contrast and saturation curve
7. Film grain and a light vignette, both off by default in diagram modes

A preset changes light and look together. You pick a preset, then adjust only time of day and exposure.

| Preset | Light | Look |
| --- | --- | --- |
| Overcast soft (default) | Overcast HDRI | Low contrast, neutral 6500 K |
| Morning sun | Physical sun and sky, from Rhino's location | Clean, slightly warm |
| Golden hour | Low sun, physical sky | Warm, haze and glare on |
| Gallery white | Soft studio HDRI, interior portals | High key, neutral |
| Dusk interior | Blue-hour sky, Rhino lights on | Warm interior against cool exterior |

The names and settings above are starting points. Tuning them against real projects is the main design task of v1.

## Diagram modes

All four diagram modes come from the same Cycles render, so there is no second engine to maintain. Cycles already writes AO, normal, depth, object-ID and material-ID passes. Each mode is a different way of combining them in the look pipeline.

| Mode | Built from | Notes |
| --- | --- | --- |
| Clay + AO | Override every material with matte white or grey, soft sky light, AO pass | Glass can stay transparent; the classic physical-model look |
| Line + AO + flat colour | Edges found in the ID, normal and depth passes; flat fill per Rhino layer colour; AO multiplied over | For programme and zoning diagrams. Later: exact Rhino edges and silhouettes sent as vectors |
| Paper / grain | Any mode above × a CC0 paper scan, grain and a soft gradient sky | The collage look common in architectural diagrams |
| Muted material | The photo render, desaturated, with lifted shadows and flat overcast light | Sits between a diagram and a photo |

Every mode can export with a transparent background, with shadows on or off, and as separate passes for Photoshop or Illustrator.

## Materials and library

Rhino's own materials render faithfully, and a small library adds tasteful defaults. Every material ends up as a Rhino material in the .3dm, so files stay portable.

- **Translation:** Rhino PBR maps to Cycles' Principled BSDF: base colour, metallic, roughness, specular, transmission and IOR, clearcoat, sheen, subsurface, emission, alpha, and bump, normal and displacement maps. Rhino's Plaster, Paint, Plastic, Metal, Glass and Gem types map to tuned presets. Texture mapping channels come through the ChangeQueue.
- **Library (v1):** about 30 materials built from CC0 scans on Poly Haven and ambientCG. The set covers oak, walnut and ash; travertine, terrazzo and marble; board-formed and polished concrete; brushed steel, brass and aluminium; linen, wool and velvet; lime plaster; tiles; clear, frosted and fluted glass; and water. Each is authored at real-world scale and checked under the five presets.
- **Apply:** drag a material from the app onto an object or a layer swatch. The plugin writes a Rhino PBR material and assigns it.
- **Sanity checks:** albedo above about 0.9 makes global illumination look washed out, so Rhiscape warns and offers a clamp. It also spots single-surface glass and treats it as thin-walled, and flags textures without a real-world scale.

## Lighting and environment

The [0.0.2 lighting guide](lighting.md) describes what runs today. It keeps the Overcast soft startup preset and makes Rhino sun tracking optional.

By default, light comes from Rhino's own Sun settings (location, date, time, north), rendered as a Cycles sun lamp under a physical sky. A curated HDRI is one click away.

- **Sun and sky:** a physical sky model whose colour and brightness follow sun altitude, so morning, noon and dusk look right without any tuning.
- **HDRIs:** 6 to 8 CC0 HDRIs from Poly Haven, covering overcast, clear noon, golden hour, dusk, soft studio and neutral interior. One slider rotates the HDRI.
- **Ground:** taken from Rhino's ground plane, with a shadow-catcher option for transparent-background exports.
- **Interiors:** light portals are placed automatically on window openings, found from glass objects or layers named like *Glass* or *Glazing*. Portals cut noise in daylit interiors, which is where Enscape-style lighting most often looks flat.
- **Artificial light:** Rhino's point, spot, rectangular and linear lights are translated. IES profiles are a Should for v1.
- **Exposure:** automatic, with an EV offset. Each preset sets its own white balance.

## App UI and UX

The app is an Avalonia (C#) window where the image takes almost all of the space. The default view shows about 8 controls, and everything else is hidden until you ask for it.

- **Left rail:** Mode (Photo, Clay, Line, Paper, Muted), a preset grid with thumbnails, a time-of-day slider, and an exposure slider.
- **Right drawer, closed by default:** the material library, and Advanced (samples, resolution scale, per-pass toggles).
- **Bottom bar:** sync status, camera lock, and Export (resolution and format).
- **First run:** opens in Photo mode with the Overcast soft preset, with no dialogs or account sign-in.
- **Per view:** mode, preset and look are saved per Rhino named view, in the .3dm's user data. Reopening a project brings back the same images.
- **Image display:** the core writes into a pixel buffer that the app shows as a bitmap. That is fast enough for stills-first progressive rendering; GPU interop can come later if needed.

## Platforms, build and distribution

Windows on AMD is the first-class target, because that is the dev machine. NVIDIA and Mac are built in CI on every commit and tested by community testers or rented cloud machines before each release.

**Repository layout**

- `core/`: C++, with Cycles, OIDN, the look and diagram stage, and the C API (CMake)
- `app/`: the Avalonia C# app
- `plugin/`: the RhinoCommon C# plugin
- `protocol/`: shared C# message types
- `assets/`: CC0 materials, HDRIs and paper scans, each with a licence manifest

**Build**

- Use Blender's precompiled dependency bundles, so we never build OpenImageIO, OpenColorIO or similar libraries ourselves.
- Precompile the GPU code ahead of time: CUDA/OptiX binaries, and HIP binaries for RDNA2, RDNA3 (including gfx1151) and RDNA4. Metal compiles on the user's machine, so its cache is warmed during install.
- GitHub Actions builds on Windows and macOS runners. CI only checks that everything compiles; GPU smoke tests run by hand.

**Distribution**

- **Rhino plugin:** Rhino Package Manager (Yak).
- **App:** a signed Windows installer and a notarised macOS .dmg, with updates checked against GitHub Releases.
- **Cost:** Mac notarisation needs an Apple Developer account (US$99/year). Windows signing needs a code-signing certificate or service.

## Licensing

Rhiscape's own code is MIT, kept private until v0 and public after. Every dependency allows that, provided we ship their licence and NOTICE files in the app's About screen and in the installer.

| Component | Licence |
| --- | --- |
| Cycles | Apache-2.0 |
| Open Image Denoise | Apache-2.0 |
| Embree | Apache-2.0 |
| OpenImageIO | Apache-2.0 |
| OpenColorIO | BSD-3-Clause |
| Avalonia | MIT |
| OptiX | NVIDIA SDK licence; headers used at build time, as Blender does |
| Materials, HDRIs, paper scans | CC0 (Poly Haven, ambientCG) |

**Name caution:** "Rhiscape" blends Rhino (a McNeel trademark) with Enscape (a Chaos trademark). That is fine as a private working name, but it should be checked, or replaced, before the public release. Descriptions should say "for Rhino" rather than imply an official product.

## Risks and mitigations

The two biggest risks are the effort of embedding Cycles and a solo developer's limited time. The M0 spike exists to retire the first one early.

| Risk | Likelihood | Impact | Mitigation |
| --- | --- | --- | --- |
| Embedding and building Cycles takes far longer than planned | High | High | Pin one version, follow CCSycles and RhinoCycles, use Blender's prebuilt libraries; M0 proves the chain before any other work |
| One developer, limited time | High | High | Strict scope: v0 is diagram modes only; Claude writes boilerplate and tests |
| HIP, HIP RT or OIDN gaps on gfx1151 under Windows | Medium | High | Week 1 test in Blender itself; fall back to HIP without HIP RT, then to CPU via Embree with OIDN on the CPU |
| No NVIDIA or Mac hardware for testing | High | Medium | CI compile checks, community testers, rented cloud GPUs before releases |
| Too little difference from Rhino's Raytraced mode | Medium | High | Put the effort into looks, presets, diagrams and UX; publish side-by-side comparisons |
| Material translation edge cases (legacy, custom, mapping) | Medium | Medium | A test corpus built from real projects; a visual regression test per material type |
| Sync is slow on large models | Medium | Medium | Content-hashed meshes, memory-mapped transfer, block instancing |
| Trademark objection to the name | Medium | Low | Check before the public release; have a fallback name ready |

## Roadmap and milestones

The diagram modes ship first, as v0, and become the public MIT release. The photo mode follows as v1. Durations are estimates for one developer working with Claude.

[Roadmap: M0 spike weeks 1–4 → gate "Go/no-go" (Cycles renders a live Rhino scene on the Strix Halo) → v0 diagram modes, months 1–4 → gate "Public MIT release" (four diagram modes, export, installers) → v1 photo mode months 4–10 (look pipeline, presets, materials library, portals) → gate "v1 release" (preferred over Raytraced in blind side-by-side) → v1.x after month 10 (IES, vector edges, ghosting, Grasshopper later)]

Each gate's condition must be true to pass. "Preferred over Raytraced" means that, in a blind side-by-side test, people pick Rhiscape's image over Rhino's own Raytraced render of the same scene.

The [v0 implementation notes](v0.md) cover the four diagram modes, PNG and EXR export, Windows packages, measured performance and remaining release work.

The [private 0.1.0 candidate](photo.md) adds the Photo workflow, material assignment and settings per view. The public release and human comparison gates remain open.

**M0 checklist**

**Go, 12 December 2026.** The [initial audit](implementation-audit.md) and
[published-app measurements](bench/2026-12-12-m0.md) support keeping this architecture.

- [x] Week 1 — [Render an exported Rhino project in Blender 5.2 LTS with HIP, HIP RT and OIDN](bench/2026-12-12-rhino-project-blender.md)
- [x] Week 1: build Cycles from source on Windows with HIP, using Blender's precompiled libraries
- [x] Week 2: `rhiscape-core` C API that creates a session, adds a mesh, sets the camera and renders into a buffer
- [x] Week 2: an Avalonia window that shows that buffer
- [x] Week 3: Rhino plugin that runs a ChangeQueue outside a display mode and sends meshes and the camera over a named pipe
- [x] Week 4 — Live edits updated all three fixtures and the [recovery checks](bench/2026-12-12-m0.md#recovery-and-freshness) passed.

## Decisions log

Every decision below was made on 2026-12-11.

| Decision | Why |
| --- | --- |
| Still-image quality over real-time frame rate | Lighting quality matters more than 60 fps; a path tracer plus a denoiser is far less engineering than hybrid real-time GI |
| Separate window, not a Rhino viewport display mode | Own UI, own GPU pipeline, easier Mac support |
| Cycles as the core, not a custom engine or Embree alone | Mature path tracer with all GPU backends; Embree only finds ray hits |
| Diagram modes built from Cycles passes | One engine to maintain |
| Avalonia (C#) for the UI, C++ core behind a C API | Same language as the plugin; cross-platform |
| Rhino 8 and 9; no Grasshopper | Covers most offices; Grasshopper deferred |
| No entourage library in v1 | Focus on light and materials |
| Private until v0, then MIT | Ship something that works before opening up |

## Open questions

- [ ] Is "Rhiscape" safe to use publicly, or do we pick another name before v0 goes public?
- [x] The [M0 test corpus](bench/2026-12-12-m0.md#how-the-check-works) uses local copies of a glazed house and a repeated-block tower.
- [ ] Who can test on NVIDIA and Apple Silicon before v0 (colleagues, a community, or cloud machines)?
- [x] Cycles 5.2.3, [pinned with the dependency bundle](cycles-build.md).

## Context not in the doc

- Developer: one architect/interior designer, C# and C++ both fine, building with AI assistance.
- Dev machine: Windows 11 on AMD Strix Halo (Radeon 8060S iGPU, gfx1151, large unified memory). No NVIDIA or Mac hardware.
- Name under discussion: "Poché" is the current suggested replacement for "Rhiscape".
