# M0 week-1 hardware benchmark: Strix Halo (Radeon 8060S, gfx1151)

Date: 2026-12-12. Measured in the installed Blender, not the packaged app. These numbers
show what Cycles 5.2 can do on this machine. They are not the M0 exit measurement.

## Verdicts

| Question | Answer | Evidence |
|---|---|---|
| Does Cycles HIP render on gfx1151? | **Yes.** All 3 fixtures × 6 configs rendered with rc=0 and no error lines | `Using precompiled kernel` for `kernel_gfx1151.fatbin.zst`; no runtime kernel compile |
| Is HIP RT selectable? | **Yes, it works** | `kernel_rt_gfx1151.hipfb.zst` loaded, `Using HIPRT layout.`, report says `Hardware Ray-Tracing: On` |
| Does HIP RT help? | **Not clearly.** Path tracing is 0–25% faster in most HIP RT vs HIP pairs, with one slower pair and a lot of noise under contention. Scene sync/BVH build is 2–4× slower (exterior: 0.6–1.3 s vs 0.2–0.3 s) | tables below |
| Is OIDN on the GPU available and used? | **Yes.** `has_oidn_gpu_devices() == True`; the render report says `Denoising on: AMD Radeon(TM) 8060S Graphics (HIP)` | verbatim lines below |
| GPU vs CPU OIDN, 1080p (warm) | GPU is about 7–10× faster: 0.19–0.32 s vs 1.9–2.7 s (ACCURATE/HIGH). With preview settings (FAST/BALANCED): 0.04–0.10 s vs 0.27–0.43 s | latency tables |
| Does 1 spp + denoise at 1080p fit ~1 s? | **On HIP + GPU OIDN, yes:** 0.26–0.77 s warm median per render, including a full scene re-sync (1.21 s in the single most contended rerun config, at 55% other load). With CPU OIDN at HIGH, no (2.2–3.5 s; up to 4.4 s under heavy contention). With CPU OIDN at preview quality, only partly: 0.65–1.67 s | latency tables |
| First image (process launch to 1280×720 1 spp denoised) | 2.6–5.2 s across the main run (up to 7.0 s in the more contended GPU rerun), including about 2.1–2.4 s of Blender startup. The M0 limit is 10 s | main table |

## What this means for M0

1. **HIP passes.** The 5.2 pin is fine for gfx1151 on driver 32.0.32029.2010: precompiled kernels,
   no JIT, and all fixtures render. Nothing here points to building Cycles 4.4.
2. **Change the denoise default to GPU OIDN on HIP, with CPU OIDN as the fallback.** m0.md
   currently assumes CPU denoising. The benchmark shows GPU OIDN works on gfx1151 and is the only path
   that fits the 1 s preview budget at 1080p. Keep CPU OIDN as the fallback, and at startup log the
   device that actually denoised (Cycles prints it in the render report; read it back).
   CPU OIDN also costs about 1.3–1.5 GB more process working set (2.1–2.3 GB vs 0.6–0.9 GB).
   GPU-side allocations are not in the working set, so treat the gap as approximate.
3. **Use HIP with BVH2 for the interactive path and leave HIP RT off by default.** Edits pay the BVH
   rebuild, and HIP RT's builder is the slow part on this iGPU. Re-test HIP RT for final
   (high-spp, static) renders, where path tracing was often 10–25% faster, on an uncontended machine.
4. **Preview denoise should use the viewport settings (prefilter FAST, quality BALANCED).**
   On GPU OIDN that cuts 1080p denoise from about 0.22 s to about 0.05 s.
5. **Budget note:** every timed render here rebuilds the Cycles session (`use_persistent_data=False`),
   so "wall" includes a full scene sync. A persistent interactive session pays only path tracing plus
   denoise per camera move: about 0.09–0.20 s at 1080p 1 spp on HIP + GPU OIDN (preview settings).

## Contention (read before trusting a single number)

Another workload was running throughout. Before each config, the top non-Blender processes were
**chrome.exe at 15–50% of the machine**, plus dotnet/VBCSCompiler, node, zig and Rhino.exe
from other agents. No Cycles C++ compile (cl.exe/ninja) was seen. Average "other" CPU load per
config was 17–36% in the main run, 12–46% in the preview run and 5–55% in the GPU rerun.
Every number here is **contended**. The effects:

