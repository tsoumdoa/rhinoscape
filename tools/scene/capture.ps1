#requires -Version 7.4
<#
Capture a Rhino model as a .rsscene file (docs/scene-file.md) without touching the original.

Copies the model to a fresh temp folder, starts Rhino 8 hidden, loads the built plugin,
applies a view, runs RhinoscapeOpen with RHINOSCAPE_SAVE_SCENE set so the app writes the
scene after Rhino's snapshot, waits for the file, then closes the app and Rhino it started.
Coordinates are metres in the model's world frame, whatever its units.

  # Describe the model (extents, named views, layers) into a JSON file:
  pwsh tools/scene/capture.ps1 -Model 'C:\models\house.3dm' -Info info.json
  # Capture a named view:
  pwsh tools/scene/capture.ps1 -Model 'C:\models\house.3dm' -NamedView 'Front' -Out artifacts/scenes/front.rsscene
  # Capture a camera (vertical field of view in degrees; -ShiftY moves the frame up in frame
  # heights, for a level two-point view):
  pwsh tools/scene/capture.ps1 -Model 'C:\models\house.3dm' -Eye 14.5,-22,8.8 -Target 0,-0.4,1.3 -FovY 36.5 -Out artifacts/scenes/x.rsscene
  # Write a coordinate list that starts with a minus sign as -Eye:'-1.8,-13.5,1.6'.
  # The three reference scenes in artifacts/scenes were captured with:
  #   -Eye 14.5,-22,8.8 -Target 0,-0.4,1.0 -FovY 33                              house-exterior
  #   -Eye:'-1.8,-13.5,1.6' -Target:'-0.2,-3.6,1.6' -FovY 50 -ShiftY 0.08          house-eye (two-point)
  #   -Eye:'-2.55,0.91,1.65' -Target:'-3.6,-2.27,1.65' -FovY 54 -ShiftY:'-0.12'    house-interior (two-point)
  # Then render it headlessly:
  app/src/Rhinoscape.App/bin/Release/net10.0/win-x64/Rhinoscape.App.exe --scene artifacts/scenes/x.rsscene --smoke x.png

