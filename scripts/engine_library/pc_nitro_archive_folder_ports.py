"""Construct and verify NitroPlus NPA, NPA-SG and NPK archives."""

import argparse
from base64 import b64decode
from pathlib import Path
import random
import zlib

from pc_archive_folder_ports import IMAGE, digest, dump, lines, make_png, pack, read, row, run, scan, verify


OWNERS = {
    'NPA': 'ArcFormats|GameRes.Formats.NitroPlus.NpaOpener',
    'NPA-SG': 'ArcFormats|GameRes.Formats.NitroPlus.NpaSteinsGateOpener',
    'NPK': 'ArcFormats|GameRes.Formats.NitroPlus.NpkOpener',
}
SG_MASK = bytes(255 ^ value for value in b'BUCKTICK')


def gate_xor(data):
    return bytes(value ^ SG_MASK[n % len(SG_MASK)] for n, value in enumerate(data))


def gate(members):
    start = 8 + sum(16 + len(name) for name, _ in members)
    index, body = bytearray(pack('i', len(members))), bytearray()
    for name, payload in members:
        index += pack('i', len(name)) + name + pack('IQ', len(payload), start + len(body))
        body += gate_xor(payload)
    return pack('i', len(index)) + gate_xor(index) + body


def signed32(value):
    return (value + 2**31) % 2**32 - 2**31


def npa(members, *, compressed=False, profile=None):
    key1, key2 = 0x4147414e, 0x21214f54
    lamento = profile and profile['Lamento']
    key = signed32(key1 + key2 if lamento else key1 * key2)
    index, payload = bytearray(), bytearray()
    dirs = 0
    if profile:
        inverse = bytearray(256)
        for source, decoded in enumerate(b64decode(profile['Table'])):
            inverse[decoded] = source
    for i, (name, data) in enumerate(members):
        raw = name.encode('cp932')
        key_sum = sum((key >> bits) for bits in (8, 16, 24)) + (key & 255)
        i_sum = sum((i >> bits) for bits in (0, 8, 16, 24))
        coded_name = bytes((value - 0xfc * x + key_sum + i_sum) & 255 for x, value in enumerate(raw))
        index += pack('i', len(raw)) + coded_name
        if data is None:
            dirs += 1
            index += pack('Biiii', 1, dirs, 0, 0, 0)
            continue
        zipped = compressed and not name.endswith('.png')
        stored = bytearray(zlib.compress(data) if zipped else data)
        if profile:
            seed = (profile['NameKey'] - sum(raw)) * len(raw)
            if not lamento:
                seed = (seed + key) * len(data)
            for pos in range(min(len(stored), 4096 + (0 if lamento else len(raw)))):
                stored[pos] = inverse[(stored[pos] + seed + (0 if lamento else pos)) & 255]
        index += pack('BiIII', 0, dirs, len(payload), len(stored), len(data))
        payload += stored
    header = b'NPA\x01' + bytes(3) + pack('iiBBiii8xI', key1, key2, bool(compressed), bool(profile),
                                              len(members), dirs, len(members) - dirs, len(index))
    return header + index + payload


def deflate(data):
    compressor = zlib.compressobj(level=7, wbits=-15)
    return compressor.compress(data) + compressor.flush()


def zstd_rle(data):
    assert 256 <= len(data) <= 65791 and len(set(data)) == 1
    block = ((len(data) << 3) | 3).to_bytes(3, 'little')
    return bytes.fromhex('28 b5 2f fd 60') + pack('H', len(data) - 256) + block + data[:1]


