"""Construct and verify the installed Hibiki Works DAT archive layout."""
from base64 import b64decode
import gzip
import hashlib
import json
from pathlib import Path
import struct
import sys
import zlib

from pc_archive_folder_ports import IMAGE, digest, dump, lines, make_png, pack, read, row, run, scan, verify


TAG = 'DAT/hibiki'
OWNER = 'ArcFormats|GameRes.Formats.YaneSDK.HDatOpener'
REFERENCE_TITLE = 'Niizuma Lovely x Cation'
ROW_BYTES = 266


def indexed_archive(entries, key, external=False):
    directory = bytearray(pack('H', len(entries)))
    start = 2 + ROW_BYTES * len(entries)
    payload = bytearray()
    for name, data, gap in entries:
        payload.extend(b'\x9f' * gap)
        field = name.encode('cp932')
        assert len(field) < 256
        directory.extend(field.ljust(256, b'\0'))
        directory.extend(pack('HII', 0x4631, len(data), start + len(payload)))
        payload.extend(prefix(data, key))
    index = bytes(value ^ 0x80 for value in directory)
    header = index[:2].ljust(len(index), b'\x4d') if external else index
    return header + payload, index


def prefix(data, key):
    masked = min(len(data), len(key))
    return bytes(data[i] ^ key[i] for i in range(masked)) + data[masked:]


def sized_png(start, size):
    keyword = b'Comment\0'
    fill = size - len(start) - len(keyword) - 12
    assert fill >= 0
    payload = b'tEXt' + keyword + b'.' * fill
    return start[:-12] + struct.pack('>I', len(payload) - 4) + payload + struct.pack('>I', zlib.crc32(payload)) + start[-12:]


def profile_archive(stored, key):
    limit = max(entry['offset'] + entry['size'] for entry in stored)
    buffer = bytearray(limit)
    buffer[:2] = pack('H', len(stored) ^ 0x8080)
    end = 2 + ROW_BYTES * len(stored)
    buffer[2:end] = b'\x80' * (end - 2)
    rows = []
    for i, entry in enumerate(stored):
        name, begin, size = entry['name'], entry['offset'], entry['size']
        ext = Path(name).suffix.lower()
        if ext == '.png':
            start = make_png(2, 1, bytes((i, 25, 71, 109, 45, i, 202, 255)))
            start = sized_png(start, size)
            category = '界面'
        elif ext == '.ogg':
            start = bytes((i, 140, 51, 11))
            category = '音效'
        elif ext == '.xls':
            start = bytes((i, 36, 83, 9))
            category = '其他资源'
        else:
            start = f'fixture_{i},1\r\n'.encode('ascii')
            category = '脚本与配置'
        data = start[:size].ljust(size, b'\0')
        assert begin >= end
        buffer[begin:begin + size] = prefix(data, key)
        rows.append(row(name, data, category))
    return bytes(buffer), rows


