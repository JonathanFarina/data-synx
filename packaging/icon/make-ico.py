#!/usr/bin/env python3
"""Packs PNG images (square, 256 px at most) into one Windows .ico, each kept as PNG (Windows Vista and later read them).

    python3 -I packaging/icon/make-ico.py <output.ico> <image.png>...
"""
import struct
import sys


def main() -> None:
    if len(sys.argv) < 3:
        sys.exit("usage: make-ico.py <output.ico> <image.png>...")
    images = []
    for path in sys.argv[2:]:
        with open(path, "rb") as f:
            data = f.read()
        if data[:8] != b"\x89PNG\r\n\x1a\n" or data[12:16] != b"IHDR":
            sys.exit(f"{path} isn't a PNG")
        width, height = struct.unpack(">II", data[16:24])
        if width != height or width > 256:
            sys.exit(f"{path} is {width}x{height}: square and at most 256 px")
        images.append((width, data))
    images.sort(key=lambda i: i[0])
    header = struct.pack("<HHH", 0, 1, len(images))
    offset = 6 + 16 * len(images)
    entries, blobs = b"", b""
    for width, data in images:
        size = 0 if width == 256 else width  # 0 means 256
        entries += struct.pack("<BBBBHHII", size, size, 0, 0, 1, 32, len(data), offset + len(blobs))
        blobs += data
    with open(sys.argv[1], "wb") as f:
        f.write(header + entries + blobs)


if __name__ == "__main__":
    main()
