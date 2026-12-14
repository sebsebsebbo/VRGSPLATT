"""
Neon UI art for the VRGSPLATT capture apps (PICO + Quest), in the style of the VRGSPLATT logo:
dark navy glass panels, cyan -> purple neon frames with notched corners, magenta/orange accents,
Montserrat ExtraBold lettering.

    python make_ui_art.py <fonts dir> <out dir>

Every image is straight-alpha RGBA. Canvas units in Unity are millimetres; textures are drawn at
SCALE px per mm so they stay sharp at ~1.2 m viewing distance.
"""
import math
import os
import sys

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

SCALE = 1.5
CYAN = (40, 230, 255)
TEAL = (40, 255, 200)
PURPLE = (170, 90, 255)
MAGENTA = (255, 60, 220)
ORANGE = (255, 150, 60)
RED = (255, 60, 80)
GREEN = (60, 255, 140)
NAVY = (7, 11, 30)

FONTS, OUT = sys.argv[1], sys.argv[2]
os.makedirs(OUT, exist_ok=True)


def font(weight, size_mm):
    return ImageFont.truetype(os.path.join(FONTS, f"Montserrat-{weight}.ttf"), int(size_mm * SCALE))


def px(v):
    return int(round(v * SCALE))


class Neon:
    """Accumulates neon light (additive) over an optional translucent fill, then exports RGBA."""

    def __init__(self, w_mm, h_mm):
        self.w, self.h = px(w_mm), px(h_mm)
        self.light = np.zeros((self.h, self.w, 3), np.float32)
        self.fill = np.zeros((self.h, self.w, 4), np.float32)

    def mask(self):
        return Image.new("L", (self.w, self.h), 0)

    def add(self, mask, color, core=1.0, glow=(22, 7), glow_gain=(0.55, 0.9), whiten=0.55, gradient=None):
        """Light a 1-channel mask: wide + tight blurred glow plus a bright, slightly whitened core."""
        m = np.asarray(mask, np.float32) / 255.0
        col = np.ones((self.h, self.w, 3), np.float32) * (np.array(color, np.float32) / 255.0)
        if gradient is not None:  # horizontal gradient between two colours
            t = np.linspace(0, 1, self.w, dtype=np.float32)[None, :, None]
            a, b = (np.array(c, np.float32) / 255.0 for c in gradient)
            col = (a * (1 - t) + b * t) * np.ones((self.h, 1, 1), np.float32)
        for radius, gain in zip(glow, glow_gain):
            g = np.asarray(mask.filter(ImageFilter.GaussianBlur(px(radius / 1.5))), np.float32) / 255.0
            self.light += col * g[..., None] * gain
        core_col = col * (1 - whiten) + whiten
        self.light += core_col * m[..., None] * core

    def panel(self, x, y, w, h, r, alpha=0.82):
        m = self.mask()
        ImageDraw.Draw(m).rounded_rectangle([px(x), px(y), px(x + w), px(y + h)], px(r), fill=255)
        a = np.asarray(m, np.float32)[..., None] / 255.0 * alpha
        navy = np.array(NAVY, np.float32) / 255.0
        self.fill[..., :3] = self.fill[..., :3] * (1 - a) + navy * a
        self.fill[..., 3:] = self.fill[..., 3:] * (1 - a) + a

    def save(self, name):
        light = self.light
        la = np.clip(light.max(axis=2, keepdims=True), 0, 1)
        fa = self.fill[..., 3:]
        alpha = np.clip(fa + la * (1 - fa), 0, 1)
        rgb = self.fill[..., :3] * fa + np.clip(light, 0, 1)
        rgb = np.where(alpha > 1e-4, rgb / np.maximum(alpha, 1e-4), 0)
        img = np.concatenate([np.clip(rgb, 0, 1), alpha], axis=2)
        Image.fromarray((img * 255 + 0.5).astype(np.uint8), "RGBA").save(os.path.join(OUT, name + ".png"))
        print("wrote", name, self.w, "x", self.h)


