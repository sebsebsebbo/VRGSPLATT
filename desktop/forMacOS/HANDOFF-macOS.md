# VRGSPLATT macOS — porting handoff

Goal: build **`VRGSplatt macOS.app`**, a native macOS app that matches the Windows app
(`VRGSplatt Windows.exe`, source in `desktop/VRGSplattWindows/`) feature for feature, except
where a Mac physically can't (no CUDA).

## Version log: what the Mac must match

| Windows version | date | git tag | Mac status |
|---|---|---|---|
| 1.0-pre | 2026-12-01 | `windows-v1.0-pre` | ✔ ported (`desktop/VRGSplattMac/` in that commit) |
| 1.0.0 | 2026-12-05 | (in the `windows-v1.1.0` commit) | ✔ Mac 1.1.0 (2026-12-10, commit `deba31a`): §1–3 arrive with the shared `web/`; checked |
| **1.1.0** | **2026-12-09** | `windows-v1.1.0` | ✔ Mac 1.1.0 (2026-12-10, commit `deba31a`): `WifiLink.swift`, prompt() dialog, Local Network text; tested against a stand-in headset, not yet a real Quest |
| **1.2.0** | **2026-12-13** | `windows-v1.2.0` | ✔ Mac 1.2.0 (2026-12-14): Mac side was already in (commits up to `7038f0c`); rebuilt with the shared `web/` fixes from `82021be` and the credits from `cb19594`, `MARKETING_VERSION` 1.2.0. Checked in the app: LICENSING & CREDITS lists SQLitePCLRaw, SQLite and Brush "bundled in the macOS app"; MONO home shows "VR HEADSET GAUSSIAN SPLATTING"; Enter/Space can't stop an MP4 export, a click on STOP does and leaves no file |
| **1.2.1** | **2026-12-14** | `windows-v1.2.1` | ☐ not yet: see §5 below |

**Current target: Windows 1.2.1 (2026-12-14).** The Windows version lives in `<Version>` /
`<InformationalVersion>` in `VRGSplattWindows/VRGSplattWindows.csproj`. When the Mac catches
up, set `MARKETING_VERSION` in `VRGSplattMac/project.yml` to the same number, tick the row
above and add the Mac commit (and a `macos-vX.Y.Z` tag). Each future Windows release adds a
row here, a dated delta section and a `windows-vX.Y.Z` tag. Exactly what changed on Windows
since the last Mac sync: `git diff windows-v1.0-pre windows-v1.1.0 -- desktop/VRGSplattWindows`.

## Delta for Windows 1.2.1 (2026-12-14)

### §5 CAPTURES FOLDER, version line, NeuroxCGI, SCAN training without the tool folder
- **Shared `web/` (arrives on rebuild):** TRAINING has a CAPTURES FOLDER button (sends `{type:"chooseCaptures"}`)
  and a "SAVING CAPTURES TO <path>" line filled from the `captures` field of the `training` message (click =
  `revealCaptures`). **Port:** handle `chooseCaptures` with an `NSOpenPanel` (directories, can create), save it in
  the Mac settings, use it as the captures folder before the existing defaults, then resend `training`.
