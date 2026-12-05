"""Construct and verify Origin DAT/HED and Glib2 G2 archives."""

import argparse
from pathlib import Path
import re
import struct
from subprocess import run
from zipfile import ZipFile

from pc_archive_folder_ports import IMAGE, digest, dump, make_png, pack, row, verify
from pc_layer_archive_folder_ports import image_row, rgba_to_bgra


OWNERS = {
    'DAT/HED': 'ArcFormats|GameRes.Formats.Origin.HedDatOpener',
    'G2': 'ArcFormats|GameRes.Formats.Glib2.G2Opener',
}


def save_g2_hashes(source, output):
    with ZipFile(source) as archive:
        name, = (p for p in archive.namelist() if p.endswith('/Glib2/ArcG2.cs'))
        text = archive.read(name).decode('utf-8-sig')
    table = re.search(r'\bPermutationHashes\s*=\s*{([^}]+)}', text).group(1)
    words = [int(value, 16) for value in re.findall(r'0x[0-9a-fA-F]+', table)]
    assert len(words) == 900
    output.write_bytes(pack(f'{len(words)}H', *words))


class G2Encoder:
    CHUNK_SIZE = 0x20000
    ORDERS = [[3, 2, 1, 0], [0, 2, 1, 3], [1, 0, 3, 2], [3, 0, 2, 1], [2, 1, 3, 0], [3, 2, 1, 0]]

    def __init__(self, table):
        self.hashes = struct.unpack('<900H', table)
        self.indices = {}
        for index, value in enumerate(self.hashes):
            self.indices.setdefault(value, index)

    @staticmethod
    def inverse(operation, position, value):
        if operation == 0:
            angle = position % 8
            return (value << angle | value >> (8 - angle)) & 255
        if operation == 1:
            return (value ^ position) & 255
        if operation == 2:
            return value ^ 255
        if operation == 3:
            return ((value ^ 255) + 100) & 255
        if operation == 4:
            return (value - position) & 255
        return (value << 4 | value >> 4) & 255

    def key_for(self, index):
        return ((self.hashes[index] << 13) * pow(95, -1, 1 << 32)) & 0xffffffff

    def transform(self, blob, key):
        fingerprint = ((key * 95) & 0xffffffff) >> 13 & 0xffff
        if fingerprint not in self.indices:
            return blob
        i = self.indices[fingerprint]
        left = i // 150
        right = (i % 150) // 30
        if right >= left:
            right += 1
        second = i // 5 % 6
        first = i % 5
        if first >= second:
            first += 1
        output = bytearray(len(blob))
        tail = len(blob) & ~3
        for pos in range(len(blob)):
            if pos < tail:
                left_at = (pos & ~3) + self.ORDERS[left][pos % 4]
                right_at = (pos & ~3) + self.ORDERS[right][pos % 4]
            else:
                left_at = right_at = pos
            output[left_at] = self.inverse(first, pos, self.inverse(second, pos, blob[right_at]))
        return output

    def create(self, version, members):
        keys = [self.key_for(i) for i in (8, 57, 380, 781)]
        directory, names, properties, body = bytearray(), bytearray(), bytearray(), bytearray()
        for name, parent, data, data_keys in members:
            directory += pack('2Ii3I', len(names), 0, parent, 0 if data is None else 0x100, len(properties), 0)
            names += name.encode('cp932') + b'\0'
            if data is not None:
                properties += pack('4I', 0, 0, len(data), 0x5c + len(body))
                properties += b''.join(pack('I12x', key) for key in data_keys)
                for i, start in enumerate(range(0, len(data), self.CHUNK_SIZE)):
                    body += self.transform(data[start:start + self.CHUNK_SIZE], data_keys[i % 4])
        index = b'CDBD' + pack('III', len(members), len(directory) + len(names), 0) + directory + names + properties
        for key in keys:
            index = self.transform(index, key)
        header = bytearray(0x5c)
        header[:19] = b'GLibArchiveData2.' + str(version).encode('ascii') + b'\0'
        for i, key in enumerate(keys):
            header[0x14 + i * 16:0x18 + i * 16] = pack('I', key)
        header[0x54:] = pack('II', len(header) + len(body), len(index))
        return self.transform(header, 0x8465b49b) + body + index


def make_hed(items):
    data = bytearray()
    index = bytearray()
    for name, member in items:
        text = name.encode('cp932')
        index += bytes([len(text)]) + bytes(value ^ 255 for value in text) + pack('I', len(data))
        data += member
    return data, index


