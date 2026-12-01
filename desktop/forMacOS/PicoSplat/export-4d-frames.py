"""
Export a trained 4DGaussians model as per-frame GPU-ready splat textures for the VRGSplatt 4D Viewer.

    python export-4d-frames.py <dataset_4d dir> [--frames N] [--iteration I] [--repo <4DGaussians dir>]

Writes <dataset>\model\viewer\meta.json + f00000.bin ... Each .bin is the raw RGBA32UI texture the viewer
uploads (8 uint32 per splat: xyz float32, 3 x packHalf2x16 covariance, rgba8 colour), so the viewer does
no per-frame CPU work besides depth sorting. Colour is the SH DC term only (view-dependent shading dropped).
"""
import argparse
import json
import os
import re
import sys
from types import SimpleNamespace

import numpy as np

ap = argparse.ArgumentParser()
ap.add_argument("dataset")
ap.add_argument("--frames", type=int, default=0, help="0 = one per training timestamp")
ap.add_argument("--iteration", type=int, default=-1)
ap.add_argument("--repo", default=os.path.expanduser(r"~\tools\4dgs\4DGaussians"))
ap.add_argument("--min-opacity", type=float, default=0.02)
ap.add_argument("--meta-only", action="store_true", help="only refresh the start views in an existing meta.json")
a = ap.parse_args()

dataset = os.path.abspath(a.dataset)
model_dir = os.path.join(dataset, "model")
sys.path.insert(0, a.repo)
os.chdir(a.repo)

import torch  # noqa: E402
from scene.gaussian_model import GaussianModel  # noqa: E402
from utils.render_utils import get_state_at_time  # noqa: E402

# ---- hyper-parameters come from the run's cfg_args (a printed argparse Namespace)
with open(os.path.join(model_dir, "cfg_args")) as f:
    cfg = eval(f.read(), {"Namespace": SimpleNamespace})

pc_root = os.path.join(model_dir, "point_cloud")
iters = sorted(int(d.split("_")[1]) for d in os.listdir(pc_root) if d.startswith("iteration_"))
it = a.iteration if a.iteration > 0 else iters[-1]
it_dir = os.path.join(pc_root, f"iteration_{it}")
print(f"model {model_dir}  iteration {it}")

