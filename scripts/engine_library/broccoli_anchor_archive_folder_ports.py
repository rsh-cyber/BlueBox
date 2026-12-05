"""Verify Broccoli, aNCHOR, PureMail and KAAS archive extraction."""

from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from struct import pack, pack_into, unpack
import os
import sys
import zlib

from console_archive_folder_ports import checksum, dump, field, lines, read, run


OWNERS = {
    "P00": "ArcLegacy|GameRes.Formats.Broccoli.P00Opener",
    "PAK/BROCCOLI": "ArcLegacy|GameRes.Formats.Broccoli.PakOpener",
    "FPD": "ArcFormats|GameRes.Formats.Anchor.FpdOpener",
    "DAT/PUREMAIL": "ArcFormats|GameRes.Formats.GameSystem.PmDatOpener",
    "PD/KAAS": "ArcFormats|GameRes.Formats.KAAS.PdOpener",
}
SCOPES = {
    "P00": "IPF 同名索引、p00/p01 卷选择、原样及 Z0 Deflate 条目。",
    "PAK/BROCCOLI": "安装版的 se_c11.wav 签名定位、64 字节目录与资源精确导出。",
    "FPD": "版本 2、原版固定配置、UTF-8 压缩名称池、原样及 zlib 条目和 EPK 还原。",
    "DAT/PUREMAIL": "XOR 尾部字段、MSB 标志压缩目录与条目、条目前置展开长度。",
    "PD/KAAS": "两种索引变换、空槽编号和原始封包条目。",
}


def make_wav():
    body = bytes(range(44, 96))
    return b"RIFF" + pack("<I", 36 + len(body)) + b"WAVEfmt " + pack("<IHHIIHH", 16, 1, 1, 22050, 22050, 1, 8) + b"data" + pack("<I", len(body)) + body


def p00_sources(first, second):
    compressor = zlib.compressobj(wbits=-15)
    stored = b"Z0" + bytes(8) + compressor.compress(second) + compressor.flush()
    table = b"IPF " + pack("<I", 2) + pack("<III", 0x10203abc, 2, len(first)) + pack("<III", 0x99880007, 0x10000004, len(stored))
    return b"H!" + first, b"Pad!" + stored, table


def broccoli_pak(entries):
    idx_at = 162
    index = bytearray()
    offset = 0
    for name, data in entries:
        index.extend(field(name, 48) + pack("<IIII", offset, 0, len(data), 0))
        offset += len(data)
    index.extend(b"RIFF" + bytes(60))
    header = bytearray(idx_at)
    pack_into("<I", header, idx_at - 8, len(entries) + 1)
    return header + index + b"".join(data for _, data in entries)


def xor_fpd(data, key):
    return bytes(x ^ key[i % len(key)] for i, x in enumerate(data))


def anchor_epk(data, name, context):
    words = unpack(">1042I", context)
    state = list(words[:18]) + [0] * 268
    for s in range(4):
        state[18 + 4 * s:18 + 4 * s + 256] = words[18 + 256 * s:18 + 256 * (s + 1)]
    secret = Path(name).stem.encode("utf-8")
    for i in range(18):
        key_word = bytes(secret[(4 * i + j) % len(secret)] for j in range(4))
        state[i] ^= int.from_bytes(key_word, "big")

    def encrypt(left, right):
        for p in range(16):
            left ^= state[p]
            a, b, c, d = left.to_bytes(4, "big")
            mixed = ((state[18 + a] + state[22 + b]) & 0xffffffff) ^ state[26 + c] ^ state[30 + d]
            left, right = right ^ mixed, left
        return right ^ state[17], left ^ state[16]

    left = right = 0
    for start, length in [(0, 18)] + [(18 + 4 * s, 256) for s in range(4)]:
        for at in range(start, start + length, 2):
            left, right = encrypt(left, right)
            state[at:at + 2] = [left, right]
    padded = data + bytes((-len(data)) % 8)
    encoded = b"".join(pack(">II", *encrypt(*unpack(">II", padded[i:i + 8]))) for i in range(0, len(padded), 8))
    return encoded + pack(">I", len(data)) + bytes(28)


