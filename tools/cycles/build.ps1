<#
.SYNOPSIS
  Build standalone Cycles (pinned by fetch.ps1) with MSVC + Ninja, Release.

.DESCRIPTION
  Configures only what rhinoscape needs: CPU (Embree), OpenImageDenoise, and
  optionally GPU devices. OSL, USD/Hydra, Alembic, OpenVDB/NanoVDB and
  OpenSubdiv are switched off to keep build time, link surface and the licence
  inventory small. See docs/cycles-build.md and docs/devices.md.

  GPU devices (all opt-in; default is CPU only):
    -Hip      AMD HIP, precompiled fatbins for -HipArch (verified: gfx1151)
    -HipRT    + HIP RT (cycles.exe only; core rejects HIP RT builds)
    -Cuda     NVIDIA CUDA host code (cuew, dynamic loading). Kernels need
              -CudaBinaries (nvcc on PATH or -CudaRoot) - UNVERIFIED here
    -Optix    NVIDIA OptiX; needs the OptiX SDK headers (-OptixRoot) - UNVERIFIED
    -OneApi   Intel oneAPI/SYCL; needs the full dpcpp folder of the library
              bundle (fetch.ps1 -FullLibs) - UNVERIFIED
  Metal is macOS only and not built by this Windows script (docs/devices.md).

  -HipArch takes gfx names and/or groups: rdna1, rdna2, rdna3, rdna35, rdna4,
  shipping (= rdna2 + rdna3 + rdna35 + rdna4).

  Output:
    <DepsDir>\build\cycles-<flavor>     CMake/Ninja build tree
    <DepsDir>\install\cycles-<flavor>   installed cycles.exe, DLLs, kernels
  where <flavor> is "cpu", "hip", or the enabled GPU devices joined by "-"
  (e.g. "cuda-hip"), unless -Flavor / -BuildDir / -InstallDir are given.

  -KernelsOnly builds only the HIP kernel fatbins, serially by default, in an
  isolated folder (default: %TEMP%\rhinoscape-kernels\<arch-hash>), never in
  <DepsDir>\build or <DepsDir>\install. It copies the *.fatbin.zst files and
  a kernels-manifest.json (Cycles commit, HIP version, SHA-256 per file) to
  -KernelOutDir. Use the result with core's RS_CYCLES_EXTRA_KERNELS_DIR.

.EXAMPLE
  pwsh tools/cycles/build.ps1                 # CPU only
  pwsh tools/cycles/build.ps1 -Hip            # CPU + HIP kernels for gfx1151
  pwsh tools/cycles/build.ps1 -Hip -HipArch shipping                 # all RDNA2-4 fatbins (slow)
  pwsh tools/cycles/build.ps1 -KernelsOnly -HipArch rdna3,rdna4 -KernelOutDir D:\rs-kernels
  pwsh tools/cycles/build.ps1 -Hip -HipRT -HipArch gfx1100,gfx1151   # cycles.exe only; core rejects HIP RT builds
