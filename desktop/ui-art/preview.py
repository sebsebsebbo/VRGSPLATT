"""Mock-ups of the home menu and the recording strip over a passthrough frame (design check only).
    python preview.py <art out dir> <fonts dir> <background jpg> <output png>"""
import sys
from PIL import Image, ImageDraw, ImageFont, ImageFilter

ART, FONTS, BG, OUT = sys.argv[1:5]
S = 1.5  # art px per mm


def art(name):
    return Image.open(f"{ART}/{name}.png").convert("RGBA")


def text(img, xy, s, size, col, weight="Bold", anchor="mm", glow=True):
    f = ImageFont.truetype(f"{FONTS}/Montserrat-{weight}.ttf", int(size * S))
    if glow:
        g = Image.new("RGBA", img.size, (0, 0, 0, 0))
        ImageDraw.Draw(g).text((xy[0] * S, xy[1] * S), s, font=f, fill=col + (200,), anchor=anchor)
        img.alpha_composite(g.filter(ImageFilter.GaussianBlur(6)))
    ImageDraw.Draw(img).text((xy[0] * S, xy[1] * S), s, font=f, fill=tuple(min(255, c + 90) for c in col) + (255,), anchor=anchor)


def home():
    p = art("home_panel")
    p.alpha_composite(art("card_scan_on"), (int(70 * S), int(205 * S)))
    p.alpha_composite(art("card_4d_off"), (int(510 * S), int(205 * S)))
    text(p, (500, 528), "15 fps stereo  ·  1280 x 1280", 18, (150, 160, 210), "SemiBold", glow=False)
    y = 590
    for x, b, label in ((215, "btn_trigger", "Start"), (480, "btn_a", "Switch mode"), (700, "btn_b", "Exit")):
        im = art(b)
        p.alpha_composite(im, (int((x - im.width / S / 2) * S), int((y - 32) * S)))
        text(p, (x + im.width / S / 2 + 12, y), label, 24, (210, 220, 255), "Bold", anchor="lm", glow=False)
    return p


def strip():
    p = art("strip_panel")
    p.alpha_composite(art("rec_dot"), (int(40 * S), int(30 * S)))
    text(p, (95, 53), "REC  4D   0:12", 34, (255, 70, 90), "ExtraBold", anchor="lm")
    text(p, (880, 53), "48 s left", 22, (170, 170, 220), "SemiBold", anchor="rm", glow=False)
    tr = art("bar_track"); fl = art("bar_fill")
    p.alpha_composite(tr.resize((int(840 * S), tr.height)), (int(40 * S), int(80 * S)))
    w = int(840 * 0.2 * S)
    fl2 = fl.resize((int(840 * S), fl.height)).crop((0, 0, w, fl.height))
    tint = Image.new("RGBA", fl2.size, (255, 60, 220, 255)); tint.putalpha(fl2.getchannel("A"))
    p.alpha_composite(tint, (int(40 * S), int(80 * S)))
    text(p, (60, 150), "148 frames   12.3 fps", 26, (40, 230, 255), "Bold", anchor="lm")
    im = art("btn_trigger"); p.alpha_composite(im, (int(640 * S), int(118 * S)))
    text(p, (795, 150), "Stop", 24, (210, 220, 255), "Bold", anchor="lm", glow=False)
    return p


bg = Image.open(BG).convert("RGBA").resize((1600, 1600))
canvas = bg.copy()
h = home(); h = h.resize((int(h.width * 0.85), int(h.height * 0.85)))
canvas.alpha_composite(h, ((1600 - h.width) // 2, 120))
s = strip(); s = s.resize((int(s.width * 0.85), int(s.height * 0.85)))
canvas.alpha_composite(s, ((1600 - s.width) // 2, 1250))
canvas.convert("RGB").resize((1000, 1000)).save(OUT, quality=90)
print("ok")
