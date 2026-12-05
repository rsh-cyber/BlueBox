"""Compare CSAF, WARC, GX4Lib and Ice Soft archive exports with the original."""

from concurrent.futures import ThreadPoolExecutor
from hashlib import md5
from pathlib import Path
from struct import pack, pack_into
from zlib import compress
import os
import sys

from console_archive_folder_ports import checksum, dump, field, lines, lzs_literals, read, run


OWNERS = {tag: "ArcFormats|GameRes.Formats." + reader for tag, reader in {
    "CSAF": "FamilyAdvSystem.CsafOpener", "WAR/1.0": "Forest.War0Opener", "WAR": "ShiinaRio.WarOpener",
    "DAT/GX4LIB": "Unity.Gx4Lib.DatOpener", "GRP/ICE": "Ankh.GrpOpener",
}.items()}
SCOPES = {
    "CSAF": "UTF-16 名称、MD5 目录、标准与默认密钥 AES 分块，含跨 4096 字节区段。",
    "WAR/1.0": "Forest 1.0 目录字节掩码、原样条目和 Ylz 的短、长回引。",
    "WAR": "ShiinaRio 1.1 目录、原样条目以及 YH1、YLZ、YPK 的实际恢复。",
    "DAT/GX4LIB": "GX4Lib 标准目录、结构引用、普通及 QuickLZ 封装，含独立音频头。",
    "GRP/ICE": "位置目录、空槽、普通条目、TPW、zfd 和 RIFF 的显式载荷标记。",
}


