"""Verify the AZ archive families and Cyberworks companion tables against GARbro."""

from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from struct import pack, pack_into, unpack_from
from zlib import adler32, compress, crc32
import os
import sys

from console_archive_folder_ports import checksum, dump, field, lines, lzs_literals, read, run


OWNERS = {tag: "ArcFormats|GameRes.Formats." + reader for tag, reader in {
    "ARC/AZ": "AZSys.ArcOpener", "ARC/AZ/encrypted": "AZSys.ArcEncryptedOpener", "ARC/AZ/ISAAC": "AZSys.ArcIsaacEncryptedOpener",
    "DATA/Csystem": "Cyberworks.DataOpener", "ARC/Cyberworks/2": "Cyberworks.DatOpener2024",
}.items()}
SCOPES = {
    "ARC/AZ": "CRC32 目录验证、字面量、前向重叠回引和相对载荷地址。",
    "ARC/AZ/encrypted": "原版自带和目录数据库的密钥、Adler32 与 CRC32、同目录 system.arc、sysenv.tbl 内容密钥及 ASB 载荷。",
    "ARC/AZ/ISAAC": "文件长度与条目长度两种 ISAAC64 种子、zlib 目录、普通和 ASB 条目。",
    "DATA/Csystem": "Data00.dat 的 12 与 16 字节记录、按卷编号选择、跳过两类附加表及还原 LZSS。",
    "ARC/Cyberworks/2": "反向十进制长度、偏移与大小字段顺序、分卷及 LZSS。",
}
U32_MASK = (1 << 32) - 1
U64_MASK = (1 << 64) - 1


def rotate(value, shift, bits):
    shift %= bits
    return ((value << shift) | (value >> (bits - shift))) & ((1 << bits) - 1)


def az_plain(entries):
    index, payload = bytearray(), bytearray()
    for name, content in entries:
        index.extend(pack("<II8x", len(payload), len(content)) + field(name, 48))
        payload.extend(content)
    assert index[:4] == bytes(4)
    trailing = index[4:]
    assert len(trailing) <= 256
    body = b"\x40" + pack("<H", 0) + b"\0\0" + bytes([len(trailing) - 1]) + trailing
    compressed = pack("<IIIII", crc32(body), 1, 2, len(body) - 3, len(index)) + body
    return pack("<4sIII32x", b"ARC\x1a", 1, len(entries), len(compressed)) + compressed + payload


def az_index_key(seed):
    arr = pack("<4I", *seed)
    a, b, c, d = seed
    return a ^ crc32(arr, a) ^ crc32(arr, b & 0xffff) ^ crc32(arr, b >> 16) ^ crc32(arr, c) ^ crc32(arr, d)


def az_content_key(sysenv):
    state = [crc32(sysenv[:16])]
    for i in range(1, 624):
        previous = state[-1]
        state.append((1812433253 * (previous ^ (previous >> 30)) + i) & U32_MASK)
    if ((state[0] & 1) ^ (state[3] & 0x13c9e684)).bit_count() % 2 == 0:
        state[0] ^= 1

    def group(i):
        return sum(state[i * 4 + j] << (32 * j) for j in range(4))

    for i in (0, 1):
        left = group(i) << 8
        right = group(154 + i) >> 8
        for j, mask in enumerate([0xdfffffef, 0xddfecb7f, 0xbffaffff, 0xbffffff6]):
            at = i * 4 + j
            feedback = state[((155 + i) % 156) * 4 + j] << 18
            changed = (state[at] ^ (left >> (32 * j)) ^ (right >> (32 * j)) ^
                       ((state[at + 122 * 4] >> 11) & mask) ^ feedback)
            state[at] = changed & U32_MASK
    return az_index_key([state[0], (state[1] & 0xffff) | ((state[2] & 0xffff) << 16), state[3], state[4]])


def az_rotate_mask(data, offset, key):
    factor = key * 0x9e370001
    return bytes(value ^ (rotate(factor, offset + i, 64) & 255) for i, value in enumerate(data))


def isaac_table(seed):
    word = [seed ^ 0x9e370001]
    for i in range(1, 512):
        word.append((i - 0x61c88647 * (word[-1] ^ (word[-1] >> 30))) & U32_MASK)
    entropy = [lo | (hi << 32) for lo, hi in zip(word[::2], word[1::2])]
    lane = [0x9e3779b97f4a7c13] * 8

    def mix():
        for at, shift in enumerate([-9, 9, -23, 15, -14, 20, -17, 14]):
            a, b, c, d = at, (at + 4) % 8, (at + 5) % 8, (at + 7) % 8
            lane[a] = (lane[a] - lane[b]) & U64_MASK
            lane[c] ^= (lane[d] << shift) & U64_MASK if shift > 0 else lane[d] >> -shift
            lane[d] = (lane[d] + lane[a]) & U64_MASK

    for _ in range(4):
        mix()
    state = [0] * 256
    for source in (entropy, state):
        for at in range(0, 256, 8):
            lane[:] = [(x + y) & U64_MASK for x, y in zip(lane, source[at:at + 8])]
            mix()
            state[at:at + 8] = lane
    a, b = 0, 1
    for i, x in enumerate(state):
        shift = [21, -5, 12, -33][i % 4]
        mix_a = a ^ (a << shift if shift > 0 else a >> -shift)
        if i % 4 == 0:
            mix_a = ~mix_a
        a = (mix_a + state[(i + 128) % 256]) & U64_MASK
        y = state[(x >> 3) % 256] + a + b
        state[i] = y & U64_MASK
        b = (state[(y >> 11) % 256] + x) & U64_MASK
        entropy[i] = (b ^ (b >> 32)) & U32_MASK
    return entropy[::-1]


