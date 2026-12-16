#!/usr/bin/env python3
"""Generate the Windows ICO and README PNG from the monochrome SVG."""
from io import BytesIO
from pathlib import Path
import struct
import xml.etree.ElementTree as ET

import cairosvg
from PIL import Image, ImageColor

HERE = Path(__file__).resolve().parent
STEM = HERE / "iSCSI-Bridge-Win"
SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)


def main():
    svg = STEM.with_suffix(".svg").read_bytes()
    color = ImageColor.getrgb(ET.fromstring(svg).get("color", "black"))
    frames = []
    for n in SIZES:
        rendered = cairosvg.svg2png(
            bytestring=svg, output_width=n * 4, output_height=n * 4
        )
        alpha = (
            Image.open(BytesIO(rendered))
            .convert("RGBA")
            .getchannel("A")
            .resize((n, n), Image.Resampling.BOX)
        )
        if not alpha.getbbox() or alpha.getpixel((0, 0)) != 0:
            raise ValueError(f"Invalid transparent artwork at {n}px")
        im = Image.new("RGBA", (n, n), (*color, 255))
        im.putalpha(alpha)
        if n == 256:
            im.save(STEM.with_suffix(".png"), optimize=True)
        # Standard uncompressed 32-bit Windows icon DIB: height includes
        # both the bottom-up color bitmap and the aligned 1-bit AND mask.
        bgra = im.transpose(Image.Transpose.FLIP_TOP_BOTTOM).tobytes("raw", "BGRA")
        stride = ((n + 31) // 32) * 4
        and_mask = bytearray(stride * n)
        for y in range(n):
            for x in range(n):
                if alpha.getpixel((x, n - 1 - y)) == 0:
                    and_mask[y * stride + x // 8] |= 128 >> (x % 8)
        header = struct.pack("<IiiHHIIiiII", 40, n, n * 2, 1, 32, 0, n*n*4, 0, 0, 0, 0)
        frames.append(header + bgra + and_mask)

    header = struct.pack("<HHH", 0, 1, len(SIZES))
    offset = 6 + 16 * len(SIZES)
    entries = []
    for n, frame in zip(SIZES, frames):
        entries.append(struct.pack("<BBBBHHII", n % 256, n % 256, 0, 0, 1, 32, len(frame), offset))
        offset += len(frame)
    STEM.with_suffix(".ico").write_bytes(header + b"".join(entries) + b"".join(frames))


if __name__ == "__main__":
    main()