def csaf_cipher(data, block):
    from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

    password = "江ノ島の南".encode("utf-16le")
    master = md5(password).digest() + md5(password[1:-1]).digest()
    shift = block & 7

    def roll(value):
        return ((value << shift) | (value >> (8 - shift))) & 255

    key = b"".join(md5(bytes(roll(master[half + ((block // 8 + i) & 15)]) for i in range(16))).digest()
                   for half in (0, 16))
    encryptor = Cipher(algorithms.AES(key), modes.CBC(b"FamilyAdvSystem ")).encryptor()
    return encryptor.update(data) + encryptor.finalize()


def csaf(entries, encrypted):
    count = len(entries)
    index = bytearray(((count * 24 + 31) & -4096) + 0xfe0)
    names = b"".join(name.encode("utf-16le") + bytes(10) for name, _ in entries)
    if encrypted:
        names += bytes(-len(names) % 16)
    position = 32 + len(index) + len(names)
    align = -position % 4096
    first = position + align
    payload = bytearray()
    for i, (_, data) in enumerate(entries):
        offset = first + len(payload)
        pack_into("<II", index, 0x10 + i * 24, offset // 4096, len(data))
        padded = data + bytes(-len(data) % 4096)
        if encrypted:
            padded = b"".join(csaf_cipher(padded[j:j + 4096], (offset + j) // 4096) for j in range(0, len(padded), 4096))
        payload.extend(padded)
    flags = 0x80010000 if encrypted else 0x10000
    return (pack("<4sIII", b"CSAF", flags, count, len(names)) + md5(index + names).digest() + index
            + (csaf_cipher(names, 0) if encrypted else names) + bytes(align) + payload)


def forest_ylz():
    # A literal followed by a five-byte short run and a ten-byte long run at distance one.
    control = 0b1011001
    stored = pack("<H", control) + b"A\xff\xff\xf8\x01"
    return b"Ylz\0" + pack("<I", 16) + bytes(x ^ 0xe6 for x in stored), b"A" * 16


def war0(entries):
    payload, table = bytearray(), bytearray()
    for name, data, _ in entries:
        table.extend(field(name, 16) + pack("<II", 12 + len(payload), len(data)))
        payload.extend(data)
    table = bytes(x ^ (0xfe, 0xe5)[i & 1] for i, x in enumerate(table))
    return b"WARC 1.0" + pack("<I", 12 + len(payload)) + payload + table


def war_words(data, key, tail_shift):
    mask = pack("<I", key)
    full = len(data) & ~3
    return bytes(x ^ (mask[i % 4] if i < full or tail_shift else mask[0]) for i, x in enumerate(data))


def war1(entries):
    payload, table = bytearray(), bytearray()
    for name, wire, plain in entries:
        table.extend(field(name, 16) + pack("<IIIqI", 12 + len(payload), len(wire), len(plain), 0, 0))
        payload.extend(wire)
    position = 12 + len(payload)
    return b"WARC 1.1" + pack("<I", position ^ 0xf182ad82) + payload + war_words(table, position, True)


def word_bits(bits):
    bits += "0" * (-len(bits) % 32)
    return b"".join(pack("<I", int(bits[i:i + 32], 2)) for i in range(0, len(bits), 32))


def war1_entries(text):
    zdata = b"library file payload in ShiinaRio" * 3
    ypk = b"YPK\1" + pack("<I", len(zdata)) + war_words(compress(zdata, 9), (~0x4b4d4b4d) & 0xffffffff, False)
    huff_data = b"AB" * 12
    huff = word_bits("1" + "0" + f"{65:08b}" + "0" + f"{66:08b}" + "01" * 12)
    yh = b"YH1\1" + pack("<I", len(huff_data)) + war_words(huff, 0x6393528e ^ 0x4b4d, True)
    lz_data = b"ABAB"
    lz = b"YLZ\1" + pack("<I", len(lz_data)) + war_words(word_bits("11000") + b"AB\xfe", 0x4b4d4b4d, True)
    return [("guide.txt", text, text), ("text.txt", ypk, zdata), ("words.txt", yh, huff_data), ("repeat.txt", lz, lz_data)]


def nrbf_string(value):
    data = value.encode("utf-8")
    length = len(data)
    digits = bytearray()
    while length > 127:
        digits.append((length & 127) | 128)
        length >>= 7
    return digits + bytes([length]) + data


def gx4_index(entries, reference=True, audio=False):
    generic = "UnityEngine.AudioClip, UnityEngine" if audio else "System.Byte, mscorlib"
    root = f"GX4.PackageFile`1+PFHeaders[[{generic}]]"
    member = f"GX4.PackageFile`1+PFHeader[[{generic}]]"

    def metadata(id_, name, properties, types):
        naming = b"".join(nrbf_string(prop) for prop in properties)
        return b"\x05" + pack("<I", id_) + nrbf_string(name) + pack("<I", len(properties)) + naming + types + pack("<I", 2)

    index = b"\0" + pack("<iiii", 1, -1, 1, 0) + b"\x0c" + pack("<I", 2) + nrbf_string("GX4Lib")
    index += metadata(1, root, ["headers"], b"\x05")
    index += b"\x09" + pack("<I", 3) if reference else b""
    index += b"\x07" + pack("<IBII", 3, 0, 1, len(entries)) + b"\x04" + nrbf_string(member) + pack("<I", 2)
    offset = 0
    for i, (name, data) in enumerate(entries):
        id_ = 4 + i * 2
        if i == 0:
            index += metadata(id_, member, ["FileName", "readStartBytePos", "ByteLength"], b"\x01\0\0\x09\x09")
        else:
            index += b"\x01" + pack("<II", id_, 4)
        index += b"\x06" + pack("<I", id_ + 1) + nrbf_string(name) + pack("<qq", offset, len(data))
        offset += len(data)
    return index + b"\x0b"


def gx4(entries, reference=True, audio=False):
    directory = gx4_index(entries, reference, audio)
    return pack("<I", len(directory)) + directory + b"".join(data for _, data in entries)


def quick_wrap(data, method):
    if method == 0x5e:
        body = data
    else:
        assert data.startswith(b"ABCABC") and len(data) <= 31
        body = pack("<I", 0x80000008) + b"ABC\x0c" + data[6:]
    return pack("<BII", method, len(body) + 9, len(data)) + body


def simple_wave():
    pcm = pack("<8h", 12, -125, 334, -798, -28, 234, 33, 0)
    return (b"RIFF" + pack("<I", len(pcm) + 36) + b"WAVEfmt " + pack("<IHHIIHH", 16, 1, 1, 22050, 44100, 2, 16)
            + b"data" + pack("<I", len(pcm)) + pcm)


def ice_grp(entries):
    table, payload = bytearray(), bytearray()
    base = (len(entries) + 1) * 4
    for wire in entries:
        table.extend(pack("<I", base + len(payload)))
        payload.extend(wire)
    return table + pack("<I", base + len(payload)) + payload


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    positive, negatives = [], []

    def emit(target, id_, tag, filename, data, *, entries=None, **metadata):
        base = "构造输入" if target is positive else "反例输入"
        source = Path(id_) / filename
        path = root / base / source
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        row = dict(id=id_, tag=tag, owner=OWNERS[tag], source=source.as_posix(),
                   sourceSha256=checksum(data).lower(), sample="构造文件", **metadata)
        if entries is not None:
            row["rows"] = [dict(name=name, sha256=checksum(body)) for name, body in entries]
        target.append(row)

    one = b"mode=verified\r\nentry=steady\r\n"
    two = b"ABCABC payload across range checks\n"
    for encrypt in (False, True):
        cases = [("scene/序章.txt", one), ("voice/list.bin", bytes(range(251)) * 21 if encrypt else two)]
        wire = csaf(cases, encrypt)
        emit(positive, "csaf-aes" if encrypt else "csaf-plain", "CSAF", "data", wire, entries=cases,
             variant="默认 AES 驱动的分块与多扇区载荷" if encrypt else "MD5 目录和分层名称")
    damaged = bytearray(wire)
    damaged[0x10] ^= 0x80
    emit(negatives, "csaf-wrong-digest", "CSAF", "data", damaged)

    forest, payload = forest_ylz()
    entries = [("note.txt", one, one), ("repeat.txt", forest, payload)]
    wire = war0(entries)
    emit(positive, "war-forest", "WAR/1.0", "data.war", wire, entries=[(n, out) for n, _, out in entries],
         variant="Forest 1.0，短回引和长回引")
    emit(negatives, "war-forest-vs-rio", "WAR", "data.war", wire, wantOwner=OWNERS["WAR/1.0"])

    entries = war1_entries(one)
    wire = war1(entries)
    emit(positive, "war-rio", "WAR", "data.war", wire, entries=[(n, out) for n, _, out in entries],
         variant="ShiinaRio 1.1，YPK、YH1、YLZ 三个有掩码载荷")
    emit(negatives, "war-rio-vs-forest", "WAR/1.0", "data.war", wire, wantOwner=OWNERS["WAR"])
    emit(negatives, "war-rio-cut", "WAR", "data.war", wire[:-2])

    output = b"ABCABC packaged resource."
    entries = [("readme.txt", one), ("audio/plain.bin", quick_wrap(two, 0x5e)), ("script/序章.txt", quick_wrap(output, 0x5f))]
    names = [("readme.txt", one), ("audio/plain.bin", two), ("script/序章.txt", output)]
    wire = gx4(entries)
    emit(positive, "gx4", "DAT/GX4LIB", "res.dat", wire, entries=names,
         variant="GX4Lib 已知表的成员引用、原样/0x5e/0x5f")
    other = gx4([("line.wav", simple_wave())], audio=True)
    emit(positive, "gx4-audio", "DAT/GX4LIB", "res.dat", other, entries=[("line.wav", simple_wave())],
         variant="引用的音频数组、独立类型与真实 WAVE")
    invalid = bytearray(wire)
    invalid[5] = 2
    emit(negatives, "gx4-root-reference", "DAT/GX4LIB", "res.dat", invalid)

    small = b"literal text in TPW"
    tga = bytes(12) + pack("<HHBB", 1, 1, 24, 0x20) + b"\x34\x56\x78"
    tga = b"\0\0\x02" + tga[3:]
    tpw = b"TPW\1" + pack("<IH", len(small), 4) + bytes([len(small)]) + small
    zfd = b"zfd " + pack("<I", len(tga)) + compress(tga)
    wave = simple_wave()
    sound = pack("<I", len(wave)) + lzs_literals(wave)[8:]
    wire = ice_grp([one, b"", b"TPW\0" + two, tpw, zfd, sound])
    sources = [("bundle#0000", one), ("bundle#0002", two), ("bundle#0003", small), ("bundle#0004.tga", tga), ("bundle#0005.wav", wave)]
    emit(positive, "ice-wrappers", "GRP/ICE", "bundle.grp", wire, entries=sources, variant="零长空槽、两种 TPW、ZFD、LZSS 音频")
    wire = ice_grp([tpw, one])
    emit(positive, "ice-bin", "GRP/ICE", "bundle.bin", wire, entries=[("bundle#0000", small), ("bundle#0001", one)],
         variant=".bin 由已知 TPW 条目标记确认")
    emit(negatives, "ice-bin-unsigned", "GRP/ICE", "bundle.bin", ice_grp([one, two]))
    emit(negatives, "ice-truncated", "GRP/ICE", "bundle.grp", wire[:-5])
    assert {case["tag"] for case in positive} == OWNERS.keys()
    dump(root / "构造样本期望.json", positive)
    dump(root / "反例样本期望.json", negatives)


def run_cases(root, result, command, red):
    positive = read(root / "构造样本期望.json")
    negatives = read(root / "反例样本期望.json")
    result.mkdir(parents=True, exist_ok=True)
    if appdata := os.environ.get("BLUEBOX_FIXTURE_APPDATA"):
        os.environ["APPDATA"] = appdata
        os.environ["LOCALAPPDATA"] = appdata

    def scan(case, base):
        source = root / base / case["source"]
        report = result / (case["id"] + ".json")
        run(command, "--scan", source.parent, "--report", report, "--rules-only")
        info = read(report)
        assert Path(info["selectedFolder"]).resolve() == source.parent.resolve(), case["id"]
        return {r["reader"] for r in info["readerTrials"] if r["source"] == source.name and r["reason"] == "accepted"}

    if red:
        with ThreadPoolExecutor(max_workers=3) as pool:
            missing = list(pool.map(lambda c: c["owner"] not in scan(c, "构造输入"), positive))
        assert all(missing), missing
        dump(result / "基线.json", [{"id": c["id"], "missing": result} for c, result in zip(positive, missing)])
        print(len(positive), "positive archives rejected by baseline")
        return

    references = {row["source"]: row for row in read(root / "原版构造样本.json")}

    def confirmed(case):
        source = root / "构造输入" / case["source"]
        assert checksum(source.read_bytes()).lower() == case["sourceSha256"]
        assert scan(case, "构造输入") == {case["owner"]}, case["id"]
        native = references[case["source"]]
        assert native.get("owner") == case["owner"], (case["id"], native)
        report = result / case["id"]
        run(command, "--extract", source.parent, "--output", report, "--rules-only", "--no-compose")
        assets = [asset for asset in lines(report / "assets.jsonl") if asset["package"] == source.name]
        organized = {asset["id"]: asset for asset in lines(report / "整理结果" / "资源清单.jsonl")}
        assert len(assets) == len(case["rows"]) == len(native["rows"]), (case["id"], assets, native)
        counts = read(report / "运行结果.json")
        assert counts["unreadablePackages"] == counts["unexportedEntries"] == 0, (case["id"], counts)
        for asset, expect, original in zip(assets, case["rows"], native["rows"]):
            assert asset["originalName"].replace("\\", "/") == original["name"].replace("\\", "/") == expect["name"], (case["id"], asset, original)
            assert not asset["error"] and checksum(Path(asset["rawPath"]).read_bytes()) == asset["sha256"] == expect["sha256"] == original["sha256"], (case["id"], asset, original)
            output = report / "整理结果" / organized[asset["id"]]["output"]
            assert checksum(output.read_bytes()) == (asset.get("previewSha256") or asset["sha256"]), (case["id"], asset)
        return dict(**case, entries=len(assets), scope=SCOPES[case["tag"]], implementation="CsafAndWarcArchives.cs、Gx4AndIceArchives.cs",
                    referenceMode=native["referenceMode"], reference="GARbro 逐项名称和内容字节一致")

    def refused(case):
        accepted = scan(case, "反例输入")
        assert case["owner"] not in accepted, (case["id"], accepted)
        if case.get("wantOwner"):
            assert accepted == {case["wantOwner"]}, (case["id"], accepted)
        return dict(**case, accepted=sorted(accepted))

    with ThreadPoolExecutor(max_workers=3) as pool:
        passed = list(pool.map(confirmed, positive))
        bad = list(pool.map(refused, negatives))
    dump(result / "封包验收明细.json", [{**row, "source": "构造输入/" + row["source"]} for row in passed])
    dump(result / "窗口输入.json", [dict(key=row["id"], reader=row["owner"],
        folder=str((root / "构造输入" / row["source"]).parent.resolve()), reference=str((result / row["id"]).resolve())) for row in passed])
    dump(result / "反例核验.json", bad)
    print(len({row["owner"] for row in passed}), "owners;", len(passed), "archives;",
          sum(row["entries"] for row in passed), "entries;", len(bad), "negative cases")


if __name__ == "__main__":
    mode, directory = sys.argv[1:3]
    if mode == "create":
        create(Path(directory))
    elif mode in {"red", "verify"}:
        run_cases(Path(directory), Path(sys.argv[3]), sys.argv[4:], mode == "red")
    else:
        raise SystemExit("Usage: create ROOT | red ROOT RESULT COMMAND | verify ROOT RESULT COMMAND")
