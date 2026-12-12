# Render devices

Status (2026-12-12). Requirement N1 in the [design doc](design-doc.md): OptiX,
HIP, oneAPI, Metal and a CPU fallback. This page lists what is built, what is
verified, and how to build the rest. Pins and library notes are in
[cycles-build.md](cycles-build.md).

## Support matrix

| Device | Cycles build (`tools/cycles/build.ps1`) | Kernels | Core glue | Verified |
|---|---|---|---|---|
| CPU (Embree, OIDN CPU) | default | none needed | yes | **Yes**: Windows (MSVC), and core without Cycles on Linux |
| AMD HIP, gfx1151 (Radeon 8060S) | `-Hip` | `kernel_gfx1151.fatbin.zst` (dev build) | yes | **Yes**: renders, GPU OIDN, CPU fallback |
| AMD HIP, RDNA2/3/3.5/4 | `-Hip -HipArch shipping`, or extra kernels from `-KernelsOnly` | compiled here with HIP SDK 6.4 (see below) | yes, `RS_CYCLES_EXTRA_KERNELS_DIR` | Compiled only. **No render test**: no such GPU here |
| AMD HIP, RDNA1 (gfx1010-1012) | `-HipArch rdna1` | not built | yes | No. Cycles accepts these GPUs but has no GPU OIDN for them |
| AMD HIP RT | `-Hip -HipRT` | | **no**: core refuses HIP RT builds | `cycles.exe` only |
| NVIDIA CUDA | `-Cuda` (`-CudaBinaries` needs nvcc) | `kernel_sm_*.cubin.zst`, PTX | yes (`WITH_CUDA`, cuew) | **No**: no NVIDIA GPU or CUDA toolkit here |
| NVIDIA OptiX | `-Optix -OptixRoot <SDK>` | built with the CUDA kernels | yes (`WITH_OPTIX`) | **No**: needs the OptiX SDK (NVIDIA licence) |
| Intel oneAPI | `-OneApi` (needs `fetch.ps1 -FullLibs` for dpcpp) | AOT, built by Cycles | yes (`WITH_ONEAPI`, kernel import library) | **No**: no Intel GPU; the link step is untested |
| Apple Metal | not on Windows; a macOS build of core is not written yet | compiled by the driver at first use | selection code only | **No** |

Not verified means the code paths exist and compile where stated, and the
fallback below applies, but nobody has rendered on that device with rhinoscape.

## How the core picks a device

The Cycles backend lists every device compiled into the Cycles build
(`core/src/backends/cycles/cycles_devices.cpp`) and tries them in the order
given by `rs::order_devices()` (`core/src/device_select.cpp`, unit-tested in
`core/tests/test_device_select.cpp`):

1. `rs_session_desc.device_id` names a usable device: that device, then the CPU.
2. `RS_DEVICE_CPU`: the CPU.
3. A GPU kind (`HIP`, `CUDA`, `OPTIX`, `ONEAPI`, `METAL`; `HIPRT` means HIP,
   because HIP RT is not compiled in): devices of that kind, discrete before
   integrated, then the CPU.
4. `RS_DEVICE_AUTO`: all usable GPUs, discrete before integrated, then OptiX,
   CUDA, HIP, Metal, oneAPI, then the CPU. On NVIDIA, Cycles lists the same GPU
   as OptiX and as CUDA, so a failing OptiX session falls back to CUDA on that GPU.

A device is skipped when it is known not to work. For HIP, that is a GPU whose
architecture has no `lib/kernel_<arch>.fatbin.zst` next to `rhinoscape_core.dll`.
On Windows, Cycles does not compile HIP kernels at run time when a `lib/`
folder exists, so without this check the GPU would only fail in its warm-up
render. Such devices stay in `rs_device_get` with the reason in the name, for
example `AMD Radeon RX 6600 (no HIP kernel for gfx1032)`, and a line is
printed to stderr. Setting `CYCLES_HIP_ADAPTIVE_COMPILE=1` turns the check off
(Cycles then compiles with a local HIP SDK).

