"""Generate Ponytail Soft NMI 2.5 and 2.05 image fixtures."""

import hashlib
from pathlib import Path
import struct
import sys
from zipfile import ZipFile

from legacy_command_image_folder_ports import image_bytes, make_image
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read

OWNERS = {
    "TCZ": "ArcLegacy|GameRes.Formats.Ponytail.TczFormat",
    "TSZ": "ArcLegacy|GameRes.Formats.Ponytail.TszFormat",
}
SCOPES = {
    "TCZ": "NMI 2.5 索引色、画面坐标、列环形字典与字节预测。",
    "TSZ": "NMI 2.05 索引色、双列位平面、短长回引及平面替换。",
}


class NmiCommands:
    def __init__(self):
        self.body = bytearray()
        self.bit = 16
        self.start = 0
        self.word = 0

    def bits(self, value, count):
        for bit in reversed(range(count)):
            if self.bit == 16:
                self.start = len(self.body)
                self.body += b"\0\0"
                self.word = 0
                self.bit = 0
            self.word |= ((value >> bit) & 1) << (15 - self.bit)
            struct.pack_into("<H", self.body, self.start, self.word)
            self.bit += 1

    def code(self, code):
        self.bits(int(code, 2), len(code))

    def extra(self, data):
        self.body += data


def create(root):
    (root / "凭据").mkdir(parents=True, exist_ok=True)
    cases = []
    palette = [(n, (n * 5) & 15, (15 - n)) for n in range(16)]
    colors = [tuple(v * 17 for v in rgb) + (255,) for rgb in palette]

    def emit(tag, variant, width, height, wire, pixels, origin=None):
        key = f"nmi{len(cases):02}"
        version = b"2.5\0" if tag == "TCZ" else b"2.05"
        head = b"NMI " + version + struct.pack("<hhHH", *(origin or (0, 0)), width if tag == "TCZ" else width // 4, height)
        payload = head + bytes(v for rgb in palette for v in rgb) + wire
        selected = f"文件夹/{key}"
        source, canonical = f"{selected}/picture.{tag.lower()}", f"凭据/{key}.png"
        (root / selected).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(payload)
        image = make_image(width, height, [colors[i] for i in pixels])
        (root / canonical).write_bytes(image_bytes(image, "PNG"))
        data = dict(id=key, tag=tag, owner=OWNERS[tag], selected=selected, source=source, canonical=canonical,
                    canonicalOwner="GameRes|GameRes.PngFormat", variant=variant, sample="构造文件", entries=1,
                    width=width, height=height, sourceSha256=hashlib.sha256(payload).hexdigest(),
                    expectedPixels=hashlib.sha256(image.tobytes()).hexdigest())
        if origin:
            data["expectedOffset"] = origin
        cases.append(data)

    def literal(command, value):
        command.code("01")
        command.bits(value >> 4, 4)
        command.code("1")
        command.bits(value & 15, 4)

    def tcz_colors(columns):
        return [v for row in zip(*columns) for byte in row for v in (byte >> 4, byte & 15)]

    wire = NmiCommands()
    literal(wire, 0x45)
    literal(wire, 0x67)
    wire.code("110100")  # Repeat two bytes from two rows earlier.
    wire.code("100111101")  # Four from the preceding column.
    for value in (0x12, 0x34, 0x89, 0xab):
        literal(wire, value)
    wire.code("1110100101")  # Four from two columns earlier.
    left = [0x45, 0x67, 0x45, 0x67]
    emit("TCZ", "字节回引和跨列回引", 8, 4, wire.body,
         tcz_colors([left, left, [0x12, 0x34, 0x89, 0xab], left]), (-3, 5))

    wire = NmiCommands()
    wire.code("000")  # Seed the first two pixels from the dictionary.
    literal(wire, 0xab)
    for x in range(1, 20):
        wire.code("1001110")  # Copy two bytes from the immediately preceding column.
    emit("TCZ", "初始预测值和列字典回绕", 40, 2, wire.body, tcz_colors([[0x03, 0xab]] * 20), (7, -4))

    def tsz_literal(command, word):
        command.code("110")
        command.extra(struct.pack("<H", word))

    wire = NmiCommands()
    for word in (0x000f, 0x00f0, 0x0f00, 0xf000):
        tsz_literal(wire, word)
    wire.code("0110001000")  # Copy four words from previous column, no vertical offset.
    emit("TSZ", "字面位平面及前列短回引", 8, 4, wire.body, [v for color in (1, 2, 4, 8) for v in [color] * 8])

    wire = NmiCommands()
    tsz_literal(wire, 0x000f)
    wire.code("11101011111")  # Three words copied from one row up.
    wire.code("10100")
    wire.extra(b"\x80")  # Long offset into the preceding column.
    wire.code("11110")
    wire.extra(b"\x24")
    tsz_literal(wire, 0x00f0)
    expected = [1] * 16 + [1] * 4 + [1, 1, 4, 1] + [1] * 4 + [2] * 4
    emit("TSZ", "前行回引、长距回引和位平面替换", 8, 4, wire.body, expected)

    for kind in ("反例", "混合封包"):
        (root / kind).mkdir(exist_ok=True)
    for tag in OWNERS:
        sample = next(root / row["source"] for row in cases if row["tag"] == tag)
        (root / "反例" / sample.name).write_bytes(sample.read_bytes()[:65])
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
            row.update(implementation="PonytailNmiImages.cs", scope=SCOPES[row["tag"]])
        dump(report, rows)
