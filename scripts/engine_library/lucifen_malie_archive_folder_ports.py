"""Folder-level Lucifen and Malie archive fixtures and byte verification."""

from base64 import b64decode
from concurrent.futures import ThreadPoolExecutor
import os
from pathlib import Path
from struct import pack, pack_into, unpack_from
import sys
from zlib import compress

from console_archive_folder_ports import checksum, dump, lines, read, run


OWNERS = {
    "LPK": "ArcFormats|GameRes.Formats.Lucifen.LpkOpener",
    "LIBP": "ArcFormats|GameRes.Formats.Malie.DatOpener",
}
SCOPES = {
    "LPK": "LPK1 文件名派生密钥、原版已知配置、SCRIPT.LPK 静态密钥表、两种字树宽度和条目宽度、对齐、前缀、LZSS 与内容解码。",
    "LIBP": "明文 LIBP、原版已知 Camellia/CFI 配置、两种数据对齐、加密 LIBU 目录、分层名称、TXTz 与 PSBz 解压。",
}


def rotate(v, bits, width=32):
    bits %= width
    return ((v << bits) | (v >> (width - bits))) & ((1 << width) - 1)


def align(offset, unit):
    return (offset + unit - 1) & -unit


def lpk_index_xor(plain, key, pattern, index):
    raw = bytearray(plain)
    for p in range(0, len(raw) - 3, 4):
        pack_into("<I", raw, p, unpack_from("<I", raw, p)[0] ^ key)
        pattern = rotate(pattern, 4 if index else -4)
        key = rotate(key, -pattern if index else pattern)
    return raw


def lpk_trie(names, width):
    trie = {}
    for index, name in enumerate(names):
        leaf = trie
        for char in name.encode("cp932"):
            leaf = leaf.setdefault(char, {})
        leaf[0] = index
    data = bytearray()

    def join(node):
        data.append(len(node))
        start = len(data)
        data.extend(bytes((1 + width) * len(node)))
        for i, (letter, value) in enumerate(node.items()):
            p = start + i * (1 + width)
            data[p] = letter
            target = len(data) - (p + 1 + width) if letter else value
            pack_into("<i" if width == 4 else "<H", data, p + 1, target)
            if letter:
                join(value)

    join(trie)
    return data


def literal_lzss(data):
    return b"".join(bytes([(1 << len(data[p:p + 8])) - 1]) + data[p:p + 8] for p in range(0, len(data), 8))


def lpk(file_name, entries, profile, *, flags=2, width=2, prefix=b"", even=False, extra=None):
    base = Path(file_name).stem.upper().encode("cp932")
    k1, k2 = profile["key1"], profile["key2"]
    for front, back in zip(base, reversed(base)):
        k1 = rotate(k1 ^ back, -7)
        k2 = rotate(k2 ^ front, 7)
    file_key = extra if extra is not None else profile["files"].get(file_name.upper(), (0, 0))
    k1, k2 = k1 ^ file_key[0], k2 ^ file_key[1]
    trie = lpk_trie([row[0] for row in entries], width)
    directory = pack("<IB", len(entries), len(prefix)) + prefix + bytes([width == 4]) + pack("<I", len(trie)) + trie
    record_size = (13 if flags & 8 else 9) - even
    data_base = align(8 + len(directory) + record_size * len(entries), 2048 if flags & 1 else 1)
    contents = bytearray()
    for name, data, packed in entries:
        wire = data
        if flags & 4:
            cut = min(len(wire), 256)
            wire = lpk_index_xor(wire[:cut], k1, profile["pattern"], False) + wire[cut:]
        if flags & 16 and not (flags & 32 and name.lower().endswith(".elg")):
            wire = bytes(rotate(x, 4, 8) ^ profile["contentXor"] for x in wire)
        if packed:
            wire = literal_lzss(wire)
        offset = align(data_base + len(contents), 2048 if flags & 1 else 1)
        contents.extend(bytes(offset - data_base - len(contents)))
        contents.extend(wire)
        directory += (b"" if even else b"\x05") + pack("<II", offset >> 11 if flags & 1 else offset, len(wire))
        if flags & 8:
            directory += pack("<I", len(data) if packed else 0)
    index_len = data_base - 8
    directory += bytes(index_len - len(directory))
    code = (data_base >> 11 if flags & 1 else index_len) | (flags << 24)
    return b"LPK1" + pack("<I", code ^ k2) + lpk_index_xor(directory, k2, profile["pattern"], True) + contents