def npk(members, key, version, *, corrupt_offset=False):
    from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes
    from cryptography.hazmat.primitives.padding import PKCS7

    iv = bytes.fromhex('a6 f2 27 c5 43 e6 51 73 56 8d c1 44 e1 ae 31 89')

    def encrypt(data):
        padder = PKCS7(128).padder()
        writer = Cipher(algorithms.AES(key), modes.CBC(iv)).encryptor()
        return writer.update(padder.update(data) + padder.finalize()) + writer.finalize()

    plain_index_size = sum(43 + len(name.encode()) + 20 * len(parts) for name, parts in members)
    packed_index_size = (plain_index_size // 16 + 1) * 16
    start = 32 + packed_index_size
    index, body = bytearray(), bytearray()
    for name, parts in members:
        entry = b''.join(data for data, _ in parts)
        raw_name = name.encode()
        index += pack('BH', 0, len(raw_name)) + raw_name + pack('I', len(entry))
        index += bytes.fromhex(digest(entry)) + pack('i', len(parts))
        for data, codec in parts:
            transformed = codec(data) if codec else data
            encoded = encrypt(transformed)
            index += pack('QIII', 31 if corrupt_offset else start + len(body),
                          len(encoded), len(transformed), len(data))
            body += encoded
    encrypted = encrypt(bytes(index))
    assert len(encrypted) == packed_index_size
    return b'NPK' + str(version).encode() + bytes(4) + iv + pack('iI', len(members), len(encrypted)) + encrypted + body


def create(root, profiles):
    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, leaf, data, members, variant, **options):
        key = 'np' + str(len(cases) + 1).zfill(3)
        source = Path(key) / leaf
        target = root / '构造输入' / source
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        if marker := options.get('gameMarker'):
            target.with_name(marker).write_bytes(b'')
        cases.append(dict(id=key, tag=tag, owner=OWNERS[tag], sample='构造文件', variant=variant,
                          source=source.as_posix(), sourceSha256=digest(data), rows=members, **options))
        return data

    line = b'The first clear scene.\r\n'
    png = make_png(2, 1, bytes.fromhex('0cc033ff 99a0ffff'))
    emit('NPA-SG', 'media.npa', gate([
        (b'doc/note.txt', line), ('物語/台本.txt'.encode('cp932'), line * 2),
        ('画像/雪.png'.encode('utf-16-le'), png),
    ]), [row('doc/note.txt', line), row('物語/台本.txt', line * 2), row('画像/雪.png', png, IMAGE)],
        'ASCII、CP932 及 UTF-16LE 文件名和逐条重置的 XOR')
    emit('NPA', 'plain.npa', npa([('book', None), ('book/台本.txt', line), ('image.png', png)]),
         [row('book/台本.txt', line), row('image.png', png, IMAGE)], '目录行编号与普通字节')
    emit('NPA', 'mixed.npa', npa([('book', None), ('book/text.txt', line * 32), ('image.png', png)], compressed=True),
         [row('book/text.txt', line * 32), row('image.png', png, IMAGE)], 'Zlib 混合保留原始 PNG')

    npa_profiles = profiles['Npa']
    for profile in npa_profiles:
        title = profile['Title']
        data = line * 32 + title.encode()
        members = [('script/台本.txt', data)]
        proof = [row('script/台本.txt', data)]
        if title == 'Kimi to Kanojo to Kanojo no Koi':
            pixels = random.Random(4441).randbytes(64 * 32 * 4)
            big_png = make_png(64, 32, pixels)
            assert len(big_png) > 4200
            members.append(('image/over-prefix.png', big_png))
            proof.append(row('image/over-prefix.png', big_png, IMAGE))
        emit('NPA', 'encrypted.npa', npa(members, compressed=True, profile=profile), proof,
             f'已知加密方案和可校验的负载 {title}', referenceScheme=title)
    profile = next(p for p in npa_profiles if p['Title'] == 'Hanachirasu')
    emit('NPA', 'associated.npa', npa([('manual.txt', line)], profile=profile), [row('manual.txt', line)],
         '同目录程序名提供明确的加密方案', gameMarker=profile['Names'][0], referenceWorkingDirectory=True)

    keys = {p['Title']: b64decode(p['Value']) for p in profiles['Npk']}
    for title, key in keys.items():
        content0, content1 = b'plain segment\r\n', line * 80
        members = [('document/台本.txt', [(content0, None), (content1, deflate)]),
                   ('image/icon.png', [(png, None)]), ('empty.txt', [])]
        proof = [row('document/台本.txt', content0 + content1), row('image/icon.png', png, IMAGE),
                 row('empty.txt', b'')]
        emit('NPK', 'archive.npk', npk(members, key, 2), proof,
             f'AES-256、DEFLATE、多段及空条目 {title}', referenceScheme=title)
    title = 'Tokyo Necro'
    emit('NPK', 'archive3.npk', npk([('doc/text.txt', [(line, None), (line, None)])], keys[title], 3),
         [row('doc/text.txt', line * 2)], 'NPK3 块采用未压缩的 AES 载荷', referenceScheme=title)
    dump(root / '构造样本期望.json', cases)

    malformed = [
        ('NPA-SG', 'sg-length.npa', pack('I', 0x80) + bytes(30)),
        ('NPA-SG', 'sg-path.npa', gate([(b'../traverse.txt', line)])),
        ('NPA', 'npa-truncated.npa', npa([('text.txt', line)])[:-1]),
        ('NPA', 'npa-unidentified.npa', npa([('simple.txt', line)], profile=npa_profiles[0])),
        ('NPK', 'npk-offset.npk', npk([('text.txt', [(line, None)])], keys[title], 2, corrupt_offset=True)),
        ('NPK', 'npk-key.npk', npk([('text.txt', [(line, None)])], bytes(32), 2)),
    ]
    negatives = []
    for n, (tag, filename, data) in enumerate(malformed, 1):
        rel = Path(f'bad{n:03d}') / filename
        folder = root / '反例' / rel.parent
        folder.mkdir(parents=True, exist_ok=True)
        (folder / filename).write_bytes(data)
        negatives.append(dict(tag=tag, owner=OWNERS[tag], source=rel.as_posix()))
    dump(root / '反例期望.json', negatives)

    branch = root / 'NPK3-Zstandard'
    target = branch / '构造输入' / 'archive3-zstd.npk'
    target.parent.mkdir(parents=True, exist_ok=True)
    plain = b'X' * 1024
    data = npk([('doc/zstd.txt', [(plain, zstd_rle)])], keys[title], 3)
    target.write_bytes(data)
    dump(branch / '构造样本期望.json', [
        dict(id='nz001', tag='NPK', owner=OWNERS['NPK'], variant='NPK3 Zstandard 单块',
             source=target.name, sourceSha256=digest(data), rows=[row('doc/zstd.txt', plain)], referenceScheme=title)])


