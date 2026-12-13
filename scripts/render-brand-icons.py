"""Render the original MuseDesktop icon family with Pillow 13.0 on Windows."""

from __future__ import annotations

import argparse
import io
import os
from pathlib import Path
import struct

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[1]


def png(image: Image.Image) -> bytes:
    out = io.BytesIO()
    image.save(out, format="PNG", optimize=True)
    return out.getvalue()


def ico(frames: dict[int, bytes]) -> bytes:
    # Explicit, complete PNG frames: PortableApps extracts the 16, 32,
    # and 256 px entries verbatim, so do not let a writer rescale them.
    entries = bytearray(struct.pack("<HHH", 0, 1, len(frames)))
    offset = 6 + 16 * len(frames)
    for size, contents in frames.items():
        dimension = size if size < 256 else 0
        entries.extend(struct.pack("<BBBBHHII", dimension, dimension, 0, 0, 1, 32,
                                   len(contents), offset))
        offset += len(contents)
    return bytes(entries) + b"".join(frames.values())


def font(filename: str, size: int) -> ImageFont.FreeTypeFont:
    return ImageFont.truetype(
        str(Path(os.environ.get("WINDIR", r"C:\Windows")) / "Fonts" / filename), size
    )


SIZES = (16, 24, 32, 48, 64, 128, 256)
APP_ICON = "src/MuseDesktop/muse.ico"
ARTWORK = "assets/muse.png"
ARTWORK_SIZE = 1024
OTHER_FRAMES = {}
PLUM = "#572D64"
IVORY = "#FFF4DA"


def mark(size: int) -> Image.Image:
    # Deliberately separate geometry for 16 px, not a miniature of 1024 px.
    units = 16 if size == 16 else 32
    scale = 4 * size / units
    image = Image.new("RGBA", (size * 4, size * 4))
    draw = ImageDraw.Draw(image)
    def seq(values: tuple[float, ...]) -> tuple[int, ...]:
        return tuple(round(value * scale) for value in values)
    def polygon(points: list[tuple[float, float]], color: str) -> None:
        draw.polygon([seq(point) for point in points], fill=color)
    if units == 16:
        draw.rounded_rectangle(seq((1, 1, 15, 15)), radius=round(3.3 * scale), fill=PLUM)
        draw.rounded_rectangle(seq((3, 3.5, 13, 11)), radius=round(2 * scale), fill=IVORY)
        polygon([(5.1, 10), (4.4, 12.8), (7.9, 10.6)], IVORY)
        polygon([(4.7, 5), (6, 5), (8, 7.3), (10, 5), (11.3, 5),
                 (11.3, 9.8), (10, 9.8), (10, 6.9), (8, 9), (6, 6.9),
                 (6, 9.8), (4.7, 9.8)], PLUM)
    else:
        draw.rounded_rectangle(seq((2, 2, 30, 30)), radius=round(7.5 * scale), fill=PLUM)
        draw.rounded_rectangle(seq((5.2, 6.4, 26.8, 23)), radius=round(5 * scale), fill=IVORY)
        polygon([(10.5, 21.3), (8.8, 26.6), (15.9, 22.3)], IVORY)
        polygon([(9.3, 9.8), (12, 9.8), (16, 14.2), (20, 9.8), (22.7, 9.8),
                 (22.7, 19.8), (20, 19.8), (20, 13.7), (16, 17.9), (12, 13.7),
                 (12, 19.8), (9.3, 19.8)], PLUM)
    return image.resize((size, size), Image.Resampling.LANCZOS)


def banner() -> bytes:
    image = Image.new("RGB", (328, 628), "#251F28")
    draw = ImageDraw.Draw(image)
    draw.polygon([(0, 0), (77, 0), (327, 261), (327, 429), (0, 139)], fill="#3C2445")
    icon = mark(182)
    image.paste(icon, ((328 - icon.width) // 2, 45), icon)
    draw.text((164, 290), "MuseDesktop", fill=IVORY, font=font("segoeuib.ttf", 42), anchor="mm")
    draw.text((164, 333), "A desktop home for Muse", fill="#E6D5E3",
              font=font("segoeui.ttf", 21), anchor="mm")
    out = io.BytesIO()
    image.save(out, format="BMP")
    return out.getvalue()


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="compare the checked-in assets")
    args = parser.parse_args()
    frames = {size: png(mark(size)) for size in SIZES}
    outputs = {
        APP_ICON: ico(frames),
        ARTWORK: png(mark(ARTWORK_SIZE)),
        "assets/paf-installer-banner.bmp": banner(),
        **{path: frames[size] for path, size in OTHER_FRAMES.items()},
    }
    for name, expected in outputs.items():
        path = ROOT / name
        if args.check:
            if path.read_bytes() != expected:
                parser.exit(1, f"{name} does not match the artwork source.\n")
        else:
            path.write_bytes(expected)
    print(f"{len(outputs)} assets {'checked' if args.check else 'written'}; "
          f"{len(frames)} independent ICO frames: {', '.join(map(str, frames))}.")


if __name__ == "__main__":
    main()
