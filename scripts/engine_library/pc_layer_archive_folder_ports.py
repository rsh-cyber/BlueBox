"""Make and verify PL10 frames, Palette CHR and Parsley CG archives."""

import argparse
from pathlib import Path
import struct
import zlib

from pc_archive_folder_ports import IMAGE, digest, dump, make_png, pack, row, verify
from pc_legacy_archive_folder_ports import lzss


OWNERS = {
    'PL10/KAGUYA': 'ArcFormats|GameRes.Formats.Kaguya.PL10Opener',
    'CHR/Palette': 'ArcFormats|GameRes.Formats.Palette.ChrOpener',
    'CG/PARSLEY/1': 'ArcFormats|GameRes.Formats.Parsley.CgV1Opener',
}


def ordered_bgra(data, width, height, depth, flip=False):
    if flip:
        stride = width * depth
        data = b''.join(data[i * stride:(i + 1) * stride] for i in reversed(range(height)))
    if depth == 1:
        return b''.join(bytes([value, value, value, 255]) for value in data)
    if depth == 3:
        return b''.join(data[i:i + 3] + b'\xff' for i in range(0, len(data), 3))
    return data


def image_row(name, stored, pixels, width, height, x=0, y=0, *, output=None, expected_file=None):
    expected = dict(name=name, referenceSha256=digest(stored), expectedRefPixels=digest(pixels).lower(),
                    category=IMAGE, geometry=[x, y, width, height])
    if output:
        expected['extracted'] = output
    if expected_file is not None:
        expected['sha256'] = digest(expected_file)
    return expected


def plane_rle(data, step):
    encoded = bytearray()
    for lane in range(step):
        channel = data[lane::step]
        encoded.append(channel[0])
        position = 1
        while position < len(channel):
            previous, value = channel[position - 1], channel[position]
            encoded.append(value)
            position += 1
            if value != previous:
                continue
            start = position
            while position < len(channel) and channel[position] == value:
                position += 1
            count = position - start
            if count >= 128:
                encoded += bytes([0x80 | ((count - 128) >> 8), (count - 128) & 255])
            else:
                encoded.append(count)
            if position != len(channel):
                encoded.append(channel[position])
                position += 1
    return encoded


def pl10(canvas, frame, original, deltas=()):
    data = bytearray(b'PL10' + pack('HiiII', 1 + len(deltas), *canvas) + pack('iiIIi', *frame) + original)
    for step, delta in deltas:
        encoded = plane_rle(delta, step)
        data += pack('BI', step, len(encoded)) + encoded
    return data


def png_chunk(kind, data):
    return struct.pack('>I', len(data)) + kind + data + struct.pack('>I', zlib.crc32(kind + data))


def add_offset(png, x, y):
    return png[:33] + png_chunk(b'oFFs', struct.pack('>iiB', x, y, 0)) + png[33:] if x or y else png


def chr_archive(base, overlays):
    fragment = base[8:-12]
    records = bytearray(pack('I', len(overlays)))
    for name, x, y, width, height, png in overlays:
        path = name.encode('cp932')
        body = png[8:-12] if png else b''
        records += bytes([len(path)]) + path + pack('IhhHH', len(body) + 8, x, y, width, height) + body
    return b'char' + pack('I', 8 + len(fragment)) + fragment + records


def rgba_to_bgra(pixels):
    return b''.join(bytes((pixels[i + 2], pixels[i + 1], pixels[i], pixels[i + 3])) for i in range(0, len(pixels), 4))


def cg_archive(items):
    labels = [name.encode('cp932') + b'\0' for name, _ in items]
    position = 4 + sum(len(name) + 4 for name in labels)
    index = bytearray(pack('I', len(items)))
    body = bytearray()
    for name, (_, member) in zip(labels, items):
        index += name + pack('I', position + len(body))
        body += member
    return index + body


def indexed_cg(width, height, pixels, palette=None):
    data = pack('IIB', width, height, int(palette is not None))
    if palette is not None:
        data = (data + palette).ljust(0x20909, b'\0')
    return data + pixels


