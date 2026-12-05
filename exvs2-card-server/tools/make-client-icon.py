#!/usr/bin/env python3
"""Draws the EXVS2 Client icon (an original geometric "EX" mark, no game art or logos) in the web UI's VS Mobile
colours and writes src/Exvs2.Client/client.ico (16-256 px), src/Exvs2.Client/tray.png (256 px, the window/taskbar
icon) the web UI favicon (src/Exvs2.CardServer/Web/wwwroot/favicon.ico) and its header logo (wwwroot/exvs2-icon.png). Needs Pillow. Run from the repo root."""
from PIL import Image, ImageDraw

BG_TOP, BG_BOT = (10, 48, 64), (1, 14, 22)      # --brand #0a3040 down to near --bg
RING = (45, 183, 229)                            # dark-theme --accent #2db7e5
INK = (244, 251, 255)                            # --brand-ink
TEAL = (1, 156, 204)                             # #019ccc (select arrows)

def draw(size):
    s = 8  # supersample
    W = size * s
    im = Image.new("RGBA", (W, W), (0, 0, 0, 0))
    grad = Image.new("RGBA", (W, W))
    gd = ImageDraw.Draw(grad)
    for y in range(W):
        t = y / (W - 1)
        gd.line([(0, y), (W, y)], fill=tuple(int(BG_TOP[i] + (BG_BOT[i] - BG_TOP[i]) * t) for i in range(3)) + (255,))
    mask = Image.new("L", (W, W), 0)
    r = int(W * 0.2)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, W - 1, W - 1], radius=r, fill=255)
    im.paste(grad, (0, 0), mask)
    d = ImageDraw.Draw(im)
    bw = max(s, int(W * (0.06 if size <= 24 else 0.045)))
    d.rounded_rectangle([bw // 2, bw // 2, W - 1 - bw // 2, W - 1 - bw // 2], radius=r - bw // 2, outline=RING + (255,), width=bw)
    # letters on a 100-unit grid
    u = W / 100.0
    def R(x0, y0, x1, y1, c=INK):
        d.rectangle([x0 * u, y0 * u, x1 * u, y1 * u], fill=c + (255,))
    st = 11 if size >= 32 else 13          # stroke, thicker when tiny
    top, bot = 26, 74
    # E
    ex0, ex1 = 16, 44
    R(ex0, top, ex0 + st, bot)
    R(ex0, top, ex1, top + st)
    R(ex0, (top + bot) / 2 - st / 2, ex1 - 4, (top + bot) / 2 + st / 2)
    R(ex0, bot - st, ex1, bot)
    # X
    x0, x1 = 50, 84
    k = st * 0.72
    d.polygon([(x0 * u, top * u), ((x0 + k * 1.4) * u, top * u), (x1 * u, bot * u), ((x1 - k * 1.4) * u, bot * u)], fill=TEAL + (255,))
    d.polygon([(x1 * u, top * u), ((x1 - k * 1.4) * u, top * u), (x0 * u, bot * u), ((x0 + k * 1.4) * u, bot * u)], fill=INK + (255,))
    return im.resize((size, size), Image.LANCZOS)

sizes = [16, 24, 32, 48, 64, 128, 256]
imgs = {n: draw(n) for n in sizes}
big = imgs[256]
big.save("src/Exvs2.Client/client.ico", format="ICO", sizes=[(n, n) for n in sizes], append_images=[imgs[n] for n in sizes[:-1]])
big.save("src/Exvs2.Client/tray.png")
big.save("src/Exvs2.CardServer/Web/wwwroot/exvs2-icon.png")   # [2026-11-23] the VS Mobile look's top-left logo (same file as tray.png)
big.save("src/Exvs2.CardServer/Web/wwwroot/favicon.ico", format="ICO", sizes=[(16, 16), (32, 32), (48, 48)], append_images=[imgs[16], imgs[32], imgs[48]])
# preview sheet (not shipped)
sheet = Image.new("RGBA", (sum(sizes) + 10 * len(sizes), 266), (232, 244, 248, 255))
x = 5
for n in sizes:
    sheet.paste(imgs[n], (x, 5), imgs[n]); x += n + 10
sheet.save("/tmp/client-icon-preview.png")
print("ok")