- CPU path tracing and CPU OIDN share cores with that load, so CPU numbers are pessimistic.
- GPU numbers also moved. Exterior HIP + GPU OIDN 128 spp took 4.2 s in the main run (8% other load,
  the cleanest config) and 9.6 s in the rerun (36%; Chrome also uses the same iGPU). Expect ±20–100%
  on GPU timings under load. The verdicts did not change between runs.
- The GPU rerun (all HIP / HIP RT configs, 5 latency repeats) reproduced every verdict above.

## Machine and build

- CPU: AMD RYZEN AI MAX+ 395 w/ Radeon 8060S (16 cores / 32 threads), 63.6 GB visible RAM
- GPU: AMD Radeon(TM) 8060S Graphics, driver **32.0.32029.2010**; Cycles mapped-host-memory limit 59.65 GB
- OS: Windows 11 Pro 10.0.26300
- Blender **5.2.2 LTS**, build hash `d13f752e3b9c`, branch `blender-v5.2-release`, built 2026-09-15
- HIP SDK 6.2 and 6.4 installed at `C:\Program Files\AMD\ROCm` (Blender uses its own HIPEW plus the driver runtime)

## Verbatim device lines (`--debug-cycles`)

Device enumeration (every process):
```
cycles           | WARNING CUEW initialization failed: Error opening the library
cycles           | HIPEW initialization succeeded
cycles           | Found precompiled kernels
cycles           | Device has compute preemption or is not used for display.
cycles           | Added device "AMD Radeon(TM) 8060S Graphics" with id "HIP_AMD Radeon(TM) 8060S Graphics_0000:c4:00".
cycles           | Device with id "HIP_AMD Radeon(TM) 8060S Graphics_0000:c4:00" supports OpenImageDenoise.
cycles           | Mapped host memory limit set to 64,045,780,992 bytes. (59.65G)
```
HIP (BVH2) + GPU OIDN, interior:
```
cycles           | Testing for pre-compiled kernel C:\Program Files\Blender Foundation\Blender 5.2\5.2\scripts\addons_core\cycles\lib/kernel_gfx1151.fatbin.zst.
cycles           | Using precompiled kernel.
cycles           | Using BVH2 layout.
                 | Path tracing on: AMD Radeon(TM) 8060S Graphics (HIP) [HIP_AMD Radeon(TM) 8060S Graphics_0000:c4:00]
                 |                      Hardware Ray-Tracing: Off
                 | Denoising on: AMD Radeon(TM) 8060S Graphics (HIP) [HIP_AMD Radeon(TM) 8060S Graphics_0000:c4:00]
```
HIP RT + GPU OIDN, interior:
```
cycles           | Testing for pre-compiled kernel C:\Program Files\Blender Foundation\Blender 5.2\5.2\scripts\addons_core\cycles\lib/kernel_rt_gfx1151.hipfb.zst.
cycles           | Using precompiled kernel.
cycles           | Testing for pre-compiled kernel C:\Program Files\Blender Foundation\Blender 5.2\5.2\scripts\addons_core\cycles\lib/kernel_gfx1151.fatbin.zst.
cycles           | Using precompiled kernel.
cycles           | Using HIPRT layout.
                 | Path tracing on: AMD Radeon(TM) 8060S Graphics (HIP) [HIP_AMD Radeon(TM) 8060S Graphics_0000:c4:00]
                 |                      Hardware Ray-Tracing: On
                 | Denoising on: AMD Radeon(TM) 8060S Graphics (HIP) [HIP_AMD Radeon(TM) 8060S Graphics_0000:c4:00]
```
CPU path tracing + GPU OIDN (cross-device denoise works):
```
                 | Path tracing on: AMD RYZEN AI MAX+ 395 (CPU) (32 threads) [CPU]
                 |                      Hardware Ray-Tracing: Off
                 | Denoising on: AMD Radeon(TM) 8060S Graphics (HIP) [HIP_AMD Radeon(TM) 8060S Graphics_0000:c4:00]
```
CPU only: `Using AVX2 CPU kernels.` / `Path tracing on: AMD RYZEN AI MAX+ 395 (CPU) (32 threads) [CPU]` /
`Denoising on: AMD RYZEN AI MAX+ 395 (CPU) (32 threads) [CPU]`.
The CUEW warning only means no NVIDIA driver is present.

