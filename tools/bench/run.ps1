# rhinoscape M0 hardware benchmark wrapper.
#   .\run.ps1                                   # full matrix -> results\<date>-strix-halo.json
#   .\run.ps1 -Devices HIP,HIPRT -Tag rerun     # GPU-only rerun
param(
    [string]$Blender = "C:\Program Files\Blender Foundation\Blender 5.2\blender.exe",
    [string[]]$Fixtures = @("interior", "exterior", "axon"),
    [string[]]$Devices = @("CPU", "HIP", "HIPRT"),
    [string[]]$Denoise = @("cpu", "gpu"),
    [string]$Spp = "1,16,128",
    [string]$Tag = "strix-halo",
    [string]$Python = "python"
)
$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$date = Get-Date -Format "yyyy-MM-dd"
$results = Join-Path $here "results\$date-$Tag.json"
& $Python -c "import psutil" 2>$null
if ($LASTEXITCODE -ne 0) { throw "psutil is required: $Python -m pip install psutil" }
& $Python (Join-Path $here "run_bench.py") --blender $Blender `
    --fixtures ($Fixtures -join ",") --devices ($Devices -join ",") `
    --denoise ($Denoise -join ",") --spp $Spp --results $results
if ($LASTEXITCODE -ne 0) { throw "run_bench.py failed ($LASTEXITCODE)" }
Write-Host "results: $results"
