"""Cross-check Ikura, Inspire, Seraphim, LightVN and HyPack folder extraction."""

from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from struct import pack, pack_into
from zlib import compress
import json
import os
import sys

from console_archive_folder_ports import checksum, dump, field, lines, read, run


OWNERS = {
    "IKURA/GDL": "ArcFormats|GameRes.Formats.Ikura.MpxOpener",
    "IDA": "ArcLegacy|GameRes.Formats.Inspire.IdaOpener",
    "SERAPH/ARCH": "ArcFormats|GameRes.Formats.Seraphim.ArchPacOpener",
    "MCDAT/LightVN": "ArcFormats|GameRes.Formats.LightVN.McdatOpener",
    "PAK/HyPack": "ArcFormats|GameRes.Formats.Hypatia.PakOpener",
}
SCOPES = {
    "IKURA/GDL": "SM2MPX10 目录、名称小写化、ISF/SNR 的三种本地掩码。",
    "IDA": "XAF 目录、CP932/UTF-16 名称、链式掩码、RLE 与 zlib 解码。",
    "SERAPH/ARCH": "ScnPac 伴随目录、逆序分组、空槽和两种 zlib 封装。",
    "MCDAT/LightVN": "默认密钥 JSON、递归资源名、安全外置路径、首尾 100 字节掩码。",
    "PAK/HyPack": "v100/v200/v300/v301 目录、原样/NOT、Mariel 和存储式 Cocotte 分块。",
}


def ikura_script(signature, data, key=0):
    prefix = b"ISF\0" + pack("<HBB", signature, key, 0)
    if signature == 0x9795:
        stored = bytes(((b << 2) | (b >> 6)) & 255 for b in data)
    elif signature == 0xd197:
        stored = bytes(b ^ 255 for b in data)
    else:
        stored = bytes(b ^ key for b in data)
    return prefix + stored, prefix + data


def ikura(items):
    table_at = 0x20
    offset = table_at + 20 * len(items)
    directory = bytearray()
    for name, data in items:
        directory.extend(field(name, 12) + pack("<II", offset, len(data)))
        offset += len(data)
    return pack("<8sII16x", b"SM2MPX10", len(items), len(directory)) + directory + b"".join(b for _, b in items)


def ida_string(name, wide):
    if wide:
        return b"\xff\xfe\xff" + bytes([len(name)]) + name.encode("utf-16le")
    data = name.encode("cp932")
    return bytes([len(data)]) + data


def ida_mask(data, flags, key):
    out = bytearray()
    for value in data:
        stored = value
        if flags & 1:
            stored ^= 255
        if flags & 2:
            stored ^= key
        if flags & 8:
            stored = (stored - key) & 255
        out.append(stored)
        key = value
    return out


def ida(items):
    names = [ida_string(name, wide) for name, _, _, _, _, wide in items]
    start = 8 + sum(44 + len(n) for n in names)
    table, body = bytearray(), bytearray()
    for (_, wire, plain, flags, key, _), name in zip(items, names):
        table.extend(pack("<III8xII16x", 44 + len(name), start + len(body), len(plain), flags, key))
        table.extend(name)
        body.extend(ida_mask(wire, flags, key))
    return b"XAF\0" + pack("<I", 0x11400) + table + body


def ida_literal_rle(data):
    return pack("<I", len(data)) + b"".join(bytes([len(piece)]) + piece for piece in (data[i:i + 63] for i in range(0, len(data), 63)))


def icon(color):
    def chunk(tag, data):
        from zlib import crc32
        return pack(">I", len(data)) + tag + data + pack(">I", crc32(tag + data))

    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", pack(">IIBBBBB", 1, 1, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", compress(b"\0" + color)) + chunk(b"IEND", b""))


