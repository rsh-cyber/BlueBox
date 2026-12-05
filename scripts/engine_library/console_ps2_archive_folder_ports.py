"""Verify PS2 and Xbox 360 archive dispatch and original entry bytes."""

from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from struct import pack, pack_into
import os
import sys

from console_archive_folder_ports import checksum, dump, field, lines, lzs_literals, read, run
from console_graphics_archive_folder_ports import rgb_tim2


OWNERS = {
    "PAC/LZS-TIM2": "DigitalWorks.PacSingleOpener",
    "DAT/KID & MAGES PS2 DAT RAW": "Kid.DATRAWOpener",
    "KLZ/KID PS2": "Kid.KlzOpener",
    "DAT/LNK": "Kid.LnkOpener",
    "ARC/SCXA Pia Carrot e Youkoso 4 Xbox360": "FC01.SCXAOpener",
}
OWNERS = {tag: "ArcFormats|GameRes.Formats." + name for tag, name in OWNERS.items()}
SCOPES = {
    "PAC/LZS-TIM2": "从 .pac 的单个 LZS 封装导出 TIM2，安全保留输入文件名。",
    "DAT/KID & MAGES PS2 DAT RAW": "固定 4096 槽、2 KiB 扇区偏移与 1 KiB 长度单位，保留原始内容。",
    "KLZ/KID PS2": "多纹理 KLZ，识别对齐的 TIM2，以压缩和原样块还原各条目。",
    "DAT/LNK": "原样、LND 字面量与回引、CPS 原样与加密及双封装。",
    "ARC/SCXA Pia Carrot e Youkoso 4 Xbox360": "相对索引指针、大容器内变长 ASCII 名称与原始条目。",
}


def scxa(entries):
    index = bytearray()
    roster = [None] * len(entries)
    starts = [sum(len(payload) for _, payload in entries[:i]) for i in range(len(entries))]
    for i in reversed(range(len(entries))):
        name, payload = entries[i]
        roster[i] = len(index)
        index.extend(pack("<II", starts[i], len(payload)) + name.encode("ascii") + b"\0")
    pointers = pack("<" + "I" * len(entries), *roster)
    return b"SCXA" + pack("<II", 12 + len(pointers) + len(index), len(entries)) + pointers + index + b"".join(data for _, data in entries)


