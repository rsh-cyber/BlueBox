"""Construct and verify Emon Engine EME and RRE archives."""

import argparse
from pathlib import Path

from pc_archive_folder_ports import IMAGE, digest, dump, make_png, pack, row, verify
from pc_layer_archive_folder_ports import image_row
from pc_legacy_archive_folder_ports import lzss


OWNER = 'ArcFormats|GameRes.Formats.EmonEngine.EmeOpener'
OPS = (1, 2, 4, 8, 0, 1, 8, 0)
KEYS = (0x76a1d69b, 0xda19e9ac, 3, 5, 0, 0xc946f18b, 7, 0)


def encode_region(data, operations, keys):
    region = bytearray(data)
    for code, key in zip(operations, keys):
        if code == 8:
            region = bytearray(region[(i + 1) * key % len(region)] for i in range(len(region)))
            continue
        for at in range(0, len(region) - 3, 4):
            v = int.from_bytes(region[at:at + 4], 'little')
            if code in (1, 2):
                v ^= key
                if code == 2:
                    key = v
            elif code == 4:
                v = sum((v >> ((i + 1) * key % 32) & 1) << i for i in range(32))
            region[at:at + 4] = pack('I', v)
    return region


def archive(physical, operations=OPS, keys=KEYS):
    data = bytearray(b'RREDATA ')
    index = bytearray()
    for name, subtype, stored, expanded, frame, init, member in physical:
        record = pack('64sHH4xIIII8x', name.encode('cp932'), frame, init, subtype, stored, expanded, len(data))
        index += encode_region(record, operations, keys)
        data += member
    return data + bytes(operations) + pack('8I', *keys) + index + pack('I', len(physical))


def wrapped_image(name, w, h, depth, stride, source, expected, *, x=0, y=0, palette=b'', compress=False):
    stored = lzss(list(source)) if compress else source
    frame = 4096 if compress else 0
    colors = len(palette) // 4
    metadata = pack('HHHHiii12x', depth, w, h, colors, stride, x, y)
    encoded = encode_region(metadata, OPS, KEYS) + palette + stored
    physical = (name, 4, len(stored), len(source), frame, 18 if compress else 0, encoded)
    proof = image_row(name, encoded[:len(stored)], expected, w, h, x, y, output=Path(name).with_suffix('.png').as_posix())
    return physical, proof


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(leaf, data, members, variant):
        key = 'em' + str(len(cases) + 1).zfill(3)
        source = Path(key) / leaf
        target = root / '构造输入' / source
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        cases.append(dict(id=key, tag='EME', owner=OWNER, sample='构造文件', variant=variant,
                          source=source.as_posix(), sourceSha256=digest(data), rows=members))
        return data

    prefix = b'Line source\n'
    body = b'The direct plain script continues.\r\n'
    physical = [('台本.txt', 3, len(body), len(body), 0, 0, encode_region(prefix, OPS, KEYS) + body)]
    proof = [row('台本.txt', prefix + body)]

    start = b'We open. '
    packed = lzss([*start, (2048 - 27, len(start)), 13, 10])
    expanded = start * 2 + b'\r\n'
    physical.append(('notes.txt', 3, len(packed), len(expanded), 2048, 27, encode_region(bytes(12), OPS, KEYS) + packed))
    proof.append(row('notes.txt', expanded))

    before, after = b'First flow.\r\n' * 2, b'Last flow.\r\n' * 2
    phys_first, phys_second = lzss(list(after)), lzss(list(before))
    header = encode_region(pack('III', len(phys_first), len(after), 0), OPS, KEYS)
    physical.append(('split.txt', 3, len(phys_second), len(before) + len(after), 4096, 18,
                     header + phys_first + phys_second))
    proof.append(row('split.txt', before + after))

    png = make_png(1, 2, bytes.fromhex('13d4a9aa 118822ff'))
    physical.append(('prefixed.png', 5, len(png), len(png), 0, 0, encode_region(png[:4], OPS, KEYS) + png[4:]))
    proof.append(row('prefixed.png', png, IMAGE))

    shades = bytes.fromhex('08 4c 9d f8')
    img, wanted = wrapped_image('gray.bmp', 2, 2, 7, 2, shades,
        bytes(channel for val in shades for channel in (val, val, val, 255)), x=-5, y=7)
    physical.append(img)
    proof.append(wanted)

    palette = bytes.fromhex('867220ab 60ee21b7 ff001abd')
    shades = bytes((0, 1, 2, 0))
    switched = shades[2:] + shades[:2]
    targets = b''.join(bytes((palette[val * 4 + 2], palette[val * 4 + 1], palette[val * 4], 255)) for val in switched)
    pict, wanted = wrapped_image('indexed.bmp', 2, 2, 8, 2, shades, targets, palette=palette)
    physical.append(pict)
    proof.append(wanted)

    raw = bytes.fromhex('266616 7acd71 aabb 634324 72b911 ff00')
    targets = bytes.fromhex('634324ff 72b911ff 266616ff 7acd71ff')
    pict, wanted = wrapped_image('color.bmp', 2, 2, 24, 8, raw, targets, x=2, y=-8, compress=True)
    physical.append(pict)
    proof.append(wanted)
    stage = emit('assets.eme', archive(physical), proof, '四种目录变换、脚本单段与双段、首部复原、三种栅格像素')
    emit('assets.rre', archive([('plain.txt', 0, len(body), len(body), 0, 0, body)], (0,) * 8, (0,) * 8),
         [row('plain.txt', body)], 'RRE 扩展名与直接复制的条目')
    dump(root / '构造样本期望.json', cases)

    malformed = [b'RREDATA ' + bytes(35) + pack('I', 1), stage[:40] + stage[-4:], stage[:-1]]
    negatives = []
    for number, data in enumerate(malformed, 1):
        relative = Path(f'bad{number:03d}') / 'broken.eme'
        target = root / '反例' / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        negatives.append(dict(tag='EME', owner=OWNER, source=relative.as_posix()))
    dump(root / '反例期望.json', negatives)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=('create', 'baseline', 'verify'))
    parser.add_argument('root', type=Path)
    parser.add_argument('output', type=Path, nargs='?')
    parser.add_argument('command', nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if args.action == 'create':
        create(args.root)
    else:
        command = args.command[1:] if args.command[0] == '--' else args.command
        verify(args.root, args.output, command, args.action == 'baseline', 'EmonArchiveReaders.cs')
