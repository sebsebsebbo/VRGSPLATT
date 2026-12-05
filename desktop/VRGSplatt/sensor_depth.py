# Headset depth-sensor frames -> depth priors + start points for a VRGSPLATT 4D dataset.
#
#   venv\Scripts\python.exe -I sensor_depth.py <dataset_dir> <session_dir> [<session_dir> ...] [--size 400]
#   rig datasets: prefix each session with the image-folder prefix, e.g. quest=<dir> pico=<dir>
#
# Needs sessions recorded by the 2026-11-29+ apps (session\depth\depth.jsonl + NNNNNN.bin, VRGSplattDepth.cs).
# Steps:
#  1. Raw headset poses (frames.jsonl) are matched to the dataset's transform_matrix by image name and one
#     similarity transform (rotation, scale, translation) raw -> dataset is fitted. Pose conventions
#     (Unity z flip, OpenCV/OpenGL camera axes, extrinsics) are picked by which fits most consistently.
#  2. Depth pixels are unprojected with the SDK's own reprojection matrices into the SDK frame
#     (Quest: Unity world, PICO: tracking space), mapped into the raw pose frame (z flip, plus for PICO a
#     tracking->native offset fitted from head poses), then into the dataset.
#  3. For every dataset image the depth frames nearest in time are projected into it (z-buffer) ->
#     depth_sensor\<stem>.npy (float16, size x size, 0 = none). If depth_prior\ (monocular, depth_priors.py)
#     exists, each mono map is rescaled with the sensor points and used to fill the holes.
#  4. depth_sensor\init_points.ply: sensor points of every Nth depth frame, coloured from the images,
#     voxel-filtered, plus fused.ply -> VRGSPLATT_INIT_PLY.
# Train with VRGSPLATT_DEPTH=<dataset>\depth_sensor (see depth-experiment.ps1 -Prior depth_sensor).
import argparse, json, math, sys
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
from PIL import Image
from plyfile import PlyData, PlyElement

ap = argparse.ArgumentParser()
ap.add_argument("dataset")
ap.add_argument("sessions", nargs="+")
ap.add_argument("--size", type=int, default=400)
ap.add_argument("--max-dt-ms", type=float, default=80, help="max |t_rgb - t_depth| for a 4D frame")
ap.add_argument("--frames-per-image", type=int, default=2, help="depth frames projected into each image")
ap.add_argument("--init-every", type=int, default=3)
ap.add_argument("--extension", default=".jpg")
ap.add_argument("--flip-rows", choices=["auto", "no", "yes"], default="auto")
a = ap.parse_args()
S = a.size
ds = Path(a.dataset)
out = ds / "depth_sensor"
out.mkdir(exist_ok=True)

SZ = np.diag([1.0, 1.0, -1.0, 1.0])
CV2GL = np.diag([1.0, -1.0, -1.0, 1.0])


