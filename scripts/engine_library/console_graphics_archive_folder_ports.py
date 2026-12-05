"""Verify archive entry bytes, console texture pixels, and companion selection."""

from concurrent.futures import ThreadPoolExecutor
from io import BytesIO
from pathlib import Path
from struct import pack, pack_into
import os
import sys

from PIL import Image

from console_archive_folder_ports import checksum, dump, field, lines, lzs_literals, read, run


OWNERS = {
    "LAY/MAGES": "MAGES.LayOpener",
    "MZP": "HuneX.MrgOpener",
    "PacV1/Entergram": "Entergram.PacOpenerV1",
    "BIN/LoveOnce": "MAGES.LoveOnceOpener",
    "GTF/Rozen Maiden PS3 Image archive": "MAGES.GTFOpener",
    "P2T": "KID.P2tOpener",
}
OWNERS = {tag: "ArcFormats|GameRes.Formats." + name for tag, name in OWNERS.items()}
SCOPES = {
    "LAY/MAGES": "整数落点的 PNG 图集裁切，底图、脸部及回退脸部、遮挡顺序和透明像素。",
    "MZP": "原始图块和 MZX0 数据，4/8 位调色板、24/32 位 RGB565 双平面及 HEP 索引图。",
    "PacV1/Entergram": "两种内联目录宽度、未压缩条目及 QuickLZ level 3 的存储条目与五类回引。",
    "BIN/LoveOnce": "同目录 data.bin 与 list.bin 的配对、CP932 索引和原始条目。",
    "GTF/Rozen Maiden PS3 Image archive": "大端目录与 32 位 ARGB，按原版补写 8 字节纹理头。",
    "P2T": "原生 64 字节目录、LZSS 与重建的 TIM2 文件。",
}


def png(image):
    output = BytesIO()
    image.save(output, format="PNG")
    return output.getvalue()


def row_bytes(name, data):
    return dict(name=name, sha256=checksum(data))


def row_picture(name, raw, image, preserve=False):
    result = dict(name=name, referenceSha256=checksum(raw), width=image.width, height=image.height,
                  expectedRefPixels=checksum(image.tobytes("raw", "BGRA")).lower(),
                  expectedPixels=checksum(image.tobytes()).lower())
    if preserve:
        result["sha256"] = result["referenceSha256"]
    return result


def lay_fixture():
    tiles = [(2, 18, 0, 0), (36, 18, 32, 0), (10, 22, 64, 0), (17, 26, 96, 0), (-7, 28, 128, 0)]
    layers = [(1, 0, 2), (0x20000001, 2, 1), (0x40000100, 3, 1), (0x40000200, 4, 1)]
    archive = pack("<II", len(layers), len(tiles)) + b"".join(pack("<III", *item) for item in layers)
    archive += b"".join(pack("<4f", x - 961, y - 541, sx + 1, sy + 1) for x, y, sx, sy in tiles)
    atlas = Image.new("RGBA", (160, 32))
    for i in range(5):
        tile = Image.new("RGBA", (32, 32))
        tile.putdata([((17 * i + x * 5) % 256, (79 + y * 3) % 256, (13 * i + 31) % 256, 255)
                      if i < 2 or (x + y) % 3 else (0, 0, 0, 0) for y in range(32) for x in range(32)])
        atlas.paste(tile, (i * 32, 0))
    rows = []
    for (key, first, count), sequence in zip(layers, [[0, 1], [0, 1, 2], [0, 1, 2, 3], [0, 1, 2, 4]]):
        image = Image.new("RGBA", (1920, 1080))
        for index in sequence:
            x, y, sx, sy = tiles[index]
            tile = atlas.crop((sx, sy, sx + 32, sy + 32))
            if x < 0:
                tile = tile.crop((-x, 0, 32, 32))
                x = 0
            image.alpha_composite(tile, (x, y))
        rows.append(row_picture(f"atlas#{key:08X}", b"", image))
    return archive, png(atlas), rows


def mzp_palette(count):
    return [(i * 5 % 256, (37 + 9 * i) % 256, (109 + 7 * i) % 256, [0x25, 0x40, 0x7f, 0x80][i % 4])
            for i in range(count)]


def expand_hunex_alpha(alpha):
    return 255 if alpha >= 128 else (alpha << 1) | (alpha >> 6)