## Key numbers (main run, 1280×720 unless noted, seconds)

"1 spp" is the first render in the process and includes kernel load and OIDN init.
"PT" (path tracing) and "denoise" come from Cycles' render report. "sync+BVH" is
`Total render time − Render time (without synchronization)`. "1080p" is the best warm
render of 1 spp + denoise (ACCURATE/HIGH). "WS" is the process peak working set.

| fixture | device | denoise on | first image | 16 spp | 128 spp | PT 128 | denoise 720p | sync+BVH | 1080p 1spp+dn | WS MB | other CPU % |
|---|---|---|---|---|---|---|---|---|---|---|---|
| interior | CPU | CPU | 4.50 | 4.37 | 24.08 | 22.80 | 1.07 | 0.23 | 2.72 | 2144 | 23 |
| interior | CPU | GPU | 3.47 | 2.98 | 25.38 | 24.86 | 0.13 | 0.24 | 1.07 | 877 | 25 |
| interior | HIP | CPU | 3.70 | 2.50 | 10.31 | 8.74 | 1.09 | 0.31 | 2.85 | 2273 | 29 |
| interior | HIP | GPU | 3.42 | 1.93 | 11.43 | 10.99 | 0.13 | 0.27 | 0.68 | 842 | 33 |
| interior | HIP RT | CPU | 4.54 | 3.10 | 9.14 | 7.40 | 1.14 | 0.58 | 2.89 | 2272 | 30 |
| interior | HIP RT | GPU | 3.96 | 1.69 | 8.58 | 7.55 | 0.14 | 0.70 | 0.96 | 793 | 36 |
| exterior | CPU | CPU | 4.05 | 3.54 | 14.71 | 13.05 | 1.00 | 0.28 | 2.86 | 2203 | 24 |
| exterior | CPU | GPU | 4.01 | 2.45 | 13.80 | 13.11 | 0.15 | 0.34 | 1.21 | 836 | 27 |
| exterior | HIP | CPU | 4.64 | 2.54 | 6.83 | 4.98 | 0.83 | 0.32 | 2.91 | 2323 | 30 |
| exterior | HIP | GPU | 2.63 | 0.89 | 4.24 | 3.80 | 0.10 | 0.20 | 0.63 | 898 | 8 |
| exterior | HIP RT | CPU | 5.18 | 3.28 | 7.26 | 5.20 | 1.27 | 0.74 | 3.31 | 2324 | 29 |
| exterior | HIP RT | GPU | 3.70 | 1.49 | 5.47 | 4.33 | 0.13 | 0.79 | 1.27 | 900 | 33 |
| axon | CPU | CPU | 2.55 | 1.54 | 5.75 | 4.70 | 0.88 | 0.01 | 2.10 | 2084 | 17 |
| axon | CPU | GPU | 2.92 | 1.05 | 4.98 | 4.73 | 0.15 | 0.04 | 0.49 | 622 | 29 |
| axon | HIP | CPU | 3.88 | 1.52 | 3.88 | 2.71 | 1.08 | 0.07 | 2.33 | 2125 | 28 |
| axon | HIP | GPU | 3.11 | 0.63 | 2.24 | 2.01 | 0.14 | 0.06 | 0.42 | 626 | 32 |
| axon | HIP RT | CPU | 4.57 | 2.31 | 3.22 | 1.85 | 1.16 | 0.20 | 2.60 | 2127 | 30 |
| axon | HIP RT | GPU | 3.52 | 1.23 | 2.30 | 1.91 | 0.12 | 0.22 | 0.65 | 627 | 33 |

1080p 1 spp + denoise, warm median, **preview denoise settings (FAST/BALANCED)**:

| fixture | HIP+GPU dn: wall / PT / dn | HIP+CPU dn: wall / PT / dn | CPU+CPU dn: wall / PT / dn |
|---|---|---|---|
| interior | 0.47 / 0.16 / 0.04 | 1.03 / 0.17 / 0.40 | 1.33 / 0.56 / 0.27 |
| exterior | 0.77 / 0.15 / 0.05 | 1.18 / 0.11 / 0.41 | 1.67 / 0.41 / 0.34 |
| axon | 0.26 / 0.04 / 0.05 | 0.71 / 0.07 / 0.39 | 0.65 / 0.14 / 0.35 |

Memory: Cycles' own device-memory figure (`Mem:` in render stats) is 277–344 MB at 720p and
339–406 MB at 1080p on HIP, and 50–117 MB on CPU. Cycles' "System memory ... Peak" after device
sync is about 355 MB for the sky-lit fixtures (dominated by the 4096×2048 world importance map)
and about 70 MB for the axon. The exterior shares mesh data: Cycles reports `Total 2100 objects.` but
`Total 102 meshes.`

Full tables for all three runs (main, preview-denoise, GPU rerun), generated by
`tools/bench/report.py`, are in the appendix.

## Fixtures (synthetic, `tools/bench/fixtures.py`)

| | |
|---|---|
| ![interior](img/interior-hip-128spp-gpudn.jpg) | ![exterior](img/exterior-hip-128spp-gpudn.jpg) |
| interior, HIP, 128 spp, GPU OIDN | exterior, HIP, 128 spp, GPU OIDN |
| ![axon](img/axon-hiprt-128spp-gpudn.jpg) | ![1080p GPU dn](img/interior-hip-1080p-1spp-gpudn.jpg) |
| axon (clay override, ortho), HIP RT, 128 spp | interior 1080p **1 spp** + GPU OIDN (the preview case) |
| ![1080p CPU dn](img/interior-hip-1080p-1spp-cpudn.jpg) | |
| interior 1080p 1 spp + CPU OIDN (same quality, about 8× slower) | |

- **interior**: 8×6×3 m room, a fully glazed front wall (5 bays, mullions, double Principled glass),
  furniture boxes, a sun lamp and a multiple-scattering physical sky. 28 objects. Caveat: Cycles'
  transmissive glass blocks direct sun without caustics, so there is no sun patch indoors. This is
  typical for real glazed interiors in Cycles too, but it makes the fixture skylight-dominated.
- **exterior**: 12 massing blocks with glazed bands plus 2000 collection instances
  (500 trees of about 400 tris, 1500 chairs of about 140 tris), from an excluded prototype collection.
- **axon**: an isometric-angle orthographic camera, a small two-storey building, a view-layer
  material override (matte white), and a uniform white world as the sky light.
- The exterior and interior are overexposed under AgX with sun 4 + sky 1. This doesn't affect timing.

## How to reproduce

```powershell
cd tools\bench
.\run.ps1                                   # full matrix  -> results\<date>-strix-halo.json
python run_bench.py --spp "" --latency-repeats 5 --preview-quality --results results\x-preview.json
python run_bench.py --devices HIP,HIPRT --latency-repeats 5 --results results\x-gpu-rerun.json
python report.py results\*.json             # markdown tables
```
Each config is a separate `blender.exe -b --factory-startup --debug-cycles --python bench_render.py -- ...`
process. Raw logs go to `tools/bench/out/logs/`, renders to `tools/bench/out/renders/` (gitignored;
the rerun overwrites logs with the same name). Results JSON: `tools/bench/results/2026-12-12-strix-halo*.json`.

## Not measured / limitations

- Blender, not the packaged app. Rhino was open for part of the GPU rerun, but not as a controlled condition.
- No cold-install / first-ever kernel load: the fatbins are precompiled, so there was no JIT, but
  driver shader-cache state was not cleared.
- No quality comparison between CPU and GPU OIDN output beyond visual inspection (they look alike).
- No interactive (persistent-session) timing. The per-move cost is estimated as PT + denoise from the render report.

## Appendix: generated tables


#### results/2026-12-12-strix-halo.json

