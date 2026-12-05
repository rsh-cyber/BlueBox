"""Construct and verify GPlay YSK, Selene KCAP and AQUAPLUS SDAT folders."""

import argparse
import io
from pathlib import Path
import random
import re
import struct
from zipfile import ZipFile
import zlib

from pc_archive_folder_ports import IMAGE, SCRIPT, dump, digest, make_png, pack, read, row, verify
from pc_legacy_archive_folder_ports import pcm, wave


OWNERS = {
    'YSK': 'ArcLegacy|GameRes.Formats.GPlay.YskOpener',
    'KCAP': 'ArcFormats|GameRes.Formats.Selene.PackOpener',
    'SDAT': 'ArcFormats|GameRes.Formats.Leaf.SDatOpener',
}


def export_gplay_tables(archive, target):
    with ZipFile(archive) as reference:
        filename, = (name for name in reference.namelist() if name.endswith('/GPlay/ArcYSK.cs'))
        code = reference.read(filename).decode('utf-8-sig')

    def table(name):
        content = re.search(r'\b' + name + r'\s*=\s*{([^}]+)}', code).group(1)
        return [int(word, 0) for word in re.findall(r'0x[0-9a-fA-F]+|\d+', content)]

    def permute(value, indices):
        return sum((value >> pos & 1) << i for i, pos in enumerate(indices))

    seed = 0x1234567812345678
    left = permute(seed, table('pShift0'))
    right = permute(seed, table('pShift1'))
    keys = []
    for rotation in table('pShift2'):
        carry = (left << 28) & 0xffffffff
        left = ((left | carry) >> rotation) & 0xfffffff
        right = ((right | carry) >> rotation) & 0xfffffff
        keys.append(permute(left | (right << 28), table('pShift3')))

    boxes = b''.join(bytes(table('st' + str(i))) for i in (6, 1, 0, 4, 2, 3, 7, 5))
    result = (pack('16Q', *keys) + bytes(table('tShift0')) + bytes(table('tShift1')) +
              bytes(table('tShift2')) + bytes(mask.bit_length() - 1 for mask in table('tMask1')) + boxes)
    assert len(result) == 800
    target.write_bytes(result)


class GamePlayEncoder:
    def __init__(self, tables):
        self.keys = struct.unpack_from('<16Q', tables)
        self.high, self.low = tables[128:160], tables[160:192]
        self.end, self.f = tables[192:256], tables[256:288]
        self.boxes = []
        reverse = [int(f'{i:04b}'[::-1], 2) for i in range(16)]
        for block in range(8):
            box = tables[288 + 64 * block:352 + 64 * block]
            mapped = [reverse[box[16 * ((i & 1) * 2 + (i >> 5)) + reverse[(i >> 1) & 15]]]
                      for i in range(64)]
            self.boxes.append(mapped)

    @staticmethod
    def select(value, order):
        return sum((value >> pos & 1) << i for i, pos in enumerate(order))

    def transform(self, data, decrypt=False):
        word = int.from_bytes(data, 'little')
        left, right = self.select(word, self.high), self.select(word, self.low)
        for key in (self.keys[::-1] if decrypt else self.keys):
            expanded = (right << 32) | right
            mixed = 0
            for lane, box in enumerate(self.boxes):
                value = ((expanded >> ((lane * 4 - 1) & 31)) ^ (key >> (6 * lane))) & 63
                mixed |= box[value] << (4 * lane)
            left, right = right, left ^ self.select(mixed, self.f)
        return self.select((left << 32) | right, self.end).to_bytes(8, 'little')[:len(data)]

    def transform_at(self, blob, starts):
        data = bytearray(blob)
        for position in starts:
            portion = data[position:position + 8]
            assert len(portion) == 8
            encoded = self.transform(portion)
            assert self.transform(encoded, decrypt=True) == portion
            data[position:position + 8] = encoded
        return data


def ysk(entries, version):
    index = bytearray()
    body = bytearray()
    for name, stored in entries:
        index += pack('20sI', name.encode('cp932'), len(stored))
        body += stored
    return b'AA' + version.encode('ascii') + pack('I', len(entries)) + index + body


