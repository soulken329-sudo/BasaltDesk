"""Draw the launcher icon: three basalt columns, lava seams with rim light, embers."""
import math
import random
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter

S = 2048          # supersample canvas, downscaled for antialiasing
OUT_ICO = Path(__file__).resolve().parents[1] / "qwen4-basalt.ico"
OUT_PNG = OUT_ICO.with_name("qwen4-basalt-preview.png")

img = Image.new("RGBA", (S, S), (0, 0, 0, 0))

# --- background tile: near-black vertical gradient inside a rounded square ---
grad = Image.new("RGBA", (S, S))
top, bottom = (24, 27, 35, 255), (8, 9, 13, 255)
px = grad.load()
for y in range(S):
    t = y / S
    row = (int(top[0] + (bottom[0] - top[0]) * t), int(top[1] + (bottom[1] - top[1]) * t),
           int(top[2] + (bottom[2] - top[2]) * t), 255)
    for x in range(S):
        px[x, y] = row
mask = Image.new("L", (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle([44, 44, S - 44, S - 44], radius=380, fill=255)
img.paste(grad, (0, 0), mask)

draw = ImageDraw.Draw(img)
draw.rounded_rectangle([44, 44, S - 44, S - 44], radius=380, outline=(70, 78, 94, 70), width=6)

# --- lava ground glow ---
glow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
gd = ImageDraw.Draw(glow)
gd.ellipse([280, 1520, 1768, 1800], fill=(255, 105, 25, 130))
glow = glow.filter(ImageFilter.GaussianBlur(70))
img.alpha_composite(glow)

# --- three hexagonal basalt columns ---
BOTTOM = 1600
RX, RY = 215, 78
COLS = [(430, 570), (1024, 460), (1618, 600)]   # (center x, top-face center y)
TOP_FILL = (92, 100, 118)
FACE_SHADES = [(44, 49, 60), (34, 38, 47), (26, 29, 37)]


def hex_points(cx, cy, rx, ry):
    return [(cx - rx, cy), (cx - rx / 2, cy - ry), (cx + rx / 2, cy - ry),
            (cx + rx, cy), (cx + rx / 2, cy + ry), (cx - rx / 2, cy + ry)]


rng = random.Random(11)
cracks = Image.new("RGBA", (S, S), (0, 0, 0, 0))
cd = ImageDraw.Draw(cracks)

for (cx, ty) in COLS:
    draw.polygon([(cx - RX, ty), (cx - RX / 2, ty + RY), (cx - RX / 2, BOTTOM), (cx - RX, BOTTOM)],
                 fill=FACE_SHADES[0])
    draw.polygon([(cx - RX / 2, ty + RY), (cx + RX / 2, ty + RY), (cx + RX / 2, BOTTOM), (cx - RX / 2, BOTTOM)],
                 fill=FACE_SHADES[1])
    draw.polygon([(cx + RX / 2, ty + RY), (cx + RX, ty), (cx + RX, BOTTOM), (cx + RX / 2, BOTTOM)],
                 fill=FACE_SHADES[2])
    draw.polygon(hex_points(cx, ty, RX, RY), fill=TOP_FILL, outline=(120, 130, 150), width=5)
    draw.line([(cx - RX, ty), (cx - RX / 2, ty - RY), (cx + RX / 2, ty - RY)],
              fill=(160, 172, 196), width=6)

    # subtle striations
    for i in range(1, 6):
        yy = ty + RY + (BOTTOM - ty - RY) * i / 6
        draw.line([(cx - RX + 10, yy), (cx + RX - 10, yy)], fill=(0, 0, 0, 70), width=5)

    # orange rim light on the edges facing the lava seams
    rim = (255, 130, 40, 190)
    draw.line([(cx - RX + 3, ty + RY + 40), (cx - RX + 3, BOTTOM - 20)], fill=rim, width=9)
    draw.line([(cx + RX - 3, ty + RY + 40), (cx + RX - 3, BOTTOM - 20)], fill=rim, width=9)

    # branching lava cracks on faces
    for _ in range(3):
        x0 = cx + rng.randint(-90, 90)
        y0 = rng.randint(ty + 260, BOTTOM - 160)
        pts = [(x0, y0)]
        for _ in range(3):
            pts.append((pts[-1][0] + rng.randint(-80, 80), pts[-1][1] + rng.randint(70, 140)))
        cd.line(pts, fill=(255, 115, 25, 240), width=12)
        cd.line(pts, fill=(255, 205, 95, 255), width=5)

# full-height lava seams between columns
for sx in (430 + RX + 10, 1024 + RX + 10):
    cd.line([(sx, 520), (sx, BOTTOM + 40)], fill=(255, 105, 20, 235), width=18)
    cd.line([(sx, 520), (sx, BOTTOM + 40)], fill=(255, 210, 105, 255), width=7)

# embers drifting above the columns
for _ in range(26):
    ex = rng.randint(260, 1790)
    ey = rng.randint(320, 760)
    r = rng.randint(6, 16)
    a = rng.randint(120, 235)
    cd.ellipse([ex - r, ey - r, ex + r, ey + r], fill=(255, 150, 45, a))

# bake glow: blur, composite twice, then sharp cores
glowlayer = cracks.filter(ImageFilter.GaussianBlur(30))
img.alpha_composite(glowlayer)
img.alpha_composite(glowlayer)
img.alpha_composite(cracks)

final = img.resize((512, 512), Image.LANCZOS)
final.save(OUT_PNG)
final.save(OUT_ICO, sizes=[(256, 256), (128, 128), (64, 64), (48, 48), (32, 32), (16, 16)])
print("icon written:", OUT_ICO)