| fixture | device | denoise | first image s | 1 spp s | 16 spp s | 128 spp s | PT 128 spp s | denoise s (720p, warm) | sync+BVH s | 1080p 1spp+dn wall s (best) | 1080p PT s | 1080p dn s | PT on | HW RT | denoise on | peak WS MB | other CPU % |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| interior | CPU | cpu | 4.50 | 1.84 | 4.37 | 24.08 | 22.80 | 1.065 | 0.230 | 2.72 | 0.562 | 1.605 | CPU | Off | CPU | 2144 | 23 |
| interior | CPU | gpu | 3.47 | 1.17 | 2.98 | 25.38 | 24.86 | 0.134 | 0.241 | 1.07 | 0.409 | 0.290 | CPU | Off | 8060S HIP | 877 | 25 |
| interior | HIP | cpu | 3.70 | 1.46 | 2.50 | 10.31 | 8.74 | 1.091 | 0.309 | 2.85 | 0.151 | 2.186 | 8060S HIP | Off | CPU | 2273 | 29 |
| interior | HIP | gpu | 3.42 | 0.89 | 1.93 | 11.43 | 10.99 | 0.127 | 0.269 | 0.68 | 0.146 | 0.229 | 8060S HIP | Off | 8060S HIP | 842 | 33 |
| interior | HIPRT | cpu | 4.54 | 2.23 | 3.10 | 9.14 | 7.40 | 1.136 | 0.581 | 2.89 | 0.159 | 1.952 | 8060S HIP | On | CPU | 2272 | 30 |
| interior | HIPRT | gpu | 3.96 | 1.61 | 1.69 | 8.58 | 7.55 | 0.142 | 0.699 | 0.96 | 0.202 | 0.253 | 8060S HIP | On | 8060S HIP | 793 | 36 |
| exterior | CPU | cpu | 4.05 | 1.79 | 3.54 | 14.71 | 13.05 | 1.000 | 0.281 | 2.86 | 0.256 | 2.066 | CPU | Off | CPU | 2203 | 24 |
| exterior | CPU | gpu | 4.01 | 1.46 | 2.45 | 13.80 | 13.11 | 0.152 | 0.338 | 1.21 | 0.296 | 0.284 | CPU | Off | 8060S HIP | 836 | 27 |
| exterior | HIP | cpu | 4.64 | 2.25 | 2.54 | 6.83 | 4.98 | 0.832 | 0.322 | 2.91 | 0.094 | 2.141 | 8060S HIP | Off | CPU | 2323 | 30 |
| exterior | HIP | gpu | 2.63 | 0.85 | 0.89 | 4.24 | 3.80 | 0.100 | 0.197 | 0.63 | 0.078 | 0.220 | 8060S HIP | Off | 8060S HIP | 898 | 8 |
| exterior | HIPRT | cpu | 5.18 | 2.95 | 3.28 | 7.26 | 5.20 | 1.268 | 0.742 | 3.31 | 0.060 | 1.917 | 8060S HIP | On | CPU | 2324 | 29 |
| exterior | HIPRT | gpu | 3.70 | 1.65 | 1.49 | 5.47 | 4.33 | 0.129 | 0.788 | 1.27 | 0.079 | 0.240 | 8060S HIP | On | 8060S HIP | 900 | 33 |
| axon | CPU | cpu | 2.55 | 1.06 | 1.54 | 5.75 | 4.70 | 0.880 | 0.006 | 2.10 | 0.132 | 1.802 | CPU | Off | CPU | 2084 | 17 |
| axon | CPU | gpu | 2.92 | 0.63 | 1.05 | 4.98 | 4.73 | 0.152 | 0.039 | 0.49 | 0.114 | 0.270 | CPU | Off | 8060S HIP | 622 | 29 |
| axon | HIP | cpu | 3.88 | 1.82 | 1.52 | 3.88 | 2.71 | 1.083 | 0.067 | 2.33 | 0.044 | 1.972 | 8060S HIP | Off | CPU | 2125 | 28 |
| axon | HIP | gpu | 3.11 | 0.66 | 0.63 | 2.24 | 2.01 | 0.135 | 0.062 | 0.42 | 0.044 | 0.231 | 8060S HIP | Off | 8060S HIP | 626 | 32 |
| axon | HIPRT | cpu | 4.57 | 2.04 | 2.31 | 3.22 | 1.85 | 1.162 | 0.202 | 2.60 | 0.075 | 2.054 | 8060S HIP | On | CPU | 2127 | 30 |
| axon | HIPRT | gpu | 3.52 | 0.99 | 1.23 | 2.30 | 1.91 | 0.124 | 0.224 | 0.65 | 0.055 | 0.233 | 8060S HIP | On | 8060S HIP | 627 | 33 |

