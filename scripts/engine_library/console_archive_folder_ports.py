"""Compare console archive extraction through the folder picker with GARbro."""

from concurrent.futures import ThreadPoolExecutor
from hashlib import sha256
from pathlib import Path
from struct import pack, pack_into
import json
import os
import subprocess
import sys


OWNERS = {
    "DAT/GPDA": "MAGES.GpdaOpener",
    "ARC/Princess Soft ARC20": "MAGES.ARC20Opener",
    "DAT/FARC Rozen Maiden PS3 archive": "MAGES.FARCOpener",
    "DAT/CASN ShinHayarigami": "NipponIchi.CASNOpener",
    "DAT/PS_FS ShinHayarigami2": "NipponIchi.PSFSOpener",
    "HFA": "HuneX.HfaOpener",
    "PAC/PS2": "DigitalWorks.PacPS2Opener",
}
OWNERS = {tag: "ArcFormats|GameRes.Formats." + name for tag, name in OWNERS.items()}
SCOPES = {
    "DAT/GPDA": "16 字节目录、长度前缀的 CP932 文件名与原始载荷。",
    "ARC/Princess Soft ARC20": "绝对名称偏移及 2048 字节扇区寻址。",
    "DAT/FARC Rozen Maiden PS3 archive": "相对名称偏移、绝对载荷定位及空槽跳过。",
    "DAT/CASN ShinHayarigami": "大端计数及载荷地址、变长 ASCII 条目名。",
    "DAT/PS_FS ShinHayarigami2": "大端固定目录、普通载荷及去除 16 字节的前置封装。",
    "HFA": "原始条目、LenZu 稀疏与稠密 Huffman 码表、继承的 DSC 及 BSE 1.00 和 1.01 还原。",
    "PAC/PS2": "独立名称表、原始条目、零值初始字典的 LZS 以及嵌套 LZS。",
}


def checksum(data):
    return sha256(data).hexdigest().upper()


def dump(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding="utf-8")


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def lines(path):
    return [json.loads(line) for line in path.read_text(encoding="utf-8-sig").splitlines() if line]


def cstr(name, encoding="cp932"):
    return name.encode(encoding) + b"\0"


def field(name, width):
    text = cstr(name)
    assert len(text) <= width
    return text.ljust(width, b"\0")


