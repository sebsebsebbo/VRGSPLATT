# VRGSPLATT

Capture rooms in 3D and 4D with a **PICO** or **Meta Quest 3** headset and turn them into **Gaussian splats** with
[Brush](https://github.com/ArthurBrussee/brush).

Example of Meta Quest 3 VRGSPLATT VR app capture using the VRGSPLATT_Windows viewer and trainer app on Windows.
<a href="http://www.youtube.com/watch?feature=player_embedded&v=unTvNV31aGQ" target="_blank"><img src="http://img.youtube.com/vi/unTvNV31aGQ/0.jpg"
alt="VRGSPLATT capture on MetaQuest 3" width="240" height="180" border="10" /></a>
```
 PICO / Meta Quest 3 headset                  Windows (macOS later)
┌──────────────────────────┐   adb pull   ┌──────────────────────────────────────────────┐
│ VRGSPLATT  (Unity)       │ ───────────► │ VRGSPLATT prepare → [colmap] → train (Brush) │
│ RGB frame + head pose    │              │ transforms.json + seed .ply  →  splat .ply   │
└──────────────────────────┘              └──────────────────────────────────────────────┘
```

## Output format

Brush exports a standard **3DGS `.ply`** (positions, scales, rotations, opacity, spherical
harmonics). Use it as the master file for architectural interiors because:

- every splat tool reads it: Brush, SuperSplat, Unity/Unreal splat plugins, PlayCanvas, three.js viewers
- poses come from the headset's SLAM, so the splat is **metric and Y-up**: 1 unit = 1 m, the floor is horizontal and room dimensions are real
- you can compress it later (SuperSplat → `.compressed.ply` / `.sog`, or `.spz`) for web delivery; keep the raw `.ply` as the source

A mesh (`.obj`/`.glb`) isn't the right target here. Splats reproduce glass, glossy floors, fabric
and clutter much better than photogrammetry meshes do.

---

## 1. Headset app (`VRGSPLATT/`)

A PICO XR Unity project generated with **pico-cli** (`pico-cli project create --sdk-type unity --mode picoxr`)
and configured for Claude Code with `pico-cli project configure --platform unity`.
That added PICO's agent skills and guidance (`capture-app/.claude/skills`, `capture-app/CLAUDE.md`).

| | |
|---|---|
| Unity | **6000.3.25f1** + Android Build Support (installed with `unity install 6000.3.25f1 -m android`) |
| PICO SDK | unified **PICO Unity SDK** `com.bytedance.pico.xr` (`ENABLE_PICO_XR_SDK`), plus MCP Extensions + AI Assistant for the Unity MCP bridge |
| Package | `com.vrgsplatt.app` (product name "VRGSPLATT") |
| Permission | `Assets/Plugins/Android/AndroidManifest.xml` declares `CAMERA` (Custom Main Manifest on) |
| Capture code | `Assets/PicoCapture/Scripts/PicoFrameCapture.cs`, which adds itself to the scene at startup |

Camera frames come from **PICO Camera Pack** (`PXR_CamTextureManager`), which needs only the
normal `CAMERA` permission on consumer PICO OS 6 headsets: no enterprise authorisation.

### One-time machine setup (already done on this PC)
```powershell
pico-cli setup --agent-tool claude-code --region row --yes
pico-cli doctor --fix          # installs Unity CLI, uv, knowledge runtime, Java
pico-cli knowledge pull        # PICO SDK docs (used to check the camera API)
```
If `doctor --fix` fails with "Get-FileHash is not recognized", run it from a shell
where `PSModulePath` isn't inherited from PowerShell 7 (e.g. Git Bash with `unset PSModulePath`).

If Unity's Android module install reports `android-sdk-build-tools-36.0.0` failed, the files
are there but the final rename was blocked by Program Files permissions. Fix it once from an
**Administrator** PowerShell:
```powershell
Rename-Item "C:\Program Files\Unity\Hub\Editor\6000.3.25f1\Editor\Data\PlaybackEngines\AndroidPlayer\SDK\build-tools\android-16" "36.0.0"
```

### Build and deploy
1. `unity open capture-app --build-target Android`, let packages resolve, then *File → Build Profiles → Android → Build* to `capture-app/Builds/PicoSplatCapture.apk`.
2. `picosplat deploy capture-app/Builds/PicoSplatCapture.apk` installs it with camera permission granted and launches it (via `pico-cli app install/launch`).
3. `picosplat logs` streams the app's `[PicoCapture]` log lines (via `pico-cli app logcat`).
   Headset over Wi-Fi: `pico-cli device connect <ip>:5555`.

### Capturing
| Control | Action |
|---|---|
| Trigger | start / pause auto-capture (starts a new session if none is open) |
| A / X | grab one frame now |
| B / Y | finish session |

Auto-capture saves a frame each time your head moves **5 cm or turns 4°**, at most 4 per second.
It skips frames while you move fast (motion blur) or while tracking is poor.

**How to scan a room well**
- Walk the perimeter **facing inward** and then the middle **facing outward**, at two heights (standing, crouched). Splats need parallax, so rotating on the spot isn't enough.
- Move slowly; the HUD's "skipped: motion" counter tells you when you're too fast.
- Light the room evenly and avoid auto-exposure jumps (don't point straight at windows/lamps for long).
- 200–600 frames covers a typical room. Capture furniture from several sides.

Each session is written to
`/sdcard/Android/data/<package>/files/captures/<yyyyMMdd_HHmmss>/`:

```
session.json   intrinsics (fx fy cx cy), head→camera extrinsics, settings
frames.jsonl   {"file","t_ns","pos":[x,y,z],"rot_xyzw":[...],"status"} per frame
images/        frame_00000.jpg …
```

The pose is PICO's head pose sampled at each frame's exposure timestamp
(`GetPredictedMainSensorState(frame time)`), in PICO's right-handed, Y-up world frame.

---

## 2. Desktop tool (`desktop/VRGSPLATT_Windows` and 'desktop/VRGSPLATT_macOS')

A .NET 8 CLI. The same code builds for Windows and macOS.

```powershell
cd desktop\PicoSplat
dotnet publish -c Release -r win-x64 --self-contained -o ..\..\bin\win      # Windows
dotnet publish -c Release -r osx-arm64 --self-contained -o ../../bin/mac   # macOS (later)
```

External tools (found via flag → env var → PATH):

| Tool | Needed for | Get it |
|---|---|---|
| `pico-cli` (`PICO_CLI_PATH`) | `deploy`, `logs`, `pull` (falls back to `adb`) | `npm i -g @picoxr/pico-cli` |
| `brush_app` (`BRUSH_PATH`) | `train` | [Brush releases](https://github.com/ArthurBrussee/brush/releases), tested with **v0.3.0** |
| `colmap` (`COLMAP_PATH`) | `colmap` (optional, recommended) | [COLMAP releases](https://github.com/colmap/colmap/releases) |

### One command
```powershell
picosplat auto --refine            # pull newest session → prepare → colmap (if found) → train
```

### Step by step
```powershell
picosplat pull                                   # → captures\<session>\
picosplat prepare captures\20261123_101500       # → datasets\20261123_101500\
picosplat colmap  datasets\20261123_101500 --refine
picosplat train   datasets\20261123_101500 --steps 30000 --viewer
```
The result is `datasets\<session>\export\splat_30000.ply`. You can also drag the dataset folder into
the Brush app to train interactively.

**What each step does**
- **prepare** keeps well-tracked frames, drops the blurriest 10% (`--drop-blurry`), converts
  head pose × head→camera extrinsics into OpenGL camera-to-world matrices, and writes a
  Nerfstudio `transforms.json`. It also writes `init_points.ply`, a seed cloud sampled along camera rays.
  Brush v0.3 would otherwise seed random points only inside the box spanned by the camera
  positions, which for a room scan is a thin slab at head height.
- **colmap** matches features and **triangulates real 3D points from the headset poses**
  (no full SfM, so it stays metric and Y-up). `--refine` also bundle-adjusts the poses to remove
  SLAM jitter. This step makes the biggest difference to sharpness.
- **train** runs Brush headless and exports the `.ply`.

### Verifying pose conventions (do this once with your first capture)
PICO documents the pose frame as "right-handed: X right, Y up, Z in". I couldn't test the
camera-axis convention of the head→camera extrinsics without your device, so `prepare` auto-detects it and
prints what it chose. Check the first dataset:

1. Open `images/frame_00000.jpg`. If it's upside-down, set `flipVertical = false` on the
   component (or add `--flip` to `prepare` for existing captures).
2. Run `picosplat colmap <dataset>`. A healthy capture triangulates **tens of thousands of points
   with < 1–1.5 px mean error**. If you get very few points or high error, re-run `prepare` with
   `--axes gl`, `--axes cv`, `--no-extrinsics` or `--source unity` and keep the variant that triangulates best.

---

## Layout
```
capture-app/                                           PICO XR Unity project (pico-cli)
  Assets/PicoCapture/Scripts/PicoFrameCapture.cs       headset capture component
desktop/PicoSplat/                                     picosplat CLI (.NET 8)
  Program.cs   commands: deploy / logs / pull / prepare / colmap / train / auto
  Prepare.cs   session → transforms.json, blur filter, seed points
  Colmap.cs    pose-constrained triangulation + optional bundle adjustment
```

![](https://github-visitor-counter-tau.vercel.app/api?username=sebsebsebbo&repo=VRGSPLATT&displayMode=topCountries&theme=github&columns=3&maxflags=30&showlabels=true)

## Roadmap
- GUI front-end (Avalonia, so one codebase covers Windows and macOS) wrapping the CLI steps
- Optional depth or stereo (both RGB cameras via `PXRCapture_RenderMode_3D`) for denser seeding
- Brush main-branch support (`--total-train-iters` replaced `--total-steps` after v0.3.0)

## Acknowledgements
- These apps would not be possible without gallant, gSplat (https://github.com/nerfstudio-project/gsplat/blob/main/), Inria Gaussian Splatting rasterizer (https://github.com/graphdeco-inria/gaussian-splatting), Depth Anything V2 Large weights (https://github.com/DepthAnything/Depth-Anything-V2).