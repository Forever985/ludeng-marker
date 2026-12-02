import io
import os
import struct

from PIL import Image, ImageDraw

ACCENT = (24, 95, 165, 255)
SIZES = [16, 24, 32, 48, 64, 128, 256]


def rounded(size, radius_ratio, fill):
    img = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    r = max(1, int(size * radius_ratio))
    d.rounded_rectangle([0, 0, size - 1, size - 1], radius=r, fill=fill)
    return img


def draw_icon(size):
    S = size * 8
    img = rounded(S, 0.22, ACCENT)
    layer = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(layer)

    W = (255, 255, 255, 255)
    GLOW = (255, 255, 255, 62)

    fx = lambda v: v * S

    if size >= 32:
        d.ellipse([fx(0.24), fx(0.13), fx(0.76), fx(0.47)], fill=GLOW)

    w_pole = max(2, int(S * 0.052))
    d.line([(S * 0.5, S * 0.36), (S * 0.5, S * 0.80)], fill=W, width=w_pole, joint="curve")
    d.ellipse([S * 0.5 - w_pole / 2, S * 0.80 - w_pole / 2,
               S * 0.5 + w_pole / 2, S * 0.80 + w_pole / 2], fill=W)

    d.ellipse([fx(0.31), fx(0.19), fx(0.69), fx(0.40)], fill=W)

    if size >= 32:
        d.ellipse([fx(0.415), fx(0.245), fx(0.585), fx(0.375)], fill=(250, 238, 218, 255))

    if size >= 48:
        tw = max(1, int(S * 0.020))
        for i in range(3):
            y = S * (0.865 + i * 0.048)
            d.line([(fx(0.30), y), (fx(0.70), y)], fill=(255, 255, 255, 140), width=tw)

    img.alpha_composite(layer)
    return img.resize((size, size), Image.LANCZOS)


def build(path):
    imgs = [draw_icon(s) for s in SIZES]
    blobs = []
    for im in imgs:
        b = io.BytesIO()
        im.save(b, format="PNG")
        blobs.append(b.getvalue())

    header = struct.pack("<HHH", 0, 1, len(imgs))
    entries = b""
    offset = 6 + 16 * len(imgs)
    for s, blob in zip(SIZES, blobs):
        w = 0 if s >= 256 else s
        entries += struct.pack("<BBBBHHII", w, w, 0, 0, 1, 32, len(blob), offset)
        offset += len(blob)

    with open(path, "wb") as f:
        f.write(header + entries)
        for blob in blobs:
            f.write(blob)
    print("ico written:", os.path.abspath(path), os.path.getsize(path), "bytes")


def build_png(path):
    draw_icon(256).save(path, format="PNG")
    print("png written:", os.path.abspath(path), os.path.getsize(path), "bytes")


if __name__ == "__main__":
    build("app.ico")
    build_png("app.png")