"""Construct and verify Ellefin EPK, FrontWing VAV and PineSoft CMB archives."""

import argparse
from collections import Counter
from pathlib import Path
import re
from zipfile import ZipFile

from pc_archive_folder_ports import IMAGE, SCRIPT, dump, digest, pack, row, verify


OWNERS = {
    'EPK/Ellefin': 'ArcFormats|GameRes.Formats.Ellefin.EpkOpener',
    'PAK/vav': 'ArcFormats|GameRes.Formats.FrontWing.PakOpener',
    'CMB': 'ArcLegacy|GameRes.Formats.PineSoft.CmbOpener',
}


def export_offsets(archive, target):
    with ZipFile(archive) as source:
        filename, = (name for name in source.namelist() if name.endswith('/PineSoft/ArcCMB.cs'))
        text = source.read(filename).decode('utf-8-sig')
    arrays = re.findall(r'new uint\[\]\s*{(.*?)}', text, re.S)
    assert len(arrays) == 8
    out = bytearray()
    for array in arrays:
        values = [int(word, 16) for word in re.findall(r'0x[0-9a-fA-F]{8}', array)]
        out += pack('H', len(values)) + pack(f'{len(values)}I', *values)
    target.write_bytes(out)


def lzss(tokens):
    output = bytearray()
    for start in range(0, len(tokens), 8):
        group = tokens[start:start + 8]
        output.append(sum(1 << i for i, token in enumerate(group) if isinstance(token, int)))
        for token in group:
            if isinstance(token, int):
                output.append(token)
            else:
                offset, count = token
                output += bytes([offset & 255, ((offset >> 4) & 0xf0) | (count - 3)])
    return bytes(output)


def rol(value, count):
    count &= 31
    return ((value << count) | (value >> (32 - count))) & 0xffffffff


def xor_words(data, key, directory):
    result = bytearray(data)
    pattern = 0x17236351
    for i in range(0, len(result) - 3, 4):
        original = int.from_bytes(result[i:i + 4], 'little')
        result[i:i + 4] = pack('I', original ^ key)
        pattern = rol(pattern, 4 if directory else -4)
        key = rol(key, -pattern if directory else pattern)
    return result


def build_tree(names, wide):
    tree = {}
    for i, name in enumerate(names):
        node = tree
        for letter in name:
            node = node.setdefault(letter, {})
        node[0] = i

    def layout(node):
        index = bytearray(1 + (5 if wide else 3) * len(node))
        index[0] = len(node)
        cursor = 1
        for letter, child in node.items():
            size = 4 if wide else 2
            index[cursor] = letter
            after = cursor + 1 + size
            delta = len(index) - after if letter else child
            index[cursor + 1:after] = delta.to_bytes(size, 'little')
            cursor = after
            if letter:
                index += layout(child)
        return index

    return layout(tree)


