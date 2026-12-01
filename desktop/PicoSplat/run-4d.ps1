<#
  4D clips -> 4DGaussians -> videos. Run from anywhere.

  One headset:
    .\run-4d.ps1 20261125_200819              # prepare (if needed) + train (~20-30 min, hot GPU) + render videos
    .\run-4d.ps1 -Pull                        # pull from the Quest first, use the newest 4D clip
  Two headsets (each: a SCAN walk of the room, then a 4D clip, in the same app run):
    .\run-4d.ps1 -Rig -Pull                   # pull from both, newest scan + clip per headset, align, train, render
    .\run-4d.ps1 -Rig -Sessions q_scan,q_clip,p_scan,p_clip   # pick sessions yourself (first headset = reference)
  Options:
    -Smoke      1-minute end-to-end check instead of the real training run
    -Prepare    only (re)build the dataset, no training
    -RenderOnly only re-render videos from an existing model
    -OffsetMs "pico=40"   shift a headset's clock if its motion looks out of step
    -Depth      depth-supervised training (2026-11-29): headset depth-sensor frames (session\depth\, apps
                built 2026-11-29+) via sensor_depth.py, monocular Depth Anything V2 (depth_priors.py) to fill
                gaps / for older clips; also starts from the dense depth point cloud. Model goes to model\ as usual.
    -LegacyCameras  train/render with 4DGaussians' original camera loader (x translation flipped).
                    Models trained before 2026-11-28 used it; -RenderOnly picks it up automatically
                    from <model>\cameras.txt (missing = legacy). New training uses the fixed loader.

  Output: datasets\<name>_4d\model\videos\  (playback_<camera>.mp4 = recorded | rendered, fixed_<camera>.mp4)
