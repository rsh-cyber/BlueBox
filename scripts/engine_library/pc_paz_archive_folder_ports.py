"""Construct and compare Musica PAZ archives with installed schemes."""

import argparse
from base64 import b64decode
from pathlib import Path
import zlib

from pc_archive_folder_ports import IMAGE, digest, dump, make_png, pack, read, row, verify


OWNER = 'ArcFormats|GameRes.Formats.Musica.PazOpener'


def four_octets(data):
    return b''.join(data[i:i + 4][::-1] for i in range(0, len(data), 4))


def blowfish(data, key):
    from cryptography.hazmat.primitives.ciphers import Cipher, modes
    from cryptography.hazmat.decrepit.ciphers.algorithms import Blowfish
    cipher = Cipher(Blowfish(b64decode(key)), modes.ECB()).encryptor()
    return four_octets(cipher.update(four_octets(data)) + cipher.finalize())


def rc4(key, count, skip=0):
    state = list(range(256))
    cursor = 0
    for i in range(256):
        cursor = (cursor + state[i] + key[i % len(key)]) & 255
        state[i], state[cursor] = state[cursor], state[i]
    cursor = other = 0
    stream = bytearray()
    for i in range(-skip, count):
        cursor = (cursor + 1) & 255
        other = (other + state[cursor]) & 255
        state[cursor], state[other] = state[other], state[cursor]
        if i >= 0:
            stream.append(state[(state[cursor] + state[other]) & 255])
    return stream


def xor(data, mask):
    return bytes(value ^ mask[i % len(mask)] for i, value in enumerate(data))


def archive(leaf, scheme, members, *, outer_xor=0x73):
    stem = Path(leaf).stem.lower()
    version = scheme['Version']
    movie = stem == 'mov'
    by_type = scheme['Passwords'] or {}
    keys = scheme['Keys'][stem]
    movie_map = bytes((index * 37 + 12) & 255 for index in range(256)) if movie else b''
    directory = bytearray(pack('I', len(members))) + movie_map
    body = bytearray()
    index_bytes = 4 + len(movie_map) + sum(25 + len(name.encode('cp932')) for name, _, _ in members)
    index_bytes = (index_bytes + 7) & ~7
    start = (32 if version else 0) + 4 + index_bytes
    for name, plain, packed in members:
        wire = zlib.compress(plain) if packed else plain
        stored = len(wire)
        wire += bytes((-len(wire)) % 8)
        size = len(wire)
        directory += name.encode('cp932') + b'\x00' + pack('QIIII', start + len(body), len(plain), stored, size, packed)
        if movie and version == 0:
            wire = bytes(movie_map[byte] for byte in wire)
        elif movie:
            key = f'{name.lower()} {len(plain):08X} '.encode('cp932')
            key = xor(movie_map, key)
            wire = xor(wire, rc4(key, min(65536, size)))
        else:
            password = by_type.get(Path(name).suffix[1:], '') if not packed and version else ''
            if password:
                key = f'{name.lower()} {len(plain):08X} {password}'.encode('cp932')
                skip = (zlib.crc32(key) >> 12) & 255 if version >= 2 else 0
                wire = xor(wire, rc4(key, size, skip))
            wire = blowfish(wire, keys['Data'])
        body += xor(wire, bytes((outer_xor,)))
    directory += bytes(index_bytes - len(directory))
    prefix = (pack('I', scheme['Signature'] or 0x50515aa1) + bytes(28)) if version else b''
    marker = pack('I', index_bytes ^ (outer_xor * 0x01010101))
    return prefix + marker + xor(blowfish(directory, keys['Index']), bytes((outer_xor,))) + body, start


