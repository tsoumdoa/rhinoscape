#Requires -Version 7.4
<#
.SYNOPSIS
  Builds the Windows v0 packages: a per-user app installer (MSI) and the Rhino 8 Yak
  package of the plugin. Output: artifacts/packages (git-ignored).

.DESCRIPTION
  1. Publishes the app self-contained for win-x64 with the native core, its DLLs and the
     Cycles HIP kernel (staged by Rhinoscape.App.csproj from core/build), and marks the
     app host as a GUI program so neither the Start menu nor the plugin opens a console.
  2. Builds the plugin for net48 and net7.0 and packs them with Rhino 8's Yak.exe.
  3. Generates the WiX source from packaging/wix/Package.wxs and builds the MSI with a
     WiX 5 dotnet tool kept under %TEMP%\rhinoscape-tools (installed there on first use).
  4. Runs packaging/verify.ps1 on the results unless -SkipVerify.

  All intermediate output (obj/bin via --artifacts-path, publish, staging) goes to
  -WorkDir, so the shared checkout's bin/obj folders are not touched. Nothing is
  installed, registered, signed or uploaded.

  Needs: .NET 10 SDK, a native core build under core/build (core\build.cmd
  windows-release-cycles), Rhino 8 (for Yak.exe only; Rhino is not started), and
  nuget.org access the first time the WiX tool is fetched.

.EXAMPLE
  pwsh -File packaging/build.ps1
