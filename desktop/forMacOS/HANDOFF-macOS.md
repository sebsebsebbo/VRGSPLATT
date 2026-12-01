# VRGSplatt macOS — porting handoff

Goal: build **`VRGSplatt macOS.app`**, a native app that does what the Windows viewer
(`VRGSplatt Windows.exe`) does, from the source in this folder. Written 2026-11-28 on the
Windows PC. Do the port in a **new project folder** (e.g. `VRGSplattMac/`) next to
`VRGSplattWindows/`; keep `VRGSplattWindows/` as the untouched reference.

## What's in this folder

```
forMacOS/
  HANDOFF-macOS.md            this file
  VRGSplattWindows/           Windows app source (reference — do not need to build it)
    Program.cs                545 lines: WinForms + WebView2 host (the part to port)
    SplatLoader.cs            .ply/.splat → GPU texture (pure C#, portable as-is)
    VRGSplattWindows.csproj   net8.0-windows, embeds web/** + ../PicoSplat/export-4d-frames.py
    app.ico
    web/index.html, viewer.js WebGL2 viewer UI (portable; only the host bridge changes)
    web/fonts, web/img        Montserrat + UI art (neon navy/cyan/purple look — keep it)
  PicoSplat/export-4d-frames.py   4DGaussians → viewer-frame exporter (needs CUDA, see below)
```

## How the Windows app works

- A window hosts a WebView2 that loads `https://app.vrgsplatt/index.html`. **Every**
  request to that origin is intercepted (`OnResource`) and served from:
  - `web/*` → embedded resources (manifest names are `web/...`, back-slashes normalised)
  - `data/<file>` → the open model's frame folder `<dataset>/model/viewer/<file>`
    (`meta.json`, `f00000.bin`, `f00001.bin`, …), **or** an in-memory dict
    (`memData`) holding `meta.json` + `f00000.bin` built by `SplatLoader` for a static
    `.ply`/`.splat` file
  - `POST video/frame` → raw RGB24 frame bytes, written to ffmpeg's stdin (MP4 export)
  - Responses use `Cache-Control: no-store`; the page adds `?v=<nonce>` per open.
- Page → host: `window.chrome.webview.postMessage({type, ...})` (`viewer.js:7-8`).
  Host → page: `PostWebMessageAsJson`, page listens with
  `chrome.webview.addEventListener('message', e => onHost(e.data))` (`viewer.js:862`).
- Messages page → host: `ready scan addFolder removeFolder open openFile dropFiles forget
  export cancelExport reveal videoStart videoEnd videoCancel fullscreen exitFullscreen`.
- Messages host → page: `library lastOpened opened loadProgress loadFailed error
  exportProgress exportDone videoReady videoCancelled videoDone fullscreen`.
  See `OnMessage` and every `Post(new { type = ... })` in Program.cs for exact fields.
- Drag-drop: `viewer.js:819-822` sends dropped files via
  `postMessageWithAdditionalObjects` (WebView2-only — gives the host real file paths).
- Settings JSON (`Roots`, `LastOpened`, `Recent`) lives in LocalAppData\VRGSplattWindows.
  Camera-path keyframes / up-axis overrides are in the page's `localStorage`, keyed by
  model path.
- Library auto-roots: any `PicoSplat/datasets` above the exe, plus
  `~/Documents/PROJECTS/PICO GSPLAT/desktop/PicoSplat/datasets`.
- Renderer: WebGL2 core only — `RGBA32UI` integer texture per frame (8 uint32/splat),
  `readPixels` RGBA8 for video. No extensions → should run in WKWebView (Safari 15+).

## Port plan (recommended)

1. **Shell:** .NET 8 + **Photino.NET** (uses WKWebView on macOS), or a Swift/AppKit
   `WKWebView` app if Photino causes trouble — either is fine; Xcode is installed.
2. **Serving:** simplest robust route is an in-process **localhost HTTP server**
   (Kestrel minimal API or `HttpListener` on 127.0.0.1, random port) serving `web/*`,
   `data/*` and `POST /video/frame` exactly like `OnResource`. Photino custom schemes
   are an alternative but POST bodies are awkward there. Load the page from
   `http://127.0.0.1:<port>/index.html`. Keep `no-store` caching.
3. **Bridge shim:** keep viewer.js unchanged by injecting a tiny shim that defines
   `window.chrome.webview` = `{ postMessage, addEventListener('message') }` on top of
   Photino's `window.external.sendMessage/receiveMessage` (or WKWebView's
   `webkit.messageHandlers`). Host side: replace `PostWebMessageAsJson` with the
   Photino/WK equivalent and parse the same JSON.