def indexed_image(width, height, indices, palette):
    image = Image.new("RGBA", (width, height))
    image.putdata([(r, g, b, expand_hunex_alpha(a)) for r, g, b, a in [palette[k] for k in indices]])
    return image


def mzp_image(type_code, depth, width, height, frames, palette=()):
    meta = pack("<7HBB", width, height, width, height, 1, 1, type_code, depth, 0)
    meta += b"".join(bytes(pixel) for pixel in palette)
    parts = [meta, *frames]
    directory = bytearray(b"mrgd00" + pack("<H", len(parts)))
    offset = 0
    for data in parts:
        section, within = divmod(offset, 0x800)
        bank, low = divmod(len(data), 0x10000)
        directory.extend(pack("<4H", section, within, 32 * bank + 1, low))
        offset += len(data)
    return bytes(directory) + b"".join(parts)


def mzx_frame():
    literal = bytes((18, 9, 2, 8))
    plain = literal + literal[-2:] + literal[:2]
    plain += plain[-4:] + plain[-4:-2]
    plain += b"\0\0"
    # Literal, repeated last word, literal-ring lookup, overlapping back-reference, literal.
    compressed = bytes((7,)) + literal + bytes((0, 2, 9, 1, 3, 0, 0))
    assert len(plain) == 16
    return b"MZX0" + pack("<I", len(plain)) + compressed, plain


def mzp_cases():
    widths = [
        ("idx4", 1, 0, 4, 2, tuple(range(8)), mzp_palette(16)),
        ("idx8", 1, 0x11, 8, 2, None, mzp_palette(256)),
    ]
    for key, type_code, depth, w, h, indices, palette in widths:
        expected_palette = palette[:]
        if depth == 0x11:
            for i in range(0, 256, 32):
                expected_palette[i + 8:i + 24] = palette[i + 16:i + 24] + palette[i + 8:i + 16]
            wire, indices = mzx_frame()
        else:
            wire = bytes((indices[i + 1] << 4) | indices[i] for i in range(0, len(indices), 2))
        yield key, mzp_image(type_code, depth, w, h, [wire], palette), [
            row_picture("tile#001", wire, indexed_image(w, h, indices, expected_palette), True)]

    for alpha in (False, True):
        w, h = 5, 3
        rgba = [((11 + n * 9) % 256, (29 + n * 19) % 256, (78 + n * 3) % 256, (40 + 13 * n) if alpha else 255)
                for n in range(w * h)]
        pixels = Image.new("RGBA", (w, h))
        pixels.putdata(rgba)
        high = b"".join(pack("<H", ((r & 0xf8) << 8) | ((g & 0xfc) << 3) | (b >> 3)) for r, g, b, a in rgba)
        low = bytes(((r & 7) << 5) | ((g & 3) << 3) | (b & 7) for r, g, b, _ in rgba)
        wire = high + low + (bytes(a for r, g, b, a in rgba) if alpha else b"")
        yield "rgba" if alpha else "rgb", mzp_image(0xb if alpha else 8, 0x14, w, h, [wire]), [
            row_picture("tile#001", wire, pixels, True)]

    w, h = 3, 4
    palette = mzp_palette(256)
    indices = bytes(i * 13 for i in range(w * h))
    wire = b"HEP\0" + bytes(16) + pack("<III", w, h, 0) + indices + b"".join(bytes(pixel) for pixel in palette)
    yield "hep", mzp_image(0xc, 0x11, w, h, [wire]), [row_picture("tile#001", wire, indexed_image(w, h, indices, palette), True)]


def quick_raw(data):
    return b"\x5e" + pack("<II", 9 + len(data), len(data)) + data


def quick_matches():
    history = bytearray()
    blocks, op = [], []

    def literal(piece):
        for byte in piece:
            op.append((False, bytes([byte])))
            history.append(byte)

    def match(encoded, width, length, distance):
        op.append((True, encoded.to_bytes(width, "little")))
        for _ in range(length):
            history.append(history[-distance])

    literal(b"ABCDEF")
    match(6 << 2, 1, 3, 6)
    match((6 << 2) | 1, 2, 3, 6)
    match((6 << 6) | (5 << 2) | 2, 2, 8, 6)
    match((5 << 7) | (10 << 2) | 3, 3, 12, 5)
    match((4 << 15) | (17 << 7) | 3, 4, 20, 4)
    literal(b"repeat control word and literal tail part")
    for start in range(0, len(op), 31):
        group = op[start:start + 31]
        control = (1 << 31) | sum(int(matched) << index for index, (matched, _) in enumerate(group))
        blocks.append(pack("<I", control) + b"".join(data for _, data in group))
    body = b"".join(blocks)
    return b"\x5f" + pack("<II", 9 + len(body), len(history)) + body, bytes(history)


