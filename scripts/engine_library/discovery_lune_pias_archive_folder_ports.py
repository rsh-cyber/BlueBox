"""Verify Discovery, Kurumi, Lune and PIAS archive entries against GARbro."""

from concurrent.futures import ThreadPoolExecutor
from itertools import groupby
from pathlib import Path
from struct import pack, pack_into
import os
import sys

from console_archive_folder_ports import bits_to_bytes, checksum, dump, field, lines, lzs_literals, read, run


OWNERS = {
    "DAT/DISCOVERY": "ArcLegacy|GameRes.Formats.Discovery.DatOpener",
    "MPK/KURUMI": "ArcLegacy|GameRes.Formats.Kurumi.MpkOpener",
    "PACK/LUNE": "ArcLegacy|GameRes.Formats.Lune.PackOpener",
    "DAT/PIAS": "ArcLegacy|GameRes.Formats.Pias.DatOpener",
    "DAT/PIAS/ENC": "ArcLegacy|GameRes.Formats.Pias.EncryptedDatOpener",
}
SCOPES = {
    "DAT/DISCOVERY": "VData、BData 原始封包条目与 EData 分段 LZSS。BData 像素预览待核。",
    "MPK/KURUMI": "MP 0/1 版本、原样及 Huffman/LZ 压缩目录和载荷。",
    "PACK/LUNE": "偏移长度表与空项跳过，原始条目及 WDA/BGM 的 PCM WAV。图像像素预览待核。",
    "DAT/PIAS": "按同目录 text.dat 及连续边界建立目录，原始图像条目、8 位 WAV 和空槽。",
    "DAT/PIAS/ENC": "加密 text.dat、图像条目流还原及 16 位 WAV。图像像素预览待核。",
}


def discovery_index(record, variant):
    if variant == "V":
        return bytes(x ^ 0xde for x in record)
    row = bytes(x ^ 0xd6 for x in record)
    shuffled = bytearray(len(row))
    for i, value in enumerate(row):
        shuffled[(i - 7) % len(row)] = value
    output = bytearray()
    for i in range(0, len(row), 4):
        value = int.from_bytes(shuffled[i:i + 4], "little")
        output.extend(pack("<I", ((value >> 13) | (value << 19)) & 0xffffffff))
    return output


def discovery(variant, entries):
    raw, table = bytearray(), bytearray()
    for name, data in entries:
        encoded = name.encode("cp932")
        header = bytearray({"V": 0x20, "B": 0x3c, "E": 0x2c}[variant]); header[0] = len(encoded)
        if variant == "V":
            header[0x10:0x10 + len(encoded)] = encoded
            pack_into("<II", header, 8, len(data), len(raw))
            raw.extend(data)
        elif variant == "B":
            header[1] = 24
            header[0x18:0x18 + len(encoded)] = encoded
            pack_into("<IIIII", header, 4, len(data), len(data), len(raw), 2, 2)
            raw.extend(data)
        else:
            front, body = data
            front_coded, body_coded = [lzs_literals(piece)[8:] for piece in (front, body)]
            body_at = len(raw)
            raw.extend(body_coded + b"PAD")
            pack_into("<IIIIII", header, 4, len(body_coded), len(body), body_at, len(front_coded), len(front), len(raw))
            header[0x1c:0x1c + len(encoded)] = encoded
            raw.extend(front_coded)
        table.extend(discovery_index(header, variant))
    return bytes(raw + table + pack("<I", len(entries)))


def pcm_wave(data, channels, rate, bits):
    align = channels * bits // 8
    fmt = pack("<HHIIHH", 1, channels, rate, rate * align, align, bits)
    return b"RIFF" + pack("<I", 36 + len(data)) + b"WAVEfmt " + pack("<I", len(fmt)) + fmt + b"data" + pack("<I", len(data)) + data


def lune(entries):
    cursor = len(entries) * 8
    table = bytearray()
    for data in entries:
        table.extend(pack("<II", cursor, len(data)))
        cursor += len(data)
    return bytes(table) + b"".join(entries)


def pias_number(number):
    length = 1
    while number >= (1 << (8 * length - 2)):
        length += 1
    raw = bytearray(number.to_bytes(length, "big"))
    raw[0] |= (length - 1) << 6
    return bytes(raw)


def pias_mask(data, seed, is_text):
    x, y = (0xf43, 0x356b) if is_text else (0xd22, 0x849)
    result = bytearray()
    for byte in data:
        mixed = (x + y * seed) & 0xffffffff
        top = ((mixed >> 22) ^ (mixed >> 10) ^ mixed) & 1
        seed = (mixed >> 1) | (top << 31)
        result.append((byte ^ seed) & 255)
    return bytes(result)