def dict_codes(tokens, bitwise=False):
    emitted = []
    dictionary = []
    output = bytearray()
    for parent, value in tokens:
        word = (b'' if parent is None else dictionary[parent]) + bytes([value])
        output += word
        dictionary.append(word)
    if not bitwise:
        for start in range(0, len(tokens), 8):
            group = tokens[start:start + 8]
            emitted.append(sum(1 << i for i, (parent, _) in enumerate(group) if parent is not None))
            for i, (parent, value) in enumerate(group):
                if parent is not None:
                    emitted.extend(parent.to_bytes(1 if start + i < 256 else 2, 'little'))
                emitted.append(value)
        return bytes(emitted), bytes(output)

    bits = []
    for i, (parent, value) in enumerate(tokens):
        bits.append(parent is not None)
        if parent is not None:
            bits.extend((parent >> lane) & 1 for lane in range(max(1, i.bit_length())))
        width = max(2, value.bit_length())
        bits.extend([1] * (width - 2) + [0])
        bits.extend((value >> bit) & 1 for bit in reversed(range(width)))
    for start in range(0, len(bits), 8):
        emitted.append(sum(value << i for i, value in enumerate(bits[start:start + 8])))
    return bytes(emitted), bytes(output)


def packed_alpha(method, values):
    if method == 1:
        return b''.join(bytes((value, 1)) for value in values)
    assert method == 2 and len(values) == 4
    delta = bytes((prior - value) & 255 for prior, value in zip(b'\0' + values, values))
    return delta[:3] + b'\x39' + delta[3:]


