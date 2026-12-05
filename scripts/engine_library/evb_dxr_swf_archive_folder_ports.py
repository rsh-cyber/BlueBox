"""Compare inert EVB, Director and SWF archive fixtures with GARbro."""

from concurrent.futures import ThreadPoolExecutor
from io import BytesIO
from pathlib import Path
from struct import pack, pack_into
from zlib import compress
import os
import subprocess
import sys

from console_archive_folder_ports import checksum, dump, lines, read, run


OWNERS = {
    "EVB": "ArcFormats|GameRes.Formats.Enigma.EvbPackOpener",
    "DXR": "ArcFormats|GameRes.Formats.Macromedia.DxrOpener",
    "SWF": "ArcFormats|GameRes.Formats.Macromedia.SwfOpener",
}
SCOPES = {
    "EVB": "直接容器及 PE .enigma1、分层目录、普通与多块 aPLib 条目。",
    "DXR": "XFIR/RIFX 的普通 mmap、PE 覆盖区、STXT 文本及保留 File 块头。",
    "SWF": "FWS/CWS、原样动作记录、JPEG、无损 ARGB 图像、独立与嵌套 MP3 流。",
}


def aplib_example(first, second):
    output = bytearray([first])
    position, bit = 0, 0

    def flags(bits):
        nonlocal position, bit
        for digit in bits:
            if bit == 0:
                position = len(output)
                output.append(0)
            output[position] |= (digit == "1") << (7 - bit)
            bit = (bit + 1) % 8

    flags("0")
    output.append(second)
    flags("110")
    output.append(5)
    flags("1110000")
    flags("110")
    output.append(0)
    return output, bytes([first, second, first, second, first, 0])


def evb_member(name, wire, plain):
    detail = bytearray(53)
    pack_into("<I", detail, 2, len(plain))
    pack_into("<I", detail, 49, len(wire))
    return bytes(16) + name.encode("utf-16le") + b"\0\0\x02" + detail


def evb_folder(name, children):
    return (pack("<12xI", len(children)) + name.encode("utf-16le") + b"\0\0\x03" + bytes(25) + b"".join(children))


def evb(two):
    first, plain1 = aplib_example(ord("A"), ord("B"))
    second, plain2 = aplib_example(ord("C"), ord("D"))
    packed = pack("<II", 32, 0) + pack("<I8xI8x", len(first), len(second)) + first + second
    second_name = "repeated.bin"
    folder = evb_folder("资料", [evb_member("entry.txt", two, two), evb_member(second_name, packed, plain1 + plain2)])
    header = bytearray(b"EVB\0" + bytes(75))
    directory = folder + bytes(4)
    pack_into("<I", header, 0x40, len(header) + len(directory) - 68)
    header[0x4c:0x4f] = b"\x01\0\0"
    return header + directory + two + packed, [("资料/entry.txt", two), ("资料/" + second_name, plain1 + plain2)]


def pe_layout(section_name, section_data, overlay=b""):
    # A non-executable image header with no entry point and a data-only section.
    header = bytearray(512)
    header[:2] = b"MZ"
    pack_into("<I", header, 0x3c, 0x80)
    header[0x80:0x84] = b"PE\0\0"
    pack_into("<HHIIIHH", header, 0x84, 0x14c, 1, 0, 0, 0, 224, 0x0102)
    optional = 0x98
    pack_into("<H", header, optional, 0x10b)
    stored = (len(section_data) + 511) & ~511
    pack_into("<I", header, optional + 8, stored)
    pack_into("<I", header, optional + 28, 0x400000)
    pack_into("<II", header, optional + 32, 0x1000, 0x200)
    pack_into("<II", header, optional + 56, 0x2000, 0x200)
    pack_into("<H", header, optional + 68, 2)
    pack_into("<I", header, optional + 92, 16)
    pack_into("<8sIIIIIIHHI", header, optional + 224, section_name, len(section_data), 0x1000, stored, len(header),
              0, 0, 0, 0, 0x40000040)
    return header + section_data.ljust(stored, b"\0") + overlay