def create(root, profile_path):
    with gzip.open(profile_path, 'rt', encoding='utf-8') as stream:
        profile, = json.load(stream)
    assert profile['name'] == REFERENCE_TITLE
    key = b64decode(profile['contentKey'], validate=True)
    assert len(key) == 259
    cases, malformed = [], []
    root.mkdir(parents=True, exist_ok=True)

    def write(folder, relative, data):
        target = root / folder / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)

    def emit(name, body, rows, variant, sidecar=None, init_member=None):
        identity = f'hibiki_{len(cases):02d}'
        path = Path(identity) / name
        write('构造输入', path, body)
        if sidecar is not None:
            write('构造输入', path.with_suffix('.lst'), sidecar)
        case = dict(tag=TAG, id=identity, owner=OWNER, source=path.as_posix(), sample='构造文件',
                    sourceSha256=digest(body), referenceScheme=REFERENCE_TITLE, rows=rows, variant=variant)
        if sidecar is not None:
            case['indexDependencies'] = [path.with_suffix('.lst').name]
        if init_member is not None:
            init_path, member_name, index = init_member
            init, _ = indexed_archive([(member_name, index, 0)], key)
            write('构造输入', Path(identity) / init_path, init)
            case['otherOwners'] = {init_path: OWNER}
            case['indexDependencies'] = [init_path]
            if init_path == 'init.dat':
                case['companionRows'] = [dict(package=init_path, name=member_name, sha256=digest(index))]
        cases.append(case)

    def reject(name, body, sidecar=None, stock_rejects=False):
        path = Path(f'invalid_{len(malformed):02d}') / name
        write('反例', path, body)
        if sidecar is not None:
            write('反例', path.with_suffix('.lst'), sidecar)
        malformed.append(dict(tag=TAG, owner=OWNER, source=path.as_posix(), stockRejects=stock_rejects))

    pic = make_png(2, 1, bytes.fromhex('4d271487 0a1f678d'))
    text = (b'Preferences for the visible menu.\r\n' * 15)
    content = [('写真.png', pic, 7), ('notes.txt', text, 4)]
    rows = [row('写真.png', pic, IMAGE), row('notes.txt', text)]
    inline, index = indexed_archive(content, key)
    emit('hbk_inline.dat', inline, rows, '内联 CP932 目录，短载荷和 259 字节密钥之后的原样尾部')
    external, _ = indexed_archive(content, key, external=True)
    emit('hbk_external.dat', external, rows, '同名独立 LST 优先于内联保留区，DAT 绝对载荷地址', index)

    stored = profile['arcMap']['system.dat']
    mapped, map_rows = profile_archive(stored, key)
    emit('system.dat', mapped, map_rows, '已安装配置的 system.dat 目录表覆盖内联空条目')
    fallback, _ = indexed_archive([('options.txt', text, 0)], key)
    emit('system.dat', fallback, [row('options.txt', text)], '内联数量不同于同名配置表时读取内联目录')
    for init_path in ('init.dat', 'arc/init.dat'):
        emit('hbk_nested.dat', external, rows, f'从 {init_path} 的载荷恢复同名 LST',
             init_member=(init_path, 'hbk_nested.lst', index))

    reject('signed_count.dat', pack('H', 0x8001 ^ 0x8080) + bytes(400))
    reject('short_directory.dat', inline[:221])
    bad_offset = bytearray(inline)
    bad_offset[264:268] = bytes(value ^ 0x80 for value in pack('I', 12))
    reject('directory_offset.dat', bad_offset)
    reject('short_lst.dat', external, index[:-2])
    reject('out_of_bounds.dat', inline[:-33])
    reject('system.dat', mapped[:45000])
    unrelated = bytearray(len(mapped))
    unrelated[:2] = mapped[:2]
    reject('system.dat', unrelated)
    single_img = next(item for item in stored if item['name'].endswith('.png'))
    first_png = single_img['offset']
    unrelated[first_png:first_png + len(pic)] = prefix(pic, key)
    reject('system.dat', unrelated)
    early_offset = bytearray(index)
    early_offset[264:268] = bytes(value ^ 0x80 for value in pack('I', 12))
    reject('lst_offset_inside_directory.dat', external, early_offset, stock_rejects=True)
    reject('byte.dat', b'\x81')

    different_rows = [(f'alternate_{i:03d}.txt', text, 0) for i in range(len(stored))]
    for label in ('inline', 'lst'):
        different, alternate_index = indexed_archive(different_rows, key, external=label == 'lst')
        assert len(different) < len(mapped)
        write('同名有效目录', Path(label) / 'system.dat', different.ljust(len(mapped), b'\0'))
        if label == 'lst':
            write('同名有效目录', Path(label) / 'system.lst', alternate_index)
    dump(root / '同名有效目录期望.json', [row(name, data) for name, data, _ in different_rows])
    dump(root / '构造样本期望.json', cases)
    dump(root / '反例期望.json', malformed)


def verify_dependencies(root, output):
    for case in read(root / '构造样本期望.json'):
        archive = (root / '构造输入' / case['source']).resolve()
        folder = archive.parent
        expected_paths = [(folder / part).resolve() for part in case.get('indexDependencies', [])]
        document = read(output / case['id'] / 'bluebox.project.json')
        fingerprints = document['sourceFingerprints']
        dependencies = {Path(name).resolve(): [Path(file).resolve() for file in files]
                        for name, files in document['archiveCompanions'].items()}
        assert dependencies[archive] == expected_paths, (case['id'], dependencies)
        for part in case.get('indexDependencies', []):
            dependency = (folder / part).resolve()
            with dependency.open('rb') as stream:
                expected = hashlib.file_digest(stream, 'sha256').hexdigest().upper()
            assert fingerprints[str(dependency)] == expected, (case['id'], part)


def verify_profile_guard(root, output, command):
    expected = [(r['name'], r['sha256']) for r in read(root / '同名有效目录期望.json')]
    for label in ('inline', 'lst'):
        folder = root / '同名有效目录' / label
        trial = scan(command, folder, output / f'same-count-{label}.json')
        accepted = [(v['source'], v['reader']) for v in trial if v['reason'] == 'accepted']
        assert accepted == [('system.dat', OWNER)], (label, accepted)
        target = output / f'same-count-{label}'
        run(*command, '--extract', folder, '--output', target, '--rules-only', '--no-compose')
        status = read(target / '运行结果.json')
        assert status['unreadablePackages'] == status['unexportedEntries'] == 0, (label, status)
        actual = [(r['originalName'], r['sha256']) for r in lines(target / 'assets.jsonl')]
        assert actual == expected, (label, actual[:3], expected[:3])
    print(f'2 same-name/count/length archives used their own inline or LST directory, {len(expected) * 2} entries')


