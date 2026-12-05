"""Compare the positioned AKB, EPA and CLS readers through game folder selection."""

import hashlib
from pathlib import Path
import struct
import sys
from zipfile import ZipFile

from legacy_command_image_folder_ports import image_bytes, make_image
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


FORMATS = {
    "AKB": ("ArcFormats|GameRes.Formats.Silky.AkbFormat", "独立画布、24 位 BGR 与 32 位 BGRA，含局部矩形和背景。"),
    "EPA": ("ArcFormats|GameRes.Formats.Pajamas.EpaFormat", "两种头，索引色、单独透明度、BGR、BGRA、RGB565 与像素回引。"),
    "CLS": ("ArcFormats|GameRes.Formats.Lambda.ClsFormat", "单帧 8 位调色板、24 位和 32 位，原始数据、平面及逐行游程。"),
}


def bgr(pixel, depth):
    return bytes((pixel[2], pixel[1], pixel[0], pixel[3]))[:depth]


def literals(data):
    return b"".join(bytes([(1 << len(row)) - 1]) + row
                    for i in range(0, len(data), 8) for row in [data[i:i + 8]])


def akb(width, height, area, pixels, depth, background):
    x, y, inner_width, inner_height = area
    stride = inner_width * depth
    raw = b"".join(bgr(p, depth) for p in pixels)
    delta = bytearray(raw)
    for i in range(depth, len(raw)):
        other = stride if i >= stride else depth
        delta[i] = (raw[i] - raw[i - other]) & 255
    storage = b"".join(delta[p:p + stride] for p in range(len(raw) - stride, -1, -stride)) if stride else b""
    flags = 0x40000000 if depth == 3 else 0x80000000
    return b"AKB " + struct.pack("<HHI4s4i", width, height, flags, bgr(background, 4),
                                 x, y, x + inner_width, y + inner_height) + literals(storage)


def epa(w, h, mode, kind, body, origin=(0, 0)):
    return b"EP" + bytes((1, mode, kind, 0, 0, 0)) + struct.pack("<II", w, h) + (
        struct.pack("<ii", *origin) if mode == 2 else b"") + body


def literal_epa(data):
    return b"".join(bytes([len(row)]) + row
                    for i in range(0, len(data), 15) for row in [data[i:i + 15]])


def cls(w, h, planes, fmt, packed, origin, palette=b""):
    frame = 32
    header = bytearray(frame + 0x70)
    header[:11] = b"CLS_TEXFILE"
    struct.pack_into("<ii", header, 0x14, 0x18, frame)
    struct.pack_into("<H", header, frame + 4, 1)
    struct.pack_into("<IIii", header, frame + 0x1c, w, h, *origin)
    header[frame + 0x30:frame + 0x32] = bytes((packed, fmt))
    for index, plane in enumerate(planes):
        struct.pack_into("<i", header, frame + 0x48 + 4 * index, len(header) - frame)
        struct.pack_into("<i", header, frame + 0x58 + 4 * index, len(plane))
        header.extend(plane)
    if palette:
        struct.pack_into("<ii", header, frame + 0x68, len(header) - frame, len(palette))
        header.extend(palette)
    return header


