# VRGSPLATT macOS — porting handoff

Goal: build **`VRGSplatt macOS.app`**, a native macOS app that matches the Windows app
(`VRGSplatt Windows.exe`, source in `desktop/VRGSplattWindows/`) feature for feature, except
where a Mac physically can't (no CUDA). Updated 2026-12-01 on the Windows PC; supersedes the
2026-11-28 version (which predated the TRAINING tab, VR and copy-log features).

**Read the live source, not a copy:** clone the repo and use `desktop/VRGSplattWindows/` as
the reference. (The old snapshot copies in `desktop/forMacOS/` were stale and have been
removed.) Put the Mac project in a new folder **`desktop/VRGSplattMac/`** and leave
`VRGSplattWindows/` untouched. Display name / window title is **VRGSPLATT** (all caps);
bundle file name `VRGSplatt macOS.app`; bundle id `com.vrgsplatt.macos`.

## Reference source (desktop/VRGSplattWindows)

| file | lines | what | port |
|---|---|---|---|
| `Program.cs` | 627 | WinForms + WebView2 host: resource serving, page↔host messages, library, open, MP4 export, frame export, VR server, fullscreen, settings | **port** |
| `Training.cs` | 311 | TRAINING tab: list captures, detect headsets (adb), pull, run training scripts, progress/ETA from logs | **port** (see feature table) |
| `SplatLoader.cs` | 336 | `.ply`/`.splat` → packed RGBA32UI frame (`meta.json` + `f00000.bin`) | port to Swift 1:1 (pure math) |
| `web/index.html`, `web/viewer.js` | 330 / 999 | the whole UI + WebGL2 renderer | **reuse unchanged** (only the bridge differs) |
| `web/vr.html`, `web/vr.js` | 62 / 355 | WebXR player for PC VR, served on localhost | reuse; see VR row |
| `web/fonts`, `web/img`, `app.ico` | | Montserrat (OFL) + neon navy/cyan/purple art | reuse; keep the look |
| `../VRGSplatt/export-4d-frames.py` | | 4DGaussians → viewer frames (CUDA) | not on Mac |

Ignore `*.bak-*` files.

## Recommended architecture: Swift + AppKit + WKWebView (Xcode project)

1. **Window:** one `NSWindow` (min ~1100×700, dark appearance) containing a `WKWebView`.
   WebGL2 is on by default (macOS 12+). Native fullscreen via `toggleFullScreen`.
2. **Serving — in-process localhost HTTP server** (Network.framework `NWListener` on
   127.0.0.1; or a small Swift package like FlyingFox/Swifter). Load
   `http://127.0.0.1:<port>/index.html`. Routes, same as `OnResource` in Program.cs:
   - web assets → files from the app bundle's `Resources/web`
   - `/data/<file>` → the open model's `<dataset>/<model>/viewer/<file>` (`meta.json`,
     `f00000.bin`, …) **or** in-memory data built by SplatLoader for a static `.ply`/`.splat`
   - `POST /video/frame` → raw RGB24 frame body → write to ffmpeg's stdin; reply 200, or
     500 if ffmpeg died
   - every response `Cache-Control: no-store`; the page adds `?v=<nonce>` per open.
   Frames are 1–5 MB each and models 0.2–2 GB in total: stream files from disk, don't load
   whole models into memory. (WKURLSchemeHandler is an alternative but drops POST bodies,
   which breaks MP4 export.)
   **Use a fixed port with fallback** (e.g. 47815, 47816, …): `localStorage` (camera-path
   keyframes, up-axis overrides, keyed by model path) is per-origin, so a random port loses
   it every launch. Use the persistent `WKWebsiteDataStore.default()`.
