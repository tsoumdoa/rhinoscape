# Requires a licensed Rhino 8 and a built windows-release-cycles core with HIP.
# Run with pwsh. The published app and all evidence stay in a unique temp directory.
param([string]$Rhino = 'C:\Program Files\Rhino 8\System\Rhino.exe')
$ErrorActionPreference = 'Stop'
$repo = Resolve-Path "$PSScriptRoot\..\..\.."
$work = [IO.Directory]::CreateTempSubdirectory('rs-render-').FullName
Write-Host "Render evidence in $work"
if ($work -match ' ') { throw "Rhino /runscript needs a space-free TEMP path" }
Copy-Item "$PSScriptRoot\*.py" $work
dotnet build "$repo\plugin\src\Rhinoscape.Plugin" -c Release -v q
if ($LASTEXITCODE) { throw 'Plugin build failed' }
dotnet publish "$repo\app\src\Rhinoscape.App" -c Release -o "$work\app" -v q
if ($LASTEXITCODE -or !(Test-Path "$work\app\rhinoscape_core.dll")) { throw 'Native publish failed' }
$exe = "$work\app\Rhinoscape.App.exe"
$environment = @{
    RS_SMOKE_LOG = "$work\script.log"
    RS_SMOKE_RHP = "$repo\plugin\src\Rhinoscape.Plugin\bin\Release\net7.0\Rhinoscape.rhp"
    RS_SMOKE_RENDER_DIR = $work
    RHINOSCAPE_APP_PATH = $exe
    RHINOSCAPE_CORE_DIR = "$work\app"
}
function InvokeScriptText([string]$name) { "_-RunPythonScript $work\$name.py " }
$step = InvokeScriptText 'render_step'
$cmds = (InvokeScriptText 'scene') + (InvokeScriptText 'camera') + '_RhinoscapeOpen ' +
        $step + ('_RhinoscapeStatus ' + $step) * 21 + '_RhinoscapeClose ' + (InvokeScriptText 'quit') + '_Exit '
$process = Start-Process -FilePath $Rhino -WindowStyle Hidden -Environment $environment -ArgumentList @('/nosplash', "/runscript=`"$cmds`"") -PassThru
try {
    $deadline = [datetime]::UtcNow.AddSeconds(150)
    while (!$process.WaitForExit(500)) {
        if (Test-Path "$work\finished") {
            # RhinoApp.Exit occasionally hangs after the unsaved test document is closed.
            if (!$process.WaitForExit(10000)) { Stop-Process -InputObject $process }
            break
        }
        if ([datetime]::UtcNow -gt $deadline) { throw "Rhino timed out (test pid $($process.Id))." }
    }
} finally {
    # Close only the app started from this run's isolated publish.
    Get-Process -Name Rhinoscape.App -ErrorAction SilentlyContinue | Where-Object Path -eq $exe |
        ForEach-Object { [void]$_.CloseMainWindow() }
}
Get-Content "$work\script.log"
if (Test-Path "$work\failure.txt") { throw (Get-Content "$work\failure.txt" -Raw) }
$rows = @(Get-Content "$work\steps.txt")
$rows
if ($rows.Count -ne 22 -or ($rows | Where-Object { $_ -notmatch ' Cycles Hip Gpu [1-9]\d* ' }) -or
    (Select-String -Path "$work\script.log" -Pattern 'EXC ' -Quiet)) { throw 'Incomplete HIP/GPU render test' }
$hashes = foreach ($row in $rows) {
    $png = ($row.Split(' ')[2] -replace '\.txt$', '.png')
    (Get-FileHash -LiteralPath "$work\$png").Hash
}
if (($hashes | Sort-Object -Unique).Count -ne 22) { throw 'An edit produced a duplicate image' }
if ($rows[0].Split(' ')[8] -eq $rows[1].Split(' ')[8]) { throw 'Moving the box did not change geometry coverage' }
$times = $rows | Where-Object { $_ -like 'camera *' } | ForEach-Object { [double]$_.Split(' ')[1] } | Sort-Object
Write-Host "PASS. Camera p95 $($times[18]) ms over $($times.Count) changes"
