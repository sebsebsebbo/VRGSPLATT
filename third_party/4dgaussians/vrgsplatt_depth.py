# VRGSplatt: optional depth supervision for 4DGaussians (added 2026-11-29).
#
#   VRGSPLATT_DEPTH=<dir>        depth priors: <dir>/<image stem>.npy (float16, z-depth in dataset units,
#                                0 = invalid), e.g. <dataset>/depth_prior from VRGSplatt/depth_priors.py
#   VRGSPLATT_DEPTH_W=0.05       loss weight (relative L1, clipped); x0.2 after VRGSPLATT_DEPTH_DECAY_AT
#   VRGSPLATT_DEPTH_DECAY_AT=7000
# Unset = training is unchanged.
import os
import numpy as np
import torch
import torch.nn.functional as F


class DepthPrior:
    def __init__(self, folder, names):
        self.folder = folder
        self.w = float(os.environ.get("VRGSPLATT_DEPTH_W", "0.05"))
        self.decay_at = int(os.environ.get("VRGSPLATT_DEPTH_DECAY_AT", "7000"))
        self.cache = {}
        missing = 0
        for n in names:
            p = os.path.join(folder, n + ".npy")
            if os.path.exists(p):
                self.cache[n] = torch.from_numpy(np.load(p).astype(np.float32)).cuda()
            else:
                missing += 1
        print(f"[vrgsplatt depth] {len(self.cache)} priors from {folder} (missing {missing}), weight {self.w}")

    def loss(self, names, depths, iteration):
        terms = []
        for n, d in zip(names, depths):
            prior = self.cache.get(n)
            if prior is None:
                continue
            d = d.reshape(1, 1, *d.shape[-2:])
            if d.shape[-2:] != prior.shape:
                d = F.adaptive_avg_pool2d(d, prior.shape)
            d = d[0, 0]
            m = prior > 0
            if m.sum() < 100:
                continue
            rel = (d[m] - prior[m]).abs() / prior[m]
            terms.append(rel.clamp(max=0.5).mean())
        if not terms:
            return None
        w = self.w * (0.2 if iteration >= self.decay_at else 1.0)
        return w * torch.stack(terms).mean()


def from_env(scene):
    folder = os.environ.get("VRGSPLATT_DEPTH")
    if not folder:
        return None
    names = [c.image_name for c in scene.getTrainCameras().dataset]
    return DepthPrior(folder, names)


def names_for(scene, viewpoint_cams):
    ds = scene.getTrainCameras().dataset
    out = []
    for c in viewpoint_cams:
        try:
            out.append(ds[int(c.image_name)].image_name)
        except (ValueError, IndexError, AttributeError):
            out.append(str(c.image_name))
    return out