def palette_pixels(indices, palette):
    return b''.join(bytes((palette[3*i + 2], palette[3*i + 1], palette[3*i], 255)) for i in indices)


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, leaf, data, rows, variant):
        key = 'ly' + str(len(cases) + 1).zfill(3)
        source = Path(key) / leaf
        target = root / '构造输入' / source
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        cases.append(dict(id=key, tag=tag, owner=OWNERS[tag], sample='构造文件', variant=variant,
                          source=source.as_posix(), sourceSha256=digest(data), rows=rows))
        return data

    palette = bytes((value * factor + 17) & 255 for value in range(256) for factor in (3, 25, 11))

    base_frame = bytes.fromhex('1968abff 10019355 340034ff 89aaff00')
    delta = bytes.fromhex('11000000 00610000 22222222 100000ff')
    summed = bytes((a + b) & 255 for a, b in zip(base_frame, delta))
    anim = emit('PL10/KAGUYA', 'frames.plt', pl10((7, -8, 6, 8), (0, 0, 2, 2, 4), base_frame, [(3, delta)]),
         [image_row('frames#00', base_frame, ordered_bgra(base_frame, 2, 2, 4, True), 2, 2, output='frames#00.png'),
          image_row('frames#01', delta, ordered_bgra(summed, 2, 2, 4, True), 2, 2, output='frames#01.png')],
         '使用首帧建立画布、逐平面游程和逐字节增量')
    sample = bytes.fromhex('00 5f 8a 64')
    emit('PL10/KAGUYA', 'frames.plt', pl10((0, 0, 5, 6), (2, -7, 2, 2, 1), sample),
         [image_row('frames#00', sample, ordered_bgra(sample, 2, 2, 1, True), 2, 2, 2, -7, output='frames#00.png')],
         '单帧灰度，首帧的有符号坐标')

    base_pixels = bytes.fromhex('000000ff') * 9
    base_png = make_png(3, 3, base_pixels)
    plain_over = bytes.fromhex('37777300 231010ff 9aaaffff 000000ff')
    shifted_over = bytes.fromhex('ff000000 ff000080 981c01ff 55ff01ff')
    layers = [('姿勢', -1, 1, 2, 2, make_png(2, 2, shifted_over)),
              ('plain', 0, 0, 2, 2, make_png(2, 2, plain_over)), ('empty', 0, 0, 0, 0, None)]
    rows = [image_row('portrait#0.png', base_png, rgba_to_bgra(base_pixels), 3, 3, expected_file=base_png)]
    from PIL import Image
    for (label, x, y, w, h, layer), colors in zip(layers, [shifted_over, plain_over]):
        original = add_offset(layer, x, y)
        rows.append(image_row(f'portrait#{label}.png', original, rgba_to_bgra(colors), w, h, x, y, expected_file=original))
        composited = Image.frombytes('RGBA', (3, 3), base_pixels)
        composited.alpha_composite(Image.frombytes('RGBA', (2, 2), colors), (x, y))
        rows.append(image_row(f'portrait#blend#{label}.png', b'', rgba_to_bgra(composited.tobytes()), 3, 3))
    archive_chr = emit('CHR/Palette', 'portrait.chr', chr_archive(base_png, layers), rows,
                       '补齐 PNG、插入带 CRC 的 oFFs、透明度叠加及裁切')

    indexed = bytes.fromhex('12 36 5b 6a')
    embedded = indexed_cg(2, 2, indexed, palette)
    fallback = indexed_cg(2, 2, bytes.fromhex('20 33 66 88'))
    test_cg = emit('CG/PARSLEY/1', 'CG', cg_archive([('Palette', embedded), ('表情', fallback)]),
                   [image_row('Palette', embedded, palette_pixels(indexed, palette), 2, 2, output='Palette.png'),
                    image_row('表情', fallback, palette_pixels(fallback[9:], palette), 2, 2, output='表情.png')],
                   'CG 公有色表和条目内嵌色表')
    gray = indexed_cg(2, 2, bytes.fromhex('87 31 7f ff'))
    emit('CG/PARSLEY/1', 'CG', cg_archive([('scene', gray)]),
         [image_row('scene', gray, ordered_bgra(gray[9:], 2, 2, 1), 2, 2, output='scene.png')], '无色表灰度')

    packed_565 = lzss(list(bytes.fromhex('00f8 e007 1f00 0000 ffff ef7b')))
    ucg = pack('IIB7x', 3, 2, 0) + packed_565
    bgra = bytes.fromhex('0000ffff 00ff00ff ff0000ff 000000ff ffffffff 7b7d7bff')
    emit('CG/PARSLEY/1', 'UCG01', cg_archive([('scene', ucg)]),
         [image_row('scene', ucg, bgra, 3, 2, output='scene.png')], 'UCG 的 LZSS 与奇数宽度 BGR565')

    dump(root / '构造样本期望.json', cases)
    malformed = [
        ('PL10/KAGUYA', 'broken.plt', anim[:-1]),
        ('CHR/Palette', 'broken.chr', archive_chr[:4] + pack('I', len(archive_chr) + 4) + archive_chr[8:]),
        ('CHR/Palette', 'broken.chr', archive_chr[:-33]),
        ('CG/PARSLEY/1', 'CG', test_cg[:12]),
    ]
    negatives = []
    for number, (tag, filename, data) in enumerate(malformed, 1):
        relative = Path(f'bad{number:03d}') / filename
        target = root / '反例' / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        negatives.append(dict(tag=tag, owner=OWNERS[tag], source=relative.as_posix()))
    dump(root / '反例期望.json', negatives)

    (root / '同签名分流').mkdir(exist_ok=True)
    (root / '同签名分流' / 'older.plt').write_bytes(pl10((5, 6, 2, 2), (0, 0, 2, 2, 4), base_frame, [(3, delta)]))
    dump(root / '同签名分流.json', [dict(source='older.plt', owner='ArcFormats|GameRes.Formats.Kaguya.Pl10Opener')])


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
        verify(args.root, args.output, command, args.action == 'baseline', 'PcLayerArchiveReaders.cs')