3. **Bridge shim** (inject as a `WKUserScript` at document start) so viewer.js runs as-is.
   The page uses `window.chrome.webview.postMessage(obj)` (`viewer.js:7-8`) and
   `chrome.webview.addEventListener('message', e => onHost(e.data))` (`viewer.js:991`):
   ```js
   window.chrome = { webview: {
     postMessage: m => webkit.messageHandlers.host.postMessage(JSON.stringify(m)),
     addEventListener: (t, f) => (window.__hostListeners ||= []).push(f),
   }};
   window.__fromHost = d => (window.__hostListeners || []).forEach(f => f({ data: d }));
   ```
   Windows host: `Post(obj)` = `PostWebMessageAsJson(JsonSerializer.Serialize(obj))`
   (Program.cs:209) and parses `e.WebMessageAsJson` (Program.cs:213). Mac: `Codable`/
   `JSONSerialization` + `webView.evaluateJavaScript("__fromHost(\(json))")` on the main
   thread. Field names are camelCase exactly as in the C# anonymous objects.
4. **Drag & drop:** viewer.js uses WebView2-only `postMessageWithAdditionalObjects` to get
   real paths (`viewer.js:839`). On macOS handle drops natively: subclass `WKWebView` (or a
   drag-destination view over it), read file URLs from the pasteboard, and run the same
   code path as the `dropFiles` message (`.ply`/`.splat` → open; folder → open dataset /
   add as library root; anything else → `error` toast).
5. **Settings:** `~/Library/Application Support/VRGSPLATT/settings.json`, same fields as
   Windows (`Roots`, `LastOpened`, `Recent`).

## Message protocol (must match exactly)

Read `OnMessage` (Program.cs ~215) and `OnTrainingMessage` (Training.cs ~255) for the
fields, and every `Post(new { type = ... })` for the replies; page side is `onHost` in
viewer.js (~930).

- page → host: `ready scan addFolder removeFolder open openFile dropFiles forget export
  cancelExport reveal videoStart videoEnd videoCancel fullscreen exitFullscreen openVR
  copyText trainingScan jobCancel pull train4d trainRig trainScan revealCaptures`
- host → page: `library lastOpened opened loadProgress loadFailed error exportProgress
  exportDone videoReady videoCancelled videoDone fullscreen copied training jobStarted
  jobLine jobProgress jobDone`

## Feature parity table