def entergram(entries, wide=False):
    archive = bytearray(b"PAC VER-1.00\0\0\0\0")
    for name, data in entries:
        name_bytes = name.encode("utf-8")
        assert len(name_bytes) < 32
        archive.extend(name_bytes.ljust(32, b"\0"))
        stored_offset = len(archive)
        archive.extend(pack("<Q", stored_offset))
        if wide:
            archive.extend(b"\x01\0")
        archive.extend(pack("<Q", len(data)))
        if wide:
            archive.extend(b"\0\0")
        archive.extend(data)
    return bytes(archive)


def loveonce(entries):
    index = bytearray()
    start = 0
    for name, data in entries:
        index.extend(pack("<IIII", len(data), 0, start, 0) + field(name, 64))
        start += len(data)
    return b"".join(data for _, data in entries), bytes(index)


def gtf(frames):
    directory = bytearray(b"\x02\x02\0\xff" + pack(">II", 0, len(frames)))
    payload_at = 12 + 36 * len(frames)
    for w, h, data in frames:
        row = bytearray(36)
        pack_into(">II", row, 4, payload_at, len(data))
        pack_into(">HH", row, 20, w, h)
        directory.extend(row)
        payload_at += len(data)
    return bytes(directory) + b"".join(data for _, _, data in frames)


def rgb_tim2(width, height, seed):
    rgb = [(seed + 5 * i, (71 + 16 * i) & 255, 153 - 3 * i) for i in range(width * height)]
    data = b"".join(bytes(item) for item in rgb)
    header = bytearray(48)
    pack_into("<IIIHHBBBBHH", header, 0, 48 + len(data), 0, len(data), 48, 0, 0, 1, 0, 2, width, height)
    pixels = Image.new("RGBA", (width, height))
    pixels.putdata([(*item, 255) for item in rgb])
    expected = b"TIM2\x04\0\x01" + bytes(9) + bytes(header) + data
    return data, bytes(header), expected, pixels