def verify_zstandard_boundary(root, output, command):
    branch = root / 'NPK3-Zstandard'
    case, = read(branch / '构造样本期望.json')
    original, = read(branch / '原版构造样本.json')
    expected, = case['rows']
    ref_member, = original['rows']
    assert original['owner'] == case['owner'] == OWNERS['NPK']
    assert ref_member['name'] == expected['name'] and ref_member['sha256'] == expected['sha256']
    source = branch / '构造输入' / case['source']
    assert digest(source.read_bytes()) == case['sourceSha256']
    output.mkdir(parents=True, exist_ok=True)
    trials = scan(command, source.parent, output / '检索.json')
    accepted, = [trial for trial in trials if trial['reason'] == 'accepted']
    assert accepted['reader'] == case['owner'], trials
    extraction = output / '提取'
    run(*command, '--extract', source.parent, '--output', extraction, '--rules-only', '--no-compose')
    stats = read(extraction / '运行结果.json')
    assert stats['unreadablePackages'] == stats['assets'] == 0 and stats['unexportedEntries'] == 1, stats
    assert not lines(extraction / 'assets.jsonl')
    rejected, = read(extraction / '诊断' / '提取模块报告.json')['rejectedEntries']
    assert rejected['name'] == expected['name'] and rejected['stage'] == 'payload' and 'Zstandard' in rejected['reason'], rejected
    dump(output / 'NPK3压缩分支明细.json',
         dict(owner=case['owner'], source=str(source.resolve()), sourceSha256=case['sourceSha256'],
              referenceMode=original['referenceMode'], originalEntry=ref_member, currentRejection=rejected))
    print('NPK3 Zstandard control confirmed against the installed original and the scoped diagnostic')


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=('create', 'baseline', 'verify', 'check-zstd'))
    parser.add_argument('root', type=Path)
    parser.add_argument('output', type=Path, nargs='?')
    parser.add_argument('command', nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if args.action == 'create':
        create(args.root, read(args.output or Path(__file__).parent / 'nitro' / 'NitroProfiles.json'))
    else:
        command = args.command[1:] if args.command[0] == '--' else args.command
        if args.action == 'check-zstd':
            verify_zstandard_boundary(args.root, args.output, command)
        else:
            verify(args.root, args.output, command, args.action == 'baseline', 'NitroPlusArchiveReaders.cs')
