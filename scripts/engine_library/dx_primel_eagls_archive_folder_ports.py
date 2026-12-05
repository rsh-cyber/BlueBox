"""Verify DxLib, Primel and EAGLS archive exports against the installed original."""

from concurrent.futures import ThreadPoolExecutor
from hashlib import sha256
from pathlib import Path
from struct import pack, pack_into
from zlib import crc32
import os
import sys

from console_archive_folder_ports import checksum, dump, field, lines, lzs_literals, read, run


OWNERS = {tag: "ArcFormats|GameRes.Formats." + reader for tag, reader in {
    "DXA": "DxLib.DxOpener", "BIN/DXLIB": "DxLib.Dx8Opener", "PCF": "Primel.PcfOpener", "PAK/EAGLS": "Eagls.PakOpener",
}.items()}
SCOPES = {
    "DXA": "旧目录及 64 位目录、自动恢复的 XOR 密钥、目录数据库的 7 版文件名派生密钥、DX 字典回引。",
    "BIN/DXLIB": "8 版的 DXARC 和 DXLIBARC、普通和复合压缩目录、嵌套条目、DX LZ 和 Huffman，含只压缩两端。",
    "PCF": "PackCode 目录、原样和长度截断、AES-CFB 的两种密钥派生及原生 LZSS。",
    "PAK/EAGLS": "IDX 尾部种子、28/40 字节目录、卷内相对偏移及两种可自动识别的 CG 解密。",
}


def xor_repeat(data, key, start=0):
    return bytes(b ^ key[(start + i) % len(key)] for i, b in enumerate(data))


def dx_lz(data, body=None):
    if body is None:
        body = data.replace(b"\xff", b"\xff\xff")
    return pack("<IIB", len(data), len(body) + 9, 255) + body


def dx8_key(password):
    if len(password) < 4:
        password += b"DXLIBARC"
    return pack("<II", crc32(password[::2]), crc32(password[1::2]))[:7]


def dx_huffman(data):
    def width_value(value):
        width = max(value.bit_length(), 1)
        return f"{width - 1:06b}{value:0{width}b}"

    header = width_value(len(data)) * 2 + "000001" + "000000" * 255
    header += "0" * (-len(header) % 8)
    reversed_bits = bytes(int(f"{i:08b}"[::-1], 2) for i in range(256))
    return bytes(int(header[i:i + 8], 2) for i in range(0, len(header), 8)) + data.translate(reversed_bits)


def dx_archive(version, entries, password, *, compressed_table=False, huffman_kb=0xff):
    old = version < 6
    head_size = (0x1c if version >= 4 else 0x18) if old else (0x40 if version == 8 else 0x30)
    dir_size = 16 if old else 32
    file_size = (40 if version == 1 else 44) if old else (72 if version == 8 else 64)
    archive_key = dx8_key(password) if version == 8 else sha256(password).digest() if version == 7 else password
    folders = {name.split("/")[0] for name, _, _, _ in entries if "/" in name}
    assert len(folders) == 1
    folder, = folders
    names, payload, rows = bytearray(), bytearray(), bytearray()

    def name_at(name):
        offset = len(names)
        names.extend(b"\x01\0\0\0ABCD" + name.encode("cp932") + b"\0")
        return offset

    def row(name, attr, offset, size=0, lz=-1, huffman=-1):
        position = name_at(name)
        if old:
            return pack("<II24xII", position, attr, offset, size) + (pack("<i", lz) if version >= 2 else b"")
        return pack("<QQ24xQqq", position, attr, offset, size, lz) + (pack("<q", huffman) if version == 8 else b"")

    def file_entry(name, data, variant, lz_code):
        enc_phase = head_size + len(payload) if old else len(data)
        suffix = "".join(n.upper() for n in reversed(name.split("/"))).encode("cp932")
        key = dx8_key(password + suffix) if version == 8 else sha256(password + suffix).digest() if version == 7 else archive_key
        wire = dx_lz(data, lz_code) if "lz" in variant else data
        lz = len(wire) if "lz" in variant else -1
        huffman = -1
        if "huff" in variant:
            part = huffman_kb * 1024
            if huffman_kb != 0xff and len(wire) > 2 * part:
                packed = dx_huffman(wire[:part] + wire[-part:])
                huffman = len(packed)
                wire = packed + wire[part:-part]
            else:
                wire = dx_huffman(wire)
                huffman = len(wire)
        entry = row(name.split("/")[-1], 0, len(payload), len(data), lz, huffman)
        payload.extend(xor_repeat(wire, key, enc_phase))
        return entry

    root = [request for request in entries if "/" not in request[0]]
    child = [request for request in entries if "/" in request[0]]
    rows.extend(row(folder, 0x10, dir_size))
    for entry in root + child:
        rows.extend(file_entry(*entry))
    shape = "<4i" if old else "<4q"
    nodes = pack(shape, -1, -1, 1 + len(root), 0) + pack(shape, 0, 0, len(child), (1 + len(root)) * file_size)
    index = names + rows + nodes
    index_at = head_size + len(payload)
    file_table, dir_table = len(names), len(names) + len(rows)
    if old:
        header = pack("<2sHIIIII", b"DX", version, len(index), head_size, index_at, file_table, dir_table).ljust(head_size, b"\0")
    else:
        header = pack("<2sHIqqqqI", b"DX", version, len(index), head_size, index_at, file_table, dir_table, 932)
        if version == 8:
            header += pack("<IB15x", 0 if compressed_table else 2, huffman_kb)
        else:
            header = header.ljust(head_size, b"\0")
    assert len(header) == head_size
    if version < 8:
        header = xor_repeat(header, archive_key)
    disk_index = dx_huffman(dx_lz(index)) if compressed_table else index
    return header + payload + xor_repeat(disk_index, archive_key, index_at if old else 0), [(e[0], e[1]) for e in child + root]


