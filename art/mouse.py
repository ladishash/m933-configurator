# Draws configurator/mouse.png, the mouse shown in the app: an original picture, computed from the shapes below.
# Needs Python with numpy and Pillow.  Usage: python art/mouse.py configurator/mouse.png
import sys
import numpy as np
from PIL import Image

W, H, S = 205, 383, 6            # final size, and how much larger it is computed (then scaled down)
CX = 104.0                       # middle of the body; the side buttons stick out on the left
yy, xx = np.mgrid[0:H * S, 0:W * S].astype(np.float64)
x, y = (xx + .5) / S, (yy + .5) / S


def smooth(points, at):
    """Smooth curve through (position, value) points (monotone cubic)."""
    p, v = (np.array(a, float) for a in zip(*points))
    d = np.diff(v) / np.diff(p)
    m = np.concatenate([[d[0]], np.where(d[:-1] * d[1:] > 0, 2 * d[:-1] * d[1:] / (d[:-1] + d[1:] + 1e-12), 0), [d[-1]]])
    i = np.clip(np.searchsorted(p, at) - 1, 0, len(p) - 2)
    h = p[i + 1] - p[i]
    t = np.clip((at - p[i]) / h, 0, 1)
    return ((2*t**3 - 3*t**2 + 1) * v[i] + (t**3 - 2*t**2 + t) * h * m[i] + (3*t**2 - 2*t**3) * v[i + 1] + (t**3 - t**2) * h * m[i + 1])


def cover(d):
    """Signed distance (inside is negative) to coverage 0..1, one computed pixel soft."""
    return np.clip(.5 - d * S, 0, 1)


def box(cx, cy, hw, hh, r):
    qx, qy = np.abs(x - cx) - hw + r, np.abs(y - cy) - hh + r
    return np.hypot(np.maximum(qx, 0), np.maximum(qy, 0)) + np.minimum(np.maximum(qx, qy), 0) - r


def over(rgb, a, colour):
    return rgb * (1 - a[..., None]) + np.asarray(colour, float) * a[..., None]


# ---- body: half width along the length, then a domed height map lit from the upper left ----
rows = (np.arange(H * S) + .5) / S
half = smooth([(0, 72), (16, 84), (50, 89.5), (105, 88.5), (165, 87), (225, 92), (285, 97), (383, 97)], rows)
FRONT, BACK = 5.0, 379.0
nose = FRONT + 9 * (np.abs(x - CX) / 82) ** 2.4                      # front edge, slightly bowed
back = np.clip((y - 236) / (BACK - 236), 0, 1)                       # 0..1 along the round back
w = half[:, None] * np.clip(1 - back ** 2.5, 1e-9, 1) ** (1 / 2.15)
u = (x - CX) / half[:, None]
body = np.maximum(np.abs(x - CX) - w, nose - y)
body = np.maximum(body, y - BACK)
corner = np.hypot(np.maximum(np.abs(x - CX) - (half[:, None] - 20), 0), np.maximum(nose + 20 - y, 0)) - 20
body = np.where((y < nose + 20) & (np.abs(x - CX) > half[:, None] - 20), np.maximum(body, corner), body)
inside = cover(body)

dome = np.clip(1 - np.abs(u) ** 2.15 - back ** 2.5, 0, 1) ** .52
length = smooth([(0, .50), (40, .68), (120, .88), (215, 1), (290, 1), (383, 1)], rows)[:, None]
front = np.clip((y - nose) / 26, 0, 1)
z = 58 * dome * length * (1 - (1 - front) ** 2.6) ** .5

# dished main buttons
for s in (-1, 1):
    z -= 5.5 * np.exp(-(((x - CX - s * 45) / 25) ** 2 + ((y - 70) / 70) ** 2))

gy, gx = np.gradient(z, 1 / S)
n = np.dstack([-gx, -gy, np.ones_like(z)])
n /= np.linalg.norm(n, axis=2, keepdims=True)


def light(d, power=None):
    d = np.array(d, float); d /= np.linalg.norm(d)
    if power is None:
        return np.clip(n @ d, 0, 1)
    hv = d + np.array([0, 0, 1.]); hv /= np.linalg.norm(hv)
    return np.clip(n @ hv, 0, 1) ** power


shade = 14 + 35 * light((-.5, -.4, .8)) + 26 * light((-.75, -.3, .55), 16) + 17 * light((.85, -.1, .45), 18) + 13 * light((0, .15, 1), 40)
rgb = np.dstack([shade, shade, shade * 1.035])

