"""Verify CsWare DA1 pictures by planar and palette comparisons."""

import hashlib
from pathlib import Path
import struct
import sys
from zipfile import ZipFile

from izumi_picture_folder_ports import pack_palette, rgb16
from legacy_command_image_folder_ports import image_bytes, make_image
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read

OWNER = "ArcFormats|GameRes.Formats.CsWare.GdtFormat"
SCOPE = "DA1 的单列和双列 4 位平面，灰度与 B/R/G 调色板，跳过、回引和跨平面命令。"


def sample(pitch, height, x, y, palette, single, plans):
    header = bytearray(16)
    header[:4] = b"DA1\0"
    struct.pack_into("<BBHH", header, 8, x // 8, pitch, y, height)
    header[15] = (0x80 if palette else 0) | (0x40 if single else 0)
    colors = rgb16(palette or [(i,) * 3 for i in range(16)])
    packed = pack_palette([(b, r, g) for r, g, b in palette]) if palette else b""
    position = len(header) + len(packed) + 8
    data = []
    for before, after, _ in plans:
        padding = b"\0" if after and (position + len(before)) % 2 else b""
        plane = before + padding + after
        position += len(plane)
        data.append(plane)
    w = pitch * 8
    output = [colors[sum(((plan[2][(col // 8) * height + row] >> (7 - col % 8)) & 1) << layer
                         for layer, plan in enumerate(plans))]
              for row in range(height) for col in range(w)]
    return bytes(header) + packed + struct.pack("<4H", *map(len, data)) + b"".join(data), output


def create(root):
    cases = []
    for folder in ("凭据", "反例", "混合封包"):
        (root / folder).mkdir(parents=True, exist_ok=True)

    def emit(variant, pitch, height, x, y, palette, single, plans):
        width = pitch * 8
        body, pixels = sample(pitch, height, x, y, palette, single, plans)
        key = f"da1{len(cases)}"
        selected = f"文件夹/{key}"
        source, canonical = f"{selected}/picture.gdt", f"凭据/{key}.png"
        (root / selected).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(body)
        image = make_image(width, height, pixels)
        (root / canonical).write_bytes(image_bytes(image, "PNG"))
        cases.append(dict(id=key, owner=OWNER, tag="GDT", selected=selected, source=source,
                          canonical=canonical, canonicalOwner="GameRes|GameRes.PngFormat",
                          variant=variant, width=width, height=height, sample="构造文件", entries=1,
                          expectedOffset=[x, y], sourceSha256=hashlib.sha256(body).hexdigest(),
                          expectedPixels=hashlib.sha256(image.tobytes()).hexdigest()))

    palette = [(i, (i * 3) & 15, 15 - i) for i in range(16)]
    first = b"\x80\x7c\xf1\x0b"
    emit("自定义调色板、单列与跨平面复制", 1, 4, 8, 5, palette, True, [
        (b"\xf4" + first + b"\xff", b"", first),
        (b"\x44\xff", b"", first),
        (b"\xfb\x04\xff", b"", bytes(255 - n for n in first)),
        (b"\xfd\x02\xa5\x5a\xff", b"", b"\xa5\x5a" * 2),
    ])
    emit("灰度双列、整列写入与位平面反相", 2, 4, 0, 0, None, False, [
        (b"", b"\x04\xfc\x33\0\xff", b"\x33" * 8),
        (b"", b"\x04\xf3\0\xff", b"\x33" * 8),
        (b"", b"\x04\xf7\0\xff", b"\xcc" * 8),
        (b"", b"\x04\xc7\0\xff", b"\x77" * 8),
    ])
    emit("奇数起点，首单列与后续对齐双列", 3, 2, 8, 2, palette, False, [
        (b"\xf1\x81\xf1\x12\xff", b"\x02\xfc\xaa\0\xff", b"\x81\x12" + b"\xaa" * 4),
        (b"\x42\xff", b"\x02\xf3\0\xff", b"\x81\x12" + b"\xaa" * 4),
        (b"\x22\xff", b"\x02\xd2\0\xff", b"\xff\xff" + bytes(4)),
        (b"\x02\xff", b"\x02\xc3\0\xff", bytes(2) + b"\x33" * 4),
    ])

    (root / "反例/short.gdt").write_bytes(b"DA1\0" + bytes(12))
    with ZipFile(root / "混合封包/pictures.zip", "w") as archive:
        for case in cases:
            archive.write(root / case["source"], f"{case['id']}/picture.gdt")
    dump(root / "图片样本.json", cases)


if __name__ == "__main__":
    action, folder, *rest = sys.argv[1:]
    root = Path(folder)
    if action == "create":
        create(root)
    else:
        output, *command = rest
        output = Path(output)
        verify(root, output, command)
        report = output / "图片验收明细.json"
        rows = read(report)
        for case in rows:
            case.update(implementation="CsWareGdtPictures.cs", scope=SCOPE)
        dump(report, rows)
