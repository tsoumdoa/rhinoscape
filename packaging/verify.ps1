#Requires -Version 7.4
<#
.SYNOPSIS
  Checks the packages built by packaging/build.ps1 without installing anything.

.DESCRIPTION
  - Reads the MSI tables (read-only) and checks the per-user, narrow-uninstall rules:
    no elevation flag, no custom actions/services/environment/file associations,
    HKCU\Software\rhinoscape\Installer only, files only under
    %LOCALAPPDATA%\Programs\rhinoscape, RemoveFolder only for its own folders.
  - Extracts the MSI with an administrative install (msiexec /a) into -WorkDir. This
    unpacks files only: no product registration, registry, shortcut or ARP entry.
  - Compares every extracted file with the build payload (SHA-256), checks the native
    core, HIP kernel and GUI subsystem.
  - Opens the .yak (a zip), checks the manifest and both plugin builds.
  - Loads Rhinoscape.Plugin.Core.dll from the .yak in a child pwsh and runs AppLocator
    from a Yak-like plugin folder against the extracted install with no setting or
    environment override: it must resolve the installed app.
  - Unless -SkipSmoke, renders the demo scene headless on Cycles CPU from the extracted
    app (no RHINOSCAPE_* variables, outside the repo) and checks the core it loaded.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Msi,
    [Parameter(Mandatory)][string]$Yak,
    # Staged payload from build.ps1, to compare file by file. Optional.
    [string]$PayloadDir,
    [string]$WorkDir = (Join-Path ([IO.Path]::GetTempPath()) ("rhinoscape-verify\" + (Get-Date -Format 'yyyyMMdd-HHmmss'))),
    # WiX 5 wix.exe for ICE validation; build.ps1's cached copy by default.
    [string]$WixExe = (Join-Path ([IO.Path]::GetTempPath()) 'rhinoscape-tools\wix-5.0.2\wix.exe'),
    [string]$ExpectedSigner,
    [switch]$SkipSmoke,
    [switch]$AllowNoHipKernel
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$Msi = (Resolve-Path $Msi).Path
$Yak = (Resolve-Path $Yak).Path
$WorkDir = [IO.Path]::GetFullPath($WorkDir)
if ((Test-Path $WorkDir) -and (Get-ChildItem $WorkDir -Force | Select-Object -First 1)) { throw "WorkDir '$WorkDir' is not empty" }
New-Item -ItemType Directory -Force $WorkDir | Out-Null

$failures = [Collections.Generic.List[string]]::new()
function Check([bool]$ok, [string]$what) {
    if ($ok) { Write-Host "  ok    $what" -ForegroundColor Green }
    else { Write-Host "  FAIL  $what" -ForegroundColor Red; $failures.Add($what) }
}

function Assert-PublisherSignature([string]$Path) {
    if (!$ExpectedSigner) { return }
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or !$signature.TimeStamperCertificate -or
        $signature.SignerCertificate.Thumbprint -ne $ExpectedSigner) {
        throw "Expected a valid timestamped signature from the selected publisher on $Path"
    }
}
Assert-PublisherSignature $Msi

# ------------------------------------------------------------------ MSI tables
Write-Host "==> MSI tables: $Msi" -ForegroundColor Cyan
$installer = New-Object -ComObject WindowsInstaller.Installer
$db = $installer.OpenDatabase($Msi, 0)   # 0 = read-only

function Get-Rows([string]$sql, [int]$cols) {
    $rows = [Collections.Generic.List[object[]]]::new()
    $view = $db.OpenView($sql)
    [void]$view.Execute()
    while ($null -ne ($rec = $view.Fetch())) {
        $r = [object[]]::new($cols)
        for ($c = 1; $c -le $cols; $c++) { $r[$c - 1] = if ($rec.IsNull($c)) { $null } else { $rec.StringData($c) } }
        $rows.Add($r)
    }
    [void]$view.Close()
    , $rows
}
function Test-Table([string]$name) { (Get-Rows "SELECT ``Name`` FROM ``_Tables`` WHERE ``Name``='$name'" 1).Count -gt 0 }

$props = @{}
foreach ($r in (Get-Rows 'SELECT `Property`,`Value` FROM `Property`' 2)) { $props[$r[0]] = $r[1] }
$si = $db.SummaryInformation(0)
$wordCount = [int]$si.Property(15)
Check (-not $props.ContainsKey('ALLUSERS')) 'per-user: ALLUSERS not set'
Check (($wordCount -band 8) -ne 0) 'summary info: elevated privileges not required'
Check ($props['ProductVersion'] -match '^\d+\.\d+\.\d+$') "ProductVersion $($props['ProductVersion'])"
Check ($props['UpgradeCode'] -eq '{D12D4A6D-5340-4F37-8F63-26D7193D2361}') 'UpgradeCode is the fixed rhinoscape code'

foreach ($t in 'CustomAction', 'ServiceInstall', 'ServiceControl', 'Environment', 'IniFile', 'RemoveIniFile',
    'RemoveRegistry', 'MoveFile', 'DuplicateFile', 'Extension', 'ProgId', 'Verb', 'Class', 'TypeLib', 'AppId',
    'SelfReg', 'Font', 'MIME', 'ODBCDataSource', 'ODBCDriver', 'ReserveCost', 'LockPermissions', 'MsiLockPermissionsEx') {
    $present = (Test-Table $t) -and ((Get-Rows "SELECT * FROM ``$t``" 1).Count -gt 0)
    Check (-not $present) "no $t entries"
}

# Directory tree: everything we own hangs off appInstallDir = LocalAppDataFolder\Programs\rhinoscape.
$dirs = @{}
foreach ($r in (Get-Rows 'SELECT `Directory`,`Directory_Parent`,`DefaultDir` FROM `Directory`' 3)) { $dirs[$r[0]] = @{ Parent = $r[1]; Name = ($r[2] -split '\|')[-1] } }
function Get-DirPath([string]$id) {
    $parts = @(); $d = $id
    while ($d -and $dirs.ContainsKey($d) -and $d -ne 'TARGETDIR') { $parts = , $dirs[$d].Name + $parts; if ($d -in 'LocalAppDataFolder', 'ProgramMenuFolder') { $parts[0] = "[$d]" }; $d = $dirs[$d].Parent }
    $parts -join '\'
}
Check ((Get-DirPath 'appInstallDir') -eq '[LocalAppDataFolder]\Programs\rhinoscape') "install folder $(Get-DirPath 'appInstallDir')"
$ownDirs = @($dirs.Keys | Where-Object { (Get-DirPath $_) -like '`[LocalAppDataFolder`]\Programs\rhinoscape*' })
$foreign = @($dirs.Keys | Where-Object { $_ -notin $ownDirs -and $_ -notin 'TARGETDIR', 'LocalAppDataFolder', 'ProgramMenuFolder', 'userProgramsDir' })
Check ($foreign.Count -eq 0) "no directories outside the install folder and Start menu ($($foreign -join ', '))"

$components = Get-Rows 'SELECT `Component`,`Directory_`,`KeyPath`,`Attributes` FROM `Component`' 4
$outside = @($components | Where-Object { $_[1] -notin $ownDirs -and -not ($_[0] -eq 'appShortcut' -and $_[1] -eq 'ProgramMenuFolder') })
Check ($outside.Count -eq 0) "all $($components.Count) components in the install folder (+ Start menu shortcut)"
$regKeyed = @($components | Where-Object { ([int]$_[3] -band 4) -ne 0 })
Check ($regKeyed.Count -eq $components.Count) 'every component is keyed by an HKCU registry value (per-user profile rule)'

$reg = Get-Rows 'SELECT `Registry`,`Root`,`Key`,`Name` FROM `Registry`' 4
$badReg = @($reg | Where-Object { $_[1] -ne '1' -or -not $_[2].StartsWith('Software\rhinoscape\Installer') })
Check ($reg.Count -gt 0 -and $badReg.Count -eq 0) "registry: $($reg.Count) values, all under HKCU\Software\rhinoscape\Installer"

if (Test-Table 'RemoveFile') {
    $rf = Get-Rows 'SELECT `FileKey`,`FileName`,`DirProperty`,`InstallMode` FROM `RemoveFile`' 4
    $badRf = @($rf | Where-Object { $null -ne $_[1] -or $_[2] -notin $ownDirs -or $_[3] -ne '2' })
    Check ($badRf.Count -eq 0) "RemoveFile: $($rf.Count) empty-folder removals of own folders on uninstall, no file patterns"
}

$sc = Get-Rows 'SELECT `Shortcut`,`Directory_`,`Target` FROM `Shortcut`' 3
Check ($sc.Count -eq 1 -and $sc[0][1] -eq 'ProgramMenuFolder' -and $sc[0][2] -eq '[appInstallDir]Rhinoscape.App.exe') 'one Start menu shortcut to the app'

$upg = Get-Rows 'SELECT `UpgradeCode` FROM `Upgrade`' 1
Check (@($upg | Where-Object { $_[0] -ne $props['UpgradeCode'] }).Count -eq 0) 'major upgrade only replaces earlier rhinoscape packages'

$msiFiles = (Get-Rows 'SELECT `File` FROM `File`' 1).Count
[void][Runtime.InteropServices.Marshal]::ReleaseComObject($si)
[void][Runtime.InteropServices.Marshal]::ReleaseComObject($db)
[void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer)
[GC]::Collect(); [GC]::WaitForPendingFinalizers()

# ------------------------------------------------------------------ ICE validation
if ($WixExe -and (Test-Path $WixExe)) {
    Write-Host '==> ICE validation (wix msi validate)' -ForegroundColor Cyan
    # Accepted: ICE64 for the shared %LOCALAPPDATA%\Programs folder, which the package must
    # not remove; ICE91 (per-user-only package by design); ICE61 (same-version upgrades
    # are allowed so local rebuilds of one version replace each other).
    $iceOut = & $WixExe msi validate $Msi -intermediatefolder (Join-Path $WorkDir 'ice') 2>&1 | ForEach-Object { "$_" }
    Set-Content (Join-Path $WorkDir 'ice.log') $iceOut
    $iceErrors = @($iceOut | Where-Object { $_ -match ': error ' -and $_ -notmatch 'ICE64: The directory userProgramsDir ' })
    $iceWarn = @($iceOut | Where-Object { $_ -match ': warning ' -and $_ -notmatch 'ICE(91|61):' })
    Check ($iceErrors.Count -eq 0 -and $iceWarn.Count -eq 0) "ICE: no unexpected errors or warnings$(if ($iceErrors -or $iceWarn) { ': ' + (($iceErrors + $iceWarn) -join ' | ') })"
} else {
    Write-Host '  skip  ICE validation (no -WixExe)' -ForegroundColor Yellow
}

# ------------------------------------------------------------------ admin extraction
Write-Host '==> Administrative extraction (msiexec /a, no registration)' -ForegroundColor Cyan
$extract = Join-Path $WorkDir 'msi-admin'
$log = Join-Path $WorkDir 'msiexec-admin.log'
$p = Start-Process msiexec.exe -ArgumentList @('/a', "`"$Msi`"", '/qn', "TARGETDIR=`"$extract`"", '/l*v', "`"$log`"") -Wait -PassThru
Check ($p.ExitCode -eq 0) "msiexec /a exit $($p.ExitCode) (log $log)"
$exe = @(Get-ChildItem $extract -Recurse -Filter 'Rhinoscape.App.exe' -ErrorAction SilentlyContinue)
Check ($exe.Count -eq 1) 'extracted Rhinoscape.App.exe'
if ($exe.Count -ne 1) { throw "Verification aborted: $($failures -join '; ')" }
$appDir = $exe[0].DirectoryName
foreach ($file in 'Rhinoscape.App.exe','Rhinoscape.App.dll','Rhinoscape.Protocol.dll','rhinoscape_core.dll') {
    Assert-PublisherSignature (Join-Path $appDir $file)
}
$adminRel = [IO.Path]::GetRelativePath($extract, $appDir)
Check ($adminRel -like '*\Programs\rhinoscape') "admin layout ends in Programs\rhinoscape ($adminRel)"
$extracted = @(Get-ChildItem $appDir -Recurse -File)
Check ($extracted.Count -eq $msiFiles) "extracted $($extracted.Count) files = $msiFiles File rows"

if ($PayloadDir) {
    $payload = @(Get-ChildItem $PayloadDir -Recurse -File)
    $mismatch = @()
    foreach ($f in $payload) {
        $rel = [IO.Path]::GetRelativePath($PayloadDir, $f.FullName)
        $x = Join-Path $appDir $rel
        if (-not (Test-Path $x) -or (Get-FileHash $x).Hash -ne (Get-FileHash $f.FullName).Hash) { $mismatch += $rel }
    }
    Check ($payload.Count -eq $extracted.Count -and $mismatch.Count -eq 0) "byte-identical to the $($payload.Count)-file payload$(if ($mismatch) { ': ' + ($mismatch -join ', ') })"
}

foreach ($n in 'rhinoscape_core.dll', 'Rhinoscape.App.dll', 'Rhinoscape.Protocol.dll', 'coreclr.dll', 'embree4.dll', 'tbb12.dll', 'OpenImageDenoise.dll', 'OpenImageDenoise_device_cpu.dll', 'OpenImageDenoise_device_hip.dll') {
    Check (Test-Path (Join-Path $appDir $n)) "contains $n"
}
$kernel = @(Get-ChildItem (Join-Path $appDir 'lib') -Filter 'kernel_*' -File -ErrorAction SilentlyContinue)
Check ($AllowNoHipKernel -or $kernel.Count -gt 0) "HIP kernel: $(($kernel | ForEach-Object { 'lib\' + $_.Name + ' (' + [math]::Round($_.Length / 1MB, 1) + ' MB)' }) -join ', ')"
$notices = @($extracted | Where-Object { $_.Name -match '^(ThirdPartyNotices|THIRD[-_]PARTY|NOTICE|LICENSE)' })
if ($notices) { Check $true "notices: $(($notices | ForEach-Object Name) -join ', ')" }
else { Write-Warning 'No ThirdPartyNotices/LICENSE file in the installer payload.' }
Check (@($extracted | Where-Object Extension -eq '.pdb').Count -eq 0) 'no .pdb files'

$bytes = [IO.File]::ReadAllBytes($exe[0].FullName)
$pe = [BitConverter]::ToInt32($bytes, 0x3C)
Check ([BitConverter]::ToUInt16($bytes, $pe + 24 + 68) -eq 2) 'app host uses the Windows GUI subsystem (no console window)'
Check (Test-Path (Join-Path $appDir 'hostfxr.dll')) 'self-contained (.NET runtime included)'

# ------------------------------------------------------------------ yak
Write-Host "==> Yak package: $Yak" -ForegroundColor Cyan
$yakDir = Join-Path $WorkDir 'yak'
$zip = Join-Path $WorkDir 'package.zip'
Copy-Item $Yak $zip
Expand-Archive $zip $yakDir
Remove-Item $zip
$manifest = Get-Content (Join-Path $yakDir 'manifest.yml') -Raw
Check ($manifest -match '(?m)^name:\s*rhinoscape\s*$') 'manifest name rhinoscape'
$ver = if ($manifest -match "(?m)^version:\s*'?([^'\s]+)'?") { $Matches[1] } else { '' }
Check ($ver -eq $props['ProductVersion']) "manifest version $ver matches the MSI"
Check ((Split-Path $Yak -Leaf) -match "^rhinoscape-$([regex]::Escape($ver))-rh8_\d+-win\.yak$") "file name $(Split-Path $Yak -Leaf) targets Rhino 8 on Windows"
foreach ($tfm in 'net48', 'net7.0') {
    foreach ($n in 'Rhinoscape.rhp', 'Rhinoscape.Plugin.Core.dll', 'Rhinoscape.Protocol.dll') {
        $path = Join-Path $yakDir "$tfm\$n"
        Check (Test-Path $path) "$tfm\$n"
        if (Test-Path $path) { Assert-PublisherSignature $path }
    }
}
Check (@(Get-ChildItem $yakDir -Recurse -Filter 'RhinoCommon.dll').Count -eq 0) 'no RhinoCommon.dll in the package'
$rhpVer = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $yakDir 'net7.0\Rhinoscape.rhp')).Version
Check ($rhpVer.ToString(3) -eq $ver) "plugin assembly version $rhpVer"

