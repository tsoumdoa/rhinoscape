# Building Cycles for rhinoscape

Status (2026-12-12): **CPU and HIP (gfx1151) builds work with MSVC; OIDN works
on the CPU and on the GPU (HIP).** The Cycles backend in `core/src/backends/cycles`
links against the HIP flavor and passes its tests (`ctest --preset
windows-release-cycles`). HIP RT is not built.

## Pinned versions

| What | Pin | How it was chosen |
|---|---|---|
| Cycles standalone | `c2dc903f88163ffc2aca8d7c7ff386f69d1118c2` on `release/5.2` ("Release: Bump to 5.2.3 release", 2026-10-21) | Head of the standalone repo's `release/5.2` branch (Blender 5.2 LTS line). The installed Blender is 5.2.2 (build `d13f752e3b9c`, 2026-09-14). We take 5.2.3 rather than 5.2.2 because it adds `c794ea71e` "Fix #161943: Cycles HIP pthread_create crash", plus HIP/multi-device fixes. Same LTS line and kernel feature set, so benchmark numbers from Blender 5.2.2 stay comparable. |
| Precompiled libs `lib/windows_x64` | `60d6e96b917568278d400a4024c98da0fb777338` (2026-06-29, "WinX64: Manifold 3.5.2") from https://projects.blender.org/blender/lib-windows_x64 | Not chosen by us: it is the submodule revision the Cycles commit pins. `fetch.ps1` checks it. |
| HIP SDK | 6.4 (`C:\Program Files\AMD\ROCm\6.4`, `HIP_PATH`) | Cycles needs ≥ 6.0. The 6.4 SDK ships `hiprt0200564.dll`, which matches the bundle's HIP RT 2.5 (`606b488`). 6.2 is also installed and is the fallback if 6.4 kernels fail. |
| MSVC | v143 (14.4x), Ninja, Release, `/MD` | Blender's libs are MSVC `/MD` Release builds. |

Library versions inside the bundle that our configuration uses, from `deps.md`
in the bundle: OpenImageIO 3.1.13.1, OpenColorIO 2.5.0, OpenEXR 3.4.10,
Imath 3.2.2, Embree 4.4.1, OpenImageDenoise 2.5.0 (CPU, HIP, CUDA, SYCL
device DLLs), oneTBB 2022.3.0, OpenPGL 0.7.1, HIP RT `606b488`, fmt 12.1.0,
libjpeg-turbo 2.1.3, libpng 1.6.58, libtiff 4.7.1, libwebp 1.6.0,
OpenJPEG 2.5.3, OpenJPH 0.25.2, aom 3.13.1, zlib 1.3.1, zstd 1.5.7,
pthreads4w 3.0.0, pugixml 1.10, pystring 1.1.3.

## Disk sizes

| Item | Size |
|---|---|
| Cycles git clone (objects + source) | ~35 MB |
| `lib-windows_x64` git history (no LFS) | ~270 MB |
| Full LFS bundle (what `make update` pulls) | **6.68 GB**: mostly LLVM (4.2 GB incl. debug), USD, Python, dpcpp, debug libs |
| Filtered LFS pull (what `fetch.ps1` pulls) | **193 MB in 73 files**: Release libs of the folders listed in `fetch.ps1` |

The full pull ran at about 1.3 MB/s from projects.blender.org (more than an hour);
the filtered pull took 55 s. Files that are not pulled stay as ~130-byte LFS
pointer files, which keeps CMake's imported-target existence checks happy
(Debug configurations cannot link against them; we only build Release).
If CMake reports a missing library, add its folder to `$LibInclude` in
`fetch.ps1`. The bundle's Embree is built with SYCL, so `embree4_sycl.lib`
needs `dpcpp/lib/sycl8.lib` and, at run time, `sycl8.dll` plus the
`ur_*.dll` loaders. `fetch.ps1` pulls just those files (`$LibIncludeFiles`),
not the 1+ GB `dpcpp` folder.

## Scripts

```powershell
pwsh tools/cycles/fetch.ps1                  # clone + pin + filtered lib pull (-FullLibs for everything)
pwsh tools/cycles/build.ps1                  # CPU only  -> %RS_DEPS_DIR%\install\cycles-cpu
pwsh tools/cycles/build.ps1 -Hip             # + HIP kernels for gfx1151 -> install\cycles-hip
pwsh tools/cycles/build.ps1 -Hip -HipRT      # + HIP RT (cycles.exe only, see below)
pwsh tools/cycles/build.ps1 -KernelsOnly -HipArch shipping -KernelOutDir D:\rs-kernels   # extra HIP fatbins, isolated
pwsh tools/cycles/build.ps1 -DryRun -Cuda -Hip   # print the resolved plan; no toolchain needed
```

