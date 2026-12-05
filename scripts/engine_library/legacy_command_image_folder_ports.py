"""Check NSystem, Aoi and SLG picture readers from ordinary folder selection."""

import hashlib
import io
from pathlib import Path
import struct
import sys
from zipfile import ZipFile

from PIL import Image

from picture_folder_ports import verify
from verify_audio_folder_ports import dump, lines, read, run


OWNERS = {
    "MGD/NSystem": "ArcFormats|GameRes.Formats.NSystem.MgdFormat",
    "AGF/AOI": "ArcFormats|GameRes.Formats.Aoi.AgfFormat",
    "ALB": "ArcFormats|GameRes.Formats.Slg.AlbFormat",
}
SCOPES = {
    "MGD/NSystem": "原始 BGRA、独立透明度和颜色指令，以及内嵌 PNG 三种模式。核对短透明度平面和缺省颜色。",
    "AGF/AOI": "版本 1 与版本 2 的独立图像，验证五种像素指令。依赖底图的图像待核。",
    "ALB": "普通与游程字典、多个 PH 数据块，内嵌 PNG、JPEG 与 32 位 BGRA DDS。",
}
REJECTED = {
    "broken.mgd": "MGD/NSystem",
    "missing-base.agf": "AGF/AOI",
    "short.agf": "AGF/AOI",
    "cycle.alb": "ALB",
    "broken.alb": "ALB",
}


def bmp_order(pixel):
    r, g, b, *alpha = pixel
    return bytes((b, g, r, *alpha))


def image_bytes(image, kind):
    buffer = io.BytesIO()
    image.save(buffer, kind)
    return buffer.getvalue()


def make_image(width, height, pixels):
    image = Image.new("RGBA", (width, height))
    image.putdata(pixels)
    return image


def mgd(width, height, mode, body):
    header = bytearray(28)
    header[:4] = b"MGD "
    struct.pack_into("<H", header, 4, len(header))
    struct.pack_into("<HHI", header, 12, width, height, 4 * width * height)
    struct.pack_into("<I", header, 24, mode)
    return bytes(header) + struct.pack("<I", len(body)) + body


def agf(width, height, version, body, with_base=False):
    header = bytearray(128)
    header[:4] = b"AGF\0"
    struct.pack_into("<I", header, 4, version)
    struct.pack_into("<I", header, 12 if version == 1 else 16, len(header))
    struct.pack_into("<II", header, 28, width, height)
    if with_base:
        struct.pack_into("<I", header, 0x54, 0x10)
        struct.pack_into("<I", header, 0x6C, len(body))
        body += "base.agf\0".encode("utf-16-le")
    return bytes(header) + body


def alb_block(data, packed):
    # Replace two bytes with a code that is absent from this payload.
    spare = next(code for code in range(255) if code not in data)
    assert not packed or data[0] != 255
    pair = data[:2]
    if packed:
        table = bytearray()
        if spare:
            table += bytes((255, spare))
        table += pair + bytes((255, 255 - spare))
    else:
        table = bytearray(value for code in range(256) for value in (code, 0))
        table[2 * spare:2 * spare + 2] = pair
    encoded = bytes([spare]) + data[2:]
    return b"PH" + struct.pack("<HHBB", len(table), len(encoded), packed, 255) + table + encoded


def alb(data, *blocks):
    return b"ALB1" + bytes(4) + struct.pack("<I", len(data)) + bytes(4) + b"".join(blocks)


def dds(image):
    width, height = image.size
    fields = (124, 0x100F, height, width, width * 4, 0, 0, *([0] * 11),
              32, 0x41, 0, 32, 0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000,
              0x1000, 0, 0, 0, 0)
    return b"DDS " + struct.pack("<31I", *fields) + image.tobytes("raw", "BGRA")