def fpd(entries, key, context):
    table, names, body = bytearray(), bytearray(), bytearray()
    for name, data, compress in entries:
        transformed = anchor_epk(data, name, context) if name.endswith(".epk") else data
        stored = zlib.compress(transformed) if compress else transformed
        table.extend(pack(">QQQQ", len(names), len(body), len(stored), len(transformed) if compress else 0))
        names.extend(name.encode("utf-8") + b"\0")
        body.extend(xor_fpd(stored, key))
    table.extend(zlib.compress(names))
    header = b"FPD\0" + pack(">IQQ", 2, len(entries), 56 + len(table)) + bytes(32)
    return header + xor_fpd(table, key) + body


def pure_literals(data):
    return b"".join(b"\0" + data[i:i + 8] for i in range(0, len(data), 8))


def puremail(entries):
    directory, content = bytearray(), bytearray()
    for name, stored, expected, flags in entries:
        directory.extend(pack("<I", flags) + field(name, 64) + pack("<III", len(content), len(stored), expected))
        content.extend(stored)
    index = pure_literals(directory)
    return content + index + pack("<III", len(index) ^ 0xf0f0f0f0, len(directory) ^ 0xf0f0f0f0, 0)


def kaas_subtract_field(i, key, newer):
    k = i + 14
    if newer:
        return (k * 0x6b) % (k // 2 + 1) + key * 0x3b * (k + 11) * k
    return 9 - (k & 7) * (k + 5) * key * 0x77


def kaas_pd(entries, newer):
    key = 0xa4
    head = bytearray(bytes((6, key)) + bytes(20))
    pack_into("<H", head, 6, 0x6000 | len(entries))
    offset = len(head) + 8 * len(entries)
    directory = bytearray()
    for data in entries:
        directory.extend(pack("<II", offset, len(data)))
        offset += len(data)
    obfuscated = bytes((val + kaas_subtract_field(i, key, newer)) & 255 for i, val in enumerate(directory))
    return head + obfuscated + b"".join(entries)


def create(root, profile):
    root.mkdir(parents=True, exist_ok=True)
    positive, negatives = [], []
    profile = profile.read_bytes()
    assert checksum(profile) == "360787C6734F1B71C95016C876E7F15673FB8162C91CEE07D3EE01FDEF5FCFBC"
    key, context = profile[:65536], profile[65536:]

    def emit(target, id_, tag, filename, data, *, entries=None, **metadata):
        folder = "构造输入" if target is positive else "反例输入"
        source = Path(id_) / filename
        path = root / folder / source
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        record = dict(id=id_, tag=tag, source=source.as_posix(), sourceSha256=checksum(data).lower(),
                      owner=OWNERS[tag], sample="构造文件", **metadata)
        if entries is not None:
            record["rows"] = [dict(name=name, sha256=checksum(data)) for name, data in entries]
        target.append(record)
        return path.parent

    one = b"title=resource\r\nentry=console\r\n"
    two = b"text.arc records / end.\n"
    p00, p01, index = p00_sources(one, two)
    folder = emit(positive, "p00", "P00", "bundle.p00", p00, entries=[("10203ABC", one), ("99880007", two)],
                  variant="同名 IPF 主目录和 2 个数据卷，原样和 Z0")
    (folder / "bundle.p01").write_bytes(p01)
    (folder / "bundle.pak").write_bytes(index)
    folder = emit(negatives, "p00-missing-volume", "P00", "bundle.p00", p00)
    (folder / "bundle.pak").write_bytes(index)
    folder = emit(negatives, "p00-bad-range", "P00", "bundle.p00", p00)
    (folder / "bundle.p01").write_bytes(p01[:-1])
    (folder / "bundle.pak").write_bytes(index)

    entries = [("se_c11.wav", make_wav()), ("設定.dat", two)]
    wire = broccoli_pak(entries)
    emit(positive, "broccoli-pak", "PAK/BROCCOLI", "sound.pak", wire, entries=entries,
         variant="任意档名前缀、首文件标记在缓存外与 RIFF 目录终止")
    emit(negatives, "broccoli-pak-invalid-marker", "PAK/BROCCOLI", "sound.pak", b"se_c11.wav" + wire[10:])

    fpd_entries = [("scene/序章.txt", one, False), ("dialogue.bin", two * 8, True), ("scene/test.epk", b"script payload from EPK!", True),
                   ("long.bin", (bytes(range(256)) * 257)[:65550], False)]
    wire = fpd(fpd_entries, key, context)
    emit(positive, "fpd", "FPD", "bundle.fpd", wire, entries=[(name, data) for name, data, _ in fpd_entries],
         variant="名称池、跨 64 KiB 密钥复用、zlib、嵌套 EPK")
    broken = bytearray(wire)
    pack_into(">Q", broken, 16, 12)
    emit(negatives, "fpd-invalid-index", "FPD", "bundle.fpd", broken)

    repeat = b"\x40Z" + pack("<H", 0xfee0)
    wrapped = pack("<I", len(two)) + pure_literals(two)
    entries = [("plain.txt", one, len(one), 0), ("repeat.txt", repeat, 4, 0x10000), ("protected.ini", wrapped, 1, 0x2010000)]
    wire = puremail(entries)
    emit(positive, "puremail", "DAT/PUREMAIL", "bundle.dat", wire,
         entries=[("plain.txt", one), ("repeat.txt", b"ZZZZ"), ("protected.ini", two)],
         variant="原样条目、MSB 字典回引、优先使用条目内长度")
    broken = bytearray(wire)
    pack_into("<I", broken, len(broken) - 8, 17 ^ 0xf0f0f0f0)
    emit(negatives, "puremail-invalid-footer", "DAT/PUREMAIL", "bundle.dat", broken)

    for newer in (False, True):
        wire = kaas_pd([one, b"", two], newer)
        emit(positive, "kaas-pd-discovery" if newer else "kaas-pd-old", "PD/KAAS", "bundle.pd", wire,
             entries=[("bundle#0000", one), ("bundle#0002", two)], variant="Discovery 字节表" if newer else "旧版字节表")
    emit(negatives, "kaas-pd-truncated", "PD/KAAS", "bundle.pd", wire[:-4])

    assert {case["tag"] for case in positive} == OWNERS.keys()
    dump(root / "构造样本期望.json", positive)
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
        assets = [asset for asset in lines(project / "assets.jsonl") if asset["package"] == source.name]
        org = {row["id"]: row for row in lines(project / "整理结果" / "资源清单.jsonl")}
        assert len(assets) == len(case["rows"]) == len(reference["rows"]), (case["id"], assets)
        report = read(project / "运行结果.json")
        assert report["unexportedEntries"] == report["unreadablePackages"] == 0, (case["id"], report)
        for asset, ref, expected in zip(assets, reference["rows"], case["rows"]):
            assert asset["originalName"].replace("\\", "/") == ref["name"].replace("\\", "/") == expected["name"], (case["id"], asset, ref, expected)
            assert not asset["error"], (case["id"], asset)
            assert checksum(Path(asset["rawPath"]).read_bytes()) == asset["sha256"] == ref["sha256"] == expected["sha256"], (case["id"], asset, ref)
            organized = project / "整理结果" / org[asset["id"]]["output"]
            assert checksum(organized.read_bytes()) == (asset.get("previewSha256") or asset["sha256"]), (case["id"], organized, asset)
        return dict(**case, entries=len(assets), implementation="BroccoliPureMailAndKaasArchives.cs、AnchorFpdArchive.cs",
                    scope=SCOPES[case["tag"]], referenceMode=reference["referenceMode"], reference="GARbro 逐项名称和内容字节一致")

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
        create(Path(directory), Path(sys.argv[3]))
    elif action in {"red", "verify"}:
        run_cases(Path(directory), Path(sys.argv[3]), sys.argv[4:], action)
    else:
        raise SystemExit("Usage: create ROOT PROFILE | red ROOT RESULT COMMAND | verify ROOT RESULT COMMAND")
