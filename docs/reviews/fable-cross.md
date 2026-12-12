# Cross-review: Fable on Fable vs Astra

Fable, 12 Dec 2026. Web checks in this pass are cited; anything else is my judgement.

## 1. Where both reviews agree

These are the highest-confidence changes.

- **Pass-based line work will fail.** Edges from ID, normal and depth passes miss coplanar seams and alias. The Blender manual confirms that the Z, Position, Object Index and Material Index passes are not anti-aliased ([Blender manual](https://docs.blender.org/manual/en/4.5/render/layers/passes.html)).
- **Rhino's own display modes are the baseline to beat**, and possibly the line source to use.
- **The platform matrix must shrink** to Windows and backends someone has actually run.
- **Rendering in Blender proves little about the shipped app.** HIP RT and OIDN on gfx1151 are unconfirmed, so CPU denoising is the working assumption.
- **The gates need numbers**, and "preferred over Raytraced" is not enough.
- **The doc and the plan page contradict each other** on what v0 contains.
- **The licence table is too short**: audit the real shipped DLLs and the OCIO config.
- **Portals, the library and write-back are deferrable.**
- **Keep** stills-first, the .3dm as source of truth, the small UI and one shared look implementation.

## 2. Where we disagree

**Sequencing (the main conflict). I now side with Astra on order, with two conditions.**
I said to ship one excellent photo look first. Astra said to ship a narrow Windows diagram v0. Astra is right, because photo-first puts the widest and least certain surface in the first release: material translation, textures, lighting, and denoise latency on an iGPU whose GPU denoiser is unconfirmed. Clay needs only geometry, instances, camera and sky light, which is the sync core every later mode depends on. My conditions:

1. Lines come from Rhino, not from passes, and the look stage (AgX, auto exposure) ships in v0, because it is cheap and is the differentiator.
2. The Arctic/Pen capture baseline is tested first. If the pilot offices accept it, a Cycles diagram v0 has no reason to exist, and the plan reverts to my photo-first order.

**Adoption gate. Astra's is better.** My gate was 20 architects and 70% blind preference. That measures a preset. Astra's gate measures a job: an unprepared office file, export, edit, reopen, reproduce. Use the task test as the gate and keep a small blind look test as a secondary check.

**Hosts and backends. Split decision.** I accept Rhino 8 or 9 first, whichever the pilot offices run, and not both. I reject "AMD and CPU only". Astra wants three offices recruited now, and their workstations are mostly NVIDIA, so the pilot would run on the CPU fallback. OptiX has to be in the pilot, which means buying a used RTX card.

**"Five looks from one render". Astra is right.** Clay overrides materials and Muted changes the light, so they are separate renders sharing a scene and camera.

## 3. What I missed, and what Astra got wrong

**Missed, and now agree with:**

- **Sync correctness.** A stale wall after undo is worse than a disconnect. Add a protocol-version handshake, session identity, revisioned deltas, and a fresh snapshot on any gap. Test nested mirrored blocks, undo, document switching and killing the app mid-update, each compared against a fresh load.
- **Benchmark the packaged app**, not Blender: record the actual render and denoise devices, the driver, peak memory, a cold install, and performance while Rhino shares the iGPU.
- **Clean-machine install** as an M0 exit test.
- **Print-size comparison** against an approved sheet in week 1.
- **N5 wording**: instances share mesh storage but still cost per-instance data.
- **EXR and PNG tested separately**, so "what you see is what you export" has a meaning.

**Where Astra is wrong or incomplete:**

- **The HIP matrix claim is true but rosier than the source.** gfx1151 is listed, but AMD's 7.1.1 page carries a deprecation warning against some gfx1151 rows, and the search summary could not tell which. Read the page for the exact SKU before relying on it ([AMD 7.1.1](https://rocm.docs.amd.com/projects/install-on-windows/en/docs-7.1.1/reference/system-requirements.html), [AMD latest](https://rocm.docs.amd.com/projects/install-on-windows/en/latest/reference/system-requirements.html)).
- **The LTS claim is right, the citation is wrong.** 4.5 LTS runs to July 2027 and 5.2 LTS to July 2028, but Astra linked the 2.83 page. 5.3 shipped on 10 Nov 2026, so 5.2 is already on critical fixes only ([Blender 5.2](https://www.blender.org/releases/5-2/), [endoflife.date](https://endoflife.date/blender)).
- **The ChangeQueue guide is labelled "Windows only"**, as Astra says ([McNeel](https://developer.rhino3d.com/guides/rhinocommon/render-engine-integration-changequeue/)). I did not verify the 2018 date. This is moot once Mac is cut.
- **Clipped sections are harder than Astra implies.** Cycles has no clipping; RhinoCycles adds its own ray adjustment, and users report clipped solids rendering as open shells with no cap ([forum](https://discourse.mcneel.com/t/cycles-clipping-plane-rendering-bug/130623), [forum](https://discourse.mcneel.com/t/clipping-section-on-raytrace-viewport/218425)). Astra's week-1 section test will fail unless cut faces come from Rhino. This also confirms a claim I had marked unverified.
- **Portals:** the manual says portals help sample the environment light ([Blender manual](https://docs.blender.org/manual/en/2.93/render/cycles/light_settings.html)). Whether they help the sun stays unconfirmed.

## 4. What I raised that Astra missed and still matters

- **Free competitors.** D5 and Twinmotion cost most small offices nothing, so price is not the pitch.
- **The Cycles pin conflict**: Rhino 9 uses 4.4, the LTS is 5.2. Astra says "pin commits" but not which line.
- **Missing Musts**: parallel and two-point cameras, curves and annotations, batch export of named views.
- **Go public at the M0 gate**, since testers cannot be recruited from a private repo.
- **N3 is unachievable as written**, and the .NET targets for Rhino 8 and 9 differ.
- **Week 0 with no C++**: prove the look in Blender's compositor before building anything.

## 5. Combined recommendation

**Top 8 changes, ranked**

1. Make v0 a Windows-only clay and line release, with lines and section cuts taken from Rhino.
2. Before M0, build the same sheets with Arctic/Pen capture; proceed only if offices find it lacking.
3. Recruit three offices now and gate each release on an unassisted task test on their files.
4. Specify the sync protocol: version handshake, revisioned deltas, resnapshot on gap, incremental-versus-fresh tests.
5. Cut N1 to HIP, OptiX and CPU; buy a used RTX card; one Rhino version first.
6. Benchmark the packaged app on the Strix Halo with written kill thresholds, assuming CPU denoise.
7. Choose the Cycles pin (4.4 or 5.2) in week 1 by building both, and reuse RhinoCycles' translation.
8. Go public at the M0 gate, and generate the licence inventory from the installer staging folder.

**Revised v0 scope**

- Windows, one Rhino version, HIP + OptiX + CPU.
- Clay + AO as the first-run mode; line from Rhino edges over Cycles shading.
- AgX and auto exposure applied; paper grain as an optional finish.
- Parallel and two-point cameras, clipping with Rhino-sourced cut faces, batch export of named views.
- No library, no write-back, no portals, no Muted, no Mac.

**Revised M0 checklist**

- Week 0: three fixtures chosen (glazed interior, repeated-block exterior, clipped axon); Arctic/Pen baseline sheets; look test in Blender.
- Week 1: build Cycles 4.4 and 5.2 with HIP; pick the pin; print-size comparison against an approved sheet.
- Week 2: packaged standalone build renders the same shot; record devices, memory, time to first image.
- Week 3: live sync with edit, undo, cancel, reconnect, each checked against a fresh load.
- Week 4: clean-machine install, one unassisted architect session, go/no-go against thresholds (first 720p image within 10 s; settled preview p95 within 1 s, else export-only).
