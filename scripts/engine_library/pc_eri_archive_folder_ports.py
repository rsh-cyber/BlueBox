"""Construct and verify Entis ERI lossless multiframe files."""

import argparse
from itertools import groupby
from pathlib import Path

from pc_archive_folder_ports import digest, dump, pack, verify
from pc_layer_archive_folder_ports import image_row
from pc_noa_archive_folder_ports import section


TAG = 'ERI/MULTI'
OWNER = 'ArcFormats|GameRes.Formats.Entis.EriOpener'


def gamma(number):
    digits = [int(digit) for digit in bin(number)[3:]]
    if not digits:
        return [0]
    result = [1]
    for at, digit in enumerate(digits):
        result += [digit, int(at + 1 < len(digits))]
    return result


def signed(byte):
    return byte if byte < 128 else byte - 256


def runs(values):
    bits = [int(values[0] != 0)]
    for nonzero, group in groupby(values, key=lambda value: value != 0):
        values = list(group)
        bits += gamma(len(values))
        if nonzero:
            for value in values:
                bits += [int(value < 0)] + gamma(abs(value))
    return bits


def packed(bits):
    result = bytearray((len(bits) + 7) // 8)
    for index, bit in enumerate(bits):
        result[index // 8] |= bit << (7 - index % 8)
    return result


def arranges(width, height, pixels, color, channels, *, degree=1, global_runs=False, operations=None, bottom_up=False):
    """Build physical block residuals from independently specified channel samples."""
    assert len(pixels) == width * height * channels
    dimension = 1 << degree
    cols, rows = ((width + dimension - 1) // dimension, (height + dimension - 1) // dimension)
    if bottom_up:
        scan = width * channels
        pixels = [value for y in reversed(range(height)) for value in pixels[y * scan:(y + 1) * scan]]

    def values(x, y):
        if 0 <= x < width and 0 <= y < height:
            offset = (y * width + x) * channels
            return pixels[offset:offset + channels]
        return [0] * channels

    blocks = []
    for at in range(cols * rows):
        code = operations[at] if operations else 0
        bx, by = (at % cols) * dimension, (at // cols) * dimension
        planes = [[] for _ in range(channels)]
        for y in range(by, by + dimension):
            for x in range(bx, bx + dimension):
                differences = values(x, y)
                if color == 2 or channels >= 3:
                    left, up, up_left = values(x - 1, y), values(x, y - 1), values(x - 1, y - 1)
                    differences = [current - a - b + c for current, a, b, c in zip(differences, left, up, up_left)]
                if code:
                    base = (code >> 2) - 1
                    targets = [plane for plane in range(3) if plane != base]
                    for index, target in enumerate(targets):
                        if code & 1 << index:
                            differences[target] -= differences[base]
                for plane in range(channels):
                    planes[plane].append(signed(differences[plane] & 255))
        blocks.append([sample for plane in planes for sample in plane])

    payload = bytes([1, 0, int(global_runs), 0])
    bitstream = []
    if global_runs and channels >= 3:
        bitstream.extend((code >> bit) & 1 for code in operations for bit in (3, 2, 1, 0))
    bitstream.append(0)
    if global_runs:
        bitstream += runs([sample for block in blocks for sample in block])
    else:
        for index, values in enumerate(blocks):
            if channels >= 3:
                bitstream.extend((operations[index] >> bit) & 1 for bit in (3, 2, 1, 0))
            bitstream += runs(values)
    return payload + packed(bitstream)


def archive(w, h, colors, depth, frames, *, palette=b'', motion=True, degree=1, entropy=-1):
    outer = b'Entis\x1a\x00\x00' + pack('II', 0x03000100, 0)
    description = b'Moving Entis Image' if motion else b'Entis Rasterized Image'
    outer += description.ljust(48, b'\x00')
    film = pack('iiiii', 0x00020100, 0, 1, len(frames), 120)
    info = pack('iiiIiiiiiQQiiii', 0x00020200, 0x03020000, entropy, colors, w, h, depth, 0, 0, 0, 0, degree, 0, 0, 0)
    records = section(b'Palette ', palette) if palette else b''
    for differential, data in frames:
        records += section(b'DiffeFrm' if differential else b'ImageFrm', data)
    return outer + section(b'Header  ', section(b'FileHdr ', film) + section(b'ImageInf', info)) + section(b'Stream  ', records)


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(leaf, container, frames, w, h, variant):
        key = 'eri' + str(len(cases) + 1).zfill(3)
        source = Path(key) / leaf
        target = root / '构造输入' / source
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(container)
        proof = []
        for n, (data, target) in enumerate(frames):
            name = f'{Path(leaf).stem}#{n:04d}'
            proof.append(image_row(name, data, bytes(target), w, h, output=name + '.png'))
        cases.append(dict(id=key, tag=TAG, owner=OWNER, sample='构造文件', variant=variant,
                          source=source.as_posix(), sourceSha256=digest(container), rows=proof))
        return container

    gray = [8, 8, 12, 22, 8, 9, 10, 255, 1, 3, 7, 120]
    frame = arranges(4, 3, gray, 2, 1, bottom_up=True)
    flip = arranges(4, 3, gray[::-1], 2, 1, bottom_up=True)
    shades = lambda pixels: [channel for val in pixels for channel in (val, val, val, 255)]
    base = emit('gray.eri', archive(4, 3, 2, 8, [(False, frame), (False, flip)]),
                [(frame, shades(gray)), (flip, shades(gray[::-1]))], 4, 3, '灰度、正高度反转及跨图块预测')

    indices = [0, 1, 3, 2, 3, 1]
    cmap = bytes.fromhex('00aa1d00 ffff0000 44aaff00 00881000')
    indexed = arranges(3, 2, indices, 1, 1, global_runs=True)
    displayed = indices[:3] + [0] + indices[3:5]
    colors = [channel for val in displayed for channel in (*cmap[val * 4:val * 4 + 3], 255)]
    emit('map.eri', archive(3, -2, 1, 8, [(False, indexed)], palette=cmap, motion=False),
         [(indexed, colors)], 3, 2, '索引调色板、负高度、连续游程和原版按紧凑步长查看填充行')

    bgra = list(bytes.fromhex('120040bb bb129aff dd31e0c1 e4a10b50 a5331100 bbcceefa'))
    final = [((value + (n % 8) - 4) & 255) for n, value in enumerate(bgra)]
    residual = [(right - left) & 255 for left, right in zip(bgra, final)]
    rgba = arranges(3, 2, bgra, 0x04000001, 4, global_runs=True, operations=[0xb, 0x7])
    delta = arranges(3, 2, residual, 0x04000001, 4, operations=[0x6, 0xf])
    emit('move.part.eri', archive(3, -2, 0x04000001, 32, [(False, rgba), (True, delta)]),
         [(rgba, bgra), (delta, final)], 3, 2, 'BGRA、颜色操作表及差分帧')

    bgr = list(bytes.fromhex('12aa3c ff4455 010203 efdda1'))
    plain = arranges(2, 2, bgr, 1, 3, operations=[0xd])
    displayed = bgr[:6] + [0, 0] + bgr[6:10]
    pixels = [channel for n in range(0, len(displayed), 3) for channel in (*displayed[n:n + 3], 255)]
    emit('bgr.eri', archive(2, -2, 1, 24, [(False, plain)], motion=False),
         [(plain, pixels)], 2, 2, 'BGR 24 位、逐块颜色操作和原版按紧凑步长查看填充行')

    words = list(bytes.fromhex('001f00 1f001f 00001f 1f1f00'))
    bgr5 = arranges(2, 2, words, 1, 3, operations=[0])
    pixels = [channel for n in range(0, len(words), 3) for channel in (*(value * 255 // 31 for value in words[n:n + 3]), 255)]
    emit('rgb555.eri', archive(2, -2, 1, 16, [(False, bgr5)], motion=False),
         [(bgr5, pixels)], 2, 2, 'BGR555 三个五位通道')

    # The first use of a Huffman context emits the symbol as an eight-bit literal.
    octet = lambda v: [(v >> bit) & 1 for bit in reversed(range(8))]
    gray_huff = bytes([1, 0, 0, 0]) + packed([0] + octet(5) + octet(0) + gamma(3))
    emit('huffman.eri', archive(2, -1, 2, 8, [(False, gray_huff)], entropy=-4),
         [(gray_huff, shades([5] * 2))], 2, 1, 'Huffman 灰度及零游程')
    color_huff = bytes([1, 0, 1, 0]) + packed(octet(0xc0) + [0] + octet(0) + gamma(12))
    emit('huffman-color.eri', archive(2, -1, 1, 24, [(False, color_huff)], entropy=-4),
         [(color_huff, shades([0] * 2))], 2, 1, 'Huffman 颜色表及零游程')
    dump(root / '构造样本期望.json', cases)

    samples = [base[:110], base[:-16], base[:8] + bytes(4) + base[12:]]
    negatives = []
    for n, data in enumerate(samples, 1):
        relative = Path(f'bad{n:03d}') / 'broken.eri'
        target = root / '反例' / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        negatives.append(dict(tag=TAG, owner=OWNER, source=relative.as_posix()))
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
        verify(args.root, args.output, command, args.action == 'baseline', 'EriArchiveReaders.cs')
