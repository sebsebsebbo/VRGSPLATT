# Per-image depth priors for a VRGSPLATT 4D dataset (transforms_train/test.json + fused.ply).
#
#   venv\Scripts\python.exe depth_priors.py <dataset_dir> [--size 400] [--init]
#
# 1. Depth Anything V2 (metric, indoor) predicts a depth map for every train/test image.
# 2. Each map is scaled to the dataset's own units with the COLMAP points (fused.ply): the points are
#    projected into the camera and the scale is the median of sparse/predicted depth. Scales are then median-filtered over time per camera, since one
#    frame with few points should not jump.
# 3. Output <dataset>\depth_prior\<image stem>.npy (float16, size x size, the same 800x800 squash the
#    trainer uses, z-depth along the camera axis, 0 = invalid) + meta.json with per-frame scale/inliers.
#    --init also writes depth_prior\init_points.ply: fused.ply plus back-projected prior points (voxel
#    filtered), for VRGSPLATT_INIT_PLY.
# Sensor depth from the headsets (depth\*.bin, see VRGSplattDepth.cs) will replace step 1 when present.
import argparse, json, math, os, sys
from pathlib import Path

import numpy as np

def voxel_cap(P, vox, cap=600_000):
    """Voxel-filter P; grow the voxel until at most `cap` points remain (tiny camera spread -> tiny scene_radius).
    Voxel indices are packed into one int64 key so np.unique runs 1-D (axis=0 unique was 25+ min on rig data)."""
    vox = max(vox, 1e-6)
    P = np.asarray(P, dtype=np.float64)
    lo = P.min(0)
    while True:
        q = np.floor((P - lo) / vox).astype(np.int64)
        dims = q.max(0) + 1
        if np.prod(dims.astype(np.float64)) < 2**62:
            key = (q[:, 0] * dims[1] + q[:, 1]) * dims[2] + q[:, 2]
            _, first = np.unique(key, return_index=True)
        else:  # grid too fine to pack: fall back to row-wise unique
            _, first = np.unique(q, axis=0, return_index=True)
        if len(first) <= cap:
            return first, vox
        # count falls at least as fast as vox^-3, so this skip never passes the 1.5x step that would fit
        vox *= 1.5 ** max(1, int(np.log(len(first) / cap) / (3 * np.log(1.5))))
import torch
import torch.nn.functional as F
from PIL import Image
from plyfile import PlyData, PlyElement

ap = argparse.ArgumentParser()
ap.add_argument("dataset")
ap.add_argument("--size", type=int, default=400)
ap.add_argument("--model", default="depth-anything/Depth-Anything-V2-Metric-Indoor-Large-hf")
ap.add_argument("--init", action="store_true", help="also write depth_prior/init_points.ply")
ap.add_argument("--init-every", type=int, default=6, help="use every Nth frame for init points")
ap.add_argument("--voxel", type=float, default=0.0, help="init voxel size in dataset units (0 = auto)")
ap.add_argument("--extension", default=".jpg")
a = ap.parse_args()

ds = Path(a.dataset)
out = ds / "depth_prior"
out.mkdir(exist_ok=True)
S = a.size

frames = []
for split in ("transforms_train.json", "transforms_test.json"):
    p = ds / split
    if not p.exists():
        continue
    j = json.loads(p.read_text())
    for f in j["frames"]:
        f = dict(f)
        f.setdefault("camera_angle_x", j["camera_angle_x"])
        f["split"] = split
        frames.append(f)
print(f"{len(frames)} frames")

ply = PlyData.read(str(ds / "fused.ply"))["vertex"]
pts = np.stack([ply["x"], ply["y"], ply["z"]], 1).astype(np.float64)
cols = np.stack([ply["red"], ply["green"], ply["blue"]], 1).astype(np.float32) if "red" in ply else None
print(f"fused.ply: {len(pts)} points")

