"""Construct and verify NEKO WORKs EXFS and KaGuYa PL00 / AF01."""

import argparse
from pathlib import Path

from pc_archive_folder_ports import IMAGE, dump, digest, lines, make_png, pack, read, row, run, scan, verify


OWNERS = {
    'PACK/EXFS': 'ArcFormats|GameRes.Formats.NEKOWORKs.NekoWorksPackOpener',
    'PL00/KAGUYA': 'ArcFormats|GameRes.Formats.Kaguya.PL00Opener',
    'ARC/AF01': 'ArcFormats|GameRes.Formats.Kaguya.AfOpener',
}


def exfs(entries, legacy=False):
    path_table = bytearray()
    table = bytearray()
    payload = bytearray()
    for name, data in entries:
        label = name.encode('utf-8')
        if legacy:
            table += pack('4q', 0, 0, len(payload), len(data))
            path_table += label + b'\n'
        else:
            table += pack('4q', len(path_table), len(label), len(payload), len(data))
            path_table += label
        payload += data
    table += bytes(32)
    header_size = 104
    resource_at = header_size + len(table) + len(path_table) + 16
    header = (b'EXFS' + pack('3I4q', 1, 2, len(entries), header_size, len(table),
                             len(path_table), resource_at)).ljust(header_size, b'\0')
    return (header + table + path_table).ljust(resource_at, b'\0') + payload


def frames(entries):
    payload = bytearray(b'PL00' + pack('HiiII', len(entries), 8, -2, 30, 22))
    rows = []
    for i, (x, y, width, height, depth, pixels) in enumerate(entries):
        payload += pack('iiIIi', x, y, width, height, depth) + pixels
        stride = width * depth
        top_down = b''.join(pixels[pos:pos + stride] for pos in range(len(pixels) - stride, -1, -stride))
        if depth == 1:
            bgra = b''.join(bytes([p, p, p, 255]) for p in top_down)
        elif depth == 3:
            bgra = b''.join(top_down[pos:pos + 3] + b'\xff' for pos in range(0, len(top_down), 3))
        else:
            bgra = top_down
        name = f'picture#{i:02d}'
        rows.append(dict(name=name, extracted=name+'.png', category=IMAGE,
                         geometry=[x, y, width, height], referenceSha256=digest(pixels),
                         expectedRefPixels=digest(bgra).lower()))
    return payload, rows


def af01_pack(commands):
    bits = ''
    for step in commands:
        if isinstance(step, bytes):
            bits += ''.join('1' + f'{value:08b}' for value in step)
        else:
            offset, count = step
            bits += '0' + f'{offset:012b}' + f'{count - 2:04b}'
    bits += '0' * (-len(bits) % 8)
    return bytes(int(bits[pos:pos + 8], 2) for pos in range(0, len(bits), 8))


