"""Generate Gillustrator frame and LiveMaker VFF archive cases."""

from pathlib import Path
from struct import pack
import sys
import zlib

from console_archive_folder_ports import checksum, dump, run_cases
from livemaker_image_folder_ports import galx, padded_rows

OWNERS = {
    "GAL/X": "ArcFormats|GameRes.Formats.LiveMaker.GalXOpener",
    "DAT/vf": "ArcFormats|GameRes.Formats.LiveMaker.VffOpener",
}
SCOPES = {
    "GAL/X": "多帧 GaleX 目录，导出原始帧，逐帧生成 PNG 并核对透明度。",
    "DAT/vf": "DAT 内置与 EXT 分离索引、按卷连续读取、zlib 及重排条目。",
}
MASK = 0xFFFFFFFF


def vff_names():
    state = 0
    while True:
        state = (5 * state + 0x75D6EE39) & MASK
        yield state


def scramble_words(seed):
    value = seed or MASK
    state = []
    for _ in range(5):
        value = (value ^ (value << 13)) & MASK
        value ^= value >> 17
        value = (value ^ (value << 5)) & MASK
        state.append(value)
    for i in range(19 + 4096):
        result = sum(a * b for a, b in zip(state, (5115, 1776, 1492, 2111111111, 1)))
        state = [result & MASK, *state[:3], result >> 32]
        if i >= 19:
            yield state[0]


def scrambled(data, width, seed=192760):
    original = [data[at:at + width] for at in range(0, len(data), width)]
    slots = list(range(len(original)))
    order = [0] * len(slots)
    numbers = scramble_words(seed)
    for position in range(len(slots) - 1):
        chosen = (next(numbers) * (len(slots) - 1)) >> 32
        order[slots.pop(chosen)] = position
    order[slots[0]] = len(original) - 1
    physical = [b""] * len(original)
    for i, slot in enumerate(order):
        physical[slot] = original[i]
    return pack("<II", width, seed ^ 0xF8EA) + b"".join(physical)


def vff(rows, external):
    index = bytearray(b"vff\0" + pack("<HI", 1, len(rows)))
    rng = vff_names()
    for label, _, _ in rows:
        raw = label.encode("cp932")
        index += pack("<I", len(raw)) + bytes(c ^ (next(rng) & 255) for c in raw)
    cursor = 0 if external else len(index) + 8 * (len(rows) + 1) + len(rows)
    rng = vff_names()
    flags = bytearray()
    data = bytearray()
    for _, content, kind in [*rows, ("", b"", 0)]:
        number = next(rng)
        signed = number if number < 0x80000000 else number - 0x100000000
        index += pack("<q", cursor ^ signed)
        flags.append(kind)
        encoded = zlib.compress(content) if kind in (0, 3) else content
        if kind in (2, 3):
            encoded = scrambled(encoded, 11)
        if content:
            cursor += len(encoded)
            data += encoded
    index += flags[:-1]
    return index, data


def create(root):
    positives, negatives = [], []

    def emit(tag, key, filename, payload, rows, variant, companions=None, bad=False):
        path = root / ("反例输入" if bad else "构造输入") / key
        path.mkdir(parents=True, exist_ok=True)
        (path / filename).write_bytes(payload)
        for name, companion in (companions or {}).items():
            (path / name).write_bytes(companion)
        case = dict(id=key, tag=tag, owner=OWNERS[tag], source=f"{key}/{filename}")
        if bad:
            negatives.append(dict(**case, healthy=None, expectedOwner=None))
        else:
            positives.append(dict(**case, sourceSha256=checksum(payload).lower(), sample="构造文件", variant=variant, rows=rows))

    a, b, c, d = (18, 55, 120, 255), (210, 69, 13, 255), (91, 135, 184, 255), (32, 25, 75, 255)
    layers = [[a, b, c, d], [d, c, b, a]]
    alphas = [255, 16, 120, 0]
    data = [zlib.compress(padded_rows(layer, 2, 2, 4)) for layer in layers]
    mask = zlib.compress(padded_rows(alphas, 2, 2, 1))
    whole, raw_frames = galx(2, 2, 32, 0, [(data[0], b""), (data[1], mask)])
    rows = []
    for i, (raw, rgba) in enumerate(zip(raw_frames, layers)):
        alpha = alphas if i == 1 else [255] * 4
        px = bytes(value for (r, g, b, _), a in zip(rgba, alpha) for value in (b, g, r, a))
        rows.append(dict(name=f"layers#{i:04}", sha256=checksum(raw), expectedRefPixels=checksum(px).lower()))
    emit("GAL/X", "gale-frames", "layers.gal", whole, rows, "两帧原始体及逐帧 PNG")
    emit("GAL/X", "gale-truncated", "broken.gal", whole[:-3], [], "", bad=True)

    pieces = [("台本/章.txt", b"Original archive first text.\r\n" * 3, 1),
              ("content.txt", b"Several zlib lines.\r\n" * 17, 0),
              ("order.txt", b"Chunk order must be independently restored.\r\n" * 5, 2),
              ("after.txt", b"Both layers preserve all of these bytes.\r\n" * 4, 3)]
    directory, body = vff(pieces, False)
    rows = [dict(name=name, sha256=checksum(payload)) for name, payload, _ in pieces]
    emit("DAT/vf", "vff-single", "content.dat", directory + body, rows, "内部目录，四种条目标志")
    emit("DAT/vf", "vff-truncated", "broken.dat", (directory + body)[:-1], [], "", bad=True)
    directory, body = vff(pieces, True)
    cut = len(pieces[0][1]) - 7
    emit("DAT/vf", "vff-volumes", "story.dat", body[:cut], rows, "EXT 目录与跨两个卷的条目",
         {"story.ext": directory, "story.001": body[cut:cut + 33], "story.002": body[cut + 33:]})
    emit("DAT/vf", "vff-missing-part", "story.dat", body[:cut], [], "",
         {"story.ext": directory, "story.002": body[cut + 33:]}, bad=True)

    dump(root / "构造样本期望.json", positives)
    dump(root / "反例样本期望.json", negatives)


if __name__ == "__main__":
    mode, root, *args = sys.argv[1:]
    fixture = Path(root)
    if mode == "create":
        create(fixture)
    else:
        output, *command = args
        run_cases(fixture, Path(output), command, mode, SCOPES, "LiveMakerArchives.cs")