def frame_lines(d, x, y, w, h, r, width, notch=True):
    """Logo-style frame: rounded outline plus an inner line broken into corner brackets."""
    d.rounded_rectangle([px(x), px(y), px(x + w), px(y + h)], px(r), outline=255, width=px(width))
    if not notch:
        return
    i, L = 9, min(w, h) * 0.18
    for cx, cy, sx, sy in ((x + i, y + i, 1, 1), (x + w - i, y + i, -1, 1), (x + i, y + h - i, 1, -1), (x + w - i, y + h - i, -1, -1)):
        d.line([px(cx), px(cy + sy * L), px(cx), px(cy + sy * 6), px(cx + sx * 6), px(cy), px(cx + sx * L), px(cy)],
               fill=255, width=px(width * 0.6), joint="curve")
    # side ticks, like the logo's frame details
    for yy in (y + h * 0.45, y + h * 0.55):
        d.line([px(x + i), px(yy), px(x + i), px(yy + 4)], fill=255, width=px(width * 0.6))
        d.line([px(x + w - i), px(yy), px(x + w - i), px(yy + 4)], fill=255, width=px(width * 0.6))


def text_mask(n, txt, f, cx, cy, anchor="mm", tracking=0.0):
    m = n.mask()
    d = ImageDraw.Draw(m)
    if tracking == 0:
        d.text((px(cx), px(cy)), txt, font=f, fill=255, anchor=anchor)
        return m
    widths = [d.textlength(c, font=f) for c in txt]
    total = sum(widths) + px(tracking) * (len(txt) - 1)
    x = px(cx) - total / 2
    for c, wdt in zip(txt, widths):
        d.text((x, px(cy)), c, font=f, fill=255, anchor="lm")
        x += wdt + px(tracking)
    return m


def sparkle(d, x, y, s):
    d.polygon([(px(x), px(y - s)), (px(x + s * 0.22), px(y - s * 0.22)), (px(x + s), px(y)), (px(x + s * 0.22), px(y + s * 0.22)),
               (px(x), px(y + s)), (px(x - s * 0.22), px(y + s * 0.22)), (px(x - s), px(y)), (px(x - s * 0.22), px(y - s * 0.22))], fill=255)


# ---------------------------------------------------------------- home panel (1000 x 660 mm)
W, H = 1000, 660
n = Neon(W, H)
n.panel(20, 20, W - 40, H - 40, 30)
m = n.mask(); frame_lines(ImageDraw.Draw(m), 20, 20, W - 40, H - 40, 30, 4)
n.add(m, CYAN, gradient=(CYAN, PURPLE))
n.add(text_mask(n, "VRGSPLATT", font("ExtraBold", 74), W / 2, 92, tracking=3), CYAN, glow=(26, 8), glow_gain=(0.7, 1.0), whiten=0.7,
      gradient=(TEAL, CYAN))
n.add(text_mask(n, "VR HEADSET GAUSSIAN SPLATTING", font("Bold", 25), W / 2, 152, tracking=2), MAGENTA, glow=(16, 5), whiten=0.45)
m = n.mask(); d = ImageDraw.Draw(m)
for x, y, s in ((150, 70, 14), (860, 120, 10), (905, 60, 7), (95, 150, 7)):
    sparkle(d, x, y, s)
n.add(m, ORANGE, glow=(10, 4), whiten=0.5)
m = n.mask(); d = ImageDraw.Draw(m)
d.line([px(120), px(185), px(W - 120), px(185)], fill=255, width=px(1.6))
n.add(m, PURPLE, glow=(8, 3), glow_gain=(0.4, 0.6), whiten=0.3)
n.save("home_panel")

# ---------------------------------------------------------------- compact recording strip (920 x 200 mm)
W, H = 920, 200
n = Neon(W, H)
n.panel(10, 10, W - 20, H - 20, 24, alpha=0.78)
m = n.mask(); frame_lines(ImageDraw.Draw(m), 10, 10, W - 20, H - 20, 24, 3.2, notch=False)
n.add(m, CYAN, gradient=(CYAN, PURPLE), glow=(16, 6))
m = n.mask(); d = ImageDraw.Draw(m)
for xx in (20, W - 20):  # end caps
    d.line([px(xx), px(H / 2 - 30), px(xx), px(H / 2 + 30)], fill=255, width=px(3))
n.add(m, MAGENTA, glow=(10, 4))
n.save("strip_panel")


