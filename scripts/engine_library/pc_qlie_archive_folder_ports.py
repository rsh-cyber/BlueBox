"""Construct and verify QLIE PACK 1.x through 3.1."""

import argparse
from base64 import b64decode
from pathlib import Path
import struct

from pc_archive_folder_ports import IMAGE, digest, dump, make_png, pack, read, row, verify
from pc_neko_archive_folder_ports import lanes


OWNER = 'ArcFormats|GameRes.Formats.Qlie.PackOpener'
U32 = 0xffffffff


def shift_dwords(value):
    return ((value << 1) & U32) | (((value >> 32) << 1 & U32) << 32)


def sample_arckey(storage, unicode):
    factor = 0xa35793a7a35793a7 if unicode else 0x0307030703070307
    h = key = 0
    for word, in struct.iter_unpack('<Q', storage[:256]):
        h = lanes(h, factor, 16, True)
        key = lanes(key, word ^ h, 16, True)
        if unicode:
            first, second = key & U32, key >> 32
            key = (((first << 3) | (first >> 29)) & U32) | ((((second << 3) | (second >> 29)) & U32) << 32)
    if not unicode:
        return ((key ^ (key >> 32)) & 0xfffffff)
    a, b, c, d = struct.unpack('<hhhh', pack('Q', key))
    return (a * c + b * d) & 0xfffffff


def enc_name(name, mode, key):
    if mode == '31':
        raw = name.encode('utf-16-le')
        count = len(raw) // 2
        h = ((count * count) ^ count ^ 0x3e13 ^ (key >> 16) ^ key) & 65535
        state = h
        out = bytearray()
        for i, (value,) in enumerate(struct.iter_unpack('<H', raw)):
            state = (h + i + state * 8) & 65535
            out += pack('H', value ^ state)
        return count, out
    raw = name.encode('cp932')
    mask = key ^ 0x3e
    if mode != '1':
        mask += len(raw)
    return len(raw), bytes(value ^ ((((i + 1) ^ mask) + i + 1) & 255) for i, value in enumerate(raw))


def change_name_to_force_v2():
    options = 'abcdefghijklmnopqrstuvwxyz0123456789_-'
    for size in range(5, 90):
        base = 'a' * (size - 4) + '.txt'
        _, old = enc_name(base, '1', 0xc4)
        _, alternate = enc_name(base, '2', 0xc4)
        for i in range(size - 4):
            difference = old[i] ^ alternate[i]
            value = next((char for char in options if (ord(char) ^ difference) in (0x22, 0x3c, 0x3e, 0x7c)), None)
            if value is not None:
                return base[:i] + value + base[i + 1:]
    raise ValueError('No Windows-invalid V1 decoding found')


def classic_payload(data, mode, key):
    state = 0xa73c5f9da73c5f9d
    prev = (((0 if mode == '1' else len(data)) + key) & U32) ^ 0xfec9753e
    prev |= prev << 32
    out = bytearray()
    aligned = len(data) & ~7
    for block, in struct.iter_unpack('<Q', data[:aligned]):
        state = lanes(state, 0xce24f523ce24f523, 32, True) ^ prev
        out += pack('Q', block ^ state)
        prev = block
    return out + data[aligned:]


class QlieTwist:
    def __init__(self, seed, *keys):
        self.state = [seed]
        for i in range(1, 64):
            prev = self.state[-1]
            self.state.append((0x6611bc19 * (prev ^ (prev >> 30)) + i) & U32)
        for key in keys:
            for i, (word,) in zip(range(64), struct.iter_unpack('<I', key[:len(key) & ~3])):
                self.state[i] ^= word
        self.index = 64

    def take(self):
        s = self.state
        if self.index == len(s):
            for i in range(64):
                j = (i + 1) % 64
                mix = (s[i] & 0x80000000) | ((s[j] & 0x7fffffff) >> 1)
                last = s[62] if i == 63 else s[j]
                s[i] = s[(i + 39) % 64] ^ mix ^ (0x9908b0df if last & 1 else 0)
            self.index = 0
        value = s[self.index]
        self.index += 1
        value ^= value >> 11
        value ^= (value << 7) & 0x9c4f88e3
        value ^= (value << 15) & 0xe7f70000
        return value ^ value >> 18

    def word(self):
        return self.take() | self.take() << 32


def advance_key(data, mixer):
    out = bytearray()
    try:
        state = next(mixer)
    except StopIteration:
        return data
    aligned = len(data) & ~7
    for clear, in struct.iter_unpack('<Q', data[:aligned]):
        pattern = mixer.send(state)
        out += pack('Q', clear ^ pattern)
        state = lanes(shift_dwords(lanes(pattern, clear, 8, True) ^ clear), clear, 16, True)
    return out + data[aligned:]


def stepping(initial, keys):
    for index, token in enumerate(keys):
        if index == 0:
            state = yield initial
        state = yield lanes(state ^ token, token, 32, True)


