#requires -Version 7.4
param([string]$PackageVerificationDir, [string]$Rhino = 'C:\Program Files\Rhino 8\System\Rhino.exe',
      [ValidateSet('Millimeters','Meters')][string]$Units = 'Millimeters',
      [string]$InstalledPackage)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot\..\..").Path
$work = [IO.Directory]::CreateTempSubdirectory('rs-check-').FullName
Write-Host "Writeback evidence in $work"
if ($work -match ' ') { throw 'Use a space-free TEMP directory for /runscript' }
dotnet publish "$PSScriptRoot\Writeback" -c Release -o "$work\probe" -v q
if ($LASTEXITCODE) { throw 'Probe build failed' }
if ($InstalledPackage) {
    $materials = Join-Path $InstalledPackage app/Materials
    $plugin = (Resolve-Path "$InstalledPackage/net7.0/Rhinoscape.rhp").Path
} elseif ($PackageVerificationDir) {
    $app = @(Get-ChildItem "$PackageVerificationDir\msi-admin" -Recurse -Filter Rhinoscape.App.exe)
    if ($app.Count -ne 1) { throw 'Expected one extracted app' }
    $materials = Join-Path $app[0].DirectoryName Materials
    $plugin = (Resolve-Path "$PackageVerificationDir\yak\net7.0\Rhinoscape.rhp").Path
} else {
    dotnet build "$repo\plugin\src\Rhinoscape.Plugin" -c Release -v q
    if ($LASTEXITCODE) { throw 'Plugin build failed' }
    $materials = "$repo\assets\materials"
    $plugin = "$repo\plugin\src\Rhinoscape.Plugin\bin\Release\net7.0\Rhinoscape.rhp"
}
Copy-Item -LiteralPath $materials -Destination "$work\probe\Materials" -Recurse
Copy-Item -LiteralPath "$PSScriptRoot\Writeback\probe.py" -Destination "$work\probe.py"
$environment = @{
    RS_PROBE_DIR = $work
    RS_PROBE_UNITS = $Units
    RHINOSCAPE_VERBOSE = '1'
    RS_SMOKE_RHP = $plugin
    RHINOSCAPE_APP_PATH = "$work\probe\Rhinoscape.Probe.exe"
}
$setup = Join-Path $work ((Split-Path $work -Leaf) + '-setup.3dm')
$script = "_-RunPythonScript $work\probe.py"
$commands = "$script _-Open $setup $script _RhinoscapeOpen"
$p = Start-Process -FilePath $Rhino -ArgumentList @('/nosplash', ('/runscript="' + $commands + '"')) -WindowStyle Hidden -Environment $environment -PassThru
try {
    $end = [datetime]::UtcNow.AddSeconds(100)
    while (!$p.WaitForExit(500)) {
        if (Test-Path "$work\error") { throw (Get-Content "$work\error" -Raw) }
        if (Test-Path "$work\passed") { [void]$p.WaitForExit(6000); break }
        if ([datetime]::UtcNow -gt $end) { throw 'Writeback timeout' }
    }
    if (!(Test-Path "$work\passed")) { throw 'Rhino stopped early' }
} finally {
    if (!$p.HasExited) { Stop-Process -InputObject $p }
}
Write-Host "PASS ($Units): material assignment and save, recall, reopen, auto recall, forget"
