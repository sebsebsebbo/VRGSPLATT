# VRGSPLATT for macOS

Native macOS build of the VRGSPLATT desktop viewer (`VRGSplatt macOS.app`), following
[`../forMacOS/HANDOFF-macOS.md`](../forMacOS/HANDOFF-macOS.md). Swift + AppKit + WKWebView, macOS 13+.

The UI is the Windows app's `../VRGSplattWindows/web/`, **unchanged**: the Xcode project copies that folder
into the app as `Resources/web`. Only the host side is new.

## Build

Open `VRGSplattMac.xcodeproj` in Xcode and Run, or:

```
xcodebuild -project VRGSplattMac.xcodeproj -scheme VRGSplattMac -configuration Release build
```

The project is generated from `project.yml` with [XcodeGen](https://github.com/yonaskolb/XcodeGen). After
adding or removing source files run `xcodegen generate` here (the generated project is committed).
Signing is ad-hoc for local use; set a team + Developer ID and notarise for distribution.

## How it maps to the Windows app

| Windows (`VRGSplattWindows/`) | macOS (`VRGSplattMac/`) |
|---|---|
| WebView2 + `WebResourceRequested` | `WKWebView` + `HTTPServer.swift` on `127.0.0.1:47815` (next free port up to 47834), so `localStorage` keeps its origin between launches |
| `chrome.webview` host API | `Scripts/bridge.js` (document start) over `webkit.messageHandlers.host` |
| `Program.cs` | `MainController.swift` (messages, library, open, MP4 export, fullscreen, copy log), `Library.swift`, `AppDelegate.swift` (menus, files opened from Finder) |
| `Training.cs` | `Training.swift` |
| `SplatLoader.cs` | `SplatLoader.swift` (1:1 port; same packed texture) |
| WebView2 drop with file paths | native drop on the web view (`DropWebView`) |
| — | `Scripts/macos.js`: disables what a Mac can't do, Finder / ⌘ wording |

Settings: `~/Library/Application Support/VRGSPLATT/settings.json` (`Roots`, `LastOpened`, `Recent`).

## Mac differences

- **Library** accepts any `<dataset>/<model>/viewer/meta.json`, so copied datasets with only `viewer/` folders
  show up. `model` is the default entry; other model folders (`model_nodepth`, …) are listed as
  `<dataset> · <model>`. Auto roots: any `VRGSplatt/datasets` above the app,
  `~/Documents/PROJECTS/PICO GSPLAT/desktop/VRGSplatt/datasets`, `~/Documents/VRGSPLATT/datasets`.
  SCAN datasets (a folder with `export/*.ply` from Brush) are listed too, as **SCAN** entries that open their
  newest splat (the Windows app does the same).
- **Headset tags:** library entries and the open model show **QUEST** or **PICO**, from the dataset's
  `transforms.json` (`source.pose_frame`: `Unity` = Quest app, `Pico` = PICO app) or the capture's
  `session.json` in a `captures` folder near the datasets. No tag when that can't be found (e.g. a dataset
  copied without its captures) and none on two-headset RIG datasets. The desktop tool (`desktop/VRGSplatt`, the
  `vrgsplatt` CLI) processes captures from any supported headset.
- **EXPORT frames**, **4D / RIG training** (4DGaussians, CUDA) and **VR** (no SteamVR / OpenXR on macOS) are
  disabled with a tooltip. Train and export on the Windows PC, then copy the `viewer/` folders over.
- **Keys:** ⌘ works wherever the page says Ctrl (⌘+←/→ jump keyframes). Fullscreen: ⌃⌘F, the green button,
  or the page's button; Esc leaves it.
- **MP4 export** needs ffmpeg (`brew install ffmpeg`). It looks in `/opt/homebrew/bin`, `/usr/local/bin`, then
  PATH. Videos default to `<dataset>/<model>/videos` like on Windows (`~/Movies` when nothing is open or that
  folder isn't writable).
- **TRAINING** finds the VRGSplatt tool folder (`desktop/VRGSplatt`) next to a library root (`…/VRGSplatt/datasets`), above the app, in
  the usual project folders, or from `VRGSPLATT_TOOL_DIR`. Tools (GUI apps don't get the shell PATH, so the
  Homebrew / SDK folders are searched first):
  - PULL: `brew install --cask android-platform-tools dotnet-sdk`
  - SCAN training (prepare → COLMAP → Brush via `run-pipeline.ps1 -SkipPull -Train`):
    `brew install powershell colmap` plus the macOS build of Brush (on PATH, in `/Applications/Brush.app`, or
    `BRUSH_PATH`).
  - **WI-FI** (Windows 1.1.0, `WifiLink.swift`): copies captures from a headset showing SEND TO COMPUTER over the
    local network, with no cable, adb or developer mode: UDP discovery on port 47861 (or a typed address), the
    headset's 4-digit code, then each new capture as a tar stream over HTTP (port 47860), written to
    `<captures>/<name>.part` and renamed when complete. WI-FI and the capture list don't need the tool folder:
    `<captures>` is `<repo>/captures` (next to the tool folder, or in the repository the app sits in), else
    `~/Documents/VRGSPLATT/captures`. The first search asks for **Local Network** access
    (System Settings › Privacy & Security › Local Network); without it only a typed address can work, and
    replies from the headset are blocked.

## Test hooks (Debug builds only)

`VRGSPLATT_VIDEO_OUT=<folder>` skips the MP4 save dialog (also in Release, as on Windows). In Debug builds,
`VRGSPLATT_DEBUG_DIR=<folder>` enables `kill -USR1 <pid>` (web view snapshot to `snap.png`) and
`kill -USR2 <pid>` (runs `run.js` in the page, result in `result.txt`).
