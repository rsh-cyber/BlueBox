"""Verify Nekotaro PC-98 tile pictures and GCmp color/monochrome records."""

import hashlib
from pathlib import Path
import struct
import sys
from zipfile import ZipFile

from legacy_command_image_folder_ports import image_bytes, make_image
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read

OWNERS = {
    "NCG": "ArcLegacy|GameRes.Formats.Nekotaro.NcgFormat",
    "GCMP": "ArcLegacy|GameRes.Formats.Nekotaro.GCmpFormat",
}
SCOPES = {
    "NCG": "16 色配色表、两档位平面图块、矩形/行列重复及隐含图块。",
    "GCMP": "24 位移动字典与原始序列、1 位黑白的原始扫描行与游程。",
}


def plane(pixels, bit):
    return sum(((value >> bit) & 1) << (7 - i) for i, value in enumerate(pixels))


def pair_planes(top, bottom):
    return bytes(value for i in range(4) for value in (plane(top, i), plane(bottom, i)))


def tile_pixels(indexes):
    return bytes(plane(indexes, bit) for bit in range(4))


def ncg(w, h, data, palette, x=8, y=2):
    key = b"NEKOTARO"
    bytes_out = []
    for i, (r, g, b) in enumerate(palette):
        encoded = [~(value + key[(i * 3 + j) % 8]) & 255 for j, value in enumerate((b, r, g))]
        bytes_out.extend((encoded[2], encoded[1], encoded[0]))
    return bytes((x // 8, y // 2, w // 8, h // 2)) + bytes(bytes_out) + data


def gcmp(w, h, format_number, data):
    head = bytearray(16)
    head[:4] = b"GCmp"
    struct.pack_into("<HHb", head, 8, w, h, format_number)
    return head + data


def create(root):
    (root / "凭据").mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, variant, width, height, body, pixels, offset=None):
        key = f"neko{len(cases):02}"
        selected, canonical = f"文件夹/{key}", f"凭据/{key}.png"
        source = f"{selected}/picture.{tag.lower()}"
        (root / selected).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(body)
        image = make_image(width, height, pixels)
        (root / canonical).write_bytes(image_bytes(image, "PNG"))
        info = dict(id=key, owner=OWNERS[tag], tag=tag, selected=selected, source=source, canonical=canonical,
                    canonicalOwner="GameRes|GameRes.PngFormat", variant=variant, width=width, height=height,
                    sample="构造文件", entries=1, sourceSha256=hashlib.sha256(body).hexdigest(),
                    expectedPixels=hashlib.sha256(image.tobytes()).hexdigest())
        if offset:
            info["expectedOffset"] = offset
        cases.append(info)

    palette = [(i, 15 - i, (i * 5) & 15) for i in range(16)]
    colors = [tuple(v * 17 for v in color) + (255,) for color in palette]
    top_a, bot_a = list(range(1, 9)), [9, 10, 11, 12, 13, 14, 15, 0]
    top_b, bot_b = list(range(15, 7, -1)), [2, 4, 6, 8, 10, 12, 14, 0]
    small = [4, 3, 1, 0, 15, 8, 9, 12]
    remaining1 = [3, 7, 9, 1, 4, 6, 8, 2]
    remaining2 = [5, 6, 7, 8, 6, 7, 8, 9]
    data = (pair_planes(top_a, bot_a) + b"\0\0\1\1\x7f" +
            pair_planes(top_b, bot_b) + b"\x40\1\1\xff" +
            tile_pixels(small) + b"\0\xa0\1\x80\xa1\xff" +
            tile_pixels(remaining1) + tile_pixels(remaining2))
    indices = top_a + top_b + bot_a + bot_b + small[:4] * 2 + remaining1[:4] + remaining2[:4] + \
        small[4:] * 2 + remaining1[4:] + remaining2[4:]
    emit("NCG", "大图块、重复图块和补齐小图块", 16, 4, ncg(16, 4, data, palette),
         [colors[i] for i in indices], (8, 2))

    data = pair_planes(top_a, bot_a) + b"\x80\0\2\xff" + bytes(4) + b"\xff"
    emit("NCG", "纵向重复 8×2 图块", 8, 4, ncg(8, 4, data, palette, 16, 4),
         [colors[i] for i in (top_a + bot_a) * 2], (16, 4))
    data = pair_planes(top_b, bot_b) + b"\xc0\0\xff" + bytes(4) + b"\xff"
    emit("NCG", "单个完整图块", 8, 2, ncg(8, 2, data, palette, 24, 6),
         [colors[i] for i in top_b + bot_b], (24, 6))

    def gray(data):
        return [(value, value, value, 255) for row in data for i in range(8)
                for value in (255 if row & (0x80 >> i) else 0,)]

    raw = bytes((0x81, 0xaa, 0x00))
    emit("GCMP", "原始单色倒序扫描行", 8, 3, gcmp(8, 3, -1, raw), gray(raw[::-1]))
    emit("GCMP", "单色游程和最近颜色回引", 8, 3, gcmp(8, 3, 1, bytes((0, 0xaa, 0x11))), gray([0xaa] * 3))
    a, b, c = (30, 20, 100, 255), (28, 100, 4, 255), (111, 48, 12, 255)
    data = b"\x01\x03" + bytes(v for r, g, b, _ in (a, b, c) for v in (b, g, r)) + b"\xc2\xa2"
    emit("GCMP", "24 位字典及行顺序", 3, 2, gcmp(3, 2, 24, data), [a, a, b, a, b, c])

    for folder in ("反例", "混合封包"):
        (root / folder).mkdir(exist_ok=True)
    for tag in OWNERS:
        item = next(root / row["source"] for row in cases if row["tag"] == tag)
        (root / "反例" / item.name).write_bytes(item.read_bytes()[:-2])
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
            row.update(implementation="NekotaroImages.cs", scope=SCOPES[row["tag"]])
        dump(report, rows)