def seraph(groups):
    directory = bytearray(pack("<I", len(groups)))
    directory.extend(pack("<I", sum(map(len, groups))))
    body = bytearray()
    relative, expected = [], []
    for group_at, group in enumerate(groups):
        directory.extend(pack("<II", len(body), len(group)))
        position = 0
        table = bytearray(pack("<I", position))
        retained = []
        for slot, (wire, plain) in enumerate(group):
            body.extend(wire)
            position += len(wire)
            table.extend(pack("<I", position))
            if wire:
                retained.append((f"{group_at}-{slot:05}.cts", plain))
        relative.insert(0, table)
        expected[:0] = retained
    pointer = bytearray(40)
    pack_into("<I", pointer, 4, 32)
    pack_into("<I", pointer, 28, 40)
    return body, pointer + directory + b"".join(relative), expected


LIGHTVN_KEY = b"d6c5fKI3GgBWpZF3Tz6ia3kF0"


def lightvn(data, limit):
    output = bytearray(data)
    take = len(data) if limit < 0 else min(len(data), limit)
    for i in range(take):
        output[i] ^= LIGHTVN_KEY[i % len(LIGHTVN_KEY)]
    for i in range(1, take):
        output[-i] ^= LIGHTVN_KEY[i % len(LIGHTVN_KEY)]
    return output


def hypack(items, version):
    table, body = bytearray(), bytearray()
    for stem, extension, packed, plain, codec in items:
        names = (field(stem, 21) if stem else bytes(21))
        ext = extension.encode("ascii")
        assert len(ext) <= 3
        table.extend(names + ext.ljust(3, b"\0") + pack("<I", len(body)))
        if version == 0x100:
            table.extend(pack("<I", len(packed)))
        else:
            table.extend(pack("<IIB3x", len(plain), len(packed), codec))
            if version >= 0x300:
                table.extend(bytes(8))
        body.extend(packed)
    return pack("<6sHII", b"HyPack", version, len(body), len(items)) + body + table