| feature | Windows | macOS |
|---|---|---|
| Library (auto roots + ADD FOLDER, recent, forget, reveal) | ✔ | ✔ — reveal = `NSWorkspace.activateFileViewerSelecting` |
| Open 4D dataset (playback, timeline, cameras, shuttle, keyframe camera paths, U up-axis, ADVANCED bar V) | ✔ | ✔ same page |
| Open `.ply` / `.splat` (file dialog + drag-drop) | ✔ | ✔ `NSOpenPanel`, native drop |
| MP4 export (page renders frames, POSTs them, ffmpeg encodes) | ✔ | ✔ — find ffmpeg in `/opt/homebrew/bin`, `/usr/local/bin`, then PATH (GUI apps don't inherit the shell PATH); `NSSavePanel`, default `~/Movies`; reveal when done |
| Fullscreen | borderless maximise | native fullscreen; post `fullscreen {on}` on every enter/exit, including the green button and Esc |
| Copy log (`copyText` → `copied`) | ✔ | `NSPasteboard` |
| EXPORT frames (4DGaussians → viewer frames) | ✔ CUDA | ✖ disable the button: "Export frames on the Windows PC" |
| VR (WebXR in Edge/Chrome via SteamVR/Link) | ✔ | ✖ no PC-VR runtime on macOS → disable the VR button with a tooltip; keep the code path |
| TRAINING: list captures + status | ✔ | ✔ same logic (`captures/*/session.json`, `frames.jsonl`, dataset folders) |
| TRAINING: detect headsets + PULL | ✔ | ✔ — adb: `~/Library/Android/sdk/platform-tools/adb`, `/opt/homebrew/bin/adb`, PATH (`brew install --cask android-platform-tools`). Pull = the cross-platform .NET CLI in `desktop/VRGSplatt`: `dotnet run -c Release -- pull --out <captures> [--quest] --device <serial>`; it uses pico-cli when present and falls back to adb (`ADB_PATH` / `--adb`). Packages: PICO `com.vrgsplatt.app`, Quest `com.vrgsplatt.quest`. |
| TRAINING: SCAN → static splat (prepare → COLMAP → Brush) | ✔ `run-pipeline.ps1 -Train` | ✔ — COLMAP (`brew install colmap`, CPU only, slower) + Brush (native macOS/Metal build). Run `pwsh run-pipeline.ps1 <session> -SkipPull -Train` (`brew install powershell`; script reads `$env:COLMAP_PATH`/`$env:BRUSH_PATH`) — check the script for Windows-only bits — or call `vrgsplatt prepare` / `colmap` + brush directly from Swift. Lines starting `==> ` drive the stage/progress bar (`StageKeys`, `OnStageLine` in Training.cs). |
| TRAINING: 4D clip / two-headset RIG (4DGaussians + depth priors) | ✔ CUDA | ✖ disable with "Train 4D on the Windows PC"; 4D datasets trained on the PC can be copied over and viewed |

## Library detection — relax on the Mac

`FindModel`/`Scan` (Program.cs ~480) require `model/cfg_args` **and** `model/point_cloud/`.
Copied datasets usually only have `viewer/` folders. On Mac accept any
`<dataset>/<model>/viewer/meta.json` (model folders can be `model`, `model_nodepth`,
`model_legacy`, …: show `model` by default and offer the others), and use meta.json's write
time when `cfg_args` is missing. Auto-roots: any `VRGSplatt/datasets` above the app bundle,
`~/Documents/PROJECTS/PICO GSPLAT/desktop/VRGSplatt/datasets`, and
`~/Documents/VRGSPLATT/datasets`.

## Data to test with (copy from the PC — not in git)

Copy just the `viewer/` folders (plus the small `cfg_args` / `cameras.txt` if present),
keeping the folder structure `<dataset>/<model>/viewer/`:

| dataset / model | viewer size |
|---|---|
| `20261126_205301_4d/model_nodepth` | 185 MB — smallest, start here |
| `20261126_205301_4d/model` | 550 MB |
| `20261129_175322_4d/model` | 741 MB |
| `rig_20261126_224554_quest_4d/model` | 1.6 GB (two-headset rig) |
| `20261125_200819_4d/model` | 2.1 GB |

Also a static splat: any SCAN dataset's `export/*.ply` (30–110 MB). For TRAINING tests,
one small capture folder from `captures/`. Transfer by OneDrive, USB drive or SMB share,
never git.

## Packaging

Xcode macOS App target (macOS 13+, arm64; universal if an Intel Mac matters).
`Resources/web` as a folder reference. App icon from `web/img/icon.png` (asset catalog).
**App Sandbox off** (the app runs adb/ffmpeg/pwsh/colmap/brush/dotnet and reads arbitrary
folders); hardened runtime on. Ad-hoc signing for local use; Developer ID + notarisation
later for distribution. Copyright: "© 2026 Sebastian Gonzalez Agero. All rights reserved."
Version 1.0.0.

## Test checklist

Open each test dataset (4D playback smooth? timeline, camera switch), open a `.ply`,
drag-drop a `.ply` and a dataset folder, keyframes K / Del / P / Ctrl+arrows (also accept
Cmd on Mac), shuttle (hold ◀/▶), U, V, MP4 export with Homebrew ffmpeg, fullscreen in/out,
relaunch keeps keyframes + library roots, TRAINING tab lists captures, PULL with a headset
on USB, SCAN training end to end on a small capture. Compare WebGL frame rate with the
Windows app.

## Repo rules (apply to commits from the Mac too)

- Before every push, scan for personal machine info: `/Users/<name>` or `C:\Users\…`
  paths, device serials, IP addresses, Unity org/project IDs, Apple Team IDs. The author
  name in credits/copyright stays on purpose.
- Never name the headset model in repo text beyond "PICO" / "consumer PICO OS 6 headset".
- Don't commit datasets, captures, `bin/`, `obj/`, `build/`, `DerivedData/`,
  `xcuserdata/`, `*.xcuserstate` (add them to `.gitignore`).
