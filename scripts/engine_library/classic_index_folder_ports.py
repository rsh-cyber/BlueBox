"""Generate and verify six older archive layouts and their companion inputs."""

from io import BytesIO
from pathlib import Path
from struct import pack, pack_into
import sys

from PIL import Image

from console_archive_folder_ports import checksum, dump, run_cases


OWNERS = {
    "DAT/PENGUIN": "ArcLegacy|GameRes.Formats.PenguinWorks.DatOpener",
    "KBM": "ArcLegacy|GameRes.Formats.Ruri.KbmOpener",
    "PAK/DATATOP": "ArcFormats|GameRes.Formats.Moonstone.MtsPakOpener",
    "ARC": "ArcFormats|GameRes.Formats.Edoire.ArcOpener",
    "DAT/DUKE": "ArcLegacy|GameRes.Formats.Duke.DatOpener",
    "DAT/FOG": "ArcFormats|GameRes.Formats.Fog.DatOpener",
}
SCOPES = {
    "DAT/PENGUIN": "固定目录、数据区相对偏移及日文条目名称。",
    "KBM": "按目录导出单幅及多幅 BMP，保留序号和位图条目字节。",
    "PAK/DATATOP": "DATA$TOP 固定目录、子目录名称及相对载荷偏移。",
    "ARC": "Edoire 尾部目录、64 位偏移与 UTF-8 路径。",
    "DAT/DUKE": "还原计数、名称和文件名前缀变换，保留加密区后的尾部。",
    "DAT/FOG": "反转索引和数据，支持同目录单卷及按编号组合的多卷。",
}


def name(value, length):
    result = value.encode("cp932")
    assert len(result) < length
    return result.ljust(length, b"\0")


def relative_index(rows, moonstone=False):
    if not moonstone:
        header = bytearray(pack("<I", len(rows)))
        for label, data in rows:
            header += name(label, 16) + pack("<II", len(data), 0)
        width, first, offset_field = 24, 4, 20
    else:
        header = bytearray(64)
        header[:8] = b"DATA$TOP"
        pack_into("<I", header, 56, len(rows) + 1)
        for label, data in rows:
            header += name(label, 48) + pack("<IIII", 0, 0, len(data), 0)
        width, first, offset_field = 64, 64, 52
    at = 0
    for i, (_, data) in enumerate(rows):
        pack_into("<I", header, first + i * width + offset_field, at)
        at += len(data)
    return header + b"".join(data for _, data in rows)


def edoire(rows):
    body = bytearray(b"@ARCH000")
    directory = bytearray(pack("<I", len(rows)))
    for folder, leaf, data in rows:
        encoded, path = leaf.encode(), folder.encode()
        directory += bytes([len(encoded)]) + encoded + pack("<QQB", len(body), len(data), 0)
        directory += bytes([len(path)]) + path
        body += data
    return body + directory + pack("<Q", len(body))


def duke(rows):
    key = 0xFA261EFB
    out = bytearray(pack("<I", len(rows) ^ key))
    payload = bytearray()
    start = 4 + len(rows) * 40
    for label, data in rows:
        out += bytes(v ^ ((172 + i * 5) & 255) for i, v in enumerate(name(label, 32)))
        out += pack("<II", len(data) ^ key, start + len(payload))
        encoded_name = label.encode("cp932")
        transformed = bytearray(data)
        for pos in range(0, min(len(data), 0x2C00), len(encoded_name)):
            for i, octet in enumerate(encoded_name[:len(data) - pos]):
                transformed[pos + i] ^= (octet + pos + i) & 255
        payload += transformed
    return out + payload


def bitmap(color):
    buf = BytesIO()
    Image.new("RGB", (2, 2), color).save(buf, format="BMP")
    return buf.getvalue()


def kbm(items):
    head = bytearray(max(256, 32 + len(items) * 16))
    head[:4] = b"KBM" + bytes([len(items)])
    data = bytearray()
    for i, item in enumerate(items):
        pack_into("<II", head, 32 + i * 16, len(head) + len(data), len(item))
        data += item
    return head + data


def reverse(data):
    return bytes(v ^ 255 for v in data)


