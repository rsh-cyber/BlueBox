"""Check Mapl component tiles and Miamisoft move-to-front picture streams."""

import hashlib
from pathlib import Path
import struct
import sys
from zipfile import ZipFile

from legacy_command_image_folder_ports import image_bytes, make_image
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read

OWNERS = {
    "MI2": "ArcLegacy|GameRes.Formats.Mapl.Mi2Format",
    "MIA": "ArcLegacy|GameRes.Formats.Miami.MiaFormat",
}
SCOPES = {
    "MI2": "Mapl MI2 和 FCG，8 位索引色与 24 位分量编码，14 种块指令及边缘裁切。",
    "MIA": "CoB42 16 色图像，整 8 像素列、字面像素和循环列回引。",
}


def hdr_mi2(w, h, depth, colors=0):
    return struct.pack("<IIIHHIIIIII", 40, w, h, 1, depth, 0, 0, 0, 0, colors, 0)


def msb(indices, width):
    stream = "".join(f"{i:0{width}b}" for i in indices)
    return int(stream, 2).to_bytes(len(stream) // 8, "big")


def mi2_block(opcode):
    core = {8: 2, 9: 3}.get(opcode, opcode - 6 if opcode >= 10 else opcode)
    pattern = [(x + 2 * (x // 8)) % 4 for x in range(64)]
    values = [1 + (x * 5 + x // 8) % 7 for x in range(64)]
    if core == 0:
        packet = bytes(values)
    elif core == 1:
        values = [4] * 64
        packet = bytes((4,))
    elif core == 2:
        ids = [i % 2 for i in pattern]
        packet = bytes((6,)) + msb(ids, 1) + bytes(v for v, i in zip(values, ids) if not i)
        values = [6 if i else v for i, v in zip(ids, values)]
    elif core == 3:
        ids = [i % 2 for i in pattern]
        packet = bytes((2, 7)) + msb(ids, 1)
        values = [(2, 7)[i] for i in ids]
    else:
        width = {4: 2, 5: 2, 6: 3, 7: 4}[core]
        colors = [4, 5, 7, 2]
        prefix = bytes(colors[:3]) if core == 4 else bytes(colors)
        if core in (6, 7):
            prefix = bytes((len(colors),)) + prefix
        packet = prefix + msb(pattern, width)
        if core == 5:
            values = [colors[i] for i in pattern]
        else:
            packet += bytes(v for v, i in zip(values, pattern) if not i)
            values = [colors[i - 1] if i else v for i, v in zip(pattern, values)]
    if opcode >= 8:
        packet += bytes(8)
        values = [v * 2 for v in values]
    return bytes((opcode,)) + packet, values


def arrange(blocks, w, h):
    pitch = (w + 7) // 8
    return [blocks[((h - 1 - y) // 8) * pitch + x // 8][((h - 1 - y) % 8) * 8 + x % 8]
            for y in range(h) for x in range(w)]


def mia_stream(width, height, operations, palette):
    head = bytearray(16)
    struct.pack_into("<IHH", head, 0, 64, 0, width)
    struct.pack_into("<H", head, 8, height)
    head[10:15] = b"CoB42"
    data = bytes(channel for r, g, b in palette for channel in (g, r, b))
    symbols = [[(context + i) % 16 for i in range(16)] for context in range(17)]
    context = 16
    codes = []
    for op in operations:
        if isinstance(op, tuple):
            codes.append(0)
            for value in op:
                order = symbols[context]
                index = order.index(value)
                codes.append(index)
                order.insert(0, order.pop(index))
                context = value
        else:
            codes.extend(op)
    bits = "".join("0" * code + "1" for code in codes)
    bits += "0" * (-len(bits) % 8)
    data += bytes((1, 2, 3, 4, 5, 0))
    return bytes(head) + data + bytes(int(bits[i:i+8][::-1], 2) for i in range(0, len(bits), 8))


def create(root):
    cases = []
    for folder in ("凭据", "反例", "混合封包"):
        (root / folder).mkdir(parents=True, exist_ok=True)

    def emit(tag, variant, body, w, h, pixels, extension):
        key = f"tile{len(cases):02}"
        selected = f"文件夹/{key}"
        source = f"{selected}/picture.{extension}"
        canonical = f"凭据/{key}.png"
        (root / selected).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(body)
        image = make_image(w, h, pixels)
        (root / canonical).write_bytes(image_bytes(image, "PNG"))
        cases.append(dict(id=key, owner=OWNERS[tag], tag=tag, selected=selected, source=source,
                          canonical=canonical, canonicalOwner="GameRes|GameRes.PngFormat",
                          variant=variant, width=w, height=h, sample="构造文件", entries=1,
                          sourceSha256=hashlib.sha256(body).hexdigest(),
                          expectedPixels=hashlib.sha256(image.tobytes()).hexdigest()))

    palette = [(i, (i * 5) % 16, 15 - i) for i in range(16)]
    colors = [tuple(c * 17 for c in rgb) + (255,) for rgb in palette]
    table = bytes(c for r, g, b, _ in colors for c in (b, g, r, 0))
    packets, blocks = zip(*(mi2_block(i) for i in range(14)))
    emit("MI2", "索引调色板，块指令 0 至 13", hdr_mi2(54, 11, 8, 16) + table + b"".join(packets),
         54, 11, [colors[i] for i in arrange(blocks, 54, 11)], "mi2")

    channels, encoded = [], []
    for c in range(3):
        values = [25 + 45 * c + i for i in range(64)]
        flat = [[20 + 10 * block + c] * 64 for block in range(3)]
        encoded.append(b"\0" + bytes(values) + b"".join(bytes((1, block[0])) for block in flat))
        channels.append(arrange([values, *flat], 9, 9))
    emit("MI2", "FCG 独立 B/G/R 分量和非整块边界", hdr_mi2(9, 9, 24) + b"".join(encoded),
         9, 9, [(r, g, b, 255) for b, g, r in zip(*channels)], "fcg")

    a, b, c, d = (1, 4, 2, 7), (9, 2, 3, 12), (12, 7, 4, 0), (2, 15, 1, 5)
    emit("MIA", "移至表头字面量，双行列排列", mia_stream(8, 2, [a, b, c, d], palette), 8, 2,
         [colors[i] for i in a+c+b+d], "mia")

    # Use the previous four-pixel group, a pair permutation, and a column copy.
    emit("MIA", "循环回引、相邻像素互换与跨列回引",
         mia_stream(16, 2, [a, [1, 0], b, [5, 0], [3, 3]], palette), 16, 2,
         [colors[i] for i in a+b+a+b+a+(b[1], b[0], b[3], b[2])+a+(b[1], b[0], b[3], b[2])], "mia")

    for tag in OWNERS:
        item = next(root / row["source"] for row in cases if row["tag"] == tag)
        (root / "反例" / item.name).write_bytes(item.read_bytes()[:44])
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
            row.update(implementation="MaplMiamiPictures.cs", scope=SCOPES[row["tag"]])
        dump(report, rows)