# ---------------------------------------------------------------- mode cards (420 x 300 mm), two looks each
def room_icon(d, cx, cy, s):
    """Wireframe room in perspective, like the room inside the logo's headset."""
    f, b = s, s * 0.55
    front = [(cx - f, cy - f * 0.75), (cx + f, cy - f * 0.75), (cx + f, cy + f * 0.75), (cx - f, cy + f * 0.75)]
    back = [(cx - b + 10, cy - b * 0.75 - 12), (cx + b + 10, cy - b * 0.75 - 12), (cx + b + 10, cy + b * 0.75 - 12), (cx - b + 10, cy + b * 0.75 - 12)]
    P = lambda p: (px(p[0]), px(p[1]))
    for poly in (front, back):
        d.line([P(p) for p in poly + [poly[0]]], fill=255, width=px(2.4), joint="curve")
    for a, c in zip(front, back):
        d.line([P(a), P(c)], fill=255, width=px(2.0))
    # doorway + window on the back wall
    d.rectangle([px(cx - b * 0.5 + 10), px(cy - b * 0.2 - 12), px(cx - b * 0.1 + 10), px(cy + b * 0.75 - 12)], outline=255, width=px(1.6))
    d.rectangle([px(cx + b * 0.2 + 10), px(cy - b * 0.45 - 12), px(cx + b * 0.75 + 10), px(cy - 12)], outline=255, width=px(1.6))


def burst_icon(d, cx, cy, s, rnd):
    """Particle burst + circular time arrow."""
    r = s * 0.9
    d.arc([px(cx - r), px(cy - r), px(cx + r), px(cy + r)], 200, 500, fill=255, width=px(3))
    ang = math.radians(500 - 360)
    ax, ay = cx + r * math.cos(ang), cy + r * math.sin(ang)
    d.polygon([(px(ax + 10), px(ay - 4)), (px(ax - 6), px(ay - 12)), (px(ax - 2), px(ay + 10))], fill=255)
    for _ in range(70):
        a = rnd.uniform(0, 2 * math.pi)
        rr = rnd.uniform(0.15, 0.75) * s
        dot = rnd.uniform(1.2, 3.2)
        x, y = cx + rr * math.cos(a), cy + rr * math.sin(a)
        d.ellipse([px(x - dot), px(y - dot), px(x + dot), px(y + dot)], fill=255)
    sparkle(d, cx + s * 0.05, cy - s * 0.05, s * 0.22)


rnd = __import__("random").Random(7)
for key, title, sub, col, grad in (("scan", "SCAN", "still scene  >  3D splat", CYAN, (TEAL, CYAN)),
                                   ("4d", "4D", "moving scene  >  4D splat", MAGENTA, (MAGENTA, ORANGE))):
    for state in ("on", "off"):
        W, H = 420, 300
        n = Neon(W, H)
        on = state == "on"
        n.panel(12, 12, W - 24, H - 24, 22, alpha=0.55 if on else 0.4)
        m = n.mask(); frame_lines(ImageDraw.Draw(m), 12, 12, W - 24, H - 24, 22, 3.6 if on else 2.0)
        n.add(m, col, gradient=grad, core=1.0 if on else 0.45, glow_gain=(0.75, 1.0) if on else (0.15, 0.3))
        m = n.mask(); d = ImageDraw.Draw(m)
        if key == "scan":
            room_icon(d, W / 2, 112, 62)
        else:
            burst_icon(d, W / 2, 110, 70, __import__("random").Random(3))
        n.add(m, col, gradient=grad, core=1.0 if on else 0.4, glow_gain=(0.6, 0.9) if on else (0.1, 0.25), whiten=0.5)
        n.add(text_mask(n, title, font("ExtraBold", 50), W / 2, 214, tracking=3), col, core=1.0 if on else 0.45,
              glow_gain=(0.7, 1.0) if on else (0.1, 0.25), whiten=0.7 if on else 0.2)
        n.add(text_mask(n, sub.upper(), font("SemiBold", 17), W / 2, 256, tracking=1.2), (220, 225, 255), core=0.85 if on else 0.4,
              glow=(6, 2), glow_gain=(0.15, 0.25), whiten=0.2)
        n.save(f"card_{key}_{state}")


# ---------------------------------------------------------------- controller button badges (pill 140 x 64 mm, round 64 x 64 mm)
BADGE_SCALE = 6.0  # px per mm: badges are small in view, so draw them much finer than the panels


