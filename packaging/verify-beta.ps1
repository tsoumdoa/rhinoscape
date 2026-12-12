#Requires -Version 7.4
# Validate a newly built single-package Yak against its staging directory.
param(
    [Parameter(Mandatory)][string]$File,
    [Parameter(Mandatory)][string]$Dir,
    [Parameter(Mandatory)][string]$Version,
    [switch]$Reference
)
$ErrorActionPreference = 'Stop'
$stage = Split-Path $File
$name = Split-Path $File -Leaf
if ($name -notmatch "^rhinoscape-$([regex]::Escape($Version))-rh8_\d+-win\.yak$") {
    throw "Unexpected beta filename $name"
}
if (Test-Path $Dir) { throw 'Verification requires a new folder.' }
$pkg = Join-Path $Dir 'yak'
[IO.Compression.ZipFile]::ExtractToDirectory($File, $pkg)
$files = @(Get-ChildItem -LiteralPath $stage -Recurse -File -Force | Where-Object FullName -ne $File)
if (@(Get-ChildItem $pkg -File -Force -Recurse).Count -ne $files.Count) {
    throw 'Yak file count differs from the staged package.'
}
foreach ($item in $files) {
    $rel = [IO.Path]::GetRelativePath($stage, $item.FullName)
    if ($rel -match '(^|\\)(RhinoCommon\.dll|.*\.pdb)$') { throw "Unexpected file $rel" }
    $path = Join-Path $pkg $rel
    # Yak serializes YAML again and adds a platform field.
    if ($rel -eq 'manifest.yml') {
        $manifest = Get-Content -LiteralPath $path
        if ($manifest -notcontains 'name: rhinoscape' -or $manifest -notcontains "version: $Version" -or
            $manifest -notcontains 'platform: win') { throw 'Incorrect Yak metadata' }
        continue
    }
    if ((Get-FileHash -LiteralPath $path).Hash -ne (Get-FileHash -LiteralPath $item.FullName).Hash) {
        throw "Wrong payload hash for $rel"
    }
}
Write-Host "Verified $($files.Count) files in $name"
$app = Join-Path $pkg 'app'
$exe = Join-Path $app 'Rhinoscape.App.exe'
foreach ($tfm in 'net48','net7.0') {
    $plugin = Join-Path $pkg $tfm
    $assembly = [Reflection.AssemblyName]::GetAssemblyName("$plugin/Rhinoscape.rhp")
    if ($assembly.Version.ToString(3) -ne $Version.Split('-')[0]) { throw "Mismatched $tfm version" }
}
Add-Type -Path "$pkg/net7.0/Rhinoscape.Plugin.Core.dll"
foreach ($tfm in 'net48','net7.0') {
    $found = [Rhinoscape.Plugin.Core.AppLocator]::Resolve($null, "$pkg/$tfm", $null)
    if ($found.Source -ne 'sibling' -or $found.Path -ne $exe) { throw "$tfm cannot find bundled renderer" }
}
$backend = if ($Reference) { 'Reference' } else { 'Cycles' }
$info = [Diagnostics.ProcessStartInfo]::new($exe)
$info.WorkingDirectory = $Dir
$info.UseShellExecute = $false
$info.RedirectStandardOutput = $true
$info.RedirectStandardError = $true
foreach ($key in @($info.Environment.Keys)) {
    if ($key -like 'RHINOSCAPE_*') { [void]$info.Environment.Remove($key) }
}
$image = Join-Path $Dir 'smoke.png'
foreach ($arg in '--smoke',$image,'--device','cpu','--samples','4','--size','320x180') {
    $info.ArgumentList.Add($arg)
}
$process = [Diagnostics.Process]::Start($info)
$stdout = $process.StandardOutput.ReadToEndAsync()
$stderr = $process.StandardError.ReadToEndAsync()
if (!$process.WaitForExit(120000)) { $process.Kill($true); throw 'Renderer timed out.' }
$log = $stdout.Result + $stderr.Result
$log | Set-Content "$Dir/smoke.log"
if ($process.ExitCode -ne 0 -or !$log.Contains("smoke: core $app\rhinoscape_core.dll") -or
    $log -notmatch "smoke: session $backend on Cpu " -or (Get-Item $image).Length -lt 1000) {
    throw "Packaged $backend smoke render failed. See $Dir/smoke.log"
}
Write-Host "Verified both plugin paths and $backend smoke render in $Dir"
