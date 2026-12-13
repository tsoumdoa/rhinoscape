<#
  Live check of material library assignment (F8) in Rhino 8, on a COPY of a model.

  Copies -Model into a new temp folder and opens only the copy. Loads the built .rhp, starts
  driver.py (answers MaterialClient's commands from a UI timer, between Rhino commands) and runs
  RhinoscapeOpen, which launches MaterialClient as "the app" (RHINOSCAPE_APP_PATH). The client
  then checks, through the protocol only:
    - refusals: nothing selected, unknown material, other catalogue, stale/unknown layer, a miss
    - selection: two objects get the PBR material, a second drop reuses it, two undos restore
    - layer: the layer gets the material, undo restores it
    - viewport drop: a ray through a visible triangle changes only the object hit, undo restores
  Rhino quits without saving (the copy is marked unmodified). Needs a licensed Rhino 8.

  Build first:  dotnet build plugin/src/Rhinoscape.Plugin
  Run:          pwsh plugin/tests/rhino-materials/run-materials.ps1 -Model C:\models\house.3dm
#>
param(
    [Parameter(Mandatory = $true)][string]$Model,
    [string]$Framework = 'net7.0',
    [string]$Configuration = 'Debug',
    [string]$Rhino = 'C:\Program Files\Rhino 8\System\Rhino.exe',
    [int]$TimeoutSeconds = 300,
    [string]$InstalledPackage
)
$ErrorActionPreference = 'Stop'
$repo = Resolve-Path "$PSScriptRoot\..\..\.."
$rhp = Join-Path $repo "plugin\src\Rhinoscape.Plugin\bin\$Configuration\$Framework\Rhinoscape.rhp"
if ($InstalledPackage) { $rhp = (Resolve-Path "$InstalledPackage/$Framework/Rhinoscape.rhp").Path }
if (-not (Test-Path $rhp)) { throw "Build the plug-in first: $rhp not found" }
if (-not (Test-Path -LiteralPath $Model)) { throw "Model not found: $Model" }

$clientProj = Join-Path $PSScriptRoot 'MaterialClient\MaterialClient.csproj'
dotnet build $clientProj -c $Configuration --nologo -v q | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'MaterialClient build failed' }
$clientExe = Join-Path $PSScriptRoot "MaterialClient\bin\$Configuration\net10.0\Rhinoscape.MaterialClient.exe"
if (-not (Test-Path (Join-Path (Split-Path $clientExe) 'Materials\library.json'))) { throw 'MaterialClient has no Materials folder' }

# /runscript cannot quote paths with spaces reliably: stage everything in a space-free temp dir.
$work = [IO.Directory]::CreateTempSubdirectory('rhinoscape-materials-').FullName
if ($work -match ' ') { throw "Temp path contains spaces: $work" }
Write-Host "Evidence in $work"
Copy-Item "$PSScriptRoot\driver.py" $work -Force
$copy = Join-Path $work ('model' + [IO.Path]::GetExtension($Model))
Copy-Item -LiteralPath $Model $copy
Write-Host "Working on the copy $copy"

$pluginLog = Join-Path $env:LOCALAPPDATA 'rhinoscape\logs\plugin.log'
$oldLines = @(Get-Content $pluginLog -ErrorAction SilentlyContinue).Count
$env:RS_MAT_DIR = $work
$env:RS_MAT_RHP = $rhp
$env:RHINOSCAPE_APP_PATH = $clientExe

$cmds = "_-RunPythonScript $work\driver.py _RhinoscapeOpen"
$p = Start-Process -FilePath $Rhino -ArgumentList @('/nosplash', "/runscript=`"$cmds`"", "`"$copy`"") -PassThru -WindowStyle Hidden
if (-not $p.WaitForExit($TimeoutSeconds * 1000)) {
    Write-Warning "Rhino did not finish within $TimeoutSeconds s (a dialog may be blocking it); closing it."
    Stop-Process -Id $p.Id -Force
}

Write-Host '--- script log'; Get-Content (Join-Path $work 'script.log') -ErrorAction SilentlyContinue
Write-Host '--- client log'; Get-Content (Join-Path $work 'client.log') -ErrorAction SilentlyContinue
Write-Host '--- plugin log (material lines)'
$log = @(Get-Content $pluginLog -ErrorAction SilentlyContinue | Select-Object -Skip $oldLines)
$log | Select-String -Pattern 'material|launched app|app connected|session closed|ERROR' | ForEach-Object { $_.Line }

$failed = 0
if ($log | Select-String 'ERROR') { Write-Host 'FAIL errors in plugin log'; $failed++ }
$done = Join-Path $work 'client-done'
$result = if (Test-Path $done) { (Get-Content $done -Raw).Trim() } else { 'missing' }
Write-Host "client result: $result"
if ($result -ne 'PASS') { $failed++ }
if ((Get-FileHash -LiteralPath $Model).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) {
    Write-Warning 'The copy changed on disk (it should never be saved).'; $failed++
}
Write-Host $(if ($failed -eq 0) { 'MATERIALS PASS' } else { "MATERIALS FAIL ($failed)" })
exit $failed