def fog_index(items, multipart=False):
    out = bytearray()
    for label, part, offset, data in items:
        wire = label.encode("cp932") + b"\0"
        out += pack(">I", len(wire)) + wire
        if multipart:
            out += pack(">I", part)
        out += pack(">IIII", 0, offset, 0, len(data))
    return reverse(out)


def create(root):
    positives, negatives = [], []

    def emit(tag, folder, leaf, data, entries, variant, companions=None, negative=False):
        target = (root / ("反例输入" if negative else "构造输入") / folder)
        target.mkdir(parents=True, exist_ok=True)
        (target / leaf).write_bytes(data)
        for label, body in (companions or {}).items():
            (target / label).write_bytes(body)
        identifier = ("reject-" if negative else "") + folder
        record = dict(id=identifier, owner=OWNERS[tag], tag=tag, source=f"{folder}/{leaf}")
        if negative:
            negatives.append(dict(**record, expectedOwner=None, healthy=None))
        else:
            positives.append(dict(**record, sourceSha256=checksum(data).lower(), sample="构造文件",
                                  variant=variant, referenceWorkingDirectory=tag == "DAT/FOG",
                                  rows=[dict(name=label, sha256=checksum(body)) for label, body in entries]))

    a = b"first page\r\nText from extraction.\r\n"
    b = b"second page\r\nTwo known text records.\r\n"
    items = [("文章.txt", a), ("notes.txt", b)]
    emit("DAT/PENGUIN", "penguin", "story.dat", relative_index(items), items, "相对偏移与 CP932")

    atlas = [bitmap((20, 80, 200)), bitmap((100, 180, 30))]
    for count in (1, 2):
        emit("KBM", f"ruri{count}", "frames.kbm", kbm(atlas[:count]),
             [(f"frames#{i:03}.bmp", data) for i, data in enumerate(atlas[:count])],
             f"{count} 幅位图与编号")

    path_items = [("scene/文章.txt", a), ("other/notes.txt", b)]
    emit("PAK/DATATOP", "moonstone", "story.pak", relative_index(path_items, True), path_items,
         "子目录与数据区偏移")
    edo = edoire([("/剧情", "章.txt", a), ("", "note.txt", b)])
    emit("ARC", "ed oire", "story.arc", edo, [("剧情/章.txt", a), ("note.txt", b)], "UTF-8 尾部目录")
    duke_items = [("章.txt", a), ("beyond.txt", b * 330)]
    emit("DAT/DUKE", "duke", "story.dat", duke(duke_items), duke_items, "编码头及超过前缀的条目")

    emit("DAT/FOG", "fog", "story.dat", reverse(a + b), items, "单卷旁件",
         {"storyFile.dat": fog_index([(items[0][0], 0, 0, a), (items[1][0], 0, len(a), b)])})
    emit("DAT/FOG", "fogparts", "story_00.dat", reverse(a), items, "索引引用两个卷",
         {"story_01.dat": reverse(b), "storyFile.dat": fog_index(
             [(items[0][0], 0, 0, a), (items[1][0], 1, 0, b)], True)})

    emit("DAT/PENGUIN", "penguin", "bad.dat", relative_index(items)[:-1], [], "", negative=True)
    emit("KBM", "ruri", "bad.kbm", kbm(atlas)[:-1], [], "", negative=True)
    emit("PAK/DATATOP", "moonstone", "bad.pak", relative_index(path_items, True)[:-1], [], "", negative=True)
    emit("ARC", "ed oire", "bad.arc", edo[:-1], [], "", negative=True)
    emit("DAT/DUKE", "duke", "bad.dat", duke(duke_items)[:-1], [], "", negative=True)
    emit("DAT/FOG", "fog", "story_00.dat", reverse(a), [], "",
         {"storyFile.dat": fog_index([(items[1][0], 1, 0, b)], True)}, negative=True)
    dump(root / "构造样本期望.json", positives)
    dump(root / "反例样本期望.json", negatives)


if __name__ == "__main__":
    mode, path, *args = sys.argv[1:]
    source = Path(path)
    if mode == "create":
        create(source)
    else:
        output, *command = args
        run_cases(source, Path(output), command, mode, SCOPES, "ClassicDirectoryArchives.cs")
