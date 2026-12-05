"""Check raw raster and bitmap-wrapper readers through folder extraction."""

import hashlib
from pathlib import Path
import struct
import sys
from zipfile import ZipFile

from PIL import Image

from legacy_command_image_folder_ports import image_bytes, make_image
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read

OWNERS = {
    "EXT": "ArcFormats|GameRes.Formats.FrontierWorks.ExtFormat",
    "NMT": "ArcFormats|GameRes.Formats.NipponIchi.NmtFormat",
    "PXL": "ArcLegacy|GameRes.Formats.PenguinWorks.PxlFormat",
    "KBM": "ArcLegacy|GameRes.Formats.Ruri.KbmFormat",
    "GP/EUSHULLY": "ArcFormats|GameRes.Formats.Eushully.GpFormat",
}
SCOPES = {
    "EXT": "EXT0 中逐行存放的 32 位 BGRA 图像。",
    "NMT": "nismultitexform 头与直接存放的 32 位 BGRA 图像。",
    "PXL": "24 位 BGR 自下而上排列，包含单像素和非对齐行宽。",
    "KBM": "KBM 头中嵌入的未压缩位图，核对 24 位及 8 位索引色。",
    "GP/EUSHULLY": "原始 RGB、索引色、带背景游程的索引及独立透明度。",
}


def bgra(pixels):
    return bytes(channel for r, g, b, a in pixels for channel in (b, g, r, a))


def gp(width, height, method, depth, colors, body, alpha=False, element=1, group=1):
    return struct.pack("<5BIHH", alpha, method, element, group, depth, colors, width, height) + body


def create(root):
    (root / "凭据").mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, suffix, variant, source_data, pixels, width=3, height=2):
        key = f"raw{len(cases):02}"
        selected, canonical = f"文件夹/{key}", f"凭据/{key}.png"
        source = f"{selected}/picture{suffix}"
        (root / selected).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(source_data)
        image = make_image(width, height, pixels)
        (root / canonical).write_bytes(image_bytes(image, "PNG"))
        cases.append(dict(id=key, owner=OWNERS[tag], tag=tag, selected=selected, source=source,
                          canonical=canonical, canonicalOwner="GameRes|GameRes.PngFormat", width=width,
                          height=height, variant=variant, sample="构造文件", entries=1,
                          expectedPixels=hashlib.sha256(image.tobytes()).hexdigest(),
                          sourceSha256=hashlib.sha256(source_data).hexdigest()))

    a, b, c = (30, 50, 70, 255), (100, 17, 53, 255), (90, 9, 3, 255)
    opaque = [a, b, c, c, a, b]
    transparent = [(*p[:3], value) for p, value in zip(opaque, [255, 0, 80, 95, 133, 255])]
    header = bytearray(0x100)
    header[:4] = b"EXT0"
    struct.pack_into("<II", header, 12, 3, 2)
    header[36] = 32
    emit("EXT", ".ext", "直接 BGRA 像素与半透明", header + bgra(transparent), transparent)

    header = bytearray(48)
    header[:15] = b"nismultitexform"
    struct.pack_into("<HH", header, 38, 3, 2)
    emit("NMT", ".nmt", "纹理行与透明度", header + bgra(transparent), transparent)

    stored = [c, a, b, a, b, c]
    emit("PXL", ".pxl", "倒序的窄行",
         struct.pack("<II", 3, 2) + bytes(value for r, g, b, _ in stored for value in (b, g, r)), opaque)
    emit("PXL", ".pxl", "单像素",
         struct.pack("<II", 1, 1) + bytes((a[2], a[1], a[0])), [a], 1, 1)

    header = b"KBM\0" + bytes(252)
    rgb = make_image(3, 2, opaque).convert("RGB")
    emit("KBM", ".kbm", "24 位位图", header + image_bytes(rgb, "BMP"), opaque)
    color = Image.new("P", (3, 2))
    color.putpalette([v for pixel in (a, b, c) for v in pixel[:3]] + [0] * 759)
    color.putdata([0, 1, 2, 2, 0, 1])
    emit("KBM", ".kbm", "8 位索引位图", header + image_bytes(color, "BMP"), opaque)

    palette = bytes(value for p in (a, b, c) for value in p[:3])
    emit("GP/EUSHULLY", ".gpcf", "原始 RGB 且有透明度游程",
         gp(3, 2, 0, 24, 1, bytes(value for p in opaque for value in p[:3]) +
            struct.pack("<ii", 3, 2) + bytes(value for p in transparent for value in (p[3], 1)), True),
         transparent)
    emit("GP/EUSHULLY", "", "原作无扩展名及 8 位索引",
         gp(3, 2, 1, 8, 3, palette + bytes((0, 1, 2, 2, 0, 1))), opaque)
    emit("GP/EUSHULLY", ".gpcf", "每字节两个低位在前的索引",
         gp(3, 2, 1, 4, 3, palette + bytes((0x10, 0x02, 0x02, 0x01)), element=1, group=2), opaque)
    runs = struct.pack("<HHBHHB", 2, 2, 0x21, 0x8002, 2, 0x10)
    emit("GP/EUSHULLY", ".gpcf", "行内第一和第二背景色",
         gp(4, 2, 2, 4, 3, palette + struct.pack("<iii", 0, -1, len(runs)) + runs, element=1, group=2),
         [a, a, b, c, c, c, a, b], 4, 2)

    invalid = root / "反例"
    invalid.mkdir(exist_ok=True)
    for tag in OWNERS:
        source = next(root / row["source"] for row in cases if row["tag"] == tag)
        (invalid / source.name).write_bytes(source.read_bytes()[:-1])
    mixed = root / "混合封包"
    mixed.mkdir(exist_ok=True)
    with ZipFile(mixed / "pictures.zip", "w") as archive:
        for row in cases:
            archive.write(root / row["source"], f"{row['id']}/{Path(row['source']).name}")
    dump(root / "图片样本.json", cases)


if __name__ == "__main__":
    action, path, *args = sys.argv[1:]
    root = Path(path)
    if action == "create":
        create(root)
    else:
        folder, *command = args
        output = Path(folder)
        verify(root, output, command)
        report = output / "图片验收明细.json"
        rows = read(report)
        for row in rows:
            row.update(implementation="RawWrappedRasters.cs", scope=SCOPES[row["tag"]])
        dump(report, rows)