Every candidate still has to pass the warm-up render (see
[cycles-build.md](cycles-build.md#core-integration-coresrcbackendscycles)).
If it fails, the next candidate is tried, and the CPU comes last. After the
session starts, device errors are handled as before: a fresh session, then the
CPU.

The app accepts `--device auto|cpu|hip|hiprt|cuda|optix|oneapi|metal` and
rejects anything else (numbers included). `rscore-cli --device` takes the same
names.

## Building HIP kernels for more GPUs

`build.ps1 -KernelsOnly` compiles only the HIP fatbins, one at a time, in an
isolated folder (default `%TEMP%\rhinoscape-kernels\<hash>`), with the same
Cycles options as `build.ps1 -Hip`. It refuses to write into
`<deps>\build` or `<deps>\install`, so the dev build is never touched.

```powershell
pwsh tools/cycles/build.ps1 -KernelsOnly -HipArch shipping -KernelOutDir D:\rs-kernels\hip64
```

`-HipArch` takes gfx names and groups:

| Group | Archs | GPUs (examples) |
|---|---|---|
| `rdna1` | gfx1010 gfx1011 gfx1012 | RX 5000 series |
| `rdna2` | gfx1030 gfx1031 gfx1032 gfx1034 gfx1035 gfx1036 | RX 6000 series; Ryzen 6000 iGPU (gfx1035); Ryzen 7000/9000 desktop iGPU (gfx1036) |
| `rdna3` | gfx1100 gfx1101 gfx1102 gfx1103 | RX 7900 / 7800, 7700 / 7600; Ryzen 7040/8040 iGPU (gfx1103) |
| `rdna35` | gfx1150 gfx1151 gfx1152 | Strix Point; **Strix Halo (8060S, gfx1151)**; Krackan |
| `rdna4` | gfx1200 gfx1201 | RX 9060; RX 9070 |
| `shipping` | rdna2 + rdna3 + rdna35 + rdna4 (15 archs) | what the design doc asks for |

The output folder gets `kernel_<arch>.fatbin.zst` files and
`kernels-manifest.json`: the Cycles commit, whether the Cycles tree had local
changes, the HIP SDK version and a SHA-256 per kernel. Each kernel takes about
1.5-2 minutes and about 0.9 MB compressed. A failed arch is recorded and the
others continue.

### Using extra kernels in a core build

```powershell
cmake --preset windows-release-cycles -DRS_CYCLES_EXTRA_KERNELS_DIR=D:/rs-kernels/hip64
cmake --build --preset windows-release-cycles
```

`RS_CYCLES_EXTRA_KERNELS_DIR` takes one or more `;`-separated folders. Configure:

- fails if a folder has no `kernels-manifest.json`, or if the manifest's Cycles
  commit differs from `RS_DEPS_DIR/cycles` (a kernel only matches the Cycles
  source it was compiled from). `-DRS_CYCLES_EXTRA_KERNELS_ALLOW_MISMATCH=ON`
  overrides this; do not ship such a build.
- keeps the Cycles install's own kernels when both have the same arch.
- prints the staged archs and warns when gfx1151 is missing.

`rs_cycles_runtime` copies the kernels to `bin/lib/`. `Rhinoscape.App.csproj`
stages everything in that folder, so `packaging/build.ps1` and
`packaging/verify.ps1` (which accept any `lib\kernel_*`) pick them up without
changes.

### Results on the dev machine (2026-12-12)

HIP SDK 6.4.50101, Cycles `c2dc903f8` with the hipew patch (host code only;
kernels are not affected). See the manifest for hashes. The gfx1151 kernel
built this way has the same size and the same code as the dev build's; only
the order of the ELF symbol tables differs (`.dynsym`, `.hash`, `.gnu.hash`,
`.dynstr`, `.strtab`), which does not change what runs.

| Arch | Result |
|---|---|
| gfx1151 | built (81 s), same code as the dev kernel; renders on the 8060S (dev kernel) |
| gfx1100 gfx1101 gfx1102 gfx1103 | built (96-126 s each), not render-tested |
| gfx1150 gfx1152 | built (179 s each), not render-tested |
| gfx1200 gfx1201 | built (107-121 s each), not render-tested |
| gfx1030 gfx1031 gfx1032 gfx1034 gfx1035 gfx1036 | built (100-164 s each, 0.8 MB), not render-tested |

All 15 `shipping` archs built serially in 31 minutes, about 13 MB compressed
in total. Staged through `RS_CYCLES_EXTRA_KERNELS_DIR` into a scratch core
build, the dev gfx1151 kernel was kept, the 14 others were added, and the
8060S still rendered on HIP with GPU OIDN. A manifest with another Cycles
commit was refused at configure.

## NVIDIA, Intel and Apple (unverified)

- **CUDA**: `-Cuda` compiles the CUDA host code with cuew (dynamic loading), so
  the build and the app run on machines without NVIDIA drivers. Without
  `-CudaBinaries` no kernels ship; Cycles would need a local CUDA toolkit to
  compile them, and otherwise the device fails its warm-up and the next device
  is used. `-CudaBinaries` uses `nvcc` (`CUDA_PATH` or `-CudaRoot`), compiles
  serially (`WITH_CYCLES_CUDA_BUILD_SERIAL`), for `-CudaArch` (default
  `sm_75 sm_86 sm_89 sm_120 compute_75`).
- **OptiX**: `-Optix -OptixRoot <OptiX SDK>`. The SDK is downloaded from NVIDIA
  under its own licence. The headers are needed at build time only. OptiX
  kernels are built with nvcc together with the CUDA kernels.
- **oneAPI**: `-OneApi` needs the full `dpcpp` folder of Blender's library
  bundle (`fetch.ps1 -FullLibs`, over 1 GB) and builds AOT kernels. Core links
  `cycles_kernel_oneapi_{aot,jit}.lib` from the Cycles build tree. Runtime DLLs
  (`cycles_kernel_oneapi_*.dll`, more SYCL/Level Zero DLLs) and notices are not
  added to packaging yet.
- **Metal**: the selection code handles Metal, but `core/src/backends/cycles/CMakeLists.txt`
  is MSVC-only (`.lib` names, `/J`, Windows module path lookup), and there is
  no macOS fetch/build script. A Mac port needs: `lib/macos_arm64` in
  `fetch.ps1`, a `build.sh` or a macOS branch in `build.ps1`, Clang flags
  (`-funsigned-char`) in the core glue, `dladdr` instead of
  `GetModuleHandleExW` for the kernel path, and Metal shader cache warming at
  install.

Core configure prints a warning when it links a Cycles build with CUDA, OptiX
or oneAPI, as a reminder that those paths are unverified.

## CI

`.github/workflows/ci.yml` (push to main/v0-dev, pull requests, manual):

- Windows: core with the reference backend (MSVC, presets), its tests, the
  .NET protocol, plugin-core and app tests, and `build.ps1 -DryRun` checks of
  device options, HIP arch groups and the `-KernelsOnly` folder guard.
- Linux: core with the reference backend (GCC), its tests. Checked locally by
  cross-compiling with Zig for x86_64-linux-musl and running the tests under WSL
  (32/32 passed); not yet run on GitHub.

`.github/workflows/cycles-cpu.yml` (manual only): fetches the pinned Cycles and
its library bundle (cached), builds Cycles for the CPU, builds core with the
Cycles backend and runs its tests. Manual because it downloads from
projects.blender.org and uses runner minutes on a private repository.

GPU kernels are not built in CI: the HIP SDK, CUDA toolkit, OptiX SDK and
oneAPI toolchain are not on GitHub's runners, and GPU tests need GPUs.