def bits_to_bytes(bits):
    bits = bits.ljust((len(bits) + 7) // 8 * 8, "0")
    return bytes(int(bits[i:i + 8], 2) for i in range(0, len(bits), 8))


def gpda(entries):
    names_at = 16 + 16 * len(entries)
    names = [cstr(name) for name, _ in entries]
    payload_at = names_at + sum(4 + len(name) for name in names)
    directory = bytearray()
    for (_, data), name in zip(entries, names):
        directory.extend(pack("<IIII", payload_at, 0, len(data), names_at))
        names_at += 4 + len(name)
        payload_at += len(data)
    names = b"".join(pack("<I", len(name)) + name for name in names)
    return b"GPDA" + pack("<III", payload_at, 0, len(entries)) + directory + names + b"".join(data for _, data in entries)


def arc20(entries):
    names_at = 16 + 16 * len(entries)
    names = [cstr(name) for name, _ in entries]
    name_end = names_at + sum(map(len, names)) - 1
    header = bytearray(b"ARC " + pack("<III", len(entries), name_end, 0))
    for i, ((_, data), name) in enumerate(zip(entries, names), 1):
        assert len(data) <= 2048
        header.extend(pack("<IIII", names_at, i, len(data), 0))
        names_at += len(name)
    header.extend(b"".join(names))
    for i, (_, data) in enumerate(entries, 1):
        header.extend(bytes(i * 2048 - len(header)))
        header.extend(data)
    return bytes(header)


def farc(entries):
    names = [cstr(name) for name, _ in entries]
    index = bytearray(36)
    index[:4] = b"FARC"
    pack_into("<I", index, 20, len(entries))
    name_at = 0
    payload_at = len(index) + 20 * len(entries) + sum(map(len, names))
    for (_, data), name in zip(entries, names):
        index.extend(pack("<IIIII", payload_at if data else 0, len(data), 0, 0, name_at))
        name_at += len(name)
        payload_at += len(data)
    return index + b"".join(names) + b"".join(data for _, data in entries)


def casn(entries):
    names = [cstr(name, "ascii") for name, _ in entries]
    header = bytearray(10 * len(entries) + 30)
    header[:4] = b"CASN"
    pack_into(">H", header, 6, len(entries))
    payload_at = len(header) + sum(10 + len(name) for name in names)
    for (_, data), name in zip(entries, names):
        header.extend(pack(">II", payload_at, len(data)) + name + b"\x00\x0c")
        payload_at += len(data)
    return header + b"".join(data for _, data in entries)


def psfs(entries):
    header = bytearray(b"PS_FS_V1" + pack(">II", len(entries), 0))
    payload_at = len(header) + 64 * len(entries)
    for name, data in entries:
        header.extend(field(name, 48) + pack(">IIII", 0, len(data), 0, payload_at))
        payload_at += len(data)
    return header + b"".join(data for _, data in entries)


def hfa(entries):
    index = bytearray(b"HUNEXGGEFA10" + pack("<I", len(entries)))
    offset = 0
    for name, data in entries:
        index.extend(field(name, 96) + pack("<II", offset, len(data)) + bytes(24))
        offset += len(data)
    return index + b"".join(data for _, data in entries)


def lenzu(dense):
    four = b"Hune"
    last = b"!"
    header = bytearray(0x36)
    header[:15] = b"LenZuCompressor"
    pack_into("<I", header, 0x20, len(four) * 2 + len(last))
    header[0x31:0x36] = bytes((3, 2, 0, 0, 1))
    weights = (b"\0" + pack("<8I", 5, 0, 0, 7, 0, 0, 0, 0)) if dense else (
        bytes((2, 0)) + pack("<I", 5) + bytes((3,)) + pack("<I", 7))
    # Code 0 maps to length symbol 3, code 1 to symbol 0.
    bits = "00" + "".join(f"{byte:08b}" for byte in four) + "100" + "01" + f"{last[0]:08b}"
    return header + weights + bits_to_bytes(bits), four + four + last


def dsc(data):
    assert set(data) == {65, 66}
    key = 0x12345678
    header = b"DSC FORMAT 1.00\0" + pack("<IIII", key, len(data), len(data), 0)
    weights = bytearray()
    for symbol in range(512):
        product = (key * 0x015A4E35) & 0xffffffff
        key = (product + 1) & 0xffffffff
        weights.append(((product >> 16) + (symbol in {65, 66})) & 255)
    return header + weights + bits_to_bytes("".join("0" if x == 65 else "1" for x in data))


def bse(data, version):
    def signed(value):
        value &= 0xffffffff
        return value if value < 0x80000000 else value - 0x100000000

    def next_word():
        nonlocal key
        if version == 0x100:
            mixed = ((signed(key * 257) >> 8) + key * 97 + 23) ^ 0xa6cd9b75
        else:
            mixed = ((signed(key * 127) >> 7) + key * 83 + 53) ^ 0xb97a7e5c
        mixed &= 0xffffffff
        key = signed((mixed >> 16) | (mixed << 16))
        return key

    key = signed(0xca29da29)
    header = b"BSE 1.\0\0" + pack("<HHI", version, 0, key & 0xffffffff)
    assert len(data) >= 64
    encoded = bytearray(64)
    used = set()
    for _ in range(64):
        pos = next_word() & 63
        while pos in used:
            pos = (pos + 1) & 63
        used.add(pos)
        shift = next_word() & 7
        direction = next_word() & 1
        shift = (8 - shift) & 7 if direction else shift
        symbol = (data[pos] << shift) | (data[pos] >> (8 - shift))
        encoded[pos] = (symbol + next_word()) & 255
    return header + encoded + data[64:]


def pac(entries, names_first):
    index_end = 12 + 8 * len(entries)
    body = b"".join(data for _, data in entries)
    names = b"".join(field(name, 64) for name, _ in entries)
    names_at = index_end if names_first else index_end + len(body)
    payload_at = index_end + (len(names) if names_first else 0)
    index = bytearray(b"PAC\0" + pack("<II", names_at, len(entries)))
    for _, data in entries:
        index.extend(pack("<II", payload_at, len(data)))
        payload_at += len(data)
    return index + (names + body if names_first else body + names)


def lzs_literals(data):
    return b"LZS\0" + pack("<I", len(data)) + b"".join(
        bytes([(1 << len(data[i:i + 8])) - 1]) + data[i:i + 8] for i in range(0, len(data), 8))


def nexas(entries):
    offset = 12 + 44 * len(entries)
    index = bytearray(b"PAC\0" + pack("<II", len(entries), 0))
    for name, data in entries:
        index.extend(field(name, 32) + pack("<III", offset, len(data), len(data)))
        offset += len(data)
    return index + b"".join(data for _, data in entries)


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    positives, negatives = [], []

    def save_case(key, tag, file, wire, rows, variant):
        source = Path(key) / file
        path = root / "构造输入" / source
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(wire)
        positives.append(dict(id=key, owner=OWNERS[tag], tag=tag, source=source.as_posix(),
                              sourceSha256=checksum(wire).lower(), sample="构造文件", variant=variant,
                              rows=[dict(name=name, sha256=checksum(data)) for name, data in rows]))

    def save_negative(key, tag, file, wire, *, expected_owner=None, healthy=None):
        source = Path(key) / file
        path = root / "反例输入" / source
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(wire)
        negatives.append(dict(id=key, owner=OWNERS[tag], source=source.as_posix(),
                              expectedOwner=expected_owner, healthy=healthy))

    text = b"Console script declaration\r\nchapter=5\r\n"
    table = b"Resource comment\nitems=2\n"
    local = [("日本語/scene.txt", text), ("配置.ini", table)]
    ascii_names = [("story/scene.txt", text), ("notes.ini", table)]

    wire = gpda(local)
    save_case("gpda", "DAT/GPDA", "bundle.dat", wire, local, "绝对名称与载荷偏移，CP932 子目录")
    damaged = bytearray(wire)
    pack_into("<I", damaged, 48, 0xffffffff)
    save_negative("gpda-name-size", "DAT/GPDA", "archive.dat", damaged)
    save_negative("gpda-unsafe-name", "DAT/GPDA", "archive.dat", gpda([("../escape.txt", text)]))

    arc = "ARC/Princess Soft ARC20"
    wire = arc20(local)
    save_case("arc20", arc, "bundle.arc", wire, local, "双扇区与 CP932 层级名称")
    damaged = bytearray(wire)
    pack_into("<I", damaged, 20, 0xffffffff)
    save_negative("arc20-sector", arc, "archive.arc", damaged)

    farc_tag = "DAT/FARC Rozen Maiden PS3 archive"
    wire = farc([local[0], ("unused.txt", b""), local[1]])
    save_case("farc", farc_tag, "bundle.dat", wire, local, "相对名称池，跳过夹在有效条目间的空目录槽")
    damaged = bytearray(wire)
    pack_into("<I", damaged, 36, 36)
    save_negative("farc-offset", farc_tag, "archive.dat", damaged)

    casn_tag = "DAT/CASN ShinHayarigami"
    wire = casn(ascii_names)
    save_case("casn", casn_tag, "bundle.dat", wire, ascii_names, "大端目录和两个不等长的名称")
    damaged = bytearray(wire)
    data_at = int.from_bytes(damaged[50:54], "big")
    damaged[58:data_at] = b"x" * (data_at - 58)
    save_negative("casn-terminator", casn_tag, "archive.dat", damaged)

    psfs_tag = "DAT/PS_FS ShinHayarigami2"
    wire = psfs([(local[0][0], bytes(16) + text), local[1]])
    save_case("psfs", psfs_tag, "bundle.dat", wire, local, "一个普通条目，一个需跳过前置封装的条目")
    save_negative("psfs-short-prefix", psfs_tag, "archive.dat", psfs([("bad.txt", b"\0x")]))

    sparse, sparse_plain = lenzu(False)
    dense, dense_plain = lenzu(True)
    body = bytes(range(32, 96)) + b"BSE tail"
    dsc_plain = b"AABBABAABABBAAAB"
    stored = [("notes.txt", text), ("疎.txt", sparse), ("密.txt", dense), ("dsc.txt", dsc(dsc_plain)),
              ("bse100.txt", bse(body, 0x100)), ("bse101.txt", bse(body, 0x101))]
    restored = [text, sparse_plain, dense_plain, dsc_plain, body, body]
    save_case("hfa", "HFA", "bundle.hfa", hfa(stored), [(name, data) for (name, _), data in zip(stored, restored)],
              "LenZu 两种码表及回引，DSC，BSE 两种版本与普通条目")
    save_negative("hfa-magic", "HFA", "archive.hfa", b"HUNEWRONG123" + hfa(stored)[12:])
    save_negative("hfa-length", "HFA", "archive.hfa", hfa(stored)[:-1])
    save_negative("hfa-broken-entry", "HFA", "archive.hfa", hfa([("healthy.txt", text), ("broken.txt", sparse[:-3])]),
                  expected_owner=OWNERS["HFA"], healthy=dict(name="healthy.txt", sha256=checksum(text)))

    single = b"\0\0\0x"
    coded = b"LZS\0" + pack("<I", len(single)) + b"\x02\x00\x00x"
    nested = b"nested LZS payload bytes\n"
    stored = [("notes.txt", text), ("空白.txt", coded), ("nested.txt", lzs_literals(lzs_literals(nested)))]
    restored = [text, single, nested]
    for first in (True, False):
        save_case("pac-ps2-names-first" if first else "pac-ps2-names-last", "PAC/PS2", "bundle.pac", pac(stored, first),
                  [(name, data) for (name, _), data in zip(stored, restored)],
                  ("前置" if first else "尾置") + "独立名称表，零值字典与双层 LZS")
    damaged = bytearray(pac(stored, True))
    pack_into("<I", damaged, 12, 36)
    save_negative("pac-metadata-overlap", "PAC/PS2", "archive.pac", damaged)
    save_negative("pac-nexas", "PAC/PS2", "archive.pac", nexas(ascii_names),
                  expected_owner="ArcFormats|GameRes.Formats.NeXAS.PacOpener")

    assert {row["tag"] for row in positives} == OWNERS.keys()
    dump(root / "构造样本期望.json", positives)
    dump(root / "反例样本期望.json", negatives)


def run(command, *arguments):
    proc = subprocess.run([*map(str, command), *map(str, arguments)], capture_output=True, timeout=100)
    if proc.returncode:
        raise RuntimeError((arguments, proc.returncode, proc.stderr[-400:]))


def run_cases(root, result, command, mode, scopes=SCOPES, implementation="ConsoleArchiveDirectories.cs"):
    positives = read(root / "构造样本期望.json")
    negatives = read(root / "反例样本期望.json")
    result.mkdir(exist_ok=True, parents=True)
    if appdata := os.environ.get("BLUEBOX_FIXTURE_APPDATA"):
        os.environ["APPDATA"] = appdata
        os.environ["LOCALAPPDATA"] = appdata

    def scan(case, folder):
        source = root / folder / case["source"]
        report = result / (case["id"] + ".json")
        run(command, "--scan", source.parent, "--report", report, "--rules-only")
        data = read(report)
        assert Path(data["selectedFolder"]).resolve() == source.parent.resolve()
        return {row["reader"] for row in data["readerTrials"] if row["reason"] == "accepted" and row["source"] == source.name}

    if mode == "red":
        with ThreadPoolExecutor(max_workers=3) as pool:
            missing = list(pool.map(lambda case: case["owner"] not in scan(case, "构造输入"), positives))
        dump(result / "基线.json", [{"id": case["id"], "missing": miss} for case, miss in zip(positives, missing)])
        assert all(missing), missing
        print(len(positives), "positive archives rejected by the baseline")
        return

    references = {row["source"]: row for row in read(root / "原版构造样本.json")}

    def extract(case, folder):
        source = root / folder / case["source"]
        project = result / case["id"]
        run(command, "--extract", source.parent, "--output", project, "--rules-only", "--no-compose")
        assets = lines(project / "assets.jsonl")
        organized = {row["id"]: row for row in lines(project / "整理结果" / "资源清单.jsonl")}
        for asset in assets:
            item = organized[asset["id"]]
            assert checksum((project / "整理结果" / item["output"]).read_bytes()) == (asset.get("previewSha256") or asset["sha256"])
        return assets, read(project / "运行结果.json")

    def positive(case):
        source = root / "构造输入" / case["source"]
        assert checksum(source.read_bytes()).lower() == case["sourceSha256"]
        assert scan(case, "构造输入") == {case["owner"]}, case
        reference = references[case["source"]]
        assert reference.get("owner") == case["owner"], (case["id"], reference)
        assets, result_doc = extract(case, "构造输入")
        assert len(assets) == len(case["rows"]) == len(reference["rows"]), case["id"]
        assert result_doc["unreadablePackages"] == result_doc["unexportedEntries"] == 0, (case["id"], result_doc)
        for asset, ref, expected in zip(assets, reference["rows"], case["rows"]):
            assert asset["originalName"].replace("\\", "/") == ref["name"].replace("\\", "/") == expected["name"], (case["id"], asset, ref, expected)
            assert asset["sha256"] == ref["sha256"] == expected["sha256"] and not asset["error"], (case["id"], asset, ref, expected)
            assert checksum(Path(asset["rawPath"]).read_bytes()) == expected["sha256"], case["id"]
            if "expectedRefPixels" in expected:
                from PIL import Image
                assert ref["pixels"] == expected["expectedRefPixels"], (case["id"], ref)
                with Image.open(asset["previewPath"]) as picture:
                    pixels = picture.convert("RGBA").tobytes("raw", "BGRA")
                assert checksum(pixels).lower() == expected["expectedRefPixels"], (case["id"], asset)
        return dict(**case, entries=len(assets), implementation=implementation,
                    scope=scopes[case["tag"]], referenceMode=reference["referenceMode"],
                    reference="GARbro 目录名称与导出条目字节一致")

    def negative(case):
        accepted = scan(case, "反例输入")
        if case["expectedOwner"]:
            assert accepted == {case["expectedOwner"]}, (case["id"], accepted)
        else:
            assert case["owner"] not in accepted, (case["id"], accepted)
        if case["healthy"]:
            assets, report = extract(case, "反例输入")
            asset, = assets
            assert asset["originalName"] == case["healthy"]["name"] and asset["sha256"] == case["healthy"]["sha256"], (case["id"], asset)
            assert report["unexportedEntries"] == 1, (case["id"], report)
        return dict(**case, accepted=sorted(accepted))

    with ThreadPoolExecutor(max_workers=3) as pool:
        done = list(pool.map(positive, positives))
        rejected = list(pool.map(negative, negatives))
    dump(result / "封包验收明细.json", [
        {**row, "source": (Path("构造输入") / row["source"]).as_posix()}
        for row in done
    ])
    dump(result / "窗口输入.json", [
        dict(key=row["id"], reader=row["owner"],
             folder=str((root / "构造输入" / row["source"]).parent.resolve()),
             reference=str((result / row["id"]).resolve()))
        for row in done
    ])
    dump(result / "封包验收明细.json", [{**row, "source": "构造输入/" + row["source"]} for row in done])
    dump(result / "窗口输入.json", [dict(key=row["id"], reader=row["owner"],
        folder=str((root / "构造输入" / row["source"]).parent.resolve()),
        reference=str((result / row["id"]).resolve())) for row in done])
    dump(result / "反例核验.json", rejected)
    print(len({row["owner"] for row in done}), "owners;", len(done), "archives;",
          sum(row["entries"] for row in done), "entries;", len(rejected), "negative and overlap checks")


if __name__ == "__main__":
    action, folder = sys.argv[1:3]
    if action == "create":
        create(Path(folder))
    elif action in {"red", "verify"}:
        run_cases(Path(folder), Path(sys.argv[3]), sys.argv[4:], action)
    else:
        raise SystemExit("Usage: create ROOT | red ROOT RESULT COMMAND | verify ROOT RESULT COMMAND")