def origin_img(w, h, method, packed, palette=b'', symbols=b'', alpha=None):
    data = pack('BBHH', int(alpha is not None), method, w, h)
    if method <= 2:
        data += pack('H', len(palette) // 3) + palette
    data += symbols + pack('I', len(packed)) + packed
    if alpha is not None:
        alpha_type, data_alpha = alpha
        data += pack('IIB', w, h, alpha_type) + data_alpha
    return data


def paeth_encode(plane, width):
    delta = bytearray()
    for i, value in enumerate(plane):
        y, x = divmod(i, width)
        if y == 0:
            p = plane[i - 1] if x else 0
        elif x == 0:
            p = plane[i - width]
        else:
            left, above, corner = (plane[pos] for pos in (i - 1, i - width, i - width - 1))
            p = min((left, above, corner), key=lambda candidate: abs(left + above - corner - candidate))
        delta.append((value - p) & 255)
    return delta


def create(root, ffmpeg):
    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, leaf, data, rows, description, sidecars=None):
        key = 'ix' + str(len(cases) + 1).zfill(3)
        source = Path(key) / leaf
        folder = root / '构造输入' / source.parent
        folder.mkdir(parents=True, exist_ok=True)
        (folder / source.name).write_bytes(data)
        for name, content in (sidecars or {}).items():
            (folder / name).write_bytes(content)
        cases.append(dict(id=key, tag=tag, owner=OWNERS[tag], sample='构造文件', variant=description,
                          source=source.as_posix(), sourceSha256=digest(data), rows=rows))
        return data

    png = make_png(2, 2, bytes.fromhex('258356ff 64187780 135bfff2 6a00f1aa'))
    note = b'Plain nested settings for test.\r\n' * 3
    sound = run([str(ffmpeg), '-hide_banner', '-loglevel', 'error', '-f', 'lavfi', '-i',
                 'sine=frequency=640:sample_rate=22050:duration=0.07', '-c:a', 'libvorbis', '-f', 'ogg', '-'],
                capture_output=True, check=True).stdout
    assert sound.startswith(b'OggS')

    colors = bytes.fromhex('285692 74f017 312afd abc312')
    packed, indices = dict_codes([(None, 0), (None, 1), (0, 2), (1, 2), (2, 3)])
    first = origin_img(3, 3, 1, packed, colors)
    pix1 = b''.join(colors[3*i:3*i+3] + b'\xff' for i in indices)

    packed, indices = dict_codes([(None, 2), (None, 1), (0, 3)], bitwise=True)
    alpha_curve = bytes((128, 17, 73, 188))
    second = origin_img(2, 2, 2, packed, colors, alpha=(1, packed_alpha(1, alpha_curve)))
    pix2 = b''.join(colors[3*i:3*i+3] + bytes([alpha]) for i, alpha in zip(indices, alpha_curve))

    planes = [bytes.fromhex('11 33 61 73'), bytes.fromhex('73 99 bd 64'), bytes.fromhex('87 91 bd ef')]
    reversed_symbols = bytes(reversed(range(256)))
    bytes_in_file = b''.join(paeth_encode(plane, 2) for plane in planes)
    packed, _ = dict_codes([(None, 255 - value) for value in bytes_in_file], bitwise=True)
    a2 = bytes([249, 231, 228, 224])
    third = origin_img(2, 2, 3, packed, symbols=reversed_symbols, alpha=(2, packed_alpha(2, a2)))
    pix3 = bytes(value for sample in zip(*planes, a2) for value in sample)

    mixed, index = make_hed([('台本.txt', note), ('', png), ('indexed', first), ('alpha', second),
                             ('color', third), ('sound', b'\x92' * 13 + sound)])
    emit('DAT/HED', 'assets.dat', mixed,
         [row('台本.txt', note), row('assets#0001', png, IMAGE, extracted='assets#0001.png'),
          image_row('indexed', first, pix1, 3, 3, output='indexed.png'),
          image_row('alpha', second, pix2, 2, 2, output='alpha.png'),
          image_row('color', third, pix3, 2, 2, output='color.png'), row('sound.ogg', sound, '其他音频')],
         '异或索引名称、匿名条目、三种图像编码及 Ogg 前置头', {'assets.hed': index})

    masks = [bytes.fromhex('19 5f 34 a8'), a2]
    samples = [pack('IIIB', 2, 2, 0, mode) + packed_alpha(mode, values)
               for mode, values in enumerate(masks, 1)]
    mask_data, mask_index = make_hed([('maskA', samples[0]), ('maskB', samples[1])])
    emit('DAT/HED', 'MASK.DAT', mask_data,
         [image_row(f'mask{label}', payload, bytes(x for level in values for x in (level, level, level, 255)), 2, 2,
                    output=f'mask{label}.png') for label, payload, values in zip(('A', 'B'), samples, masks)],
         'MASK.DAT 的游程及差分灰度蒙版', {'MASK.HED': mask_index})
    for expected in cases[-1]['rows']:
        expected['category'] = '蒙版'

    encoder = G2Encoder((Path(__file__).resolve().parent / 'indexed' / 'Glib2PermutationHashes.bin').read_bytes())
    keys = [encoder.key_for(i) for i in (12, 854, 685, 357)]
    large_note = (note * 8000)[:4 * G2Encoder.CHUNK_SIZE + 7]
    ex = emit('G2', 'assets.g2', encoder.create(0, [('画面', -1, None, None), ('nested', 0, None, None),
        ('large.txt', 1, large_note, (keys[0], 0, keys[1], keys[2])), ('image.png', 0, png, keys)]),
        [row('画面/nested/large.txt', large_note), row('画面/image.png', png, IMAGE)],
        '第 0 版、多层目录、四个循环密钥、未加密块和不足四字节尾部')
    emit('G2', 'assets.stx', encoder.create(1, [('config.txt', -1, note, keys)]), [row('config.txt', note)],
         '第 1 版头部与 STX 扩展名')

    malformed = [
        ('DAT/HED', 'assets.dat', note, {}),
        ('DAT/HED', 'assets.dat', note, {'assets.hed': b'\x00' + pack('I', len(note) + 5)}),
        ('G2', 'broken.g2', ex[:20], {}),
        ('G2', 'broken.g2', ex[:-3], {}),
    ]
    negatives = []
    for number, (tag, filename, data, companions) in enumerate(malformed, 1):
        relative = Path(f'bad{number:03d}') / filename
        dest = root / '反例' / relative
        dest.parent.mkdir(parents=True, exist_ok=True)
        dest.write_bytes(data)
        for name, content in companions.items():
            (dest.parent / name).write_bytes(content)
        negatives.append(dict(tag=tag, owner=OWNERS[tag], source=relative.as_posix()))
    dump(root / '构造样本期望.json', cases)
    dump(root / '反例期望.json', negatives)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=('tables', 'create', 'baseline', 'verify'))
    parser.add_argument('root', type=Path)
    parser.add_argument('output', type=Path, nargs='?')
    parser.add_argument('command', nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if args.action == 'tables':
        save_g2_hashes(args.root, args.output)
    elif args.action == 'create':
        create(args.root, args.output or 'ffmpeg')
    else:
        command = args.command[1:] if args.command[0] == '--' else args.command
        verify(args.root, args.output, command, args.action == 'baseline', 'PcIndexedArchiveReaders.cs')