def script_key_table(name, pair):
    wire = bytearray(180)
    wire[:4] = b"SOB0"
    pack_into("<II", wire, 4, 0, 120)
    opcodes = [0x28, 0, 1, 8, 1, 8, 1, 8, pair[0], 8, pair[1], 5,
               0, 0, 0, 0, 0, 0x28, 0, 1, 8, 80, 8, 0xffffffff, 8, 1, 8, 1, 5]
    pack_into("<29I", wire, 16, *opcodes)
    packet = name.upper().encode("cp932") + b"\0"
    wire[147:147 + len(packet)] = packet
    return wire


def libp_record(name, flags, index, size):
    return pack("<20sIII", name.encode("cp932"), flags, index, size)


def libp(alignment, items):
    # Root -> subgroup and root leaf. Subgroup -> remaining leaves.
    item_rows = [libp_record(name, 0x10000, i, len(wire)) for i, (name, wire, _) in enumerate(items)]
    records = [libp_record("/", 0, 1, 2), libp_record("台詞", 0, 3, len(items) - 1), item_rows[0], *item_rows[1:]]
    raw = bytearray(b"LIBP" + pack("<III", len(records), len(items), 0) + b"".join(records))
    offset_table = []
    offset = 0
    for _, wire, _ in items:
        offset_table.append(offset)
        offset += max(1, align(len(wire), 1024) // 1024)
    raw += pack("<" + "I" * len(items), *offset_table)
    data_base = align(len(raw), alignment)
    raw.extend(bytes(data_base - len(raw)))
    for block, (_, wire, _) in zip(offset_table, items):
        raw.extend(bytes(data_base + block * 1024 - len(raw)))
        raw.extend(wire)
    return raw


def libu(items):
    offset = 16 + len(items) * 80
    index = bytearray(b"LIBU" + pack("<III", 0, len(items), 0))
    for name, data in items:
        index.extend(pack("<68sIq", name.encode("utf-16le"), len(data), offset))
        offset += len(data)
    return index + b"".join(data for _, data in items)


def malie_encrypt(data, profile):
    data = bytes(data) + bytes(-len(data) % 16)
    if profile["kind"] == "LibCamelliaScheme":
        from cryptography.hazmat.decrepit.ciphers.algorithms import Camellia
        from cryptography.hazmat.primitives.ciphers import Cipher, modes

        raw_key = pack(">4I", *profile["key"][48:])
        cipher = Cipher(Camellia(raw_key), modes.ECB()).encryptor()
        result = bytearray(cipher.update(data) + cipher.finalize())
        for p in range(0, len(result), 16):
            direction = ((p >> 4) & 15) + 16
            values = unpack_from("<4I", result, p)
            pack_into("<4I", result, p, *(rotate(v, direction if i & 1 else -direction) for i, v in enumerate(values)))
        return result

    key = b64decode(profile["key"])
    result = bytearray()
    for p in range(0, len(data), 16):
        block_index = p >> 4
        values = unpack_from("<4I", data, p)
        block = bytearray()
        for i, (key_at, word_at) in enumerate(zip((0, 3, 6, 9), (12, 15, -14, -11))):
            select = 1 if i & 1 else -1
            word = rotate(values[i], -select * (key[(block_index + word_at) & 31] ^ 0xA5))
            mask = rotate(profile["rotate"][i], select * (key[(block_index + key_at) & 31] ^ 0xA5))
            block.extend(pack("<I", word ^ mask))
        result.extend([block[0], *(b ^ block[0] for b in block[1:])])
    return result


def create(root, profiles):
    data = read(profiles)
    lpk_profiles = {row["name"]: row for row in data["lucifen"]}
    malie_profiles = {row["name"]: row for row in data["malie"]}
    default = lpk_profiles["Default"]
    positives, negatives = [], []

    def emit(cases, key, tag, filename, wire, *, entries=(), variant="", companions=(), reference_profile=None, accepted_owner=None):
        path = Path(key) / filename
        base = root / ("构造输入" if cases is positives else "反例输入") / key
        base.mkdir(parents=True, exist_ok=True)
        (base / filename).write_bytes(wire)
        for name, value in companions:
            (base / name).write_bytes(value)
        case = dict(id=key, tag=tag, owner=OWNERS[tag], source=path.as_posix(), sourceSha256=checksum(wire).lower(),
                    variant=variant, rows=[dict(name=n, sha256=checksum(v)) for n, v in entries])
        if reference_profile:
            case["referenceProfile"] = reference_profile
        if accepted_owner:
            case["acceptedOwner"] = accepted_owner
        if companions:
            case["companions"] = [dict(path=name, sha256=checksum(value).lower()) for name, value in companions]
        cases.append(case)

    one = b"first constructed resource\r\n"
    two = b"second member, passed through the configured transform\n"
    data = [("docs/案内.txt", one, False), ("docs/二番.txt", two, False), ("voice/empty.bin", b"", False)]
    wire = lpk("資料.lpk", data, default, even=True)
    emit(positives, "lpk-default", "LPK", "資料.lpk", wire, entries=[(n, b) for n, b, _ in data], variant="默认密钥、CP932 文件名、16 位字树、偶数记录与空条目")
    emit(negatives, "lpk-incorrect-name", "LPK", "renamed.lpk", wire)
    emit(negatives, "lpk-cut-entry", "LPK", "資料.lpk", wire[:-7])

    data = [("data/entry.txt", one * 20, True), ("data/raw.bin", two, False), ("still.elg", bytes(range(35)), False)]
    prefix = b"prefix:"  # The archive's restored prefix applies to every nonempty member.
    wire = lpk("PATCH.LPK", data, default, flags=0x7f, width=4, prefix=prefix)
    emit(positives, "lpk-patch", "LPK", "PATCH.LPK", wire, entries=[(n, prefix + b) for n, b, _ in data], variant="32 位字树、2048 对齐、LZSS、前缀、两层变换和 ELG 例外")

    data = [("script.dat", two + one, False)]
    title = lpk_profiles["Rikorisu ~Lycoris Radiata~"]
    emit(positives, "lpk-alternate", "LPK", "voice.lpk", lpk("voice.lpk", data, title, flags=0x16),
         entries=[(n, b) for n, b, _ in data], variant="原版第二种种子及内容变换", reference_profile=title["name"])

    title = lpk_profiles["Prism Princess"]
    assert "PRIS_PRN.EXE" in title["markers"]
    emit(positives, "lpk-per-file", "LPK", "SYS.LPK", lpk("SYS.LPK", data, title, flags=0x06),
         entries=[(n, b) for n, b, _ in data], variant="原版 Prism Princess 文件专用密钥", companions=[("PRIS_PRN.EXE", bytes(4))])

    pair = 0x72a4099c, 0x64208119
    script = lpk("SCRIPT.LPK", [("gameinit.sob", script_key_table("voice.lpk", pair), False)], default, flags=0x16)
    voice = lpk("voice.lpk", data, default, flags=0x16, extra=pair)
    emit(positives, "lpk-local-key", "LPK", "voice.lpk", voice, entries=[(n, b) for n, b, _ in data],
         variant="从同目录 SCRIPT.LPK 中静态查找文件密钥", companions=[("SCRIPT.LPK", script)], reference_profile="Default")
    emit(negatives, "lpk-missing-script", "LPK", "voice.lpk", voice)

    items = [("first.bin", one, one), ("second.txtz", compress(two), two),
             ("third.psbz", b"PSBZ" + pack("<I", len(one + two) - 3) + compress(one + two), one + two),
             ("literal.psbz", b"not a wrapper", b"not a wrapper")]
    expected = [("台詞/" + name, plain) for name, _, plain in items[1:]] + [(items[0][0], items[0][2])]
    direct = libp(1024, items)
    emit(positives, "libp-plain", "LIBP", "data.dat", direct, entries=expected, variant="明文 LIBP、分层目录与两类 zlib 条目")
    bad = bytearray(direct)
    table_start = 16 + unpack_from("<I", bad, 4)[0] * 32
    pack_into("<I", bad, table_start, 0x7fffffff)
    emit(negatives, "libp-invalid-sector", "LIBP", "data.dat", bad)
    emit(negatives, "libp-truncated", "LIBP", "data.dat", direct[:90])

    for key, title in [("camellia-1k", "Aki Uso -The only neat thing to do-"), ("camellia-4k", "Ars:Magna!"),
                       ("cfi", "Boukyaku Shitsuji to Koi Suru Ojou-sama no Memoir")]:
        profile = malie_profiles[title]
        wire = malie_encrypt(libp(profile["alignment"], items), profile)
        emit(positives, "libp-" + key, "LIBP", "data.dat", wire, entries=expected, variant=key, reference_profile=title)

    inner = libu([("台詞.txtz", compress(one + two))])
    unicode_archive = libu([("資料", inner), ("章.txt", two)])
    profile = malie_profiles["Boukyaku Shitsuji to Koi Suru Ojou-sama no Memoir"]
    emit(positives, "libp-encrypted-libu", "LIBP", "data.lib", malie_encrypt(unicode_archive, profile),
         entries=[("資料/台詞.txtz", one + two), ("章.txt", two)], variant="CFI 加密的 LIBU 多层 UTF-16 目录", reference_profile=profile["name"])
    emit(negatives, "libu-plain-owner", "LIBP", "data.lib", unicode_archive,
         accepted_owner="ArcFormats|GameRes.Formats.Malie.LibUOpener")
    plain_lib = b"LIB\0" + bytes(4) + pack("<H", 1) + bytes(6) + pack("<36sIII", b"plain.bin", len(one), 64, 0) + one
    emit(negatives, "lib-plain-owner", "LIBP", "data.lib", plain_lib,
         accepted_owner="ArcFormats|GameRes.Formats.Malie.LibOpener")
    dump(root / "构造样本期望.json", positives)
    dump(root / "反例样本期望.json", negatives)


def create_profile_matrix(root, profiles):
    data = read(profiles)
    cases = []

    def emit(tag, filename, profile, wire, entries):
        key = f"{tag.lower()}-profile-{len(cases) + 1:02d}"
        relative = Path(key) / filename
        source = root / "构造输入" / relative
        source.parent.mkdir(parents=True, exist_ok=True)
        source.write_bytes(wire)
        cases.append(dict(id=key, tag=tag, owner=OWNERS[tag], source=relative.as_posix(),
                          sourceSha256=checksum(wire).lower(), referenceProfile=profile["name"],
                          variant=profile.get("kind", "原版 Lucifen 配置"),
                          rows=[dict(name=n, sha256=checksum(value)) for n, value in entries]))

    plain = b"profile-matrix member bytes\n"
    for profile in data["lucifen"]:
        filename = next(iter(profile["files"]), "TEST.LPK")
        entries = [("member.txt", plain)]
        archive = lpk(filename, [(name, body, False) for name, body in entries], profile, flags=0x16)
        emit("LPK", filename, profile, archive, entries)

    items = [("first.bin", plain, plain), ("second.txtz", compress(plain), plain)]
    entries = [("台詞/second.txtz", plain), ("first.bin", plain)]
    for profile in data["malie"]:
        archive = malie_encrypt(libp(profile["alignment"], items), profile)
        emit("LIBP", "data.dat", profile, archive, entries)
    dump(root / "构造样本期望.json", cases)
    dump(root / "反例样本期望.json", [])


def verify(root, result, command, red):
    positives = read(root / "构造样本期望.json")
    negatives = read(root / "反例样本期望.json")
    result.mkdir(parents=True, exist_ok=True)
    if appdata := os.environ.get("BLUEBOX_FIXTURE_APPDATA"):
        os.environ["APPDATA"] = appdata
        os.environ["LOCALAPPDATA"] = appdata

    def scan(case, category):
        source = root / category / case["source"]
        report = result / (case["id"] + ".json")
        run(command, "--scan", source.parent, "--report", report, "--rules-only")
        document = read(report)
        assert Path(document["selectedFolder"]).resolve() == source.parent.resolve(), case["id"]
        return {r["reader"] for r in document["readerTrials"] if r["source"] == source.name and r["reason"] == "accepted"}

    if red:
        with ThreadPoolExecutor(max_workers=3) as pool:
            missing = list(pool.map(lambda c: c["owner"] not in scan(c, "构造输入"), positives))
        assert all(missing), missing
        dump(result / "基线.json", [{"id": c["id"], "missing": miss} for c, miss in zip(positives, missing)])
        print(len(positives), "positive archives rejected by baseline")
        return

    native = {r["source"]: r for r in read(root / "原版构造样本.json")}

    def accepted(case):
        source = root / "构造输入" / case["source"]
        assert checksum(source.read_bytes()).lower() == case["sourceSha256"]
        for companion in case.get("companions", []):
            assert checksum((source.parent / companion["path"]).read_bytes()).lower() == companion["sha256"]
        assert scan(case, "构造输入") == {case["owner"]}, case["id"]
        oracle = native[case["source"]]
        assert oracle.get("owner") == case["owner"], (case["id"], oracle)
        project = result / case["id"]
        run(command, "--extract", source.parent, "--output", project, "--rules-only", "--no-compose")
        assets = [a for a in lines(project / "assets.jsonl") if a["package"] == source.name]
        manifest = {r["id"]: r for r in lines(project / "整理结果" / "资源清单.jsonl")}
        summary = read(project / "运行结果.json")
        assert summary["unreadablePackages"] == summary["unexportedEntries"] == 0, (case["id"], summary)
        assert len(assets) == len(case["rows"]) == len(oracle["rows"]), (case["id"], assets, oracle)
        for item, row, reference in zip(assets, case["rows"], oracle["rows"]):
            assert item["originalName"].replace("\\", "/") == reference["name"].replace("\\", "/") == row["name"], (case["id"], item, reference)
            assert not item["error"] and checksum(Path(item["rawPath"]).read_bytes()) == item["sha256"] == reference["sha256"] == row["sha256"], (case["id"], item, reference)
            target = project / "整理结果" / manifest[item["id"]]["output"]
            assert checksum(target.read_bytes()) == (item.get("previewSha256") or item["sha256"]), (case["id"], target)
        return dict(**case, entries=len(assets), scope=SCOPES[case["tag"]], implementation="LucifenLpkArchive.cs" if case["tag"] == "LPK" else "MalieLibpArchive.cs、MalieCamellia.cs",
                    referenceMode=oracle["referenceMode"], reference="GARbro 逐项名称和内容字节一致")

    def control(case):
        owners = scan(case, "反例输入")
        assert case["owner"] not in owners, (case["id"], owners)
        if case.get("acceptedOwner"):
            assert owners == {case["acceptedOwner"]}, (case["id"], owners)
        return dict(**case, accepted=sorted(owners))

    with ThreadPoolExecutor(max_workers=3) as pool:
        passed = list(pool.map(accepted, positives))
        controls = list(pool.map(control, negatives))
    dump(result / "封包验收明细.json", [{**row, "sample": "构造文件", "source": "构造输入/" + row["source"]} for row in passed])
    dump(result / "窗口输入.json", [dict(key=row["id"], reader=row["owner"],
         folder=str((root / "构造输入" / row["source"]).parent.resolve()), reference=str((result / row["id"]).resolve())) for row in passed])
    dump(result / "反例核验.json", controls)
    print(len({row["owner"] for row in passed}), "owners;", len(passed), "archives;",
          sum(row["entries"] for row in passed), "entries;", len(controls), "negative cases")


if __name__ == "__main__":
    action, directory = sys.argv[1:3]
    if action == "create":
        create(Path(directory), Path(sys.argv[3]))
    elif action == "create-profiles":
        create_profile_matrix(Path(directory), Path(sys.argv[3]))
    elif action in {"red", "verify"}:
        verify(Path(directory), Path(sys.argv[3]), sys.argv[4:], action == "red")
    else:
        raise SystemExit("Usage: create|create-profiles ROOT PROFILES | red|verify ROOT RESULT COMMAND")
