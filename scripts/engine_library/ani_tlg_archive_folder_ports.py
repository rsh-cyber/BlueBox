"""Verify AGS animation chains and interleaved TLGqoi layers."""

import argparse
from itertools import groupby
from pathlib import Path
import struct

from pc_archive_folder_ports import digest, dump, read, verify
from pc_layer_archive_folder_ports import image_row, rgba_to_bgra

OWNERS = {
    "ANI": "ArcFormats|GameRes.Formats.Ags.AniOpener",
    "TLG": "ArcFormats|GameRes.Formats.KiriKiri.TlgOpener",
}
SCOPES = {
    "ANI": "AGS ANI 重复帧偏移、跳帧、关键帧及连续局部更新，逐帧保留原版编号。",
    "TLG": "TLGqoi 多层目录、分块 QOI 指令和 LZ4 额外游程，逐层输出 PNG。",
}


def pack(fmt, *items):
    return struct.pack("<" + fmt, *items)


def truecolor(pixel):
    r, g, b, _ = pixel
    return bytes((128 | (b >> 2), (g & 254) | ((b >> 1) & 1), r))


def as_bgra(pixels):
    return rgba_to_bgra(bytes(value for color in pixels for value in color))


def ani_sample():
    width, height = 4, 2
    base = [(5 + 21 * i, 10 + 6 * i, 44 + 8 * i, 255) for i in range(width * height)]
    red, blue = (220, 4, 20, 255), (4, 10, 230, 255)
    initial = pack("BHH", 0x10, width, height) + b"".join(map(truecolor, base))
    ignored = b"\1"
    delta = pack("BHH4H", 0x12, width, height, 1, 0, 3, 1) + b"\1" + truecolor(red)
    overlay = pack("BHH4H", 0x12, width, height, 0, 1, 1, 2) + truecolor(blue)
    first = 20
    marker, second = first + len(initial), first + len(initial + ignored)
    third = second + len(delta)
    body = pack("5I", first, marker, second, third, first) + initial + ignored + delta + overlay
    frames = [
        (0, base, initial + ignored, 0, 0),
        (2, base[:2] + [red] + base[3:], delta, 1, 0),
        (3, base[:2] + [red, base[3], blue] + base[5:], overlay, 0, 1),
        (4, base, initial + ignored, 0, 0),
    ]
    rows = [image_row(f"{i:04}", raw, as_bgra(pixels), width, height, x, y, output=f"{i:04}.png")
            for i, pixels, raw, x, y in frames]
    return body, rows


def varints(numbers):
    output = bytearray()
    for value in numbers:
        while value >= 128:
            output.append((value & 127) | 128)
            value >>= 7
        output.append(value)
    return bytes(output)


def record(name, body):
    return name + pack("I", len(body)) + body


def tlg_sample():
    w, h, layers = 3, 2, 2
    a, b, c, d = (12, 24, 45, 120), (185, 8, 36, 255), (7, 111, 222, 99), (4, 15, 77, 42)
    strips = [[a, a, b, c, d, a], [d, b, b, b, c, a]]
    image_layers = [[color for strip in strips for color in strip[i::layers]] for i in range(layers)]
    colors, extras, table = [], [], []
    for i, strip in enumerate(strips):
        qoi = bytearray(b"\xff\0\0\0\0\xff\0\0\0\xff")
        runs = [0]
        for color, group in groupby(strip):
            count = len(list(group))
            qoi += bytes((255, *color))
            runs.append(count - 1 if i == 0 else 0)
            if i and count > 1:
                qoi.append(0xc0 + count - 2)
                runs.append(0)
        raw_runs = varints(runs)
        assert len(raw_runs) < 15
        lz4 = bytes((len(raw_runs) << 4,)) + raw_runs
        extras.append(pack("I", len(lz4) << 16 | len(raw_runs)) + lz4)
        table.extend([len(qoi), len(runs) - 1])
        colors.append(bytes(qoi))
    picture_data = b"".join(colors)
    dtbl = record(b"DTBL", varints([len(table), *table]))
    rtbl = record(b"RTBL", varints([len(extras), *map(len, extras)]))
    layout = pack("IIIIQQQQ", 0, layers, 1, h, 0, len(picture_data), len(picture_data) + len(dtbl), 0)
    body = (b"TLGqoi\0raw\x1a\4" + pack("II", w, h) + record(b"QHDR", layout) + bytes(8) +
            picture_data + dtbl + rtbl + b"".join(extras))
    rows = [image_row(f"canvas#{i:03}.tlg", body, as_bgra(pixels), w, h, output=f"canvas#{i:03}.png")
            for i, pixels in enumerate(image_layers)]
    return body, rows


def create(root):
    cases = []
    for tag, filename, maker in [("ANI", "cut.ani", ani_sample), ("TLG", "canvas.tlg", tlg_sample)]:
        body, rows = maker()
        id = tag.lower()
        path = root / "构造输入" / id / filename
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(body)
        cases.append(dict(id=id, source=f"{id}/{filename}", tag=tag, owner=OWNERS[tag],
                          sourceSha256=digest(body), sample="构造文件", variant=SCOPES[tag], rows=rows))
    negatives = root / "反例"
    negatives.mkdir(parents=True, exist_ok=True)
    (negatives / "malformed.ani").write_bytes(pack("II", 8, 4000) + bytes(20))
    tlg, _ = tlg_sample()
    (negatives / "malformed.tlg").write_bytes(tlg[:32])
    dump(root / "构造样本期望.json", cases)
    dump(root / "反例期望.json", [{"source": f"malformed.{tag.lower()}"} for tag in OWNERS])


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=["create", "verify", "baseline"])
    parser.add_argument("root", type=Path)
    parser.add_argument("output", nargs="?", type=Path)
    parser.add_argument("command", nargs="*")
    args = parser.parse_args()
    if args.action == "create":
        create(args.root)
    else:
        verify(args.root, args.output, args.command, args.action == "baseline",
               implementation="AgsAndTlgAnimationArchives.cs")
        report = args.output / "封包验收明细.json"
        if report.exists():
            rows = read(report)
            for case in rows:
                case["scope"] = SCOPES[case["tag"]]
            dump(report, rows)
