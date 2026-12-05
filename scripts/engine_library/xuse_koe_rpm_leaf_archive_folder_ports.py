"""Compare Xuse, RealLive, RPM and Leaf archive exports with the original."""

from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from struct import pack, pack_into
import os
import subprocess
import sys

from console_archive_folder_ports import checksum, dump, field, lines, lzs_literals, read, run


OWNERS = {tag: "ArcFormats|GameRes.Formats." + reader for tag, reader in {
    "KOTORI/Xuse": "Xuse.KotoriOpener", "WAG": "Xuse.WagOpener", "KOE": "RealLive.KoeOpener",
    "ARC/RPM": "Rpm.ArcOpener", "VIDEO/LEAF": "Leaf.VideoOpener",
}.items()}
SCOPES = {
    "KOTORI/Xuse": "位置表、原样 Ogg 及 KOTORi 的 16 字节循环掩码。",
    "WAG": "WAG@ 0x0200、GAF4 0x0300、文件名派生目录及绝对位置掩码，含 DSET 的 PICT/FTAG 和原样回退。",
    "KOE": "KOEPAC 音频索引、默认与显式采样率、直接查表、双半字节差分及静音。",
    "ARC/RPM": "自动恢复周期目录密钥、16/24/32 字节名称字段，偏移 4 的 LZSS 与偏移 8 的原样载荷。",
    "VIDEO/LEAF": "以 .video 为外层名称的 ASF、AVI 和 MPEG 程序流原样导出，并自动生成视频资源。",
}


def make_media(ffmpeg, folder):
    def encode(name, arguments):
        path = folder / name
        subprocess.run([str(ffmpeg), "-nostdin", "-hide_banner", "-loglevel", "error", "-y", *arguments, str(path)],
                       check=True, capture_output=True)
        return path.read_bytes()

    tone = ["-f", "lavfi", "-i", "sine=frequency=396:sample_rate=22050:duration=0.16"]
    ogg = encode("actual.ogg", [*tone, "-c:a", "libvorbis", "-threads", "1"])
    color = ["-f", "lavfi", "-i", "color=c=blue:s=32x24:r=25", "-frames:v", "3", "-an", "-threads", "1"]
    mpg = encode("actual.mpg", [*color, "-c:v", "mpeg1video", "-f", "mpeg"])
    if not mpg.endswith(b"\0\0\x01\xb9"):
        mpg += b"\0\0\x01\xb9"
    return ogg, {
        ".wmv": encode("actual.wmv", [*color, "-c:v", "wmv2", "-f", "asf"]),
        ".avi": encode("actual.avi", [*color, "-c:v", "mpeg4", "-f", "avi"]),
        ".mpg": mpg,
    }


def repeating_xor(data, key, position=0):
    return bytes(value ^ key[(position + i) % len(key)] for i, value in enumerate(data))


def kotori_header(stamp, size):
    head = bytearray(stamp.ljust(size, b"\0"))
    pack_into("<I", head, 6, 0x1a1a00)
    pack_into("<I", head, 0x10, 0x100a618)
    return head


def kotori(ogg):
    wrapped = kotori_header(b"KOTORi", 0x32)
    wrapped[0x20:0x30] = key = bytes(range(0x30, 0x40))
    head = kotori_header(b"KOTORI", 0x18)
    pack_into("<H", head, 0x14, 2)
    offset = len(head) + 12
    return head + pack("<IHIH", offset, 0, offset + len(ogg), 0) + ogg + wrapped + repeating_xor(ogg, key)


def wag_key(word):
    keyword = [b if b < 128 else b - 256 for b in word]
    value = 0
    for i, char in enumerate(keyword):
        value = ((char + i) ^ value) + len(keyword)
    key = bytearray((value & 255) + 64)
    value += sum(keyword)
    key[1] = (value >> 8) & 255
    value &= 15
    key[0], key[2], key[3] = value, 0x46, 0x88
    for i in range(4, len(key) - 1):
        value += ((keyword[i % len(keyword)] ^ value) + i) & 255
        key[i] = value & 255
    return key


