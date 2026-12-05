"""Exercise the MAI picture family with source and rendered-image checks."""

import hashlib
from pathlib import Path
import struct
import sys
from zipfile import ZipFile

from legacy_command_image_folder_ports import image_bytes, make_image
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read

OWNERS = {
    "CM/MAI": "ArcFormats|GameRes.Formats.MAI.CmFormat",
    "AM/MAI": "ArcFormats|GameRes.Formats.MAI.AmFormat",
    "MSK/MAI": "ArcFormats|GameRes.Formats.MAI.MaskFormat",
}
SCOPES = {
    "CM/MAI": "8 位索引、24/32 位颜色，原始像素、RLE 和倒序行。",
    "AM/MAI": "24/32 位及索引色，匹配画布大小的独立透明度，原始像素与 RLE。",
    "MSK/MAI": "8 位索引蒙版和四字节配色表，原始像素与 RLE 进入蒙版栏。",
}


def bgr(pixel, depth):
    return bytes((pixel[2], pixel[1], pixel[0], pixel[3]))[:depth]


def repeat(value, count):
    return bytes([0x80 | count]) + value


def literal(data, depth):
    return bytes([len(data) // depth]) + data


def cm(w, h, depth, data, packed=False, palette=b""):
    header = bytearray(32)
    header[:2] = b"CM"
    offset = len(header) + len(palette)
    struct.pack_into("<IHHH", header, 2, offset + len(data), w, h, len(palette) // 3)
    header[12:15] = bytes((depth, packed, 1))
    struct.pack_into("<II", header, 16, offset, len(data))
    return bytes(header) + palette + data


def am(w, h, depth, data, mask, packed=False, mask_packed=False, palette=b"", mode=2):
    header = bytearray(48)
    header[:2] = b"AM"
    offset = len(header) + len(palette)
    mask_at = offset + len(data)
    struct.pack_into("<IHHHH", header, 2, mask_at + len(mask), w, h, w, h)
    struct.pack_into("<H", header, 18, len(palette) // 3)
    header[20:25] = bytes((depth, packed, mode, 0, 1))
    struct.pack_into("<IIII", header, 26, offset, len(data), mask_at, len(mask))
    header[42] = mask_packed
    return bytes(header) + palette + data + mask


def msk(w, h, palette, values, packed=False):
    length = 16 + len(palette) + len(values)
    return struct.pack("<4I", length, w, h, packed) + palette + values


def create(root):
    (root / "凭据").mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, ext, label, payload, pixels, w=3, h=2):
        key = f"mai{len(cases):02}"
        selected = f"文件夹/{key}"
        source, canonical = f"{selected}/picture.{ext}", f"凭据/{key}.png"
        (root / selected).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(payload)
        img = make_image(w, h, pixels)
        (root / canonical).write_bytes(image_bytes(img, "PNG"))
        row = dict(id=key, owner=OWNERS[tag], tag=tag, selected=selected, source=source,
                   canonical=canonical, canonicalOwner="GameRes|GameRes.PngFormat", sample="构造文件",
                   entries=1, variant=label, width=w, height=h, expectedPixels=hashlib.sha256(img.tobytes()).hexdigest(),
                   sourceSha256=hashlib.sha256(payload).hexdigest())
        if tag == "MSK/MAI":
            row["expectedCategory"] = "蒙版"
        cases.append(row)

    a, b, c = (20, 40, 60, 255), (0, 254, 0, 255), (80, 10, 95, 255)
    colors = [a, b, c]
    rgb_palette = b"".join(bgr(p, 3) for p in colors)
    emit("CM/MAI", "cmp", "索引色倒序行", cm(3, 2, 8, bytes((2, 1, 0, 0, 1, 2)), palette=rgb_palette),
         [a, b, c, c, b, a])
    emit("CM/MAI", "cmp", "24 位游程",
         cm(3, 2, 24, repeat(bgr(c, 3), 3) + literal(bgr(a, 3) * 2 + bgr(b, 3), 3), True),
         [a, a, b, c, c, c])
    dense32 = b"".join(bgr(p, 4) for p in [c, c, c, a, b, b])
    emit("CM/MAI", "cmp", "32 位 BGRX", cm(3, 2, 32, dense32), [a, b, b, c, c, c])

    alpha = [127, 27, 0, 61, 255, 133]
    expected = [(*p[:3], v) for p, v in zip([a, b, b, c, c, c], alpha)]
    dense24 = b"".join(bgr(p, 3) for p in [c, c, c, a, b, b])
    emit("AM/MAI", "amp", "24 位含单独透明度", am(3, 2, 24, dense24, bytes(alpha)), expected)
    mask = repeat(bytes([152]), 3) + literal(bytes(alpha[3:]), 1)
    emit("AM/MAI", "ami", "32 位双游程",
         am(3, 2, 32, repeat(bgr(c, 4), 3) + literal(dense32[12:], 4), mask, True, True),
         [(*p[:3], v) for p, v in zip([a, b, b, c, c, c], [152] * 3 + alpha[3:])])
    emit("AM/MAI", "amp", "索引色与保留透明色",
         am(3, 2, 8, bytes((2, 1, 0, 0, 1, 2)), bytes((0, 7, 9, 15, 2, 1)),
            palette=rgb_palette, mode=1),
         [(*a[:3], 255), (*b[:3], 0), (*c[:3], 153), (*c[:3], 255), (*b[:3], 0), (*a[:3], 17)])

    palette_x = b"".join(bgr((*p[:3], 73), 4) for p in [*colors, *([a] * 253)])
    emit("MSK/MAI", "msk", "BGRX 配色与原始像素",
         msk(3, 2, palette_x, bytes((0, 1, 2, 2, 1, 0))), [a, b, c, c, b, a])
    emit("MSK/MAI", "msk", "RLE 与蒙版分类",
         msk(3, 2, palette_x, repeat(b"\x02", 3) + literal(b"\0\1\x02", 1), True),
         [c, c, c, a, b, c])

    invalid = root / "反例"
    invalid.mkdir(exist_ok=True)
    for tag in OWNERS:
        src = next(root / row["source"] for row in cases if row["tag"] == tag)
        (invalid / src.name).write_bytes(src.read_bytes()[:-1])
    wrapped = root / "混合封包"
    wrapped.mkdir(exist_ok=True)
    with ZipFile(wrapped / "pictures.zip", "w") as archive:
        for row in cases:
            archive.write(root / row["source"], f"{row['id']}/{Path(row['source']).name}")
    dump(root / "图片样本.json", cases)


if __name__ == "__main__":
    action, root, *args = sys.argv[1:]
    root = Path(root)
    if action == "create":
        create(root)
    else:
        folder, *command = args
        output = Path(folder)
        verify(root, output, command)
        path = output / "图片验收明细.json"
        rows = read(path)
        for row in rows:
            row.update(implementation="MaiRasterImages.cs", scope=SCOPES[row["tag"]])
        dump(path, rows)