def director(entries, little, base=0):
    endian = "<" if little else ">"

    def four(tag):
        return tag[::-1] if little else tag

    def section(tag, payload):
        return four(tag) + pack(endian + "I", len(payload)) + payload

    config = bytearray(0x48)
    pack_into(">H", config, 0x24, 1100)
    all_entries = [(b"KEY*", pack(endian + "HHII", 12, 0, 0, 0), None),
                   (b"VWCF", config, None), (b"CAS*", bytes(4), None), *entries]
    offset_to_map = 36
    map_bytes = 24 + 20 * len(all_entries)
    offset_to_body = offset_to_map + 8 + map_bytes
    index = bytearray(pack(endian + "HHIIIIi", 24, 20, len(all_entries), len(all_entries), 0, 0, -1))
    payload, expected = bytearray(), []
    for i, (tag, value, decoded) in enumerate(all_entries):
        data = section(tag, value)
        position = base + offset_to_body + len(payload)
        index.extend(four(tag) + pack(endian + "IIHIH", len(value), position, 0, 0, 0))
        payload.extend(data)
        if decoded is not None:
            expected.append((f"{i:06}.{tag.decode('ascii')}", data if tag == b"File" else decoded))
    imap = section(b"imap", pack(endian + "IIII", 1, base + offset_to_map, 0, 0))
    chunks = four(b"MV93") + imap + section(b"mmap", index) + payload
    return (b"XFIR" if little else b"RIFX") + pack(endian + "I", len(chunks)) + chunks, expected


def make_mp3(root, ffmpeg):
    filename = root / "reference-tone.mp3"
    subprocess.run([str(ffmpeg), "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
                    "sine=frequency=390:sample_rate=44100:duration=0.15", "-c:a", "libmp3lame", "-id3v2_version", "0",
                    "-write_xing", "0", "-f", "mp3", str(filename)], check=True, capture_output=True)
    return filename.read_bytes()


def swf_tag(tag, payload):
    if len(payload) < 63:
        return pack("<H", (tag << 6) | len(payload)) + payload
    return pack("<HI", (tag << 6) | 63, len(payload)) + payload


def swf(tags, packed):
    frame = b"\x08\0" + pack("<HH", 24 << 8, 1)
    body = frame + b"".join(tags) + swf_tag(0, b"")
    return (b"CWS\x08" if packed else b"FWS\x08") + pack("<I", len(body) + 8) + (compress(body) if packed else body)


def create(root, ffmpeg):
    root.mkdir(parents=True, exist_ok=True)
    positive, negatives = [], []

    def emit(target, id_, tag, filename, data, *, entries=None, **metadata):
        base = "构造输入" if target is positive else "反例输入"
        source = Path(id_) / filename
        file = root / base / source
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_bytes(data)
        case = dict(id=id_, tag=tag, owner=OWNERS[tag], source=source.as_posix(), sourceSha256=checksum(data).lower(),
                    sample="构造文件", **metadata)
        if entries is not None:
            case["rows"] = [dict(name=name, sha256=checksum(body)) for name, body in entries]
        target.append(case)

    one = b"archive=resource\r\nmode=read-only\r\n"
    two = b"A second archive member.\r\n"
    data, rows = evb(two)
    emit(positive, "evb-direct", "EVB", "packed.exe", data, entries=rows, variant="直接 EVB，文件夹及双 aPLib 块")
    emit(positive, "evb-pe", "EVB", "packed.exe", pe_layout(b".enigma1", data), entries=rows, variant="无入口点的 PE .enigma1 数据节")
    emit(negatives, "evb-truncated", "EVB", "packed.exe", data[:-2])
    emit(negatives, "evb-unrelated-pe", "EVB", "packed.exe", pe_layout(b".data", data))

    docs = [(b"STXT", pack(">II", 12, len(one)) + bytes(4) + one, one), (b"VWFI", two, two), (b"File", one, one)]
    for little, filename in ((False, "clip.dxr"), (True, "clip.dir")):
        contents, rows = director(docs, little)
        emit(positive, "dxr-little" if little else "dxr-big", "DXR", filename, contents, entries=rows,
             variant="XFIR 普通目录" if little else "RIFX 普通目录")
    contents, rows = director(docs, True, base=1024)
    emit(positive, "dxr-overlay", "DXR", "clip.exe", pe_layout(b".data", b"\0", contents), entries=rows,
         variant="无入口点的 PE 覆盖区")
    emit(negatives, "dxr-truncated", "DXR", "clip.dir", director(docs, True)[0][:-3])

    from PIL import Image

    with BytesIO() as buffer:
        Image.new("RGB", (4, 3), (200, 70, 40)).save(buffer, "JPEG")
        jpeg = buffer.getvalue()
    data = swf([swf_tag(6, pack("<H", 7) + jpeg), swf_tag(12, bytes(3))], False)
    emit(positive, "swf-fws", "SWF", "clip.swf", data, entries=[("clip#00007", jpeg), ("clip#00000", bytes(3))],
         variant="FWS JPEG 与惰性的终止动作槽")

    mp3 = make_mp3(root, ffmpeg)
    argb = b"\x80\x12\x34\x56\xff\x10\x80\x20"
    bitmap = pack("<HBHH", 32, 5, 2, 1) + compress(argb)
    voice = pack("<HBIH", 23, 0x2f, 4410, 0) + mp3
    head = b"\x03\x2f" + pack("<HH", 1152, 0)
    segments = [swf_tag(45, head), swf_tag(19, bytes(4) + mp3[:300]), swf_tag(19, bytes(4) + mp3[300:]), swf_tag(0, b"")]
    sprite = swf_tag(39, pack("<HH", 31, 1) + b"".join(segments))
    data = swf([swf_tag(36, bitmap), swf_tag(14, voice), sprite], True)
    emit(positive, "swf-cws", "SWF", "clip.swf", data, entries=[("clip#00032", bitmap), ("clip#00023", mp3), ("clip#12035", mp3)],
         variant="CWS 无损 ARGB、单个音频、精灵内双块 MP3")
    positive[-1]["rows"][0]["expectedRefPixels"] = checksum(b"\x56\x34\x12\x80\x20\x80\x10\xff").lower()
    emit(negatives, "swf-cws-truncated", "SWF", "clip.swf", data[:-10])
    dump(root / "构造样本期望.json", positive)
    dump(root / "反例样本期望.json", negatives)


