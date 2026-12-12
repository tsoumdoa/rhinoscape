<#
.SYNOPSIS
  Fetch the pinned standalone Cycles source and its Windows x64 precompiled
  library bundle into the rhinoscape deps folder (outside the repo).

.DESCRIPTION
  Clones https://projects.blender.org/blender/cycles.git, checks out the pinned
  commit, initialises the lib/windows_x64 submodule at the revision that commit
  pins (Blender's precompiled library bundle), then pulls only the git-lfs
  objects Cycles needs for our configuration (Release libraries of OIIO, OCIO,
  OpenEXR, Embree, OIDN, TBB, ... about 250 MB instead of the full 6.7 GB,
  which is mostly LLVM, USD, Python and debug libraries). Files not pulled stay
  as small LFS pointer files, which is enough for CMake's existence checks.

  -FullLibs runs Cycles' own "make update" step instead
  (src/cmake/make_update.py --no-cycles), which pulls everything.

  Needs: git, git-lfs (and python for -FullLibs) on PATH.
  See docs/cycles-build.md for why these commits were chosen.

.EXAMPLE
  pwsh tools/cycles/fetch.ps1
  pwsh tools/cycles/fetch.ps1 -DepsDir D:\rs-deps
#>
[CmdletBinding()]
param(
    [string]$DepsDir = $(if ($env:RS_DEPS_DIR) { $env:RS_DEPS_DIR } else { Join-Path $HOME 'rhinoscape-deps' }),
    # Cycles release/5.2 head = "Release: Bump to 5.2.3 release" (2026-10-21).
    [string]$CyclesCommit = 'c2dc903f88163ffc2aca8d7c7ff386f69d1118c2',
    # lib/windows_x64 submodule revision pinned by $CyclesCommit (checked, not chosen).
    [string]$ExpectedLibCommit = '60d6e96b917568278d400a4024c98da0fb777338',
    [string]$CyclesUrl = 'https://projects.blender.org/blender/cycles.git',
    [switch]$FullLibs
)

# Top-level folders of lib/windows_x64 that a CPU + HIP + OIDN build without
# OSL/USD/Alembic/OpenVDB/OpenSubdiv/GUI actually uses (found by configuring).
$LibInclude = @(
    'OpenImageIO', 'opencolorio', 'openexr', 'imath', 'fmt', 'jpeg', 'png', 'webp',
    'openjpeg', 'openjph', 'aom', 'embree', 'openimagedenoise', 'tbb', 'zlib',
    'zstd', 'pthreads', 'pugixml', 'pystring', 'openpgl', 'hiprt'
)
# Single files from folders we do not pull whole. The bundled Embree is built with
# SYCL support, so linking embree4_sycl.lib needs the SYCL import library, and
# embree4.dll loads the SYCL runtime DLLs at start-up (dpcpp is 1+ GB in total).
$LibIncludeFiles = @(
    'dpcpp/lib/sycl8.lib', 'dpcpp/bin/sycl8.dll', 'dpcpp/bin/ur_loader.dll',
    'dpcpp/bin/ur_win_proxy_loader.dll', 'dpcpp/bin/ur_adapter_level_zero.dll',
    'dpcpp/bin/ur_adapter_level_zero_v2.dll'
)
$LibExclude = @('*_d.lib', '*_d.dll', '*_debug.lib', '*_debug.dll', '*.pdb', '**/debug/**')

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-Native {
    param([string]$Exe, [string[]]$Arguments)
    Write-Host "> $Exe $($Arguments -join ' ')"
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Exe failed with exit code $LASTEXITCODE" }
}

foreach ($tool in @('git') + $(if ($FullLibs) { @('python') } else { @() })) {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "$tool not found on PATH" }
}
& git lfs version | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'git-lfs is not installed (https://git-lfs.com)' }

New-Item -ItemType Directory -Force -Path $DepsDir | Out-Null
$src = Join-Path $DepsDir 'cycles'
$sw = [Diagnostics.Stopwatch]::StartNew()

if (-not (Test-Path (Join-Path $src '.git'))) {
    Invoke-Native git @('clone', '--no-checkout', $CyclesUrl, $src)
}
Push-Location $src
try {
    $have = (& git rev-parse --verify --quiet "$CyclesCommit^{commit}")
    if (-not $have) { Invoke-Native git @('fetch', 'origin') }
    Invoke-Native git @('-c', 'advice.detachedHead=false', 'checkout', '--force', $CyclesCommit)

    # Local patches (tools/cycles/patches/*.patch), re-applied after every forced checkout.
    foreach ($patch in Get-ChildItem (Join-Path $PSScriptRoot 'patches') -Filter '*.patch' | Sort-Object Name) {
        & git apply --reverse --check $patch.FullName 2>$null
        if ($LASTEXITCODE -eq 0) { Write-Host "Patch already applied: $($patch.Name)"; continue }
        Invoke-Native git @('apply', '--whitespace=nowarn', $patch.FullName)
        Write-Host "Applied patch: $($patch.Name)"
    }

    $libLine = (& git ls-tree HEAD lib/windows_x64)
    $libCommit = ($libLine -split '\s+')[2]
    if ($libCommit -ne $ExpectedLibCommit) {
        Write-Warning "lib/windows_x64 is pinned at $libCommit, expected $ExpectedLibCommit. Update docs/cycles-build.md."
    }

    if ($FullLibs) {
        # Cycles' own library fetch: submodule checkout without LFS smudge, then git lfs pull.
        Invoke-Native python @('src/cmake/make_update.py', '--no-cycles')
    } else {
        # Same two-stage process as make_update.py, but with a filtered LFS pull.
        Invoke-Native git @('config', '--local', 'submodule.lib/windows_x64.update', 'checkout')
        $env:GIT_LFS_SKIP_SMUDGE = '1'
        try { Invoke-Native git @('submodule', 'update', '--init', '--progress', 'lib/windows_x64') }
        finally { Remove-Item env:GIT_LFS_SKIP_SMUDGE }
        $inc = (@($LibInclude | ForEach-Object { "$_/**" }) + $LibIncludeFiles) -join ','
        $exc = $LibExclude -join ','
        Invoke-Native git @('-C', 'lib/windows_x64', 'lfs', 'pull', "--include=$inc", "--exclude=$exc")
    }

    $actual = (& git -C lib/windows_x64 rev-parse HEAD)
    if ($actual -ne $libCommit) { throw "lib/windows_x64 is at $actual, expected $libCommit" }
    # Make sure the libraries we need are real files, not LFS pointers (a partial pull).
    foreach ($probe in 'tbb/lib/tbb12.lib', 'embree/lib/embree4.lib', 'dpcpp/lib/sycl8.lib', 'openimagedenoise/lib/OpenImageDenoise.lib', 'OpenImageIO/lib/OpenImageIO.lib') {
        $f = Join-Path 'lib/windows_x64' $probe
        if (-not (Test-Path $f) -or (Get-Item $f).Length -lt 1024) { throw "$f missing or still an LFS pointer; re-run this script" }
    }
}
finally { Pop-Location }

$libDir = Join-Path $src 'lib/windows_x64'
$bytes = (Get-ChildItem -Recurse -File -Force $libDir -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
Write-Host ("Cycles {0} and lib/windows_x64 {1} ready in {2} ({3:N2} GB working tree, {4:N0} s)" -f `
    $CyclesCommit.Substring(0, 10), $ExpectedLibCommit.Substring(0, 10), $src, ($bytes / 1GB), $sw.Elapsed.TotalSeconds)