def create(root, profiles):
    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(leaf, archive_data, expected, scheme, variant, split=()):
        data, start = archive_data
        key = 'paz' + str(len(cases) + 1).zfill(3)
        relative = Path(key) / leaf
        target = root / '构造输入' / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        cut = [0] + [start + point for point in split] + [len(data)]
        body = data[cut[0]:cut[1]]
        target.write_bytes(body)
        part_refs = {}
        for at, (first, last) in enumerate(zip(cut[1:], cut[2:])):
            suffix = chr(65 + at)
            contents = data[first:last]
            Path(str(target) + suffix).write_bytes(contents)
            part_refs[suffix] = digest(contents)
        options = dict(referenceScheme=scheme['Title']) if scheme['Title'] else {}
        if part_refs:
            options['parts'] = list(part_refs)
            options['partHashes'] = part_refs
        cases.append(dict(id=key, owner=OWNER, tag='PAZ', sample='构造文件', variant=variant,
                          source=relative.as_posix(), sourceSha256=digest(body), rows=expected, **options))
        return body

    by_title = {profile['Title']: profile for profile in profiles if profile['Title']}
    slot = next(profile for profile in profiles if profile['Signature'] == 0x858f8493)
    zero, one = by_title['Angle Type'], by_title['eden*']
    text = b'One marked line.\r\n'
    png = make_png(2, 1, bytes.fromhex('99888875 ffbbaa43'))
    first = emit('scr.paz', archive('scr.paz', zero, [('dialog/台本.txt', text, False), ('packed.txt', text * 32, True)],
                                    outer_xor=0),
                 [row('dialog/台本.txt', text), row('packed.txt', text * 32)], zero,
                 '版本 0、Blowfish 目录与数据、原样文件与 Zlib')

    emit('bg.paz', archive('bg.paz', one, [('cover.png', png, False)]),
         [row('cover.png', png, IMAGE)], one, '版本 1、字节掩码及按类型使用 RC4，跨 PAZA/PAZB 数据',
         split=(13, 43))
    emit('bg.paz', archive('bg.paz', slot, [('cover.png', png, False), ('notes.txt', text * 23, True)]),
         [row('cover.png', png, IMAGE), row('notes.txt', text * 23)], slot,
         '版本 2 签名表直配、基于 CRC 的 RC4 跳步及压缩脚本')
    emit('mov.paz', archive('mov.paz', zero, [('cover.png', png, False)], outer_xor=0),
         [row('cover.png', png, IMAGE)], zero, '版本 0 影片封包目录及单字节置换')
    movie = b'Frame marker and content.\r\n' * 2600
    emit('mov.paz', archive('mov.paz', one, [('clip.txt', movie, False)]),
         [row('clip.txt', movie)], one, '版本 1 影片封包，独立密钥和跨 65536 字节回绕')
    dump(root / '构造样本期望.json', cases)

    cases_bad = [('scr.paz', first[:-12]), ('bg.paz', pack('I', slot['Signature']) + bytes(29)),
                 ('bg.paz', (root / '构造输入' / cases[1]['source']).read_bytes())]
    negatives = []
    for n, (leaf, data) in enumerate(cases_bad, 1):
        rel = Path(f'bad{n:03d}') / leaf
        target = root / '反例' / rel
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        negatives.append(dict(tag='PAZ', owner=OWNER, source=rel.as_posix()))
    dump(root / '反例期望.json', negatives)


def verify_parts(root, output):
    for case in read(root / '构造样本期望.json'):
        if not case.get('partHashes'):
            continue
        main = root / '构造输入' / case['source']
        fingerprints = read(output / case['id'] / 'bluebox.project.json')['sourceFingerprints']
        actual = {Path(name).resolve(): sha for name, sha in fingerprints.items()}
        for suffix, expected in case['partHashes'].items():
            source = Path(str(main) + suffix).resolve()
            assert expected == actual[source] == digest(source.read_bytes())


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=('create', 'baseline', 'verify'))
    parser.add_argument('root', type=Path)
    parser.add_argument('output', type=Path, nargs='?')
    parser.add_argument('command', nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if args.action == 'create':
        create(args.root, read(args.output or Path(__file__).parent / 'paz' / 'MusicaPazProfiles.json'))
    else:
        command = args.command[1:] if args.command[0] == '--' else args.command
        verify(args.root, args.output, command, args.action == 'baseline', 'MusicaPazArchives.cs')
        if args.action == 'verify':
            verify_parts(args.root, args.output)
