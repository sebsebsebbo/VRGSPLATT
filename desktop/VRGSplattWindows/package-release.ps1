# Builds the VRGSPLATT for Windows release zip, the Windows counterpart of desktop/VRGSplattMac/bundle-tools.sh:
#   VRGSPLATT\VRGSplatt Windows.exe        the app (framework-dependent: needs the .NET 8 Desktop Runtime)
#   VRGSPLATT\tools\vrgsplatt.exe          the pipeline tool (desktop\VRGSplatt, not in the public repo), self-contained
#   VRGSPLATT\tools\brush_app.exe          Brush (Apache-2.0), from BRUSH_PATH or ~\tools\brush
#   VRGSPLATT\tools\licenses\              licences of everything in tools\
# With the tools, SCAN training and PULL work on any PC (COLMAP is installed once by the user, as on the Mac).
# Each tool is optional: without its source the zip is built without it, and the app says so when it is needed.
#
#   .\package-release.ps1            -> bin\release-zips\VRGSPLATT-Windows-v<Version>.zip
param([switch]$NoZip)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$version = ([xml](Get-Content VRGSplattWindows.csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$stage = Join-Path $PSScriptRoot "bin\release-stage\VRGSPLATT"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
$tools = Join-Path $stage 'tools'
$licenses = Join-Path $tools 'licenses'
New-Item -ItemType Directory -Force $licenses | Out-Null

Write-Host "==> VRGSPLATT for Windows $version" -ForegroundColor Cyan
dotnet publish VRGSplattWindows.csproj -c Release --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'app publish failed' }
Copy-Item 'bin\Release\net8.0-windows\win-x64\publish\VRGSplatt Windows.exe' $stage

# ---- vrgsplatt
$tool = Join-Path $PSScriptRoot '..\VRGSplatt\VRGSplatt.csproj'
if (Test-Path $tool) {
    Write-Host '==> vrgsplatt.exe (self-contained)' -ForegroundColor Cyan
    $out = Join-Path $PSScriptRoot 'bin\release-stage\vrgsplatt-publish'
    dotnet publish $tool -c Release -r win-x64 --self-contained -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o $out --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'vrgsplatt publish failed' }
    Copy-Item (Join-Path $out 'vrgsplatt.exe') $tools
    $dotnetDir = Split-Path (Get-Command dotnet).Source
    foreach ($f in 'LICENSE.txt', 'ThirdPartyNotices.txt') {
        if (Test-Path (Join-Path $dotnetDir $f)) { Copy-Item (Join-Path $dotnetDir $f) (Join-Path $licenses "dotnet-$f") }
    }
    $skia = Get-ChildItem "$HOME\.nuget\packages\skiasharp\*\LICENSE.txt" -ErrorAction SilentlyContinue | Select-Object -Last 1
    if ($skia) { Copy-Item $skia.FullName (Join-Path $licenses 'SkiaSharp-LICENSE.txt') }
} else {
    Write-Warning 'vrgsplatt not bundled (needs desktop\VRGSplatt): SCAN training and PULL will need the developer setup'
}

# ---- Brush
$brush = if ($env:BRUSH_PATH -and (Test-Path $env:BRUSH_PATH)) { $env:BRUSH_PATH } else { Join-Path $HOME 'tools\brush\brush_app.exe' }
if (Test-Path $brush) {
    Write-Host "==> Brush ($brush)" -ForegroundColor Cyan
    Copy-Item $brush (Join-Path $tools 'brush_app.exe')
    $lic = Join-Path (Split-Path $brush) 'LICENSE'
    if (Test-Path $lic) { Copy-Item $lic (Join-Path $licenses 'Brush-LICENSE.txt') }
    else { Write-Warning "Brush LICENSE not found next to ${brush}: add it to tools\licenses by hand" }
} else {
    Write-Warning 'Brush not bundled (set BRUSH_PATH): SCAN training will look for BRUSH_PATH'
}

Copy-Item (Join-Path $PSScriptRoot 'licenses\tools-README.txt') (Join-Path $licenses 'README.txt')

if ($NoZip) { Write-Host "Staged: $stage"; return }
$zipDir = Join-Path $PSScriptRoot 'bin\release-zips'
New-Item -ItemType Directory -Force $zipDir | Out-Null
$zip = Join-Path $zipDir "VRGSPLATT-Windows-v$version.zip"
if (Test-Path $zip) { Remove-Item $zip }
Write-Host '==> Zip' -ForegroundColor Cyan
Compress-Archive -Path $stage -DestinationPath $zip -CompressionLevel Optimal
'{0}  ({1:N0} MB)' -f $zip, ((Get-Item $zip).Length / 1MB)