def af01(items):
    body = bytearray()
    index = bytearray()
    for name, plain, compressed in items:
        field = bytes(x ^ 255 for x in name.encode('cp932'))
        meta = pack('I', len(field)) + field
        payload = compressed if compressed is not None else plain
        metadata = meta + pack('HII', int(compressed is not None), len(payload), len(plain))
        index += metadata
        body += metadata if compressed is not None else metadata[:-4]
        body += payload
    return b'AF01' + pack('II', 0, 4 + len(body)) + body + index


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, leaf, data, rows, variant):
        key = 'fr' + str(len(cases) + 1).zfill(3)
        source = Path(key) / leaf
        target = root / '构造输入' / source
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        cases.append(dict(id=key, tag=tag, owner=OWNERS[tag], sample='构造文件', variant=variant,
                          source=source.as_posix(), sourceSha256=digest(data), rows=rows))
        return data

    png = make_png(1, 3, bytes.fromhex('11ffffaa 26ab0079 777777cc'))
    text = b'Text file for archive tests.\r\n' * 3
    exfs_entries = [('notes/小猫.txt', text), ('art/menu.png', png)]
    exfs_rows = [row('notes/小猫.txt', text), row('art/menu.png', png, IMAGE)]
    emit('PACK/EXFS', 'resource.pack', exfs(exfs_entries, legacy=True), exfs_rows,
         '原版行分隔 UTF-8 路径和填充目录表')
    (root / '较新布局').mkdir(exist_ok=True)
    (root / '较新布局' / 'resource.pack').write_bytes(exfs(exfs_entries))
    dump(root / '较新布局期望.json', exfs_rows)

    animation, rows = frames([(-4, 3, 2, 2, 1, bytes.fromhex('00 35 8e e1')),
                              (7, -12, 2, 2, 3, bytes.fromhex('0024be b27f00 a65f92 c31827')),
                              (6, 5, 2, 3, 4, bytes.fromhex('119543ff b877ec85 61af09ff e9053671 a8d61500 1d6492d9'))])
    emit('PL00/KAGUYA', 'picture.plt', animation, rows, '灰度、BGR 和 BGRA 帧，独立负坐标及自下而上行顺序')

    commands = [b'ABCD', (1, 12), b'\r\nEnd of text.\r\n']
    decompressed = b'ABCD'*4 + commands[2]
    emit('ARC/AF01', 'resource.arc', af01([('\\画像\\item.png', png, None),
          ('notes.txt', decompressed, af01_pack(commands))]),
          [row('画像/item.png', png, IMAGE), row('notes.txt', decompressed)],
          '末尾索引、可变成员头、CP932 名称和 12 位滑窗回引')

    # Keep standalone picture signatures out of the malformed directory controls.
    fs = exfs([('notes/小猫.txt', text), ('manual.txt', text)], legacy=True)
    packer = af01([('notes.txt', text, None), ('script.txt', decompressed, af01_pack(commands))])
    malformed = [
        ('PACK/EXFS', 'broken.pack', fs[:8] + pack('I', 1) + fs[12:16] + pack('q', 79) + fs[24:]),
        ('PACK/EXFS', 'broken.pack', fs[:120] + pack('q', 0x200000) + fs[128:]),
        ('PL00/KAGUYA', 'broken.plt', animation[:39]),
        ('PL00/KAGUYA', 'broken.plt', animation[:38] + pack('I', 2) + animation[42:]),
        ('ARC/AF01', 'broken.arc', packer[:8] + pack('I', 0x1ffff) + packer[12:]),
        ('ARC/AF01', 'broken.arc', packer[:-1]),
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


def check_newer_exfs(root, output, command):
    """Check the length-indexed layout from the newer pinned source."""
    trials = scan(command, root / '较新布局', output / '较新布局扫描.json')
    accepted = [trial['reader'] for trial in trials if trial['reason'] == 'accepted']
    assert accepted == [OWNERS['PACK/EXFS']], trials
    designated = output / '较新布局项目'
    run(*command, '--extract', root / '较新布局', '--output', designated, '--rules-only', '--no-compose')
    actual = lines(designated / 'assets.jsonl')
    expected = read(root / '较新布局期望.json')
    assert len(expected) == len(actual)
    for left, right in zip(expected, actual):
        assert left['name'] == right['originalName'].replace('\\', '/')
        assert left['sha256'] == right['sha256'] == digest(Path(right['rawPath']).read_bytes())
        assert not right['error']
    dump(output / '较新布局验收.json', expected)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=('create', 'baseline', 'verify'))
    parser.add_argument('root', type=Path)
    parser.add_argument('output', type=Path, nargs='?')
    parser.add_argument('command', nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if args.action == 'create':
        create(args.root)
    else:
        command = args.command[1:] if args.command[0] == '--' else args.command
        verify(args.root, args.output, command, args.action == 'baseline', 'PcFrameArchiveReaders.cs')
        if args.action == 'verify':
            check_newer_exfs(args.root, args.output, command)
