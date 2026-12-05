"""Validate Izumi MAI2/MAI03 against original and canonical pixels."""

import hashlib
from pathlib import Path
import struct
import sys
from zipfile import ZipFile

from legacy_command_image_folder_ports import image_bytes, make_image
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read

OWNERS = {
    "MAI/IZUMI": "ArcLegacy|GameRes.Formats.Izumi.Mai2Format",
    "MI3": "ArcLegacy|GameRes.Formats.Izumi.Mai3Format",
}
SCOPES = {
    "MAI/IZUMI": "Izumi MAI2 的定位、可选 16 色调色板、垂直位平面与跨平面组合。",
    "MI3": "MAI03 的整条及半条扫描带、调色板、相邻色表预测与扫描带回引。",
}


def rgb16(palette):
    return [tuple(channel * 17 for channel in rgb) + (255,) for rgb in palette]


def pack_palette(palette):
    nibbles = [value for rgb in palette for value in rgb]
    return bytes((a << 4) | b for a, b in zip(nibbles[::2], nibbles[1::2]))


def mai2(pitch, height, xy, palette, packets, planes):
    flags = sum(1 << bit for bit, data in enumerate(packets) if data)
    if palette:
        flags |= 128
    header = struct.pack("<4sHHHBBHHHH", b"MAI2", xy, pitch, height, flags, 0, *map(len, packets))
    indices = [sum(((p[group * height + row] >> (7 - col)) & 1) << i
                   for i, p in enumerate(planes))
               for row in range(height) for group in range(pitch) for col in range(8)]
    colors = rgb16(palette or [(i,) * 3 for i in range(16)])
    return header + (pack_palette(palette) if palette else b"") + b"".join(packets), [colors[i] for i in indices]


def pack_little_bits(bits):
    bits = bits + [0] * (-len(bits) % 16)
    return bytes(sum(bits[i + bit] << bit for bit in range(8)) for i in range(0, len(bits), 8))


def mai3(strips, palette):
    height = len(strips[0][0][0])
    position = 14
    flags = position | (0x8000 if palette else 0)
    header = struct.pack("<6sHHHH", b"MAI03\x1a", 0, len(strips), height, flags)
    states = [[(context - step) % 16 for step in range(16)] for context in range(16)]
    prior = [(0, 0, 0, 0)] * height
    bits = []
    for strip in strips:
        for group, repeat in strip:
            if repeat:
                assert height == 2 and group == prior
                bits.extend((0, 0, 1, 0, 1, 1))
            else:
                for row, pixels in enumerate(group):
                    bits.append(1)
                    context = prior[row][-1]
                    for value in pixels:
                        state = states[context]
                        slot = state.index(value)
                        bits.extend([0] * slot)
                        if slot < 15:
                            bits.append(1)
                        state.insert(0, state.pop(slot))
                        context = value
            prior = group
    colors = rgb16(palette or [(i,) * 3 for i in range(16)])
    # A final unpaired strip exposes the previously buffered column pair.
    visible = strips if len(strips) % 2 == 0 else strips[:-1] + [
        strips[-2] if len(strips) > 1 else [( [(0,) * 4] * height, False)] * 2
    ]
    pixels = [colors[value] for row in range(height) for strip in visible
              for group, _ in strip for value in group[row]]
    return header + (pack_palette(palette) if palette else b"") + pack_little_bits(bits), pixels


def create(root):
    cases = []
    for folder in ("凭据", "反例", "混合封包"):
        (root / folder).mkdir(parents=True, exist_ok=True)

    def emit(tag, extension, variant, w, h, data, offset=None):
        body, pixels = data
        key = f"izumi{len(cases):02}"
        selected = f"文件夹/{key}"
        source = f"{selected}/picture.{extension}"
        canonical = f"凭据/{key}.png"
        (root / selected).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(body)
        image = make_image(w, h, pixels)
        (root / canonical).write_bytes(image_bytes(image, "PNG"))
        case = dict(id=key, owner=OWNERS[tag], tag=tag, selected=selected, source=source,
                    canonical=canonical, canonicalOwner="GameRes|GameRes.PngFormat",
                    variant=variant, width=w, height=h, sample="构造文件", entries=1,
                    sourceSha256=hashlib.sha256(body).hexdigest(),
                    expectedPixels=hashlib.sha256(image.tobytes()).hexdigest())
        if offset is not None:
            case["expectedOffset"] = offset
        cases.append(case)

    palette = [(i, (i * 5) & 15, 15 - i) for i in range(16)]
    a = bytes((0x80, 0x7c, 0xf1, 0x0b))
    emit("MAI/IZUMI", "mai", "调色板、跨列复制和位平面组合", 16, 4,
         mai2(2, 4, 166, palette,
              (b"\xf4" + a + b"\xe4", b"\xfa\x04\x90\x44", b"\xfb\x04\xf9\x04",
               b"\xfd\xc1\x12\x34\xfe\x44"),
              (a * 2, b"\x90" * 4 + a, bytes(255 - n for n in a) + bytes(4),
               b"\x11\x22\x33\x44" + a)), (6, 2))
    emit("MAI/IZUMI", "mai2", "缺省灰度、周期像素和空位平面", 8, 4,
         mai2(1, 4, 0, None, (b"\xfc\x81\xa5\xc2", b"", b"\xfe\x01" + a, b"\xff\x84"),
              (b"\xaa\x55\xaa\x55", bytes(4), a,
               bytes(x | y for x, y in zip(a, b"\xaa\x55\xaa\x55")))), (0, 0))

    colors1 = [(0, 1, 8, 14), (10, 4, 12, 8)]
    colors2 = [(4, 3, 5, 7), (3, 15, 8, 13)]
    zero = [(0, 0, 0, 0)] * 2
    emit("MI3", "mi3", "整扫描条和 16 色预测", 16, 2,
         mai3([[(colors1, False), (colors2, False)], [(colors2, False), (colors1, False)]], palette))
    emit("MI3", "mi3", "单个半扫描条的初始缓存", 8, 2,
         mai3([[(colors1, False), (colors2, False)]], palette))
    emit("MI3", "mi3", "整扫描条、回引和尾部半条", 24, 2,
         mai3([[(zero, True), (zero, True)], [(colors1, False), (colors2, False)],
               [(colors2, True), (colors2, True)]], None))

    for tag in OWNERS:
        item = next(root / row["source"] for row in cases if row["tag"] == tag)
        (root / "反例" / item.name).write_bytes(item.read_bytes()[:5])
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
            row.update(implementation="IzumiPictures.cs", scope=SCOPES[row["tag"]])
        dump(report, rows)