def make_epk(leaf, flags, entries, prefix=b'', wide=False):
    secure_index = bool(flags >> 4)
    alignment = 2048 if flags & 1 else 1
    arc_key, index_key = 0xa6bd375e, 0x375d916b
    names = [name.encode('cp932') + b'\0' for name, _, _ in entries]
    if secure_index:
        label = Path(leaf).stem.upper().encode('cp932')
        for left, right in zip(label, reversed(label)):
            arc_key = rol(arc_key ^ right, -8)
            index_key = rol(index_key ^ left, 8)
        tree = build_tree([n[:-1] for n in names], wide)
        index = bytearray(pack('IB', len(entries), len(prefix)) + prefix +
                          pack('BI', int(wide), len(tree)) + tree)
        size = len(index) + len(entries) * 12
    else:
        index = bytearray(pack('I', len(entries)))
        size = 4 + sum(13 + len(n) for n in names)
    data_start = ((8 + size + alignment - 1) // alignment) * alignment
    body = bytearray()
    for name, (_, desired, compressed) in zip(names, entries):
        stored = bytearray(desired)
        if secure_index and prefix:
            assert stored.startswith(prefix)
            stored[:len(prefix)] = bytes([0x7e]) * len(prefix)
        if secure_index and flags & 8:
            stored[:16] = xor_words(stored[:16], arc_key, False)
        if secure_index and flags & 4:
            stored = bytearray(((x << 4 | x >> 4) & 255) ^ 0xd9 for x in stored)
        if compressed:
            stored = lzss(list(stored))
        padded_length = ((len(stored) + alignment - 1) // alignment) * alignment
        if not secure_index:
            index += bytes([len(name)]) + name
        index += pack('III', (data_start + len(body)) // alignment,
                      padded_length // alignment, len(desired) if compressed else 0)
        body += stored.ljust(padded_length, b'\0')
    index = index.ljust(data_start - 8, b'\0')
    stored_index_size = (data_start // alignment if alignment != 1 else size if secure_index else 8 + size)
    if secure_index:
        index = xor_words(index, index_key, True)
        stored_index_size ^= index_key
    return b'EPK' + bytes([flags]) + pack('I', stored_index_size) + index + body


def vav_mask(data, stride, version):
    if stride:
        return data[:stride] + bytes(a ^ b for a, b in zip(data[stride:], data))
    if version == 100:
        return bytes([data[0] ^ 0x55]) + data[1:]
    return bytes(value ^ 0x55 for value in data)


def vav_huffman(data):
    frequencies = Counter(data)
    counts = [min(frequencies[i], 255) for i in range(256)]
    header = bytes(weight ^ 0x55 for weight in counts)
    queue = [(weight, i, i) for i, weight in enumerate(counts + [1]) if weight]
    next_id = 257
    while len(queue) > 1:
        chosen = []
        limit = 65536
        for item in queue:
            if item[0] < limit:
                if len(chosen) >= 2:
                    chosen.pop(0)
                chosen.append(item)
                if len(chosen) == 2:
                    limit = chosen[0][0]
        right, left = chosen
        queue.remove(left)
        queue.remove(right)
        queue.append((left[0] + right[0], next_id, (left[2], right[2])))
        next_id += 1

    codes = {}

    def walk(tree, prefix):
        if isinstance(tree, int):
            codes[tree] = prefix
        else:
            walk(tree[0], prefix + '0')
            walk(tree[1], prefix + '1')

    walk(queue[0][2], '')
    payload = ''.join(codes[value] for value in data) + codes[256]
    payload += '0' * (-len(payload) % 8)
    return header + bytes(int(payload[i:i + 8], 2) for i in range(0, len(payload), 8))


def make_vav(version, entries, index_at_end=False):
    name_size = 16 if version == 100 else 32
    position = 16 if index_at_end else 16 + len(entries) * (name_size + 24)
    body = bytearray()
    index = bytearray()
    for name, desired, flags in entries:
        payload = vav_mask(desired, flags & 15, version)
        if flags & 0x10:
            first = len(b'Heading\r\n')
            repeated = 80
            assert payload[first:first + repeated] == payload[first:first + 1] * repeated
            last = payload[first + repeated:]
            payload = bytes([first]) + payload[:first] + bytes([128 + repeated, payload[first], len(last)]) + last
        if flags & 0x80:
            payload = vav_huffman(payload)
        index += pack(f'{name_size}sIIII8x', name.encode('cp932'), len(payload),
                      len(desired), position + len(body), flags)
        body += payload
    index_at = position + len(body) if index_at_end else 16
    header = b'vav\0' + pack('III', version, len(entries), index_at)
    return header + (body + index if index_at_end else index + body)


def pcm(length):
    sample = bytes.fromhex('0100 f400 23ff 8a01')
    return (sample * ((length + len(sample) - 1) // len(sample)))[:length]


WAVEFMT = pack('HHIIHH', 1, 1, 8000, 16000, 2, 16)


def wave(data):
    return b'RIFF' + pack('I', 36 + len(data)) + b'WAVEfmt ' + pack('I', 16) + WAVEFMT + b'data' + pack('I', len(data)) + data


def make_cmb(offsets):
    result = bytearray()
    rows = []
    for i, (start, end) in enumerate(zip(offsets, offsets[1:])):
        length = end - start
        name = f'{i:05d}'
        if i == 1:
            assert length == 0x2e36  # second member of the small numbered volume
            pixels = bytes.fromhex('4793bfff 0176ef55') + bytes(4 * 2627 - 8)
            plain = b'BPD\0' + pack('HH', 1, 2627) + pixels
            stored = pack('I', len(plain)) + lzss([*plain[:-6], (0, 6)])
            rows.append(row(name + '.bpd', plain, IMAGE, expectedRefPixels=digest(pixels).lower()))
        else:
            data = pcm(length - 24)
            stored = pack('II', len(data), 16) + WAVEFMT + data
            rows.append(row(name, stored, '其他音频'))
        assert len(stored) == length
        result += stored
    return result, rows


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, leaf, data, rows, variant):
        key = 'lg' + str(len(cases) + 1).zfill(3)
        source = Path(key) / leaf
        target = root / '构造输入' / source
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        cases.append(dict(id=key, tag=tag, owner=OWNERS[tag], sample='构造文件', variant=variant,
                          source=source.as_posix(), sourceSha256=digest(data), rows=rows))
        return data

    script = b'[Profile]\r\n' + bytes(48) + b'Key=9\r\n'
    text = b'Text states.\r\n'*7
    regular = [('設定.txt', script, False), ('notes.txt', text, True)]
    emit('EPK/Ellefin', 'assets.epk', make_epk('assets.epk', 0x02, regular),
         [row(name, data) for name, data, _ in regular], '普通目录，未压缩和 LZSS 条目')
    aligned = [('large.txt', script.ljust(2048, b' '), False)]
    emit('EPK/Ellefin', 'assets.epk', make_epk('assets.epk', 0x03, aligned),
         [row(n, d) for n, d, _ in aligned], '2048 字节单位的目录大小与成员范围')
    trie = [('notes.txt', b'MSG!'+text, False), ('notice.txt', b'MSG!'+script, True)]
    encrypted = emit('EPK/Ellefin', '設定.epk', make_epk('設定.epk', 0x12, trie, b'MSG!'),
                     [row(n, d) for n, d, _ in trie], '文件基名派生参数、窄索引分支与前缀')
    emit('EPK/Ellefin', 'assets.epk', make_epk('assets.epk', 0x1e, trie, b'MSG!', True),
         [row(n, d) for n, d, _ in trie], '宽索引分支、整条目和开头的逆变换')
    secured_aligned = [('notes.txt', b'MSG!'+text, True)]
    emit('EPK/Ellefin', 'assets.epk', make_epk('assets.epk', 0x1f, secured_aligned, b'MSG!', True),
         [row(n, d) for n, d, _ in secured_aligned], '扇区对齐的加密索引与填充 LZSS 条目')

    repeated = b'Heading\r\n' + b'Z'*80 + b'\r\nEnd.'
    vav = emit('PAK/vav', 'assets.pak', make_vav(100, [('notes.txt', text, 0), ('other.txt', script, 5)]),
               [row('notes.txt', text), row('other.txt', script)], '版本 100 的首字节和周期处理')
    emit('PAK/vav', 'assets.pak', make_vav(200, [('議事録.txt', text, 0x84), ('other.txt', repeated, 0x10)], True),
         [row('議事録.txt', text), row('other.txt', repeated)], '版本 200 的 Huffman 或 RLE，目录位于末尾')
    emit('PAK/vav', 'assets.pak', make_vav(201, [('notes.txt', repeated, 0x90), ('other.txt', script, 0)]),
         [row('notes.txt', repeated), row('other.txt', script)], '版本 201 的两层解压与整条目逆变换')
    voice = wave(pcm(512))
    emit('PAK/vav', 'voice.pak', make_vav(201, [('sound.wav', voice, 0)]),
         [row('sound.wav', voice, '语音')], '语音封包角色')

    offsets = [0, 0x4581c, 0x48652, 0x5906c, 0x74888]
    cmb, rows = make_cmb(offsets)
    emit('CMB', '7.cmb', cmb, rows, '固定卷索引，LZSS BPD 与无容器 PCM')

    malformed = [
        ('EPK/Ellefin', 'wrong-stem.epk', encrypted),
        ('EPK/Ellefin', 'truncated.epk', b'EPK\x02' + pack('I', 30) + bytes(4)),
        ('PAK/vav', 'wrong.pak', vav[:4] + pack('I', 202) + vav[8:]),
        ('PAK/vav', 'truncated.pak', vav[:30]),
        ('CMB', '7.cmb', bytes(offsets[-1])),
        ('CMB', '7.cmb', cmb[:-1]),
    ]
    negatives = []
    for number, (tag, filename, data) in enumerate(malformed, 1):
        relative = Path(f'bad{number:03d}') / filename
        dest = root / '反例' / relative
        dest.parent.mkdir(parents=True, exist_ok=True)
        dest.write_bytes(data)
        negatives.append(dict(tag=tag, owner=OWNERS[tag], source=relative.as_posix()))
    dump(root / '构造样本期望.json', cases)
    dump(root / '反例期望.json', negatives)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=('offsets', 'create', 'baseline', 'verify'))
    parser.add_argument('root', type=Path)
    parser.add_argument('output', type=Path, nargs='?')
    parser.add_argument('command', nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if args.action == 'offsets':
        export_offsets(args.root, args.output)
    elif args.action == 'create':
        create(args.root)
    else:
        command = args.command[1:] if args.command[0] == '--' else args.command
        verify(args.root, args.output, command, args.action == 'baseline', 'PcLegacyArchiveReaders.cs')
