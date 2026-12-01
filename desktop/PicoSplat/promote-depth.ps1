<#
  Makes the depth-trained model (model_depth_init, from depth-experiment.ps1) the dataset's main model so
  VRGSPLATT Windows / VR show it, and exports its viewer frames. The previous model is kept as model_nodepth.
    .\promote-depth.ps1 20261126_205301 20261125_200819 rig_20261126_224554_quest
  Undo for one dataset: rename model -> model_depth_init and model_nodepth -> model, then EXPORT in the viewer.
#>
param([Parameter(Mandatory)][string[]]$Sessions, [switch]$WaitForTraining)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$py = Join-Path $HOME 'tools\4dgs\venv\Scripts\python.exe'
$env:PYTHONUTF8 = 1
foreach ($s in $Sessions) {
    $ds = (Resolve-Path "datasets\${s}_4d").Path
    if ($WaitForTraining) {
        while (-not (Select-String -Path "$ds\depth-experiment.log" -Pattern 'summary' -Quiet -ErrorAction SilentlyContinue)) { Start-Sleep 30 }
    }
    $new = Join-Path $ds 'model_depth_init'
    if (-not (Test-Path "$new\point_cloud")) { Write-Host "${s}: no trained model_depth_init - skipped" -ForegroundColor Yellow; continue }
    $sum = Get-Content "$ds\depth-experiment.log" -ErrorAction SilentlyContinue
    $old = ($sum | Select-String '^\S+ \S+\s+model\s+([\d.]+)$' | Select-Object -Last 1).Matches.Groups[1].Value
    $nw = ($sum | Select-String '^\S+ \S+\s+model_depth_init\s+([\d.]+)$' | Select-Object -Last 1).Matches.Groups[1].Value
    if ($old -and $nw -and [double]$nw -le [double]$old) { Write-Host "${s}: depth model not better (test PSNR $nw vs $old) - kept the old model" -ForegroundColor Yellow; continue }
    if (Test-Path "$ds\model_nodepth") { Write-Host "${s}: model_nodepth already exists - skipped (already promoted?)" -ForegroundColor Yellow; continue }
    # move contents rather than renaming the folders: an open Explorer window can lock model\ itself
    New-Item -ItemType Directory "$ds\model_nodepth" | Out-Null
    Get-ChildItem "$ds\model" | Move-Item -Destination "$ds\model_nodepth"
    Get-ChildItem $new | Move-Item -Destination "$ds\model"
    Remove-Item $new
    Write-Host "${s}: depth model is now model\ (old one: model_nodepth\), exporting viewer frames" -ForegroundColor Cyan
    & $py -u export-4d-frames.py $ds 2>&1 | Select-Object -Last 2 | ForEach-Object { Write-Host "    $_" }
}