Builds nothing: build the solution in Release first (dotnet build rhinoscape.slnx -c Release).
Requires a licensed Rhino 8. The app window appears while Rhino streams the scene.
#>
param(
    [Parameter(Mandatory)][string]$Model,
    [string]$Out,
    [string]$Info,
    [string]$NamedView,
    [string]$Eye,      # x,y,z in metres
    [string]$Target,   # x,y,z in metres
    [double]$FovY = 40,
    [double]$ShiftY = 0,
    [switch]$Parallel,
    [double]$HeightM = 20,
    [string]$Size = '1280x720',
    [string]$AppDir,
    [string]$Rhp,
    [string]$Rhino = 'C:\Program Files\Rhino 8\System\Rhino.exe',
    [int]$TimeoutSec = 300
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot\..\..").Path
if (!$AppDir) { $AppDir = "$repo\app\src\Rhinoscape.App\bin\Release\net10.0\win-x64" }
if (!$Rhp) { $Rhp = "$repo\plugin\src\Rhinoscape.Plugin\bin\Release\net7.0\Rhinoscape.rhp" }
$exe = (Resolve-Path "$AppDir\Rhinoscape.App.exe").Path
$Rhp = (Resolve-Path $Rhp).Path
$Model = (Resolve-Path -LiteralPath $Model).Path
if (!(Test-Path "$AppDir\rhinoscape_core.dll")) { throw "No render core next to $exe" }
if (!$Info -and !$Out) { throw 'Give -Out <file.rsscene> or -Info <file.json>' }
if (!$Info -and !$NamedView -and (!$Eye -or !$Target)) { throw 'Give -NamedView or -Eye x,y,z -Target x,y,z' }
function ConvertTo-Point([string]$text) { if ($text) { ,@($text -split ',' | ForEach-Object { [double]::Parse($_, [Globalization.CultureInfo]::InvariantCulture) }) } }
$eyePoint = ConvertTo-Point $Eye; $targetPoint = ConvertTo-Point $Target
$w, $h = $Size -split 'x' | ForEach-Object { [int]$_ }

$work = [IO.Directory]::CreateTempSubdirectory('rs-capture-').FullName
if ($work -match ' ') { throw "Rhino /runscript needs a space-free temp path: $work" }
Write-Host "Capture work folder: $work"
Copy-Item -LiteralPath $Model -Destination "$work\model.3dm"   # never open the original
Copy-Item "$PSScriptRoot\capture.py" "$work\capture.py"

$py = "_-RunPythonScript $work\capture.py "
if ($Info) {
    'info quit' | Set-Content "$work\ops.txt" -Encoding ascii
    $commands = "_-Open $work\model.3dm " + $py + $py + '_-Exit _No'
    $outFile = $null
} else {
    $outFile = [IO.Path]::GetFullPath($Out)
    New-Item -ItemType Directory -Force (Split-Path $outFile) | Out-Null
    if (Test-Path -LiteralPath $outFile) { Remove-Item -LiteralPath $outFile }
    @{ named_view = $NamedView; eye = $eyePoint; target = $targetPoint; fov_y = $FovY; shift_y = $ShiftY
       projection = if ($Parallel) { 'parallel' } else { 'perspective' }; height_m = $HeightM; width = $w; height = $h } |
        ConvertTo-Json | Set-Content "$work\view.json" -Encoding utf8
    'init view wait quit' | Set-Content "$work\ops.txt" -Encoding ascii
    $commands = $py + "_-Open $work\model.3dm " + $py + '_RhinoscapeOpen ' + $py + '_RhinoscapeClose ' + $py + '_-Exit _No'
}
$environment = @{
    RS_CAPTURE_DIR = $work
    RS_CAPTURE_RHP = $Rhp
    RS_CAPTURE_TIMEOUT = "$TimeoutSec"
    RHINOSCAPE_APP_PATH = $exe
    RHINOSCAPE_CORE_DIR = $AppDir
}
if ($outFile) { $environment.RHINOSCAPE_SAVE_SCENE = $outFile }
$clock = [Diagnostics.Stopwatch]::StartNew()
# An installed Rhinoscape package can win the plugin registration on alternate Rhino starts.
# The script then refuses the run (it must use the built plugin) and the next start loads ours.
for ($attempt = 1; $attempt -le 3; $attempt++) {
    Remove-Item "$work\failure.txt", "$work\counter", "$work\finished" -ErrorAction SilentlyContinue
    $rhinoProcess = Start-Process -FilePath $Rhino -ArgumentList @('/nosplash', "/runscript=`"$commands`"") `
        -WindowStyle Hidden -Environment $environment -PassThru
    $apps = [Collections.Generic.HashSet[int]]::new()
    try {
        $deadline = [datetime]::UtcNow.AddSeconds($TimeoutSec + 120)
        while (!$rhinoProcess.WaitForExit(500)) {
            # Remember the app instances this Rhino started, to close only those.
            Get-CimInstance Win32_Process -Filter "ParentProcessId=$($rhinoProcess.Id) AND Name='Rhinoscape.App.exe'" |
                ForEach-Object { [void]$apps.Add([int]$_.ProcessId) }
            if (Test-Path "$work\failure.txt") { break }
            if (Test-Path "$work\finished") {
                if (!$rhinoProcess.WaitForExit(15000)) { Stop-Process -Id $rhinoProcess.Id -Force }
                break
            }
            if ([datetime]::UtcNow -gt $deadline) { throw "Rhino timed out (pid $($rhinoProcess.Id)). See $work\capture.log" }
        }
    } finally {
        if (!$rhinoProcess.HasExited) { Stop-Process -Id $rhinoProcess.Id -Force }
        foreach ($id in $apps) {
            $app = Get-Process -Id $id -ErrorAction SilentlyContinue
            if ($app -and $app.Path -eq $exe) {
                [void]$app.CloseMainWindow()
                if (!$app.WaitForExit(10000)) { Stop-Process -Id $id -Force }
            }
        }
    }
    if (!(Test-Path "$work\failure.txt") -or !(Select-String "$work\failure.txt" -Pattern 'loaded the plugin from' -Quiet)) { break }
    Write-Host "Attempt $attempt loaded another Rhinoscape plugin; restarting Rhino."
}
if (Test-Path "$work\capture.log") { Get-Content "$work\capture.log" }
if (Test-Path "$work\failure.txt") { throw "Capture failed: $(Get-Content "$work\failure.txt" -Raw)" }
if ($Info) {
    Copy-Item "$work\info.json" $Info
    Write-Host "Model description: $([IO.Path]::GetFullPath($Info))"
} else {
    if (!(Test-Path -LiteralPath $outFile)) { throw "No scene file was written. See $work" }
    Write-Host ("Saved {0} ({1:N1} MB) in {2:N0} s" -f $outFile, ((Get-Item $outFile).Length / 1MB), $clock.Elapsed.TotalSeconds)
}
Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue   # kept only when a capture fails