#### 1080p 1 spp + denoise latency: results/2026-12-12-strix-halo.json

| fixture | device | denoise | settings | cold wall s | warm wall s median (min) | warm PT s median | warm denoise s median | warm sync+BVH s median | other CPU % |
|---|---|---|---|---|---|---|---|---|---|
| interior | CPU | cpu | ACCURATE/HIGH | 3.36 | 2.90 (2.72) | 0.549 | 1.858 | 0.254 | 23 |
| interior | CPU | gpu | ACCURATE/HIGH | 1.07 | 1.12 (1.08) | 0.512 | 0.276 | 0.269 | 25 |
| interior | HIP | cpu | ACCURATE/HIGH | 2.88 | 2.86 (2.85) | 0.155 | 2.228 | 0.244 | 29 |
| interior | HIP | gpu | ACCURATE/HIGH | 0.81 | 0.76 (0.68) | 0.182 | 0.247 | 0.247 | 33 |
| interior | HIPRT | cpu | ACCURATE/HIGH | 3.51 | 2.98 (2.89) | 0.144 | 2.023 | 0.552 | 30 |
| interior | HIPRT | gpu | ACCURATE/HIGH | 1.22 | 1.11 (0.96) | 0.175 | 0.280 | 0.560 | 36 |
| exterior | CPU | cpu | ACCURATE/HIGH | 2.86 | 2.93 (2.91) | 0.335 | 1.992 | 0.264 | 24 |
| exterior | CPU | gpu | ACCURATE/HIGH | 1.25 | 1.21 (1.21) | 0.323 | 0.288 | 0.381 | 27 |
| exterior | HIP | cpu | ACCURATE/HIGH | 3.27 | 2.98 (2.91) | 0.109 | 2.218 | 0.288 | 30 |
| exterior | HIP | gpu | ACCURATE/HIGH | 0.63 | 0.68 (0.67) | 0.082 | 0.214 | 0.210 | 8 |
| exterior | HIPRT | cpu | ACCURATE/HIGH | 3.52 | 3.50 (3.31) | 0.068 | 2.165 | 0.864 | 29 |
| exterior | HIPRT | gpu | ACCURATE/HIGH | 1.35 | 1.35 (1.27) | 0.085 | 0.242 | 0.808 | 33 |
| axon | CPU | cpu | ACCURATE/HIGH | 2.10 | 2.33 (2.22) | 0.134 | 1.948 | 0.004 | 17 |
| axon | CPU | gpu | ACCURATE/HIGH | 0.60 | 0.59 (0.49) | 0.169 | 0.282 | 0.059 | 29 |
| axon | HIP | cpu | ACCURATE/HIGH | 2.36 | 2.39 (2.33) | 0.041 | 2.050 | 0.080 | 28 |
| axon | HIP | gpu | ACCURATE/HIGH | 0.46 | 0.43 (0.42) | 0.051 | 0.242 | 0.059 | 32 |
| axon | HIPRT | cpu | ACCURATE/HIGH | 2.60 | 2.83 (2.71) | 0.041 | 2.137 | 0.453 | 30 |
| axon | HIPRT | gpu | ACCURATE/HIGH | 0.67 | 0.73 (0.65) | 0.045 | 0.231 | 0.357 | 33 |

#### 1080p 1 spp + denoise latency: results/2026-12-12-strix-halo-preview-denoise.json

