"""Exercise Broccoli, CatSystem atlas and Yu-Ris tiled image containers."""

import hashlib
from io import BytesIO
import json
from pathlib import Path
import struct
import sys
from zipfile import ZIP_DEFLATED, ZipFile
import zlib

from PIL import Image

from legacy_command_image_folder_ports import image_bytes, make_image
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read

OWNERS = {
    "GRP/BROCCOLI": "ArcLegacy|GameRes.Formats.Broccoli.GrpFormat",
    "ATX": "ArcExtra|GameRes.Formats.CatSystem.AtxFormat",
    "YDG": "ArcFormats|GameRes.Formats.YuRis.YdgFormat",
}
SCOPES = {
    "GRP/BROCCOLI": "带前缀的 zlib 容器，固定尺寸 BGRX、显式宽高及灰度蒙版。",
    "ATX": "ZIP 中 atlas.json 的第一幅图，使用 PNG/JPEG 图集裁切与坐标覆盖。",
    "YDG": "YU-RIS 分片画布，QOI 和 WebP 分片、横向偏移及透明背景。",
}


def atlas(canvas, first, media):
    result = BytesIO()
    with ZipFile(result, "w", compression=ZIP_DEFLATED) as archive:
        metadata = dict(Canvas=dict(Width=canvas[0], Height=canvas[1]), Block=[dict(Mesh=first)])
        archive.writestr("atlas.json", json.dumps(metadata))
        for name, data in media.items():
            archive.writestr(name, data)
    return result.getvalue()


def mesh(tex, x=0, y=0, dst_x=0, dst_y=0, w=1, h=1):
    return dict(texNo=tex, viewX=x, viewY=y, srcOffsetX=dst_x, srcOffsetY=dst_y, width=w, height=h)


def qoi(w, h, commands):
    return b"qoif" + struct.pack(">IIBB", w, h, 4, 0) + commands + b"\0\0\0\0\0\0\0\1"


def yr_image(w, h, slices):
    header = bytearray(48)
    header[:10] = b"YDG\0YU-RIS"
    struct.pack_into("<I", header, 16, len(header))
    struct.pack_into("<HH", header, 32, w, h)
    result = header + struct.pack("<I", len(slices))
    start = len(result) + 16 * len(slices)
    for x, h, payload in slices:
        result += struct.pack("<IIHHI", start, len(payload), x, h, 0)
        start += len(payload)
    return result + b"".join(payload for _, _, payload in slices)