def cocotte_stored(parts):
    order = list(range(256))
    stored = bytearray()
    for part in parts:
        rotation = sorted(range(len(part)), key=lambda i: part[i:] + part[:i])
        row = pack("<H", rotation.index(0)) + bytes(part[i - 1] for i in rotation)
        stored.extend(pack("<HH", len(row) + 4, len(part)))
        for data in row:
            rank = order.index(data)
            stored.append(rank)
            order.insert(0, order.pop(rank))
    return stored


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    positive, negatives = [], []

    def emit(target, id_, tag, filename, data, *, entries=None, companions=(), **metadata):
        base = "构造输入" if target is positive else "反例输入"
        source = Path(id_) / filename
        selected = root / base / id_
        path = root / base / source
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        for leaf, body in companions:
            child = selected / leaf
            child.parent.mkdir(parents=True, exist_ok=True)
            child.write_bytes(body)
        record = dict(id=id_, tag=tag, owner=OWNERS[tag], source=source.as_posix(), sample="构造文件",
                      sourceSha256=checksum(data).lower(), **metadata)
        if entries is not None:
            record["rows"] = [dict(name=name, sha256=checksum(body)) for name, body in entries]
        target.append(record)

    one = b"mode=listing\r\nsection=archive\r\n"
    two = b"A reference file with mixed header fields." * 4
    paths = ["MUSIC.TXT", "ROT.ISF", "NOT.SNR", "MASK.ISF"]
    scripts = [(one, one), ikura_script(0x9795, two), ikura_script(0xd197, one), ikura_script(0xce89, two, 0x94)]
    wire = ikura([(name, stored) for name, (stored, _) in zip(paths, scripts)])
    emit(positive, "ikura", "IKURA/GDL", "PACK", wire, entries=[(name.lower(), out) for name, (_, out) in zip(paths, scripts)],
         variant="原样及轮转、取反、异或的脚本")
    emit(negatives, "ikura-truncated", "IKURA/GDL", "PACK", wire[:-5])

    repeat = b"Z" * 35
    zlib = compress(two, 9)
    items = [("docs/案内.txt", one, one, 0, 0, False), ("res/走査.txt", ida_literal_rle(zlib), two, 0x1f, 0xa7, True),
             ("zz.txt", pack("<I", len(repeat)) + bytes([0x40 | len(repeat), ord("Z")]), repeat, 4, 0, False)]
    wire = ida(items)
    emit(positive, "ida", "IDA", "bundle.ida", wire, entries=[(name, data) for name, _, data, *_ in items], variant="链式掩码、RLE 与 zlib，含 UTF-16 名称")
    wrong = bytearray(wire)
    pack_into("<I", wrong, 12, len(wire) + 1)
    emit(negatives, "ida-range", "IDA", "bundle.ida", wrong)

    a, b, c = [icon(color) for color in [b"\x20\x30\x40", b"\x10\x80\x90", b"\xff\x23\x74"]]
    body, sidecar, expected = seraph([[(a, a), (b"", b""), (compress(b), b)], [(pack("<I", 1) + compress(c), c)]])
    emit(positive, "seraph", "SERAPH/ARCH", "ArchPac.dat", body, entries=expected, companions=[("ScnPac.dat", sidecar)],
         variant="ScnPac 尾部目录，倒序两组、空槽及两种 zlib")
    emit(negatives, "seraph-missing-directory", "SERAPH/ARCH", "ArchPac.dat", body)

    files = [("text/item.txt", "Data/packed/001.blob", one), ("art/icon.png", "Data/packed/002.blob", a),
             ("res/book.dat", "Data/packed/003.blob", bytes(range(251)) * 2)]
    logical = {name: physical for name, physical, _ in files}
    directory = lightvn(json.dumps(logical, ensure_ascii=False, separators=(",", ":")).encode("utf-8"), -1)
    emit(positive, "lightvn", "MCDAT/LightVN", "Data/_/0.mcdat", directory, entries=[(name, data) for name, _, data in files],
         companions=[(path, lightvn(data, 100)) for _, path, data in files], variant="映射内的原目录名、短与长资源的首尾掩码")
    unknown = lightvn(b'{"preserved.txt":"../out.txt"}', -1)
    emit(negatives, "lightvn-path-traversal", "MCDAT/LightVN", "Data/_/0.mcdat", unknown)
    emit(negatives, "lightvn-wrong-folder", "MCDAT/LightVN", "Data/0.mcdat", directory)

    mariel = b"M" * 22
    mariel_wire = pack("<I", 0x40000000) + b"M\xe0\x15"
    packed_cocotte = cocotte_stored([b"banana:12345", b"cocoa directory"])
    cocotte = b"banana:12345cocoa directory"
    for version in (0x100, 0x200, 0x300, 0x301):
        items = [("", "txt", one, one, 0)]
        if version == 0x200:
            items += [("repeat", "txt", mariel_wire, mariel, 1)]
        elif version >= 0x300:
            items += [("stored", "bin", packed_cocotte, cocotte, 2), ("reverse", "txt", bytes(x ^ 255 for x in two), two, 3)]
        data = hypack(items, version)
        rows = [(f"{stem or f'{i:05}'}.{ext}", plain) for i, (stem, ext, _, plain, _) in enumerate(items)]
        emit(positive, f"hypack-{version:03x}", "PAK/HyPack", "pack.pak", data, entries=rows, variant=f"目录版本 0x{version:03x}")
    emit(negatives, "hypack-index-cut", "PAK/HyPack", "pack.pak", data[:-1])
    assert {row["tag"] for row in positive} == OWNERS.keys()
    dump(root / "构造样本期望.json", positive)
    dump(root / "反例样本期望.json", negatives)


