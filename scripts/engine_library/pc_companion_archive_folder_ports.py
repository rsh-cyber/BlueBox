"""Construct and verify SAS5 GAR / SEP5 and Minori MIP folders."""

import argparse
from pathlib import Path
from subprocess import run

from pc_archive_folder_ports import IMAGE, digest, dump, lines, make_png, pack, read, row, scan, verify
from pc_archive_folder_ports import run as bluebox


OWNERS = {
    'GAR/SAS5': 'ArcFormats|GameRes.Formats.Sas5.GarOpener',
    'SEP5': 'ArcFormats|GameRes.Formats.Sas5.Sep5Opener',
    'MIP': 'ArcFormats|GameRes.Formats.Musica.MipOpener',
}
SEC5_OWNER = 'ArcFormats|GameRes.Formats.Sas5.Sec5Opener'


def gar(entries):
    body = bytearray()
    table = bytearray(pack('I28x', len(entries) + 1))
    for block, data in entries:
        table += pack('iIIII', block, 32 + len(body), 0, len(data), 0)
        body += data
    return b'GAR ' + pack('4Ii8x', 1, 32 + len(body), 0, 0, 21) + body + table


def sec_sections(magic, sections):
    payload = b''.join(name.encode('ascii') + pack('I', len(data)) + data for name, data in sections)
    return magic + bytes(4) + payload + b'ENDS'


def res2_labels(name, path, slot):
    names = bytearray()

    def put(text):
        encoded = text.encode('cp932')
        position = len(names)
        names.extend(pack('I', len(encoded)) + encoded)
        return b'\x91' + pack('h', position)

    rows = (pack('I', 1) + put('/ui-display-name') + put('video') + put('file-gar') + b'\x03' +
            put('path') + put(path) + put('arc-index') + b'\x80' + bytes([slot]) + put('arc-path') + put('/' + name))
    return pack('I', len(names)) + names + rows


def code_mask(data):
    previous = 0
    result = bytearray()
    for value in data:
        encrypted = value ^ previous
        result.append(encrypted)
        previous = (previous + encrypted + 18) & 255
    return result


def patch_literals(data):
    return b''.join(b'\xff\xff' + data[i:i + 16] for i in range(0, len(data), 16))


def patch_commands(original, desired):
    base = 8
    control = pack('iii', base, len(desired) - base, 0)
    changes = bytes((new - old) & 255 for old, new in zip(original[:base], desired[:base]))
    chunks = (patch_literals(control), changes, desired[base:])
    return pack('B7I', 1, *map(len, chunks), len(control), len(changes), len(chunks[2]), len(desired)) + b''.join(chunks)


def bsf_exe(images, scripts):
    executable = bytearray(0x2200)
    executable[:2] = b'MZ'
    executable[0x3c:0x40] = pack('I', 0x80)
    executable[0x80:0x98] = b'PE\0\0' + pack('HHIIIHH', 0x14c, 1, 0, 0, 0, 224, 0x102)
    optional = bytearray(224)
    optional[:2] = pack('H', 0x10b)
    optional[16:40] = pack('6I', 0x2e000, 0x2e000, 0x2e000, 0x400000, 4096, 512)
    optional[56:64] = pack('II', 0x30000, 512)
    optional[68:70] = pack('H', 3)
    optional[72:96] = pack('6I', 0x100000, 0x1000, 0x100000, 0x1000, 0, 16)
    executable[0x98:0x178] = optional
    executable[0x178:0x1a0] = pack('8s6I2HI', b'.data', 0x2000, 0x2e000, 0x2000, 0x200, 0, 0, 0, 0, 0x40000040)
    for position, blobs in ((0x300, images), (0x13d0, scripts)):
        entries = b''.join(pack('II', 0, len(blob)) for blob in blobs)
        executable[position:position + len(entries)] = entries
    return executable