4. **Windows-only bits to replace:**
   | Windows | macOS |
   |---|---|
   | `OpenFileDialog`, `FolderBrowserDialog`, `SaveFileDialog` | Photino `ShowOpenFile/ShowOpenFolder/ShowSaveFile`, or `NSOpenPanel`/`NSSavePanel` |
   | `explorer.exe /select,"x"` (reveal, and after video export) | `open -R "x"` (folder: `open "x"`) |
   | `ffmpeg.exe` on PATH / `C:\ffmpeg\bin` / venv | `ffmpeg` on PATH, `/opt/homebrew/bin/ffmpeg`, `/usr/local/bin/ffmpeg` (PATH separator is `:` — a GUI app does not inherit the shell PATH, so check the Homebrew paths explicitly) |
   | `MyVideos` default output | `~/Movies` |
   | LocalAppData\VRGSplattWindows | `~/Library/Application Support/VRGSplatt macOS` |
   | WinForms fullscreen (borderless + maximise) | native macOS fullscreen (Photino `SetFullScreen` / `toggleFullScreen`) |
   | `BeginInvoke` (UI thread) | Photino `Invoke` / `DispatchQueue.main` |
   | Path comparisons `OrdinalIgnoreCase` | fine to keep; APFS is case-insensitive by default |
   | `TrimEnd('\\')` in `Roots()` | use `Path.TrimEndingDirectorySeparator` |
   | Window title "VRGSPLATT — x" | "VRGSPLATT — x" (same as Windows) |
5. **Drag-drop:** WKWebView gives no file paths. Either handle the drop natively
   (Swift `NSView` drag destination / Photino does not expose this → may need the
   localhost server + an `<input type=file>`-style upload: POST the dropped `.ply` bytes
   to the host, which runs `SplatScene.Load` on a temp file), or accept folders only
   via "ADD FOLDER". Dropping a dataset *folder* needs the native route.
6. **Frame export (EXPORT button) — disable on macOS.** `export-4d-frames.py` runs the
   4DGaussians venv (PyTorch + CUDA rasteriser); there is no CUDA on a Mac. Show the
   button disabled with "Export frames on the Windows PC". Viewing already-exported
   frames works fine. Keep the script embedded only if the Linux build will want it.
   File names per platform: `VRGSplatt Windows.exe`, `VRGSplatt macOS.app`, `VRGSplatt Linux`.
7. **Library detection on the Mac — important:** `FindModel`/`Scan` require
   `model/cfg_args` **and** `model/point_cloud/`. Usually only `model/viewer/` is copied
   over (point clouds are big and useless without CUDA), so relax the check to accept a
   folder that has `model/viewer/meta.json` (and optionally `model/cfg_args`). `trained`
   date: fall back to meta.json's write time when cfg_args is missing.
8. **App bundle:** `dotnet publish -r osx-arm64 -c Release --self-contained`, wrap in
   `VRGSplatt macOS.app` (Info.plist: `CFBundleName`, `CFBundleIdentifier`
   e.g. `com.vrgsplatt.macos`, `CFBundleIconFile`; make an `.icns` from
   `web/img/icon.png` with `iconutil`), then `codesign --deep --force -s -` (ad-hoc) or
   with the user's Developer ID; `xattr -cr` if Gatekeeper complains. Optionally a
   universal build (`osx-x64` + `lipo`) if needed for Intel Macs.
9. **Test:** open an exported dataset (4D playback, timeline, cameras), open a
   `.ply`, camera-path keyframes (K / Del / P / Ctrl+arrows), shuttle (hold ◀/▶),
   U = cycle up, ADVANCED bar (V), MP4 export with Homebrew ffmpeg, fullscreen.
   Watch WebGL performance in WKWebView vs Chrome; the scenes are ~0.2–0.5 GB of frames.

## Data to view

Copy from the Windows PC (keep the folder structure so the library finds them), e.g.
into `~/Documents/PROJECTS/PICO GSPLAT/desktop/PicoSplat/datasets/`:

| dataset | `model/viewer` size |
|---|---|
| `20261125_200819_4d` | 528 MB |
| `20261126_205301_4d` | 184 MB |
| `rig_20261126_224554_quest_4d` | 523 MB (Quest + PICO two-headset rig) |
| `rig_20261126_224554_quest_4d/model_legacy` | 563 MB, optional, pre camera-fix |

Also copy each dataset's small `model/cfg_args` and `model/cameras.txt` if convenient.
Static `.ply`/`.splat` files can be opened from anywhere.

## Prerequisites on the Mac

```
brew install dotnet@8 ffmpeg      # or the .NET 8 SDK installer from Microsoft
xcode-select --install            # if only Xcode.app is installed
```

## Background (not needed for the port)

The PicoSplat pipeline (headset capture → COLMAP → 4DGaussians training → videos →
viewer frames) stays on the Windows PC with the NVIDIA GPU. The viewer is the only
part that moves to macOS.