def pcf_lz(data):
    return pack("<IH", len(data), 11) + lzs_literals(data)[8:]


def primel_hash(data):
    k = [int(bits, 16) for bits in """
        428a2f98 71374491 b5c0fbcf e9b5dba5 3956c25b 59f111f1 923f82a4 ab1c5ed5
        d807aa98 12835b01 243185be 550c7dc3 72be5d74 80deb1fe 9bdc06a7 c19bf174
        e49b69c1 efbe4786 0fc19dc6 240ca1cc 2de92c6f 4a7484aa 5cb0a9dc 76f988da
        983e5152 a831c66d b00327c8 bf597fc7 c6e00bf3 d5a79147 06ca6351 14292967
        27b70a85 2e1b2138 4d2c6dfc 53380d13 650a7354 766a0abb 81c2c92e 92722c85
        a2bfe8a1 a81a664b c24b8b70 c76c51a3 d192e819 d6990624 f40e3585 106aa070
        19a4c116 1e376c08 2748774c 34b0bcb5 391c0cb3 4ed8aa4a 5b9cca4f 682e6ff3
        748f82ee 78a5636f 84c87814 8cc70208 90befffa a4506ceb bef9a3f7 c67178f2
    """.split()]
    initial = [0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19]
    raw = (data + b"\x80").ljust(56, b"\0") + pack(">Q", len(data) * 8)
    words = [int.from_bytes(raw[at:at + 4], "big") for at in range(0, 64, 4)]

    def rol(x, shift):
        return ((x << shift) | (x >> (32 - shift))) & 0xffffffff

    for i in range(16, 64):
        x, y = words[i - 15], words[i - 2]
        push = (rol(x, 7) ^ rol(x, 18) ^ (x >> 3)) + (rol(y, 17) ^ rol(y, 19) ^ (y >> 10))
        words.append((words[i - 16] + push + words[i - 7]) & 0xffffffff)
    a, b, c, d, e, f, g, h = initial
    for const, word in zip(k, words):
        t1 = h + (rol(e, 6) ^ rol(e, 11) ^ rol(e, 25)) + ((e & f) ^ (~e & g)) + const + word
        t0 = (rol(a, 2) ^ rol(a, 13) ^ rol(a, 22)) + ((a & b) ^ (b & c) ^ (a & c))
        a, b, c, d, e, f, g, h = (t0 + t1) & 0xffffffff, a, b, c, (d + t1) & 0xffffffff, e, f, g
    return b"".join(pack(">I", (x + y) & 0xffffffff) for x, y in zip(initial, [a, b, c, d, e, f, g, h]))


