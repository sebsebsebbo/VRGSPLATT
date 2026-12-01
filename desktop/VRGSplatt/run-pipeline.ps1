<#
  Pull -> prepare -> colmap for one capture session, quietly.
  Full output goes to datasets\<session>\pipeline.log; the console shows only
  step names, the final point count / reprojection error, and (on failure) the
  last 25 log lines -- paste those to Claude if something breaks.

  Usage (from anywhere):
    .\run-pipeline.ps1                      # pull from headset, use the newest session
    .\run-pipeline.ps1 20261124_203439      # pull, then process that session
    .\run-pipeline.ps1 20261124_203439 -SkipPull
    .\run-pipeline.ps1 -DropBlurry 0.3      # change the blur filter (default 0.25)
    .\run-pipeline.ps1 -Quest               # pull from the Meta Quest app instead of the PICO
    .\run-pipeline.ps1 -Train               # also run Brush afterwards (long, hot GPU run)
    .\run-pipeline.ps1 -Train -Short        # Brush 30k steps instead of 50k
    .\run-pipeline.ps1 20261124_203439 -TrainOnly   # just Brush on an already-prepared dataset
#>
param(
    [string]$Session,
    [switch]$SkipPull,
    [double]$DropBlurry = 0.25,
    [switch]$Train,
    [switch]$Short,
    [switch]$TrainOnly,
    [switch]$Quest
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$captures = Resolve-Path '..\..\captures' -ErrorAction SilentlyContinue
if (-not $captures) { $captures = New-Item -ItemType Directory '..\..\captures' }
$captures = "$captures"

$log = Join-Path $env:TEMP 'vrgsplatt-pipeline.log'   # moved into the dataset folder once known
Set-Content $log "vrgsplatt pipeline $(Get-Date -Format s)"

function Invoke-Step([string]$name, [string[]]$cliArgs) {
    Write-Host "==> $name" -ForegroundColor Cyan
    $start = Get-Date
    Add-Content $log "`n==> $name : dotnet run -- $($cliArgs -join ' ')"
    & dotnet run -c Release -- @cliArgs *>> $log
    if ($LASTEXITCODE -ne 0) {
        Write-Host "`n$name FAILED (exit $LASTEXITCODE). Last 25 lines of $($script:log):" -ForegroundColor Red
        Get-Content $log -Tail 25 | ForEach-Object { Write-Host "  $_" }
        exit 1
    }
    Write-Host ("    done in {0:mm\:ss}" -f ((Get-Date) - $start)) -ForegroundColor DarkGray
}

if ($TrainOnly) { $SkipPull = $true; $Train = $true }

# 1. Pull
if (-not $SkipPull) {
    $pullArgs = @('pull', '--out', $captures); if ($Quest) { $pullArgs += '--quest' }
    Invoke-Step 'Pull from headset' $pullArgs
}

# Pick the session
if (-not $Session) {
    $Session = Get-ChildItem $captures -Directory |
        Where-Object { $_.Name -match '^\d{8}_\d{6}$' -and (Test-Path (Join-Path $_.FullName 'frames.jsonl')) } |
        Sort-Object Name | Select-Object -Last 1 -ExpandProperty Name
    if (-not $Session) { Write-Host "No sessions found in $captures" -ForegroundColor Red; exit 1 }
}
$sessionDir = Join-Path $captures $Session
if (-not (Test-Path (Join-Path $sessionDir 'frames.jsonl'))) {
    Write-Host "Session not found or incomplete: $sessionDir" -ForegroundColor Red; exit 1
}
$dataset = Join-Path $PSScriptRoot "datasets\$Session"
Write-Host "    session: $Session" -ForegroundColor DarkGray

if (-not $TrainOnly) {
# 2. Prepare
Invoke-Step 'Prepare dataset' @('prepare', $sessionDir, '--out', $dataset,
    '--drop-blurry', $DropBlurry.ToString([Globalization.CultureInfo]::InvariantCulture))
$newLog = Join-Path $dataset 'pipeline.log'
Move-Item $log $newLog -Force; $log = $newLog

# 3. COLMAP
Invoke-Step 'COLMAP with pose refinement (a few minutes)' @('colmap', $dataset, '--refine')

# Summary
$kept = Select-String -Path $log -Pattern 'keeping \d+/\d+ frames' | Select-Object -Last 1
$tri  = Select-String -Path $log -Pattern 'triangulated (\d+) points, mean reprojection error ([\d.]+) px' | Select-Object -Last 1
Write-Host "`n--- Result: $Session ---" -ForegroundColor Green
if ($kept) { Write-Host "  $($kept.Line.Trim())" }
if ($tri) {
    $pts = [int]$tri.Matches[0].Groups[1].Value
    $err = [double]::Parse($tri.Matches[0].Groups[2].Value, [Globalization.CultureInfo]::InvariantCulture)
    $color = if ($err -le 1.0) { 'Green' } else { 'Yellow' }
    Write-Host ("  {0:N0} points, reprojection error {1:F2} px" -f $pts, $err) -ForegroundColor $color
    if ($err -gt 1.0) { Write-Host '  Error is above 1 px: worth asking Claude before training.' -ForegroundColor Yellow }
} else {
    Write-Host '  (could not find the COLMAP summary line; see the log)' -ForegroundColor Yellow
}
Write-Host "  full log: $log" -ForegroundColor DarkGray
}

# 4. Brush (only with -Train)
$steps = if ($Short) { 30000 } else { 50000 }
$growth = $steps / 2
$brushArgs = @($dataset, '--total-steps', $steps, '--growth-stop-iter', $growth, '--opac-loss-weight', '1e-8',
    '--max-resolution', 2048, '--export-every', $steps, '--export-path', "$dataset\export", '--export-name', 'splat_{iter}.ply')

if ($Train) {
    if (-not $env:BRUSH_PATH) { Write-Host 'BRUSH_PATH is not set.' -ForegroundColor Red; exit 1 }
    if (-not (Test-Path (Join-Path $dataset 'transforms.json'))) {
        Write-Host "No prepared dataset at $dataset (run without -TrainOnly first)." -ForegroundColor Red; exit 1
    }
    Write-Host "`n==> Training with Brush ($steps steps)" -ForegroundColor Cyan
    & $env:BRUSH_PATH @brushArgs
    Write-Host "Splat: $dataset\export\splat_$steps.ply" -ForegroundColor Green
} else {
    Write-Host "`nTo train when you're ready:" -ForegroundColor Cyan
    Write-Host "  .\run-pipeline.ps1 $Session -TrainOnly     (add -Short for 30k steps)"
}