#>
[CmdletBinding()]
param(
    # Build one prerelease package instead of the MSI and connector pair.
    [ValidateRange(1, 65535)][int]$YakBeta,
    [switch]$Reference,
    [string]$OutDir,
    [string]$WorkDir,
    [string]$ToolsDir = (Join-Path ([IO.Path]::GetTempPath()) 'rhinoscape-tools'),
    [string]$WixVersion = '5.0.2',
    [string]$YakExe = (Join-Path $env:ProgramFiles 'Rhino 8\System\Yak.exe'),
    # Ship without the HIP kernel (CPU-only core build). Default: fail if it is missing.
    [switch]$AllowNoHipKernel,
    # Verify notice hashes and coverage against the packaged runtime.
    [switch]$RequireNotices,
    [switch]$SkipVerify,
    # Passed to verify.ps1: skip the headless CPU render of the extracted app.
    [switch]$SkipSmoke
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $false

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if ($Reference -and !$YakBeta) { throw '-Reference requires -YakBeta.' }
if ($YakBeta) {
    if ($SkipVerify -or $SkipSmoke) { throw 'A beta requires verification and a smoke render.' }
    $RequireNotices = $true
    if (!$OutDir) { $OutDir = Join-Path $repo 'artifacts\beta' }
}
if (-not $OutDir) { $OutDir = Join-Path $repo 'artifacts\packages' }
if (-not $WorkDir) {
    $WorkDir = Join-Path ([IO.Path]::GetTempPath()) ("rhinoscape-pack\" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
$OutDir = [IO.Path]::GetFullPath($OutDir)
$WorkDir = [IO.Path]::GetFullPath($WorkDir)
if (Test-Path $WorkDir) {
    if (Get-ChildItem $WorkDir -Force | Select-Object -First 1) { throw "WorkDir '$WorkDir' exists and is not empty; pass a new one." }
}
New-Item -ItemType Directory -Force $WorkDir, $OutDir | Out-Null

function Invoke-Step([string]$What, [scriptblock]$Block) {
    Write-Host "==> $What" -ForegroundColor Cyan
    & $Block
    if ($LASTEXITCODE) { throw "$What failed (exit $LASTEXITCODE)" }
}

function New-NameGuid([string]$Name) {
    # Stable component GUIDs: name-based (RFC 4122 v5 layout) over a fixed namespace string.
    $sha = [Security.Cryptography.SHA1]::Create()
    $b = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes("rhinoscape-msi/" + $Name.ToLowerInvariant()))[0..15]
    $b[6] = ($b[6] -band 0x0F) -bor 0x50
    $b[8] = ($b[8] -band 0x3F) -bor 0x80
    $hex = -join ($b | ForEach-Object { $_.ToString('x2') })
    return '{0}-{1}-{2}-{3}-{4}' -f $hex.Substring(0, 8), $hex.Substring(8, 4), $hex.Substring(12, 4), $hex.Substring(16, 4), $hex.Substring(20, 12)
}

# ---------------------------------------------------------------- version
[xml]$props = Get-Content (Join-Path $repo 'Directory.Build.props')
$version = @($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Version '$version' in Directory.Build.props is not MAJOR.MINOR.PATCH" }
$publishArgs = @()
if ($YakBeta) {
    $version += "-beta.$YakBeta"
    $native = if ($Reference) { 'release' } else { 'release-cycles' }
    $core = Join-Path $repo "core/build/$native"
    $expected = if ($Reference) { 'OFF' } else { 'ON' }
    if (!(Select-String -LiteralPath "$core/CMakeCache.txt" -Pattern "^RS_WITH_CYCLES:BOOL=$expected$" -Quiet)) {
        throw "Wrong core build in $core"
    }
    $publishArgs = @("-p:RsCoreBuildDir=$core/")
}
$commit = (git -C $repo rev-parse --short HEAD 2>$null)
$dirty = [bool](git -C $repo status --porcelain 2>$null)
Write-Host "rhinoscape $version (commit $commit$(if ($dirty) { ', working tree has local changes' }))"
Write-Host "work dir: $WorkDir"

$build = Join-Path $WorkDir 'build'
$appOut = Join-Path $WorkDir 'publish\app'

# ---------------------------------------------------------------- app
Invoke-Step 'Publish app (self-contained win-x64)' {
    dotnet publish (Join-Path $repo 'app\src\Rhinoscape.App\Rhinoscape.App.csproj') `
        -c Release -r win-x64 --self-contained true `
        --artifacts-path $build -o $appOut -v minimal -nologo `
        -p:ContinuousIntegrationBuild=true -p:DebugType=None -p:RsGuiHost=true "-p:Version=$version" @publishArgs
}

$exe = Join-Path $appOut 'Rhinoscape.App.exe'
foreach ($required in @($exe, (Join-Path $appOut 'rhinoscape_core.dll'), (Join-Path $appOut 'Rhinoscape.App.dll'))) {
    if (-not (Test-Path $required)) { throw "Publish is missing $required (build core/ first: core\build.cmd windows-release-cycles)" }
}
$kernels = @(Get-ChildItem (Join-Path $appOut 'lib') -File -Recurse -ErrorAction SilentlyContinue | Where-Object Name -like 'kernel_*')
if ($Reference -and ($kernels -or (Test-Path "$appOut/OpenImageIO.dll"))) {
    throw 'A reference build must not include Cycles dependencies.'
}
if (-not $kernels -and -not $AllowNoHipKernel -and -not $Reference) {
    throw 'Publish has no Cycles GPU kernel under lib\ (expected lib\kernel_gfx*.fatbin.zst from a HIP core build). Pass -AllowNoHipKernel for a CPU-only package.'
}

# Ship everything the publish produced except debug symbols.
$payloadDir = Join-Path $WorkDir 'payload\app'
New-Item -ItemType Directory -Force $payloadDir | Out-Null
Get-ChildItem $appOut -Recurse -File | Where-Object Extension -ne '.pdb' | ForEach-Object {
    $rel = [IO.Path]::GetRelativePath($appOut, $_.FullName)
    $dst = Join-Path $payloadDir $rel
    New-Item -ItemType Directory -Force (Split-Path $dst) | Out-Null
    Copy-Item $_.FullName $dst
}
if ($RequireNotices) {
    Invoke-Step 'Verify notice hashes and runtime coverage' {
        python -I (Join-Path $repo 'tools\notices\collect.py') --check $payloadDir |
            Set-Content (Join-Path $WorkDir 'notice-coverage.txt')
    }
} elseif (!(Test-Path (Join-Path $payloadDir 'ThirdPartyNotices\index.txt'))) {
    Write-Warning 'The third-party notice index is missing from the installer.'
}

# ---------------------------------------------------------------- plugin + yak
$yakStage = Join-Path $WorkDir 'payload\yak'
foreach ($tfm in 'net48', 'net7.0') {
    $o = Join-Path $WorkDir "publish\plugin\$tfm"
    Invoke-Step "Build plugin ($tfm)" {
        dotnet build (Join-Path $repo 'plugin\src\Rhinoscape.Plugin\Rhinoscape.Plugin.csproj') `
            -c Release -f $tfm --artifacts-path $build -o $o -v minimal -nologo `
            -p:ContinuousIntegrationBuild=true -p:DebugType=None -p:IncludeSourceRevisionInInformationalVersion=false "-p:Version=$version"
    }
    $dst = Join-Path $yakStage $tfm
    New-Item -ItemType Directory -Force $dst | Out-Null
    # The plugin, its two managed dependencies and (net7.0) the runtime descriptors. RhinoCommon is supplied by Rhino.
    $files = @('Rhinoscape.rhp', 'Rhinoscape.Plugin.Core.dll', 'Rhinoscape.Protocol.dll')
    if ($tfm -eq 'net7.0') { $files += 'Rhinoscape.deps.json' }
    foreach ($f in $files) {
        $src = Join-Path $o $f
        if (-not (Test-Path $src)) { throw "Plugin build ($tfm) is missing $f" }
        Copy-Item $src $dst
    }
    if (Get-ChildItem $o -Filter 'RhinoCommon.dll' -Recurse) { throw "Plugin output ($tfm) contains RhinoCommon.dll; it must come from Rhino" }
}
$template = 'yak/manifest.yml'
if ($YakBeta) {
    $flavour = if ($Reference) { 'cpu' } else { 'cycles' }
    $template = "yak/beta-$flavour.yml"
    Copy-Item -LiteralPath $payloadDir -Destination (Join-Path $yakStage 'app') -Recurse
}
(Get-Content (Join-Path $PSScriptRoot $template) -Raw).Replace('@VERSION@', $version) |
    Set-Content (Join-Path $yakStage 'manifest.yml') -NoNewline -Encoding utf8NoBOM

if (-not (Test-Path $YakExe)) { throw "Yak.exe not found at $YakExe (Rhino 8 System folder); pass -YakExe" }
Push-Location $yakStage
try {
    Invoke-Step 'Pack Yak package' { & $YakExe build --platform win }
} finally { Pop-Location }
$yak = @(Get-ChildItem $yakStage -Filter '*.yak')
if ($yak.Count -ne 1) { throw "Expected one .yak in $yakStage, found $($yak.Count)" }

if ($YakBeta) {
    $output = Join-Path $OutDir $flavour
    New-Item -ItemType Directory -Force $output | Out-Null
    & "$PSScriptRoot/verify-beta.ps1" -File $yak[0].FullName -Dir "$WorkDir/verify" -Version $version -Reference:$Reference
    Copy-Item -LiteralPath $yak[0].FullName -Destination $output
    $hash = (Get-FileHash -LiteralPath $yak[0].FullName).Hash.ToLowerInvariant()
    "$hash  $($yak[0].Name)" | Set-Content "$output/$($yak[0].Name).sha256" -Encoding ascii
    Write-Host "Verified $output/$($yak[0].Name) ($commit)"
    return
}

# ---------------------------------------------------------------- msi
$wix = Join-Path $ToolsDir "wix-$WixVersion\wix.exe"
if (-not (Test-Path $wix)) {
    Invoke-Step "Fetch WiX $WixVersion into $ToolsDir" {
        dotnet tool install wix --version $WixVersion --tool-path (Split-Path $wix)
    }
}
$wixVer = (& $wix --version).Trim()
if (-not $wixVer.StartsWith($WixVersion)) { throw "Unexpected WiX version $wixVer at $wix" }

function ConvertTo-XmlAttr([string]$s) { [Security.SecurityElement]::Escape($s) }

$allDirs = @('') + @(Get-ChildItem $payloadDir -Recurse -Directory | ForEach-Object { [IO.Path]::GetRelativePath($payloadDir, $_.FullName) }) |
    Sort-Object { $_ } -Culture ([cultureinfo]::InvariantCulture)
$dirIds = @{ '' = 'appInstallDir' }
$i = 0
foreach ($d in $allDirs) { if ($d) { $dirIds[$d] = "appDir$((++$i))" } }

# Nested <Directory> tree under appInstallDir.
function Get-DirXml([string]$parent, [int]$indent) {
    $sb = [Text.StringBuilder]::new()
    $children = $allDirs | Where-Object { $_ -and ((Split-Path $_ -Parent) -eq $parent) }
    foreach ($c in $children) {
        $pad = ' ' * $indent
        [void]$sb.AppendLine("$pad<Directory Id=`"$($dirIds[$c])`" Name=`"$(ConvertTo-XmlAttr (Split-Path $c -Leaf))`">")
        [void]$sb.Append((Get-DirXml $c ($indent + 2)))
        [void]$sb.AppendLine("$pad</Directory>")
    }
    $sb.ToString()
}

# One component per folder: HKCU key path (per-user profile rule), its files, and a
# RemoveFolder so the folder goes away on uninstall once it is empty.
$comps = [Text.StringBuilder]::new()
$refs = [Text.StringBuilder]::new()
$fileCount = 0
$ci = 0
foreach ($d in $allDirs) {
    $ci++
    $cid = "appFiles$ci"
    $key = if ($d) { $d } else { '.' }
    [void]$comps.AppendLine("    <Component Id=`"$cid`" Directory=`"$($dirIds[$d])`" Guid=`"$(New-NameGuid "dir:$key")`">")
    [void]$comps.AppendLine("      <RegistryValue Root=`"HKCU`" Key=`"Software\rhinoscape\Installer\Folders`" Name=`"$(ConvertTo-XmlAttr $key)`" Type=`"integer`" Value=`"1`" KeyPath=`"yes`" />")
    [void]$comps.AppendLine("      <RemoveFolder Id=`"rm$ci`" On=`"uninstall`" />")
    $files = Get-ChildItem (Join-Path $payloadDir $d) -File | Sort-Object Name -Culture ([cultureinfo]::InvariantCulture)
    foreach ($f in $files) {
        $fileCount++
        [void]$comps.AppendLine("      <File Id=`"f$fileCount`" Source=`"$(ConvertTo-XmlAttr $f.FullName)`" Name=`"$(ConvertTo-XmlAttr $f.Name)`" />")
    }
    [void]$comps.AppendLine('    </Component>')
    [void]$refs.AppendLine("      <ComponentRef Id=`"$cid`" />")
}

$wxs = (Get-Content (Join-Path $PSScriptRoot 'wix\Package.wxs') -Raw).
    Replace('@VERSION@', $version).
    Replace('@GUID_REG@', (New-NameGuid 'registration')).
    Replace('@GUID_SHORTCUT@', (New-NameGuid 'shortcut')).
    Replace('<!-- PAYLOAD_DIRS -->', (Get-DirXml '' 10).TrimEnd()).
    Replace('<!-- PAYLOAD_REFS -->', $refs.ToString().TrimEnd()).
    Replace('  </Package>', $comps.ToString() + '  </Package>')
$wxsPath = Join-Path $WorkDir 'msi\rhinoscape.wxs'
New-Item -ItemType Directory -Force (Split-Path $wxsPath) | Out-Null
Set-Content $wxsPath $wxs -Encoding utf8NoBOM

$msiName = "rhinoscape-$version-win-x64.msi"
$msi = Join-Path $WorkDir "msi\$msiName"
Invoke-Step "Build MSI ($fileCount files)" {
    & $wix build $wxsPath -arch x64 -o $msi -intermediatefolder (Join-Path $WorkDir 'msi\obj') -nologo
}

# ---------------------------------------------------------------- output
$outMsi = Join-Path $OutDir $msiName
$outYak = Join-Path $OutDir $yak[0].Name
Copy-Item $msi $outMsi -Force
Copy-Item $yak[0].FullName $outYak -Force
Copy-Item $wxsPath (Join-Path $OutDir "rhinoscape-$version-win-x64.wxs") -Force

$contents = [Collections.Generic.List[string]]::new()
$contents.Add("# rhinoscape $version, commit $commit$(if ($dirty) { ' + local changes' }), WiX $wixVer, $(Get-Date -Format s)")
$contents.Add("# $msiName installs to %LOCALAPPDATA%\Programs\rhinoscape")
Get-ChildItem $payloadDir -Recurse -File | Sort-Object FullName -Culture ([cultureinfo]::InvariantCulture) | ForEach-Object {
    $contents.Add(('{0}  {1,12}  {2}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Length, [IO.Path]::GetRelativePath($payloadDir, $_.FullName)))
}
$contents.Add("# $($yak[0].Name)")
Get-ChildItem $yakStage -Recurse -File | Where-Object Extension -ne '.yak' | Sort-Object FullName -Culture ([cultureinfo]::InvariantCulture) | ForEach-Object {
    $contents.Add(('{0}  {1,12}  {2}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Length, [IO.Path]::GetRelativePath($yakStage, $_.FullName)))
}
Set-Content (Join-Path $OutDir "rhinoscape-$version.contents.txt") $contents -Encoding utf8NoBOM
@($outMsi, $outYak) | ForEach-Object { '{0} *{1}' -f (Get-FileHash $_ -Algorithm SHA256).Hash.ToLowerInvariant(), (Split-Path $_ -Leaf) } |
    Set-Content (Join-Path $OutDir "rhinoscape-$version.SHA256SUMS") -Encoding utf8NoBOM

Write-Host ''
Write-Host "MSI: $outMsi ($([math]::Round((Get-Item $outMsi).Length / 1MB, 1)) MB, $fileCount files)"
Write-Host "Yak: $outYak"

if (-not $SkipVerify) {
    & (Join-Path $PSScriptRoot 'verify.ps1') -Msi $outMsi -Yak $outYak -PayloadDir $payloadDir `
        -WorkDir (Join-Path $WorkDir 'verify') -WixExe $wix -SkipSmoke:$SkipSmoke -AllowNoHipKernel:$AllowNoHipKernel
    if ($LASTEXITCODE) { throw "verify.ps1 failed (exit $LASTEXITCODE)" }
}