def pcf_aes(data, seed, scheme):
    from cryptography.hazmat.decrepit.ciphers.modes import CFB
    from cryptography.hazmat.primitives.ciphers import Cipher, algorithms

    def derive(source):
        digest = primel_hash(source) if scheme == "v1" else sha256(source).digest()
        return bytes(a ^ b for a, b in zip(digest[:16], digest[16:]))

    key = derive(seed)
    encryptor = Cipher(algorithms.AES(key), CFB(derive(key))).encryptor()
    return encryptor.update(data.ljust((len(data) + 15) & ~15, b"\0")) + encryptor.finalize()


def pcf_archive(entries, scheme):
    directory, body = bytearray(), bytearray()
    for i, (name, contents, mode) in enumerate(entries):
        seed = pack("<II", 91 + i, 423 + i * 7)
        flags = 0xa0700 if mode == "aes-lz" else 0xa0000 if mode == "aes" else 0
        data = (pcf_aes(pcf_lz(contents) if mode == "aes-lz" else contents, seed, scheme)
                if flags else contents + (b"ignored suffix" if mode == "slice" else b""))
        directory.extend(field(name, 0x50) + pack("<qI4xI4xI12x", len(body), len(contents), len(data), flags) + seed)
        body.extend(data)
    index_seed = b"PcfIndex"
    stored_index = pcf_aes(pcf_lz(directory) if scheme == "v1" else directory, index_seed, scheme) if scheme else directory
    header = bytearray(b"PackCode" + bytes(0x58))
    pack_into("<I", header, 8, len(entries))
    pack_into("<q", header, 0x10, len(body) + len(stored_index))
    pack_into("<qI", header, 0x28, len(body), len(stored_index))
    pack_into("<I", header, 0x38, 0xa0700 if scheme == "v1" else 0xa0000 if scheme == "v2" else 0)
    header[0x58:0x60] = index_seed
    return header + body + stored_index


EAGLS_INDEX = b"1qaz2wsx3edc4rfv5tgb6yhn7ujm8ik,9ol.0p;/-@:^[]"


def crt_numbers(seed):
    while True:
        seed = (seed * 214013 + 2531011) & 0xffffffff
        yield (seed >> 16) & 32767


def lehmer_numbers(seed):
    seed ^= 123459876
    while True:
        seed = 48271 * seed % 2147483647
        yield seed * 256 // 2147483647


def eagls_mask(data, numbers, key):
    return bytes(b ^ key[n % len(key)] for b, n in zip(data, numbers))


def eagls_archive(entries, width):
    table, payload = bytearray(), bytearray()
    for name, body in entries:
        offset = 0x324 + len(payload)
        row = (field(name, 20) + pack("<II", offset, len(body)) if width == 28
               else field(name, 24) + pack("<qI4x", offset, len(body)))
        table.extend(row)
        payload.extend(body)
    packed = table.ljust(width * 10000, b"\0")
    seed = 0x81570504
    return payload, eagls_mask(packed, crt_numbers(seed), EAGLS_INDEX) + pack("<I", seed)