def pias_sidecar(kind, offsets, *, encrypted=False):
    def block(type_code, values):
        return b"\x68" + pias_number(type_code) + pias_number(len(values)) + b"".join(pack("<I", off) for off in values)
    plain = block(68, [0] * 65) + block(kind, offsets)
    marker = 0x03184767
    return pack("<I", marker) + pias_mask(plain, marker, True) if encrypted else plain


def pias_graph_chunk(data, seed=None):
    clear = pack("<II", len(data), 0x12345678) + data
    if seed is None:
        return clear, clear
    return pack("<I", seed) + pias_mask(clear, seed, False), clear


def kurumi_constant(symbol, count, offset_code=None):
    if offset_code is None:
        offset_code = "00000000"  # Constant distance symbol 0.
    return f"{count:016b}" + "0" * 10 + f"{symbol:018b}" + offset_code


def kurumi_plain_block(data):
    return "".join(kurumi_constant(byte, len(bytes(values))) for byte, values in groupby(data))


def kurumi_two_letters():
    # One literal tree with A/B one bit each, followed by distance-two back references.
    literal_header = f"{2:016b}{4:05b}" + "000000001" + "00" + "001"
    literal_header += f"{67:09b}" + "0" + f"{45:09b}" + "11" + "0" * 8
    distance_tree = "0010" + "001001" + "11"
    code = literal_header + "01" + kurumi_constant(256, 2, distance_tree)
    return bits_to_bytes(code), b"ABABABAB"


def kurumi_block(expected, coded=None):
    return pack(">I", len(expected)) + bytes(4) + bytes([int(coded is not None)]) + (coded if coded is not None else expected)