#>
param(
    [string]$Session,
    [switch]$Pull,
    [switch]$Prepare,
    [switch]$Smoke,
    [switch]$RenderOnly,
    [switch]$Rig,
    [string[]]$Sessions,
    [string]$OffsetMs,
    [switch]$LegacyCameras,
    [switch]$Depth
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$captures = (Resolve-Path '..\..\captures').Path
$tools = Join-Path $HOME 'tools\4dgs'
$py = Join-Path $tools 'venv\Scripts\python.exe'
$repo = Join-Path $tools '4DGaussians'

function Invoke-Pico([string[]]$cliArgs) {
    & dotnet run -c Release -- @cliArgs
    if ($LASTEXITCODE -ne 0) { Write-Host "picosplat $($cliArgs[0]) failed" -ForegroundColor Red; exit 1 }
}
function Get-SessionInfo($dir) {
    $j = Get-Content (Join-Path $dir 'session.json') -Raw | ConvertFrom-Json
    $dev = if ("$($j.device)" -match 'Quest|Oculus|Meta') { 'quest' } else { 'pico' }
    [pscustomobject]@{ Name = (Split-Path $dir -Leaf); Path = $dir; Device = $dev; Mode = $(if ($j.mode) { $j.mode } else { 'scan' }) }
}

if ($Pull) {
    Write-Host '==> Pull from Quest' -ForegroundColor Cyan
    Invoke-Pico @('pull', '--out', $captures, '--quest')
    if ($Rig) { Write-Host '==> Pull from PICO' -ForegroundColor Cyan; Invoke-Pico @('pull', '--out', $captures) }
}

$all = Get-ChildItem $captures -Directory | Where-Object { $_.Name -match '^\d{8}_\d{6}$' -and (Test-Path "$($_.FullName)\session.json") } |
    Sort-Object Name | ForEach-Object { Get-SessionInfo $_.FullName }

if ($Rig) {
    if ($Sessions) {
        $Sessions = $Sessions -split ',' | ForEach-Object { $_.Trim() }
        $pairs = for ($i = 0; $i -lt $Sessions.Count; $i += 2) { , @($Sessions[$i], $Sessions[$i + 1]) }
    } else {
        # Per headset: newest 4D clip, and the newest SCAN recorded before it.
        $pairs = foreach ($dev in 'quest', 'pico') {
            $clip = $all | Where-Object { $_.Device -eq $dev -and $_.Mode -eq '4d' } | Select-Object -Last 1
            if (-not $clip) { Write-Host "No 4D clip from the $dev in captures\" -ForegroundColor Red; exit 1 }
            $scan = $all | Where-Object { $_.Device -eq $dev -and $_.Mode -eq 'scan' -and $_.Name -lt $clip.Name } | Select-Object -Last 1
            if (-not $scan) { Write-Host "No SCAN from the $dev before clip $($clip.Name) (scan the room first, same app run)" -ForegroundColor Red; exit 1 }
            , @($scan.Name, $clip.Name)
        }
    }
    foreach ($p in $pairs) { Write-Host "    scan $($p[0])  +  clip $($p[1])  ($((Get-SessionInfo (Join-Path $captures $p[1])).Device))" -ForegroundColor DarkGray }
    $name = "rig_$($pairs[0][1])"
    $dataset = Join-Path $PSScriptRoot "datasets\${name}_4d"
    if (-not $RenderOnly -and ($Prepare -or -not (Test-Path "$dataset\transforms_train.json"))) {
        Write-Host '==> Align headsets + build 4D dataset (joint COLMAP, ~5-15 min)' -ForegroundColor Cyan
        $a = @('prepare4d-rig') + ($pairs | ForEach-Object { (Join-Path $captures $_[0]); (Join-Path $captures $_[1]) }) + @('--out', $dataset)
        if ($OffsetMs) { $a += @('--offset-ms', $OffsetMs) }
        Invoke-Pico $a
        if ($Prepare) { exit 0 }
    }
    $cameras = @('quest_cam1', 'pico_cam1')
    $depthSessions = foreach ($p in $pairs) { foreach ($s in $p) { $i = Get-SessionInfo (Join-Path $captures $s); "$($i.Device)=$($i.Path)" } }
} else {
    if (-not $Session) {
        $Session = ($all | Where-Object { $_.Mode -eq '4d' } | Select-Object -Last 1).Name
        if (-not $Session) { Write-Host 'No 4D clips found in captures\' -ForegroundColor Red; exit 1 }
    }
    Write-Host "    clip: $Session" -ForegroundColor DarkGray
    $dataset = Join-Path $PSScriptRoot "datasets\${Session}_4d"
    if (-not $RenderOnly -and ($Prepare -or -not (Test-Path "$dataset\transforms_train.json"))) {
        Write-Host '==> Build 4D dataset (every frame + COLMAP points, a few minutes)' -ForegroundColor Cyan
        Invoke-Pico @('prepare4d', (Join-Path $captures $Session), '--out', $dataset)
        if ($Prepare) { exit 0 }
    }
    $cameras = @('cam1')
    $depthSessions = @(Join-Path $captures $Session)
}

if ($Depth -and -not $RenderOnly) {
    $env:PYTHONUTF8 = 1
    Write-Host '==> Depth priors (Depth Anything V2, aligned to the COLMAP points)' -ForegroundColor Cyan
    & $py -I depth_priors.py $dataset --init 2>&1 | Select-String 'priors written|init points|Error' | ForEach-Object { Write-Host "    $_" }
    $prior = Join-Path $dataset 'depth_prior'
    $withSensor = @($depthSessions | Where-Object { Test-Path (Join-Path ($_ -replace '^\w+=', '') 'depth\depth.jsonl') })
    if ($withSensor.Count -gt 0) {
        Write-Host "==> Headset depth sensor ($($withSensor.Count) session(s))" -ForegroundColor Cyan
        & $py -I sensor_depth.py $dataset @depthSessions 2>&1 | ForEach-Object { Write-Host "    $_" }
        if (Test-Path (Join-Path $dataset 'depth_sensor\meta.json')) { $prior = Join-Path $dataset 'depth_sensor' }
    }
    $env:VRGSPLATT_DEPTH = $prior
    $env:VRGSPLATT_INIT_PLY = Join-Path $prior 'init_points.ply'
    Write-Host "    depth priors: $prior" -ForegroundColor DarkGray
}

$cfg = if ($Smoke) { 'arguments/vrgsplatt/smoke.py' } else { 'arguments/vrgsplatt/default.py' }
$model = Join-Path $dataset ($(if ($Smoke) { 'model_smoke' } else { 'model' }))
$env:PYTHONUTF8 = 1
# Camera convention: the fixed loader for new training; an existing model keeps whatever it was trained with.
$marker = Join-Path $model 'cameras.txt'
$conv = if ($LegacyCameras) { 'legacy' } elseif ($RenderOnly) { if (Test-Path $marker) { (Get-Content $marker -Raw).Trim() } else { 'legacy' } } else { 'fixed' }
$env:VRGSPLATT_CAMERAS = $conv
Write-Host "    cameras: $conv loader" -ForegroundColor DarkGray
Push-Location $repo
try {
    if (-not $RenderOnly) {
        $log = Join-Path $dataset 'train.log'
        Write-Host "==> Train 4DGaussians ($(if ($Smoke) { 'smoke test, ~1 min' } else { '14k iterations, ~20-40 min' }))" -ForegroundColor Cyan
        Write-Host "    full log: $log" -ForegroundColor DarkGray
        # tqdm progress goes to stderr; show it live and keep a copy in the log.
        & $py train.py -s $dataset --expname $model --configs $cfg --extension .jpg --port 6017 2>&1 |
            Tee-Object -FilePath $log | ForEach-Object { if ("$_" -match 'Training progress.*\|\s*(\d+)/(\d+).*psnr=([\d.]+)') { Write-Host "`r    $($Matches[1])/$($Matches[2])  psnr $($Matches[3])   " -NoNewline } elseif ("$_" -match 'Error|error|Traceback') { Write-Host "`n$_" -ForegroundColor Red } }
        Write-Host ''
        if ($LASTEXITCODE -ne 0) { Write-Host "Training FAILED (exit $LASTEXITCODE). Last lines of ${log}:" -ForegroundColor Red; Get-Content $log -Tail 25; exit 1 }
        Set-Content $marker $conv
    }
    if (-not $Smoke) {
        foreach ($cam in $cameras) {
            Write-Host "==> Render videos ($cam)" -ForegroundColor Cyan
            & $py render_vrgsplatt.py -m $model --configs $cfg --camera $cam --quiet 2>&1 | Select-String 'videos written|cameras in dataset|Error|error' | ForEach-Object { Write-Host "    $_" }
        }
        Write-Host "Videos: $model\videos" -ForegroundColor Green
    } else { Write-Host "Smoke test done: $model" -ForegroundColor Green }
} finally { Pop-Location; Remove-Item Env:VRGSPLATT_DEPTH, Env:VRGSPLATT_INIT_PLY -ErrorAction SilentlyContinue }