def az_isaac_mask(data, offset, seed):
    key = isaac_table(seed)
    return bytes(value ^ (rotate(key[(offset + i) & 255] ^ 0x1000193, ((offset + i) & 0xffff) >> 8, 32) & 255)
                 for i, value in enumerate(data))


def az_asb(contents, isaac):
    stream = compress(contents, level=9)
    packed = bytearray(stream if isaac else pack("<I", adler32(stream)) + stream)
    size = len(packed)
    header = pack("<4sIII", b"ASB\0", size, len(contents), 0)
    key = len(contents) ^ 0x9e370001
    for i in range(0, len(packed) - 3, 4):
        pack_into("<I", packed, i, (unpack_from("<I", packed, i)[0] + key) & U32_MASK)
    return header + packed, header + contents


def az_encrypted(entries, kind, content_key=None, crc=False, index_key=None):
    if index_key is None:
        index_key = az_index_key([0x2f4d7dfe, 0x47345292, 0x1ba5fe82, 0x7bc04525])
    table = bytearray()
    offset = 0
    for name, stored in entries:
        table.extend(pack("<IIII", offset, len(stored), 0, 0) + field(name, 32))
        offset += len(stored)
    directory = compress(table, level=9)
    if kind == "rotation":
        directory = pack("<I", (crc32 if crc else adler32)(directory)) + directory
    header = pack("<4sIII32x", b"ARC\0", 1, len(entries), len(directory))
    base = len(header) + len(directory)
    if kind == "isaac":
        return az_isaac_mask(header + directory, 0, base + offset) + b"".join(az_isaac_mask(data, 0, len(data)) for _, data in entries)
    body = bytearray()
    for name, data in entries:
        key = index_key if name == "sysenv.tbl" or content_key is None else content_key
        body.extend(az_rotate_mask(data, base + len(body), key))
    return az_rotate_mask(header + directory, 0, index_key) + body


def make_png(color):
    def chunk(kind, data):
        return pack(">I", len(data)) + kind + data + pack(">I", crc32(kind + data))

    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", pack(">IIBBBBB", 1, 1, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", compress(b"\0" + color)) + chunk(b"IEND", b""))


def csystem(entries, extra):
    body = bytearray()
    group = bytearray(pack("<I", len(entries)))
    for content, packed in entries:
        data = lzs_literals(content)[8:] if packed else content
        group.extend(pack("<III", len(content) if packed else 0, len(data), len(body)) + bytes(range(extra)))
        body.extend(data)
    # The first slot contains both auxiliary table kinds. The selected slot is the second.
    empty = pack("<II12xI12xIII8x", 0, 1, 1, 1, 0, 1)
    return bytes(body), pack("<I", 2) + empty + group + pack("<II", 0, 0)


