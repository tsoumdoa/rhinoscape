# M0 week-1: a real Rhino project in Blender 5.2, HIP / HIP RT + GPU OIDN

Date: 2026-12-12. This closes the design-doc week-1 item "export a real Rhino project to the
current Blender LTS and render it with HIP, HIP RT and OIDN on the Strix Halo". Same machine,
driver and Blender build as [2026-12-12-strix-halo.md](2026-12-12-strix-halo.md)
(Radeon 8060S gfx1151, driver 32.0.32029.2010, Blender 5.2.2 LTS `d13f752e3b9c`).
Raw numbers: `tools/bench/results/2026-12-12-rhino-project.json`.

## Verdicts

| Question | Answer |
|---|---|
| Does a real Rhino 8 project render on HIP? | **Yes.** rc=0, no error lines, precompiled `kernel_gfx1151.fatbin.zst`, `Using BVH2 layout.` |
| On HIP RT? | **Yes.** `kernel_rt_gfx1151.hipfb.zst` loaded, `Using HIPRT layout.`, report says `Hardware Ray-Tracing: On` |
| GPU OIDN used? | **Yes, in every render.** `has_oidn_gpu_devices() == True`; report says `Denoising on: AMD Radeon(TM) 8060S Graphics (HIP)` |
| Is HIP RT usable for this model as exported (one object per Rhino object)? | **No, not interactively.** Its BVH build takes **6.3–6.7 s per render** (11.0 s cold) for 2,247 small objects, against 0.25 s for BVH2. Path tracing itself is about 20% faster |
| Does merging objects fix it? | **Yes.** Joined per material (27 objects, same 88,884 triangles) the HIP RT build drops to 0.35–0.40 s; BVH2 drops to 0.18 s |
| 1080p 1 spp + GPU OIDN under 1 s? | **HIP: yes, 0.72–0.73 s warm** (0.45–0.46 s merged). HIP RT: only merged (0.69–0.70 s) |

## What this means for M0

1. Confirms the strix-halo verdict on real geometry: **HIP (BVH2) + GPU OIDN is the interactive default.**
2. **HIP RT's cost scales with object count, not triangle count.** A Rhino model is thousands of
   small objects; the per-object acceleration structure build dominates (about 2.8 ms per object here).
   If HIP RT is ever enabled (final renders), the scene sync should batch static meshes
   (for example per material or per layer) or the cost must be checked against a persistent session,
   where unchanged objects are not rebuilt.
3. Merging also helps BVH2 (sync 0.25 → 0.18 s). Worth keeping in mind for the plugin export,
   but not required for HIP.

## Model (anonymised)

A local Rhino 8 architectural project: a single-storey house with its site plate, fences and garden,
about 18 × 14 × 6 m, 39.6 MB `.3dm`, millimetres.