def verify_addendum(root, output, command):
    controls = root / '补验'
    if not controls.is_dir():
        return

    folder = controls / 'inline-with-unknown-init'
    report = output / '未知同目录文件扫描.json'
    trials = scan(command, folder, report)
    assert any(trial['reader'] == OWNER and trial['source'] == 'hbk_inline.dat'
               and trial['reason'] == 'accepted' for trial in trials)
    coverage = [row for game in read(report)['candidates'] for row in game['packageCoverage']]
    assert any(row['source'] == 'init.dat' and row['format'] == '待识别封包' for row in coverage), coverage

    folder = controls / 'igs-duplicate-archive-name'
    trials = scan(command, folder, output / '重复名称索引扫描.json')
    relevant = [trial['reason'] for trial in trials if trial['source'] == 'resources.dat'
                and trial['reader'] == 'ArcExtra|GameRes.Formats.CellWorks.IgsDatOpener']
    assert relevant == ['directory-invalid'], relevant

    folder = controls / 'valid-inline-over-fixed-hibiki'
    target = output / '有效内联目录'
    run(*command, '--extract', folder, '--output', target, '--rules-only', '--no-compose')
    assets = lines(target / 'assets.jsonl')
    names = read(controls / '有效内联目录预期.json')
    fixed = next(case for case in read(root / '构造样本期望.json') if case['id'] == 'hibiki_02')
    hashes = [row['sha256'].upper() for row in fixed['rows']]
    assert [asset['originalName'] for asset in assets] == names, assets[:3]
    assert [digest(Path(asset['rawPath']).read_bytes()).upper() for asset in assets] == hashes
    dump(output / '补验结果.json', dict(unknownInitReported=True, duplicateIgsArchiveNameRejected=True,
                                     validInlineEntries=len(assets)))
    print(f'Unrelated init reported, duplicate IGS name rejected, {len(assets)} literal Hibiki entries preserved')


def verify_streaming(root, output, profile_path, command):
    root.mkdir(parents=True, exist_ok=True)
    with gzip.open(profile_path, 'rt', encoding='utf-8') as stream:
        profile, = json.load(stream)
    key = b64decode(profile['contentKey'], validate=True)
    length = 128 * (1 << 20) + 19
    name = 'large_member.bin'
    head = b'Uncompressed Hibiki test entry'.ljust(len(key), b'!')
    tail = b'Tail stays unmodified.'
    directory, _ = indexed_archive([(name, b'', 0)], key)
    directory = bytearray(directory)
    directory[260:264] = bytes(value ^ 0x80 for value in pack('I', length))
    with (root / 'large_member.dat').open('wb') as stream:
        stream.write(directory)
        stream.write(prefix(head, key))
        stream.seek(len(directory) + length - len(tail))
        stream.write(tail)

    digestor = hashlib.sha256(head)
    gap = length - len(head) - len(tail)
    zero = bytes(1 << 20)
    entire, remainder = divmod(gap, len(zero))
    for _ in range(entire):
        digestor.update(zero)
    digestor.update(zero[:remainder])
    digestor.update(tail)
    expected = digestor.hexdigest().upper()

    run(*command, '--extract', root, '--output', output, '--rules-only', '--no-compose')
    asset, = lines(output / 'assets.jsonl')
    assert asset['originalName'] == name and asset['decodedSize'] == length and not asset['error'], asset
    with Path(asset['rawPath']).open('rb') as stream:
        assert hashlib.file_digest(stream, 'sha256').hexdigest().upper() == asset['sha256'] == expected, asset
    print(f'{length} streamed bytes with configured prefix, SHA-256 {expected}')


def pack_profile(source, output):
    profile, = read(source)
    profile['arcMap'] = {'system.dat': profile['arcMap']['system.dat']}
    data = json.dumps([profile], ensure_ascii=False, separators=(',', ':')).encode('utf-8')
    output.write_bytes(gzip.compress(data, mtime=0))


if __name__ == '__main__':
    action, root = sys.argv[1], Path(sys.argv[2])
    if action == 'create':
        create(root, Path(sys.argv[3]))
    elif action in ('baseline', 'verify'):
        output = Path(sys.argv[3])
        verify(root, output, sys.argv[4:], action == 'baseline', 'HibikiWorksArchives.cs')
        if action == 'verify':
            verify_dependencies(root, output)
            verify_profile_guard(root, output, sys.argv[4:])
            verify_addendum(root, output, sys.argv[4:])
            report = output / '封包验收明细.json'
            results = read(report)
            for case in results:
                case['scope'] = ('Hibiki Works 的 CP932 内联目录、同名 LST 及 init.dat 内的 LST。'
                                 '《Niizuma Lovely x Cation》的 system.dat 在内联目录无效时，以通过解密 PNG 头部复核的固定表读取。')
                case['referenceMode'] = 'original-explicit-profile'
                case['reference'] = ('本机原版显式传入已安装配置，直接调用 HDatOpener 及 OpenEntry，'
                                     '逐项核对名称及 SHA-256。')
            dump(report, results)
    elif action == 'stream':
        verify_streaming(root, Path(sys.argv[3]), Path(sys.argv[4]), sys.argv[5:])
    elif action == 'pack-profile':
        pack_profile(root, Path(sys.argv[3]))
    else:
        raise ValueError(action)