def eagls_gr(scheme):
    pixel = b"\x15\xaa\x42\0"
    bitmap = b"BM" + pack("<I4xI", 54 + len(pixel), 54) + pack("<IiiHHIIiiII", 40, 1, 1, 1, 24, 0, len(pixel), 0, 0, 0, 0) + pixel
    plain = lzs_literals(bitmap)[8:]
    seed = 35 if scheme == "crt" else 191
    numbers = crt_numbers(seed) if scheme == "crt" else lehmer_numbers(seed)
    return eagls_mask(plain, numbers, b"EAGLS_SYSTEM") + bytes([seed]), plain + bytes([seed])


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    positive, negatives = [], []

    def emit(target, id_, tag, filename, data, *, entries=None, sidecars=(), **meta):
        parent = "构造输入" if target is positive else "反例输入"
        source = Path(id_) / filename
        path = root / parent / source
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        for leaf, content in sidecars:
            (path.parent / leaf).write_bytes(content)
        record = dict(id=id_, tag=tag, owner=OWNERS[tag], source=source.as_posix(),
                      sourceSha256=checksum(data).lower(), sample="构造文件", **meta)
        if entries is not None:
            record["rows"] = [dict(name=name, sha256=checksum(wire)) for name, wire in entries]
        target.append(record)

    one = b"chapter=directive\r\nexample=first\r\n"
    repeat = b"A" * 57 + b"\xffEND"
    dx_code = b"A\xff\xa4\x01\0\xff\xffEND"
    narrow = [("Scene/序章.txt", repeat, "lz", dx_code), ("guide.ini", one, "plain", None)]
    for version in (1, 4, 6, 7):
        key = b"_ppiixxeell_" if version == 7 else bytes(b ^ version for b in bytes.fromhex("351157239c5581ff28b13a60"))
        wire_items = narrow if version > 1 else [(name, content, "plain", None) for name, content, _, _ in narrow]
        wire, rows = dx_archive(version, wire_items, key)
        emit(positive, f"dx-{version}", "DXA", "bundle.dxa", wire, entries=rows, variant=f"DxLib {version} 版和子目录")
    emit(negatives, "dx-truncated-index", "DXA", "bundle.dxa", wire[:-5])

    for compound, keyword in ((False, b"DXARC"), (True, b"DXLIBARC")):
        items = narrow
        if compound:
            items = [(narrow[0][0], repeat, "lz+huff", dx_code), narrow[1],
                     ("long.bin", bytes(range(251)) * 11, "huff", None)]
        wire, rows = dx_archive(8, items, keyword, compressed_table=compound, huffman_kb=1 if compound else 0xff)
        key_label = keyword.decode("ascii")
        emit(positive, "dx8-" + key_label.lower(), "BIN/DXLIB", "pack.bin", wire, entries=rows, referenceScheme=key_label,
             variant="复合目录、Huffman 两端及 DX LZ" if compound else "默认 DXARC 密钥与标准目录")
        if compound:
            broken = bytearray(wire)
            pack_into("<q", broken, 0x20, len(wire))
            emit(negatives, "dx8-invalid-directory", "BIN/DXLIB", "pack.bin", broken)

    for scheme in (None, "v1", "v2"):
        items = [("scene/例.txt", one, "aes-lz" if scheme else "slice"), ("cover.ini", repeat, "aes" if scheme else "plain")]
        wire = pcf_archive(items, scheme)
        emit(positive, "pcf-aes-" + scheme if scheme else "pcf-plain", "PCF", "pack.pcf", wire, entries=[(n, b) for n, b, _ in items],
             variant=f"{scheme} 密钥派生、AES 与 LZSS" if scheme else "原样条目与长度截断")
    wire = bytearray(wire)
    pack_into("<I", wire, 0x30, len(wire))
    emit(negatives, "pcf-invalid-index-length", "PCF", "pack.pcf", wire)

    entries = [("title.txt", one), ("opt.bin", repeat)]
    body, index = eagls_archive(entries, 28)
    emit(positive, "eagls-short", "PAK/EAGLS", "data.pak", body, entries=entries, sidecars=[("data.idx", index)],
         variant="28 字节目录与两项相对位置")
    emit(negatives, "eagls-missing-index", "PAK/EAGLS", "data.pak", body)
    emit(negatives, "eagls-invalid-range", "PAK/EAGLS", "data.pak", body[:-1], sidecars=[("data.idx", index)])
    for kind in ("crt", "lehmer"):
        picture, decoded = eagls_gr(kind)
        body, index = eagls_archive([("photo.gr", picture)], 40)
        emit(positive, f"eagls-gr-{kind}", "PAK/EAGLS", "cg.pak", body, entries=[("photo.gr", decoded)], sidecars=[("cg.idx", index)],
             variant=f"40 字节目录和 {kind} CG", image=True)
        positive[-1]["rows"][0]["expectedRefPixels"] = checksum(b"\x15\xaa\x42\xff").lower()

    assert {row["tag"] for row in positive} == OWNERS.keys()
    dump(root / "构造样本期望.json", positive)
    dump(root / "反例样本期望.json", negatives)


