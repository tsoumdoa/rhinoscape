<#
  Rhino 8 end-to-end smoke test for the rhinoscape plug-in and protocol.

  Starts Rhino, loads the built .rhp, builds a scene (box, nested and mirrored blocks, a layer
  hierarchy, an initially hidden layer) and runs RhinoscapeOpen, which launches SmokeClient as
  "the app" (RHINOSCAPE_APP_PATH) with --pipe. After each scripted edit (move, delete, hide
  parent layer, undo x2, camera) the client checks that its incrementally updated scene equals
  a fresh snapshot from a new session. RhinoscapeClose must end the session with Goodbye.
  Needs a licensed, signed-in Rhino 8.

  Build first:  dotnet build plugin/src/Rhinoscape.Plugin
  Run:          pwsh plugin/tests/rhino-smoke/run-smoke.ps1 [-Framework net7.0] [-Verbose]
#>
param(
    [string]$Framework = 'net7.0',
    [string]$Configuration = 'Debug',
    [string]$Rhino = 'C:\Program Files\Rhino 8\System\Rhino.exe',
    [int]$TimeoutSeconds = 240
)
$ErrorActionPreference = 'Stop'
$repo = Resolve-Path "$PSScriptRoot\..\..\.."
$rhp = Join-Path $repo "plugin\src\Rhinoscape.Plugin\bin\$Configuration\$Framework\Rhinoscape.rhp"
if (-not (Test-Path $rhp)) { throw "Build the plug-in first: $rhp not found" }

$clientProj = Join-Path $PSScriptRoot 'SmokeClient\SmokeClient.csproj'
dotnet build $clientProj -c $Configuration --nologo -v q | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'SmokeClient build failed' }
$clientExe = Join-Path $PSScriptRoot "SmokeClient\bin\$Configuration\net10.0\Rhinoscape.SmokeClient.exe"

# /runscript cannot quote paths with spaces reliably: stage the scripts in a space-free temp dir.
$work = [IO.Directory]::CreateTempSubdirectory('rhinoscape-smoke-').FullName
Write-Host "Smoke evidence in $work"
Copy-Item "$PSScriptRoot\*.py" $work -Force
if ($work -match ' ') { throw "Temp path contains spaces: $work" }

$pluginLog = Join-Path $env:LOCALAPPDATA 'rhinoscape\logs\plugin.log'
$oldLines = @(Get-Content $pluginLog -ErrorAction SilentlyContinue).Count
$env:RS_SMOKE_DIR = $work
$env:RS_SMOKE_LOG = Join-Path $work 'script.log'
$env:RS_SMOKE_RHP = $rhp
$env:RHINOSCAPE_APP_PATH = $clientExe
if ($VerbosePreference -eq 'Continue') { $env:RHINOSCAPE_VERBOSE = '1' }

function Py([string]$name) { "_-RunPythonScript $work\$name " }
$cmds = (Py 'scene.py') + '_RhinoscapeOpen ' + (Py 'wait.py') +
        (Py 'edit_move.py') + '_RhinoscapeStatus ' + (Py 'wait.py') +
        (Py 'edit_delete.py') + '_RhinoscapeStatus ' + (Py 'wait.py') +
        (Py 'hide_layer.py') + '_RhinoscapeStatus ' + (Py 'wait.py') +
        '_Undo _Undo _RhinoscapeStatus ' + (Py 'wait.py') +
        (Py 'camera.py') + '_RhinoscapeStatus ' + (Py 'wait.py') +
        (Py 'wait.py') + '_RhinoscapeClose ' + (Py 'quit.py')

$p = Start-Process -FilePath $Rhino -WindowStyle Hidden -ArgumentList @('/nosplash', "/runscript=`"$cmds`"") -PassThru
if (-not $p.WaitForExit($TimeoutSeconds * 1000)) {
    Stop-Process -Id $p.Id -Force
    # RhinoApp.Exit() from a script occasionally leaves Rhino open; that is not a plug-in failure.
    if (Get-Content $pluginLog -ErrorAction SilentlyContinue | Select-Object -Skip $oldLines | Select-String 'session closed' -Quiet) {
        Write-Warning 'Rhino did not exit by itself after the test finished; it was closed.'
    } else {
        Write-Warning "Rhino did not finish within $TimeoutSeconds s (a dialog may be blocking it)."
    }
}
$done = Join-Path $work 'client-done'
for ($i = 0; $i -lt 100 -and -not (Test-Path $done); $i++) { Start-Sleep -Milliseconds 300 }

Write-Host '--- script log'; Get-Content (Join-Path $work 'script.log') -ErrorAction SilentlyContinue
Write-Host '--- client log'; Get-Content (Join-Path $work 'client.log') -ErrorAction SilentlyContinue
Write-Host '--- plugin log (summary)'
$log = @(Get-Content $pluginLog -ErrorAction SilentlyContinue | Select-Object -Skip $oldLines)
$log | Select-String -Pattern 'plugin loaded|launched app|app connected|app disconnected|Delta #|session closed|ERROR' | ForEach-Object { $_.Line }

$failed = 0
$steps = Get-ChildItem $work -Filter 'client-step-*' | Sort-Object { [int]($_.Name -replace '\D', '') }
foreach ($s in $steps) {
    $r = (Get-Content $s.FullName -Raw).Trim()
    Write-Host ("{0} {1}" -f $s.Name, ($r -split "`n")[0])
    if (-not $r.StartsWith('PASS')) { $failed++ }
}
if ($steps.Count -lt 7) { Write-Host "FAIL only $($steps.Count) of 7 steps completed"; $failed++ }
$checks = [ordered]@{
    'plug-in loaded'       = 'INFO  plugin loaded'
    'app launched'         = 'launched app'
    'app connected'        = 'app connected'
    'session closed'       = 'session closed'
}
foreach ($c in $checks.GetEnumerator()) {
    $ok = [bool]($log | Select-String -Pattern $c.Value)
    Write-Host ("{0} {1}" -f ($(if ($ok) { 'PASS' } else { 'FAIL' })), $c.Key)
    if (-not $ok) { $failed++ }
}
if ($log | Select-String 'ERROR') { Write-Host 'FAIL errors in plugin log'; $failed++ }
$clientResult = if (Test-Path $done) { (Get-Content $done -Raw).Trim() } else { 'missing' }
Write-Host "client result: $clientResult"
if ($clientResult -ne 'PASS') { $failed++ }
Write-Host $(if ($failed -eq 0) { 'SMOKE PASS' } else { "SMOKE FAIL ($failed)" })
exit $failed
