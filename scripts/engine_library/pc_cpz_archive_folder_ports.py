"""Construct and verify CPZ5, CPZ6 and CPZ7 archives."""

import argparse
from hashlib import md5
from pathlib import Path
import struct

from pc_archive_folder_ports import digest, dump, pack, read, row, verify


OWNER = 'ArcFormats|GameRes.Formats.Purple.CpzOpener'
WORD = 0xffffffff
NO_EXTRA_KEYS = (0, 0, 0, 0)


def rotate(v, shift, width=32):
    mask = (1 << width) - 1
    shift %= width
    v &= mask
    return (v << shift | v >> (width - shift)) & mask


def table(key, step, factor):
    permutation = bytearray(range(256))
    for _ in range(256):
        for x, y in ((key >> 16 & 255, key & 255), (key >> 8 & 255, key >> 24)):
            permutation[x], permutation[y] = permutation[y], permutation[x]
        key = (step + (factor * rotate(key, -2))) & WORD
    return permutation


def inverse(items):
    result = bytearray(len(items))
    for i, v in enumerate(items):
        result[v] = i
    return result


def encode_words(data, transform, remainder):
    length = len(data)
    out = bytearray(length)
    words = length // 4
    for i in range(words):
        v = struct.unpack_from('<I', data, i * 4)[0]
        struct.pack_into('<I', out, i * 4, transform(i, v) & WORD)
    for i in range(length % 4):
        out[words * 4 + i] = remainder(words + i, length % 4 - i, data[words * 4 + i]) & 255
    return out


def write_directory(data, key, external):
    step = 0x10fb562a ^ external
    return encode_words(data,
        lambda i, v: ((rotate(v + 0x76548aef + i * step, -3) + 0x4a91c262) & WORD) ^ key[i & 3],
        lambda i, _, v: (v - 0x37) ^ (key[i & 3] >> 6))


def write_entry_index(data, key, seed, external):
    step = 0x0139fa9b ^ external
    return encode_words(data,
        lambda i, v: ((rotate(v - 0x37a19e8b, -2) + seed - i * step) & WORD) ^ key[i & 3],
        lambda i, _, v: (v - 5) ^ (key[i & 3] >> 4))


def write_stage1(data, key, profile):
    keys = [(value - key) & WORD for value in profile['Secret']]
    shift = ((key >> 24 ^ key >> 16 ^ key >> 8 ^ key ^ 11) & 15) + 7
    return encode_words(data,
        lambda i, v: (rotate(v - 0x01010101, shift) - profile['IndexAddend']) ^ keys[(i + 5) % 24],
        lambda i, r, v: (v + profile['IndexSubtrahend']) ^ (keys[(i + 5) % 24] >> (r * 4)))


def write_data(plain, profile, digest, substitution, seed):
    folded = bytes(((digest[1] >> 2) ^ substitution[value]) & 255 for value in pack('16I', *profile['Secret'][:16]))
    words = [value ^ seed for value, in struct.iter_unpack('<I', folded)]
    lookup = inverse(substitution)
    pos, state = profile['EntryKeyPos'], profile['EntryInitKey']
    output = bytearray()
    aligned = len(plain) & ~3
    for (plain_word,) in struct.iter_unpack('<I', plain[:aligned]):
        enc = ((digest[state & 3] ^ plain_word) + seed) & WORD
        output += pack('I', enc ^ (words[pos] >> 1) ^ words[(state >> 6) & 15])
        state = (state + seed + plain_word) & WORD
        pos = (pos + 1) & 15
    output += bytes(lookup[value] ^ profile['EntryTailKey'] for value in plain[aligned:])
    return output