with torch.no_grad():
    g = GaussianModel(cfg.sh_degree, cfg)
    g.load_ply(os.path.join(it_dir, "point_cloud.ply"))
    xyz = g.get_xyz.detach().cpu().numpy()
    # aabb is a parameter of the deformation net: create it, then load_model overwrites it with the trained one
    g._deformation.deformation_net.set_aabb(xyz.max(0), xyz.min(0))
    g.load_model(it_dir)

    keep = (torch.sigmoid(g._opacity[:, 0]) >= a.min_opacity).cpu().numpy()
    n = int(keep.sum())
    print(f"{len(keep)} gaussians, {n} kept (opacity >= {a.min_opacity})")

    # ---- cameras: frame times, playback fps, initial view, world up
    with open(os.path.join(dataset, "transforms_train.json")) as f:
        tr = json.load(f)
    times = sorted({fr["time"] for fr in tr["frames"]})
    nframes = a.frames if a.frames > 0 else len(times)
    c2w = np.array([fr["transform_matrix"] for fr in tr["frames"]], np.float64)
    eye = c2w[:, :3, 3].mean(0)
    fwd = -c2w[:, :3, 2].mean(0); fwd /= np.linalg.norm(fwd)  # OpenGL/Blender: camera looks down -z
    up = c2w[:, :3, 1].mean(0); up /= np.linalg.norm(up)

    def stamp(fr):  # ..._HHMMSS_mmm_camN -> seconds
        m = re.search(r"_(\d{2})(\d{2})(\d{2})_(\d{3})_cam", fr["file_path"])
        return None if not m else int(m[1]) * 3600 + int(m[2]) * 60 + int(m[3]) + int(m[4]) / 1000

    by_cam = {}
    for fr in tr["frames"]:
        by_cam.setdefault(os.path.dirname(fr["file_path"]), []).append(fr)
    fps = 15.0
    for frs in by_cam.values():
        frs = sorted(frs, key=lambda fr: fr["time"])
        s0, s1 = stamp(frs[0]), stamp(frs[-1])
        if s0 is not None and s1 is not None and s1 > s0 and frs[-1]["time"] > frs[0]["time"]:
            duration = (s1 - s0) / (frs[-1]["time"] - frs[0]["time"])
            fps = (nframes - 1) / duration if nframes > 1 else 15.0
            break

    fov_y = None
    if "camera_angle_x" in tr:
        fov_y = float(np.degrees(tr["camera_angle_x"]))  # approx, used only as a default

    def view_from(e, f, u):
        """Orbit target = median depth of the splats inside a ~35 degree cone in front of the camera."""
        rel = xyz[keep] - e
        dist = np.linalg.norm(rel, axis=1) + 1e-9
        depth = rel @ f
        cone = depth > dist * np.cos(np.radians(35))
        d = float(np.median(depth[cone])) if cone.sum() > 50 else 1.0
        return dict(eye=e.tolist(), target=(e + f * d).tolist(), up=u.tolist(), fovY=fov_y)

    marker = os.path.join(model_dir, "cameras.txt")
    legacy = not os.path.exists(marker) or open(marker).read().strip().lower() == "legacy"
    print("camera loader:", "legacy (x translation flipped)" if legacy else "fixed")

    def trained_eye(m4):
        """Camera centre as the training loader saw it. 4DGaussians' original Blender loader builds w2c as
        R = diag(1,-1,-1) Rw but T = -t (instead of diag(1,-1,-1) t), flipping the x part of the translation;
        models trained with it (no cameras.txt, or 'legacy') were fit to those cameras: C' = -R^T T."""
        if not legacy:
            return m4[:3, 3].copy()
        w2c = np.linalg.inv(m4)
        R = np.diag([1.0, -1.0, -1.0]) @ w2c[:3, :3]
        return -R.T @ (-w2c[:3, 3])

    # one start view per headset camera (first frame of its clip), e.g. quest_cam1, pico_cam1
    cameras = []
    for cam_name, frs in sorted(by_cam.items()):
        fr = min(frs, key=lambda fr: fr["time"])
        m4 = np.array(fr["transform_matrix"], np.float64)
        f = -m4[:3, 2] / np.linalg.norm(m4[:3, 2])
        u = m4[:3, 1] / np.linalg.norm(m4[:3, 1])
        v = view_from(trained_eye(m4), f, u)
        if "camera_angle_x" in fr:
            v["fovY"] = float(np.degrees(fr["camera_angle_x"]))  # square training images: fovY == fovX
        cameras.append(dict(name=os.path.basename(cam_name) or "cam", **v))
    cameras.sort(key=lambda c: (not c["name"].startswith("quest"), c["name"]))  # reference headset first
    eyes = np.array([trained_eye(np.array(fr["transform_matrix"], np.float64)) for fr in tr["frames"]])
    cameras.append(dict(name="average", **view_from(eyes.mean(0), fwd, up)))

    if a.meta_only:
        mp = os.path.join(model_dir, "viewer", "meta.json")
        with open(mp) as f:
            meta = json.load(f)
        meta.update(camera=cameras[0], cameras=cameras)
        with open(mp, "w") as f:
            json.dump(meta, f, indent=1)
        print("updated", mp)
        sys.exit(0)

    out = os.path.join(model_dir, "viewer")
    os.makedirs(out, exist_ok=True)
    for old in os.listdir(out):
        if old.endswith(".bin"):
            os.remove(os.path.join(out, old))

    C0 = 0.28209479177387814
    width = 2048
    height = (n + 1023) // 1024
    bounds_lo, bounds_hi = None, None

    for k in range(nframes):
        t = 0.0 if nframes == 1 else k / (nframes - 1)
        cam = SimpleNamespace(time=t)
        p, s, r, o, shs = get_state_at_time(g, cam)
        p = p[keep]; s = torch.exp(s[keep]); r = torch.nn.functional.normalize(r[keep]); o = torch.sigmoid(o[keep])
        dc = shs[keep][:, 0, :]

        # covariance  Sigma = (R S)(R S)^T, R from quaternion (w, x, y, z)
        w, x, y, z = r[:, 0], r[:, 1], r[:, 2], r[:, 3]
        R = torch.stack([
            1 - 2 * (y * y + z * z), 2 * (x * y - w * z), 2 * (x * z + w * y),
            2 * (x * y + w * z), 1 - 2 * (x * x + z * z), 2 * (y * z - w * x),
            2 * (x * z - w * y), 2 * (y * z + w * x), 1 - 2 * (x * x + y * y),
        ], 1).view(-1, 3, 3)
        M = R * s[:, None, :]
        S = M @ M.transpose(1, 2)
        cov = torch.stack([S[:, 0, 0], S[:, 0, 1], S[:, 0, 2], S[:, 1, 1], S[:, 1, 2], S[:, 2, 2]], 1) * 4.0

        rgb = torch.clamp(0.5 + C0 * dc, 0, 1)
        rgba = (torch.cat([rgb, o], 1) * 255 + 0.5).clamp(0, 255).to(torch.uint8).cpu().numpy()
        pn = p.float().cpu().numpy()
        half = cov.cpu().numpy().astype(np.float16).view(np.uint16).astype(np.uint32)

        tex = np.zeros((height * 1024, 8), np.uint32)
        tex[:n, 0:3] = pn.view(np.uint32)
        tex[:n, 4] = half[:, 0] | (half[:, 1] << 16)
        tex[:n, 5] = half[:, 2] | (half[:, 3] << 16)
        tex[:n, 6] = half[:, 4] | (half[:, 5] << 16)
        tex[:n, 7] = rgba.view(np.uint32)[:, 0]
        tex.tofile(os.path.join(out, f"f{k:05d}.bin"))

        lo, hi = pn.min(0), pn.max(0)
        bounds_lo = lo if bounds_lo is None else np.minimum(bounds_lo, lo)
        bounds_hi = hi if bounds_hi is None else np.maximum(bounds_hi, hi)
        print(f"\rframe {k + 1}/{nframes}", end="", flush=True)
    print()

    meta = dict(
        name=os.path.basename(dataset), count=n, texWidth=width, texHeight=height, frames=nframes, fps=round(fps, 3),
        camera=cameras[0], cameras=cameras,
        bounds=dict(min=bounds_lo.tolist(), max=bounds_hi.tolist()), iteration=it,
    )
    with open(os.path.join(out, "meta.json"), "w") as f:
        json.dump(meta, f, indent=1)
    print(f"wrote {nframes} frames ({n * 32 * nframes / 1e6:.0f} MB) to {out}  fps {fps:.2f}")
