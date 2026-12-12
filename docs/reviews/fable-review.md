# Review: Rhiscape design doc and plan

Reviewer: Fable (independent sub-agent review), 12 Dec 2026. Claims marked *(unverified)* come from my own knowledge and were not confirmed by a source in this pass.

**Verdict:** the engine choice is sound, but the sequencing is backwards. The plan ships its least differentiated part first, promises five GPU backends it can test one of, and measures success against the wrong competitor. Fix the order and cut the platform matrix before M0 starts.

## 1. Five biggest problems, ranked

**1. v0 is the weakest possible first release.** The stated differentiator is the look pipeline and presets, and both are deferred to v1 at month 10. What ships publicly at month 4 is clay, line and paper modes. Rhino already has Arctic (clay + AO), Pen, Technical and Monochrome display modes built in, at real-time speed and with true vector edges. Screen-space edges from ID, normal and depth passes will be aliased, will miss edges between same-ID coplanar faces, and will look worse than Rhino's own lines. The risk table worries about "too little difference from Raytraced" but not about too little difference from Arctic and Pen, which is the comparison v0 actually faces.

**2. The platform matrix is untestable by one person.** N1 makes OptiX, HIP, oneAPI, Metal and CPU all Must; the doc also promises Mac, Rhino 8 and 9, signed installers and notarisation. The developer owns one AMD iGPU. Most architects' workstations are NVIDIA, so the backend most users will run is the one never run before release. The plan page even moves "NVIDIA and Mac testing" to v1.x after month 10, six months after the public release. Three months for v0 including installers and four unseen backends is not credible.

**3. The Cycles pin has an unacknowledged conflict.** The doc says "follow CCSycles" and "pin the version in Blender's current LTS". Those are different versions: Rhino 9 moved to Cycles 4.4, while the current LTS is Blender 5.2 (July 2026). The older version makes McNeel's wrapper reusable; the newer one is more likely to have working kernels and drivers for gfx1151. Following CCSycles on a 5.2 codebase means porting about two years of API drift alone, which is exactly the work McNeel described as extensive.

**4. Missing requirements that architects will hit in the first hour.**
- Clipping planes and section cuts (Cycles has no native clipping; RhinoCycles works around it *(unverified)*).
- Parallel and two-point perspective cameras. Diagrams are mostly axonometric.
- Curves, annotations, hatches and text, which are invisible to a path tracer but central to diagrams.
- Batch export of all named views, the feature that makes per-view settings (F10) worth having.
- Rhino procedural textures, WCS box mapping, decals, linked blocks.
- Any entourage route. Excluding a library is fine; having no way to place a cut-out person or a tree is not. Exteriors without vegetation look unfinished.
- Navigation feel. Enscape users expect to walk around. 1 spp denoised at reduced resolution on an iGPU is a slideshow of smears, and the doc sets no target for it.

**5. Success criteria are weak, and two requirements contradict the hardware.**
- "Preferred over Raytraced in a blind test" is the wrong bar. Users compare against Enscape, D5 and Twinmotion, and the last two are free for most small offices.
- No sample size or threshold is given for the blind test.
- F2 (denoised preview in about 1 s) and N2 (first image in 10 s) are unmeasured on any machine.
- N3 ("no GPU kernel compile on first launch") is likely unachievable as written: Metal compiles on the user's machine (the doc admits this), and OptiX and oneAPI also build and cache kernels on first use in Blender *(unverified)*.
- The doc and the plan page disagree on gates (see section 5).

## 2. Alternatives not weighed, with verdicts

| Alternative | Verdict |
| --- | --- |
| **Drive Rhino's own Cycles** (plugin sets up Rhino Render / Raytraced, applies looks through Rhino's post-effect pipeline or on the returned HDR buffer) | Not weighed at all. Use it as the look prototype and consider shipping it as v0. It removes the Cycles build, kernels, installers and material translation in one move. Rhino's built-in engine already runs on Metal, NVIDIA and AMD HIP. The cost is less control over sampling and passes. |
| **Blender headless as the render backend**, as a separate process | Dismissed without mention. Gives every backend, maintained kernels, AgX, compositor and Line Art for free. GPL stays at arm's length across a process boundary, but the optics, a 400 MB dependency and slower sync are real. Verdict: right to reject for the product, wrong not to use for prototyping. |
| **Cycles through its Hydra render delegate** | A documented interface instead of an internal C++ API, but it drags in USD and must match exact USD versions. Verdict: no. |
| **Hybrid real-time engine** (own Vulkan RT, Filament, Godot) | Correctly rejected for a solo developer. Accept the consequence: this is a stills tool, so stop positioning it as an Enscape replacement. |
| **In-process panel inside Rhino** instead of a separate app | Removes IPC, the protocol library and the second installer. Risks DLL clashes with Rhino's own Cycles, OIDN and TBB copies, and a crash takes Rhino down. Verdict: the separate process is right; record this reason in the decisions log. |
| **Line work from Rhino itself** (ViewCapture of Pen/Technical at the same camera, or Make2D-style vectors, composited over the Cycles shading) | Should replace pass-based edge detection in v0, not arrive "later". It is less work and looks better. |

## 3. Concrete improvements