def create(root):
    (root / "凭据").mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, label, name, payload, expected, kind="PNG"):
        key = f"picture{len(cases):02}"
        selected = f"文件夹/{key}"
        source = f"{selected}/{name}"
        canonical = f"凭据/{key}.{kind.lower()}"
        (root / selected).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(payload)
        (root / canonical).write_bytes(expected)
        with Image.open(io.BytesIO(expected)) as image:
            width, height = image.size
            rgba = hashlib.sha256(image.convert("RGBA").tobytes()).hexdigest()
        cases.append(dict(id=key, owner=OWNERS[tag], tag=tag, variant=label, selected=selected,
                          source=source, canonical=canonical, width=width, height=height,
                          canonicalOwner="GameRes|GameRes." + {"PNG": "Png", "JPEG": "Jpeg"}[kind] + "Format",
                          sourceSha256=hashlib.sha256(payload).hexdigest(), expectedPixels=rgba,
                          sample="构造文件", entries=1))

    pixels = [(50, 30, 20, 255), (60, 25, 9, 255), (60, 25, 9, 255),
              (60, 25, 9, 57), (62, 28, 13, 128), (61, 26, 10, 255)]
    rgba = make_image(3, 2, pixels)
    expected = image_bytes(rgba, "PNG")
    opaque = image_bytes(rgba.convert("RGB"), "PNG")
    raw = b"".join(map(bmp_order, pixels))
    no_alpha = b"".join(bmp_order(pixel[:3]) + b"\0" for pixel in pixels)
    color = (b"\x01" + bmp_order(pixels[0][:3]) + b"\x42" + bmp_order(pixels[1][:3]) +
             b"\x82" + struct.pack("<HH", 0x8000 | 2 << 10 | 3 << 5 | 4,
                                   0x4000 | 1 << 10 | 0x0200 | 2 << 5 | 0x10 | 3))
    alpha = struct.pack("<HBH", 0x8002, 255, 3) + bytes((57, 128, 255))

    def mgd_planes(alpha_bytes, colors=color):
        return struct.pack("<I", len(alpha_bytes)) + alpha_bytes + struct.pack("<I", len(colors)) + colors

    for label, mode, body, output in [
        ("原始 BGRA", 0, raw, expected), ("全零透明度按不透明图像读取", 0, no_alpha, opaque),
        ("平面颜色、游程和带符号差分", 1, mgd_planes(alpha), expected),
        ("无透明度平面", 1, mgd_planes(b""), opaque), ("内嵌 PNG", 2, expected, expected),
    ]:
        emit("MGD/NSystem", label, "picture.mgd", mgd(3, 2, mode, body), output)

    def operation(kind, count, payload=b""):
        return struct.pack("<I", count << 8 | kind) + payload

    a, b, c, d, e = pixels[:2] + [(29, 68, 223, 179), (197, 31, 17, 239), (37, 66, 88, 9)]
    zeros = (0, 0, 0, 0)
    ops = (operation(1, 0) + operation(5, 0) +
           operation(1, 2, bmp_order(a) + bmp_order(b)) + operation(2, 2, bmp_order(c)) +
           operation(3, 0x202, bmp_order(d) + bmp_order(e)) + operation(4, 0x2002) +
           operation(5, 0x200, b"\x7f" * 8))
    frames = image_bytes(make_image(6, 2, [a, b, c, c, d, e, d, e, d, e, zeros, zeros]), "PNG")
    emit("AGF/AOI", "版本 1，五种像素指令", "picture.agf", agf(6, 2, 1, ops), frames)
    emit("AGF/AOI", "版本 2，独立图像", "picture.agf", agf(6, 2, 2, ops), frames)

    emit("ALB", "普通字典及 PNG", "picture.alb", alb(expected, alb_block(expected, False)), expected)
    jpeg = image_bytes(rgba.convert("RGB"), "JPEG")
    split = len(jpeg) // 2
    # The JPEG starts with 0xFF, which is legal in an unpacked dictionary.
    emit("ALB", "多块和 JPEG", "picture.alb",
         alb(jpeg, alb_block(jpeg[:split], False), alb_block(jpeg[split:], False)), jpeg, "JPEG")
    texture = dds(rgba)
    emit("ALB", "游程字典及 BGRA DDS", "picture.alb", alb(texture, alb_block(texture, True)), expected)

    partial_alpha = bytes((255, 48, 199, 0, 0, 0))
    partial_image = make_image(3, 2, [pixel[:3] + (alpha,) for pixel, alpha in zip(pixels, partial_alpha)])
    emit("MGD/NSystem", "短透明度平面", "picture.mgd",
         mgd(3, 2, 1, mgd_planes(struct.pack("<H", 3) + partial_alpha[:3])), image_bytes(partial_image, "PNG"))
    sparse = make_image(3, 2, [pixels[0]] + [(0, 0, 0, 255)] * 5)
    emit("MGD/NSystem", "零长度指令及缺省黑色像素", "picture.mgd",
         mgd(3, 2, 1, mgd_planes(b"", b"\x00\x01" + bmp_order(pixels[0][:3]))), image_bytes(sparse, "PNG"))

    invalid = root / "反例"
    invalid.mkdir(exist_ok=True)
    (invalid / "broken.mgd").write_bytes(mgd(3, 2, 1, mgd_planes(alpha)[:-3]))
    (invalid / "missing-base.agf").write_bytes(agf(6, 2, 2, ops, with_base=True))
    (invalid / "short.agf").write_bytes(agf(3, 2, 2, operation(1, 6, raw[:-4])))
    cyclic = bytearray(alb_block(expected, False))
    code = cyclic[-(len(expected)-1)]
    cyclic[8 + 2*code:10 + 2*code] = bytes((1, code))
    (invalid / "cycle.alb").write_bytes(alb(expected, cyclic))
    (invalid / "broken.alb").write_bytes(alb(expected, alb_block(expected, False))[:-4])
    companions = root / "有效与待核"
    companions.mkdir(exist_ok=True)
    (companions / "valid.mgd").write_bytes((root / cases[0]["source"]).read_bytes())
    for name in REJECTED:
        (companions / name).write_bytes((invalid / name).read_bytes())

    mixed = root / "混合封包"
    mixed.mkdir(exist_ok=True)
    with ZipFile(mixed / "pictures.zip", "w") as archive:
        for case in cases:
            archive.write(root / case["source"], f"{case['id']}/{Path(case['source']).name}")
    dump(root / "图片样本.json", cases)


def verify_rejections(root, output, command):
    trials = read(output / "反例.json")["readerTrials"]
    for name, tag in REJECTED.items():
        assert any(Path(trial["source"]).name == name and trial["reader"] == OWNERS[tag] and
                   trial["reason"] == "directory-invalid" for trial in trials), (name, trials)
    mixed = output / "有效与待核"
    run(*command, "--extract", root / "有效与待核", "--output", mixed, "--rules-only", "--no-compose")
    row, = lines(mixed / "整理结果" / "资源清单.jsonl")
    asset, = lines(mixed / "assets.jsonl")
    assert row["category"] == "其他图像" and asset["payloadReader"] == OWNERS["MGD/NSystem"]
    assert Path(asset["originalName"]).name == "valid.mgd"


if __name__ == "__main__":
    mode, root, *args = sys.argv[1:]
    root = Path(root)
    if mode == "create":
        create(root)
    else:
        output, *command = args
        output = Path(output)
        verify(root, output, command)
        verify_rejections(root, output, command)
        report = output / "图片验收明细.json"
        rows = read(report)
        for row in rows:
            row.update(implementation="LegacyCommandImages.cs", scope=SCOPES[row["tag"]])
        dump(report, rows)
