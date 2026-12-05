"""Generate and verify Majiro, Strikes and GSX image inputs."""

import hashlib
from pathlib import Path
import struct
import sys
from zipfile import ZipFile
import zlib

from legacy_command_image_folder_ports import image_bytes, make_image
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read

OWNERS = {
    "RCT": "ArcFormats|GameRes.Formats.Majiro.RctFormat",
    "LAG": "ArcFormats|GameRes.Formats.Strikes.LagFormat",
    "K4": "ArcLegacy|GameRes.Formats.Gsx.K4Format",
}
SCOPES = {
    "RCT": "未加密 TC00/TC01 独立画布，含长短原始像素和空间回引。",
    "LAG": "24 位平面色彩、独立透明度、差分、行内 RLE/LZSS 以及 zlib 数据块。",
    "K4": "首幅 24/32 位图像、逐字节差分、字典回引和 FE/FF 两种透明度。",
}


def rgb_data(pixels, size):
    return bytes(v for r, g, b, a in pixels for v in (b, g, r, a)[:size])


def bit_bytes(values):
    sequence = "".join(f"{value:0{length}b}" for value, length in values)
    sequence += "0" * (-len(sequence) % 8)
    return bytes(int(sequence[at:at + 8], 2) for at in range(0, len(sequence), 8))


def rct(width, height, commands, version=0):
    return (struct.pack("<I4sIII", 0x9A925A98, f"TC0{version}".encode(), width, height, len(commands))
            + (bytes(2) if version else b"") + commands)


def lz_literals(body):
    return b"".join(bytes([(1 << len(body[at:at + 8])) - 1]) + body[at:at + 8]
                    for at in range(0, len(body), 8))


def lag(width, height, lines, alpha=False, zipped=False):
    data = b"".join(len(row).to_bytes(3, "big") + bytes([flags]) + row for flags, row in lines)
    header = bytearray(32)
    header[:4] = bytes([1, 16, 76, 65])
    struct.pack_into(">HHH", header, 4, width, height, max(width * 4, max(len(row) for _, row in lines)))
    header[10] = 24 | (32 if alpha else 0)
    struct.pack_into(">I", header, 20, len(data))
    block = zlib.compress(data) if zipped else data
    return header + struct.pack(">I", len(block) | (0x80000000 if zipped else 0)) + block


def k4(width, height, bpp, control, data, delta=False, alpha_mode=0, alpha=b""):
    header = bytearray(88)
    header[:4] = b"K4\x01\x02"
    struct.pack_into("<HH", header, 4, width, height)
    header[11] = alpha_mode
    struct.pack_into("<H", header, 12, 1)
    header[15] = bpp
    struct.pack_into("<HH", header, 48, width, height)
    struct.pack_into("<HH", header, 60, bpp, delta)
    struct.pack_into("<I", header, 68, (len(header) + len(control) + len(data) - 48) if alpha else 0)
    struct.pack_into("<I", header, 84, len(control) + 16)
    return header + control + data + alpha


def create(root):
    (root / "凭据").mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, variant, source_data, pixels, width, height):
        key = f"packed{len(cases):02}"
        short = tag.lower()
        selected, canonical = f"文件夹/{key}", f"凭据/{key}.png"
        source = f"{selected}/picture.{short}"
        (root / selected).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(source_data)
        image = make_image(width, height, pixels)
        (root / canonical).write_bytes(image_bytes(image, "PNG"))
        cases.append(dict(id=key, owner=OWNERS[tag], tag=tag, selected=selected, source=source, canonical=canonical,
                          canonicalOwner="GameRes|GameRes.PngFormat", width=width, height=height, variant=variant,
                          sample="构造文件", entries=1, expectedPixels=hashlib.sha256(image.tobytes()).hexdigest(),
                          sourceSha256=hashlib.sha256(source_data).hexdigest()))

    a, b, c, d = (31, 63, 135, 255), (20, 240, 9, 255), (201, 109, 48, 255), (19, 15, 14, 255)
    emit("RCT", "同列回引上一行", rct(3, 2, rgb_data([a], 3) + b"\x01" + rgb_data([b, c], 3) + b"\xa6"),
         [a, b, c] * 2, 3, 2)
    emit("RCT", "TC01 无底图和扩展回引",
         rct(5, 1, rgb_data([a], 3) + b"\x83\0\0", 1), [a] * 5, 5, 1)
    emit("RCT", "扩展原始像素序列",
         rct(129, 1, rgb_data([a], 3) + b"\x7f\0\0" + rgb_data([b, c] * 64, 3)), [a] + [b, c] * 64, 129, 1)

    channels = bytes(p[ch] for ch in range(3) for p in (a, b, c))
    emit("LAG", "24 位平面行", lag(3, 1, [(0, channels)]), [a, b, c], 3, 1)
    packed = bytes([3]) + bit_bytes([(0, 2), (1, 2), (3, 2), (2, 2)])
    packed += bytes([0x43]) + bit_bytes([(1, 4), (7, 4), (15, 4), (8, 4)])
    packed += bytes([0x83]) + bit_bytes([(12, 6), (26, 6), (62, 6), (44, 6)])
    packed += b"\xc3\0\x40\x80\xff"
    planes = [0, 1, 255, 254, 1, 7, 255, 248, 12, 26, 254, 236, 0, 64, 128, 255]
    for i in range(1, len(planes)):
        planes[i] = (planes[i] + planes[i - 1]) & 255
    emit("LAG", "透明度、四种游程、差分、LZSS 和 zlib",
         lag(4, 1, [(7, lz_literals(packed))], True, True),
         list(zip(*(planes[i:i + 4] for i in range(0, 16, 4)))), 4, 1)

    raw = rgb_data([c, d], 3) + bytes(2) + rgb_data([a, b], 3) + bytes(2)
    emit("K4", "24 位原始字节与倒序行", k4(2, 2, 24, b"\xff\xff", raw), [a, b, c, d], 2, 2)
    delta = rgb_data([a, b], 4)
    fields = [(v if i < 4 else (v - delta[i - 4] - 1) & 255, 9) for i, v in enumerate(delta)]
    emit("K4", "32 位按像素差分和 FE 蒙版",
         k4(2, 1, 32, b"\xff", bit_bytes(fields), True, 0xFE, b"\x01"), [a, (*b[:3], 0)], 2, 1)
    mask = struct.pack("<II", 8, 12) + bytes((128, 1, 64, 1, 0, 1, 32, 1))
    emit("K4", "FF 游程透明度",
         k4(2, 2, 24, b"\xff\xff", raw, alpha_mode=0xFF, alpha=mask),
         [a, (*b[:3], 127), (*c[:3], 0), (*d[:3], 63)], 2, 2)
    emit("K4", "短字典回引",
         k4(2, 1, 24, b"\xe0", bit_bytes([(v, 8) for v in rgb_data([c], 3)] + [(2, 9), (3, 3)])),
         [c, c], 2, 1)

    invalid = root / "反例"
    invalid.mkdir(exist_ok=True)
    for tag in OWNERS:
        path = next(root / row["source"] for row in cases if row["tag"] == tag)
        (invalid / path.name).write_bytes(path.read_bytes()[:-2])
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
            row.update(implementation="PackedRasterImages.cs", scope=SCOPES[row["tag"]])
        dump(report, rows)
