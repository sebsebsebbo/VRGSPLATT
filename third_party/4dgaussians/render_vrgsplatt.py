# VRGSplatt: render a trained 4DGaussians model of a headset clip as watchable videos.
#   playback.mp4    left: recorded left-camera image | right: 4D splat render, same pose and time
#   novel_view.mp4  time plays while the camera sways sideways/forward around the first left-camera pose
#                   (viewpoints the headset never had: shows it is a 3D model, not a video)
#
#   python render_vrgsplatt.py -m <model dir> --configs arguments/vrgsplatt/default.py [--sway 0.35] [--fps 0]
import os
import math
import numpy as np
import torch
import imageio
from argparse import ArgumentParser
from tqdm import tqdm
from scene import Scene
from scene.cameras import Camera
from gaussian_renderer import render, GaussianModel
from arguments import ModelParams, PipelineParams, get_combined_args, ModelHiddenParams
from utils.graphics_utils import getWorld2View2
from utils.general_utils import safe_state

to8b = lambda x: (255 * np.clip(x.detach().cpu().numpy(), 0, 1)).astype(np.uint8).transpose(1, 2, 0)


def moved_camera(base, right, forward, time, uid):
    """Copy of `base` with its centre shifted along its own right / forward axes, at `time`."""
    w2c = getWorld2View2(base.R, base.T)
    c2w = np.linalg.inv(w2c)
    c2w[:3, 3] += c2w[:3, 0] * right + c2w[:3, 2] * forward  # COLMAP camera: +x right, +z forward
    w2c = np.linalg.inv(c2w)
    R, T = w2c[:3, :3].T, w2c[:3, 3]
    dummy = torch.zeros(3, base.image_height, base.image_width)
    return Camera(colmap_id=uid, R=R, T=T, FoVx=base.FoVx, FoVy=base.FoVy, image=dummy, gt_alpha_mask=None,
                  image_name=f"novel_{uid}", uid=uid, data_device=torch.device("cuda"), time=time)


def main():
    parser = ArgumentParser()
    model = ModelParams(parser, sentinel=True)
    pipeline = PipelineParams(parser)
    hyper = ModelHiddenParams(parser)
    parser.add_argument("--iteration", default=-1, type=int)
    parser.add_argument("--configs", type=str)
    # 0 = fixed camera at the first left-camera pose. A near-static single-headset clip falls apart
    # beyond ~3 cm of offset (tested 2026-11-25); larger sways need a room scan / second headset.
    parser.add_argument("--sway", default=0.0, type=float, help="novel view: max sideways offset (scene units ~ m)")
    parser.add_argument("--fps", default=0, type=float, help="video fps (0 = the clip's real rate)")
    parser.add_argument("--camera", default="", help="image folder to play back, e.g. quest_cam1 / pico_cam1 (default: first *cam1)")
    parser.add_argument("--quiet", action="store_true")
    args = get_combined_args(parser)
    if args.configs:
        import mmcv
        from utils.params_utils import merge_hparams
        args = merge_hparams(args, mmcv.Config.fromfile(args.configs))
    safe_state(args.quiet)
    dataset, hp, pipe = model.extract(args), hyper.extract(args), pipeline.extract(args)

    with torch.no_grad():
        gaussians = GaussianModel(dataset.sh_degree, hp)
        scene = Scene(dataset, gaussians, load_iteration=args.iteration, shuffle=False)
        bg = torch.tensor([1, 1, 1] if dataset.white_background else [0, 0, 0], dtype=torch.float32, device="cuda")
        out = os.path.join(dataset.model_path, "videos")
        os.makedirs(out, exist_ok=True)

        # One camera's views (train + held-out test), in time order. Camera = image folder name:
        # "cam1" for a single headset, "quest_cam1" / "pico_cam1" for a two-headset rig.
        def folder(info):
            return os.path.basename(os.path.dirname(str(info.image_path)))
        folders = sorted({folder(ds.dataset[i]) for ds in (scene.train_camera, scene.test_camera) for i in range(len(ds))})
        want = args.camera or next((f for f in folders if f.endswith("cam1")), folders[0])
        print(f"cameras in dataset: {', '.join(folders)} -> rendering {want}")
        views = []
        for ds in (scene.train_camera, scene.test_camera):
            for i in range(len(ds)):
                info = ds.dataset[i]
                if folder(info) == want:
                    views.append((float(info.time), ds, i))
        views.sort(key=lambda v: v[0])
        if not views:
            raise SystemExit(f"no views from camera {want}")

        import json
        with open(os.path.join(dataset.source_path, "transforms_train.json")) as f:
            duration = float(json.load(f).get("duration_s", 0)) or len(views) / 12.0
        fps = args.fps or max(1.0, (len(views) - 1) / duration)
        print(f"{len(views)} left-camera frames, {duration:.1f} s -> {fps:.1f} fps, {gaussians.get_xyz.shape[0]} gaussians")

        # 1. Playback: recorded | rendered
        frames = []
        for _, ds, i in tqdm(views, desc="playback"):
            cam = ds[i]
            img = render(cam, gaussians, pipe, bg, cam_type=scene.dataset_type)["render"]
            frames.append(np.concatenate([to8b(cam.original_image), to8b(img)], axis=1))
        imageio.mimwrite(os.path.join(out, f"playback_{want}.mp4"), frames, fps=fps, quality=8, macro_block_size=8)

        # 2. Novel view: first left-camera pose, swaying in a slow figure-eight while time plays.
        base = views[0][1][views[0][2]]
        frames = []
        n = len(views)
        for k, (t, _, _) in enumerate(tqdm(views, desc="novel view")):
            ph = 2 * math.pi * k / max(1, n - 1)
            cam = moved_camera(base, args.sway * math.sin(ph), 0.4 * args.sway * math.sin(2 * ph), t, 10_000 + k)
            img = render(cam, gaussians, pipe, bg, cam_type=scene.dataset_type)["render"]
            frames.append(to8b(img))
        name = f"fixed_{want}.mp4" if args.sway == 0 else f"novel_view_{want}.mp4"
        imageio.mimwrite(os.path.join(out, name), frames, fps=fps, quality=8, macro_block_size=8)
        print(f"videos written to {out}")


if __name__ == "__main__":
    main()
