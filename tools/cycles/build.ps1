<#
.SYNOPSIS
  Build standalone Cycles (pinned by fetch.ps1) with MSVC + Ninja, Release.

.DESCRIPTION
  Configures only what rhinoscape needs: CPU (Embree), OpenImageDenoise, and
  optionally HIP (+ HIP RT) with precompiled kernels for a short arch list.
  OSL, USD/Hydra, Alembic, OpenVDB/NanoVDB, OpenSubdiv, CUDA/OptiX and oneAPI
  are switched off to keep build time, link surface and the licence inventory
  small. See docs/cycles-build.md.

  Output:
    <DepsDir>\build\cycles-<flavor>     CMake/Ninja build tree
    <DepsDir>\install\cycles-<flavor>   installed cycles.exe, DLLs, kernels
  where <flavor> is "cpu" or "hip".

.EXAMPLE
  pwsh tools/cycles/build.ps1                 # CPU only
  pwsh tools/cycles/build.ps1 -Hip            # CPU + HIP kernels for gfx1151
  pwsh tools/cycles/build.ps1 -Hip -HipRT -HipArch gfx1100,gfx1151   # cycles.exe only; core rejects HIP RT builds
#>
[CmdletBinding()]
param(
    [string]$DepsDir = $(if ($env:RS_DEPS_DIR) { $env:RS_DEPS_DIR } else { Join-Path $HOME 'rhinoscape-deps' }),
    [switch]$Hip,
    [switch]$HipRT,
    [string[]]$HipArch = @('gfx1151'),
    [string]$HipRoot = $(if ($env:HIP_PATH) { $env:HIP_PATH.TrimEnd('\') } else { 'C:\Program Files\AMD\ROCm\6.4' }),
    # Default: found with vswhere (any VS 2022+ with the x64 C++ tools installed).
    [string]$VcVars = '',
    [int]$Jobs = 0,
    [switch]$Clean,
    [switch]$ConfigureOnly,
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
if (-not $env:INCLUDE -or -not (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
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
foreach ($tool in 'cl', 'rc', 'cmake', 'ninja') {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "$tool not found on PATH.`n$toolchainHelp" }
}
if (-not ($env:INCLUDE -split ';' | Where-Object { $_ -and (Test-Path (Join-Path $_ 'stdio.h')) })) {
    throw "UCRT headers (stdio.h) not on INCLUDE: Windows SDK missing.`n$toolchainHelp"
}

$src = Join-Path $DepsDir 'cycles'
if (-not (Test-Path (Join-Path $src 'lib/windows_x64/tbb'))) { throw "Run tools/cycles/fetch.ps1 first (no libs in $src)" }

$flavor = if ($Hip) { 'hip' } else { 'cpu' }
$build = Join-Path $DepsDir "build/cycles-$flavor"
$install = Join-Path $DepsDir "install/cycles-$flavor"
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
    # not needed by rhinoscape M0
    '-DWITH_CYCLES_OSL=OFF',
    '-DWITH_CYCLES_USD=OFF',
    '-DWITH_CYCLES_HYDRA_RENDER_DELEGATE=OFF',
    '-DWITH_CYCLES_ALEMBIC=OFF',
    '-DWITH_CYCLES_OPENVDB=OFF',
    '-DWITH_CYCLES_NANOVDB=OFF',
    '-DWITH_CYCLES_OPENSUBDIV=OFF',
    '-DWITH_CYCLES_STANDALONE_GUI=OFF',
    '-DWITH_CYCLES_DEVICE_CUDA=OFF',
    '-DWITH_CYCLES_DEVICE_OPTIX=OFF',
    '-DWITH_CYCLES_DEVICE_ONEAPI=OFF',
    '-DBUILD_TESTING=OFF'
)
if ($HipRT) {
    Write-Warning ("-HipRT: core/ cannot link a HIP RT build yet; configuring core against this build " +
        "fails on purpose. Use it only for cycles.exe experiments.")
}
if ($Hip) {
    if (-not (Test-Path (Join-Path $HipRoot 'bin/hipcc.exe'))) { throw "hipcc not found under $HipRoot (pass -HipRoot)" }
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

$buildArgs = @('--build', $build, '--target', 'install')
if ($Jobs -gt 0) { $buildArgs += @('--parallel', "$Jobs") }
Invoke-Native cmake $buildArgs
$tTotal = $sw.Elapsed.TotalSeconds

Write-Host ("cycles-{0}: configure {1:N0} s, build+install {2:N0} s -> {3}" -f $flavor, $tConfigure, ($tTotal - $tConfigure), $install)