# ---- seams ----
seam_y = 171 - 15 * np.clip(np.abs(x - CX) / 84, 0, 1) ** 1.7        # where the buttons end: one shallow arc
seam = np.abs(y - seam_y)
split = np.where((y < seam_y), np.abs(x - CX), 99)
for d, width, dark in ((seam, .75, .82), (split, .75, .82)):
    rgb = over(rgb, cover(d - width) * dark, (5, 5, 6))
rgb = rgb + (np.clip(1 - np.abs(y - seam_y - 1.7) / .8, 0, 1) * 15)[..., None]        # lit lower lip of the seam
rgb = rgb + (np.where(y < seam_y, np.clip(1 - np.abs(x - CX - 1.6) / .7, 0, 1), 0) * 9)[..., None]

# ---- wheel ----
WX, WY = 104.0, 66.0
rgb = over(rgb, cover(box(WX, WY + 1, 15.5, 39, 15.5)), (24, 24, 26))
rgb = over(rgb, cover(box(WX, WY + 1, 14, 37.5, 14)), (8, 8, 9))
t = np.clip((y - WY) / 32, -1, 1)
roll = np.sqrt(np.clip(1 - t ** 2, 0, 1))
rib = .5 + .5 * np.cos(np.arcsin(t) * 26)
across = np.clip(1 - (np.abs(x - WX) / 10.5) ** 4, 0, 1)
tyre = (17 + 52 * roll ** 1.4 * (.35 + .65 * rib)) * (.55 + .45 * across)
wheel = cover(box(WX, WY, 10, 32, 7))
rgb = rgb * (1 - wheel[..., None]) + np.dstack([tyre, tyre, tyre * 1.03]) * wheel[..., None]
for s in (-1, 1):                                                    # thin red rims, the app's accent colour
    rim = cover(box(WX + s * 7.6, WY, .8, 29, .8)) * (.25 + .75 * roll)
    rgb = over(rgb, rim, (214, 30, 40))

# ---- status light behind the wheel ----
rgb = over(rgb, cover(box(WX, 121, 2.6, 7, 2.6)), (9, 9, 10))
rgb = over(rgb, cover(box(WX, 121, 1.5, 5.8, 1.5)), (92, 92, 97))

# ---- side buttons on the left ----
alpha = inside.copy()
side = np.zeros_like(alpha)
for cy, hh in ((139, 23), (190, 23)):
    edge = CX - np.interp(rows, rows, half)[:, None]
    d = np.maximum(np.maximum(edge - 5.2 - x, x - edge - 4.5), np.abs(y - cy) - hh)
    d = np.maximum(d, (np.abs(y - cy) - hh + 5) * .75 + (edge - x) * .55 - 2.6)
    gap = cover(d - 1.1)
    rgb = over(rgb, gap * inside, (6, 6, 7))
    c = cover(d)
    f = np.clip((x - edge + 5.2) / 9.7, 0, 1)
    face = 36 + 48 * np.exp(-((f - .34) / .2) ** 2) - 14 * f + 5 * np.clip(1 - np.abs(y - cy + hh - 3) / 5, 0, 1)
    rgb = rgb * (1 - c[..., None]) + np.dstack([face, face, face * 1.03]) * c[..., None]
    side = np.maximum(side, np.maximum(c, 0))
alpha = np.maximum(alpha, side)

# ---- thin rim light so the dark body reads on a dark card ----
rim = np.clip(1 - np.abs(body + 1.1) / 1.1, 0, 1) * inside * (1 - side)
rgb = rgb + (rim * (18 + 15 * np.clip(-(x - CX) / 90, 0, 1) + 10 * back))[..., None]

out = np.dstack([np.clip(rgb, 0, 255), alpha * 255])
pm = out.copy(); pm[..., :3] *= alpha[..., None]                      # average colours by coverage, so edges stay clean
small = pm.reshape(H, S, W, S, 4).mean(axis=(1, 3))
a = small[..., 3:] / 255
small[..., :3] = np.where(a > 0, small[..., :3] / np.maximum(a, 1e-6), 0)
rng = np.random.default_rng(1)
small[..., :3] += rng.normal(0, .55, (H, W, 1))                      # a trace of grain hides banding
Image.fromarray(np.clip(small + .5, 0, 255).astype(np.uint8), 'RGBA').save(sys.argv[1], optimize=True)