| fixture | device | denoise | settings | cold wall s | warm wall s median (min) | warm PT s median | warm denoise s median | warm sync+BVH s median | other CPU % |
|---|---|---|---|---|---|---|---|---|---|
| interior | CPU | cpu | FAST/BALANCED | 1.51 | 1.33 (1.28) | 0.557 | 0.271 | 0.280 | 35 |
| interior | CPU | gpu | FAST/BALANCED | 1.25 | 0.94 (0.84) | 0.512 | 0.084 | 0.258 | 23 |
| interior | HIP | cpu | FAST/BALANCED | 1.73 | 1.03 (0.90) | 0.166 | 0.399 | 0.269 | 39 |
| interior | HIP | gpu | FAST/BALANCED | 0.82 | 0.47 (0.44) | 0.157 | 0.041 | 0.204 | 25 |
| interior | HIPRT | cpu | FAST/BALANCED | 1.48 | 1.28 (1.19) | 0.193 | 0.427 | 0.454 | 29 |
| interior | HIPRT | gpu | FAST/BALANCED | 2.30 | 1.51 (0.83) | 0.235 | 0.065 | 1.022 | 46 |
| exterior | CPU | cpu | FAST/BALANCED | 1.83 | 1.67 (1.48) | 0.407 | 0.339 | 0.431 | 42 |
| exterior | CPU | gpu | FAST/BALANCED | 2.42 | 0.97 (0.94) | 0.343 | 0.091 | 0.329 | 38 |
| exterior | HIP | cpu | FAST/BALANCED | 1.80 | 1.18 (1.11) | 0.106 | 0.414 | 0.310 | 33 |
| exterior | HIP | gpu | FAST/BALANCED | 1.44 | 0.77 (0.72) | 0.154 | 0.050 | 0.300 | 41 |
| exterior | HIPRT | cpu | FAST/BALANCED | 2.81 | 1.66 (1.58) | 0.077 | 0.403 | 0.861 | 36 |
| exterior | HIPRT | gpu | FAST/BALANCED | 1.77 | 1.19 (1.17) | 0.078 | 0.049 | 0.837 | 35 |
| axon | CPU | cpu | FAST/BALANCED | 0.60 | 0.65 (0.61) | 0.141 | 0.347 | 0.004 | 32 |
| axon | CPU | gpu | FAST/BALANCED | 0.99 | 0.35 (0.30) | 0.150 | 0.102 | 0.037 | 37 |
| axon | HIP | cpu | FAST/BALANCED | 1.10 | 0.71 (0.66) | 0.073 | 0.392 | 0.074 | 29 |
| axon | HIP | gpu | FAST/BALANCED | 0.70 | 0.26 (0.24) | 0.043 | 0.050 | 0.086 | 32 |
| axon | HIPRT | cpu | FAST/BALANCED | 1.03 | 0.75 (0.65) | 0.031 | 0.350 | 0.176 | 12 |
| axon | HIPRT | gpu | FAST/BALANCED | 1.15 | 1.46 (0.99) | 0.055 | 0.063 | 1.207 | 46 |

#### results/2026-12-12-strix-halo-gpu-rerun.json

