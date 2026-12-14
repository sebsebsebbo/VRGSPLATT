# VRGSPLATT

Capture rooms in 3D and moving scenes in 4D with a **PICO** or **Meta Quest 3** headset, then turn them into
**Gaussian splats** and view them on your computer or in VR.

Example of Meta Quest 3 VRGSPLATT VR app capture using the VRGSPLATT_Windows viewer and trainer app on Windows.
<a href="http://www.youtube.com/watch?feature=player_embedded&v=unTvNV31aGQ" target="_blank"><img src="http://img.youtube.com/vi/unTvNV31aGQ/0.jpg"
alt="VRGSPLATT capture on MetaQuest 3" width="240" height="180" border="10" /></a>

```
 PICO / Meta Quest 3 headset              Windows / macOS
┌──────────────────────────┐  USB or    ┌───────────────────────────────────────────────┐
│ VRGSPLATT  (VR app)      │  Wi-Fi     │ VRGSPLATT desktop app                         │
│ SCAN: room walk, stereo  │ ─────────► │ TRAINING: SCAN → COLMAP → Brush  (3D splat)   │
│ 4D:   15 fps clip        │            │           4D   → 4DGaussians     (4D splat)   │
│ images + head poses      │            │ LIBRARY / VIEWER / MP4 EXPORT / VR            │
└──────────────────────────┘            └───────────────────────────────────────────────┘
```

## What's in this repository

