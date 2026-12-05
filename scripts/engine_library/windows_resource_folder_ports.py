"""Verify data resources in Win32 PE and Win16 NE game executables."""

from io import BytesIO
from pathlib import Path
from struct import pack, pack_into
import subprocess
import sys

from PIL import Image

from console_archive_folder_ports import checksum, dump, run_cases

OWNERS = {
    "EXE": "ArcExtra|GameRes.Formats.Microsoft.ExeOpener",
    "EXE/NE": "ArcExtra|GameRes.Formats.Microsoft.NeExeOpener",
}
SCOPES = {
    "EXE": "PE 的命名资源、位图和 RCDATA，保留原件字节并生成位图预览。",
    "EXE/NE": "NE 的资源目录、对齐位移、数值标识及原始成员。",
}


def res_item(item_type, item_name, body, language=0x0409):
    def identifier(value):
        return pack("<HH", 0xFFFF, value) if isinstance(value, int) else (value + "\0").encode("utf-16-le")

    fields = identifier(item_type) + identifier(item_name)
    fields += bytes(-len(fields) % 4) + pack("<IHHII", 0, 0x1030, language, 0, 0)
    return pack("<II", len(body), 8 + len(fields)) + fields + body + bytes(-len(body) % 4)


def make_pe(temporary, source, resources, csc):
    temporary.mkdir(parents=True, exist_ok=True)
    program = temporary / "ResourceCarrier.cs"
    program.write_text("internal static class ResourceCarrier { public static void Main() {} }\n", encoding="utf-8")
    res = temporary / "ResourceCarrier.res"
    res.write_bytes(res_item(0, 0, b"", 0) + b"".join(res_item(*item) for item in resources))
    build = subprocess.run([csc, "/nologo", "/target:winexe", f"/out:{source}", f"/win32res:{res}", program],
                           capture_output=True, text=True)
    assert build.returncode == 0, build.stdout + build.stderr
    return source.read_bytes()


def make_ne(entries):
    header = bytearray(512)
    header[:2] = b"MZ"
    pack_into("<I", header, 0x3C, 0x40)
    header[0x40:0x42] = b"NE"
    pack_into("<H", header, 0x64, 0x40)
    table_at = 0x80
    data = bytearray(pack("<H", 4))
    payload = bytearray()
    for group, identifier, content in entries:
        padded = content + bytes(-len(content) % 16)
        data += pack("<HHI", 0x8000 | group, 1, 0)
        data += pack("<6H", (len(header) + len(payload)) // 16, len(padded) // 16, 0, 0x8000 | identifier, 0, 0)
        payload += padded
    data += b"\0\0"
    header[table_at:table_at + len(data)] = data
    pack_into("<H", header, 0x66, 0x40 + len(data))
    return header + payload


def picture(extension):
    image = Image.new("RGB", (3, 2))
    image.putdata([(41, 23, 61), (1, 213, 54), (117, 80, 33), (71, 99, 8), (30, 80, 13), (113, 5, 200)])
    encoded = BytesIO()
    image.save(encoded, format=extension)
    return encoded.getvalue(), checksum(image.convert("RGBA").tobytes("raw", "BGRA")).lower()


def create(root, csc):
    positives, negatives = [], []

    def add(tag, key, data, entries, variant, bad=False):
        case = dict(id=key, tag=tag, owner=OWNERS[tag], source=key + "/game.exe")
        path = root / ("反例输入" if bad else "构造输入") / case["source"]
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        if bad:
            negatives.append(dict(**case, expectedOwner=None, healthy=None))
        else:
            positives.append(dict(**case, sourceSha256=checksum(data).lower(), sample="构造文件", variant=variant, rows=entries))

    target = (root / "构造输入" / "pe" / "game.exe").resolve()
    target.parent.mkdir(parents=True, exist_ok=True)
    png, _ = picture("PNG")
    bitmap, pixels = picture("BMP")
    data = b"known RCData game asset\r\n"
    wire = make_pe(root / "构造工具", target, (("PNG", "TITLE", png), (2, 5, bitmap[14:]), (10, 16, data)), csc)
    add("EXE", "pe", wire, [
        dict(name="PNG/TITLE.PNG", sha256=checksum(png)),
        dict(name="RT_BITMAP/00005.BMP", sha256=checksum(bitmap[14:]), expectedRefPixels=pixels),
        dict(name="RT_RCDATA/00016.BIN", sha256=checksum(data)),
    ], "命名 PNG、DIB 像素预览和数字类型的原始数据")
    add("EXE", "pe-truncated", wire[:512], [], "", bad=True)

    ne = [(10, 421, b"entry one, aligned NE runtime."), (77, 9, b"other Win16 resource class")]
    wire = make_ne(ne)
    add("EXE/NE", "ne", wire, [
        dict(name=name, sha256=checksum(raw + bytes(-len(raw) % 16)))
        for name, (_, _, raw) in zip(("RT_DATA/00421", "#77/00009"), ne)
    ], "NE 偏移单位和两种资源类型")
    add("EXE/NE", "ne-truncated", wire[:-1], [], "", bad=True)

    dump(root / "构造样本期望.json", positives)
    dump(root / "反例样本期望.json", negatives)


if __name__ == "__main__":
    mode, root, *args = sys.argv[1:]
    path = Path(root).resolve()
    if mode == "create":
        create(path, args[0])
    else:
        output, *command = args
        run_cases(path, Path(output), command, mode, SCOPES, "WindowsResourceArchives.cs")