def p2t(frames):
    start = 32 + 64 * len(frames)
    header = bytearray(32)
    pack_into("<III", header, 8, 32, len(frames), start)
    payload = bytearray()
    for data, texture_header, _, _ in frames:
        compressed = lzs_literals(data)[8:]
        header.extend(texture_header + pack("<IIII", 0xffffffff, len(payload), 1, len(compressed)))
        payload.extend(pack("<I", len(data)) + compressed)
    return bytes(header) + bytes(payload)


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    cases, negatives = [], []

    def emit(target, key, tag, filename, data, **metadata):
        folder = "构造输入" if target is cases else "反例输入"
        source = Path(key) / filename
        path = root / folder / source
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        target.append(dict(id=key, owner=OWNERS[tag], tag=tag, source=source.as_posix(),
                           sourceSha256=checksum(data).lower(), sample="构造文件", **metadata))
        return path.parent

    layout, atlas, lay_rows = lay_fixture()
    folder = emit(cases, "lay", "LAY/MAGES", "atlas__.lay", layout, rows=lay_rows,
                  variant="图集、底图、直连脸部和编号回退，含透明与屏幕内裁切", looseAtlas=checksum(atlas))
    (folder / "atlas.png").write_bytes(atlas)
    emit(negatives, "lay-missing-atlas", "LAY/MAGES", "atlas__.lay", layout)
    damaged = bytearray(layout)
    pack_into("<I", damaged, 16, 100)
    folder = emit(negatives, "lay-tile-range", "LAY/MAGES", "atlas__.lay", damaged)
    (folder / "atlas.png").write_bytes(atlas)

    for kind, wire, items in mzp_cases():
        emit(cases, "mzp-" + kind, "MZP", "tile.mzp", wire, rows=items, variant=kind)
    emit(negatives, "mzp-length", "MZP", "tile.mzp", wire[:-1])

    text = b"Console route data.\n"
    config = b"route=console\r\nchoice=2\r\n"
    stored = [("日本語/route.txt", text), ("data/settings.ini", config)]
    emit(cases, "entergram-compact", "PacV1/Entergram", "bundle.pacv1", entergram(stored),
         rows=[row_bytes(*entry) for entry in stored], variant="紧凑目录与 UTF-8 层级条目")
    emit(cases, "entergram-wide", "PacV1/Entergram", "bundle.pacv1", entergram(stored, True),
         rows=[row_bytes(*entry) for entry in stored], variant="带 2 字节保留区的目录")
    match, history = quick_matches()
    packed = [("stored.txt", quick_raw(text)), ("matches.txt", match)]
    emit(cases, "entergram-quick", "PacV1/Entergram", "bundle_c.pacv1", entergram(packed),
         rows=[row_bytes("stored.txt", text), row_bytes("matches.txt", history)],
         variant="QuickLZ 原样与五种回引，多控制字及字面量尾部")
    damaged = bytearray(entergram(stored))
    pack_into("<Q", damaged, 48, 0xffffffffffffffff)
    emit(negatives, "entergram-entry-offset", "PacV1/Entergram", "bundle.pacv1", damaged)

    data, index = loveonce(stored)
    folder = emit(cases, "loveonce", "BIN/LoveOnce", "data.bin", data,
                  rows=[row_bytes(*entry) for entry in stored], variant="伴随索引、CP932 及原始载荷")
    (folder / "list.bin").write_bytes(index)
    emit(negatives, "loveonce-missing-index", "BIN/LoveOnce", "data.bin", data)
    folder = emit(negatives, "loveonce-index-length", "BIN/LoveOnce", "data.bin", data)
    (folder / "list.bin").write_bytes(index[:-1])

    textures = []
    expected = []
    for i, (w, h) in enumerate(((3, 4), (4, 2))):
        rgba = [(31 + n * 14, 49 + n * 7, 12 + n * 17, 87 + n * 9) for n in range(w * h)]
        argb = b"".join(bytes((a, r, g, b)) for r, g, b, a in rgba)
        textures.append((w, h, argb))
        expected.append(row_bytes(f"picture_{i}", pack("<HHI", w, h, 32) + argb))
    emit(cases, "gtf", "GTF/Rozen Maiden PS3 Image archive", "picture.gtf", gtf(textures), rows=expected,
         variant="大端目录，原版 ARGB 纹理头与两个尺寸")
    emit(negatives, "gtf-truncated", "GTF/Rozen Maiden PS3 Image archive", "picture.gtf", gtf(textures)[:-1])

    tim2 = [rgb_tim2(5, 3, 19), rgb_tim2(3, 2, 42)]
    emit(cases, "p2t", "P2T", "picture.p2t", p2t(tim2),
         rows=[row_bytes(f"{i:04d}.tm2", frame[2]) for i, frame in enumerate(tim2)], variant="两个 LZSS TIM2 纹理")
    emit(negatives, "p2t-truncated", "P2T", "picture.p2t", p2t(tim2)[:-1])

    assert {item["tag"] for item in cases} == OWNERS.keys()
    dump(root / "构造样本期望.json", cases)
    dump(root / "反例样本期望.json", negatives)