More HIP architectures, CUDA/OptiX, oneAPI, Metal, device selection and CI:
see [devices.md](devices.md).

`fetch.ps1` applies `tools/cycles/patches/*.patch` after every (forced)
checkout. There is one patch:

- `0001-hipew-prefer-hip7-runtime.patch`: hipew loads `amdhip64_7.dll` before
  `amdhip64_6.dll`. The bundle's `OpenImageDenoise_device_hip.dll` links
  `amdhip64_7.dll`, and OIDN can only use device pointers from its own HIP
  runtime instance. Without the patch, GPU denoising fails with "image data not
  accessible by the device". Blender 5.2's `blender.exe` also references
  `amdhip64_7.dll`. All 124 entry points hipew requires are exported by the
  HIP 7 runtime of the current Adrenalin driver. Kernels compiled with the
  6.4 SDK load fine on it.

`build.ps1` notes:

- It removes every `PATH` folder that contains `*.lib` files for the duration of
  the build. Rhino 8's `System` folder is on `PATH` and ships `dnnl.lib`, which
  CMake's `find_library` would otherwise pick up for OIDN.
- `vcvars64.bat` is a short stub that calls `vcvarsall.bat`. That is normal;
  the old size check was removed.

`RS_DEPS_DIR` defaults to `%USERPROFILE%\rhinoscape-deps`. Layout:
`cycles\` (source + `lib\windows_x64`), `build\cycles-{cpu,hip}\`,
`install\cycles-{cpu,hip}\`.

Configuration (`build.ps1`): Embree, OIDN and pugixml (XML scenes for
`cycles.exe` smoke tests) on. OSL, USD/Hydra, Alembic, OpenVDB/NanoVDB,
OpenSubdiv, the GUI, CUDA/OptiX and oneAPI are off. This drops LLVM, USD,
Python, Boost, MaterialX and Alembic from the link and from the licence
inventory. HIP uses `-DWITH_CYCLES_HIP_BINARIES=ON -DCYCLES_HIP_BINARIES_ARCH=gfx1151`
so only one fatbin is compiled.

## Build results (Strix Halo, Ryzen AI Max+ 395, Radeon 8060S / gfx1151)

| Step | Result |
|---|---|
| Toolchain | VS 2022 Community, MSVC 14.44, Windows SDK 10.0.26100, CMake 4.x, Ninja |
| CPU build, clean (`build.ps1`) | configure ~5 s, build + install 46 s |
| HIP build, clean (`build.ps1 -Hip`) | 148 s, most of it compiling the gfx1151 kernel fatbin (HIP SDK 6.4) |
| `cycles.exe --device CPU examples/scene_monkey.xml` | 16 spp in 0.77 s |
| `cycles.exe --device HIP` | 64 spp in 1.67 s on "AMD Radeon(TM) 8060S Graphics" |
| HIP RT | not built. `core/` refuses to configure against a `-HipRT` build (it would need `HIPRT_LIBRARIES`, the hiprt DLL and `WITH_HIPRT`); rebuild with `-Hip` only |
| OIDN CPU | works |
| OIDN GPU (HIP) on gfx1151 | works with the hipew patch above. Without it the core backend falls back to CPU OIDN and prints a warning |

## Core integration (`core/src/backends/cycles`)

Build: `cmake --preset windows-release-cycles && cmake --build --preset
windows-release-cycles && ctest --preset windows-release-cycles` (from `core/`,
in an MSVC x64 developer environment). `RS_CYCLES_FLAVOR=auto` uses
`build\cycles-hip` when it exists, else `build\cycles-cpu`. The target
`rs_cycles_runtime` copies the runtime DLLs and `lib/kernel_gfx1151.fatbin.zst`
next to the binaries. Cycles finds its kernels in `<dir of rhinoscape_core.dll>/lib`.
Set `RS_CYCLES_LOG=debug` (or `info`, `warning`) for Cycles logging.

- Cycles is compiled with `/J` (unsigned `char`), `/std:c++17` and `/MD`. The
  backend uses the same `/J` and the same `WITH_*` defines as the Cycles libs,
  to avoid ODR mismatches. core must be Release or RelWithDebInfo (`/MD`).
- **Include order:** `scene/background.h` declares `NODE_SOCKET_API(Shader *,
  shader)` with `Shader` forward-declared only. If `scene/shader.h` has not been
  included first, `Background::set_shader` binds to `Node::set(const SocketType&,
  bool)` and crashes in `Background::tag_update`. Include `scene/shader.h`
  before `scene/background.h`.
- `Progress::get_current_sample()` is updated after the output driver's
  `update_render_tile`, so it lags one batch. The backend reads
  `RenderScheduler::get_num_rendered_samples()` through a `Session` subclass.
- Embedding pattern: `Session` with `background=false, headless=false`, so the
  `OutputDriver` gets `update_render_tile` for progressive frames and
  `write_render_tile` at the end. Scene edits happen under `scene->mutex` while
  the session is idle (cancel + wait). Buffers are bottom-up.
- GPU sessions render a 16x16 warm-up frame during creation, including
  denoising. That surfaces kernel or denoiser failures before the first real
  render: ~0.5 s with the kernel cache warm. The warm-up must produce a denoised
  result; if it does not (or GPU OIDN errors), the session is recreated with CPU
  OIDN, then without denoising. If the GPU fails altogether, the factory falls
  back to the CPU device. `rs_frame_info.denoised` is set per frame from
  whether Cycles actually had a denoised result.
- Device errors are sticky in Cycles. A render that fails later (e.g. HIP out
  of memory) is reported through `rs_render_get_status`; the next start builds
  a fresh session, and moves to the CPU if the GPU still fails. The session
  thread's failure reaches us through Cycles' Progress update callback and the
  output driver; the API thread reads Cycles' own error state only once the
  session thread is idle.
- Object-id pass: Cycles stores the int `pass_id` in a float pass, so the
  backend assigns compact ids 1..N per render and maps them back to the
  `uint32` `object_index` at readback.
- Apps must stage `lib/kernel_<arch>.fatbin.zst` next to `rhinoscape_core.dll`
  (Cycles resolves the kernel folder from the DLL's location). The app's
  csproj copies the `lib` folder with the DLLs.
- Sky: Cycles' multiple-scattering sky (no sun disc), scaled by
  `kSkyScale = 0.0375` so that sky-only lighting of a grey ground matches the
  reference backend. Mean luminance at sun elevations 10/30/45/70° was
  0.1305/0.1534/0.1561/0.1592 for the reference against
  0.1352/0.2172/0.2495/0.2817 for Cycles at the earlier 0.06. Sun-only lighting
  matches (0.651 at 45°, strength 3). Below the horizon the background blends to
  a ground colour.
- Runtime staging is ~137 MB (DLLs + kernel). It includes the unused OIDN
  CUDA/SYCL device DLLs. They could be dropped from shipping.

## Licence notes (components we link)

| Component | Licence |
|---|---|
| Cycles | Apache-2.0 |
| Embree, OIDN, oneTBB, OpenPGL | Apache-2.0 |
| OpenImageIO | Apache-2.0 |
| OpenColorIO, OpenEXR, Imath, pystring, zstd, libwebp | BSD-3-Clause |
| OpenJPEG, OpenJPH, aom | BSD-2-Clause (aom also carries the AOMedia patent licence 1.0) |
| libjpeg-turbo | IJG + BSD-3-Clause + zlib |
| libpng | libpng/PNG Reference Library licence |
| libtiff | libtiff (BSD-like) |
| zlib | zlib |
| fmt, pugixml, HIP RT | MIT |
| pthreads4w 3.0 | Apache-2.0 |
| HIP runtime (`amdhip64`) | from the AMD driver, not shipped by us |
| DPC++ runtime (`sycl8`, Unified Runtime `ur_*`) | Apache-2.0 with LLVM exception (required by the bundle's SYCL-enabled Embree) |

Not linked thanks to the configuration above, though they are in the bundle:
LLVM/OSL (Apache-2.0 with LLVM exception, BSD-3), USD (Tomorrow Open Source
Technology License), Python (PSF), Boost, OpenVDB (Apache-2.0), Alembic,
OpenSubdiv (Apache-2.0-like), FFmpeg (LGPL/GPL), the rest of dpcpp/oneAPI. Check the final
staging folder anyway, since OIIO may pull in more image codecs than listed here.