| Folder | What it is |
|---|---|
| `desktop/VRGSplattWindows/` | **VRGSPLATT for Windows** (1.2.1): viewer, library, training, MP4 export, VR |
| `desktop/VRGSplattMac/` | **VRGSPLATT for macOS** (1.2.0): the same app for Mac (Swift + WebKit), see its [README](desktop/VRGSplattMac/README.md) |
| `desktop/ui-art/` | Generates the neon menu art used by the headset apps |
| `third_party/4dgaussians/` | The changes VRGSPLATT makes to [4DGaussians](https://github.com/hustvl/4DGaussians) for 4D training, see its [README](third_party/4dgaussians/README.md) |
| `PRIVACY.md` | Privacy policy of the headset apps |

The VRGSPLATT headset app will be available soon on the Meta Quest and PICO stores. Its source, and the
capture-processing tool behind the TRAINING tab, are not part of this repository.

---

## The headset app (coming soon to the Meta Quest and PICO stores)

- **SCAN**: walk around a room while the app saves stereo image pairs and the headset's position for each one.
  It warns you when you move too fast, so the images stay sharp.
- **4D**: records a clip at a fixed rate (about 15 fps, up to 60 s) for scenes that move. Two headsets can
  record the same scene together and be trained as one **RIG**.
- **SEND TO COMPUTER**: copies captures to the desktop app over your local Wi-Fi (press GRIP on the home
  screen, then enter the 4-digit code in the desktop app). USB with developer mode works too.

Captures stay on the headset until you copy them; nothing is uploaded. See [PRIVACY.md](PRIVACY.md).

---

## VRGSPLATT for Windows (1.2.1)

Download it from the [Windows 1.2.1 release](https://github.com/sebsebsebbo/VRGSPLATT/releases/tag/windows-v1.2.1),
unzip the whole `VRGSPLATT` folder anywhere and run **VRGSplatt Windows.exe**. Keep the `tools` folder next to it:
it holds the capture-processing tool and Brush that SCAN training uses.

**LIBRARY**
- Lists your trained 3D (SCAN) and 4D models, newest first, tagged **QUEST** or **PICO** by the headset that
  captured them. ADD FOLDER for models kept elsewhere.
- OPEN PLY opens any `.ply` or `.splat` Gaussian splat; you can also drop one on the window.

**VIEWER**
- 4D playback with a timeline, speed, loop and frame stepping.
- Jump to each headset's own view (C or 1–9).
- Fly with WASD QE and the mouse.
- U changes which way is up; the app remembers your choice per model.

**CAMERA PATH VIDEO** (V)
- Add keyframes (K) and the camera follows the path.
- EXPORT MP4 renders it at **720p, 1080p, 1440p, 4K, 9:16 or 1:1**, at 24, 30 or 60 fps, on a navy, black or
  white background.
- MP4s are encoded by Windows itself (Media Foundation H.264, on the graphics card's encoder when there is one),
  so no ffmpeg is needed.

**VR**
- Opens the model in a PC VR headset through SteamVR (Edge or Chrome).

**TRAINING**
- WI-FI or PULL FROM HEADSETS (USB) copies new captures.
- CAPTURES FOLDER chooses where captures are saved (default `Documents\VRGSPLATT\captures`).
- SCANs train with COLMAP + Brush. The capture-processing tool and Brush come with the app; COLMAP is installed
  once (see Requirements). Trained splats go to `Documents\VRGSPLATT\datasets` and appear in the LIBRARY.
- 4D clips and two-headset RIGs train with 4DGaussians, optionally with depth (USE DEPTH). This needs the
  developer setup described below.
- Shows progress and time left; one job at a time.

**Also**
- MONO: a plain grey-on-black theme (M).
- LICENSING & CREDITS: every open-source project used, with its licence, and the app's version and build.

### Requirements
- Windows 10 or 11 (64-bit)
- [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)
- Microsoft Edge WebView2 Runtime (already part of Windows 11)
- MP4 export on the "N" editions of Windows (Europe/Korea) needs Microsoft's free **Media Feature Pack**
- **SCAN training:** [COLMAP](https://github.com/colmap/colmap/releases), installed once. Download the Windows
  zip (the CUDA build for an NVIDIA graphics card, otherwise the no-CUDA build) and unzip it, for example to
  `Documents\COLMAP`. The app asks where it is the first time you train. Brush and the capture-processing tool
  are bundled in the download.
- **PULL over USB:** the headset in developer mode with USB debugging, and adb
  ([Android platform-tools](https://developer.android.com/tools/releases/platform-tools)). WI-FI needs neither.
- **4D and RIG training:** an NVIDIA graphics card with CUDA, a 4DGaussians setup as described in
  [third_party/4dgaussians](third_party/4dgaussians/README.md), and the developer copy of the capture-processing
  tool (not published). Without it the app still trains SCANs, views and exports video.

### Build
```powershell
cd desktop\VRGSplattWindows
dotnet publish -c Release
```
The app is written to `desktop\VRGSplattWindows\bin\Release\net8.0-windows\win-x64\publish\VRGSplatt Windows.exe`.
`package-release.ps1` builds the release zip with the `tools` folder. A copy built from this repository doesn't
include the capture-processing tool, which isn't published, so SCAN training and PULL only work in the release
download.

---

## VRGSPLATT for macOS (1.2.0)

The same app for Mac, with the same screens and keys (⌘ where Windows uses Ctrl). Download it from the
[macOS 1.2.0 release](https://github.com/sebsebsebbo/VRGSPLATT/releases/tag/macos-v1.2.0): it is signed and
notarised by Apple, so it opens like any other downloaded app.

**Same as on Windows**
- LIBRARY, VIEWER and CAMERA PATH VIDEO. MP4s are encoded by macOS itself (AVFoundation H.264), so no ffmpeg is
  needed.
- PULL FROM HEADSETS (USB) and WI-FI.
- SCAN training, MONO, and LICENSING & CREDITS.

**Not on the Mac:** 4D and RIG training, EXPORT frames, and VR. They need an NVIDIA graphics card (CUDA) or
SteamVR. Train on a Windows PC, then copy the models' `viewer/` folders to the Mac and add them with ADD FOLDER.

**SCAN training on a Mac**
- The capture-processing tool and Brush are **bundled inside the app**.
- **COLMAP is not bundled.** Install it once with [Homebrew](https://brew.sh): `brew install colmap`.
- It runs on the processor, because COLMAP has no GPU support on a Mac, so it is slower than on a PC with an
  NVIDIA card. The app shows its own estimate. For example, it estimates about 2 hours for a 470-frame capture on
  an M3 Pro, about two-thirds of that in Brush. Shorter captures are much quicker: COLMAP's photo matching grows
  with the square of the number of photos.
- The Mac stays awake while training (closing the lid still puts it to sleep). Quitting the app stops training.

### Requirements
- A Mac with Apple Silicon (M1 or later) and macOS 13 or later
- **WI-FI:** allow **Local Network** access when the app asks the first time
  (System Settings › Privacy & Security › Local Network)
- **SCAN training:** COLMAP from Homebrew, `brew install colmap`
- **PULL over USB:** adb from Homebrew, `brew install --cask android-platform-tools`

### Build
```bash
cd desktop/VRGSplattMac
xcodebuild -project VRGSplattMac.xcodeproj -scheme VRGSplattMac -configuration Release build
```
Or open `VRGSplattMac.xcodeproj` in Xcode. A copy built from this repository doesn't include the
capture-processing tool, which isn't published, so SCAN training and PULL only work in the release download.
Brush is added to a build as described in the [macOS README](desktop/VRGSplattMac/README.md#bundled-tools).

---

## Output format

Brush exports a standard **3DGS `.ply`** (positions, scales, rotations, opacity, spherical harmonics). Use it as
the master file:

- Every splat tool reads it: Brush, SuperSplat, Unity/Unreal splat plugins, PlayCanvas, three.js viewers.
- Poses come from the headset's tracking, so the splat is **metric**: 1 unit = 1 m, and room dimensions are real.
- Splats from a SCAN use COLMAP's axes, with **−Y as up**. VRGSPLATT opens them upright; in other tools, flip
  them if they appear upside down.
- You can compress it later (SuperSplat → `.compressed.ply` / `.sog`, or `.spz`) for the web; keep the raw `.ply`
  as the source.

A mesh (`.obj`/`.glb`) isn't the right target here: splats reproduce glass, glossy floors, fabric and clutter much
better than photogrammetry meshes do.

For better 4D results with two headsets, see [README - 4D camera placement.txt](README%20-%204D%20camera%20placement.txt).

---

## Licensing & credits

The same list as LICENSING & CREDITS in the Windows and macOS apps.

**Created by** NeuroxCGI  
**Built with** Claude (Anthropic) · AI pair programmer, via Claude Code

**Capture → splat pipeline**

| Project | Licence | Repository | Used for |
|---|---|---|---|
| COLMAP | BSD-3-Clause | [github.com/colmap/colmap](https://github.com/colmap/colmap) | Camera poses + sparse points (structure from motion) · installed separately |
| Brush | Apache-2.0 | [github.com/ArthurBrussee/brush](https://github.com/ArthurBrussee/brush) | 3D Gaussian splat training · bundled in the desktop apps |
| 4DGaussians | see repository | [github.com/hustvl/4DGaussians](https://github.com/hustvl/4DGaussians) | 4D (moving) splat training |
| 3D Gaussian Splatting | Inria, non-commercial | [github.com/graphdeco-inria/gaussian-splatting](https://github.com/graphdeco-inria/gaussian-splatting) | diff-gaussian-rasterization + simple-knn, used by 4DGaussians |
| Depth Anything V2 | Apache-2.0 code · CC BY-NC 4.0 Large weights | [github.com/DepthAnything/Depth-Anything-V2](https://github.com/DepthAnything/Depth-Anything-V2) | AI depth priors for older clips |

**Python libraries**

| Project | Licence | Repository | Used for |
|---|---|---|---|
| PyTorch | BSD-3-Clause | [github.com/pytorch/pytorch](https://github.com/pytorch/pytorch) | |
| Transformers | Apache-2.0 | [github.com/huggingface/transformers](https://github.com/huggingface/transformers) | loads Depth Anything V2 |
| NumPy | BSD-3-Clause | [github.com/numpy/numpy](https://github.com/numpy/numpy) | |
| Pillow | MIT-CMU | [github.com/python-pillow/Pillow](https://github.com/python-pillow/Pillow) | |
| plyfile | GPL-3.0 | [github.com/dranjan/python-plyfile](https://github.com/dranjan/python-plyfile) | |
| MMEngine | Apache-2.0 | [github.com/open-mmlab/mmengine](https://github.com/open-mmlab/mmengine) | config loader for 4DGaussians |

**Desktop app**

| Project | Licence | Repository | Used for |
|---|---|---|---|
| .NET | MIT | [github.com/dotnet/runtime](https://github.com/dotnet/runtime) | |
| SkiaSharp | MIT | [github.com/mono/SkiaSharp](https://github.com/mono/SkiaSharp) | thumbnails |
| Microsoft.Data.Sqlite | MIT | [github.com/dotnet/efcore](https://github.com/dotnet/efcore) | |
| SQLitePCLRaw | Apache-2.0 | [github.com/ericsink/SQLitePCL.raw](https://github.com/ericsink/SQLitePCL.raw) | used by Microsoft.Data.Sqlite |
| SQLite | Public domain | [sqlite.org](https://sqlite.org) | used by Microsoft.Data.Sqlite |
| WebView2 | Microsoft WebView2 SDK licence | [github.com/MicrosoftEdge/WebView2Feedback](https://github.com/MicrosoftEdge/WebView2Feedback) | Windows UI host |
| Montserrat font | SIL OFL 1.1 | [github.com/JulietaUla/Montserrat](https://github.com/JulietaUla/Montserrat) | |

**Platforms & SDKs:** Unity · PICO Unity Integration SDK + PICO Camera Pack · Meta XR Core SDK + MR Utility Kit · PICO CLI · Apple AppKit + WebKit (macOS)

Each project above keeps its own licence and copyright; see its repository for the full text.
Parts marked non-commercial (Inria rasterizer, Depth Anything V2 Large weights) are for research use only.

© 2026 NeuroxCGI. All rights reserved.

![](https://github-visitor-counter-tau.vercel.app/api?username=sebsebsebbo&repo=VRGSPLATT&displayMode=topCountries&theme=github&columns=3&maxflags=30&showlabels=true)