def reversed_bell(entries, volume):
    data, table = bytearray(), bytearray()
    for item_volume, id_, extension, content, packed in entries:
        wire = lzs_literals(content)[8:] if packed else content
        row = pack("<IIII", id_, len(content) if packed else 0, len(data), len(wire))
        row += extension.encode("ascii") + b"\0\0\0\0" + bytes([item_volume])
        table.extend(pack("<I", len(row)) + row)
        if volume == item_volume:
            data.extend(wire)
    comp = lzs_literals(table)[8:]

    def number(value):
        return bytes(0xff if digit == "0" else 0x7f ^ int(digit) for digit in reversed(f"{value:08d}"))

    return data, number(len(table)) + number(len(comp)) + comp


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    positive, negatives = [], []

    def emit(target, id_, tag, filename, data, *, entries=None, sidecars=(), **metadata):
        folder = "构造输入" if target is positive else "反例输入"
        source = Path(id_) / filename
        path = root / folder / source
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        for name, content in sidecars:
            (path.parent / name).write_bytes(content)
        record = dict(id=id_, tag=tag, source=source.as_posix(), sourceSha256=checksum(data).lower(),
                      owner=OWNERS[tag], sample="构造文件", **metadata)
        if entries is not None:
            record["rows"] = [dict(name=name, sha256=checksum(content)) for name, content in entries]
        target.append(record)

    one = b"example=resource\r\ntrack=seven\r\n"
    two = b"text file and archive fixture contents\r\n" * 16
    entries = [("序章.txt", one), ("options.bin", two)]
    plain = az_plain(entries)
    emit(positive, "az-plain", "ARC/AZ", "bundle.arc", plain, entries=entries, variant="CRC32、字面量与重叠零回引")
    bad = bytearray(plain)
    bad[0x30] ^= 1
    emit(negatives, "az-crc", "ARC/AZ", "bundle.arc", bad)

    wrapped, script = az_asb(two, False)
    sysenv = bytes(range(1, 25))
    zenv = compress(sysenv, 9)
    rotation = az_encrypted([("sysenv.tbl", pack("<I", adler32(zenv)) + zenv), ("settings.txt", one), ("intro.asb", wrapped)],
                            "rotation", content_key=az_content_key(sysenv))
    body = az_encrypted([("voice.txt", one), ("start.asb", wrapped)], "rotation", content_key=az_content_key(sysenv), crc=True)
    emit(positive, "az-encrypted-companion", "ARC/AZ/encrypted", "guide.arc", body, entries=[("voice.txt", one), ("start.asb", script)],
         sidecars=[("system.arc", rotation)], variant="物理旁卷 system.arc、CRC32 目录")
    emit(positive, "az-encrypted-system", "ARC/AZ/encrypted", "system.arc", rotation,
         entries=[("sysenv.tbl", sysenv), ("settings.txt", one), ("intro.asb", script)], variant="默认索引密钥、Adler32 及 sysenv.tbl 派生")
    emit(negatives, "az-encrypted-missing-system", "ARC/AZ/encrypted", "guide.arc", body)
    fixed = az_encrypted([("info.txt", one), ("intro.asb", wrapped)], "rotation", index_key=0xdeee346e)
    emit(positive, "az-encrypted-fixed", "ARC/AZ/encrypted", "guide.arc", fixed, entries=[("info.txt", one), ("intro.asb", script)],
         variant="原版目录数据库的第二个固定密钥，无旁卷")

    wrapped, script = az_asb(two, True)
    body = az_encrypted([("plain.txt", one), ("script.asb", wrapped), ("long.bin", bytes(range(256)) * 3)], "isaac")
    emit(positive, "az-isaac", "ARC/AZ/ISAAC", "bundle.arc", body,
         entries=[("plain.txt", one), ("script.asb", script), ("long.bin", bytes(range(256)) * 3)], variant="目录和条目异种长度种子、ASB 解压")
    emit(negatives, "az-isaac-modified-size", "ARC/AZ/ISAAC", "bundle.arc", body + b"\0")

    first, second = make_png(b"\x12\x34\x56"), make_png(b"\x21\x43\x65")
    for padding in (0, 4):
        data, toc = csystem([(first, False), (second, True)], padding)
        emit(positive, f"cyber-data-{12 + padding}", "DATA/Csystem", "Resources/Data01.data", data,
             entries=[("0000", first), ("0001", second)], sidecars=[("Data00.dat", toc)],
             referenceScheme=f"data-row-{12 + padding}", variant=f"{12 + padding} 字节行宽、两种附加表及分卷索引")
    emit(negatives, "cyber-data-missing-directory", "DATA/Csystem", "Resources/Data01.data", data)
    emit(negatives, "cyber-data-bad-range", "DATA/Csystem", "Resources/Data01.data", data[:-1], sidecars=[("Data00.dat", toc)])

    for slot, filename in [(0, "Arc04.dat"), (2, "Arc04b.dat")]:
        rows = [(slot, 12, "t0", one, False), (slot, 15, "t1", two, True)]
        if slot:
            rows.insert(0, (1, 9, "t0", b"another volume entry", False))
        data, toc = reversed_bell(rows, slot)
        emit(positive, f"cyber-dat-{slot}", "ARC/Cyberworks/2", filename, data,
             entries=[("000012.t0", one), ("000015.t1", two)], sidecars=[("Arc01.dat", toc)],
             variant="反向十进制目录，正文卷号 " + str(slot))
    emit(negatives, "cyber-dat-truncated-index", "ARC/Cyberworks/2", "Arc04b.dat", data, sidecars=[("Arc01.dat", toc[:-1])])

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
        assert len(assets) == len(case["rows"]) == len(reference["rows"]), (case["id"], assets, reference)
        report = read(project / "运行结果.json")
        assert report["unexportedEntries"] == report["unreadablePackages"] == 0, (case["id"], report)
        for asset, ref, expected in zip(assets, reference["rows"], case["rows"]):
            assert asset["originalName"].replace("\\", "/") == ref["name"].replace("\\", "/") == expected["name"], (case["id"], asset, ref, expected)
            assert not asset["error"], (case["id"], asset)
            assert checksum(Path(asset["rawPath"]).read_bytes()) == asset["sha256"] == ref["sha256"] == expected["sha256"], (case["id"], asset, ref, expected)
            organized = project / "整理结果" / org[asset["id"]]["output"]
            assert checksum(organized.read_bytes()) == (asset.get("previewSha256") or asset["sha256"]), (case["id"], organized, asset)
        return dict(**case, entries=len(assets), implementation="AzSystemArchives.cs、CyberworksCompanionArchives.cs",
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
        create(Path(directory))
    elif action in {"red", "verify"}:
        run_cases(Path(directory), Path(sys.argv[3]), sys.argv[4:], action)
    else:
        raise SystemExit("Usage: create ROOT | red ROOT RESULT COMMAND | verify ROOT RESULT COMMAND")