- **Version in LICENSING & CREDITS:** `credits.js` shows "VRGSPLATT · VERSION x · BUILD y" from
  `window.VRGSPLATT_VERSION` / `window.VRGSPLATT_BUILT`. **Port:** inject both with a `WKUserScript` at document
  start (`CFBundleShortVersionString`, and the app's build date). Windows also shows "VRGSPLATT 1.2.1" in the title bar.
- **Copyright holder is now NeuroxCGI:** `credits.js` (arrives with `web/`), and on the Mac
  `NSHumanReadableCopyright` in `Info.plist` and `licenses/vrgsplatt-components.txt`.
- **Credits text:** COLMAP "installed separately", Brush "bundled in the desktop apps" (`credits.js`, README).
- **Windows-only, for reference:** the release zip now has `tools\vrgsplatt.exe` + `tools\brush_app.exe`
  (`package-release.ps1`), and SCAN runs the new `vrgsplatt scan-train <session> --out <dataset> --colmap … --brush …`,
  the same steps as `Scripts/scan-train.sh`. The Mac can switch to it with the next bundled vrgsplatt (optional).

## Delta since the Mac's last sync (2026-12-01 → 2026-12-09)

### §1 LICENSING & CREDITS pop-up, MONO/COLOUR theme (1.0.0, 2026-12-05)
Page-only (`web/credits.js`, `web/credits.css`, `index.html`, `viewer.js`, `vr.html`). The Mac
copies `web/` as a folder reference, so it arrives on rebuild. **Check:** the footer link
opens the pop-up; the repository links in it open in the default browser (handle
`target=_blank` / `window.open` in the `WKUIDelegate` → `NSWorkspace.shared.open`); MONO
(button or `M`) survives a relaunch.

### §2 Keyframe carry-over from old PicoSplat paths (2026-12-01)
`viewer.js` only: copies saved keyframes from a `…\PicoSplat\…` model path to the
`…\VRGSplatt\…` one. Nothing to port; just check it doesn't throw with `/` paths.

### §3 Faster `voxel_cap` (2026-12-05) in `desktop/VRGSplatt/sensor_depth.py`, `depth_priors.py`
Shared Python training tools. Nothing to port. Note: the pipeline tool folder
`desktop/VRGSplatt` (pull CLI, training scripts) is **not in the public repo**. Copy it from
the Windows PC to the same place on the Mac (not via git) to test the TRAINING features that use it.

### §4 TRAINING › WI-FI transfer from the headset (1.1.0, 2026-12-09): **the main work**
Copies captures from a headset with no developer mode, no cable and no adb. Reference: **`VRGSplattWindows/WifiLink.cs`** (new: port 1:1 to
`WifiLink.swift`), plus small edits in `Program.cs` (cancel on close), `Training.cs` (`Busy`,
new message cases), `viewer.js` (`#twifi`, `wifiFound`) and `index.html` (WI-FI button).
The headset app is **not** in this repo; the protocol below is the whole contract:

- **Discovery:** UDP broadcast of ASCII `VRGSPLATT?1` to port **47861**, sent to
  255.255.255.255 **and** each up IPv4 interface's subnet broadcast, 3 rounds ~350 ms apart,
  collecting replies for 1.5 s. The reply body is the `/hello` JSON; the host is the sender's
  address. De-duplicate by host, sort by name.
- **HTTP** on TCP **47860** (or the `port` from hello):
  - `GET /hello` → `{"app":"VRGSPLATT","v":1,"name":"…","port":47860}`, no code. Ignore it if
    `app` ≠ `VRGSPLATT`. Name → `Library.deviceLabel()`, fallback `HEADSET`.
  - `GET /captures` with header `X-VRG-Code: <4 digits>` → `[{"name","bytes","files","mode"}]`
    (`mode` is `scan` or `4d`). **403** = wrong code (after 5 wrong tries the headset shows a new one).
  - `GET /tar/<session>` (URL-escaped) with the code → the capture folder as one uncompressed
    tar stream. Stream it to disk; captures can be GBs.
- **Copy rules:** skip sessions whose name doesn't match `^[A-Za-z0-9_-]{1,80}$` or that
  already have `<captures>/<name>/session.json`. Extract into `<captures>/<name>.part/`,
  regular files only, **rejecting any entry whose path resolves outside that folder**, then
  rename it to `<name>` (replacing an older copy that has no `session.json`). Delete the
  `.part` folder on failure or cancel. Foundation has no tar reader: write a small one
  (512-byte headers, ustar `prefix` + `name`, octal size, data padded to 512; also handle GNU
  `L` long names and pax `x` headers in case the headset sends them).
- **Messages:** page→host `wifiFind {address?}` (with an address typed by hand, `ip` or
  `ip:port`, call `/hello` with a 4 s timeout instead of broadcasting) and
  `wifiPull {host, port, code, name}`; `jobCancel` also cancels a Wi-Fi copy.
  host→page `wifiFound {headsets:[{name,host,port}], typed, error?}`, then the usual
  `jobStarted` / `jobLine` / `jobProgress` (every 0.5 s: `pct`, `elapsed`, `left`, `stage`
  = `CONNECTING` or `COPYING <name>`, `detail` = `"X MB OF Y GB  ·  Z MB/S"`, `step`, `steps`)
  / `jobDone {ok, message}`, then send `training` again. `training.busy` and the
  "A job is already running." check must count a Wi-Fi copy as busy. Copy the user-facing
  error texts from `WifiLink.cs` so both apps say the same thing.
- **Mac specifics:**
  - viewer.js asks for the address, headset number and code with **`prompt()`**. WKWebView
    returns null for it unless `MainController` implements
    `webView(_:runJavaScriptTextInputPanelWithPrompt:defaultText:initiatedByFrame:completionHandler:)`
    (only the alert panel exists today). Add it (an `NSAlert` with an `NSTextField`
    accessory), and `runJavaScriptConfirmPanelWithMessage` while there.
  - macOS 15+ **Local Network privacy:** add `NSLocalNetworkUsageDescription` to
    `Info.plist` (e.g. "VRGSPLATT finds your headset on this Wi-Fi to copy captures."). The
    first broadcast triggers the system prompt; if it's denied, discovery finds nothing, so the
    typed-address path must still work, and the "no headset" error should mention System
    Settings › Privacy & Security › Local Network. App Sandbox stays off; the Mac only makes
    outgoing connections, so no firewall prompt.
  - Discovery: Network.framework or a BSD UDP socket with `SO_BROADCAST`. Download:
    `URLSession` streaming (`bytes(for:)` or a data delegate), never buffering a whole capture.
- **Test:** a Quest running the 2026-12-09 headset build on the same Wi-Fi (in the headset,
  press GRIP on the VRGSPLATT home screen → SEND TO COMPUTER). WI-FI finds it; a wrong code
  gives the message; the right code copies; a second run says "Nothing new"; cancelling
  mid-copy leaves no `.part`; typing the address by hand works.

**Read the live source, not a copy:** clone the repo and use `desktop/VRGSplattWindows/` as
the reference. (The old snapshot copies in `desktop/forMacOS/` were stale and have been
removed.) Put the Mac project in a new folder **`desktop/VRGSplattMac/`** and leave
`VRGSplattWindows/` untouched. Display name / window title is **VRGSPLATT** (all caps);
bundle file name `VRGSplatt macOS.app`; bundle id `com.vrgsplatt.macos`.

## Reference source (desktop/VRGSplattWindows)

| file | lines | what | port |
|---|---|---|---|
| `Program.cs` | 764 | WinForms + WebView2 host: resource serving, page↔host messages, library, open, MP4 export, frame export, VR server, fullscreen, settings | **port** |
| `Training.cs` | 333 | TRAINING tab: list captures, detect headsets (adb), pull, run training scripts, progress/ETA from logs | **port** (see feature table) |
| `WifiLink.cs` | 236 | TRAINING › WI-FI: find headsets on the LAN and copy captures (no adb) | **port** (delta §4) |
| `SplatLoader.cs` | 336 | `.ply`/`.splat` → packed RGBA32UI frame (`meta.json` + `f00000.bin`) | port to Swift 1:1 (pure math) |
| `web/index.html`, `web/viewer.js` | 378 / 1061 | the whole UI + WebGL2 renderer | **reuse unchanged** (only the bridge differs) |
| `web/vr.html`, `web/vr.js` | 64 / 355 | WebXR player for PC VR, served on localhost | reuse; see VR row |
| `web/credits.js`, `web/credits.css` | 70 / 44 | LICENSING & CREDITS pop-up | reuse unchanged |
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
   - `POST /video/frame` → raw RGB24 frame body → the video encoder (Windows: Media Foundation, `MfVideoWriter.cs`; Mac: AVFoundation,
     `VideoWriter.swift`); reply 200, or 500 if the encoder stopped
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
  copyText trainingScan jobCancel pull train4d trainRig trainScan revealCaptures wifiFind wifiPull`
- host → page: `library lastOpened opened loadProgress loadFailed error exportProgress
  exportDone videoReady videoCancelled videoDone fullscreen copied training jobStarted
  jobLine jobProgress jobDone wifiFound`

## Feature parity table

| feature | Windows | macOS |
|---|---|---|
| Library (auto roots + ADD FOLDER, recent, forget, reveal) | ✔ | ✔ — reveal = `NSWorkspace.activateFileViewerSelecting` |
| Open 4D dataset (playback, timeline, cameras, shuttle, keyframe camera paths, U up-axis, ADVANCED bar V) | ✔ | ✔ same page |
| Open `.ply` / `.splat` (file dialog + drag-drop) | ✔ | ✔ `NSOpenPanel`, native drop |
| MP4 export (page renders frames, POSTs them, the app encodes) | ✔ Media Foundation H.264 (`MfVideoWriter.cs`), no ffmpeg | ✔ — AVFoundation H.264 (`VideoWriter.swift`), no ffmpeg; `NSSavePanel`, default `<dataset>/<model>/videos` or `~/Movies`; reveal when done |
| Fullscreen | borderless maximise | native fullscreen; post `fullscreen {on}` on every enter/exit, including the green button and Esc |
| Copy log (`copyText` → `copied`) | ✔ | `NSPasteboard` |
| EXPORT frames (4DGaussians → viewer frames) | ✔ CUDA | ✖ disable the button: "Export frames on the Windows PC" |
| VR (WebXR in Edge/Chrome via SteamVR/Link) | ✔ | ✖ no PC-VR runtime on macOS → disable the VR button with a tooltip; keep the code path |
| TRAINING: list captures + status | ✔ | ✔ same logic (`captures/*/session.json`, `frames.jsonl`, dataset folders) |
| TRAINING: detect headsets + PULL | ✔ | ✔ — adb: `~/Library/Android/sdk/platform-tools/adb`, `/opt/homebrew/bin/adb`, PATH (`brew install --cask android-platform-tools`). Pull = the cross-platform .NET CLI in `desktop/VRGSplatt`: `dotnet run -c Release -- pull --out <captures> [--quest] --device <serial>`; it uses pico-cli when present and falls back to adb (`ADB_PATH` / `--adb`). Packages: PICO `com.vrgsplatt.app`, Quest `com.vrgsplatt.quest`. |
| TRAINING: WI-FI (copy captures from a headset over the LAN, no adb, no developer mode) | ✔ `WifiLink.cs` | ✔ see delta §4 |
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
**App Sandbox off** (the app runs adb/colmap and its bundled vrgsplatt/brush, and reads arbitrary
folders); hardened runtime on. Ad-hoc signing for local use; Developer ID + notarisation
later for distribution. Copyright: "© 2026 NeuroxCGI. All rights reserved."
Version: the same number as the Windows release it matches (now 1.1.0, see the version log).

## Test checklist

Open each test dataset (4D playback smooth? timeline, camera switch), open a `.ply`,
drag-drop a `.ply` and a dataset folder, keyframes K / Del / P / Ctrl+arrows (also accept
Cmd on Mac), shuttle (hold ◀/▶), U, V, MP4 export (AVFoundation), fullscreen in/out,
relaunch keeps keyframes + library roots, TRAINING tab lists captures, PULL with a headset
on USB, SCAN training end to end on a small capture. Compare WebGL frame rate with the
Windows app.

## Repo rules (apply to commits from the Mac too)

- Before every push, scan for personal machine info: `/Users/<name>` or `C:\Users\…`
  paths, device serials, IP addresses, Unity org/project IDs, Apple Team IDs. The author
  name in credits/copyright stays on purpose.
- Never name the headset model in repo text beyond "PICO" / "consumer PICO OS 6 headset".
- **Never commit or push the headset apps (`quest-app/`, `capture-app/`)**, not even to a
  private repo. They are local-only. Stage files by explicit path, never `git add -A`.
- Don't commit datasets, captures, `bin/`, `obj/`, `build/`, `DerivedData/`,
  `xcuserdata/`, `*.xcuserstate` (add them to `.gitignore`).
