"""Construct and verify Entis NOA directories and member ciphers."""

import argparse
from pathlib import Path
import zlib

from pc_archive_folder_ports import IMAGE, digest, dump, make_png, pack, read, row, verify


OWNER = 'ArcFormats|GameRes.Formats.Entis.NoaOpener'
RAW, NEMESIS, SIMPLE, BSHF = 0, 0x80000010, 0x20000000, 0x40000000


def section(name, data):
    assert len(name) == 8
    return name + pack('Q', len(data)) + data


def index(entries):
    rows = []
    for name, data, expected_size, attr, encryption, extra in entries:
        encoded_name = name.encode('cp932') + b'\x00'
        prefix = pack('QII', expected_size, attr, encryption)
        suffix = pack('QI', 0, len(extra)) + extra + pack('I', len(encoded_name)) + encoded_name
        rows.append((prefix, suffix, section(b'FileData', data)))
    cursor = 20 + sum(len(prefix) + 8 + len(suffix) for prefix, suffix, _ in rows)
    fields, payloads = bytearray(pack('I', len(rows))), bytearray()
    for prefix, suffix, payload in rows:
        fields += prefix + pack('Q', cursor + len(payloads)) + suffix
        payloads += payload
    return section(b'DirEntry', fields) + payloads


def archive(entries, *, vista=False, old=False):
    magic = b'VIST\x1a' if vista else b'Entis\x1a'
    description = b'EMSAC-Binary Archive' if old else b'Entis GLS Archive'
    header = magic.ljust(8, b'\x00') + pack('I', 0x02000400) + bytes(4) + description.ljust(48, b'\x00')
    return header + index(entries)


def simple_crypt(data, password, extra):
    raw = password.encode('utf-8')
    multiplier = extra ^ zlib.crc32(raw)
    inverse = pow(multiplier, -1, 2**32)
    transformed = bytes((~value ^ (~value * 7)) & 255 for value in raw)
    words = [int.from_bytes(transformed[i:i + 4], 'little') for i in range(0, len(transformed) - 3, 4)]
    result = bytearray()
    for pos in range(0, len(data), 4):
        value = int.from_bytes(data[pos:pos + 4], 'little')
        result += pack('I', ((value ^ words[pos // 4 % len(words)]) * inverse) % 2**32)
    return result


def bshf(data, passphrase):
    phrase = bytearray(passphrase.encode('ascii', 'replace'))
    if len(phrase) < 32:
        phrase.append(0x1b)
        seed_length = len(phrase)
        for i in range(len(phrase), 32):
            phrase.append((phrase[i % seed_length] + phrase[-1]) & 255)
    assert len(data) % 32 == 28
    data += bytes(4)
    result = bytearray(len(data))
    for at in range(0, len(data), 32):
        bit = 0
        used = bytearray(32)
        for source_bit in range(256):
            bit = (bit + phrase[(at // 32 + source_bit) % len(phrase)]) & 255
            offset, shift = bit // 8, bit % 8
            while used[offset] == 255:
                bit = (bit + 8) & 255
                offset = bit // 8
            mask = 128 >> shift
            while used[offset] & mask:
                bit += 1
                mask >>= 1
                if not mask:
                    bit = (bit + 8) & 255
                    offset, mask = bit // 8, 128
            used[offset] |= mask
            if data[at + offset] & mask:
                result[at + source_bit // 8] |= 128 >> (source_bit % 8)
    return bytes(result)


def create(root, profiles):
    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(leaf, data, expected, variant, **options):
        key = 'noa' + str(len(cases) + 1).zfill(3)
        source = Path(key) / leaf
        target = root / '构造输入' / source
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        if marker := options.get('gameMarker'):
            target.with_name(marker).write_bytes(b'')
        cases.append(dict(id=key, tag='NOA', owner=OWNER, sample='构造文件', variant=variant,
                          source=source.as_posix(), sourceSha256=digest(data), rows=expected, **options))
        return data

    line = 'Entis sample archives.\r\n'.encode()
    png = make_png(2, 2, bytes.fromhex('11ccee77 8011f3dc a5b055ab 11111aff'))
    text = b'Fixture\x00Output'
    text += b' ' * ((28 - len(png) - 12 - len(text)) % 32)
    chunk = len(text).to_bytes(4, 'big') + b'tEXt' + text + zlib.crc32(b'tEXt' + text).to_bytes(4, 'big')
    png = png[:-12] + chunk + png[-12:]
    child = index([('雪.png', png, len(png), 0, RAW, b'')])
    old_entries = [('台本.txt', line, len(line), 0, RAW, b'attr'),
                   ('挿絵', child, 0, 0x10, RAW, b''),
                   ('short.txt', b'abcd', 4, 0, RAW, b''),
                   ('end', b'', 0, 0x20, RAW, b'')]
    nested = emit('nested.noa', archive(old_entries, old=True),
                  [row('台本.txt', line), row('挿絵/雪.png', png, IMAGE), row('short.txt', b'')],
                  'EMSAC 层次目录，CP932 文件名、附加字段和短记录')
    emit('alternate.rsa', archive([('summary.txt', line, len(line), 0, RAW, b'')], vista=True),
         [row('summary.txt', line)], 'VIST 签名和 RSA 扩展名')
    for title, leaf, cipher, use_alias in [
            ('Hoshi no Ne Sanctuary', 'snctsys.noa', BSHF, False),
            ('Manin Chijo Densha', 'd03.dat', BSHF, False),
            ('PRIMAL×HEARTS', 'pmhtsys.noa', SIMPLE, False),
            ('Chanter -Kimi no Uta ga Todoitara-', 'sys_2.noa', SIMPLE, True)]:
        scheme = next(item for item in profiles if item['Title'] == title)
        password = scheme['Passwords'][leaf]
        assert len(password.encode()) >= 4
        data = line if use_alias else png
        name = 'notes.txt' if use_alias else 'cover.png'
        category = '脚本与配置' if use_alias else IMAGE
        if cipher == BSHF:
            padded = data
            stored = bshf(padded, password)
            extra = b''
        else:
            padded = data + bytes((-len(data)) % 4)
            multiplier = 0x6e31d815 ^ zlib.crc32(password.encode())
            stored = simple_crypt(padded, password, multiplier)
            extra = pack('II', 0, multiplier)
        options = dict(referenceScheme=title)
        if use_alias:
            options['gameMarker'] = scheme['Names'][0]
        emit(leaf, archive([(name, stored, len(padded), 0, cipher, extra)]),
             [row(name, padded, category)], f'已知方案 {title} 的 {"BSHF" if cipher == BSHF else "SimpleCrypt32"}', **options)
    dump(root / '构造样本期望.json', cases)

    samples = [nested[:80], nested[:-25], nested[:116] + bytes.fromhex('ffffffff') + nested[120:]]
    negatives = []
    for n, data in enumerate(samples, 1):
        relative = Path(f'bad{n:03d}') / 'broken.noa'
        target = root / '反例' / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        negatives.append(dict(tag='NOA', owner=OWNER, source=relative.as_posix()))
    dump(root / '反例期望.json', negatives)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=('create', 'baseline', 'verify'))
    parser.add_argument('root', type=Path)
    parser.add_argument('output', type=Path, nargs='?')
    parser.add_argument('command', nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if args.action == 'create':
        create(args.root, read(args.output or Path(__file__).parent / 'entis' / 'NoaProfiles.json'))
    else:
        command = args.command[1:] if args.command[0] == '--' else args.command
        verify(args.root, args.output, command, args.action == 'baseline', 'EntisArchiveReaders.cs')
