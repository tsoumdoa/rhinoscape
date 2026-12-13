#requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$House,
    [string]$Tower,
    [string]$PackageVerificationDir,
    [ValidateSet('interior','exterior','section','sync','all','diagrams','sun','lamps','photos','stress','locked','motion')][string]$Case = 'all',
    [ValidateSet('hip','cpu')][string]$Device = 'hip',
    [string]$InstalledPackage,
    [switch]$PrintChecks,
    [switch]$UseInstalledApp,
    [string]$Rhino = 'C:\Program Files\Rhino 8\System\Rhino.exe'
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot\..\..").Path
$work = [IO.Directory]::CreateTempSubdirectory('rs-m0-').FullName
Write-Host "Evidence in $work"
$gpu = Get-CimInstance Win32_VideoController | Where-Object Name -like '*8060S*' | Select-Object -First 1
if (!$gpu) { throw 'M0 requires the Radeon 8060S' }
@{ printChecks = [bool]($PrintChecks -and $Case -eq 'diagrams'); driver = $gpu.DriverVersion; rhino = (Get-Item $Rhino).VersionInfo.FileVersion } |
    ConvertTo-Json | Set-Content "$work\host.json" -Encoding utf8
if ($work -match ' ') { throw 'Use a space-free TEMP directory for /runscript' }
Copy-Item -LiteralPath $House -Destination "$work\house.3dm"
if ($Case -in 'all','sync','exterior','stress','locked') {
    if (!$Tower) { throw 'Supply -Tower for the exterior fixture' }
    Copy-Item -LiteralPath $Tower -Destination "$work\tower.3dm"
}
Copy-Item -LiteralPath "$PSScriptRoot\step.py" -Destination "$work\s.py"
if ($UseInstalledApp) {
    if (!$InstalledPackage -or $PackageVerificationDir) { throw 'Provide only -InstalledPackage with -UseInstalledApp.' }
    $plugin = (Resolve-Path "$InstalledPackage/net7.0/Rhinoscape.rhp").Path
} elseif ($PackageVerificationDir) {
    $app = @(Get-ChildItem "$PackageVerificationDir\msi-admin" -Recurse -Filter Rhinoscape.App.exe)
    if ($app.Count -ne 1) { throw 'Expected one extracted app from packaging/verify.ps1' }
    Copy-Item -LiteralPath $app[0].DirectoryName -Destination "$work\app" -Recurse
    $plugin = (Resolve-Path "$PackageVerificationDir\yak\net7.0\Rhinoscape.rhp").Path
} else {
    if ($InstalledPackage) {
        $plugin = (Resolve-Path "$InstalledPackage/net7.0/Rhinoscape.rhp").Path
    } else {
        dotnet build "$repo\plugin\src\Rhinoscape.Plugin" -c Release -v q
        if ($LASTEXITCODE) { throw 'Plugin build failed' }
        $plugin = "$repo\plugin\src\Rhinoscape.Plugin\bin\Release\net7.0\Rhinoscape.rhp"
    }
    dotnet publish "$repo\app\src\Rhinoscape.App" -c Release --artifacts-path "$work\build" -o "$work\app" -v q
    if ($LASTEXITCODE) { throw 'App publish failed' }
}
$appDir = if ($UseInstalledApp) { "$InstalledPackage\app" } else { "$work\app" }
if (!(Test-Path "$appDir\rhinoscape_core.dll")) { throw 'Missing native core' }
$exe = (Resolve-Path "$appDir\Rhinoscape.App.exe").Path
$environment = @{
    RS_M0_DIR = $work
    RS_M0_CASE = $Case
    RS_M0_PRINT = if ($PrintChecks -and $Case -eq 'diagrams') { '1' } else { '0' }
    RS_M0_DEVICE = $Device
    RS_SMOKE_RHP = $plugin
    RS_SMOKE_SUN = if ($Case -eq 'sun') { '1' } else { '0' }
    RS_SMOKE_LAMPS = if ($Case -eq 'lamps') { '1' } else { '0' }
    RS_M0_EXE = $exe
    RHINOSCAPE_APP_PATH = if (!$UseInstalledApp) { $exe }
    RHINOSCAPE_CORE_DIR = if (!$UseInstalledApp) { $appDir }
}
$commands = [Text.StringBuilder]::new()
$steps = [Collections.Generic.List[string]]::new()
function Add-RhinoCommand([string]$command) { [void]$commands.Append("$command ") }
function Add-Step([string]$step) {
    $steps.Add($step)
    Add-RhinoCommand "_-RunPythonScript $work\s.py"
}
function Add-Load([string]$file, [string]$kind, [string]$label) {
    Add-Step "open $label"
    Add-RhinoCommand "_-Open $work\$file.3dm"
    Add-Step "check $file $kind"
    Add-RhinoCommand '_RhinoscapeOpen'
    Add-Step "capture $label"
}
function Add-Update([string]$label) {
    Add-RhinoCommand '_RhinoscapeStatus'
    Add-Step "capture $label"
}
if ($InstalledPackage) { Add-RhinoCommand '_RhinoscapeStatus' }
Add-Step 'init plugin'
$fixtures = switch ($Case) {
    'all' { 'interior','exterior','section' }
    'sync' { 'exterior','interior' }
    'stress' { 'exterior','interior' }
    'motion' { 'motion' }
    'locked' { 'exterior' }
    'diagrams' { 'section' }
    'sun' { 'section' }
    'lamps' { 'interior' }
    'photos' { 'facade','room' }
    default { $Case }
}
foreach ($kind in $fixtures) {
    $inputFile = if ($kind -eq 'exterior') { 'tower' } else { 'house' }
    Add-RhinoCommand "_-Open $work\$inputFile.3dm"
    Add-Step "prepare $kind"
}
if ($Case -eq 'motion') {
    Add-Load motion motion flight
    Add-Step 'await motion'
    Add-RhinoCommand '_RhinoscapeClose'
} elseif ($Case -eq 'locked') {
    Add-Load exterior exterior locked
    Add-Step 'camera exterior 1'
    Add-RhinoCommand '_RhinoscapeStatus'
    Add-Step 'await navigation'
    Add-Step 'move exterior'
    Add-Update moved
    Add-Step 'await cancellation'
    Add-Step 'await resync'
    Add-RhinoCommand '_RhinoscapeClose'
} elseif ($Case -eq 'photos') {
    foreach ($preset in 'morning-sun','golden-hour','overcast-soft','gallery-white','dusk-interior') {
        $kind = if ($preset -in 'gallery-white','dusk-interior') { 'room' } else { 'facade' }
        Add-Load $kind $kind $preset
        Add-RhinoCommand '_RhinoscapeClose'
    }
} elseif ($Case -eq 'lamps') {
    Add-Load interior interior unlit
    foreach ($label in 'warm','blue','off') {
        Add-Step "lamp $label"
        Add-Update $label
    }
    Add-RhinoCommand '_RhinoscapeClose'
} elseif ($Case -eq 'sun') {
    Add-Load section section morning
    foreach ($label in 'evening','dim','disabled','restored') {
        Add-Step "sun $label"
        Add-Update $label
    }
    Add-RhinoCommand '_RhinoscapeClose'
} elseif ($Case -eq 'diagrams') {
    foreach ($mode in 'Clay','Line','Paper','Muted') {
        Add-Load section section $mode
        Add-RhinoCommand '_RhinoscapeClose'
    }
} elseif ($Case -ne 'sync') {
    foreach ($kind in $fixtures) {
        if ($Case -eq 'stress' -and $kind -ne 'exterior') { continue }
        Add-Load $kind $kind $kind
        foreach ($n in 1..20) {
            Add-Step "camera $kind $n"
            Add-Update "$kind-$n"
        }
        if ($kind -eq 'section') {
            Add-Step 'unclip section'
            Add-Update 'unclipped'
        }
        Add-RhinoCommand '_RhinoscapeClose'
    }
}
if ($Case -in 'sync','all','stress') {
    Add-Load exterior exterior baseline
    Add-Step 'move exterior'
    Add-Update move
    Add-Step 'save moved'
    Add-Step 'before undo'
    Add-RhinoCommand '_Undo'
    Add-Update undo
    Add-Step 'hide exterior'
    Add-Update hide
    Add-Step 'save hidden'
    Add-Step 'block exterior'
    Add-Update block
    Add-Step 'save edited'
    Add-Step 'kill reconnect'
    Add-RhinoCommand '_RhinoscapeOpen'
    Add-Step 'capture reconnect'
    # Leave the session active during the document switch to exercise CloseDocument.
    Add-Load interior interior switched
    Add-Load exterior exterior restored
    Add-Load moved exterior fresh-move
    Add-Load hidden exterior fresh-hide
    Add-Load edited exterior fresh-block
    Add-RhinoCommand '_RhinoscapeClose'
}
Add-Step 'finish run'
Add-RhinoCommand '_-Exit _No'
$steps | Set-Content -LiteralPath "$work\steps.txt" -Encoding ascii
if ($commands.Length -gt 31000) { throw 'Command line too long' }
$p = Start-Process -FilePath $Rhino -ArgumentList @('/nosplash', "/runscript=`"$commands`"") -WindowStyle Hidden -Environment $environment -PassThru
try {
    $deadline = [datetime]::UtcNow.AddMinutes(6)
    while (!$p.WaitForExit(500)) {
        if (Test-Path "$work\failure.txt") { throw (Get-Content "$work\failure.txt" -Raw) }
        if (Test-Path "$work\finished") { [void]$p.WaitForExit(6000); break }
        if ([datetime]::UtcNow -gt $deadline) { throw 'Rhino timeout' }
    }
    if (!(Test-Path "$work\finished")) { throw "Rhino stopped early. See $work\run.log" }
} finally {
    if (!$p.HasExited) { Stop-Process -InputObject $p }
    if (!$UseInstalledApp) {
        Get-Process -Name Rhinoscape.App -ErrorAction SilentlyContinue | Where-Object Path -eq $exe |
            ForEach-Object { [void]$_.CloseMainWindow() }
    }
}
python "$PSScriptRoot\verify.py" $work --case $Case --device $Device
if ($LASTEXITCODE) { throw "M0 check failed. See $work" }
