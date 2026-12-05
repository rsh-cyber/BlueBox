"""Verify LiveMaker binary and XML image records."""

import hashlib
from pathlib import Path
import struct
import sys
from xml.etree import ElementTree as xml
from zipfile import ZipFile
import zlib

from legacy_command_image_folder_ports import image_bytes, make_image
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read

OWNERS = {
    "GAL": "ArcFormats|GameRes.Formats.LiveMaker.GalFormat",
    "GAL/X200": "ArcFormats|GameRes.Formats.LiveMaker.GalXFormat",
}
SCOPES = {
    "GAL": "非随机排列的二进制首帧，24/32 位像素、行对齐、zlib 和独立透明度。",
    "GAL/X200": "非随机排列的 XML 首帧，原始图块和同层回引、8 位调色板与 zlib。",
}


def padded_rows(values, width, height, depth):
    rows = bytearray()
    for y in range(height):
        for p in values[y * width:(y + 1) * width]:
            if depth == 1:
                rows.append(p)
            else:
                r, g, b, a = p
                rows += bytes((b, g, r, a))[:depth]
        rows += bytes(-width * depth % 4)
    return rows


def gal(version, width, height, depth, mode, data, alpha=b""):
    header = bytearray(40)
    struct.pack_into("<5I", header, 0, version, width, height, depth, 1)
    header[22] = mode
    frame = struct.pack("<I", 0) + bytes(13) + struct.pack("<4I", 1, width, height, depth)
    layer = struct.pack("<iiBiIBI", 0, 0, 1, -1, 255, bool(alpha), 0)
    if version >= 107:
        layer += b"\0"
    return f"Gale{version}".encode() + struct.pack("<I", len(header)) + header + frame + layer + \
        struct.pack("<I", len(data)) + data + struct.pack("<I", len(alpha)) + alpha


def galx(width, height, depth, mode, frames, block=(0, 0), palette=()):
    root = xml.Element("Frames", {
        "Width": str(width), "Height": str(height), "Bpp": str(depth), "Version": "200",
        "Count": str(len(frames)), "Randomized": "0", "CompType": str(mode), "BGColor": "0",
        "BlockWidth": str(block[0]), "BlockHeight": str(block[1]),
    })
    wire_frames = []
    for data, alpha in frames:
        frame = xml.SubElement(root, "Frame")
        layers = xml.SubElement(frame, "Layers", {
            "Count": "1", "Width": str(width), "Height": str(height), "Bpp": str(depth),
        })
        if palette:
            xml.SubElement(layers, "RGB").text = "".join(bytes(color).hex() for color in palette)
        xml.SubElement(layers, "Layer", {"AlphaOn": "1" if alpha else "0"})
        entry = struct.pack("<I", len(data)) + data
        if alpha:
            entry += struct.pack("<I", len(alpha)) + alpha
        wire_frames.append(entry)
    header = zlib.compress(xml.tostring(root, encoding="utf-8"))
    return b"GaleX200" + struct.pack("<I", len(header)) + header + b"".join(wire_frames), wire_frames


def create(root):
    (root / "凭据").mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, variant, width, height, body, pixels):
        key = f"gale{len(cases):02}"
        selected, ref = f"文件夹/{key}", f"凭据/{key}.png"
        leaf = "raw.gal" if tag == "GAL" else "x200.gal"
        source = f"{selected}/{leaf}"
        (root / selected).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(body)
        image = make_image(width, height, pixels)
        (root / ref).write_bytes(image_bytes(image, "PNG"))
        cases.append(dict(id=key, tag=tag, owner=OWNERS[tag], width=width, height=height, source=source,
                          selected=selected, canonical=ref, canonicalOwner="GameRes|GameRes.PngFormat",
                          expectedPixels=hashlib.sha256(image.tobytes()).hexdigest(), variant=variant,
                          sample="构造文件", entries=1, sourceSha256=hashlib.sha256(body).hexdigest()))

    a, b, c, d = (32, 61, 143, 255), (14, 250, 113, 255), (187, 109, 5, 255), (96, 60, 43, 255)
    pixels = [a, b, c, d]
    emit("GAL", "103 版非压缩 24 位行与填充字节", 2, 2,
         gal(103, 2, 2, 24, 1, padded_rows(pixels, 2, 2, 3)), pixels)
    rgba = [a, b, c, d, a, b]
    alpha = [19, 73, 0, 255, 199, 42]
    emit("GAL", "107 版 zlib 色彩和独立透明度", 3, 2,
         gal(107, 3, 2, 32, 0, zlib.compress(padded_rows(rgba, 3, 2, 4)),
             zlib.compress(padded_rows(alpha, 3, 2, 1))), [(*p[:3], value) for p, value in zip(rgba, alpha)])

    blocks = struct.pack("<8i", -1, 0, -1, 0, -2, 0, -2, 1) + bytes(v for p in (a, b) for v in (p[2], p[1], p[0]))
    body, _ = galx(2, 2, 24, 1, [(blocks, b"")], block=(1, 1))
    emit("GAL/X200", "24 位图块明确引用与首帧", 2, 2, body, [a, b, a, b])
    indexed = [0, 1, 2, 2, 0, 1]
    body, _ = galx(3, 2, 8, 0, [(zlib.compress(padded_rows(indexed, 3, 2, 1)), b"")],
                   palette=[a[:3], b[:3], c[:3]])
    emit("GAL/X200", "XML 调色板与 zlib 索引像素", 3, 2, body, [(a, b, c)[i] for i in indexed])

    (root / "反例").mkdir(exist_ok=True)
    (root / "混合封包").mkdir(exist_ok=True)
    for tag in OWNERS:
        path = next(root / row["source"] for row in cases if row["tag"] == tag)
        (root / "反例" / path.name).write_bytes(path.read_bytes()[:-6])
    with ZipFile(root / "混合封包/pictures.zip", "w") as archive:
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
            row.update(implementation="LiveMakerImages.cs", scope=SCOPES[row["tag"]])
        dump(report, rows)
