"""Verify CatSystem and FrontWing archive directories and extracted bytes."""

from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from struct import pack, pack_into
import os
import sys
import zlib

from console_archive_folder_ports import checksum, dump, field, lines, read, run


OWNERS = {
    "BinV1/CSPACK": "ArcFormats|GameRes.Formats.CatSystem.BinOpenerV1",
    "ZT/PACK": "ArcFormats|GameRes.Formats.CatSystem.ZtOpener",
    "DAT/IRIS": "ArcExtra|GameRes.Formats.CatSystem.IrisPckOpener",
    "DAT/TIMELEAP": "ArcFormats|GameRes.Formats.FrontWing.DatOpener",
    "PAC/TLP": "ArcFormats|GameRes.Formats.FrontWing.TlpOpener",
}
SCOPES = {
    "BinV1/CSPACK": "7 位变长字符串、UTF-16LE 名称与由绝对位置确定的条目还原。",
    "ZT/PACK": "相对同级与子级指针、多层目录、zlib 载荷与空条目。",
    "DAT/IRIS": "多个 UTF-16LE 目录组、按填充长度定位条目及原始载荷。",
    "DAT/TIMELEAP": "尾部 80 字节目录，两种目录和载荷的存储方式。",
    "PAC/TLP": "类型 0 的目录及指定长度的载荷前缀变换，复核专用哨兵和 zlib。",
}
TLP_MARKER = "data/ajfkur3h45n56d7u78a7nh9u7iI8ny0fau6i4al27we4hfuelnrg"


def seven_bit(value):
    result = bytearray()
    while value > 127:
        result.append(0x80 | (value & 127))
        value >>= 7
    result.append(value)
    return result


def bin_v1(entries):
    names = [name.encode("utf-16le") for name, _ in entries]
    encoded_names = [bytes(seven_bit(len(name))) + name for name in names]
    cursor = 8 + sum(len(name) + 4 for name in encoded_names) + 1
    table = bytearray(b"aDg@" + bytes(4))
    payload = bytearray()
    for name, (_, stored) in zip(encoded_names, entries):
        table.extend(name + pack("<I", cursor))
        payload.extend((byte + (cursor + i) * 0x9d + i * 0x773) & 255 for i, byte in enumerate(stored))
        cursor += len(stored)
    table.append(0)
    return bytes(table + payload)


def utf16_name(name):
    return name.encode("utf-16le") + b"\0\0"


def iris(groups):
    result = bytearray(b"IRISPCK" + bytes(17))
    for dirname, entries in groups:
        name = utf16_name(dirname)
        result.extend(bytes(8) + pack("<II", len(name), 0) + name + pack("<IIII", 0, len(entries), 0, 0))
        padded = bytearray()
        for filename, payload, alignment in entries:
            filename = utf16_name(filename)
            occupied = (len(payload) + alignment - 1) // alignment * alignment
            result.extend(bytes(8) + pack("<III", len(payload), occupied, len(filename)) + bytes(12) + filename)
            padded.extend(payload + b"\xdd" * (occupied - len(payload)))
        result.extend(padded)
    return bytes(result)


def zt_record(name, body, next_entry=0, child=0):
    directory = body is None
    packed = zlib.compress(body) if body else b""
    return pack("<IIII", next_entry, child, 0x110 + len(packed), int(directory)) + field(name, 0x104) + pack(
        "<II", len(packed), len(body) if body else 0) + packed


def hierarchy_zt(first, second):
    top = zt_record("root.ini", first)
    inner = zt_record("場面.txt", second, 0x11c + len(zlib.compress(second)))
    final = zt_record("empty.txt", b"")
    return zt_record("parts", None, 0x11c, 0x11c + len(top)) + top + inner + zt_record("child", None, child=0x11c) + final + bytes(4)


def swap_nibbles(value):
    return (value >> 4) | ((value & 15) << 4)


