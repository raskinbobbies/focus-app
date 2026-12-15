"""Build src/Focus/Assets/Focus.ico from the SVG sources next to it.

    python tools/make_ico.py            (needs Pillow: pip install pillow)

Each size is drawn from the SVG meant for it, so the small sizes are their own drawing, not a
shrunk large one (see docs/UI_PLAN.md, "Icon"):
    Focus-16.svg  -> 16, 24     (edges on multiples of 32 units: whole pixels at both sizes)
    Focus-20.svg  -> 20
    Focus.svg     -> 32, 40, 48, 64, 256

Only the SVG subset these files use is understood: <rect> (x, y, width, height, rx, fill, stroke,
stroke-width), <circle> (cx, cy, r, fill) and a <linearGradient> fill in bounding-box units.
Shapes are drawn supersampled and box-filtered down, which is exact area coverage.
"""

import io
import struct
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

from PIL import Image, ImageDraw

ASSETS = Path(__file__).resolve().parent.parent / "src" / "Focus" / "Assets"
SOURCES = {16: "Focus-16.svg", 20: "Focus-20.svg", 24: "Focus-16.svg",
           32: "Focus.svg", 40: "Focus.svg", 48: "Focus.svg", 64: "Focus.svg", 256: "Focus.svg"}
NS = "{http://www.w3.org/2000/svg}"


def color(value):
    value = value.lstrip("#")
    return tuple(int(value[i:i + 2], 16) for i in (0, 2, 4)) + (255,)


def gradient_image(grad, box, scale, size):
    """A canvas-sized image of a linearGradient (objectBoundingBox units) over box."""
    stops = [(float(s.get("offset")), color(s.get("stop-color"))) for s in grad.iter(NS + "stop")]
    x, y, w, h = (v * scale for v in box)
    x1, y1, x2, y2 = (float(grad.get(k, d)) for k, d in (("x1", 0), ("y1", 0), ("x2", 1), ("y2", 0)))
    if x1 != x2:
        sys.exit("only vertical gradients (x1 = x2) are supported")
    img = Image.new("RGBA", (size, size))
    px = img.load()
    for row in range(size):
        t = ((row + 0.5 - y) / h - y1) / (y2 - y1) if h else 0
        t = min(max(t, stops[0][0]), stops[-1][0])
        for (o0, c0), (o1, c1) in zip(stops, stops[1:]):
            if o0 <= t <= o1:
                f = (t - o0) / (o1 - o0) if o1 > o0 else 0
                c = tuple(round(a + (b - a) * f) for a, b in zip(c0, c1))
                break
        for col in range(size):
            px[col, row] = c
    return img


def rounded(mask, x, y, w, h, r, scale, fill):
    if w <= 0 or h <= 0:
        return
    box = [x * scale, y * scale, (x + w) * scale - 1, (y + h) * scale - 1]
    ImageDraw.Draw(mask).rounded_rectangle(box, radius=max(r, 0) * scale, fill=fill)


def render(svg_path, size):
    root = ET.parse(svg_path).getroot()
    view = [float(v) for v in root.get("viewBox").split()]
    big = size * max(8, -(-1024 // size))  # supersample to at least 1024 px
    scale = big / view[2]
    grads = {g.get("id"): g for g in root.iter(NS + "linearGradient")}
    canvas = Image.new("RGBA", (big, big))

    def paint(fill, box):
        if fill.startswith("url(#"):
            return gradient_image(grads[fill[5:-1]], box, scale, big)
        return Image.new("RGBA", (big, big), color(fill))

    for el in root:
        tag = el.tag.replace(NS, "")
        mask = Image.new("L", (big, big), 0)
        if tag == "rect":
            x, y, w, h = (float(el.get(k)) for k in ("x", "y", "width", "height"))
            r = float(el.get("rx", 0))
            fill, stroke = el.get("fill", "#000000"), el.get("stroke")
            if fill != "none":
                rounded(mask, x, y, w, h, r, scale, 255)
                canvas.alpha_composite(Image.composite(paint(fill, (x, y, w, h)), Image.new("RGBA", (big, big)), mask))
                mask = Image.new("L", (big, big), 0)
            if stroke:
                s = float(el.get("stroke-width", 1)) / 2
                rounded(mask, x - s, y - s, w + 2 * s, h + 2 * s, r + s, scale, 255)
                rounded(mask, x + s, y + s, w - 2 * s, h - 2 * s, r - s, scale, 0)
                canvas.alpha_composite(Image.composite(paint(stroke, (x, y, w, h)), Image.new("RGBA", (big, big)), mask))
        elif tag == "circle":
            cx, cy, r = (float(el.get(k)) * scale for k in ("cx", "cy", "r"))
            ImageDraw.Draw(mask).ellipse([cx - r, cy - r, cx + r - 1, cy + r - 1], fill=255)
            canvas.alpha_composite(Image.composite(paint(el.get("fill"), (0, 0, 0, 0)), Image.new("RGBA", (big, big)), mask))
        elif tag != "defs":
            sys.exit(f"unsupported element <{tag}> in {svg_path.name}")
    return canvas.resize((size, size), Image.BOX)


def bmp_frame(img):
    """A 32-bit DIB icon frame (BGRA rows bottom-up, then the 1-bit AND mask)."""
    w, h = img.size
    header = struct.pack("<IiiHHIIiiII", 40, w, h * 2, 1, 32, 0, 0, 0, 0, 0, 0)
    px = img.load()
    rows = bytearray()
    mask = bytearray()
    stride = ((w + 31) // 32) * 4
    for y in range(h - 1, -1, -1):
        bits = bytearray(stride)
        for x in range(w):
            r, g, b, a = px[x, y]
            rows += bytes((b, g, r, a))
            if a == 0:
                bits[x // 8] |= 0x80 >> (x % 8)
        mask += bits
    return header + rows + mask


def main():
    frames = []
    for size, name in SOURCES.items():
        img = render(ASSETS / name, size)
        if size >= 256:
            buf = io.BytesIO()
            img.save(buf, "PNG")
            data = buf.getvalue()
        else:
            data = bmp_frame(img)
        frames.append((size, data))
        if "--preview" in sys.argv:  # --preview DIR: also save each size as a PNG there
            img.save(Path(sys.argv[sys.argv.index("--preview") + 1]) / f"focus-{size}.png")
    out = bytearray(struct.pack("<HHH", 0, 1, len(frames)))
    offset = 6 + 16 * len(frames)
    for size, data in frames:
        dim = 0 if size >= 256 else size
        out += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    for _, data in frames:
        out += data
    (ASSETS / "Focus.ico").write_bytes(out)
    print(f"wrote {ASSETS / 'Focus.ico'} ({len(out)} bytes, sizes {', '.join(map(str, SOURCES))})")


if __name__ == "__main__":
    main()