# ------------------------------------------------------------------ locator
Write-Host '==> Plugin locates the installed app (no setting, no environment variable)' -ForegroundColor Cyan
# The admin image ends in ...\Programs\rhinoscape, so its grandparent stands in for %LOCALAPPDATA%.
$fakeLocal = Split-Path (Split-Path $appDir)
$pluginDir = Join-Path $yakDir 'net7.0'
$script = @'
param($dll, $pluginDir, $local)
$ErrorActionPreference = 'Stop'
Remove-Item Env:RHINOSCAPE_APP_PATH -ErrorAction SilentlyContinue
Add-Type -Path $dll
$r = [Rhinoscape.Plugin.Core.AppLocator]::Resolve($null, $pluginDir, $local)
"$($r.Source)|$($r.Path)"
'@
$scriptPath = Join-Path $WorkDir 'locate.ps1'
Set-Content $scriptPath $script
$res = & pwsh -NoProfile -NonInteractive -File $scriptPath (Join-Path $pluginDir 'Rhinoscape.Plugin.Core.dll') $pluginDir $fakeLocal
$src, $path = "$res".Split('|', 2)
Check ($src -eq 'installed' -and $path -eq $exe[0].FullName) "AppLocator from the Yak plugin folder -> $src $path"

# ------------------------------------------------------------------ smoke
if (-not $SkipSmoke) {
    Write-Host '==> CPU smoke render from the extracted app' -ForegroundColor Cyan
    $png = Join-Path $WorkDir 'smoke-paper.png'
    $psi = [Diagnostics.ProcessStartInfo]::new($exe[0].FullName)
    foreach ($a in '--smoke', $png, '--backend', 'cycles', '--device', 'cpu', '--mode', 'paper', '--samples', '4', '--size', '320x180', '--timeout', '240') { $psi.ArgumentList.Add($a) }
    $psi.WorkingDirectory = $WorkDir
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    foreach ($k in @($psi.Environment.Keys)) { if ($k -like 'RHINOSCAPE_*') { [void]$psi.Environment.Remove($k) } }
    $proc = [Diagnostics.Process]::Start($psi)
    $errTask = $proc.StandardError.ReadToEndAsync()
    $outTask = $proc.StandardOutput.ReadToEndAsync()
    if (-not $proc.WaitForExit(300000)) { $proc.Kill($true); Check $false 'smoke finished within 300 s' }
    $out = $outTask.Result
    $err = $errTask.Result
    Set-Content (Join-Path $WorkDir 'smoke.log') ($out + "`n--- stderr ---`n" + $err)
    $out.Trim() -split "`n" | ForEach-Object { Write-Host "    $_" }
    Check ($proc.ExitCode -eq 0) "smoke exit $($proc.ExitCode)"
    $coreLine = ($out -split "`n" | Where-Object { $_ -like 'smoke: core *' } | Select-Object -First 1)
    Check ([bool]$coreLine -and $coreLine.Contains($appDir)) 'loaded rhinoscape_core.dll from the extracted install'
    Check ((Test-Path $png) -and (Get-Item $png).Length -gt 1000) "wrote $png"
}

Write-Host ''
if ($failures.Count) {
    Write-Host "verify: $($failures.Count) check(s) failed:" -ForegroundColor Red
    $failures | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    exit 1
}
Write-Host "verify: all checks passed (evidence in $WorkDir)" -ForegroundColor Green
exit 0