def verify(root, result, command, red):
    from PIL import Image

    positives = read(root / "构造样本期望.json")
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
            missing = list(pool.map(lambda c: c["owner"] not in scan(c, "构造输入"), positives))
        assert all(missing), missing
        dump(result / "基线.json", [{"id": c["id"], "missing": miss} for c, miss in zip(positives, missing)])
        print(len(positives), "positive archives rejected by baseline")
        return

    native = {r["source"]: r for r in read(root / "原版构造样本.json")}

    def accepted(case):
        source = root / "构造输入" / case["source"]
        assert checksum(source.read_bytes()).lower() == case["sourceSha256"]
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
            if row.get("expectedRefPixels"):
                with Image.open(item["previewPath"]) as preview:
                    pixels = checksum(preview.convert("RGBA").tobytes("raw", "BGRA")).lower()
                assert pixels == reference["pixels"] == row["expectedRefPixels"], (case["id"], item)
        return dict(**case, entries=len(assets), scope=SCOPES[case["tag"]], implementation="EvbArchive.cs、MacromediaArchives.cs",
                    referenceMode=oracle["referenceMode"], reference="GARbro 逐项名称和内容字节一致")

    def rejected(case):
        owners = scan(case, "反例输入")
        assert case["owner"] not in owners, (case["id"], owners)
        return dict(**case, accepted=sorted(owners))

    with ThreadPoolExecutor(max_workers=3) as pool:
        passed = list(pool.map(accepted, positives))
        control = list(pool.map(rejected, negatives))
    dump(result / "封包验收明细.json", [{**row, "source": "构造输入/" + row["source"]} for row in passed])
    dump(result / "窗口输入.json", [dict(key=row["id"], reader=row["owner"],
        folder=str((root / "构造输入" / row["source"]).parent.resolve()), reference=str((result / row["id"]).resolve())) for row in passed])
    dump(result / "反例核验.json", control)
    print(len({row["owner"] for row in passed}), "owners;", len(passed), "archives;",
          sum(row["entries"] for row in passed), "entries;", len(control), "negative cases")


if __name__ == "__main__":
    action, directory = sys.argv[1:3]
    if action == "create":
        create(Path(directory), Path(sys.argv[3]))
    elif action in {"red", "verify"}:
        verify(Path(directory), Path(sys.argv[3]), sys.argv[4:], action == "red")
    else:
        raise SystemExit("Usage: create ROOT FFMPEG | red ROOT RESULT COMMAND | verify ROOT RESULT COMMAND")