def verify(root, result, command, red):
    sources = read(root / "构造样本期望.json")
    negatives = read(root / "反例样本期望.json")
    result.mkdir(parents=True, exist_ok=True)
    if appdata := os.environ.get("BLUEBOX_FIXTURE_APPDATA"):
        os.environ["APPDATA"] = appdata
        os.environ["LOCALAPPDATA"] = appdata

    def scan(case, base):
        source = root / base / case["source"]
        report = result / (case["id"] + ".json")
        run(command, "--scan", source.parent, "--report", report, "--rules-only")
        document = read(report)
        assert Path(document["selectedFolder"]).resolve() == source.parent.resolve(), case["id"]
        return {r["reader"] for r in document["readerTrials"] if r["source"] == source.name and r["reason"] == "accepted"}

    if red:
        with ThreadPoolExecutor(max_workers=3) as pool:
            missing = list(pool.map(lambda c: c["owner"] not in scan(c, "构造输入"), sources))
        assert all(missing), missing
        dump(result / "基线.json", [{"id": case["id"], "missing": miss} for case, miss in zip(sources, missing)])
        print(len(sources), "positive archives rejected by baseline")
        return

    references = {r["source"]: r for r in read(root / "原版构造样本.json")}

    def positive(case):
        source = root / "构造输入" / case["source"]
        assert checksum(source.read_bytes()).lower() == case["sourceSha256"]
        assert scan(case, "构造输入") == {case["owner"]}, case["id"]
        reference = references[case["source"]]
        assert reference.get("owner") == case["owner"], (case["id"], reference)
        project = result / case["id"]
        run(command, "--extract", source.parent, "--output", project, "--rules-only", "--no-compose")
        assets = [row for row in lines(project / "assets.jsonl") if row["package"] == source.name]
        organized = {row["id"]: row for row in lines(project / "整理结果" / "资源清单.jsonl")}
        assert len(assets) == len(case["rows"]) == len(reference["rows"]), (case["id"], assets, reference)
        output = read(project / "运行结果.json")
        assert output["unexportedEntries"] == output["unreadablePackages"] == 0, (case["id"], output)
        for asset, native, expected in zip(assets, reference["rows"], case["rows"]):
            assert asset["originalName"].replace("\\", "/") == native["name"].replace("\\", "/") == expected["name"], (case["id"], asset, native, expected)
            assert not asset["error"] and checksum(Path(asset["rawPath"]).read_bytes()) == asset["sha256"] == native["sha256"] == expected["sha256"], (case["id"], asset, native)
            path = project / "整理结果" / organized[asset["id"]]["output"]
            assert checksum(path.read_bytes()) == (asset.get("previewSha256") or asset["sha256"]), (case["id"], path)
            if case.get("image"):
                from PIL import Image

                assert asset["kind"] == "image" and asset.get("previewSha256"), (case["id"], asset)
                with Image.open(asset["previewPath"]) as preview:
                    pixels = checksum(preview.convert("RGBA").tobytes("raw", "BGRA")).lower()
                assert pixels == native["pixels"] == expected["expectedRefPixels"], (case["id"], asset)
        return dict(**case, entries=len(assets), scope=SCOPES[case["tag"]], implementation="DxLibArchives.cs、PrimelAndEaglsArchives.cs",
                    referenceMode=reference["referenceMode"], reference="GARbro 逐项名称和内容字节一致")

    def rejected(case):
        accepted = scan(case, "反例输入")
        assert case["owner"] not in accepted, (case["id"], accepted)
        return dict(**case, accepted=sorted(accepted))

    with ThreadPoolExecutor(max_workers=3) as pool:
        passed = list(pool.map(positive, sources))
        declined = list(pool.map(rejected, negatives))
    dump(result / "封包验收明细.json", [{**row, "source": "构造输入/" + row["source"]} for row in passed])
    dump(result / "窗口输入.json", [dict(key=row["id"], reader=row["owner"],
        folder=str((root / "构造输入" / row["source"]).parent.resolve()), reference=str((result / row["id"]).resolve())) for row in passed])
    dump(result / "反例核验.json", declined)
    print(len({row["owner"] for row in passed}), "owners;", len(passed), "archives;",
          sum(row["entries"] for row in passed), "entries;", len(declined), "negative cases")


if __name__ == "__main__":
    action, directory = sys.argv[1:3]
    if action == "create":
        create(Path(directory))
    elif action in {"red", "verify"}:
        verify(Path(directory), Path(sys.argv[3]), sys.argv[4:], action == "red")
    else:
        raise SystemExit("Usage: create ROOT | red ROOT RESULT COMMAND | verify ROOT RESULT COMMAND")