def encrypt_timeleap(data):
    key = b"\xff\xff\xff\x01\x9c\xaa\xa5\x00\x30\xff\x77"
    output = bytearray(data)
    for i in range(2, len(output), 6):
        output[i] = swap_nibbles(output[i])
    for i in range(0, len(output), 3):
        output[i] ^= key[(i // 5) % 5 + i % 6]
    for i in range(1, len(output), 4):
        output[i] = (-output[i]) & 255
    return bytes(output)


def timeleap(entries, encrypted):
    body, table = bytearray(), bytearray()
    for name, data in entries:
        table.extend(field(name, 64) + pack("<IIII", len(body), 0, len(data), 0))
        body.extend(encrypt_timeleap(data) if encrypted else data)
    if encrypted:
        table = bytes(map(swap_nibbles, table))
    return bytes(body + table + pack("<I", len(entries)))


def tlp_mask(data, prefix):
    output = bytearray(data)
    for i in range(min(len(data), prefix)):
        byte = data[i]
        output[i] = ((byte << 1) & 255 | (byte >> 7)) ^ (0xcb if i == 0 else 1)
    return bytes(output)


def tlp(entries, limit=5, marker=TLP_MARKER):
    cursor = 32 + (len(entries) + 1) * 0x110
    index = bytearray(field(marker, 0x104) + bytes(12))
    body = bytearray()
    for name, data in entries:
        packed = zlib.compress(data)
        index.extend(field(name, 0x104) + pack("<III", cursor, len(data), len(packed)))
        body.extend(tlp_mask(packed, limit))
        cursor += len(packed)
    header = bytearray(32)
    header[:7] = b"TLP_DAT"
    pack_into("<I", header, 16, len(entries) + 1)
    header[25] = limit * 2
    return bytes(header) + tlp_mask(index, len(index)) + body


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    cases, negatives = [], []

    def emit(target, key, tag, filename, data, *, entries=None, **metadata):
        folder = "构造输入" if target is cases else "反例输入"
        source = Path(key) / filename
        path = root / folder / source
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        row = dict(id=key, tag=tag, source=source.as_posix(), sourceSha256=checksum(data).lower(),
                   owner=OWNERS[tag], sample="构造文件", **metadata)
        if entries is not None:
            row["rows"] = [dict(name=name, sha256=checksum(body)) for name, body in entries]
        target.append(row)

    one = b"dialogue=next\nline=13\n" + bytes(range(16, 81))
    two = "札幌\r\nscene=9\r\n".encode("utf-8")
    tag = "BinV1/CSPACK"
    entries = [("script/序章.txt", one), ("config/" + "frame" * 15 + ".ini", two)]
    wire = bin_v1(entries)
    emit(cases, "bin-v1", tag, "bundle.bin", wire, entries=entries, variant="Unicode 层级和跨字节名称长度")
    damaged = bytearray(wire)
    pack_into("<I", damaged, 9 + len(entries[0][0].encode("utf-16le")), 9)
    emit(negatives, "bin-v1-overlap", tag, "bundle.bin", damaged)
    emit(negatives, "bin-v1-length", tag, "bundle.bin", wire[:8] + b"\xff" * 5 + wire[13:])

    tag = "DAT/IRIS"
    groups = [("場面/一", [("脚本.txt", one, 16), ("sub.ini", two, 64)]), ("", [("base.ini", one + two, 32)])]
    wire = iris(groups)
    emit(cases, "iris", tag, "bundle.dat", wire,
         entries=[("場面/一/脚本.txt", one), ("場面/一/sub.ini", two), ("base.ini", one + two)],
         variant="多组目录含根目录，分别按 16、64、32 字节填充", referenceMode="original-reflection")
    damaged = bytearray(wire)
    group_name = utf16_name(groups[0][0])
    pack_into("<I", damaged, 24 + 32 + len(group_name) + 12, 1)
    emit(negatives, "iris-padded-size", tag, "bundle.dat", damaged)
    emit(negatives, "iris-truncated", tag, "bundle.dat", wire[:-2])

    tag = "ZT/PACK"
    wire = hierarchy_zt(one, two)
    emit(cases, "zt", tag, "bundle.zt", wire,
         entries=[("root.ini", one), ("parts/場面.txt", two), ("parts/child/empty.txt", b"")],
         variant="两级子目录，zlib 与零长度条目")
    damaged = bytearray(wire)
    pack_into("<I", damaged, 4, 4)
    emit(negatives, "zt-bad-child", tag, "bundle.zt", damaged)

    tag = "DAT/TIMELEAP"
    entries = [("scene_01.txt", one), ("札幌.ini", two)]
    plain = timeleap(entries, False)
    emit(cases, "timeleap-plain", tag, "bundle.dat", plain, entries=entries, variant="原样尾目录")
    wire = timeleap(entries, True)
    emit(cases, "timeleap-encrypted", tag, "bundle.dat", wire, entries=entries, variant="半字节交换目录及三段载荷变换")
    damaged = bytearray(plain)
    pack_into("<I", damaged, len(one) + len(two) + 72, 0x10000)
    emit(negatives, "timeleap-truncated-payload", tag, "bundle.dat", damaged)

    tag = "PAC/TLP"
    entries = [("data/scene.txt", one), ("data/設定.ini", two)]
    wire = tlp(entries)
    emit(cases, "tlp-prefix", tag, "bundle.pac", wire, entries=entries, variant="类型 0，载荷前五字节，含哨兵的目录")
    emit(cases, "tlp-no-prefix", tag, "bundle.pac", tlp(entries, 0), entries=entries, variant="相同目录与零载荷前缀")
    emit(negatives, "tlp-sentinel", tag, "bundle.pac", tlp(entries, marker="data/unrelated"))
    damaged = bytearray(wire)
    damaged[24] = 2
    emit(negatives, "tlp-type", tag, "bundle.pac", damaged)

    assert {case["tag"] for case in cases} == OWNERS.keys()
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
        assert len(assets) == len(case["rows"]) == len(reference["rows"]), (case["id"], assets)
        assert read(project / "运行结果.json")["unexportedEntries"] == 0, case["id"]
        for asset, ref, expected in zip(assets, reference["rows"], case["rows"]):
            assert asset["originalName"].replace("\\", "/") == ref["name"].replace("\\", "/") == expected["name"], (case["id"], asset, ref, expected)
            assert not asset["error"], (case["id"], asset)
            assert checksum(Path(asset["rawPath"]).read_bytes()) == asset["sha256"] == ref["sha256"] == expected["sha256"], (case["id"], asset, ref)
            organized = project / "整理结果" / org[asset["id"]]["output"]
            assert checksum(organized.read_bytes()) == (asset.get("previewSha256") or asset["sha256"]), (case["id"], organized, asset)
        result_row = {key: value for key, value in case.items() if key != "referenceMode"}
        return dict(**result_row, entries=len(assets), implementation="CatAndFrontWingArchives.cs", scope=SCOPES[case["tag"]],
                    referenceMode=reference["referenceMode"], reference="GARbro 名称及逐项还原数据一致")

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