def run_cases(root, result, command, mode):
    cases = read(root / "构造样本期望.json")
    negatives = read(root / "反例样本期望.json")
    result.mkdir(exist_ok=True, parents=True)
    if appdata := os.environ.get("BLUEBOX_FIXTURE_APPDATA"):
        os.environ["APPDATA"] = appdata
        os.environ["LOCALAPPDATA"] = appdata

    def scan(case, base):
        source = root / base / case["source"]
        path = result / (case["id"] + ".json")
        run(command, "--scan", source.parent, "--report", path, "--rules-only")
        report = read(path)
        assert Path(report["selectedFolder"]).resolve() == source.parent.resolve(), case["id"]
        return {row["reader"] for row in report["readerTrials"] if row["reason"] == "accepted" and row["source"] == source.name}

    if mode == "red":
        with ThreadPoolExecutor(max_workers=3) as pool:
            missing = list(pool.map(lambda case: case["owner"] not in scan(case, "构造输入"), cases))
        assert all(missing), missing
        dump(result / "基线.json", [{"id": case["id"], "missing": miss} for case, miss in zip(cases, missing)])
        print(len(cases), "positive archives rejected by baseline")
        return

    refs = {item["source"]: item for item in read(root / "原版构造样本.json")}

    def positive(case):
        source = root / "构造输入" / case["source"]
        assert checksum(source.read_bytes()).lower() == case["sourceSha256"]
        assert scan(case, "构造输入") == {case["owner"]}, case["id"]
        reference = refs[case["source"]]
        assert reference.get("owner") == case["owner"], (case["id"], reference)
        project = result / case["id"]
        run(command, "--extract", source.parent, "--output", project, "--rules-only", "--no-compose")
        assets = lines(project / "assets.jsonl")
        org = {row["id"]: row for row in lines(project / "整理结果" / "资源清单.jsonl")}
        extra = [asset for asset in assets if asset["package"] != source.name]
        assert len(extra) in (0, 1) if case.get("looseAtlas") else not extra, (case["id"], extra)
        if extra:
            assert extra[0]["sha256"] == case["looseAtlas"], (case["id"], extra[0])
        assets = [item for item in assets if item["package"] == source.name]
        assert len(assets) == len(case["rows"]) == len(reference["rows"]), (case["id"], assets)
        assert read(project / "运行结果.json")["unexportedEntries"] == 0, case["id"]
        for asset, ref, expected in zip(assets, reference["rows"], case["rows"]):
            assert asset["originalName"].replace("\\", "/") == ref["name"].replace("\\", "/") == expected["name"], (case["id"], asset, ref, expected)
            assert not asset["error"], (case["id"], asset)
            assert ref["sha256"] == expected.get("referenceSha256", expected.get("sha256")), (case["id"], ref, expected)
            if "sha256" in expected:
                assert checksum(Path(asset["rawPath"]).read_bytes()) == asset["sha256"] == expected["sha256"], (case["id"], asset, expected)
            organized = project / "整理结果" / org[asset["id"]]["output"]
            assert checksum(organized.read_bytes()) == (asset.get("previewSha256") or asset["sha256"]), (case["id"], organized, asset)
            if "expectedPixels" in expected:
                assert ref["pixels"] == expected["expectedRefPixels"], (case["id"], ref, expected)
                with Image.open(organized) as image:
                    assert image.size == (expected["width"], expected["height"]), (case["id"], image.size, expected)
                    assert checksum(image.convert("RGBA").tobytes()).lower() == expected["expectedPixels"], (case["id"], organized, expected)
        return dict(**case, sourceVerified=case["source"], entries=len(assets), implementation="ConsoleLayerArchives.cs、ConsoleCompanionArchives.cs",
                    scope=SCOPES[case["tag"]], referenceMode=reference["referenceMode"],
                    reference="GARbro 逐项名称、原生字节或整理后 BGRA 像素一致")

    def rejected(case):
        accepted = scan(case, "反例输入")
        assert case["owner"] not in accepted, (case["id"], accepted)
        return dict(**case, accepted=sorted(accepted))

    with ThreadPoolExecutor(max_workers=3) as pool:
        done = list(pool.map(positive, cases))
        bad = list(pool.map(rejected, negatives))
    dump(result / "封包验收明细.json", [{**row, "source": "构造输入/" + row["source"]} for row in done])
    dump(result / "窗口输入.json", [dict(key=row["id"], reader=row["owner"],
        folder=str((root / "构造输入" / row["source"]).parent.resolve()),
        reference=str((result / row["id"]).resolve())) for row in done])
    dump(result / "反例核验.json", bad)
    print(len({row["owner"] for row in done}), "owners;", len(done), "archives;",
          sum(row["entries"] for row in done), "entries;", len(bad), "negative cases")


if __name__ == "__main__":
    action, directory = sys.argv[1:3]
    if action == "create":
        create(Path(directory))
    elif action in {"red", "verify"}:
        run_cases(Path(directory), Path(sys.argv[3]), sys.argv[4:], action)
    else:
        raise SystemExit("Usage: create ROOT | red ROOT RESULT COMMAND | verify ROOT RESULT COMMAND")
