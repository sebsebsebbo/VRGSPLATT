<#
  Copies everything that can't be regenerated into OneDrive\VRGSplatt-backup (re-run any time;
  only new/changed files are copied). Skips Unity caches (Library, ~18 GB), builds and the
  rebuildable parts of datasets.

    .\backup-onedrive.ps1
#>
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dest = Join-Path $env:OneDrive 'VRGSplatt-backup'
New-Item -ItemType Directory -Force $dest | Out-Null
$common = @('/E', '/R:1', '/W:1', '/NFL', '/NDL', '/NJH', '/NP')

function Copy-Tree($from, $to, [string[]]$extra = @()) {
    if (-not (Test-Path $from)) { return }
    robocopy $from $to @common @extra | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed for $from (exit $LASTEXITCODE)" }
    Write-Host "  $from"
}

Write-Host "Backing up to $dest" -ForegroundColor Cyan
# 1. Project: sources, captures, scripts, docs (no Unity caches / builds / datasets)
Copy-Tree $root (Join-Path $dest 'PICO GSPLAT') @('/XD', 'Library', 'Temp', 'Logs', 'obj', 'bin', 'Builds', 'datasets', '.vs', 'UserSettings', 'out')

# 2. Results that cost GPU time: Brush splats and trained 4D models (+ their videos)
$ds = Join-Path $root 'desktop\VRGSplatt\datasets'
foreach ($d in Get-ChildItem $ds -Directory -ErrorAction SilentlyContinue) {
    $to = Join-Path $dest "PICO GSPLAT\desktop\VRGSplatt\datasets\$($d.Name)"
    Copy-Tree (Join-Path $d.FullName 'export') (Join-Path $to 'export')
    Copy-Tree (Join-Path $d.FullName 'model') (Join-Path $to 'model')
}

# 3. 4DGaussians with the local VRGSPLATT patches (loader fixes, render_vrgsplatt.py, configs)
Copy-Tree (Join-Path $HOME 'tools\4dgs\4DGaussians') (Join-Path $dest 'tools\4dgs\4DGaussians') @('/XD', 'output', 'build', '__pycache__')

$size = (Get-ChildItem $dest -Recurse -File | Measure-Object Length -Sum).Sum / 1GB
Write-Host ("Done: {0:N2} GB in {1}" -f $size, $dest) -ForegroundColor Green
exit 0 # robocopy's exit codes 1-7 mean "copied OK"; don't let them leak out as failures
