"""Construct and verify BOX, PCARC, DAT/GDP, NKPACK and PidaV1 folders."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import gzip
import hashlib
import json
from pathlib import Path
import struct
import subprocess
import zlib


OWNERS = {
    'BOX': 'ArcFormats|GameRes.Formats.Aoi.BoxOpener',
    'PCARC': 'ArcFormats|GameRes.Formats.FrontierWorks.PcArcOpener',
    'DAT/GDP': 'ArcFormats|GameRes.Formats.Guyzware.GdpOpener',
    'NKPACK/NekoNovel': 'ArcFormats|GameRes.Formats.NekoNovel.NkpackOpener',
    'PidaV1': 'ArcFormats|GameRes.Formats.CatSystem.PidaOpenerV1',
}
SCRIPT = '脚本与配置'
SCENE = '剧情脚本'
IMAGE = '其他图像'


def pack(fmt, *values):
    return struct.pack('<' + fmt, *values)


def digest(data):
    return hashlib.sha256(data).hexdigest().upper()


def dump(path, rows):
    path.write_text(json.dumps(rows, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')


def read(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def lines(path):
    return [json.loads(line) for line in path.read_text(encoding='utf-8-sig').splitlines() if line]


def row(name, data, category=SCRIPT, **fields):
    return {'name': name, 'sha256': digest(data), 'category': category, **fields}


def make_png(width, height, rgba):
    def chunk(kind, data):
        return (struct.pack('>I', len(data)) + kind + data +
                struct.pack('>I', zlib.crc32(kind + data)))

    pixels = b''.join(b'\0' + rgba[y * width * 4:(y + 1) * width * 4] for y in range(height))
    return (b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', width, height, 8, 6, 0, 0, 0)) +
            chunk(b'IDAT', zlib.compress(pixels)) + chunk(b'IEND', b''))


def make_box(stamp, key, entries, named):
    pos = (16 + 24 * len(entries)) if named else (12 + 4 * len(entries))
    headers = bytearray(bytes(4) if named else b'')
    body = bytearray()
    for name, data in entries:
        headers += (pack('16sII', name.encode('cp932'), pos, len(data)) if named else pack('I', pos))
        body.extend(value ^ key for value in data)
        pos += len(data)
    return stamp + pack('I', len(entries)) + headers + body


def make_pcarc(groups):
    data_at = 0x190 + (len(groups) + sum(len(entries) for _, entries in groups)) * 0x50
    start = 0x190
    table = bytearray()
    positions = bytearray()
    body = bytearray()
    for directory, entries in groups:
        positions += pack('q', start + len(table))
        table += pack('64sI12x', directory.encode('cp932'), len(entries))
        for name, data in entries:
            table += pack('64sqI4x', name.encode('cp932'), len(body), len(data))
            body += data
    header = b'0100' + pack('Iq', len(groups), data_at) + positions
    return header.ljust(start, b'\0') + table + body


def make_gdp(entries, variable):
    names = []
    for name, _ in entries:
        raw = name.encode('cp932')
        names.append((bytes([len(raw) + 1]) + raw + b'\0') if variable else raw.ljust(32, b'\0'))
    pos = 4 + sum(len(name) + 8 for name in names)
    index = bytearray(pack('I', len(entries)))
    body = bytearray()
    for name, (_, data) in zip(names, entries):
        index += name + pack('II', pos, len(data))
        pos += len(data)
        body += data
    return index + body


def make_nkpack(entries):
    def encoded(value):
        return pack('I', len(value)) + value

    header = encoded(b'NKNOEVL PACKAGE')
    body = bytearray()
    table = bytearray(encoded(b'INDEX') + pack('I', len(entries)))
    for name, data in entries:
        stored = zlib.compress(data)
        table += encoded(name.encode('utf-8'))
        table += pack('III', (len(header) + len(body)) ^ 0xffffffff, len(data), len(stored) ^ 0xffffffff)
        body += stored
    return header + body + table + pack('I', (len(header) + len(body)) ^ 0xffffffff)


def make_pida(entries):
    index = bytearray(bytes.fromhex('7323F26D') + bytes(4))
    body = bytearray()
    for name, data, width, height, x, y in entries:
        raw = name.encode('utf-16-le')
        length = len(raw)
        while length > 127:
            index.append(0x80 | (length & 0x7f))
            length >>= 7
        index.append(length)
        index += raw + pack('IHHhh', len(body), width, height, x, y)
        body += data
    return index + bytes(1) + body


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, leaf, data, rows, variant):
        key = 'pc' + str(len(cases) + 1).zfill(3)
        source = Path(key) / leaf
        target = root / '构造输入' / source
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        cases.append(dict(id=key, tag=tag, owner=OWNERS[tag], sample='构造文件', variant=variant,
                          source=source.as_posix(), sourceSha256=digest(data), rows=rows))
        return data

    script = (b'[Scene test]\r\n' + b'Guide.\r\n' * 21)
    alternate = b'Character leaves stage.\r\nPlayed after entrance.\r\n'
    png = make_png(2, 2, bytes.fromhex('1a05d0ff 2a3f4ff0 9f730fff 400098ff'))
    second_png = make_png(3, 1, bytes.fromhex('19abcdff 12566380 abcbefff'))

    for version, key, stamp in [(4, 0xad, b'AOIBOX4 '), (5, 0xad, b'AOIBOX5 '),
                                (6, 0xb4, b'AOIBOX6\0'), (7, 0xb4, b'AOIBOX7\0'),
                                (10, 0xb2, b'AOIBX10\0'), (12, 0xa5, b'AOIBX12\0')]:
        names = ['scene#00.evt', 'scene#01.evt'] if version <= 5 else ['幕１.evt', 'ending.txt']
        entries = list(zip(names, [script, alternate]))
        emit('BOX', 'scene.box', make_box(stamp, key, entries, version > 5),
             [row(name, data, SCENE) for name, data in entries], f'版本 {version}，两个解密脚本')

    pcarc = emit('PCARC', 'assets.pcarc',
                 make_pcarc([('', [('config.txt', script)]),
                             ('画像/', [('bg.png.gz', gzip.compress(png, mtime=0)), ('readme.txt', alternate)])]),
                 [row('config.txt', script), row('画像/bg.png.gz', png, IMAGE, extracted='画像/bg.png'),
                  row('画像/readme.txt', alternate)], '根目录与子目录，64 位地址和 GZip 条目')

    gdp_fixed = None
    for is_variable in (False, True):
        entries = [('Scene.txt' if not is_variable else '場面.txt', script), ('picture.png', png)]
        sample = emit('DAT/GDP', 'assets.dat', make_gdp(entries, is_variable),
                      [row(entries[0][0], script), row('picture.png', png, IMAGE)],
                      '字节长度和零结尾名称' if is_variable else '32 字节定长名称')
        if not is_variable:
            gdp_fixed = sample

    neko = emit('NKPACK/NekoNovel', 'assets.nkpack',
                make_nkpack([('第一幕/記録.txt', script), ('art/menu.png', png)]),
                [row('第一幕/記録.txt', script), row('art/menu.png', png, IMAGE)],
                'UTF-8 路径，末尾取反索引偏移和 zlib 条目')

    long_name = 'panels/' + '日' * 67 + '.png'
    pida = emit('PidaV1', 'sprites.pida',
                make_pida([('画面.png', png, 2, 2, -4, 11), (long_name, second_png, 3, 1, 31, -19)]),
                [row('画面.png', png, IMAGE, geometry=[-4, 11, 2, 2]),
                 row(long_name, second_png, IMAGE, geometry=[31, -19, 3, 1])],
                '两种字符串长度字段，负坐标和原始 PNG')

    def replace(data, at, replacement):
        return data[:at] + replacement + data[at + len(replacement):]

    invalid = [
        ('BOX', 'broken.box', make_box(b'AOIBOX7\0', 0xb4, [('bad.evt', script)], True)[:24]),
        ('BOX', 'overlap.box', replace(make_box(b'AOIBOX5 ', 0xad, [('bad.evt', script)], False), 12, pack('I', 12))),
        ('PCARC', 'broken.pcarc', replace(pcarc, 0x190 + 0x50 + 0x40, pack('q', -1))),
        ('DAT/GDP', 'backward.dat', replace(gdp_fixed, 36, pack('I', 4))),
        ('DAT/GDP', 'arena.dat', pack('I', 1) + b'\x06escape.txt\0' + pack('II', 13, 1) + bytes(64)),
        ('NKPACK/NekoNovel', 'broken.nkpack', neko[:-4] + pack('I', 0xffffffff)),
        ('PidaV1', 'broken.pida', replace(pida, 9 + len('画面.png'.encode('utf-16-le')), pack('I', len(pida)))),
    ]
    negatives = []
    for number, (tag, filename, data) in enumerate(invalid, 1):
        relative = Path(f'bad{number:03d}') / filename
        target = root / '反例' / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        negatives.append(dict(tag=tag, owner=OWNERS[tag], source=relative.as_posix()))

    dump(root / '构造样本期望.json', cases)
    dump(root / '反例期望.json', negatives)
    (root / '同布局对照').mkdir(exist_ok=True)
    (root / '同布局对照' / 'assets.arc').write_bytes(gdp_fixed)


def run(*command):
    proc = subprocess.run([str(part) for part in command], capture_output=True, check=False)
    if proc.returncode:
        raise RuntimeError((proc.returncode, proc.stdout.decode('utf-8', errors='replace'),
                            proc.stderr.decode('utf-8', errors='replace')))


def scan(command, path, report):
    run(*command, '--scan', path, '--report', report, '--rules-only')
    return read(report)['readerTrials']


def verify(root, output, command, baseline, implementation='PcArchiveReaders.cs'):
    cases = read(root / '构造样本期望.json')
    output.mkdir(parents=True, exist_ok=True)
    originals = {} if baseline else {r['source']: r for r in read(root / '原版构造样本.json')}

    def verify_case(case):
        folder = (root / '构造输入' / case['source']).parent
        owner = case['owner']
        trials = scan(command, folder, output / (case['id'] + '.json'))
        accepted = [t for t in trials if t['reason'] == 'accepted']
        same = lambda source: source.replace('\\', '/') == Path(case['source']).name
        if baseline:
            assert not any(t['reader'] == owner for t in accepted), (case['id'], accepted)
            return case
        own = [trial['reader'] for trial in accepted if same(trial['source'])]
        others = {trial['source'].replace('\\', '/'): trial['reader'] for trial in accepted if not same(trial['source'])}
        assert own == [owner] and others == case.get('otherOwners', {}), (case['id'], trials)
        assert digest((root / '构造输入' / case['source']).read_bytes()) == case['sourceSha256']
        project = output / case['id']
        run(*command, '--extract', folder, '--output', project, '--rules-only', '--no-compose')
        stats = read(project / '运行结果.json')
        all_assets = lines(project / 'assets.jsonl')
        assets = [asset for asset in all_assets if same(asset['package'])]
        organized = {record['id']: record for record in lines(project / '整理结果' / '资源清单.jsonl')}
        reference = originals[case['source']]
        assert reference.get('owner') == owner, (case['id'], reference)
        assert stats['unreadablePackages'] == stats['unexportedEntries'] == 0, (case['id'], stats)
        assert len(assets) == len(case['rows']) == len(reference['rows']), (case['id'], assets, reference)
        other_assets = [asset for asset in all_assets if not same(asset['package'])]
        actual_companions = [(asset['package'].replace('\\', '/'), asset['originalName'], asset['sha256']) for asset in other_assets]
        expected_companions = [(entry['package'], entry['name'], entry['sha256']) for entry in case.get('companionRows', [])]
        assert actual_companions == expected_companions, (case['id'], actual_companions, expected_companions)
        for asset, record, expected in zip(assets, reference['rows'], case['rows']):
            assert asset['originalName'].replace('\\', '/') == expected['name'] == record['name'].replace('\\', '/'), (case['id'], asset, record)
            assert asset['name'].replace('\\', '/') == expected.get('extracted', expected['name']), (case['id'], asset)
            assert record['sha256'] == expected.get('referenceSha256', expected.get('sha256')), (case['id'], record, expected)
            if 'sha256' in expected:
                assert asset['sha256'] == expected['sha256'], (case['id'], asset, expected)
            else:
                assert 'expectedRefPixels' in expected, (case['id'], expected)
            assert not asset['error'] and digest(Path(asset['rawPath']).read_bytes()) == asset['sha256'], (case['id'], asset)
            manifest = organized[asset['id']]
            assert manifest['category'] == expected['category'], (case['id'], manifest)
            organized_file = project / '整理结果' / manifest['output']
            assert digest(organized_file.read_bytes()) == (asset.get('videoSha256') or asset.get('previewSha256') or asset['sha256']), (case['id'], manifest)
            if 'geometry' in expected:
                assert [asset[k] for k in ('offsetX', 'offsetY', 'width', 'height')] == expected['geometry'], (case['id'], asset)
            if 'expectedRefPixels' in expected:
                assert record['pixels'] == expected['expectedRefPixels'], (case['id'], record)
                from PIL import Image
                with Image.open(organized_file) as decoded:
                    pixels = decoded.convert('RGBA').tobytes('raw', 'BGRA')
                assert digest(pixels).lower() == expected['expectedRefPixels'], (case['id'], asset)
        comparison = ('GARbro 目录名称、原始像素载荷及导出图像像素一致'
                      if any('expectedRefPixels' in row and 'sha256' not in row for row in case['rows'])
                      else 'GARbro 目录名称及每个条目的 SHA-256 一致')
        return {**case, 'source': '构造输入/' + case['source'], 'entries': len(assets), 'implementation': implementation,
                'scope': '独立检索、逐项提取，核对整理后的名称、尺寸和载荷。',
                'referenceMode': reference.get('referenceMode', 'original'),
                'reference': comparison}

    result = []
    errors = []
    with ThreadPoolExecutor(max_workers=3) as executor:
        futures = [executor.submit(verify_case, case) for case in cases]
        for case, future in zip(cases, futures):
            try:
                result.append(future.result())
            except (AssertionError, OSError, KeyError, RuntimeError, ValueError) as error:
                errors.append(dict(tag=case['tag'], id=case['id'], error=str(error)))
    if errors:
        dump(output / '待修.json', errors)
        for error in errors:
            print(error['id'], error['tag'], error['error'][:900])
        raise SystemExit(1)
    if baseline:
        print(f'{len(result)} expected baseline misses')
        return

    malformed = read(root / '反例期望.json')
    rejected = scan(command, root / '反例', output / '反例扫描.json')
    for case in malformed:
        matching = [t for t in rejected if t['source'].replace('\\', '/') == case['source']]
        assert not any(t['reason'] == 'accepted' for t in matching), (case, matching)
    rejected_output = output / '反例项目'
    run(*command, '--extract', root / '反例', '--output', rejected_output, '--rules-only', '--no-compose')
    assert read(rejected_output / '运行结果.json')['assets'] == 0
    assert not lines(rejected_output / 'assets.jsonl')
    if (root / '同布局对照').exists():
        equivalent = scan(command, root / '同布局对照', output / '同布局对照.json')
        assert not any(t['reader'] == OWNERS['DAT/GDP'] for t in equivalent), equivalent
        assert any(t['reader'] == 'ArcFormats|GameRes.Formats.Silky.ArcOpener' and
                   t['reason'] == 'accepted' for t in equivalent), equivalent
    if (root / '同签名分流.json').exists():
        reference = {r['source']: r['owner'] for r in read(root / '同签名分流.json')}
        shared = scan(command, root / '同签名分流', output / '同签名分流.json')
        accepted = {t['source'].replace('\\', '/'): t['reader'] for t in shared if t['reason'] == 'accepted'}
        assert accepted == reference, (shared, reference)
    dump(output / '通过.json', result)
    dump(output / '待修.json', [])
    dump(output / '封包验收明细.json', result)
    dump(output / '窗口输入.json', [dict(key=case['id'], reader=case['owner'],
         folder=str((root / case['source']).parent.resolve()), reference=str((output / case['id']).resolve()))
         for case in result])
    print(f"{len({c['owner'] for c in result})} readers, {len(result)} archives, "
          f"{sum(c['entries'] for c in result)} entries, {len(malformed)} rejected controls" +
          (', and one existing reader retained for a matching layout' if (root / '同布局对照').exists() else ''))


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
        verify(args.root, args.output, command, args.action == 'baseline')