def create(root):
    (root / "凭据").mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, filename, variant, source_data, image):
        key = f"texture{len(cases):02}"
        selected, canonical = f"文件夹/{key}", f"凭据/{key}.png"
        source = f"{selected}/{filename}"
        (root / selected).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(source_data)
        image = image.convert("RGBA")
        (root / canonical).write_bytes(image_bytes(image, "PNG"))
        row = dict(id=key, owner=OWNERS[tag], tag=tag, selected=selected, source=source, canonical=canonical,
                   canonicalOwner="GameRes|GameRes.PngFormat", width=image.width, height=image.height, variant=variant,
                   sample="构造文件", entries=1, expectedPixels=hashlib.sha256(image.tobytes()).hexdigest(),
                   sourceSha256=hashlib.sha256(source_data).hexdigest())
        if filename.endswith("_m.grp"):
            row["expectedCategory"] = "蒙版"
        cases.append(row)

    a, b, c, d = (31, 63, 135, 255), (20, 240, 9, 255), (201, 109, 48, 75), (19, 15, 14, 255)
    opaque = [(r, g, b, 255) for r, g, b, _ in (a, b, c, d)]
    explicit = struct.pack("<HH", 2, 2) + bytes(v for r, g, b, _ in opaque for v in (b, g, r, 71))
    emit("GRP/BROCCOLI", "picture.grp", "显式尺寸及非零压缩起点",
         b"DECORATIVE\0" + zlib.compress(explicit), make_image(2, 2, opaque))
    emit("GRP/BROCCOLI", "portrait.grp", "根据数据长度识别固定尺寸",
         zlib.compress(bytes([18, 40, 17, 75]) * (200 * 120)), Image.new("RGBA", (200, 120), (17, 40, 18, 255)))
    grey = bytes(i % 256 for i in range(640 * 480))
    emit("GRP/BROCCOLI", "shadow_m.grp", "灰度蒙版",
         b"\0\0\0\0" + zlib.compress(grey), Image.frombytes("L", (640, 480), grey))

    png = make_image(2, 2, [a, b, c, d])
    another = make_image(2, 1, [(210, 22, 39, 21), b])
    merged = Image.new("RGBA", (4, 3))
    merged.paste(png, (1, 0))
    merged.paste(another, (2, 1))
    emit("ATX", "portrait.atx", "多张 PNG 图集局部覆盖",
         atlas((4, 3), [mesh(0, dst_x=1, w=2, h=2), mesh(3, dst_x=2, dst_y=1, w=2)],
               {"tex0.png": image_bytes(png, "PNG"), "tex3.png": image_bytes(another, "PNG")}), merged)
    jpeg = image_bytes(Image.new("RGB", (3, 2), (87, 87, 87)), "JPEG")
    clipped = Image.new("RGBA", (3, 2))
    with Image.open(BytesIO(jpeg)) as decoded:
        clipped.paste(decoded.crop((1, 0, 3, 2)).convert("RGBA"), (0, 0))
    emit("ATX", "scene.atx", "JPEG 裁切以及透明空白",
         atlas((3, 2), [mesh(1, x=1, w=2, h=2)], {"tex1.jpg": jpeg}), clipped)

    first = qoi(3, 1, b"\xfe" + bytes(a[:3]) + b"\xff" + bytes(c) + b"\xc0")
    second = make_image(3, 2, [b, a, d, c, d, a])
    webp = BytesIO()
    second.save(webp, format="WEBP", lossless=True)
    merged = Image.new("RGBA", (4, 3))
    merged.paste(make_image(3, 1, [a, c, c]), (1, 0))
    merged.paste(second, (0, 1))
    emit("YDG", "picture.ydg", "QOI 和 WebP 分片以及横向偏移",
         yr_image(4, 3, [(1, 1, first), (0, 2, webp.getvalue())]), merged)

    rgb = (32, 40, 50, 255)
    delta = (33, 39, 50, 255)
    luma = (37, 42, 52, 255)
    rgb_index = (rgb[0] * 3 + rgb[1] * 5 + rgb[2] * 7 + rgb[3] * 11) & 63
    ops = b"\xfe" + bytes(rgb[:3]) + bytes((0x76, 0xA3, 0x97, rgb_index, 0xC1))
    emit("YDG", "commands.ydg", "QOI 差分、亮度差、索引和重复",
         yr_image(6, 1, [(0, 1, qoi(6, 1, ops))]), make_image(6, 1, [rgb, delta, luma, rgb, rgb, rgb]))

    invalid = root / "反例"
    invalid.mkdir(exist_ok=True)
    port_inputs = {t: (root / next(row["source"] for row in cases if row["tag"] == t)).read_bytes() for t in OWNERS}
    (invalid / "invalid.grp").write_bytes(port_inputs["GRP/BROCCOLI"][:20])
    (invalid / "invalid.ydg").write_bytes(port_inputs["YDG"][:-1])
    (invalid / "invalid.atx").write_bytes(atlas((3, 2), [mesh(1, w=5, h=1)], {"tex1.jpg": jpeg}))
    mix = root / "混合封包"
    mix.mkdir(exist_ok=True)
    with ZipFile(mix / "pictures.zip", "w") as archive:
        for row in cases:
            archive.write(root / row["source"], f"{row['id']}/{Path(row['source']).name}")
    dump(root / "图片样本.json", cases)


if __name__ == "__main__":
    action, path, *args = sys.argv[1:]
    root = Path(path)
    if action == "create":
        create(root)
    else:
        folder, *command = args
        output = Path(folder)
        verify(root, output, command)
        report = output / "图片验收明细.json"
        rows = read(report)
        for row in rows:
            row.update(implementation="TextureContainerImages.cs", scope=SCOPES[row["tag"]])
        dump(report, rows)