def run_cases(root, result, command, red):
    positive = read(root / "构造样本期望.json")
    negatives = read(root / "反例样本期望.json")
    result.mkdir(exist_ok=True, parents=True)
    if appdata := os.environ.get("BLUEBOX_FIXTURE_APPDATA"):
        os.environ["APPDATA"] = appdata
        os.environ["LOCALAPPDATA"] = appdata

    def scan(case, base):
        folder = root / base / case["id"]
        source = (root / base / case["source"]).relative_to(folder).as_posix()
        path = result / (case["id"] + ".json")
        run(command, "--scan", folder, "--report", path, "--rules-only")
        report = read(path)
        assert Path(report["selectedFolder"]).resolve() == folder.resolve(), case["id"]
        return {r["reader"] for r in report["readerTrials"] if r["source"].replace("\\", "/") == source and r["reason"] == "accepted"}

    if red:
        with ThreadPoolExecutor(max_workers=3) as pool:
            missing = list(pool.map(lambda c: c["owner"] not in scan(c, "构造输入"), positive))
        assert all(missing), missing
        dump(result / "基线.json", [{"id": c["id"], "missing": miss} for c, miss in zip(positive, missing)])
        print(len(positive), "positive archives rejected by baseline")
        return

    refs = {row["source"]: row for row in read(root / "原版构造样本.json")}

    def confirmed(case):
        folder = root / "构造输入" / case["id"]
        source = root / "构造输入" / case["source"]
        path_in_selection = source.relative_to(folder).as_posix()
        assert checksum(source.read_bytes()).lower() == case["sourceSha256"]
        assert scan(case, "构造输入") == {case["owner"]}, case["id"]
        ref = refs[case["source"]]
        assert ref.get("owner") == case["owner"], (case["id"], ref)
        project = result / case["id"]
        run(command, "--extract", folder, "--output", project, "--rules-only", "--no-compose")
        assets = [a for a in lines(project / "assets.jsonl") if a["package"].replace("\\", "/") == path_in_selection]
        organized = {r["id"]: r for r in lines(project / "整理结果" / "资源清单.jsonl")}
        count = read(project / "运行结果.json")
        assert count["unreadablePackages"] == count["unexportedEntries"] == 0, (case["id"], count)
        assert len(assets) == len(case["rows"]) == len(ref["rows"]), (case["id"], assets, ref)
        for asset, expected, original in zip(assets, case["rows"], ref["rows"]):
            assert asset["originalName"].replace("\\", "/") == original["name"].replace("\\", "/") == expected["name"], (case["id"], asset, original)
            assert not asset["error"] and checksum(Path(asset["rawPath"]).read_bytes()) == asset["sha256"] == original["sha256"] == expected["sha256"], (case["id"], asset, original)
            output = project / "整理结果" / organized[asset["id"]]["output"]
            assert checksum(output.read_bytes()) == (asset.get("previewSha256") or asset["sha256"]), (case["id"], output)
        return dict(**case, entries=len(assets), scope=SCOPES[case["tag"]], implementation="IkuraIdaAndHypackArchives.cs、SeraphAndLightVnArchives.cs",
                    referenceMode=ref["referenceMode"], reference="GARbro 逐项名称和内容字节一致")

    def refused(case):
        accepted = scan(case, "反例输入")
        assert case["owner"] not in accepted, (case["id"], accepted)
        return dict(**case, accepted=sorted(accepted))

    with ThreadPoolExecutor(max_workers=3) as pool:
        passed = list(pool.map(confirmed, positive))
        rejected = list(pool.map(refused, negatives))
    dump(result / "封包验收明细.json", [{**row, "source": "构造输入/" + row["source"]} for row in passed])
    dump(result / "窗口输入.json", [dict(key=row["id"], reader=row["owner"],
        folder=str((root / "构造输入" / row["id"]).resolve()), reference=str((result / row["id"]).resolve())) for row in passed])
    dump(result / "反例核验.json", rejected)
    print(len({row["owner"] for row in passed}), "owners;", len(passed), "archives;",
          sum(row["entries"] for row in passed), "entries;", len(rejected), "negative cases")


if __name__ == "__main__":
    action, directory = sys.argv[1:3]
    if action == "create":
        create(Path(directory))
    elif action in {"red", "verify"}:
        run_cases(Path(directory), Path(sys.argv[3]), sys.argv[4:], action == "red")
    else:
        raise SystemExit("Usage: create ROOT | red ROOT RESULT COMMAND | verify ROOT RESULT COMMAND")
