"""Verify Leaf LFG, TMR GRD and Types TPGF color planes."""

from collections import Counter
import hashlib
import heapq
from pathlib import Path
import struct
import sys
from zipfile import ZipFile

from legacy_command_image_folder_ports import image_bytes, make_image
from packed_raster_folder_ports import bit_bytes
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read

OWNERS = {
    "LFG": "ArcFormats|GameRes.Formats.Leaf.LfgFormat",
    "GRD/TMR-HIRO": "ArcFormats|GameRes.Formats.TmrHiro.GrdFormat",
    "TPGF": "ArcLegacy|GameRes.Formats.Types.TpgFormat",
}
SCOPES = {
    "LFG": "LEAFCODE 4 位调色板、透明色、行列排列和 LZSS 回引。",
    "GRD/TMR-HIRO": "24/32 位倒序颜色平面，三种存储方法、透明度及画面坐标。",
    "TPGF": "8 位灰度、24 位色彩扫描行、逐像素预测及独立反相透明度。",
}


def leaf_pair(value):
    return sum(((value >> plane) & 1) << (2 * plane) |
               ((value >> (4 + plane)) & 1) << (2 * plane + 1) for plane in range(4))


def lfg(offset, mode, transparency, palette, data):
    header = bytearray(48)
    header[:8] = b"LEAFCODE"
    flat = [v for color in palette for v in color]
    header[8:32] = bytes((a << 4) | b for a, b in zip(flat[::2], flat[1::2]))
    x, y = offset
    struct.pack_into("<4hBB", header, 32, x, y, x, y + 1, mode, transparency)
    struct.pack_into("<I", header, 44, 8)
    return header + data


def huffman(data):
    frequencies = Counter(data)
    queue = [(frequencies.get(i, 0), i, i) for i in range(256)]
    heapq.heapify(queue)
    step = 256
    while len(queue) > 1:
        fl, _, left = heapq.heappop(queue)
        fr, _, right = heapq.heappop(queue)
        heapq.heappush(queue, (fl + fr, step, (left, right)))
        step += 1
    patterns = {}

    def encode(branch, bits):
        if isinstance(branch, int):
            patterns[branch] = bits
        else:
            encode(branch[0], bits + (0,))
            encode(branch[1], bits + (1,))

    encode(queue[0][2], ())
    stream = [bit for symbol in data for bit in patterns[symbol]]
    stream += [0] * (-len(stream) % 8)
    wire = bytes(sum(bit << i for i, bit in enumerate(stream[at:at + 8])) for at in range(0, len(stream), 8))
    return struct.pack("<II256I", len(data), len(wire), *(frequencies.get(i, 0) for i in range(256))) + wire


def grd(mode, width, height, planes, alpha):
    streams = []
    for values in planes:
        if mode == 1:
            stream = bytes((len(values),)) + values
        elif mode == 0xA1:
            stream = huffman(bytes((len(values),)) + values)
        else:
            assert values[0:3] == values[3:6]
            header = bytes(8) + b"\xfa" + bytes(3)
            stream = huffman(header + values[:3] + b"\xfa\x03\x03")
        streams.append(stream)
    left, top, screen = 5, 3, 11
    size_alpha = len(streams[0]) if alpha else 0
    head = struct.pack("<HHHHHHHH4I", 1 | (mode << 8), 32, screen, 32 if alpha else 24, left,
                       left + width, top, top + height, size_alpha, *(len(x) for x in streams[-3:]))
    return head + b"".join(streams)


def tpg_header(width, height, depth):
    return bytes(4) + b"TPGF" + struct.pack(">HHB", width, height, depth)


def tpg_lines(rows):
    commands = []
    for row in rows:
        bits = 8 if any(row) else 1
        commands.append((bits - 1, 3))
        n = (len(row) + 1).bit_length() - 1
        commands += [(0, n - 1), (1, 1), (len(row) - (1 << n) + 1, n)]
        if bits > 1:
            commands.extend((v, bits) for v in row)
    return bit_bytes([(v, n) for v, n in commands if n])