def wag(filename, version, records):
    title = "体験版の例".encode("cp932")
    name_key = wag_key((filename if version == 0x200 else filename.lower()).encode("cp932"))
    count = len(records)
    position = 0x200 + sum(name_key)
    for char in name_key * 2:
        position ^= char
        position = (position >> 1) | ((position & 1) << 31)
    index_at = position % 0x401 + 0x4a
    index_key = bytes((count + (name_key[(i + 1) % len(name_key)] ^ (name_key[i % len(name_key)] + i))) & 255
                      for i in range(count * 4 - 1))
    head = bytearray(max(index_at + count * 4, 0x490))
    stamp = b"WAG@" if version == 0x200 else b"GAF4"
    head[:6 + len(title)] = stamp + pack("<H", version) + title
    pack_into("<I", head, 0x46, count)
    data_at = len(head)
    data_key = wag_key(title)[:-1]
    index = bytearray()
    for body in records:
        index.extend(pack("<I", data_at))
        head.extend(repeating_xor(body, data_key, data_at))
        data_at += len(body)
    head[index_at:index_at + len(index)] = repeating_xor(index, index_key, index_at)
    return head


def wag_v2(data, name=""):
    name = (name + "|").encode("cp932") if name else b""
    return pack("<II8x", len(data), len(name)) + data + name


def dset(*chunks):
    return b"DSET" + pack("<I2x", len(chunks)) + b"".join(tag + pack("<I2x", len(data)) + data for tag, data in chunks)


def bmp():
    pixels = bytes([0x14, 0x20, 0xc8, 0])
    return b"BM" + pack("<I4xI", 54 + len(pixels), 54) + pack("<IiiHHIIiiII", 40, 1, 1, 1, 24, 0, len(pixels), 0, 0, 0, 0) + pixels


def wav(data, rate):
    return (b"RIFF" + pack("<I", 36 + len(data)) + b"WAVEfmt " + pack("<IHHIIHH", 16, 1, 2, rate, rate * 4, 4, 16)
            + b"data" + pack("<I", len(data)) + data)


def koe_pcm(indices):
    def sample(i):
        if i in (0, 128, 255):
            return {0: -32768, 128: 0, 255: 32767}[i]
        magnitude = 2 * (i - 128) ** 2 - 1
        return -magnitude if i < 128 else magnitude

    return b"".join(pack("<h", sample(i)) * 2 for i in indices)


