# 4DGaussians: VRGSPLATT changes

VRGSPLATT trains its 4D splats with [hustvl/4DGaussians](https://github.com/hustvl/4DGaussians),
pinned at commit `843d5ac636c37e4b611242287754f3d4ed150144`, plus the changes in this folder.
`run-4d.ps1` expects the checkout at `~/tools/4dgs/4DGaussians` and a venv at `~/tools/4dgs/venv`.

| File | What it does |
|---|---|
| `vrgsplatt.patch` | `scene/dataset_readers.py`: camera-loader fix (`_vrg_translation`; `VRGSPLATT_CAMERAS=legacy` restores the original x-flipped translation), `VRGSPLATT_INIT_PLY` init points, scene-radius override. `train.py`: optional depth loss hook. |
| `vrgsplatt_depth.py` | Depth-prior loss (`VRGSPLATT_DEPTH`, `VRGSPLATT_DEPTH_W`, `VRGSPLATT_DEPTH_DECAY_AT`). Copy into the repo root. |
| `render_vrgsplatt.py` | Renderer used by `run-4d.ps1` for the per-camera videos. Copy into the repo root. |
| `arguments-vrgsplatt/` | Training configs. Copy to `arguments/vrgsplatt/`. |
| `simple-knn.patch`, `depth-diff-gaussian-rasterization.patch` | `torch/extension.h` → `torch/types.h`, so the CUDA extensions build with nvcc + MSVC on PyTorch 2.x. Apply inside each submodule. |

## Setup (Windows, PowerShell)

```powershell
git clone --recursive https://github.com/hustvl/4DGaussians $HOME\tools\4dgs\4DGaussians
cd $HOME\tools\4dgs\4DGaussians
git checkout 843d5ac636c37e4b611242287754f3d4ed150144
git submodule update --init --recursive
$p = "<VRGSPLATT repo>\third_party\4dgaussians"
git apply "$p\vrgsplatt.patch"
git -C submodules/simple-knn apply "$p\simple-knn.patch"
git -C submodules/depth-diff-gaussian-rasterization apply "$p\depth-diff-gaussian-rasterization.patch"
Copy-Item "$p\vrgsplatt_depth.py","$p\render_vrgsplatt.py" .
Copy-Item -Recurse "$p\arguments-vrgsplatt" arguments\vrgsplatt
```

Then build the venv at `~/tools/4dgs/venv` and install the two submodules into it, as the upstream README describes.
