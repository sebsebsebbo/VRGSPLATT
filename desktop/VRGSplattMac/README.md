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
Signing is ad-hoc for local use. Releases are signed with a Developer ID and notarised: set the team and
"Developer ID Application" in Xcode, then Product › Archive › Distribute App › Direct Distribution. Don't commit
that signing change (it holds the Team ID), and don't run `xcodegen generate` in between, as it resets signing.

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
- **MP4 export** uses AVFoundation (`VideoWriter.swift`): H.264 High profile, 4:2:0, BT.709, encoded by the Mac's
  hardware encoder, so no ffmpeg (and no GPL encoder) is needed. The page still renders each frame and POSTs it as
  RGB24 to `/video/frame`, as on Windows. Videos default to `<dataset>/<model>/videos` like on Windows (`~/Movies` when nothing is open or that
  folder isn't writable).
- **TRAINING** runs with programs bundled in the app (`Contents/Helpers`, see *Bundled tools* below), so it needs
  neither PowerShell nor the `desktop/VRGSplatt` folder at run time:
  - SCAN training (`Scripts/scan-train.sh`: `vrgsplatt prepare` → `vrgsplatt colmap --refine` → Brush, 50,000 steps,
    the same arguments as `run-pipeline.ps1 -SkipPull -Train`): needs COLMAP once, `brew install colmap`.
    Results go to `<datasets>/<session>/export/splat_50000.ply`, where `<datasets>` is `desktop/VRGSplatt/datasets`
    in the repository (one of the library's automatic folders), else `~/Documents/VRGSPLATT/datasets`.
  - PULL over USB: bundled `vrgsplatt pull`; needs `adb` (`brew install --cask android-platform-tools`).
  - Every job runs under `Scripts/job-guard.sh`, which stops it (COLMAP and Brush included) if the app goes away for
    any reason: Quit, Force Quit, a crash or a kill. While a job or a WI-FI copy runs, the Mac is kept from idle-sleeping
    (closing the lid still sleeps it). SCAN's time estimate is sized for a Mac (CPU COLMAP, ~0.1 s per Brush step) and
    follows COLMAP's own progress while it finds features and matches photos.
  - **WI-FI** (Windows 1.1.0, `WifiLink.swift`): copies captures from a headset showing SEND TO COMPUTER over the
    local network, with no cable, adb or developer mode: UDP discovery on port 47861 (or a typed address), the
    headset's 4-digit code, then each new capture as a tar stream over HTTP (port 47860), written to
    `<captures>/<name>.part` and renamed when complete. WI-FI and the capture list don't need the tool folder:
    `<captures>` is `<repo>/captures` (next to the tool folder, or in the repository the app sits in), else
    `~/Documents/VRGSPLATT/captures`. The first search asks for **Local Network** access
    (System Settings › Privacy & Security › Local Network); without it only a typed address can work, and
    replies from the headset are blocked.

## Bundled tools

`bundle-tools.sh` (an Xcode build step) puts these into `Contents/Helpers`, signed, with their licences in
`Resources/licenses` (`licenses/vrgsplatt-components.txt` lists them). Neither is in git; without one the app still
builds and says what is missing when it is needed.

- **vrgsplatt**: built from `desktop/VRGSplatt` (the pipeline tool, kept locally, not published) as a self-contained
  macOS program, so users need no .NET. Building needs the .NET SDK: `brew install --cask dotnet-sdk`, or the
  Microsoft archive unpacked into `~/.dotnet`.
- **Brush 0.3.0** (Apache-2.0): put the release in `vendor/brush/`:
  `gh release download v0.3.0 --repo ArthurBrussee/brush --pattern 'brush-app-aarch64-apple-darwin.tar.xz*'`, check the
  `.sha256`, then `tar -xJf brush-app-aarch64-apple-darwin.tar.xz -C vendor/brush --strip-components=1`.
- **COLMAP** is not bundled (its dependencies need a licence check first): `brew install colmap`.

## Test hooks (Debug builds only)

`VRGSPLATT_VIDEO_OUT=<folder>` skips the MP4 save dialog (also in Release, as on Windows). In Debug builds,
`VRGSPLATT_DEBUG_DIR=<folder>` enables `kill -USR1 <pid>` (web view snapshot to `snap.png`) and
`kill -USR2 <pid>` (runs `run.js` in the page, result in `result.txt`).
