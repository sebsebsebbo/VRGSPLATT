# Regenerates the neon UI art and copies menu script + art + fonts into both Unity apps.
#   .\install.ps1            (needs the 4DGS venv's Python, which has Pillow + numpy)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$py = Join-Path $HOME 'tools\4dgs\venv\Scripts\python.exe'
& $py -I "$here\make_ui_art.py" "$here\fonts" "$here\out"
if ($LASTEXITCODE -ne 0) { throw 'art generation failed' }

$targets = @(
    @{ Scripts = '..\..\capture-app\Assets\PicoCapture\Scripts'; Res = '..\..\capture-app\Assets\PicoCapture\Resources\VRGSplattUI' },
    @{ Scripts = '..\..\quest-app\Assets\VRGSplatt\Scripts';     Res = '..\..\quest-app\Assets\VRGSplatt\Resources\VRGSplattUI' }
)
foreach ($t in $targets) {
    $res = Join-Path $here $t.Res
    New-Item -ItemType Directory -Force $res | Out-Null
    Copy-Item "$here\out\*.png" $res -Force
    Copy-Item "$here\fonts\Montserrat-*.ttf" $res -Force
    Copy-Item "$here\fonts\OFL.txt" (Join-Path $res 'Montserrat-OFL.txt') -Force
    Copy-Item "$here\VRGSplattMenu.cs" (Join-Path $here $t.Scripts) -Force
    Write-Host "installed into $((Resolve-Path $res).Path)"
}
