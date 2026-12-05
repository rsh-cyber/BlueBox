"""Construct and compare three older NEKOPACK dialects."""

import argparse
import gzip
from pathlib import Path
import re
from zipfile import ZipFile

from pc_archive_folder_ports import IMAGE, digest, dump, make_png, pack, row, verify


OWNERS = {
    'DAT/NEKOPACK': 'ArcFormats|GameRes.Formats.Neko.DatOpener',
    'NEKOPACK/1': 'ArcFormats|GameRes.Formats.Neko.Pak1Opener',
    'NEKOPACK/2': 'ArcFormats|GameRes.Formats.Neko.Pak2Opener',
}
MASK32 = 2**32 - 1
MASK64 = 2**64 - 1


def profiles(source, installed_list, root):
    root.mkdir(parents=True, exist_ok=True)
    names = ('ArcNEKO.cs', 'ArcNEKO2.cs')
    maps = []
    with ZipFile(source) as contents:
        for name in names:
            path, = (entry for entry in contents.namelist() if entry.endswith('/Nekopack/' + name))
            code = contents.read(path).decode('utf-8-sig')
            values = re.search(r'byte\[\]\s+ShiftMap\s*=\s*(?:new\s+byte\[\]\s*)?\{([^}]+)', code)[1]
            mapping = bytes(int(value, 16) for value in re.findall(r'0x[0-9a-fA-F]+', values))
            assert len(mapping) == 256
            maps.append(mapping)
    (root / 'NekoArchiveNameMaps.bin').write_bytes(b''.join(maps))
    (root / 'NekoArchiveNames.txt.gz').write_bytes(gzip.compress(installed_list.read_bytes(), mtime=0))


def shorthand_hash(name, key, mapping, multiplier):
    if isinstance(name, int):
        return name
    for value in name.encode('cp932'):
        key = (multiplier * (mapping[value] ^ key)) & MASK32
    return key


def dat_cipher(data, key):
    output = bytearray()
    for value in data:
        key = key * 0x10dcd & MASK32
        m = key ^ key >> 11
        m ^= m << 7 & 0x31518a63
        m ^= m << 15 & 0x17f1ca43
        m ^= m >> 18
        output.append(value ^ (m & 255))
    return output


def dat_archive(members):
    raw_names = [name.encode('cp932') + b'\0' for name, _, _ in members]
    names = dat_cipher(b''.join(raw_names), 0x9999)
    index, body = bytearray(), bytearray()
    start = 20 + sum(10 + len(name) for name in raw_names)
    name_at = 0
    for name, (_, clear, extra) in zip(raw_names, members):
        index += pack('BB', extra, len(name)) + names[name_at:name_at + len(name)]
        index += pack('II', start + len(body), len(clear))
        body += dat_cipher(clear, 0x9999 + extra) if extra else clear
        name_at += len(name)
    return b'NEKOPACK' + bytes(8) + pack('I', len(members)) + index + body


def lanes(left, right, bits, add):
    mask = (1 << bits) - 1
    output = 0
    for at in range(0, 64, bits):
        combined = (left >> at) + (right >> at) if add else (left >> at) - (right >> at)
        output |= (combined & mask) << at
    return output


def enc_one(plain, seed):
    if not seed:
        return plain
    b = seed ^ ((seed + 1566083941) & MASK32)
    c = b ^ ((seed - 899497514) & MASK32)
    lo = c ^ ((b - 1894007588) & MASK32)
    upper = lo ^ ((c + 1812433253) & MASK32)
    key = lo | upper << 32
    output = bytearray()
    for at in range(0, len(plain), 8):
        word = int.from_bytes(plain[at:at + 8], 'little')
        output += pack('Q', word ^ key)
        key = lanes(key, word, 16, True)
    return output[:len(plain)]


def pack_one(folders, names, *, seed=0x9B75ADA7, index_key=0xe4a598b2):
    index, body = bytearray(), bytearray()
    for folder, entries in folders:
        index += pack('II', shorthand_hash(folder, seed, names, 81), len(entries))
        for name, plain, key in entries:
            index += pack('II', shorthand_hash(name, seed, names, 81), len(plain))
            body += pack('II', key, len(plain)) + enc_one(plain, key)
    return b'NEKOPACK' + pack('IIII', seed, 0, index_key, len(index)) + enc_one(index, index_key) + body


class XCode:
    OPERATIONS = [(0, True), (8, True), (16, True), (32, True), (8, False), (16, False),
                  (32, False), (0, True), (8, False), (16, False), (32, False),
                  (8, True), (16, True), (32, True)]

    def __init__(self, key):
        table_seed = key
        value = parity = 0
        while value < 2**31:
            parity ^= 1
            value = (((value * 2 | parity) << (table_seed & 1)) | parity) & MASK32
            table_seed >>= 1
        seed = value * 2 & MASK32
        current = (seed + int.from_bytes(pack('I', seed), 'big')) & MASK32
        self.words = []
        warmup = (seed & 255) or 256
        for at in range(warmup + 80):
            b = seed ^ current
            current = ((b << 4) ^ (b >> 4) ^ (b << 3) ^ (b >> 3) ^ b) & MASK32
            if at >= warmup:
                self.words.append(current)
        self.instructions = []
        for order in reversed(range(4)):
            operation = (((key & 65535) >> (4 * order)) + 7 + (key >> 28)) % len(self.OPERATIONS)
            operand = (((key >> 16) & 4095) >> (3 * order)) % 6
            self.instructions.append((operation, operand))
        self.shuffle = [(key + n) % 6 for n in range(6)]

    def encrypt(self, plain, seed):
        register = []
        for _ in range(6):
            i = (seed % 40) * 2
            register.append(self.words[i] | self.words[i + 1] << 32)
            seed //= 40
        output = bytearray()
        for at in range(0, len(plain), 8):
            word = int.from_bytes(plain[at:at + 8], 'little')
            for operation, operand in reversed(self.instructions):
                width, add = self.OPERATIONS[operation]
                if width:
                    word = lanes(word, register[operand], width, not add)
                else:
                    word ^= register[operand]
            output += pack('Q', word)
            for dest in self.shuffle:
                register[dest] = (register[dest] + register[(dest + 1) % 6]) & MASK64
        return output[:len(plain)]