def quat_mat(q):
    x, y, z, w = q
    n = math.sqrt(x * x + y * y + z * z + w * w) or 1.0
    x, y, z, w = x / n, y / n, z / n, w / n
    return np.array([[1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
                     [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
                     [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)]])


def pose(pos, rot):
    m = np.eye(4)
    m[:3, :3] = quat_mat(rot)
    m[:3, 3] = pos
    return m


def load_jsonl(p):
    import re
    # apps built 2026-11-29 wrote "unity_t":R (format-string bug); that field is not needed here
    return [json.loads(re.sub(r'"unity_t":R\}', '"unity_t":null}', l)) for l in Path(p).read_text().splitlines() if l.strip()]


def half_bin(path, w, h):
    return np.fromfile(path, dtype="<f2").astype(np.float32).reshape(2, h, w)


def fit_similarity(raw, dsm):
    """dataset ~= s * R * raw + t from lists of 4x4 c2w. Rotation from orientations, s,t from centres."""
    M = sum(d[:3, :3] @ r[:3, :3].T for r, d in zip(raw, dsm))
    U, _, Vt = np.linalg.svd(M)
    R = U @ np.diag([1, 1, np.sign(np.linalg.det(U @ Vt))]) @ Vt
    pr = np.array([R @ r[:3, 3] for r in raw])
    pd = np.array([d[:3, 3] for d in dsm])
    cr, cd = pr.mean(0), pd.mean(0)
    spread = np.sqrt(((pr - cr) ** 2).sum(1).mean())
    s = float(((pd - cd) * (pr - cr)).sum() / max(((pr - cr) ** 2).sum(), 1e-12)) if spread > 0.05 else 1.0
    t = cd - s * cr
    rot_err = np.degrees(np.median([np.arccos(np.clip((np.trace(d[:3, :3].T @ R @ r[:3, :3]) - 1) / 2, -1, 1)) for r, d in zip(raw, dsm)]))
    pos_err = float(np.median(np.linalg.norm(pd - (s * pr + t), axis=1)))
    T = np.eye(4)
    T[:3, :3] = s * R
    T[:3, 3] = t
    return T, s, rot_err, pos_err, spread


# ---------------------------------------------------------------- dataset
frames = []
for split in ("transforms_train.json", "transforms_test.json"):
    p = ds / split
    if p.exists():
        j = json.loads(p.read_text())
        for f in j["frames"]:
            f = dict(f)
            f.setdefault("camera_angle_x", j["camera_angle_x"])
            frames.append(f)
by_key = {}
for f in frames:
    folder, stem = f["file_path"].split("/")[-2:]
    by_key[(folder, stem)] = f

sessions = []
for arg in a.sessions:
    prefix, _, d = arg.rpartition("=") if "=" in arg else ("", "", arg)
    sessions.append((prefix, Path(d)))

all_pts, all_cols = [], []
meta = {"size": S, "source": "headset depth sensor", "sessions": {}, "frames": {}}
mono_dir = ds / "depth_prior"
mono_meta = json.loads((mono_dir / "meta.json").read_text())["frames"] if (mono_dir / "meta.json").exists() else {}
written = 0

for prefix, sdir in sessions:
    sj = json.loads((sdir / "session.json").read_text())
    unity = sj.get("pose_frame") == "unity"
    dj = sdir / "depth" / "depth.jsonl"
    if not dj.exists():
        print(f"{sdir.name}: no depth/depth.jsonl (recorded before depth support?) - skipped")
        continue
    dsess = json.loads((sdir / "depth" / "depth_session.json").read_text())
    dframes = load_jsonl(dj)
    rgb = load_jsonl(sdir / "frames.jsonl")
    cams = {c["id"]: c for c in sj.get("cameras", [])}
    print(f"{sdir.name}: {len(rgb)} images, {len(dframes)} depth frames ({dsess['api']}), pose frame {'unity' if unity else 'native'}")

    # ---- 1. raw -> dataset similarity, trying the pose conventions prepare.cs may have used
    pairs = []
    for f in rgb:
        stem = Path(f["file"]).stem
        folder = f"{prefix}_{f['cam']}" if prefix else f["cam"]
        d = by_key.get((folder, stem))
        if d is not None:
            pairs.append((f, d))
    if len(pairs) < 5:
        print(f"  only {len(pairs)} images match the dataset - wrong session?"); continue

    def raw_c2w(f, use_ext, cv):
        h = pose(f["pos"], f["rot_xyzw"])
        if unity:
            h = SZ @ h @ SZ
        if use_ext and f["cam"] in cams and "cam_in_head" in cams[f["cam"]]:
            e = pose(cams[f["cam"]]["cam_in_head"]["pos"], cams[f["cam"]]["cam_in_head"]["rot_xyzw"])
            h = h @ (SZ @ e @ SZ if unity else e)
        return h @ CV2GL if cv else h

    best = None
    for use_ext in (True, False):
        for cv in (False, True):
            raw = [raw_c2w(f, use_ext, cv) for f, _ in pairs]
            dsm = [np.array(d["transform_matrix"]) for _, d in pairs]
            T, s, re, pe, spread = fit_similarity(raw, dsm)
            if best is None or re < best[2]:
                best = (T, s, re, pe, spread, use_ext, cv)
    T_raw2ds, scale, rot_err, pos_err, spread, use_ext, cv = best
    print(f"  raw->dataset: scale {scale:.4f}, median residual {rot_err:.2f} deg / {pos_err:.4f} units "
          f"(extrinsics {use_ext}, opencv axes {cv}, camera spread {spread:.3f} m)")
    if rot_err > 3:
        print("  WARNING: poses do not match the dataset well - check the session/prefix")

    # ---- 2. SDK frame -> raw frame
    if unity:
        sdk2raw = SZ.copy()  # Quest: depth matrices are in Unity world, frames.jsonl too (z flip -> raw)
    else:
        # PICO: depth matrices are in tracking space (Unity, left-handed); native = z flip + offset.
        # Offset from the head pose logged with every depth frame vs the native head pose of the RGB frame
        # closest in wall-clock time.
        rt = np.array([f.get("recv_unix_ns", 0) for f in rgb], dtype=np.float64)
        offs = []
        for d in dframes:
            ht = d.get("head_tracking")
            if not ht or not rt.any():
                continue
            k = int(np.argmin(np.abs(rt - d["recv_unix_ns"])))
            if abs(rt[k] - d["recv_unix_ns"]) > 40e6:
                continue
            pu = np.array(ht["pos"]) * np.array([1, 1, -1])
            offs.append(np.array(rgb[k]["pos"]) - pu)
        off = np.median(offs, 0) if offs else np.zeros(3)
        sdk2raw = SZ.copy()
        sdk2raw[:3, 3] = off
        print(f"  tracking->native offset {np.round(off, 3).tolist()} from {len(offs)} head poses"
              + (f", spread {np.std(offs, 0).max():.3f}" if offs else " (none: assuming 0)"))
    sdk2ds = T_raw2ds @ sdk2raw

    # ---- unproject every depth frame (both eyes) into the dataset frame
    def unproject(d, flip):
        w, h = d["w"], d["h"]
        z = half_bin(sdir / d["file"], w, h)
        zp = d["zparams"]
        cc, rr = np.meshgrid((np.arange(w) + 0.5) / w * 2 - 1, (np.arange(h) + 0.5) / h * 2 - 1)
        if flip:
            rr = -rr
        pts = []
        for eye, key in ((0, "reproj_l"), (1, "reproj_r")):
            M = np.array(d[key], dtype=np.float64).reshape(4, 4)
            zz = z[eye]
            ok = (zz > 0.1) & (zz < 8.0)
            ndc_z = zp[0] / zz[ok] - zp[1]
            P = np.stack([cc[ok], rr[ok], ndc_z, np.ones(ok.sum())], 0)
            W = np.linalg.inv(M) @ P
            W = W[:3] / W[3]
            W = sdk2ds[:3, :3] @ W + sdk2ds[:3, 3:4]
            pts.append(W.T)
        return np.concatenate(pts)

    def project(f, P):
        w2c = np.linalg.inv(np.array(f["transform_matrix"]))
        pc = P @ w2c[:3, :3].T + w2c[:3, 3]
        z = -pc[:, 2]
        fp = 0.5 * S / math.tan(0.5 * f["camera_angle_x"])
        with np.errstate(divide="ignore", invalid="ignore"):
            u = S / 2 + fp * pc[:, 0] / z
            v = S / 2 - fp * pc[:, 1] / z
        return u, v, z

    # row order: the documented convention, verified against fused.ply (COLMAP) when available
    flip = a.flip_rows == "yes"
    fused = ds / "fused.ply"
    if a.flip_rows == "auto" and fused.exists():
        ply = PlyData.read(str(fused))["vertex"]
        F = np.stack([ply["x"], ply["y"], ply["z"]], 1)
        score = {}
        for fl in (False, True):
            P = np.concatenate([unproject(d, fl)[::7] for d in dframes[:: max(1, len(dframes) // 15)]])
            # distance from each COLMAP point to the nearest sensor point (sampled), robust median
            idx = np.random.default_rng(0).choice(len(F), min(1500, len(F)), replace=False)
            dmin = [np.min(np.linalg.norm(P - F[i], axis=1)) for i in idx]
            score[fl] = float(np.median(dmin))
        flip = score[True] < score[False] * 0.8
        print(f"  row order check vs fused.ply: median COLMAP->sensor distance {score[False]:.3f} (as documented) "
              f"vs {score[True]:.3f} (flipped) -> {'FLIPPED' if flip else 'as documented'}")

    dt_ns = np.array([d["recv_unix_ns"] for d in dframes], dtype=np.float64)
    cache = {}

    def cloud(k):
        if k not in cache:
            if len(cache) > 64:
                cache.clear()
            cache[k] = unproject(dframes[k], flip)
        return cache[k]

    mode4d = sj.get("mode") == "4d"
    agree = []
    for f, d in pairs:
        t = f.get("recv_unix_ns") or f["t_ns"]
        order = np.argsort(np.abs(dt_ns - t))[: a.frames_per_image]
        if mode4d:
            order = [k for k in order if abs(dt_ns[k] - t) <= a.max_dt_ms * 1e6]
        if not len(order):
            continue
        P = np.concatenate([cloud(k) for k in order])
        u, v, z = project(d, P)
        ok = (z > 0.05) & (u >= 0) & (u < S - 1) & (v >= 0) & (v < S - 1)
        zb = np.full((S, S), np.inf, np.float32)
        ui, vi, zi = u[ok].astype(int), v[ok].astype(int), z[ok].astype(np.float32)
        for du in (0, 1):
            for dv in (0, 1):
                np.minimum.at(zb, (vi + dv, ui + du), zi)
        zb[~np.isfinite(zb)] = 0
        stem = Path(d["file_path"]).name
        cover = float((zb > 0).mean())
        entry = {"depth_frames": [int(k) for k in order], "coverage": cover}
        prior = zb
        mp = mono_dir / f"{stem}.npy"
        if mp.exists():
            mono = np.load(mp).astype(np.float32) / max(mono_meta.get(stem, {}).get("scale", 1.0), 1e-6)
            m = (zb > 0) & (mono > 0)
            if m.sum() > 200:
                r = zb[m] / mono[m]
                sc = float(np.median(r))
                entry["mono_scale"] = sc
                entry["mono_agree"] = float(np.mean(np.abs(np.log(r / sc)) < 0.1))
                agree.append(entry["mono_agree"])
                prior = np.where(zb > 0, zb, mono * sc)
        np.save(out / f"{stem}.npy", prior.astype(np.float16))
        meta["frames"][stem] = entry
        written += 1
        # start points: colour sensor points from this image
        if written % a.init_every == 0:
            img = np.asarray(Image.open(ds / (d["file_path"] + a.extension)).convert("RGB").resize((S, S)), np.float32)
            sel = np.nonzero(ok)[0][::3]
            all_pts.append(P[sel])
            all_cols.append(img[v[sel].astype(int), u[sel].astype(int)])
    meta["sessions"][sdir.name] = {"raw_to_dataset": T_raw2ds.tolist(), "sdk_to_raw": sdk2raw.tolist(), "scale": scale, "rot_err_deg": rot_err, "pos_err": pos_err, "rows_flipped": flip,
                                   "depth_frames": len(dframes), "mono_agree_median": float(np.median(agree)) if agree else None}
    print(f"  wrote priors for {sum(1 for f, _ in pairs)} matched images"
          + (f"; mono vs sensor agreement (|log|<0.1) median {np.median(agree):.0%}" if agree else ""))

(out / "meta.json").write_text(json.dumps(meta, indent=1))
print(f"{written} depth maps -> {out}")

if all_pts:
    P = np.concatenate(all_pts)
    C = np.concatenate(all_cols)
    if (ds / "fused.ply").exists():
        ply = PlyData.read(str(ds / "fused.ply"))["vertex"]
        P = np.concatenate([np.stack([ply["x"], ply["y"], ply["z"]], 1), P])
        C = np.concatenate([np.stack([ply["red"], ply["green"], ply["blue"]], 1).astype(np.float32), C])
    vox = 0.01 * json.loads((ds / "transforms_train.json").read_text()).get("scene_radius", 1.0)
    first, vox = voxel_cap(P, vox)
    P, C = P[first], C[first]
    el = np.empty(len(P), dtype=[("x", "f4"), ("y", "f4"), ("z", "f4"), ("nx", "f4"), ("ny", "f4"), ("nz", "f4"),
                                 ("red", "u1"), ("green", "u1"), ("blue", "u1")])
    el["x"], el["y"], el["z"] = P.T
    el["nx"] = el["ny"] = el["nz"] = 0
    el["red"], el["green"], el["blue"] = np.clip(C, 0, 255).T
    PlyData([PlyElement.describe(el, "vertex")]).write(str(out / "init_points.ply"))
    print(f"start points: {len(P)} (voxel {vox:.4f}) -> {out / 'init_points.ply'}")