| fixture | device | denoise | first image s | 1 spp s | 16 spp s | 128 spp s | PT 128 spp s | denoise s (720p, warm) | sync+BVH s | 1080p 1spp+dn wall s (best) | 1080p PT s | 1080p dn s | PT on | HW RT | denoise on | peak WS MB | other CPU % |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| interior | HIP | gpu | 7.00 | 2.97 | 2.91 | 10.59 | 9.49 | 0.353 | 0.474 | 0.98 | 0.183 | 0.310 | 8060S HIP | Off | 8060S HIP | 815 | 55 |
| interior | HIP | cpu | 6.32 | 2.91 | 4.49 | 16.68 | 14.94 | 1.309 | 0.340 | 2.83 | 0.182 | 2.120 | 8060S HIP | Off | CPU | 2258 | 51 |
| interior | HIPRT | gpu | 4.90 | 1.46 | 2.12 | 10.62 | 9.84 | 0.149 | 0.555 | 0.89 | 0.145 | 0.245 | 8060S HIP | On | 8060S HIP | 802 | 41 |
| interior | HIPRT | cpu | 4.68 | 2.35 | 2.70 | 10.20 | 8.47 | 0.977 | 0.375 | 3.02 | 0.151 | 2.265 | 8060S HIP | On | CPU | 2266 | 34 |
| exterior | HIP | gpu | 4.84 | 1.35 | 1.13 | 9.55 | 8.72 | 0.130 | 0.296 | 0.71 | 0.082 | 0.206 | 8060S HIP | Off | 8060S HIP | 896 | 36 |
| exterior | HIP | cpu | 4.85 | 1.74 | 1.84 | 5.52 | 3.93 | 0.914 | 0.217 | 2.52 | 0.078 | 1.968 | 8060S HIP | Off | CPU | 2309 | 18 |
| exterior | HIPRT | gpu | 5.79 | 2.72 | 2.29 | 8.89 | 7.23 | 0.143 | 1.260 | 1.09 | 0.067 | 0.234 | 8060S HIP | On | 8060S HIP | 902 | 54 |
| exterior | HIPRT | cpu | 4.99 | 2.61 | 2.36 | 4.85 | 3.06 | 0.903 | 0.597 | 2.83 | 0.061 | 1.829 | 8060S HIP | On | CPU | 2322 | 29 |
| axon | HIP | gpu | 3.24 | 0.63 | 0.50 | 1.95 | 1.74 | 0.123 | 0.053 | 0.35 | 0.036 | 0.208 | 8060S HIP | Off | 8060S HIP | 627 | 28 |
| axon | HIP | cpu | 3.01 | 1.38 | 1.36 | 2.88 | 1.78 | 0.972 | 0.058 | 2.18 | 0.036 | 1.809 | 8060S HIP | Off | CPU | 2109 | 12 |
| axon | HIPRT | gpu | 3.08 | 0.64 | 0.47 | 1.74 | 1.45 | 0.099 | 0.155 | 0.44 | 0.030 | 0.192 | 8060S HIP | On | 8060S HIP | 642 | 5 |
| axon | HIPRT | cpu | 3.15 | 1.50 | 1.34 | 3.59 | 1.51 | 0.859 | 0.180 | 2.22 | 0.031 | 1.823 | 8060S HIP | On | CPU | 2135 | 43 |

#### 1080p 1 spp + denoise latency: results/2026-12-12-strix-halo-gpu-rerun.json

| fixture | device | denoise | settings | cold wall s | warm wall s median (min) | warm PT s median | warm denoise s median | warm sync+BVH s median | other CPU % |
|---|---|---|---|---|---|---|---|---|---|
| interior | HIP | gpu | ACCURATE/HIGH | 1.32 | 1.21 (0.98) | 0.407 | 0.319 | 0.360 | 55 |
| interior | HIP | cpu | ACCURATE/HIGH | 2.89 | 3.07 (2.83) | 0.175 | 2.300 | 0.308 | 51 |
| interior | HIPRT | gpu | ACCURATE/HIGH | 1.07 | 1.10 (0.89) | 0.154 | 0.267 | 0.486 | 41 |
| interior | HIPRT | cpu | ACCURATE/HIGH | 3.02 | 3.42 (3.26) | 0.252 | 2.319 | 0.603 | 34 |
| exterior | HIP | gpu | ACCURATE/HIGH | 0.90 | 0.73 (0.71) | 0.084 | 0.210 | 0.242 | 36 |
| exterior | HIP | cpu | ACCURATE/HIGH | 3.30 | 2.71 (2.52) | 0.094 | 2.040 | 0.260 | 18 |
| exterior | HIPRT | gpu | ACCURATE/HIGH | 1.37 | 1.13 (1.09) | 0.070 | 0.238 | 0.619 | 54 |
| exterior | HIPRT | cpu | ACCURATE/HIGH | 3.06 | 3.35 (2.83) | 0.076 | 2.092 | 0.734 | 29 |
| axon | HIP | gpu | ACCURATE/HIGH | 0.41 | 0.38 (0.35) | 0.036 | 0.216 | 0.054 | 28 |
| axon | HIP | cpu | ACCURATE/HIGH | 2.20 | 2.21 (2.18) | 0.035 | 1.902 | 0.060 | 12 |
| axon | HIPRT | gpu | ACCURATE/HIGH | 0.48 | 0.46 (0.44) | 0.030 | 0.196 | 0.165 | 5 |
| axon | HIPRT | cpu | ACCURATE/HIGH | 5.14 | 4.43 (2.22) | 0.067 | 2.703 | 1.001 | 43 |