| | |
|---|---|
| objects in file | 2,249, all Breps; 35 layers, 27 materials, no blocks |
| exported | 2,247 objects (2 Breps had no cached render mesh and were skipped, not re-meshed) |
| triangles / vertices | 88,884 / 107,485 (Rhino's saved render meshes, quads split) |
| export time | 0.65 s (`rhino3dm` 8.35.0 read 0.28 s) |
| Blender scene build | 0.27 s (0.16–0.21 s merged) |
| Cycles device memory | about 385 MB system-memory peak after device sync (similar for all configs) |
| Blender process peak working set | about 1.1 GB per-object, 0.87 GB merged |

## Timings (seconds)

Every render is a new Cycles session (`use_persistent_data=False`), so "wall" includes a full
scene sync + BVH build. 720p = 1280×720, 1080p = 1920×1080. OIDN on the GPU, prefilter ACCURATE,
quality HIGH, albedo + normal passes. PT, denoise and sync+BVH come from Cycles' render report.

| config | first image (launch → 720p 1 spp) | 720p 1 spp (cold) | 720p 4 spp | 1080p 1 spp ×3 | PT 1080p | denoise 1080p | sync+BVH (warm) |
|---|---|---|---|---|---|---|---|
| HIP, per-object | 2.93 | 1.08 | 0.67 | 0.93 / 0.73 / 0.72 | 0.031–0.033 | 0.20–0.23 | 0.25–0.26 |
| HIP RT, per-object | 13.74 | 11.77 | 6.72 | 6.79 / 7.02 / 7.12 | 0.025–0.026 | 0.19–0.22 | 6.29–6.65 |
| HIP, merged per material | 3.39 | 0.64 | 0.37 | 0.50 / 0.46 / 0.45 | 0.030–0.031 | 0.19–0.22 | 0.18 |
| HIP RT, merged per material | 2.50 | 0.84 | 0.54 | 0.68 / 0.70 / 0.69 | 0.027–0.028 | 0.20–0.23 | 0.35–0.40 |

"First image" includes Blender startup (about 2 s). HIP RT per-object 720p 1 spp spent 11.0 s in
sync+BVH (cold); in the log, the gap is between `Total 2249 meshes.` and `Using HIPRT layout.`
4 spp is faster than the 1 spp cold render because the first render pays kernel load and OIDN init.

Contention: low. Other-process CPU averaged 3–14% per config (Defender, another Rhino 8 instance
idle at under 4%, the agent host). GPU numbers on this iGPU moved ±20–100% under load in the earlier run,
so treat small differences (under ~0.1 s) as noise. The HIP RT build gap (25×) is not noise; it reproduced
in two runs (6.1–6.6 s per render in a first, unrecorded run).

Device lines are identical to the strix-halo report; from this run (HIP RT):
```
cycles           | Testing for pre-compiled kernel ...\cycles\lib/kernel_rt_gfx1151.hipfb.zst.
cycles           | Using precompiled kernel.
cycles           | Using HIPRT layout.
                 | Path tracing on: AMD Radeon(TM) 8060S Graphics (HIP) [HIP_AMD Radeon(TM) 8060S Graphics_0000:c4:00]
                 |                      Hardware Ray-Tracing: On
                 | Denoising on: AMD Radeon(TM) 8060S Graphics (HIP) [HIP_AMD Radeon(TM) 8060S Graphics_0000:c4:00]
```

## How it was exported

No Rhino and no plugin: `tools/bench/rhino_export.py` reads a **temporary copy** of the `.3dm` with
`rhino3dm` and writes the render meshes Rhino cached in the file to a `.npz` (numbers only; no names
or paths). `bench_rhino_render.py` builds one Blender mesh per Rhino object (or one per material with
`--merge-by-material`), one Principled material per Rhino material (diffuse colour, transparency →
transmission, shine → roughness), the same sun + physical sky and AgX as the synthetic fixtures,
and a fitted 3/4 camera from the south-east.

## How to reproduce (opt-in)

```powershell
cd tools\bench
python -m pip install rhino3dm numpy psutil
python run_rhino_bench.py --source <path\to\model.3dm> --results results\<date>-rhino-project.json --merge-by-material
#   --devices HIP,HIPRT  --spp 1,4  --latency-repeats 3   (defaults)
#   --save-images --keep  to look at renders and logs (left in a temp dir, printed at the end)
```
Nothing runs without `--source`. The source is only copied; the copy, export, logs and renders live in
a fresh temp directory that is deleted afterwards unless `--keep`. Blender runs with
`--factory-startup`, so device preferences are not saved. Runtime for the four configs: about 70 s,
GPU busy for about 60 s of it.

## Not measured / limitations

- **Not the real plugin export.** Geometry is Rhino's cached render meshes read by rhino3dm, so the
  mesh density is whatever the file was saved with. Two Breps without a cached mesh were skipped.
  Normals are not exported (flat shading); that does not change timing materially.
- **Materials are approximate**: no textures, no Rhino 8 render-content (PBR) parameters, no decals.
  Glass is Principled transmission.
- **Camera and lights are synthetic**: rhino3dm returned default top views for the file's named views,
  so the camera is fitted to the bounding box. Rhino's sun and lights are not used. No ground beyond
  the model's own site plate.
- Blender, not the packaged app; no persistent (interactive) session timing. Each config was run once
  (three 1080p repeats inside it).
- Renders were inspected visually (the house, roof, fences and garden render as expected) but are not
  committed.