def table(key, factor):
    words = []
    for _ in range(32):
        value = factor * (key ^ factor)
        key = (value + (value >> 32)) & U32
        words.append(key)
    return words


def encrypt31(data, name, key, method, file_key):
    length = len(data)
    units = [value for value, in struct.iter_unpack('<H', name.encode('utf-16-le'))]
    h, seed, multiply, constant = (0x85f532, 0x33f641, 7, 0x8f32dc) if method == 1 else (0x86f7e2, 0x4437f1, 13, 0x56e213)
    for i, value in enumerate(units):
        h = (h + (value << (i & 7))) & U32
        seed ^= h
    seed = (seed + (key ^ (multiply * (length & 0xffffff) + length + h + (h ^ length ^ constant)))) & U32
    words = table((multiply + (2 if method == 1 else 0)) * (seed & 0xffffff),
                  0x8df21431 if method == 1 else 0x8a77f473)
    paired = [words[i] | words[i + 1] << 32 for i in range(0, len(words), 2)]
    if method == 1:
        start = words[13] & 15
        keys = (paired[(start + i) & 15] for i in range(length // 8))
    else:
        extra = bytearray(pack('256I', *[((i + 7) * (i + 3) * (1 if i % 3 == 0 else -1)) & U32 for i in range(256)]))
        if file_key and len(file_key) >= 128:
            pos, stride = file_key[49] % 73 + 128, file_key[79] % 7 + 7
            for i in range(len(extra)):
                pos = (pos + stride) % len(file_key)
                extra[i] ^= file_key[pos]
        start = (8 * (words[8] & 13)) & 127
        points = ((start + i) & 127 for i in range(length // 8))
        keys = (paired[index & 15] ^ struct.unpack_from('<Q', extra, index * 8)[0] for index in points)
    return advance_key(data, stepping(paired[3], keys))


def encrypt30(data, name, key, file_key, game_key):
    length = len(data)
    if file_key is None or game_key == b'':
        return classic_payload(data, '2', key)
    h, seed = 0x85f532, 0x33f641
    for i, value in enumerate(name.encode('cp932')):
        h += (i & 255) * value
        seed ^= h
    seed += key ^ (7 * (length & 0xffffff) + length + h + (h ^ length ^ 0x8f32dc))
    seed = 9 * (seed & 0xffffff)
    if game_key is not None:
        seed ^= 0x453a
    p = QlieTwist(seed, file_key, game_key or b'')
    words = [p.word() for _ in range(16)]
    for _ in range(9):
        p.take()
    initial, start = p.word(), p.take() & 15
    keys = (words[(start + i) & 15] for i in range(length // 8))
    return advance_key(data, stepping(initial, keys))


def qlie_sequence(raw, width):
    assert raw.startswith(b'Hi')
    symbols = b'\0' + raw[2:]
    dictionary = b'\x00Hi\xff\x81\xff'
    return b'1PC\xff' + pack('II', int(width == 2), len(raw)) + dictionary + pack('H' if width == 2 else 'I', len(symbols)) + symbols


def archive(version, mode, with_hash, members, *, file_key=None, game_key=None):
    seed = bytes((i * 19 + (i >> 5) * 43 + 29) & 255 for i in range(1024))
    archive_key = sample_arckey(seed, mode == '31') if version.startswith('3.') else 0
    key_name = archive_key if version.startswith('3.') else 0xc4
    index, body = bytearray(), bytearray()
    running = file_key
    changed = False
    for name, raw, wire, packed, method in members:
        count, bytes_name = enc_name(name, mode, key_name)
        index += pack('H', count) + bytes_name + pack('QIIIi', len(body), len(wire), len(raw), packed, method)
        if with_hash:
            index += pack('I', 0xb176ea2d)
        if method:
            if mode == '31':
                wire = encrypt31(wire, name, archive_key, method, running)
            elif mode == '30':
                wire = encrypt30(wire, name, archive_key, running, game_key)
            else:
                wire = classic_payload(wire, mode, archive_key)
        body += wire
        if file_key is not None and not changed and 'pack_keyfile' in name:
            running, changed = raw, True
    footer = ('FilePackVer' + version).encode() + bytes(2) + pack('IQ', len(members), len(body))
    return body + index + (seed if version.startswith('3.') else b'') + footer


def create(root, profiles):
    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(variant, data, expected, *, file_key=None, profile=None):
        key = 'qli' + str(len(cases) + 1).zfill(3)
        source = Path(key) / 'data.pack'
        target = root / '构造输入' / source
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        details = {}
        if file_key is not None:
            target.with_name('key.fkey').write_bytes(file_key)
            details['fileKeySha256'] = digest(file_key)
        if profile:
            marker = target.with_name(profile['Names'][0])
            marker.write_bytes(b'')
            details['gameMarker'] = marker.name
            details['referenceScheme'] = profile['Title']
        cases.append(dict(id=key, tag='PACK/QLIE', owner=OWNER, sample='构造文件', variant=variant,
                          source=source.as_posix(), sourceSha256=digest(data), rows=expected, **details))
        return data

    text = b'Binary record with a clipped last block.\r\n'
    compressed = b'Hi, dictionary pair expansion.\r\n'
    png = make_png(2, 1, bytes.fromhex('2856adff aff011a5'))
    emit('FilePackVer1.0 原生目录、CP932、旧密钥和 16 位字对计数',
         archive('1.0', '1', False, [('台本.txt', text, text, False, 1),
                                    ('greet.txt', compressed, qlie_sequence(compressed, 2), True, 1)]),
         [row('台本.txt', text), row('greet.txt', compressed)])
    choice = change_name_to_force_v2()
    emit('FilePackVer1.0 无哈希目录采用版本 2 密钥',
         archive('1.0', '2', False, [(choice, text, text, False, 1)]), [row(choice, text)])
    pair = [('song.txt', text, text, False, 1), ('other.txt', compressed, qlie_sequence(compressed, 4), True, 1)]
    emit('FilePackVer1.0 采用完整版本 2 目录（包含哈希字段）',
         archive('1.0', '2', True, pair), [row('song.txt', text), row('other.txt', compressed)])
    emit('FilePackVer2.0 条目、普通 PNG 及未包装压缩标记的兼容回退',
         archive('2.0', '2', True, pair + [('cover.png', png, png, False, 0), ('same.txt', text, text, True, 0)]),
         [row('song.txt', text), row('other.txt', compressed), row('cover.png', png, IMAGE), row('same.txt', text)])
    no_key = emit('FilePackVer3.0 尾部派生、无外置密钥和版本 2 数据变换',
                  archive('3.0', '30', True, pair), [row('song.txt', text), row('other.txt', compressed)])
    file_key = bytes((i * 21 + 31) & 255 for i in range(256))
    next_key = bytes((i * 37 + 71) & 255 for i in range(256))
    both = [('pack_keyfile.bin', next_key, next_key, False, 1), ('derived.txt', text * 16, text * 16, False, 1)]
    emit('FilePackVer3.0 key.fkey、Mersenne 派生及更换包内密钥',
         archive('3.0', '30', True, both, file_key=file_key),
         [row('pack_keyfile.bin', next_key, '其他资源'), row('derived.txt', text * 16)], file_key=file_key)
    unicode = [('背景/色.txt', text, text, False, 1), ('読み📘.txt', compressed, qlie_sequence(compressed, 4), True, 2)]
    emit('FilePackVer3.1 UTF-16 名称与两种方法（无外置密钥）',
         archive('3.1', '31', True, unicode),
         [row('背景/色.txt', text), row('読み📘.txt', compressed)])
    emit('FilePackVer3.1 方法 2 受 key.fkey 及包内密钥影响',
         archive('3.1', '31', True, [(name, raw, wire, packed, 2) for name, raw, wire, packed, _ in both], file_key=file_key),
         [row('pack_keyfile.bin', next_key, '其他资源'), row('derived.txt', text * 16)], file_key=file_key)

    for profile in profiles:
        key = b64decode(profile['Key']) if profile['Key'] is not None else None
        emit(f"FilePackVer3.0 关联方案 {profile['Title']}", archive('3.0', '30', True, pair, file_key=file_key, game_key=key),
             [row('song.txt', text), row('other.txt', compressed)], file_key=file_key, profile=profile)
    dump(root / '构造样本期望.json', cases)

    corrupt = no_key[:-8] + pack('Q', len(no_key) + 99)
    samples = [corrupt, no_key[:-12], no_key[:-12] + pack('IQ', 50000, len(no_key) - 44)]
    negatives = []
    for n, data in enumerate(samples, 1):
        relative = Path(f'bad{n:03d}') / 'broken.pack'
        target = root / '反例' / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        negatives.append(dict(tag='PACK/QLIE', owner=OWNER, source=relative.as_posix()))
    dump(root / '反例期望.json', negatives)


def verify_keys(root, output):
    for case in read(root / '构造样本期望.json'):
        if not case.get('fileKeySha256'):
            continue
        source = (root / '构造输入' / case['source']).with_name('key.fkey').resolve()
        fingerprints = read(output / case['id'] / 'bluebox.project.json')['sourceFingerprints']
        actual = {Path(name).resolve(): sha for name, sha in fingerprints.items()}
        assert actual[source] == case['fileKeySha256'] == digest(source.read_bytes())
        if marker := case.get('gameMarker'):
            path = source.with_name(marker)
            assert actual[path] == digest(path.read_bytes())


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=('create', 'baseline', 'verify'))
    parser.add_argument('root', type=Path)
    parser.add_argument('output', type=Path, nargs='?')
    parser.add_argument('command', nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if args.action == 'create':
        create(args.root, read(args.output or Path(__file__).parent / 'qlie' / 'QlieGameProfiles.json'))
    else:
        command = args.command[1:] if args.command[0] == '--' else args.command
        verify(args.root, args.output, command, args.action == 'baseline', 'QliePackArchives.cs')
        if args.action == 'verify':
            verify_keys(args.root, args.output)