def create(root):
    (root / "凭据").mkdir(parents=True, exist_ok=True)
    entries = []

    def emit(tag, title, payload, w, h, pixels, xy=(0, 0)):
        key = f"raster{len(entries):02d}"
        folder = f"文件夹/{key}"
        source, canonical = f"{folder}/picture.{tag.lower()}", f"凭据/{key}.png"
        (root / folder).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(payload)
        image = make_image(w, h, pixels)
        (root / canonical).write_bytes(image_bytes(image, "PNG"))
        entries.append(dict(id=key, tag=tag, owner=FORMATS[tag][0], source=source, selected=folder,
                            canonical=canonical, canonicalOwner="GameRes|GameRes.PngFormat",
                            width=w, height=h, variant=title, expectedOffset=list(xy),
                            expectedPixels=hashlib.sha256(image.tobytes()).hexdigest(),
                            sourceSha256=hashlib.sha256(payload).hexdigest(), entries=1, sample="构造文件"))

    c = [(75, 47, 19, 255), (110, 76, 30, 61), (170, 120, 60, 136),
         (182, 158, 91, 206), (193, 178, 131, 255), (221, 199, 166, 16)]
    opaque = [(*p[:3], 255) for p in c]
    bg = (8, 14, 31, 221)
    emit("AKB", "24 位整幅与行差分", akb(3, 2, (0, 0, 3, 2), opaque, 3, bg), 3, 2, opaque)
    placed = [bg] * 12
    placed[5:7] = c[1:3]
    placed[9:11] = c[3:5]
    emit("AKB", "32 位局部画布、背景和透明度",
         akb(4, 3, (1, 1, 2, 2), c[1:5], 4, bg), 4, 3, placed, (1, 1))
    emit("AKB", "无局部数据的背景", akb(3, 2, (0, 0, 0, 0), [], 4, bg), 3, 2, [bg] * 6)

    palette = [*opaque, *([(0, 0, 0, 255)] * 250)]
    epa_palette = b"".join(bgr(p, 3) for p in palette)
    emit("EPA", "BGR 调色板与回引", epa(3, 2, 1, 0, epa_palette + b"\x03\0\1\2\x23"),
         3, 2, opaque[:3] * 2)
    emit("EPA", "带位置的调色板和单独透明度",
         epa(3, 2, 2, 4, epa_palette + literal_epa(bytes(range(6))) + literal_epa(bytes(p[3] for p in c)), (-3, 7)),
         3, 2, c, (-3, 7))
    for depth, pixels in ((3, opaque), (4, c)):
        planes = bytes(p[index] for index in [2, 1, 0, 3][:depth] for p in pixels)
        emit("EPA", f"{depth * 8} 位平面", epa(3, 2, 1, depth - 2, literal_epa(planes)), 3, 2, pixels)
    words = [0xf800, 0x07e0, 0x001f, 0x0000, 0xffe0, 0xffff]
    primary = [(255, 0, 0, 255), (0, 255, 0, 255), (0, 0, 255, 255),
               (0, 0, 0, 255), (255, 255, 0, 255), (255, 255, 255, 255)]
    plane1 = bytes(((v >> 2) & 7) | ((v >> 5) & 0x38) | ((v >> 8) & 0xc0) for v in words)
    plane2 = bytes((v & 3) | ((v >> 3) & 0x1c) | ((v >> 6) & 0xe0) for v in words)
    emit("EPA", "RGB565 双平面", epa(3, 2, 1, 3, literal_epa(plane1 + plane2)), 3, 2, primary)

    raw = b"".join(bgr(p, 3) for p in opaque)
    emit("CLS", "原始 BGR24", cls(3, 2, [raw], 4, False, (-1, 3)), 3, 2, opaque, (-1, 3))
    palette_bgra = b"".join(bgr(p, 4) for p in c)
    emit("CLS", "原始索引和 BGRA 调色板",
         cls(3, 2, [bytes(range(6))], 2, False, (4, -2), palette_bgra),
         3, 2, c, (4, -2))
    planar = [c[1]] * 3 + c[3:6]
    encoded = []
    for channel in range(4):
        plane = bytes(p[channel] for p in planar)
        if channel % 2 == 0:
            encoded.append(b"\0\0" + plane)
        else:
            first, second = bytes((254, plane[0])), bytes([2]) + plane[3:]
            encoded.append(struct.pack(">HHH", 1, len(first), len(second)) + first + second)
    emit("CLS", "32 位平面与逐行游程", cls(3, 2, encoded, 5, True, (3, 5)), 3, 2, planar, (3, 5))

    invalid = root / "反例"
    invalid.mkdir(exist_ok=True)
    for tag in FORMATS:
        original = next(root / row["source"] for row in entries if row["tag"] == tag)
        (invalid / original.name).write_bytes(original.read_bytes()[:-2])
    wrapped = root / "混合封包"
    wrapped.mkdir(exist_ok=True)
    with ZipFile(wrapped / "pictures.zip", "w") as archive:
        for row in entries:
            archive.write(root / row["source"], f"{row['id']}/{Path(row['source']).name}")
    dump(root / "图片样本.json", entries)


if __name__ == "__main__":
    action, target, *args = sys.argv[1:]
    root = Path(target)
    if action == "create":
        create(root)
    else:
        folder, *application = args
        output = Path(folder)
        verify(root, output, application)
        report = output / "图片验收明细.json"
        rows = read(report)
        for row in rows:
            row.update(implementation="PositionedRasterImages.cs", scope=FORMATS[row["tag"]][1])
        dump(report, rows)