#>
[CmdletBinding()]
param(
    [string]$DepsDir = $(if ($env:RS_DEPS_DIR) { $env:RS_DEPS_DIR } else { Join-Path $HOME 'rhinoscape-deps' }),
    [switch]$Hip,
    [switch]$HipRT,
    [string[]]$HipArch = @('gfx1151'),
    [string]$HipRoot = $(if ($env:HIP_PATH) { $env:HIP_PATH.TrimEnd('\') } else { 'C:\Program Files\AMD\ROCm\6.4' }),
    [switch]$Cuda,
    [switch]$CudaBinaries,
    [string[]]$CudaArch = @('sm_75', 'sm_86', 'sm_89', 'sm_120', 'compute_75'),
    [string]$CudaRoot = $(if ($env:CUDA_PATH) { $env:CUDA_PATH.TrimEnd('\') } else { '' }),
    [switch]$Optix,
    [string]$OptixRoot = $(if ($env:OPTIX_ROOT_DIR) { $env:OPTIX_ROOT_DIR } else { '' }),
    [switch]$OneApi,
    # Isolation: override the flavor name or the build/install folders.
    [string]$Flavor = '',
    [string]$BuildDir = '',
    [string]$InstallDir = '',
    # Build only the HIP kernel fatbins in an isolated folder (implies -Hip).
    [switch]$KernelsOnly,
    [string]$KernelOutDir = '',
    # Default: found with vswhere (any VS 2022+ with the x64 C++ tools installed).
    [string]$VcVars = '',
    [int]$Jobs = 0,
    [switch]$Clean,
    [switch]$ConfigureOnly,
    # Print the resolved flavor, folders, HIP archs and CMake arguments, then stop.
    # Needs no toolchain, SDK or deps (used by CI to check this script).
    [switch]$DryRun,
    [string[]]$ExtraCMakeArgs = @()
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-Native {
    param([string]$Exe, [string[]]$Arguments)
    Write-Host "> $Exe $($Arguments -join ' ')"
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Exe failed with exit code $LASTEXITCODE" }
}

# --- MSVC environment (import vcvars64 into this process) -------------------
$toolchainHelp = @'
No complete MSVC toolchain found. Cycles needs the MSVC v143 x64 C++ tools AND a
Windows 10/11 SDK. In Visual Studio Installer, Modify your VS 2022 (or 2026)
install and tick the "Desktop development with C++" workload, or run (elevated):
  "C:\Program Files (x86)\Microsoft Visual Studio\Installer\setup.exe" modify ^
    --installPath "C:\Program Files\Microsoft Visual Studio\2022\Community" ^
    --add Microsoft.VisualStudio.Workload.NativeDesktop --includeRecommended --passive
'@
if (-not $DryRun -and (-not $env:INCLUDE -or -not (Get-Command cl.exe -ErrorAction SilentlyContinue))) {
    if (-not $VcVars) {
        $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
        if (Test-Path $vswhere) {
            $vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
            if ($vsPath) { $VcVars = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat' }
        }
    }
    if (-not $VcVars -or -not (Test-Path $VcVars) -or
        -not (Test-Path (Join-Path (Split-Path $VcVars) 'vcvarsall.bat'))) {
        throw "vcvars64.bat/vcvarsall.bat not found or incomplete ('$VcVars').`n$toolchainHelp"
    }
    # A temporary .cmd avoids PowerShell/cmd quoting problems with spaces in the path.
    $tmpCmd = Join-Path ([IO.Path]::GetTempPath()) "rs-vcvars-$PID.cmd"
    Set-Content -Path $tmpCmd -Encoding ascii -Value "@call `"$VcVars`" >nul`r`n@if errorlevel 1 exit /b 1`r`n@set"
    try { $envDump = & cmd.exe /d /c $tmpCmd } finally { Remove-Item $tmpCmd -ErrorAction SilentlyContinue }
    if ($LASTEXITCODE -ne 0) { throw 'vcvars64.bat failed' }
    foreach ($line in $envDump) {
        if ($line -match '^([^=]+)=(.*)$') { Set-Item -Path "env:$($Matches[1])" -Value $Matches[2] }
    }
}
if (-not $DryRun) {
    foreach ($tool in 'cl', 'rc', 'cmake', 'ninja') {
        if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "$tool not found on PATH.`n$toolchainHelp" }
    }
    if (-not ($env:INCLUDE -split ';' | Where-Object { $_ -and (Test-Path (Join-Path $_ 'stdio.h')) })) {
        throw "UCRT headers (stdio.h) not on INCLUDE: Windows SDK missing.`n$toolchainHelp"
    }
}

$src = Join-Path $DepsDir 'cycles'
if (-not $DryRun -and -not (Test-Path (Join-Path $src 'lib/windows_x64/tbb'))) { throw "Run tools/cycles/fetch.ps1 first (no libs in $src)" }

# --- HIP architecture groups (names as in Cycles' src/device/hip/util.h) ----
# Cycles accepts rdna1 GPUs but has no GPU OIDN for them (not built here); Vega is left out as in Cycles.
$HipGroups = [ordered]@{
    rdna1  = @('gfx1010', 'gfx1011', 'gfx1012')
    rdna2  = @('gfx1030', 'gfx1031', 'gfx1032', 'gfx1034', 'gfx1035', 'gfx1036')
    rdna3  = @('gfx1100', 'gfx1101', 'gfx1102', 'gfx1103')
    rdna35 = @('gfx1150', 'gfx1151', 'gfx1152')
    rdna4  = @('gfx1200', 'gfx1201')
}
$HipGroups['shipping'] = @($HipGroups.rdna2 + $HipGroups.rdna3 + $HipGroups.rdna35 + $HipGroups.rdna4)
$archs = [Collections.Generic.List[string]]::new()
foreach ($a in @($HipArch | ForEach-Object { $_ -split '[,; ]+' } | Where-Object { $_ })) {
    $key = $a.ToLowerInvariant()
    $expanded = if ($HipGroups.Contains($key)) { $HipGroups[$key] } elseif ($key -match '^gfx[0-9a-f]{3,4}$') { @($key) } else {
        throw "Unknown HIP arch or group '$a' (groups: $($HipGroups.Keys -join ', '))" }
    foreach ($e in $expanded) { if (-not $archs.Contains($e)) { $archs.Add($e) } }
}
$HipArch = @($archs)

if ($KernelsOnly) {
    if ($Cuda -or $Optix -or $OneApi -or $HipRT) { throw '-KernelsOnly builds HIP fatbins only; drop -Cuda/-Optix/-OneApi/-HipRT' }
    $Hip = [switch]$true
    if (-not $KernelOutDir) { throw '-KernelsOnly needs -KernelOutDir (where the fatbins and manifest go)' }
    if (-not $Jobs) { $Jobs = 1 } # serial: one hipcc at a time (each needs several GB of RAM)
    $archKey = ([BitConverter]::ToString([Security.Cryptography.SHA256]::HashData(
                [Text.Encoding]::UTF8.GetBytes(($HipArch -join ';') + '|' + $HipRoot))) -replace '-', '').Substring(0, 12).ToLowerInvariant()
    if (-not $BuildDir) { $BuildDir = Join-Path ([IO.Path]::GetTempPath()) "rhinoscape-kernels/$archKey" }
    if (-not $InstallDir) { $InstallDir = Join-Path $BuildDir '_install-unused' }
    $shared = [IO.Path]::GetFullPath((Join-Path $DepsDir 'build')).TrimEnd('\', '/')
    $sharedInstall = [IO.Path]::GetFullPath((Join-Path $DepsDir 'install')).TrimEnd('\', '/')
    foreach ($d in $BuildDir, $InstallDir, $KernelOutDir) {
        $full = [IO.Path]::GetFullPath($d).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
        if ($full.StartsWith($shared + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
            $full.StartsWith($sharedInstall + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw "-KernelsOnly refuses to write into the shared dev folders ($d). Pick a folder outside $DepsDir\build and \install."
        }
    }
}

if (-not $Flavor) {
    $parts = @()
    if ($Cuda) { $parts += 'cuda' }
    if ($Hip) { $parts += 'hip' }
    if ($OneApi) { $parts += 'oneapi' }
    if ($Optix) { $parts += 'optix' }
    $Flavor = if ($parts) { $parts -join '-' } else { 'cpu' }
}
if ($Flavor -notmatch '^[a-z0-9][a-z0-9_-]*$') { throw "Invalid -Flavor '$Flavor'" }
$flavor = $Flavor
$build = if ($BuildDir) { $BuildDir } else { Join-Path $DepsDir "build/cycles-$flavor" }
$install = if ($InstallDir) { $InstallDir } else { Join-Path $DepsDir "install/cycles-$flavor" }
if ($Clean -and (Test-Path $build)) { Remove-Item -Recurse -Force $build }

$cmakeArgs = @(
    '-G', 'Ninja', '-S', $src, '-B', $build,
    '-DCMAKE_BUILD_TYPE=Release',
    "-DCMAKE_INSTALL_PREFIX=$install",
    '-DWITH_LIBS_PRECOMPILED=ON',
    '-DWITH_STRICT_BUILD_OPTIONS=ON',
    # wanted
    '-DWITH_CYCLES_EMBREE=ON',
    '-DWITH_CYCLES_OPENIMAGEDENOISE=ON',
    '-DWITH_CYCLES_PUGIXML=ON',          # XML scene reader of cycles.exe (smoke tests)
    # not needed by rhinoscape
    '-DWITH_CYCLES_OSL=OFF',
    '-DWITH_CYCLES_USD=OFF',
    '-DWITH_CYCLES_HYDRA_RENDER_DELEGATE=OFF',
    '-DWITH_CYCLES_ALEMBIC=OFF',
    '-DWITH_CYCLES_OPENVDB=OFF',
    '-DWITH_CYCLES_NANOVDB=OFF',
    '-DWITH_CYCLES_OPENSUBDIV=OFF',
    '-DWITH_CYCLES_STANDALONE_GUI=OFF',
    '-DBUILD_TESTING=OFF'
)
# --- NVIDIA (UNVERIFIED: no NVIDIA hardware or CUDA toolkit on the dev machine) ---
if ($Cuda -or $Optix) {
    # Host code only needs cuew (dynamic loading); no toolkit is required unless kernels are compiled.
    $cmakeArgs += @('-DWITH_CYCLES_DEVICE_CUDA=ON', '-DWITH_CUDA_DYNLOAD=ON')
    if ($CudaBinaries) {
        $nvcc = if ($CudaRoot) { Join-Path $CudaRoot 'bin/nvcc.exe' } else { (Get-Command nvcc -ErrorAction SilentlyContinue)?.Source }
        if (-not $DryRun -and (-not $nvcc -or -not (Test-Path $nvcc))) { throw '-CudaBinaries needs nvcc (CUDA toolkit; set CUDA_PATH or -CudaRoot)' }
        $cmakeArgs += @('-DWITH_CYCLES_CUDA_BINARIES=ON', "-DCUDA_NVCC_EXECUTABLE=$nvcc",
            "-DCYCLES_CUDA_BINARIES_ARCH=$($CudaArch -join ';')", '-DWITH_CYCLES_CUDA_BUILD_SERIAL=ON')
        if ($CudaRoot) { $cmakeArgs += "-DCUDA_TOOLKIT_ROOT_DIR=$CudaRoot" }
    } else {
        Write-Warning '-Cuda without -CudaBinaries: no CUDA kernels are shipped; at run time Cycles needs nvcc to compile them, otherwise rhinoscape falls back to another device.'
        $cmakeArgs += '-DWITH_CYCLES_CUDA_BINARIES=OFF'
    }
} else {
    $cmakeArgs += '-DWITH_CYCLES_DEVICE_CUDA=OFF'
}
if ($Optix) {
    if (-not $DryRun -and (-not $OptixRoot -or -not (Test-Path (Join-Path $OptixRoot 'include/optix.h')))) {
        throw '-Optix needs the OptiX SDK (NVIDIA licence, download separately): pass -OptixRoot <dir with include/optix.h>'
    }
    # OptiX kernels (PTX/OptiX-IR) are built with nvcc as part of the CUDA binaries.
    if (-not $CudaBinaries) { Write-Warning '-Optix without -CudaBinaries: OptiX kernels are not precompiled.' }
    $cmakeArgs += @('-DWITH_CYCLES_DEVICE_OPTIX=ON', "-DOPTIX_ROOT_DIR=$OptixRoot")
} else {
    $cmakeArgs += '-DWITH_CYCLES_DEVICE_OPTIX=OFF'
}
# --- Intel oneAPI (UNVERIFIED) ---
if ($OneApi) {
    $dpcppClang = Join-Path $src 'lib/windows_x64/dpcpp/bin/clang++.exe'
    if (-not $DryRun -and (-not (Test-Path $dpcppClang) -or (Get-Item $dpcppClang).Length -lt 1MB)) {
        throw "-OneApi needs the bundle's full dpcpp folder (pwsh tools/cycles/fetch.ps1 -FullLibs); $dpcppClang is missing or an LFS pointer"
    }
    $cmakeArgs += @('-DWITH_CYCLES_DEVICE_ONEAPI=ON', '-DWITH_CYCLES_ONEAPI_BINARIES=ON')
} else {
    $cmakeArgs += '-DWITH_CYCLES_DEVICE_ONEAPI=OFF'
}
if ($HipRT) {
    Write-Warning ("-HipRT: core/ cannot link a HIP RT build yet; configuring core against this build " +
        "fails on purpose. Use it only for cycles.exe experiments.")
}
if ($Hip) {
    if (-not $DryRun -and -not (Test-Path (Join-Path $HipRoot 'bin/hipcc.exe'))) { throw "hipcc not found under $HipRoot (pass -HipRoot)" }
    $cmakeArgs += @(
        '-DWITH_CYCLES_DEVICE_HIP=ON',
        '-DWITH_CYCLES_HIP_BINARIES=ON',
        "-DHIP_ROOT_DIR=$HipRoot",
        "-DCYCLES_HIP_BINARIES_ARCH=$($HipArch -join ';')",
        "-DWITH_CYCLES_DEVICE_HIPRT=$(if ($HipRT) { 'ON' } else { 'OFF' })"
    )
} else {
    $cmakeArgs += @('-DWITH_CYCLES_DEVICE_HIP=OFF', '-DWITH_CYCLES_DEVICE_HIPRT=OFF')
}
if ($DryRun) {
    [ordered]@{
        flavor = $flavor; build = $build; install = $install
        hip_archs = $(if ($Hip) { @($HipArch) } else { @() })
        kernels_only = [bool]$KernelsOnly; kernel_out = $KernelOutDir; jobs = $Jobs
        cmake_args = @($cmakeArgs + $ExtraCMakeArgs)
    } | ConvertTo-Json -Depth 3
    return
}
# find_library also searches PATH folders. Drop those holding .lib files from
# this process's PATH: e.g. Rhino 8's System folder has a dnnl.lib that
# FindOpenImageDenoise would otherwise add to the link line.
$libDirsOnPath = @($env:PATH -split ';' | Where-Object {
        $dir = $_
        try { $dir -and [IO.Directory]::EnumerateFiles($dir, '*.lib').GetEnumerator().MoveNext() } catch { $false } })
if ($libDirsOnPath) {
    Write-Host "Removing library folders from PATH for this build: $($libDirsOnPath -join ', ')"
    $env:PATH = (@($env:PATH -split ';' | Where-Object { $_ -and ($libDirsOnPath -notcontains $_) }) -join ';')
}
$cmakeArgs += $ExtraCMakeArgs

$sw = [Diagnostics.Stopwatch]::StartNew()
Invoke-Native cmake $cmakeArgs
$tConfigure = $sw.Elapsed.TotalSeconds
if ($ConfigureOnly) { return }

if ($KernelsOnly) {
    # One fatbin at a time, in arch order, so a failing arch does not hide the others.
    $kernelDir = Join-Path $build 'src/kernel/device/hip'
    New-Item -ItemType Directory -Force -Path $KernelOutDir | Out-Null
    $hipVersion = (@(& (Join-Path $HipRoot 'bin/hipcc.exe') --version 2>$null) | Select-String -Pattern '^HIP version: (\S+)' |
            Select-Object -First 1)?.Matches[0].Groups[1].Value
    $cyclesCommit = (& git -C $src rev-parse HEAD)
    $dirty = @(& git -C $src status --porcelain --untracked-files=no -- src third_party) -join "`n"
    $results = [ordered]@{}
    foreach ($arch in $HipArch) {
        $t0 = $sw.Elapsed.TotalSeconds
        $rel = "src/kernel/device/hip/kernel_$arch.fatbin.zst"
        $buildArgs = @('--build', $build, '--target', $rel, '--parallel', "$Jobs")
        Write-Host "> cmake $($buildArgs -join ' ')"
        & cmake @buildArgs
        $ok = $LASTEXITCODE -eq 0
        $f = Join-Path $kernelDir "kernel_$arch.fatbin.zst"
        if ($ok -and (Test-Path $f)) {
            Copy-Item $f $KernelOutDir -Force
            $results[$arch] = [ordered]@{ file = "kernel_$arch.fatbin.zst"; bytes = (Get-Item $f).Length
                sha256 = (Get-FileHash $f -Algorithm SHA256).Hash.ToLowerInvariant(); seconds = [int]($sw.Elapsed.TotalSeconds - $t0) }
            Write-Host ("kernel_{0}: {1:N1} MB in {2:N0} s" -f $arch, ((Get-Item $f).Length / 1MB), ($sw.Elapsed.TotalSeconds - $t0))
        } else {
            $results[$arch] = [ordered]@{ error = "build failed (exit $LASTEXITCODE)" }
            Write-Warning "kernel_$arch failed; continuing with the next arch"
        }
    }
    $manifest = [ordered]@{
        kind = 'rhinoscape-cycles-hip-kernels'; version = 1
        cycles_commit = $cyclesCommit; cycles_local_changes = [bool]$dirty
        hip_root = $HipRoot; hip_version = $hipVersion
        built = (Get-Date).ToUniversalTime().ToString('o'); kernels = $results
    }
    $manifest | ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 (Join-Path $KernelOutDir 'kernels-manifest.json')
    $failed = @($results.Keys | Where-Object { $results[$_].Contains('error') })
    Write-Host ("HIP kernels: {0} built, {1} failed{2} -> {3} ({4:N0} s)" -f ($results.Count - $failed.Count), $failed.Count,
        $(if ($failed) { " ($($failed -join ', '))" } else { '' }), $KernelOutDir, $sw.Elapsed.TotalSeconds)
    if ($failed.Count -eq $results.Count) { throw 'no HIP kernel was built' }
    return
}

$buildArgs = @('--build', $build, '--target', 'install')
if ($Jobs -gt 0) { $buildArgs += @('--parallel', "$Jobs") }
Invoke-Native cmake $buildArgs
$tTotal = $sw.Elapsed.TotalSeconds

Write-Host ("cycles-{0}: configure {1:N0} s, build+install {2:N0} s -> {3}" -f $flavor, $tConfigure, ($tTotal - $tConfigure), $install)