def create(root, ffmpeg):
    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(tag, leaf, data, rows, variant, sidecars=None, **fields):
        key = 'cm' + str(len(cases) + 1).zfill(3)
        source = Path(key) / leaf
        folder = root / '构造输入' / source.parent
        folder.mkdir(parents=True, exist_ok=True)
        (folder / source.name).write_bytes(data)
        for name, content in (sidecars or {}).items():
            (folder / name).write_bytes(content)
        cases.append(dict(id=key, tag=tag, owner=OWNERS[tag], sample='构造文件', variant=variant,
                          source=source.as_posix(), sourceSha256=digest(data), rows=rows, **fields))
        return data

    png = make_png(2, 2, bytes.fromhex('0083a7ff 616b00c1 ba674eff 000f0056'))
    png2 = make_png(4, 1, bytes.fromhex('348fabff 271b0061 9a67ffff 110f00ff'))
    text = b'Plain source sound index.\r\n' * 3
    video = run([str(ffmpeg), '-hide_banner', '-loglevel', 'error', '-f', 'lavfi', '-i',
                 'testsrc2=size=32x32:rate=25', '-frames:v', '3', '-c:v', 'mpeg2video', '-f', 'mpeg', '-'],
                capture_output=True, check=True).stdout
    assert video.startswith(b'\0\0\1\xba')
    gar_bytes = emit('GAR/SAS5', 'trailer.gar', gar([(20, png), (22, video)]),
                     [row('trailer#00000', png, IMAGE, extracted='trailer#00000.png'),
                      row('trailer#00001', video, '视频', extracted='trailer#00001.mpg')], '无配套索引，原始图像和 MPEG 视频')
    labels = res2_labels('video/予告.mpg', 'media.gar', 0)
    sec = sec_sections(b'SEC5', [('RES2', labels)])
    emit('GAR/SAS5', 'media.gar', gar([(22, video)]), [row('video/予告.mpg', video, '视频')],
         '同目录的 SEC5 RES2 名称映射', {'startup.sec5': sec}, otherOwners={'startup.sec5': SEC5_OWNER},
         companionRows=[dict(package='startup.sec5', name='RES2', sha256=digest(labels))])

    pictures = [png[8:], png2[8:]]
    scripts = [text, b'Another plain script.\r\n']
    executable = bsf_exe(pictures, scripts)

    def masked(data):
        return bytes(x ^ 255 for x in b''.join(data))

    for name, members, data in [('res.mip', [png, png2], masked(pictures)), ('sc.mip', scripts, masked(scripts))]:
        folder = root / '较新MIP索引' / Path(name).stem
        folder.mkdir(parents=True, exist_ok=True)
        (folder / name).write_bytes(data)
        (folder / 'BSF.exe').write_bytes(executable)
        suffix = '.png' if name == 'res.mip' else ''
        dump(folder.parent / (folder.name + '-期望.json'),
             [row(f'{i:04d}' + suffix, member) for i, member in enumerate(members)])

    sizes = read(Path(__file__).resolve().parent / 'companions' / 'MinoriBsfMips.json')['sc.mip']
    legacy_scripts = [f'Generated script section {i}.\r\n'.encode('ascii')[:size].ljust(size, b' ')
                      for i, size in enumerate(sizes)]
    emit('MIP', 'sc.mip', masked(legacy_scripts), [row(f'{i:04d}', data) for i, data in enumerate(legacy_scripts)],
         '已安装原版的 26 个固定脚本段，逐段复原并校验')

    original_code = b'old code example, end'
    desired_code = b'new episode record, final'
    replace = b'New name table records'
    base_name = 'original.sec5'
    orig = sec_sections(b'SEC5', [('RESR', text), ('RES2', b'Old table'), ('CODE', code_mask(original_code))])
    update = sec_sections(b'SEP5', [('OLDF', bytes(24) + base_name.encode('ascii') + b'\0'),
                                   ('RESR', bytes([0])), ('RES2', b'\1' + replace),
                                   ('CODE', b'\2' + code_mask(patch_commands(original_code, desired_code)))])
    emit('SEP5', 'upgrade.sep5', update, [row('RESR', text), row('RES2', replace), row('CODE', desired_code)],
         '借用原段、替换、压缩控制块及 CODE 补丁', {base_name: orig}, otherOwners={base_name: SEC5_OWNER},
         companionRows=[dict(package=base_name, name='RESR', sha256=digest(text)),
                        dict(package=base_name, name='RES2', sha256=digest(b'Old table')),
                        dict(package=base_name, name='CODE', sha256=digest(original_code))])

    malformed = [
        ('GAR/SAS5', 'broken.gar', gar_bytes[:28]),
        ('MIP', 'res.mip', masked(pictures)),
        ('SEP5', 'upgrade.sep5', update),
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

    groups = []
    for case in cases:
        group = root / '原版分组' / case['id']
        key = case['id']
        src = root / '构造输入' / key
        dest = group / '构造输入' / key
        dest.mkdir(parents=True, exist_ok=True)
        for file in src.iterdir():
            (dest / file.name).write_bytes(file.read_bytes())
        dump(group / '构造样本期望.json', [case])
        groups.append(dict(root=str(group.resolve()), workingDirectory=str(dest.resolve())))
    dump(root / '原版分组.json', groups)


def check_pe_mip(root, output, command):
    for stem in ('res', 'sc'):
        source = root / '较新MIP索引' / stem
        expected = read(source.parent / (stem + '-期望.json'))
        report = output / ('较新MIP-' + stem + '.json')
        trials = scan(command, source, report)
        assert [t['reader'] for t in trials if t['reason'] == 'accepted'] == [OWNERS['MIP']], trials
        project = output / ('较新MIP-' + stem)
        bluebox(*command, '--extract', source, '--output', project, '--rules-only', '--no-compose')
        actual = lines(project / 'assets.jsonl')
        assert len(actual) == len(expected), actual
        for observed, wanted in zip(actual, expected):
            assert observed['originalName'] == wanted['name'] and not observed['error']
            assert observed['sha256'] == wanted['sha256'] == digest(Path(observed['rawPath']).read_bytes())


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=('create', 'baseline', 'verify'))
    parser.add_argument('root', type=Path)
    parser.add_argument('output', type=Path, nargs='?')
    parser.add_argument('command', nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if args.action == 'create':
        create(args.root, args.output or 'ffmpeg')
    else:
        command = args.command[1:] if args.command[0] == '--' else args.command
        verify(args.root, args.output, command, args.action == 'baseline', 'PcCompanionArchiveReaders.cs')
        if args.action == 'verify':
            check_pe_mip(args.root, args.output, command)