def create(root):
    (root / "凭据").mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, ext, variant, w, h, data, pixels, geometry=None):
        key = f"planar{len(cases):02}"
        selected, canonical = f"文件夹/{key}", f"凭据/{key}.png"
        source = f"{selected}/picture.{ext}"
        (root / selected).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(data)
        image = make_image(w, h, pixels)
        (root / canonical).write_bytes(image_bytes(image, "PNG"))
        info = dict(id=key, tag=tag, owner=OWNERS[tag], source=source, selected=selected, canonical=canonical,
                    canonicalOwner="GameRes|GameRes.PngFormat", width=w, height=h, variant=variant, sample="构造文件",
                    entries=1, sourceSha256=hashlib.sha256(data).hexdigest(), expectedPixels=hashlib.sha256(image.tobytes()).hexdigest())
        if geometry:
            info["expectedOffset"] = geometry
        cases.append(info)

    palette = [(n, (n * 3) & 15, 15 - n) for n in range(16)]
    rgb = [tuple(value * 17 for value in c) for c in palette]
    row = [0x17, 0x24, 0x5E, 0x9C]
    decompressed = row + row

    def leaf_pixels(pairs, key):
        return [(*rgb[n], 0 if n == key else 255) for value in pairs for n in (value >> 4, value & 15)]

    data = bytes([0xF0, *map(leaf_pair, row)]) + struct.pack("<H", (0xFEE << 4) | 1)
    emit("LFG", "lfg", "逐行、透明色及字典回引", 8, 2, lfg((-3, 2), 1, 7, palette, data),
         leaf_pixels(decompressed, 7), (-3, 2))
    columns = [0x21, 0x65, 0x43, 0x87, 0x12, 0x34, 0x56, 0x78]
    data = bytes([0xFF, *map(leaf_pair, columns)])
    emit("LFG", "lfg", "逐列排布", 8, 2, lfg((4, -5), 0, 255, palette, data),
         leaf_pixels(columns[::2] + columns[1::2], 255), (4, -5))

    a, b, c = (28, 56, 79, 255), (194, 3, 18, 91), (60, 140, 227, 15)
    for mode, alpha, stored, label in (
        (1, False, [c, a, b, a, b, c], "RLE 颜色平面"),
        (0xA1, True, [c, a, b, a, b, c], "Huffman 与 RLE"),
        (0xA2, True, [a, b, c] * 2, "Huffman 与 LZ77"),
    ):
        planes = [bytes(pixel[j] for pixel in stored) for j in ((3, 0, 1, 2) if alpha else (0, 1, 2))]
        visible = [(*p[:3], p[3] if alpha else 255) for p in (stored[3:] + stored[:3])]
        emit("GRD/TMR-HIRO", "grd", label, 3, 2, grd(mode, 3, 2, planes, alpha), visible, (5, 6))

    gray = [10, 9, 12, 0, 0, 0]
    emit("TPGF", "tpg", "灰度预测和零游程", 3, 2, tpg_header(3, 2, 8) + tpg_lines(([10, 2, 5], [0, 0, 0])),
         [(v, v, v, 255) for v in gray])
    colors = tpg_lines(([1, 2], [8, 1], [10, 2], [240, 1], [0, 5], [200, 4]))
    alpha = tpg_lines(([0, 1], [250, 2]))
    emit("TPGF", "tpg", "分离的 BGR 与透明度扫描行", 2, 2, tpg_header(2, 2, 24) + colors + b"\1" + tpg_header(2, 2, 8) + alpha,
         [(10, 8, 1, 255), (9, 9, 0, 254), (200, 0, 240, 5), (202, 5, 239, 4)])

    for folder in ("反例", "混合封包"):
        (root / folder).mkdir(exist_ok=True)
    for tag in OWNERS:
        selected = next(root / row["source"] for row in cases if row["tag"] == tag)
        (root / "反例" / selected.name).write_bytes(selected.read_bytes()[:-4])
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
            row.update(implementation="PlanarPaletteImages.cs", scope=SCOPES[row["tag"]])
        dump(report, rows)