def key_trailer():
    lookup = bytes(0x82 if i % 3 == 1 else 0x1f for i in range(1023))
    word = bytes.fromhex('37392fe1')
    bits = '1' + '0' + f'{0x1f:08b}' + '0' + f'{0x82:08b}' + ''.join('1' if v == 0x82 else '0' for v in lookup)
    data = bytearray(((len(bits) + 31) // 32) * 4)
    for i, bit in enumerate(bits):
        data[i // 8] |= int(bit) << (i % 8)
    salt = pack('I', len(lookup)) + word
    data = salt + bytes(value ^ word[i & 3] for i, value in enumerate(data))
    return md5(data).digest() + data, lookup


def archive(profile, hashes, folders, *, encrypted, more_keys=None):
    version = profile['Version']
    external = more_keys or NO_EXTRA_KEYS
    raw_hash = hashes['Before']
    transformed = hashes[profile['Md5Variant']]
    master, entry_marker = 0x8bf7e2c5, 0xeea1ba13
    entry_key = 0 if version == 5 else ((0x7da8f173 * rotate(entry_marker, -5)) + 0x13712765) & WORD
    v3 = table(master, transformed[1], profile['DecoderFactor'])
    dir_bytes = 0
    files = []
    for i, (dirname, group) in enumerate(folders):
        names = [name.encode('cp932') + b'\0' for name, _ in group]
        rows = [(name, blob, 0x15143e9c ^ ((j + i * 7) * 0x123456)) for j, (name, (_, blob)) in enumerate(zip(names, group))]
        dirname = dirname.encode('cp932') + b'\0'
        dir_bytes += 16 + len(dirname)
        files.append((dirname, rows, 0x334759aa ^ (i * 0x7982)))
    trailer = lookup = b''
    if version == 7 and more_keys:
        trailer, lookup = key_trailer()
        total = dir_bytes + sum((28 + len(name)) for _, rows, _ in files for name, _, _ in rows)
        last = files[-1][1]
        name, blob, key = last[-1]
        last[-1] = name + bytes((-total) % 4), blob, key
    index, listing, body = bytearray(), bytearray(), bytearray()
    for dirname, rows, dir_key in files:
        index += pack('IIII', 16 + len(dirname), len(rows), len(listing), dir_key) + dirname
        raw_listing = bytearray()
        for name, data, file_key in rows:
            size = 28 if version == 7 else 24
            raw_listing += pack('IqI', size + len(name), len(body), len(data))
            if version == 7:
                raw_listing += pack('I', 0)
            raw_listing += pack('II', 0, file_key) + name
            if encrypted:
                combined = (master ^ ((file_key + dir_key) & WORD)) + len(files)
                seed = (((combined ^ external[3]) - profile['EntrySubKey']) ^ ((entry_key + external[2]) & WORD)) & WORD
                body += write_data(data, profile, transformed, table(transformed[3], master, profile['DecoderFactor']), seed)
            else:
                body += data
        payload_keys = [value ^ ((dir_key + summand) & WORD) for value, summand in zip(transformed, profile['DirKeyAddend'])]
        cooked = write_entry_index(raw_listing, payload_keys, profile['IndexSeed'], external[1])
        cipher = inverse(table(master, transformed[2], profile['DecoderFactor']))
        listing += bytes(0x7e ^ cipher[value] for value in cooked)
    dir_keys = [value ^ addition for value, addition in zip(transformed,
                [(master + 0x76a3bf29) & WORD, master, (master + 0x10000000) & WORD, master])]
    cooked = write_directory(index, dir_keys, external[0])
    cipher = inverse(v3)
    index = bytes(0x3a ^ cipher[value] for value in cooked)
    wire = write_stage1(index + listing, master ^ 0x3795b39a, profile)
    if lookup:
        assert len(wire) % 4 == 0
        wire = bytes(value ^ lookup[(i + 3) % 1023] for i, value in enumerate(wire)) + trailer
    head = bytearray(72 if version == 7 else 64)
    head[:4] = f'CPZ{version}'.encode()
    delta = int(version >= 6)
    struct.pack_into('<III', head, 4, ((-0x1c5ac27 + delta) & WORD) ^ len(files),
                     (0x37f298e7 + delta) ^ len(index), (0x7a6f3a2c + delta) ^ len(listing))
    head[0x10:0x20] = md5(wire).digest()
    keys = [0x43de7c19, 0xcc65f415, 0xd016a93c, 0x97a3ba9a]
    struct.pack_into('<4I', head, 0x20, *(value ^ (base + delta) for value, base in zip(raw_hash, keys)))
    struct.pack_into('<II', head, 0x30, master ^ (0xae7d39b7 if delta else 0xae7d39bf),
                     int(encrypted) ^ (0xfb73a955 + delta))
    if delta:
        struct.pack_into('<I', head, 0x38, entry_marker ^ 0x37acf832)
    crc = 0x923a564c
    if version == 7:
        key_field = len(trailer) ^ 0x65ef99f3
        struct.pack_into('<I', head, 0x40, key_field)
        crc = key_field - 0x6dc5a9b4
        end, crc_place = 0x40, 0x44
    else:
        end = crc_place = 0x3c
    crc = (crc + sum(value for value, in struct.iter_unpack('<I', head[:end]))) & WORD
    struct.pack_into('<I', head, crc_place, crc)
    return head + wire + body


def ps2(payload, packed=None, *, bytecode=0, strings=0):
    header = bytearray(48)
    header[:4] = b'PS2A'
    token = 0x68b2e6a1
    struct.pack_into('<I', header, 12, token)
    struct.pack_into('<III', header, 0x14, bytecode, 0, strings)
    struct.pack_into('<I', header, 0x28, len(payload))
    if packed is None:
        packed = b''.join(b'\xff' + payload[i:i + 8] for i in range(0, len(payload), 8))
    shift = (token >> 20) % 5 + 1
    byte = ((token >> 24) + (token >> 3)) & 255
    transformed = bytes(((rotate(value, shift, 8) ^ byte) + 0x7c) & 255 for value in packed)
    return header + transformed, header + payload


def companion(archive_name, keys):
    code = bytearray(b'\x91' * 84)
    marker = 69
    code[marker - 51:marker - 48] = b'\x02\x00\x01'
    for i, key in enumerate(keys):
        struct.pack_into('<I', code, marker - 12 - (i * 12), key)
    strings = b'junk\x00' + archive_name.encode('cp932') + b'\x00'
    struct.pack_into('<I', code, marker, 5)
    return ps2(code + strings, bytecode=len(code), strings=len(strings))[0]


def pb3(clear):
    assert clear[:4] == b'PB3B' and len(clear) >= 100
    wire = bytearray(clear)
    for i in range(8, 0x34):
        wire[i] = ((wire[i] + wire[len(wire) - 47 + i - 8]) & 255) ^ wire[-3 + (i & 1)]
    return wire, clear


def create(root, profiles, hashes, database=False, pb3_data=None, pb3_pixels=None):
    active = next((profile for profile in profiles if profile['Version'] == 0), None)
    if database or active is None:
        profiles = [profile for profile in profiles if profile['Version'] != 0]
    else:
        profiles = [{**active, 'Version': version} for version in (5, 6, 7)]
    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(leaf, profile, folders, expected, encrypted, options=None):
        key = 'cpz' + str(len(cases) + 1).zfill(3)
        source = Path(key) / leaf
        target = root / '构造输入' / source
        target.parent.mkdir(parents=True, exist_ok=True)
        data = archive(profile, hashes, folders, encrypted=encrypted, more_keys=options)
        target.write_bytes(data)
        variant = f"CPZ{profile['Version']} {profile['Title']} 正常条目和{'受保护' if encrypted else '原样'}数据"
        case = dict(id=key, tag='CPZ', owner=OWNER, sample='构造文件', source=source.as_posix(),
                    sourceSha256=digest(data), rows=expected, variant=variant, profile=profile['Title'])
        if options:
            start = companion(leaf, options)
            target.with_name('start.ps3').write_bytes(start)
            case['companionSha256'] = digest(start)
            case['variant'] += '，独立 Huffman 密钥尾部和 start.ps3 派生参数'
        cases.append(case)
        return data

    text = b'File header and directory.\r\n'
    data_v7 = None
    for i, profile in enumerate(profiles):
        encrypted = profile['Version'] != 5 or database and i % 2 == 0
        folders = [('root', [('log.txt', text + bytes((65 + i,)))]), ('台本', [('notes.txt', text * 2)])]
        expected = [row('log.txt', text + bytes((65 + i,))), row('台本/notes.txt', text * 2)]
        if profile['Md5Variant'] == 'Memoria' or not database and profile['Version'] == 5:
            a = b'world'
            wire, clear = ps2(a + a, b'\x1f' + a + b'\xdf\xe3')
            folders[0][1].append(('ps2.bin', wire))
            expected.insert(1, row('ps2.bin', clear, '其他资源'))
            if pb3_data is not None:
                wire, clear = pb3(pb3_data)
                folders[0][1].append(('picture.pb3', wire))
                expected.insert(2, row('picture.pb3', clear, '其他图像', expectedRefPixels=pb3_pixels))
        emit('store.cpz', profile, folders, expected, encrypted)
        if profile['Version'] == 7:
            keys = (0x8863b204, 0x77a8e4e0, 0xe40e3240, 0xfa405d12)
            data_v7 = emit('keys.cpz', profile, folders, expected, True, keys)
    dump(root / '构造样本期望.json', cases)

    initial = (root / '构造输入' / cases[-1]['source']).read_bytes()
    corrupted = bytearray(initial)
    corrupted[0x80] ^= 0x40
    negatives = []
    for i, (leaf, data) in enumerate((('store.cpz', initial[:63]), ('store.cpz', corrupted),
                                     ('keys.cpz', data_v7), ('store.cpz', initial[:-1])), 1):
        relative = Path(f'bad{i:03d}') / leaf
        target = root / '反例' / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        negatives.append(dict(tag='CPZ', owner=OWNER, source=relative.as_posix()))
    dump(root / '反例期望.json', negatives)


def verify_companions(root, output):
    for case in read(root / '构造样本期望.json'):
        if 'companionSha256' not in case:
            continue
        path = (root / '构造输入' / case['source']).with_name('start.ps3').resolve()
        fingerprints = read(output / case['id'] / 'bluebox.project.json')['sourceFingerprints']
        recorded = {Path(file).resolve(): value for file, value in fingerprints.items()}
        assert digest(path.read_bytes()) == recorded[path] == case['companionSha256']


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=('create', 'create-database', 'baseline', 'verify'))
    parser.add_argument('root', type=Path)
    parser.add_argument('output', type=Path, nargs='?')
    parser.add_argument('command', nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if args.action in ('create', 'create-database'):
        resources = args.output or Path(__file__).parent / 'cpz'
        create(args.root, read(resources / 'PurpleCpzProfiles.json'), read(resources / 'CpzFixtureDigests.json'),
               args.action == 'create-database')
    else:
        command = args.command[1:] if args.command[0] == '--' else args.command
        verify(args.root, args.output, command, args.action == 'baseline', 'PurpleCpzArchives.cs')
        if args.action == 'verify':
            verify_companions(args.root, args.output)