def koe_differential(codes):
    nibbles = []
    for code in codes:
        nibbles.extend([code] if code < 15 else [15, code & 15, code >> 4])
    if len(nibbles) % 2:
        nibbles.append(0)
    encoded = bytes(lo | (hi << 4) for lo, hi in zip(nibbles[::2], nibbles[1::2]))
    index = 0
    indices = []
    for code in codes:
        index = (index + (code // 2 + 1 if code & 1 else -(code // 2))) & 255
        indices.append(index)
    return encoded, koe_pcm(indices)


def koe(entries, rate):
    offset = 32 + 8 * len(entries)
    head = b"KOEPAC\0" + b"\0" * 9 + pack("<III4x", len(entries), offset, rate)
    table, body = bytearray(), bytearray()
    for id_, chunks in entries:
        table.extend(pack("<HHI", id_, len(chunks), offset + len(body)))
        body.extend(b"".join(pack("<H", len(chunk)) for chunk in chunks))
        body.extend(b"".join(chunks))
    return head + table + body


def rpm(entries, width, key, explicit):
    compress = explicit is None or explicit == 1
    header = pack("<I", len(entries)) + (b"" if explicit is None else pack("<I", explicit))
    offset = len(header) + (width + 12) * len(entries)
    table, body = bytearray(), bytearray()
    for name, data in entries:
        wire = lzs_literals(data)[8:] if compress else data
        table.extend(field(name, width) + pack("<III", len(data), len(wire), offset + len(body)))
        body.extend(wire)
    return header + bytes((b - key[i % len(key)]) & 255 for i, b in enumerate(table)) + body


def create(root, ffmpeg):
    root.mkdir(parents=True, exist_ok=True)
    media_folder = root / "生成媒体"
    media_folder.mkdir(exist_ok=True)
    ogg, videos = make_media(ffmpeg, media_folder)
    positive, negatives = [], []

    def emit(target, id_, tag, filename, data, *, entries=None, **metadata):
        base = "构造输入" if target is positive else "反例输入"
        source = Path(id_) / filename
        path = root / base / source
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        record = dict(id=id_, tag=tag, source=source.as_posix(), sourceSha256=checksum(data).lower(),
                      owner=OWNERS[tag], sample="构造文件", **metadata)
        if entries is not None:
            record["rows"] = [dict(name=name, sha256=checksum(entry)) for name, entry in entries]
        target.append(record)

    one = b"title=Xuse\r\nchapter=1\r\n"
    two = b"data from archive directories.\n"
    wire = kotori(ogg)
    emit(positive, "kotori", "KOTORI/Xuse", "voice.bin", wire, entries=[("voice#0000.ogg", ogg), ("voice#0001.ogg", ogg)],
         variant="原样 Ogg 与 KOTORi 掩码")
    cut = bytearray(wire)
    pack_into("<I", cut, 0x18 + 6, len(cut) + 2)
    emit(negatives, "kotori-range", "KOTORI/Xuse", "voice.bin", cut)

    named = "scene/序章.txt"
    wire = wag("Assets.wag", 0x200, [wag_v2(one, named), wag_v2(two)])
    emit(positive, "wag-v2", "WAG", "Assets.wag", wire, entries=[(named, one), ("Assets#0001", two)],
         variant="WAG@ 0x0200、保留大小写及可选名称")
    emit(negatives, "wag-renamed", "WAG", "Renamed.wag", wire)
    wire_name = "D:\\assets\\photo.bmp"
    picture = dset((b"PICT", b"\0" * 6 + bmp()), (b"FTAG", wire_name.encode("cp932") + b"\0\0"))
    fallback = dset((b"TEXT", two))
    wire = wag("Assets.4ag", 0x300, [picture, fallback])
    emit(positive, "wag-v3", "WAG", "Assets.4ag", wire, entries=[("assets/photo.bmp", bmp()), ("assets#0001", fallback)],
         variant="GAF4 0x0300、DSET 图片与名称，未知块保留封装")
    emit(negatives, "wag-v3-truncated", "WAG", "Assets.4ag", wire[:-16])

    direct = bytes(range(256)) * 4
    differential, differential_pcm = koe_differential([92, 25, 3, 0] + [0] * 1020)
    wire = koe([(12, [direct, b"", differential]), (321, [direct[::-1]])], 0)
    emit(positive, "koe-default", "KOE", "voice.koe", wire,
         entries=[("voice#0012.wav", wav(koe_pcm(direct) + bytes(4096) + differential_pcm, 22050)),
                  ("voice#0321.wav", wav(koe_pcm(direct[::-1]), 22050))], variant="默认 22050 Hz、静音、两个扩展差分半字节")
    wire = koe([(9, [direct, b""])], 16000)
    trailing_silence = wav(koe_pcm(direct) + bytes(4096), 16000)[:-4096]
    emit(positive, "koe-16khz", "KOE", "voice.koe", wire, entries=[("voice#0009.wav", trailing_silence)],
         variant="显式 16000 Hz，保留原版末尾静音的 WAV 长度")
    emit(negatives, "koe-truncated", "KOE", "voice.koe", wire[:-11])

    for width, key, flag in [(32, b"mOrE", None), (24, b"F0ox", 0), (16, b"Free", 1)]:
        entries = [("a.txt", one), ("設定.bin", two)]
        wire = rpm(entries, width, key, flag)
        emit(positive, f"rpm-{width}", "ARC/RPM", "data.arc", wire, entries=entries,
             variant=f"名称宽 {width}，目录起点 {4 if flag is None else 8}，{'原样' if flag == 0 else 'LZSS'}")
    emit(negatives, "rpm-invalid-range", "ARC/RPM", "data.arc", wire[:-1])

    for extension, video in videos.items():
        emit(positive, "leaf-" + extension[1:], "VIDEO/LEAF", "clip.video", video, entries=[("clip" + extension, video)],
             variant=extension, video=True)
    bad_asf = bytes([0x30, 0x26, 0xb2, 0x75]) + bytes(24)
    emit(negatives, "leaf-asf-invalid", "VIDEO/LEAF", "clip.video", bad_asf)
    emit(negatives, "leaf-avi-loose", "VIDEO/LEAF", "clip.avi", videos[".avi"])
    emit(negatives, "broccoli-program-stream", "VIDEO/LEAF", "clip.bin", videos[".mpg"],
         wantOwner="ArcLegacy|GameRes.Formats.Broccoli.MpegVideoOpener")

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
            assert checksum(organized.read_bytes()) == (asset.get("videoSha256") or asset.get("previewSha256") or asset["sha256"]), (case["id"], organized, asset)
            if case.get("video"):
                assert asset["kind"] == "video" and asset.get("videoSha256") and organized.suffix == ".mp4", (case["id"], asset)
        return dict(**case, entries=len(assets),
                    implementation="XuseKoeRpmAndLeafArchives.cs", scope=SCOPES[case["tag"]], referenceMode=reference["referenceMode"],
                    reference="GARbro 逐项名称和内容字节一致")

    def rejected(case):
        accepted = scan(case, "反例输入")
        assert case["owner"] not in accepted, (case["id"], accepted)
        if case.get("wantOwner"):
            assert accepted == {case["wantOwner"]}, (case["id"], accepted)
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
        raise SystemExit("Usage: create ROOT FFMPEG | red ROOT RESULT COMMAND | verify ROOT RESULT COMMAND")