def kurumi(entries, version, packed_index):
    table, body = bytearray(), bytearray()
    for name, data, encoded in entries:
        payload = kurumi_block(data, encoded)
        table.extend(field(name, 0xf8) + pack("<III", len(body), len(payload), len(data)))
        body.extend(payload)
    index = kurumi_block(table, bits_to_bytes(kurumi_plain_block(table)) if packed_index else None)
    return b"MP" + bytes((version, 0)) + pack("<II", len(entries), 12 + len(index)) + index + body


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    cases, negatives = [], []

    def emit(target, key, tag, filename, data, *, items=None, **metadata):
        folder = "构造输入" if target is cases else "反例输入"
        source = Path(key) / filename
        path = root / folder / source
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        row = dict(id=key, tag=tag, source=source.as_posix(), sourceSha256=checksum(data).lower(),
                   owner=OWNERS[tag], sample="构造文件", referenceMode="original-reflection", **metadata)
        if items is not None:
            row["rows"] = [dict(name=name, sha256=checksum(body)) for name, body in items]
        target.append(row)
        return path.parent

    one = b"console=record\r\nvalue=14\r\n"
    two = b"dimension=03\nentry=" + bytes(range(30, 64))
    tag = "DAT/DISCOVERY"
    entries = [("一.txt", one), ("two.ini", two)]
    emit(cases, "discovery-v", tag, "VData8.dat", discovery("V", entries), items=entries, variant="VData 的 XOR 尾目录")
    rows = [("one.bin", bytes(range(16))), ("two.bin", bytes(range(24, 40)))]
    emit(cases, "discovery-b", tag, "BData.dat", discovery("B", rows), items=rows,
         variant="BData 的字位和条目字节排列，保留原始图块")
    rows = [("one.txt", (one, two)), ("two.txt", (two, one))]
    wire = discovery("E", rows)
    emit(cases, "discovery-e", tag, "EData.dat", wire, items=[(name, b"".join(data)) for name, data in rows],
         variant="EData 两个远离的压缩区合并")
    emit(negatives, "discovery-bad-footer", tag, "EData.dat", wire[:-4] + pack("<I", 0xffffffff))
    broken = bytearray(wire)
    broken[0] ^= 0xff
    emit(negatives, "discovery-name-context", tag, "unrelated.dat", broken)

    tag = "MPK/KURUMI"
    packed, unpacked = kurumi_two_letters()
    entries = [("one.txt", one, None), ("repeated.txt", unpacked, packed)]
    wire = kurumi(entries, 0, False)
    emit(cases, "kurumi-stored-dir", tag, "bundle.mpk", wire, items=[(n, b) for n, b, _ in entries],
         variant="原样目录，普通与 Huffman/LZ 条目，其中使用两棵显式码树")
    emit(cases, "kurumi-packed-dir", tag, "bundle.mpk", kurumi(entries, 1, True),
         items=[(n, b) for n, b, _ in entries], variant="压缩目录与连续多个独立字面块")
    emit(negatives, "kurumi-truncated", tag, "bundle.mpk", wire[:-2])

    tag = "PACK/LUNE"
    sections = [one, b"", two]
    wire = lune(sections)
    emit(cases, "lune-data", tag, "bundle.dat", wire, items=[("bundle#00000", one), ("bundle#00002", two)],
         variant="空槽保留编号及终止区间")
    samples = [bytes(range(0, 48)), bytes(range(64, 112))]
    for extension, rate in [("wda", 22050), ("bgm", 44100)]:
        emit(cases, "lune-" + extension, tag, f"pack.{extension}", lune(samples),
             items=[(f"{extension}#{i:05d}", pcm_wave(body, 1, rate, 16)) for i, body in enumerate(samples)],
             variant=f"采样率 {rate} 的 16 位单声道 PCM")
    emit(negatives, "lune-end", tag, "bundle.dat", wire + b"X")

    tag = "DAT/PIAS"
    voice = bytes(range(15, 42))
    music = bytes(range(80, 112))
    voice_records = pack("<I", len(voice)) + voice + pack("<I", 0xffffffff) + pack("<I", len(music)) + music
    emit(cases, "pias-voice", tag, "voice.dat", voice_records,
         items=[("00000000", pcm_wave(voice, 1, 22050, 8)), (f"{8 + len(voice):08d}", pcm_wave(music, 1, 22050, 8))],
         variant="单声道奇数采样与跳过空槽")
    even = bytes(range(16, 56))
    sound = [pack("<I", len(body)) + body for body in (even, music)]
    folder = emit(cases, "pias-sound", tag, "sound.dat", b"".join(sound),
                  items=[("0000", pcm_wave(music, 2, 22050, 8)), ("0001", pcm_wave(even, 2, 22050, 8))],
                  variant="text.dat 重新排序及 8 位立体声")
    (folder / "text.dat").write_bytes(pias_sidecar(2, [len(sound[0]), 0]))
    clear_graph = [pias_graph_chunk(x) for x in (one, two)]
    folder = emit(cases, "pias-graph", tag, "graph.dat", b"".join(a for a, _ in clear_graph),
                  items=[("0000", clear_graph[1][1]), ("00000000", clear_graph[0][1])],
                  variant="已在配套表命名的条目和顺序补齐条目")
    (folder / "text.dat").write_bytes(pias_sidecar(1, [len(clear_graph[0][0])]))
    emit(negatives, "pias-missing-sidecar", tag, "sound.dat", b"".join(sound))

    tag = "DAT/PIAS/ENC"
    graph = [pias_graph_chunk(data, seed) for data, seed in [(one, 0x02f3a62b), (two, 0xbd7d1219)]]
    folder = emit(cases, "pias-encrypted-graph", tag, "graph.dat", b"".join(a for a, _ in graph),
                  items=[(f"{len(graph[0][0]):08d}", graph[1][1]), ("00000000_", graph[0][1])],
                  variant="配套目录及每条目独立种子的 XOR 流")
    (folder / "text.dat").write_bytes(pias_sidecar(1, [len(graph[0][0])], encrypted=True))
    folder = emit(cases, "pias-encrypted-sound", tag, "sound.dat", b"".join(sound),
                  items=[("0000", pcm_wave(music, 2, 22050, 16)), ("0001", pcm_wave(even, 2, 22050, 16))],
                  variant="加密配套索引与 16 位立体声")
    (folder / "text.dat").write_bytes(pias_sidecar(2, [len(sound[0]), 0], encrypted=True))
    folder = emit(negatives, "pias-bad-encrypted-offset", tag, "graph.dat", b"".join(a for a, _ in graph))
    (folder / "text.dat").write_bytes(pias_sidecar(1, [3], encrypted=True))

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
        assets = [asset for asset in lines(project / "assets.jsonl") if asset["package"] == source.name]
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
        return dict(**result_row, entries=len(assets), implementation="DiscoveryLuneAndPiasArchives.cs、KurumiMpkArchive.cs",
                    scope=SCOPES[case["tag"]], referenceMode=reference["referenceMode"], reference="GARbro 逐项名称与导出字节一致")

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