def pack_two(folders, names, *, title=0x861c2913, index_key=0x5ce4b217, corrupt_index=False):
    enc = XCode(title)
    index, body = bytearray(), bytearray()
    for folder, entries in folders:
        index += pack('III', shorthand_hash(folder, title, names, 0x100002a), len(entries), len(entries))
        for name, plain, key in entries:
            if key is None:
                saved = plain
            else:
                saved = (pack('I', key) + enc.encrypt(pack('II', len(plain), len(plain)), key) +
                         enc.encrypt(plain, key))
            index += pack('II', shorthand_hash(name, title, names, 0x100002a), len(saved))
            body += saved
    length = len(index)
    duplicate = length + 1 if corrupt_index else length
    header = b'NEKOPACK' + pack('III', 0, title, index_key) + enc.encrypt(pack('II', length, duplicate), index_key)
    return header + enc.encrypt(index + bytes((-length) % 8), index_key) + body


def create(root, tables):
    root.mkdir(parents=True, exist_ok=True)
    first, second = tables[:256], tables[256:]
    cases = []

    def emit(tag, leaf, data, entries, variant):
        key = 'npk' + str(len(cases) + 1).zfill(3)
        relative = Path(key) / leaf
        target = root / '构造输入' / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        cases.append(dict(id=key, owner=OWNERS[tag], tag=tag, sample='构造文件', variant=variant,
                          source=relative.as_posix(), sourceSha256=digest(data), rows=entries))

    text = b'The resource opens.\r\n'
    png = make_png(2, 1, bytes.fromhex('11ff3300 89aa00ff'))
    long = text * 40
    direct = dat_archive([('story/台本.txt', long, 0x36), ('assets/picture.png', png, 0),
                          ('plain.txt', text, 0x07)])
    emit('DAT/NEKOPACK', 'named.dat', direct,
         [row('story/台本.txt', long), row('assets/picture.png', png, IMAGE), row('plain.txt', text)],
         'CP932 名称连续掩码、独立数据键与跨 624 字节')

    unknown_folder, unknown_name = 0xa1010201, 0xf003021f
    version1 = [('script', [('010101.txt', text, 0x241fa51b), ('010102.txt', text * 2, 0)]),
                (unknown_folder, [(unknown_name, b'\x01 raw', 0)])]
    body1 = pack_one(version1, first)
    emit('NEKOPACK/1', 'hash1.dat', body1,
         [row('script/010101.txt', text), row('script/010102.txt', text * 2),
          row(f'{unknown_folder:08X}/{unknown_name:08X}', b'\x01 raw', '其他资源')],
         '有密钥的目录和部分数据块、文件名目录恢复、未知哈希')
    emit('NEKOPACK/1', 'clear-index.dat', pack_one([('script', [('010103.txt', text, 0)])], first, index_key=0),
         [row('script/010103.txt', text)], '明文目录和明文数据块')

    version2 = [('script', [('010101.txt', text * 4, 0x5fab9683)])]
    body2 = pack_two(version2, second)
    emit('NEKOPACK/2', 'hash2.dat', body2, [row('script/010101.txt', text * 4)],
         '第一种指令组合、目录数据八字节对齐')
    second2 = [('script', [('010103.txt', b'abcd', None), ('010104.txt', text * 2, None),
                           ('010105.txt', text * 4, 0x712343ad)])]
    emit('NEKOPACK/2', 'raw-and-packed.dat', pack_two(second2, second, title=0x3fa78157),
         [row('script/010103.txt', b'abcd'), row('script/010104.txt', text * 2), row('script/010105.txt', text * 4)],
         '第二种指令组合、短条目和明文回退')
    dump(root / '构造样本期望.json', cases)

    malformed = [('DAT/NEKOPACK', direct[:-100]), ('NEKOPACK/1', body1[:-6]),
                 ('NEKOPACK/2', pack_two(version2, second, corrupt_index=True)), ('NEKOPACK/2', body2[:-8])]
    negatives = []
    for n, (tag, data) in enumerate(malformed, 1):
        rel = Path(f'bad{n:03d}') / 'broken.dat'
        target = root / '反例' / rel
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        negatives.append(dict(tag=tag, owner=OWNERS[tag], source=rel.as_posix()))
    dump(root / '反例期望.json', negatives)


if __name__ == '__main__':
    import sys

    if sys.argv[1] == 'profiles':
        profiles(Path(sys.argv[2]), Path(sys.argv[3]), Path(sys.argv[4]))
        raise SystemExit(0)
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=('create', 'baseline', 'verify'))
    parser.add_argument('root', type=Path)
    parser.add_argument('output', type=Path, nargs='?')
    parser.add_argument('command', nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if args.action == 'create':
        resource = args.output or Path(__file__).parent / 'neko' / 'NekoArchiveNameMaps.bin'
        create(args.root, resource.read_bytes())
    else:
        command = args.command[1:] if args.command[0] == '--' else args.command
        verify(args.root, args.output, command, args.action == 'baseline', 'NekoArchiveReaders.cs')