def selene_key(phrase):
    def signed(value):
        return (value + 0x80000000) % 0x100000000 - 0x80000000

    if len(phrase) < 8:
        phrase = 'Selene.Default.Password'
    units = list(struct.unpack('<' + 'H' * (len(phrase.encode('utf-16-le')) // 2), phrase.encode('utf-16-le')))
    state = [signed(zlib.crc32(phrase.encode('cp932')))]
    for i in range(1, 624):
        last = state[-1]
        state.append(signed(i + 0x6c078965 * (last ^ (last >> 30))))

    output = bytearray()
    while len(output) < 65536:
        for i in range(624):
            next_word = state[(i + 1) % 624]
            combined = (state[i] & -0x80000000) | (next_word & 0x7fffffff)
            state[i] = signed(state[(i + 397) % 624] ^ (combined >> 1) ^
                              (-1727483681 if combined & 1 else 0))
        for word in state:
            word = signed(word ^ (word >> 11))
            word = signed(word ^ ((word << 7) & 0x9d2c5680))
            word = signed(word ^ ((word << 15) & 0xefc60000))
            word ^= word >> 18
            output.append((units[len(output) % len(units)] ^ (word >> 16)) & 255)
            if len(output) == 65536:
                return output


def kcap(entries, phrase):
    key = selene_key(phrase) if any(protected for _, _, protected in entries) else None
    table = bytearray(b'KCAP' + pack('I', len(entries)))
    body = bytearray()
    start = 8 + len(entries) * 84
    for name, data, protected in entries:
        table += pack('64s8xIII', name.encode('cp932'), start + len(body), len(data), int(protected))
        body += bytes(value ^ key[i & 65535] for i, value in enumerate(data)) if protected else data
    return table + body


def sdat(entries):
    indices = bytearray()
    names = bytearray()
    data = bytearray()
    for name, payload in entries:
        indices += pack('I', 4 * len(entries) + len(names))
        names += name.encode('utf-8') + b'\0'
        data += payload
    end_names = 16 + len(indices) + len(names)
    pack_at = (end_names + 7) & ~7
    name_section = (b'Filename    ' + pack('I', end_names) + indices + names).ljust(pack_at, b'\0')
    body_at = pack_at + 20 + 8 * len(entries)
    file_section = bytearray(b'Pack        ' + pack('II', 20 + 8 * len(entries) + len(data), len(entries)))
    for _, payload in entries:
        file_section += pack('II', body_at, len(payload))
        body_at += len(payload)
    return name_section + file_section + data


def create(root, data_dir):
    from PIL import Image

    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, leaf, data, rows, variant, profile=None):
        key = 'cl' + str(len(cases) + 1).zfill(3)
        source = Path(key) / leaf
        target = root / '构造输入' / source
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        cases.append(dict(id=key, tag=tag, owner=OWNERS[tag], sample='构造文件', variant=variant,
                          profile=profile, source=source.as_posix(), sourceSha256=digest(data), rows=rows))
        return data

    rng = random.Random(2072)
    cipher = GamePlayEncoder((data_dir / 'GPlayCipherTables.bin').read_bytes())
    png = make_png(3, 2, bytes.fromhex('1687abff ffee00ff 4411b9dd 010101ff 78418454 908aa0ff'))
    text = b'Text of a test archive.\r\n' * 8
    plain = b'# Define scene\r\n' + text
    other = b'* Label other\r\n' + text
    assert len(text) % 8 == 0
    encrypted = cipher.transform_at(text, range(0, len(text), 8))
    assert encrypted[:1] not in (b'#', b'*')
    jpg = io.BytesIO()
    Image.frombytes('RGB', (128, 96), rng.randbytes(128 * 96 * 3)).save(jpg, format='JPEG', quality=95, subsampling=0)
    jpeg = jpg.getvalue()
    assert len(jpeg) > 8192 and len(jpeg) % 4096 >= 8
    jpeg_stored = cipher.transform_at(jpeg, range(0, len(jpeg), 4096))

    bmp = io.BytesIO()
    Image.frombytes('RGB', (512, 256), rng.randbytes(512 * 256 * 3)).save(bmp, format='BMP')
    bitmap = bmp.getvalue()
    encrypted_bmp = cipher.transform_at(bitmap, range(0x36 + 0x493aa, len(bitmap) - 7, 0xa0))
    encrypted_bmp[0x1c] = 16
    indexed = io.BytesIO()
    Image.new('P', (17, 11), 1).save(indexed, format='BMP')
    indexed_bmp = indexed.getvalue()
    indexed_bmp_stored = bytearray(indexed_bmp)
    indexed_bmp_stored[0x1c] = 4

    archive = emit('YSK', 'resource.ysk', ysk([('settings.txt', plain), ('option.txt', other),
                    ('layout.txt', encrypted), ('picture.jpg', jpeg_stored), ('large.bmp', encrypted_bmp),
                    ('paletted.bmp', indexed_bmp_stored), ('画面.png', png)], '1640124080'),
                   [row('settings.txt', plain), row('option.txt', other), row('layout.txt', text),
                    row('picture.jpg', jpeg, IMAGE), row('large.bmp', bitmap, IMAGE),
                    row('paletted.bmp', indexed_bmp, IMAGE), row('画面.png', png, IMAGE)],
                   '明文例外、文本变换、JPG 间隔加密、两种 BMP 位深修复和原始 PNG')
    emit('YSK', 'resource.ysk', ysk([('notes.txt', plain)], '9999999999'),
         [row('notes.txt', plain)], '非硬编码的十位版本号')

    voice = wave(pcm(70000))
    fixture_entries = [('script/config.txt', text, False), ('画像/title.png', png, True), ('voice/sound.wav', voice, True)]
    profiles = read(data_dir / 'SeleneKcapProfiles.json')
    emit('KCAP', 'assets.pack', kcap([('config.txt', text, False)], ''),
         [row('config.txt', text)], '无加密的独立目录')
    for profile in profiles:
        emit('KCAP', 'assets.pack', kcap(fixture_entries, profile['passPhrase']),
             [row('script/config.txt', text), row('画像/title.png', png, IMAGE), row('voice/sound.wav', voice, '语音')],
             '两种独立头部证据与跨密钥表周期的语音，方案 ' + profile['title'], profile['title'])

    leaf_items = [('\\script\\setting.txt', text), ('画像/画面.png', png), ('声/line.voice', voice)]
    leaf = emit('SDAT', 'assets.sdat', sdat(leaf_items),
                [row('script/setting.txt', text), row('画像/画面.png', png, IMAGE), row('声/line.voice', voice, '语音')],
                'UTF-8 名称、起始分隔符、包段对齐及语音扩展名')

    malformed = [
        ('YSK', 'broken.ysk', archive[:20]),
        ('YSK', 'broken.ysk', archive[:3] + b'?'+ archive[4:]),
        ('KCAP', 'broken.pack', kcap(fixture_entries, 'fixture-unknown-selene-passphrase')),
        ('KCAP', 'broken.pack', b'KCAP' + pack('I', 2) + bytes(80)),
        ('SDAT', 'broken.sdat', leaf[:16] + pack('I', 4) + leaf[20:]),
        ('SDAT', 'broken.sdat', leaf[:20]),
    ]
    negatives = []
    for number, (tag, filename, data) in enumerate(malformed, 1):
        relative = Path(f'bad{number:03d}') / filename
        target = root / '反例' / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        negatives.append(dict(tag=tag, owner=OWNERS[tag], source=relative.as_posix()))
    dump(root / '构造样本期望.json', cases)
    dump(root / '反例期望.json', negatives)
    (root / '同签名分流').mkdir(exist_ok=True)
    (root / '同签名分流' / 'leaf.pack').write_bytes(b'KCAP' + pack('I', 1) +
        pack('I24sII', 0, b'notes.txt', 44, len(text)) + text)
    dump(root / '同签名分流.json', [dict(source='leaf.pack', owner='ArcFormats|GameRes.Formats.Leaf.KcapOpener')])

    references = []
    for number, title in enumerate(['default', *(p['title'] for p in profiles if p['title'] != 'default')]):
        group = root / '原版分组' / f'reference{number}'
        selected = [case for case in cases if (case['profile'] or 'default') == title]
        for case in selected:
            relative = Path('构造输入') / case['source']
            target = group / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes((root / relative).read_bytes())
        dump(group / '构造样本期望.json', selected)
        references.append(dict(root=str(group.resolve()), title=title))
    dump(root / '原版分组.json', references)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=('gplay-tables', 'create', 'baseline', 'verify'))
    parser.add_argument('root', type=Path)
    parser.add_argument('output', type=Path, nargs='?')
    parser.add_argument('command', nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if args.action == 'gplay-tables':
        export_gplay_tables(args.root, args.output)
    elif args.action == 'create':
        create(args.root, args.output or Path(__file__).resolve().parent / 'third')
    else:
        command = args.command[1:] if args.command[0] == '--' else args.command
        verify(args.root, args.output, command, args.action == 'baseline', 'ClassicPcArchiveReaders.cs')
