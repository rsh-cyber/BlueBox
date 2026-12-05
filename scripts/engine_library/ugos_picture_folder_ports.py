"""Verify uGOS packed bitmaps and a local tiled descriptor."""

import hashlib
from itertools import groupby
from pathlib import Path
import struct
import sys
from zipfile import ZipFile

from legacy_command_image_folder_ports import image_bytes, make_image
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read

OWNERS = {
    "BMP/uGOS": "ArcFormats|GameRes.Formats.uGOS.DetBmpFormat",
    "TXT/uGOS": "ArcFormats|GameRes.Formats.uGOS.TxtFormat",
}
SCOPES = {
    "BMP/uGOS": "8/24/32 位 Fe 位图，字面颜色、像素回引、游程及独立透明度。",
    "TXT/uGOS": "同目录 Fe 图块、指定格点及画布边界裁切，逐像素核验合成图。",
}


def integer(value):
    width = value.bit_length() - 1
    assert width >= 1
    return "1" * (width - 1) + "0" + f"{value - (1 << width):0{width}b}"


def bitmap(width, height, depth, commands, alpha=None):
    order = list(range(163))
    code = []
    for mode, value in commands:
        rank = order.index(mode)
        code.append(integer(rank + 2))
        order.insert(max(0, rank - 2), order.pop(rank))
        if mode == 0:
            code.extend(f"{channel:08b}" for channel in value[:3])
        else:
            code += [integer(2), integer(2)]
            if mode == 1:
                code.append(integer(value))
    if alpha is not None:
        for a, run in groupby(alpha):
            code += [f"{a:08b}", integer(len(list(run)) + 1)]
    bits = "".join(code)
    padding = (-len(bits) % 8) + 24
    data = int(bits + "0" * padding, 2).to_bytes((len(bits) + padding) // 8, "big")
    return b"Fe" + bytes((depth, 0)) + struct.pack("<HH", width, height) + bytes(8) + data


def flipped(data, width, height):
    return [pixel for row in range(height - 1, -1, -1) for pixel in data[row * width:(row + 1) * width]]


def create(root):
    cases = []
    for folder in ("凭据", "反例", "混合封包"):
        (root / folder).mkdir(parents=True, exist_ok=True)

    def emit(tag, variant, width, height, body, pixels, companions=()):
        key = f"ugos{len(cases):02}"
        selected = f"文件夹/{key}"
        source = f"{selected}/picture.{tag.split('/')[0].lower()}"
        canonical = f"凭据/{key}.png"
        (root / selected).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(body)
        image = make_image(width, height, pixels)
        (root / canonical).write_bytes(image_bytes(image, "PNG"))
        case = dict(id=key, owner=OWNERS[tag], tag=tag, selected=selected, source=source,
                    canonical=canonical, canonicalOwner="GameRes|GameRes.PngFormat",
                    variant=variant, width=width, height=height, sample="构造文件", entries=1,
                    sourceSha256=hashlib.sha256(body).hexdigest(), expectedPixels=hashlib.sha256(image.tobytes()).hexdigest())
        if companions:
            case["expectedCompanions"] = []
            case["nested"] = False
            for name, data in companions:
                (root / selected / name).write_bytes(data)
                case["expectedCompanions"].append({"path": name, "sha256": hashlib.sha256(data).hexdigest().upper()})
        cases.append(case)

    red, blue, green = (255, 9, 78, 255), (24, 22, 200, 255), (44, 110, 37, 255)
    programs = [(0, red), (1, 2), (0, blue), (2, None), (0, green)]
    emit("BMP/uGOS", "24 位，字面量、回引和重复", 3, 2,
         bitmap(3, 2, 24, programs), flipped([red] * 3 + [blue, blue, green], 3, 2))

    gray = [(79, 1, 25, 255), (20, 7, 100, 255), (17, 3, 66, 255), (55, 8, 244, 255)]
    emit("BMP/uGOS", "8 位灰度分量和行翻转", 2, 2, bitmap(2, 2, 8, [(0, p) for p in gray]),
         flipped([(p[2],) * 3 + (255,) for p in gray], 2, 2))

    a = [red, blue, green, (230, 70, 20, 255)]
    a_alpha = [177, 177, 255, 70]
    a_pixels = [color[:3] + (alpha,) for color, alpha in zip(a, a_alpha)]
    left = bitmap(2, 2, 32, [(0, p) for p in a], a_alpha)
    emit("BMP/uGOS", "BGRA 独立透明度游程", 2, 2, left, flipped(a_pixels, 2, 2))

    b_alpha = [155, 15, 89, 250]
    b_pixels = [color[:3] + (alpha,) for color, alpha in zip(reversed(a), b_alpha)]
    right = bitmap(2, 2, 32, [(0, p) for p in b_pixels], b_alpha)
    canvas = a_pixels[:2] + b_pixels[:1] + a_pixels[2:] + b_pixels[2:3]
    emit("TXT/uGOS", "两块图像及右缘裁切", 3, 2, b"3,2,2\r\ntile@0,0.bmp\r\ntile@0,1.bmp\r\n",
         flipped(canvas, 3, 2), (("tile@0,0.bmp", left), ("tile@0,1.bmp", right)))

    (root / "反例/short.bmp").write_bytes(b"Fe\x18\0" + bytes(12))
    (root / "反例/short.txt").write_bytes(b"x,2,2\nnot-a-tile")
    with ZipFile(root / "混合封包/pictures.zip", "w") as archive:
        for case in cases:
            if case.get("nested", True):
                archive.write(root / case["source"], f"{case['id']}/picture.bmp")
    dump(root / "图片样本.json", cases)


if __name__ == "__main__":
    action, source, *rest = sys.argv[1:]
    root = Path(source)
    if action == "create":
        create(root)
    else:
        output, *command = rest
        output = Path(output)
        verify(root, output, command)
        report = output / "图片验收明细.json"
        rows = read(report)
        for case in rows:
            case.update(implementation="UgosPictures.cs", scope=SCOPES[case["tag"]])
        dump(report, rows)
