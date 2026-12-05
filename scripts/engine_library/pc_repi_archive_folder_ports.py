"""Construct and verify the Littlewitch RepiPack DAT v2, v3 and v5 reader."""

import argparse
from base64 import b64decode
from hashlib import md5
from pathlib import Path
import random

from pc_archive_folder_ports import IMAGE, digest, dump, make_png, pack, read, row, verify
from pc_emon_archive_folder_ports import lzss


TAG = 'DAT/RepiPack'
OWNER = 'ArcFormats|GameRes.Formats.Littlewitch.DatOpener'


def word_transform(plain, seed, key):
    result = bytearray(plain)
    for at in range(0, len(plain) - 3, 4):
        decoded = int.from_bytes(plain[at:at + 4], 'little')
        result[at:at + 4] = pack('I', decoded ^ key)
        rotated = (decoded << 16 | decoded >> 16) & 0xffffffff
        key = (key + (rotated ^ seed)) & 0xffffffff
    return result


def rotate_columns(data, key):
    return bytes(((value ^ key) << 2 | (value ^ key) >> 6) & 255 for value in data)


def name_hash(name):
    return md5(name.lower().encode('cp932')).digest()


def archive(leaf, version, profile, members, *, invalid_offset=False):
    identifier, seed, key = profile['Key']
    archive_name = leaf.encode('cp932')
    name_field = pack('I', identifier ^ int.from_bytes(archive_name[:4], 'little')) + b'abcdefghijk'
    header = b'RepiPack' + pack('II', version, len(name_field)) + name_field + pack('I', len(members))
    index, data = bytearray(), bytearray()
    body_start = len(header) + (0x20 if version == 5 else 0x50) * len(members)
    for name, payload, expanded, mode in members:
        offset = 12 if invalid_offset else body_start + len(data)
        if version == 5:
            identifier = name if isinstance(name, bytes) else name_hash(name)
            row_bytes = identifier + pack('III4x', offset, len(payload), expanded)
            if isinstance(mode, bytes):
                length = min(len(payload), len(mode))
                payload = bytes(payload[i] ^ mode[i] for i in range(length)) + payload[length:]
        else:
            filename = name.encode('cp932')
            row_bytes = pack('64sIIIi', filename, offset, expanded, len(payload), -1 if isinstance(mode, bytes) else mode)
            if mode == 1:
                payload = word_transform(payload, seed, key)
            elif mode == 2:
                payload = rotate_columns(payload, key & 255)
            elif isinstance(mode, bytes):
                length = min(len(payload), len(mode))
                payload = bytes(payload[i] ^ mode[i] for i in range(length)) + payload[length:]
        index += word_transform(row_bytes, seed, key)
        data += payload
    return header + index + data


def create(root, profiles, v5_members):
    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(leaf, version, profile, members, expected, variant):
        key = 'lw' + str(len(cases) + 1).zfill(3)
        source = Path(key) / leaf
        target = root / '构造输入' / source
        target.parent.mkdir(parents=True, exist_ok=True)
        data = archive(leaf, version, profile, members)
        target.write_bytes(data)
        cases.append(dict(id=key, tag=TAG, owner=OWNER, sample='构造文件', variant=variant,
                          source=source.as_posix(), sourceSha256=digest(data), rows=expected))
        return data

    keyword = b'new scene.'
    clear = b'Non-encrypted entry.\r\n'
    mode1 = b'The seed changes each word.\r\n'
    mode2 = b'We turn once.\r\n'
    compressed = lzss([*keyword, (4096 - 18, len(keyword)), 13, 10])
    expanded = keyword * 2 + b'\r\n'
    assert len(compressed) != len(expanded)

    first, second = [item['Name'] for item in v5_members]
    first_pad, second_pad = [b64decode(item['Key']) for item in v5_members]
    large = make_png(52, 8, random.Random(91).randbytes(52 * 8 * 4))
    assert len(large) > 1024
    pixels = bytes.fromhex('55dd99ff 118affbb')
    tiny = make_png(2, 1, pixels)
    compressed_png = lzss(list(tiny))
    assert len(compressed_png) != len(tiny)
    unknown = bytes.fromhex('01024556788999aab123456789abcdef')
    unknown_bytes = b'\x16 anonymous member stored bytes'

    for number, profile in enumerate(profiles):
        title = profile['Title']
        version = (2, 3, 5)[number % 3]
        leaf = f'資料{number + 10}.dat'
        if version == 5:
            members = [(first, large, len(large), first_pad), (second, compressed_png, len(tiny), second_pad),
                       (unknown, unknown_bytes, 160, None)]
            expected = [row(first, large, IMAGE), row(second, tiny, IMAGE), row(unknown.hex(), unknown_bytes, '其他资源')]
            description = f'版本 5，已知名称、MD5 连续状态、前 1024 字节变换、LZSS 及匿名数据 {title}'
        else:
            members = [('台本.txt', clear, len(clear), 0), ('words.txt', mode1, len(mode1), 1), ('rot.txt', mode2, len(mode2), 2),
                       ('packed.txt', compressed, len(expanded), 2)]
            expected = [row('台本.txt', clear), row('words.txt', mode1), row('rot.txt', mode2), row('packed.txt', expanded)]
            description = f'版本 {version}，目录和三种载荷模式及 LZSS {title}'
            if number == 0:
                members.append((first, large, len(large), first_pad))
                expected.append(row(first, large, IMAGE))
                description += '，另含旧目录中的 MD5 前缀模式'
        emit(leaf, version, profile, members, expected, description)
    dump(root / '构造样本期望.json', cases)

    leaf = 'point.dat'
    samples = [('copy.dat', archive(leaf, 2, profiles[0], [('guard.txt', clear, len(clear), 0)])),
               (leaf, archive(leaf, 2, profiles[0], [('guard.txt', clear, len(clear), 0)], invalid_offset=True)),
               (leaf, archive(leaf, 2, profiles[0], [('guard.txt', clear, len(clear), 0)])[:-1]),
               (leaf, b'RepiPack' + pack('II', 4, 0) + bytes(19))]
    negatives = []
    for n, (filename, data) in enumerate(samples, 1):
        rel = Path(f'bad{n:03d}') / filename
        target = root / '反例' / rel
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        negatives.append(dict(tag=TAG, owner=OWNER, source=rel.as_posix()))
    dump(root / '反例期望.json', negatives)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=('create', 'baseline', 'verify'))
    parser.add_argument('root', type=Path)
    parser.add_argument('output', type=Path, nargs='?')
    parser.add_argument('command', nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if args.action == 'create':
        profiles = args.output or Path(__file__).parent / 'repi'
        create(args.root, read(profiles / 'RepiProfiles.json'), read(profiles / 'RepiFixtureMembers.json'))
    else:
        command = args.command[1:] if args.command[0] == '--' else args.command
        verify(args.root, args.output, command, args.action == 'baseline', 'LittlewitchArchiveReaders.cs')