1. **Reorder the roadmap.** v0 = one excellent default image: Photo mode with Overcast soft, AgX, auto exposure, plus Clay. Line and paper modes follow, built on Rhino's own edges.
2. **Add a week 0 with no C++.** Render the three corpus scenes in Rhino Raytraced and Blender, apply the look pipeline in Blender's compositor, and run the blind test against Enscape and D5 defaults immediately. If people do not prefer the look, nothing downstream matters.
3. **Make M0 measure, not just demonstrate.** Record on the Strix Halo: time to first pixel, 1 spp + denoise latency at 1080p, BVH build time on a 5–10 million triangle model, and ChangeQueue time with 2,000 block instances. Write kill thresholds before starting.
4. **Decide the Cycles pin in M0 week 1** by building both 4.4 and 5.2, and choose on evidence.
5. **Cut the matrix.** v0 and v1: Windows only, with HIP, OptiX and CPU. Metal and oneAPI become community-maintained targets. Change N1 accordingly.
6. **Buy NVIDIA hardware.** A used RTX card in an eGPU enclosure or a second-hand PC costs less than one week of blind debugging.
7. **Reuse RhinoCycles' material translation** (Apache-2.0) for F6 rather than deriving it again.
8. **Go public at the M0 gate, not at v0.** The plan depends on community testers for three backends and cannot recruit them from a private repo. Open-source status may also qualify for free code-signing programmes *(unverified)*.
9. **Rewrite the gates with numbers:** for example, at least 20 architects, three scenes, 70% preference over Enscape and D5 defaults; N2 measured on a named mid-range laptop; N3 reworded to "the CPU image appears at once while GPU kernels load, with progress shown".
10. **Add the missing Musts:** clipping planes, parallel and two-point cameras, batch export of named views, and a cut-out entourage path.

## 4. What to keep

- Stills over frame rate, and Cycles over a custom engine.
- The .3dm as single source of truth, with library materials written back as Rhino PBR.
- Testing HIP in Blender itself before writing code.
- Presets that change light and look together, and the limit of about 8 controls.
- Content-hashed meshes over memory-mapped files, and block instancing.
- AgX through OCIO, shared between preview and export.
- CC0-only assets with a licence manifest, and the trademark caution on the name.
- The honest risk table and the explicit non-goals.

## 5. Factual checks

- **Enscape price: correct.** Solo is US$574.80 a year ([Chaos](https://www.chaos.com/enscape/buy-online)).
- **"Costly" premise is incomplete.** Twinmotion is free under US$1M revenue ([Twinmotion](https://www.twinmotion.com/en-US/license)); D5 has a free Community version with a free Rhino LiveSync, Windows only ([D5](https://d5render.com/download)).
- **Rhino 9 has shipped.** Service Release 1 was announced on 4 Dec 2026 ([McNeel forum](https://discourse.mcneel.com/t/rhino-9-service-release-available/225468.md)). The plan's source link still describes the WIP.
- **Raytraced is a stronger baseline than implied.** Rhino 9 uses Cycles 4.4 ([McNeel forum](https://discourse.mcneel.com/t/render-engine-update-in-rhino-9-wip/214303)), runs on AMD HIP ([Rhino features](https://rhino3d.com/features/rendering)), and a node material editor is in progress ([McNeel forum](https://discourse.mcneel.com/t/cycles-and-a-new-node-material-editor-for-rhino-v9/206396)).
- **"Current Blender LTS" is 5.2** ([Blender](https://www.blender.org/releases/5-2/)), not the 4.4 line CCSycles tracks.
- **.NET targets differ more than "two runtimes" suggests.** McNeel's guide says to target .NET 10 for Rhino 9 and calls .NET Framework deprecated there, while the RhinoCommon package still targets net8.0 and net48 ([guide](https://developer.rhino3d.com/guides/rhinocommon/moving-to-dotnet-core/), [forum](https://discourse.mcneel.com/t/rhinocommon-nuget-target/220948)). Test the plugin load in M0.
- **HIP RT:** out of experimental since Blender 4.4 ([release notes](https://developer.blender.org/docs/release_notes/4.4/cycles/)). Fine.
- **gfx1151 in Blender on Windows: unconfirmed.** I found no official statement that Blender ships kernels for it; ROCm support is not the same thing. AMD's HIP SDK notes report about 20% lower performance on Strix Halo with the HIP 6 runtime on some drivers ([AMD](https://rocm.docs.amd.com/projects/install-on-windows/en/docs-7.2/about/releasenotes.html)). An older Ryzen iGPU failed for exactly this missing-kernel reason ([Blender issue](https://projects.blender.org/blender/blender/issues/103260)).
- **OIDN on the 8060S GPU: unconfirmed.** Intel's requirements list only discrete RDNA2 (Navi 21) and RDNA3 ([Intel](https://www.intel.com/content/www/us/en/developer/articles/system-requirements/oneapi-rendering-toolkit-oidn/2024.html)); 2.4 added gfx1152, not gfx1151 ([release notes mirror](https://newreleases.io/project/github/RenderKit/oidn/release/v2.4.0)). Blender once disabled OIDN on AMD GPUs outright ([Blender PR](https://projects.blender.org/blender/blender/pulls/119476)). Plan for CPU denoising on the dev machine.
- **Licences:** Cycles and CCSycles are Apache-2.0 ([CCSycles](https://github.com/mcneel/CCSycles)). Two items to audit *(unverified)*: Blender's precompiled library bundle includes libraries under other licences, so link only what Cycles needs; and Blender's AgX OCIO config has its own licence file to check before shipping.
- **Light portals** in Cycles help environment light only, not the sun *(unverified)*, and detection by layer name is fragile. F9 will do less than the doc suggests.
- **Doc and plan page disagree:**
  - v0 has four diagram modes in the doc, three on the page (Muted moves to v1.x).
  - The month-4 gate is "four modes, export, installers" in the doc and "3 real projects render clean" on the page.
  - The M0 gate is worded differently in each.
  - v1.x holds IES and vector edges in the doc, and NVIDIA and Mac testing on the page.