def kid_raw(entries):
    directory = bytearray(0x8000)
    data = bytearray()
    for slot, sector, payload in entries:
        assert len(payload) % 1024 == 0 and sector * 2048 >= len(data)
        pack_into("<II", directory, slot * 8, sector, len(payload) // 1024)
        data.extend(bytes(sector * 2048 - len(data)))
        data.extend(payload)
    return bytes(directory) + bytes(data)


def kid_lnk(entries):
    offset = 0
    directory = bytearray(b"LNK\0" + pack("<I", len(entries)) + bytes(8))
    for name, payload, packed in entries:
        directory.extend(pack("<II", offset, len(payload) * 2 + int(packed)) + field(name, 24))
        offset += len(payload)
    return directory + b"".join(payload for _, payload, _ in entries)


def lnd_commands():
    literal = b"abcdefghijklmnopqrstuvwxyz0123456"
    stream = b"\x02abc\x80\x02\x40\x02XY\xc1Z\x20\x01" + literal + b"\xe0\x01!"
    plain = b"abcabXYXYXYZZZ" + literal + b"!" * 34
    return stream, plain


def lnd_file(commands, size):
    return b"lnd\0" + pack("<III", 0, size, 0) + commands


def lnd_literal(data):
    return b"".join(bytes([len(data[i:i + 32]) - 1]) + data[i:i + 32] for i in range(0, len(data), 32))


def cps(data, commands=None, encrypted=False):
    first_word = 0x3aada441 if encrypted else 0
    block = pack("<I", first_word) + (commands if commands is not None else data)
    block += bytes((-len(block)) % 4)
    size = 20 + len(block)
    key_at = 16 if encrypted else 0
    cipher = bytearray()
    key = (first_word + key_at + 0x3786425) & 0xffffffff
    for offset in range(0, len(block), 4):
        plain = int.from_bytes(block[offset:offset + 4], "little")
        masked = plain if not encrypted or offset == 0 else (plain + key + size) & 0xffffffff
        cipher.extend(pack("<I", masked))
        key = (1103515245 * key + 39686) & 0xffffffff
    return b"CPS\0" + pack("<IHHI", size, 0, int(commands is not None), len(data)) + cipher + pack("<I", key_at + 0x7534682)


def klz_literal(data):
    body = b"".join(b"\0" + data[i:i + 8] for i in range(0, len(data), 8))
    return pack(">H", len(body)) + body


def klz(data, stored=False):
    if stored:
        return pack(">IH", len(data), 0x4001) + data[:0x4000] + klz_literal(data[0x4000:])
    return pack(">I", len(data)) + klz_literal(data)


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    cases, negatives = [], []

    def emit(target, key, tag, file, data, *, items=None, **metadata):
        folder = "构造输入" if target is cases else "反例输入"
        source = Path(key) / file
        full = root / folder / source
        full.parent.mkdir(parents=True, exist_ok=True)
        full.write_bytes(data)
        row = dict(id=key, source=source.as_posix(), sourceSha256=checksum(data).lower(),
                   owner=OWNERS[tag], tag=tag, sample="构造文件", **metadata)
        if items is not None:
            row["rows"] = [dict(name=name, sha256=checksum(data)) for name, data in items]
        target.append(row)

    first = rgb_tim2(5, 3, 17)[2]
    second = rgb_tim2(3, 2, 35)[2]
    tag = "PAC/LZS-TIM2"
    wire = lzs_literals(first)
    emit(cases, "pac-tim2", tag, "picture.pac", wire, items=[("picture.pac", first)],
         referenceAbsoluteName=True, variant="LZS 内首个字面块是 TIM2")
    emit(negatives, "pac-image-extension", tag, "picture.tm2", wire,
         expectedOwner="ArcFormats|GameRes.Formats.DigitalWorks.TM2ArkFormat")
    emit(negatives, "pac-no-tim2", tag, "picture.pac", wire[:9] + b"JUNK" + wire[13:])

    compressed_text = b"story=ps2\nline=1\n"
    fixture = [(0, 0, b"raw segment A" * 70 + bytes(1024 - 13 * 70)),
               (4095, 2, bytes(range(256)) * 8)]
    tag = "DAT/KID & MAGES PS2 DAT RAW"
    wire = kid_raw(fixture)
    emit(cases, "kid-dat", tag, "bundle.dat", wire,
         items=[(f"bundle{slot:05d}", data) for slot, _, data in fixture],
         variant="首尾非空槽，带扇区空白和非连续载荷")
    emit(negatives, "kid-dat-truncated", tag, "bundle.dat", wire[:-1])
    bad = bytearray(wire)
    pack_into("<II", bad, 16, 0, 2)
    emit(negatives, "kid-dat-overlap", tag, "bundle.dat", bad)

    tag = "KLZ/KID PS2"
    raw = first + b"skip-this-block!" + second
    emit(cases, "kid-klz", tag, "bundle.klz", klz(raw),
         items=[("bundle_00.tm2", first), ("bundle_01.tm2", second)], variant="一个压缩块和两个间隔排布的纹理")
    gap = (0x4000 - len(first) + 15) // 16 * 16
    raw = first + bytes(gap) + second
    assert len(raw) > 0x4000
    emit(cases, "kid-klz-stored", tag, "bundle.klz", klz(raw, stored=True),
         items=[("bundle_00.tm2", first), ("bundle_01.tm2", second)], variant="16 KiB 原样块和压缩末块")
    emit(negatives, "kid-klz-single", tag, "bundle.klz", klz(first),
         expectedOwner="ArcFormats|GameRes.Formats.Kid.KlzFormat")
    emit(negatives, "kid-klz-truncated", tag, "bundle.klz", klz(raw, stored=True)[:-6])

    command, decoded = lnd_commands()
    encrypted = cps(decoded, command, True)
    wrapped = lnd_file(lnd_literal(encrypted), len(encrypted))
    plain_cps = cps(compressed_text)
    tag = "DAT/LNK"
    wire = kid_lnk([("日本語.txt", compressed_text, False), ("lnd.txt", lnd_file(command, len(decoded)), True),
                    ("cps.txt", plain_cps, False), ("encrypted.txt", encrypted, False), ("nested.txt", wrapped, True)])
    emit(cases, "kid-lnk", tag, "bundle.dat", wire,
         items=[("日本語.txt", compressed_text), ("lnd.txt", decoded), ("cps.txt", compressed_text), ("encrypted.txt", decoded), ("nested.txt", decoded)],
         variant="原始、LND 四类命令、无密钥 CPS、加密 CPS、LND 内另一个 CPS")
    emit(negatives, "kid-lnk-truncated", tag, "bundle.dat", wire[:-1])

    tag = "ARC/SCXA Pia Carrot e Youkoso 4 Xbox360"
    entries = [("scripts/start.txt", compressed_text), ("cfg.ini", b"stage=4\r\n")]
    wire = scxa(entries)
    emit(cases, "scxa", tag, "bundle.arc", wire, items=entries, variant="双条目、反序名称池、相对载荷偏移")
    damaged = bytearray(wire)
    pack_into("<I", damaged, 12, 0xffffffff)
    emit(negatives, "scxa-name-offset", tag, "bundle.arc", damaged)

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
        assert len(assets) == len(case["rows"]) == len(reference["rows"]), (case["id"], assets)
        assert read(project / "运行结果.json")["unexportedEntries"] == 0, case["id"]
        for asset, ref, expected in zip(assets, reference["rows"], case["rows"]):
            ref_name = ref["name"].replace("\\", "/")
            if case.get("referenceAbsoluteName"):
                assert Path(ref_name).resolve() == source.resolve(), ref_name
                ref_name = Path(ref_name).name
            assert asset["originalName"].replace("\\", "/") == ref_name == expected["name"], (case["id"], asset, ref, expected)
            assert not asset["error"], (case["id"], asset)
            assert checksum(Path(asset["rawPath"]).read_bytes()) == asset["sha256"] == ref["sha256"] == expected["sha256"], (case["id"], asset, ref)
            organized = project / "整理结果" / org[asset["id"]]["output"]
            assert checksum(organized.read_bytes()) == (asset.get("previewSha256") or asset["sha256"]), (case["id"], organized, asset)
        return dict(**case, entries=len(assets), implementation="ConsolePs2Archives.cs", scope=SCOPES[case["tag"]],
                    referenceMode=reference["referenceMode"], reference="GARbro 逐项文件名和原始导出字节一致，单文件封装去除宿主绝对路径")

    def rejected(case):
        accepted = scan(case, "反例输入")
        if case.get("expectedOwner"):
            assert accepted == {case["expectedOwner"]}, (case["id"], accepted)
        else:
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
          sum(row["entries"] for row in done), "entries;", len(bad), "negative and ownership checks")


if __name__ == "__main__":
    action, directory = sys.argv[1:3]
    if action == "create":
        create(Path(directory))
    elif action in {"red", "verify"}:
        run_cases(Path(directory), Path(sys.argv[3]), sys.argv[4:], action)
    else:
        raise SystemExit("Usage: create ROOT | red ROOT RESULT COMMAND | verify ROOT RESULT COMMAND")
