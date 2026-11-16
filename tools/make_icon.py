"""Renders the Meta Editor application icon.

A document sheet with three "name: value" rows; the middle value is highlighted
as the field being edited. Small sizes use a simplified drawing so they stay crisp.

Usage: python make_icon.py <output-directory>
Requires: Pillow
"""

import os
import sys

from PIL import Image, ImageDraw

ACCENT = (23, 105, 140, 255)       # petrol blue
ACCENT_SOFT = (23, 105, 140, 40)
PAPER = (250, 250, 248, 255)
PAPER_EDGE = (150, 156, 166, 255)
FOLD = (226, 229, 234, 255)
INK = (88, 94, 104, 255)
INK_LIGHT = (196, 201, 209, 255)

SS = 4  # supersampling factor


def rounded(draw, box, radius, fill=None, outline=None, width=1):
    draw.rounded_rectangle([int(v * SS) for v in box], radius=radius * SS, fill=fill, outline=outline, width=width * SS)


def page_shape(draw, x0, y0, x1, y1, fold, radius, fill):
    """Rounded rectangle with the top-right corner cut off diagonally."""
    draw.rounded_rectangle([x0 * SS, y0 * SS, x1 * SS, y1 * SS], radius=radius * SS, fill=fill)
    draw.polygon([((x1 - fold) * SS, (y0 - 2) * SS), ((x1 + 2) * SS, (y0 - 2) * SS), ((x1 + 2) * SS, (y0 + fold) * SS)],
                 fill=(0, 0, 0, 0))


def sheet(draw, x0, y0, x1, y1, fold, radius, edge):
    """Paper with a uniform outline and a folded top-right corner."""
    page_shape(draw, x0, y0, x1, y1, fold, radius, PAPER_EDGE)
    # The diagonal cut of the inner shape moves by edge * (sqrt(2) - 1) to keep the border even.
    inset_fold = fold + edge * 0.41
    page_shape(draw, x0 + edge, y0 + edge, x1 - edge, y1 - edge, inset_fold - edge, max(1, radius - edge), PAPER)
    # Folded flap.
    flap = [((x1 - fold) * SS, y0 * SS), ((x1 - fold) * SS, (y0 + fold) * SS), (x1 * SS, (y0 + fold) * SS)]
    draw.polygon(flap, fill=PAPER_EDGE)
    inner = [((x1 - fold + edge) * SS, (y0 + edge * 2.4) * SS),
             ((x1 - fold + edge) * SS, (y0 + fold - edge) * SS),
             ((x1 - edge * 2.4) * SS, (y0 + fold - edge) * SS)]
    draw.polygon(inner, fill=FOLD)


def detailed(size):
    img = Image.new("RGBA", (256 * SS, 256 * SS), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    sheet(d, 40, 16, 216, 240, fold=52, radius=14, edge=5)
    # rows: label (short, dark) + value (long, light); middle value is the edited field
    rows = [(92, False), (138, True), (184, False)]
    for y, active in rows:
        rounded(d, (64, y - 7, 100, y + 7), 7, fill=INK)
        if active:
            rounded(d, (110, y - 17, 196, y + 17), 9, fill=ACCENT_SOFT, outline=ACCENT, width=5)
            rounded(d, (122, y - 6, 166, y + 6), 6, fill=ACCENT)
            d.rectangle([174 * SS, (y - 11) * SS, 179 * SS, (y + 11) * SS], fill=ACCENT)  # caret
        else:
            rounded(d, (110, y - 7, 186, y + 7), 7, fill=INK_LIGHT)
    return img.resize((size, size), Image.LANCZOS)


def simple(size):
    img = Image.new("RGBA", (256 * SS, 256 * SS), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    sheet(d, 36, 12, 220, 244, fold=64, radius=16, edge=12)
    rounded(d, (66, 112, 190, 160), 14, fill=ACCENT)
    rounded(d, (66, 186, 150, 210), 12, fill=INK_LIGHT)
    return img.resize((size, size), Image.LANCZOS)


def main():
    out = sys.argv[1] if len(sys.argv) > 1 else "."
    os.makedirs(out, exist_ok=True)
    sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
    images = [simple(s) if s <= 24 else detailed(s) for s in sizes]
    images[-1].save(os.path.join(out, "AppIcon.ico"), sizes=[(s, s) for s in sizes], append_images=images[:-1])
    detailed(256).save(os.path.join(out, "AppIcon-256.png"))
    detailed(64).save(os.path.join(out, "AppIcon-64.png"))
    simple(24).resize((96, 96), Image.NEAREST).save(os.path.join(out, "preview-24x.png"))


if __name__ == "__main__":
    main()