from transformers import AutoImageProcessor, AutoModelForDepthEstimation
proc = AutoImageProcessor.from_pretrained(a.model)
model = AutoModelForDepthEstimation.from_pretrained(a.model).cuda().eval().half()


def project(f, P):
    """OpenGL c2w (x right, y up, z back) -> pixel coords on the S x S squash + z depth."""
    c2w = np.array(f["transform_matrix"], dtype=np.float64)
    w2c = np.linalg.inv(c2w)
    pc = P @ w2c[:3, :3].T + w2c[:3, 3]
    z = -pc[:, 2]
    fpx = 0.5 * S / math.tan(0.5 * f["camera_angle_x"])
    with np.errstate(divide="ignore", invalid="ignore"):
        u = S / 2 + fpx * pc[:, 0] / z
        v = S / 2 - fpx * pc[:, 1] / z
    return u, v, z, fpx


def nearest_per_cell(u, v, z, cell=4):
    ok = (z > 0.05) & (u >= 0) & (u < S) & (v >= 0) & (v < S)
    idx = np.nonzero(ok)[0]
    if len(idx) == 0:
        return idx
    key = (v[idx] // cell).astype(np.int64) * (S // cell + 1) + (u[idx] // cell).astype(np.int64)
    order = np.lexsort((z[idx], key))
    k = key[order]
    first = np.ones(len(k), bool)
    first[1:] = k[1:] != k[:-1]
    return idx[order][first]


@torch.no_grad()
def predict(img):
    inp = proc(images=img, return_tensors="pt")
    pv = inp["pixel_values"].cuda().half()
    d = model(pixel_values=pv).predicted_depth  # (1, h, w) metres
    d = F.interpolate(d[:, None].float(), size=(S, S), mode="bilinear", align_corners=False)[0, 0]
    return d.cpu().numpy()


# --- convention check: projected point colours should match the image (catches flipped axes) ---
if cols is not None:
    f = frames[len(frames) // 2]
    img = np.asarray(Image.open(ds / (f["file_path"] + a.extension)).convert("RGB").resize((S, S)), np.float32)
    u, v, z, _ = project(f, pts)
    for name, uu, vv in (("as-is", u, v), ("flip-v", u, S - 1 - v), ("flip-u", S - 1 - u, v)):
        sel = nearest_per_cell(uu, vv, z)
        if len(sel) < 50:
            print(f"colour check {name}: too few points"); continue
        c = img[vv[sel].astype(int), uu[sel].astype(int)]
        err = np.abs(c - cols[sel]).mean()
        print(f"colour check {name}: {len(sel)} pts, mean |rgb diff| {err:.1f}")

scales, stats = [], []
preds = []
for i, f in enumerate(frames):
    img = Image.open(ds / (f["file_path"] + a.extension)).convert("RGB")
    d = predict(img)
    u, v, z, _ = project(f, pts)
    # all points in view (median is robust to the occluded ones; keeping only the nearest point per
    # cell was worse: COLMAP floaters in front of surfaces then dominate)
    sel = np.nonzero((z > 0.05) & (u >= 0) & (u < S) & (v >= 0) & (v < S))[0]
    if len(sel) >= 30:
        dp = d[v[sel].astype(int), u[sel].astype(int)]
        good = dp > 0.05
        r = z[sel][good] / dp[good]
        s = float(np.median(r)) if len(r) else float("nan")
        inl = float(np.mean(np.abs(np.log(r / s)) < 0.1)) if len(r) else 0.0
        n = int(good.sum())
    else:
        s, inl, n = float("nan"), 0.0, len(sel)
    scales.append(s)
    stats.append((n, inl))
    preds.append(d.astype(np.float16))
    if i % 25 == 0:
        print(f"  {i}/{len(frames)} {Path(f['file_path']).name}: {n} pts, scale {s:.3f}, inliers {inl:.0%}", flush=True)

# temporal median of the scale per camera (frames are in time order within each camera)
scales = np.array(scales)
final = scales.copy()
by_cam = {}
for i, f in enumerate(frames):
    by_cam.setdefault(f.get("camera", "cam"), []).append(i)
for cam, ids in by_cam.items():
    ids = sorted(ids, key=lambda k: frames[k]["time"])
    s = scales[ids]
    for jj, k in enumerate(ids):
        w = s[max(0, jj - 4): jj + 5]
        w = w[np.isfinite(w)]
        final[k] = np.median(w) if len(w) else np.nanmedian(scales)
if not np.all(np.isfinite(final)):
    final[~np.isfinite(final)] = np.nanmedian(scales)

meta = {"size": S, "model": a.model, "source": "depth-anything-v2 aligned to fused.ply", "frames": {}}
for i, f in enumerate(frames):
    stem = Path(f["file_path"]).name
    d = preds[i].astype(np.float32) * final[i]
    d[~np.isfinite(d)] = 0
    np.save(out / f"{stem}.npy", d.astype(np.float16))
    meta["frames"][stem] = {"scale": float(final[i]), "raw_scale": float(scales[i]), "points": stats[i][0], "inliers": stats[i][1]}
inl = np.array([s[1] for s in stats])
meta["summary"] = {"median_scale": float(np.median(final)), "scale_spread": float(np.std(np.log(final))),
                   "median_inliers": float(np.median(inl))}
(out / "meta.json").write_text(json.dumps(meta, indent=1))
print(f"priors written: {out}  median scale {np.median(final):.3f}, log-scale std {np.std(np.log(final)):.3f}, "
      f"median inliers (|log err|<0.1) {np.median(inl):.0%}")

if a.init:
    # back-project every Nth train frame on a 4 px grid, then voxel-filter together with fused.ply
    allp, allc = [pts], [cols if cols is not None else np.full((len(pts), 3), 128, np.float32)]
    for i, f in enumerate(frames):
        if f["split"] != "transforms_train.json" or i % a.init_every:
            continue
        d = preds[i].astype(np.float32) * final[i]
        img = np.asarray(Image.open(ds / (f["file_path"] + a.extension)).convert("RGB").resize((S, S)), np.float32)
        vv, uu = np.mgrid[2:S:4, 2:S:4]
        z = d[vv, uu]
        ok = z > 0.05
        fpx = 0.5 * S / math.tan(0.5 * f["camera_angle_x"])
        x = (uu[ok] - S / 2) / fpx * z[ok]
        y = -(vv[ok] - S / 2) / fpx * z[ok]
        pc = np.stack([x, y, -z[ok]], 1)
        c2w = np.array(f["transform_matrix"], dtype=np.float64)
        allp.append(pc @ c2w[:3, :3].T + c2w[:3, 3])
        allc.append(img[vv[ok], uu[ok]])
    P = np.concatenate(allp)
    C = np.concatenate(allc)
    vox = a.voxel or 0.01 * json.loads((ds / "transforms_train.json").read_text()).get("scene_radius", 1.0)
    first, vox = voxel_cap(P, vox)
    P, C = P[first], C[first]
    el = np.empty(len(P), dtype=[("x", "f4"), ("y", "f4"), ("z", "f4"), ("nx", "f4"), ("ny", "f4"), ("nz", "f4"),
                                 ("red", "u1"), ("green", "u1"), ("blue", "u1")])
    el["x"], el["y"], el["z"] = P[:, 0], P[:, 1], P[:, 2]
    el["nx"] = el["ny"] = el["nz"] = 0
    el["red"], el["green"], el["blue"] = C[:, 0], C[:, 1], C[:, 2]
    PlyData([PlyElement.describe(el, "vertex")]).write(str(out / "init_points.ply"))
    print(f"init points: {len(P)} (fused {len(pts)}, voxel {vox:.4f}) -> {out / 'init_points.ply'}")