def badge(name, label, w, col):
    """Solid neon pill with dark lettering: reads clearly at a glance (the earlier glowing letters smeared).
    A soft glow only outside the pill, never over the label."""
    s = BADGE_SCALE
    W, H = int(round(w * s)), int(round(64 * s))
    img = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    box = [6 * s, 6 * s, W - 6 * s, H - 6 * s]
    glow = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    ImageDraw.Draw(glow).rounded_rectangle(box, 26 * s, fill=col + (150,))
    img.alpha_composite(glow.filter(ImageFilter.GaussianBlur(3.5 * s)))
    fill = tuple(int(c * 0.82 + 255 * 0.18) for c in col)  # slightly whitened, like the neon cores
    d = ImageDraw.Draw(img)
    d.rounded_rectangle(box, 26 * s, fill=fill + (255,))
    f = ImageFont.truetype(os.path.join(FONTS, "Montserrat-ExtraBold.ttf"), int((30 if len(label) <= 3 else 23) * s))
    d.text((W / 2, H / 2 + 1 * s), label, font=f, fill=NAVY + (255,), anchor="mm")
    img.save(os.path.join(OUT, name + ".png"))
    print("wrote", name, W, "x", H)


badge("btn_trigger", "TRIGGER", 150, CYAN)
badge("btn_a", "A/X", 100, TEAL)
badge("btn_b", "B/Y", 100, MAGENTA)
badge("btn_stick", "STICK", 118, PURPLE)
badge("btn_grip", "GRIP", 100, ORANGE)

# ---------------------------------------------------------------- small parts (white-cored, tinted in Unity)
n = Neon(46, 46)
m = n.mask(); ImageDraw.Draw(m).ellipse([px(13), px(13), px(33), px(33)], fill=255)
n.add(m, RED, glow=(10, 4), glow_gain=(0.8, 1.0), whiten=0.3)
n.save("rec_dot")

n = Neon(22, 40)  # meter segment: white so Unity can tint it green/yellow/red
m = n.mask(); ImageDraw.Draw(m).rounded_rectangle([px(7), px(6), px(15), px(34)], px(3), fill=255)
n.add(m, (255, 255, 255), glow=(6, 2), glow_gain=(0.35, 0.6), whiten=0.0)
n.save("meter_seg")

n = Neon(400, 40)  # progress bar track + fill (fill is tinted + scaled in Unity)
m = n.mask(); ImageDraw.Draw(m).rounded_rectangle([px(8), px(12), px(392), px(28)], px(8), outline=255, width=px(1.8))
n.add(m, PURPLE, glow=(6, 2), glow_gain=(0.3, 0.5), whiten=0.2)
n.save("bar_track")
n = Neon(400, 40)
m = n.mask(); ImageDraw.Draw(m).rounded_rectangle([px(12), px(15), px(388), px(25)], px(5), fill=255)
n.add(m, (255, 255, 255), glow=(7, 2), glow_gain=(0.4, 0.6), whiten=0.0)
n.save("bar_fill")

# countdown ring (360 x 360 mm)
n = Neon(360, 360)
n.panel(60, 60, 240, 240, 120, alpha=0.6)
m = n.mask(); d = ImageDraw.Draw(m)
d.ellipse([px(60), px(60), px(300), px(300)], outline=255, width=px(5))
for k in range(24):
    a = 2 * math.pi * k / 24
    d.line([px(180 + 140 * math.cos(a)), px(180 + 140 * math.sin(a)), px(180 + 152 * math.cos(a)), px(180 + 152 * math.sin(a))],
           fill=255, width=px(3))
n.add(m, MAGENTA, gradient=(MAGENTA, ORANGE), glow=(24, 8), glow_gain=(0.7, 1.0))
n.save("countdown_ring")

# soft glow behind live text (tinted in Unity)
n = Neon(200, 60)
m = n.mask(); ImageDraw.Draw(m).rounded_rectangle([px(40), px(22), px(160), px(38)], px(8), fill=255)
n.add(m, (255, 255, 255), core=0.0, glow=(22, 12), glow_gain=(0.5, 0.4), whiten=0.0)
n.save("text_glow")
