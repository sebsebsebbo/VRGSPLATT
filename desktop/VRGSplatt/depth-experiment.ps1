<#
  Depth-prior experiment (2026-11-29): retrains a 4D dataset with depth supervision and compares to its model\.
    .\depth-experiment.ps1 20261126_205301            # priors (if missing) + 2 variants + videos
  Variants (each its own model folder next to model\):
    model_depth        depth loss (VRGSPLATT_DEPTH, weight 0.05) from depth_prior\
    model_depth_init   depth loss + dense start cloud (depth_prior\init_points.ply)
  Log: datasets\<name>_4d\depth-experiment.log ; summary printed at the end (test PSNR at 14k).
#>
param([Parameter(Mandatory)][string]$Session, [string[]]$Variants = @('depth', 'depth_init'), [string]$Weight = '0.05')
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$tools = Join-Path $HOME 'tools\4dgs'
$py = Join-Path $tools 'venv\Scripts\python.exe'
$repo = Join-Path $tools '4DGaussians'
$ds = if (Test-Path "datasets\${Session}_4d") { (Resolve-Path "datasets\${Session}_4d").Path } else { (Resolve-Path "datasets\$Session").Path }
$log = Join-Path $ds 'depth-experiment.log'
$cfg = 'arguments/vrgsplatt/default.py'
$cameras = if ((Split-Path $ds -Leaf) -like 'rig_*') { @('quest_cam1', 'pico_cam1') } else { @('cam1') }

# keep the PC awake while this runs (ES_CONTINUOUS | ES_SYSTEM_REQUIRED)
Add-Type -Namespace Vrg -Name Power -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint f);'
[Vrg.Power]::SetThreadExecutionState([uint32]'0x80000001') | Out-Null

function Log($m) { $l = "[$(Get-Date -Format 'MM-dd HH:mm:ss')] $m"; Write-Host $l; Add-Content $log $l }
$env:PYTHONUTF8 = 1
$env:VRGSPLATT_CAMERAS = 'fixed'

if (-not (Test-Path "$ds\depth_prior\init_points.ply")) {
    Log 'depth priors'
    & $py -I depth_priors.py $ds --init 2>&1 | Select-String 'colour check|priors written|init points|Error' | ForEach-Object { Log "  $_" }
}

Push-Location $repo
try {
    foreach ($v in $Variants) {
        $model = Join-Path $ds "model_$v"
        $env:VRGSPLATT_DEPTH = Join-Path $ds 'depth_prior'
        $env:VRGSPLATT_DEPTH_W = $Weight
        $env:VRGSPLATT_INIT_PLY = if ($v -like '*init*') { Join-Path $ds 'depth_prior\init_points.ply' } else { '' }
        Log "train $v -> $model"
        $tl = Join-Path $ds "train_$v.log"
        & $py train.py -s $ds --expname $model --configs $cfg --extension .jpg --port 6019 *> $tl
        Log "  exit $LASTEXITCODE"
        Set-Content (Join-Path $model 'cameras.txt') 'fixed'
        Select-String -Path $tl -Pattern 'ITER 14000\] Evaluating (test|train)' | ForEach-Object { Log "  $($_.Line.Trim())" }
        foreach ($cam in $cameras) {
            & $py render_vrgsplatt.py -m $model --configs $cfg --camera $cam --quiet 2>&1 | Select-String 'videos written|Error' | ForEach-Object { Log "  $_" }
        }
    }
} finally {
    Pop-Location
    Remove-Item Env:VRGSPLATT_DEPTH, Env:VRGSPLATT_INIT_PLY, Env:VRGSPLATT_DEPTH_W -ErrorAction SilentlyContinue
}
Log 'summary (test PSNR @14k):'
foreach ($m in @('model') + ($Variants | ForEach-Object { "model_$_" })) {
    $tl = if ($m -eq 'model') { Join-Path $ds 'train.log' } else { Join-Path $ds "train_$($m.Substring(6)).log" }
    $hit = Select-String -Path $tl -Pattern 'ITER 14000\] Evaluating test: L1 [\d.e-]+ PSNR ([\d.]+)' -ErrorAction SilentlyContinue | Select-Object -Last 1
    Log ("  {0,-18} {1}" -f $m, $(if ($hit) { [math]::Round([double]$hit.Matches[0].Groups[1].Value, 2) } else { 'n/a' }))
}
[Vrg.Power]::SetThreadExecutionState([uint32]'0x80000000') | Out-Null
