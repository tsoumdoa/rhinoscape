#requires -Version 7.4
param([Parameter(Mandatory)][string]$PhotoRun, [string]$Rhino = 'C:\Program Files\Rhino 8\System\Rhino.exe')
$ErrorActionPreference = 'Stop'
$work = [IO.Directory]::CreateTempSubdirectory('rs-compare-').FullName
Write-Host "Reference evidence in $work"
if ($work -match ' ') { throw 'Use a space-free TEMP directory for /runscript' }
Copy-Item -LiteralPath "$PSScriptRoot\raytraced.py" -Destination "$work\capture.py"
foreach ($name in 'facade','room') {
    Copy-Item -LiteralPath "$PhotoRun\$name.3dm" -Destination "$work\$name.3dm"
    $commands = "_-Open $work\$name.3dm _-RunPythonScript $work\capture.py _-Exit _No"
    $p = Start-Process -FilePath $Rhino -ArgumentList @('/nosplash', ('/runscript="' + $commands + '"')) -WindowStyle Hidden -Environment @{RS_COMPARE_DIR=$work} -PassThru
    try {
        if (!$p.WaitForExit(240000)) { throw "Raytraced timeout on $name" }
        if (Test-Path "$work\error") { throw (Get-Content "$work\error" -Raw) }
        if (!(Test-Path "$work\$name.png")) { throw "No reference for $name" }
    } finally {
        if (!$p.HasExited) { Stop-Process -InputObject $p }
    }
}
Get-Content "$work\reference.log"
