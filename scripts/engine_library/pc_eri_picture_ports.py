"""Construct and verify the standalone Entis ERI image owner."""

import argparse
from hashlib import sha256
from pathlib import Path
import sys
from zipfile import ZIP_DEFLATED, ZipFile

from pc_archive_folder_ports import digest, dump, lines, make_png, read, scan
from pc_eri_archive_folder_ports import archive, arranges, gamma, packed
from pc_noa_archive_folder_ports import section
from pc_layer_archive_folder_ports import rgba_to_bgra


TAG = 'ERI'
OWNER = 'ArcFormats|GameRes.Formats.Entis.EriFormat'


def standalone(w, h, color, depth, coded, *, palette=b'', old=False, entropy=-1, reference=None):
    raw = archive(w, h, color, depth, [(False, coded)], palette=palette, motion=False, entropy=entropy)
    size = int.from_bytes(raw[72:80], 'little')
    header = bytearray(raw[:64])
    contents = raw[116:80 + size]
    if old:
        header[:8] = b'VIST\x1a\x00\x00\x00'
        header[8:12] = bytes.fromhex('00010002')
        header[16:64] = b'EMSAC-Image'.ljust(48, b'\x00')
    if reference:
        description = f'# reference-file\r\n{reference}\r\n'.encode('utf-16-le')
        contents += section(b'descript', bytes.fromhex('fffe') + description)
    return header + section(b'Header  ', contents) + raw[80 + size:]


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    cases = []

    def emit(leaf, stream, target, width, height, variant, companion=None):
        key = 'epic' + str(len(cases) + 1).zfill(3)
        selected = Path('文件夹') / key
        source = selected / leaf
        target_png = Path('预期像素') / (key + '.png')
        (root / selected).mkdir(parents=True, exist_ok=True)
        (root / target_png.parent).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(stream)
        rgba_pixels = rgba_to_bgra(bytes(target))
        (root / target_png).write_bytes(make_png(width, height, rgba_pixels))
        case = dict(id=key, owner=OWNER, tag=TAG, selected=selected.as_posix(), source=source.as_posix(),
                    canonical=target_png.as_posix(), canonicalOwner='GameRes|GameRes.PngFormat',
                    expectedPixels=sha256(rgba_pixels).hexdigest(), sourceSha256=digest(stream).lower(),
                    width=width, height=height, entries=1, variant=variant,
                    sample='构造文件', nested=companion is None)
        if companion:
            relative, blob = companion
            dependency = root / selected / relative
            dependency.parent.mkdir(parents=True, exist_ok=True)
            dependency.write_bytes(blob)
            case['imageReference'] = dict(path=relative, sha256=digest(blob))
        cases.append(case)
        return stream

    indices = [0, 1, 3, 2, 3, 1]
    cmap = bytes.fromhex('00aa1d00 ffff0000 44aaff00 00881000')
    picture = arranges(3, 2, indices, 1, 1, global_runs=True)
    bgra = [color for val in indices for color in (*cmap[val * 4:val * 4 + 3], 255)]
    old = emit('single.eri', standalone(3, -2, 1, 8, picture, palette=cmap), bgra, 3, 2,
               '无 FileHdr 的单图、调色板和对齐行步长')

    bgr = list(bytes.fromhex('12aa3c ff4455 010203 efdda1'))
    gamma_frame = arranges(2, 2, bgr, 1, 3, operations=[0xd], bottom_up=True)
    colors = [channel for n in range(0, len(bgr), 3) for channel in (*bgr[n:n + 3], 255)]
    emit('legacy.emi', standalone(2, 2, 1, 24, gamma_frame, old=True), colors, 2, 2,
         'VIST、EMSAC-Image、正高度反转和 BGR 颜色预测')

    huffman = bytes([1, 0, 0, 0]) + packed([0] + [0, 0, 0, 0, 0, 1, 0, 1] + [0] * 8 + gamma(3))
    shades = [5, 5, 5, 255] * 2
    emit('constant.eri', standalone(2, -1, 2, 8, huffman, entropy=-4), shades, 2, 1,
         'Huffman 灰度和零游程')

    reference_pixels = list(bytes.fromhex('042d3a 225588 103151 012131'))
    base_frame = arranges(2, 2, reference_pixels, 1, 3, operations=[0])
    base = standalone(2, -2, 1, 24, base_frame, old=True)
    final = [((x + y) & 255) for x, y in zip(bgr, reference_pixels)]
    final = [channel for n in range(0, len(final), 3) for channel in (*final[n:n + 3], 255)]
    secondary = arranges(2, 2, bgr, 1, 3, operations=[0xf])
    emit('relative.eri', standalone(2, -2, 1, 24, secondary, reference='layer/foundation.emi'),
         final, 2, 2, 'UTF-16 标签引用同目录树图像，逐通道相加',
         companion=('layer/foundation.emi', base))

    dump(root / '图片样本.json', cases)
    negatives = root / '反例'
    negatives.mkdir(exist_ok=True)
    (negatives / 'short.eri').write_bytes(old[:78])
    (negatives / 'malformed.eri').write_bytes(old[-20:])
    (negatives / 'missing.eri').write_bytes(standalone(2, -2, 1, 24, secondary, reference='missing.eri'))
    nested = root / '混合封包'
    nested.mkdir(exist_ok=True)
    with ZipFile(nested / 'eri.zip', 'w', ZIP_DEFLATED) as bundle:
        for case in cases:
            if case['nested']:
                source = root / case['source']
                bundle.write(source, case['id'] + '/' + source.name)


def verify(root, output, command, library):
    sys.path.insert(0, str(library))
    from picture_folder_ports import verify as verify_pictures
    verify_pictures(root, output, command)
    reports = read(output / '图片验收明细.json')
    for item in reports:
        item['implementation'] = 'EriArchiveReaders.cs'
        item['readerKind'] = 'ImageFormat'
        if linked := item.get('imageReference'):
            asset, = lines(output / item['id'] / 'assets.jsonl')
            assert asset['dependency'].replace('\\', '/') == linked['path'], asset
            source = (root / item['selected'] / linked['path']).resolve()
            fingerprints = read(output / item['id'] / 'bluebox.project.json')['sourceFingerprints']
            actual = {Path(path).resolve(): sha for path, sha in fingerprints.items()}
            assert digest(source.read_bytes()) == actual[source] == linked['sha256']
    dump(output / '图片验收明细.json', reports)
    dump(output / '窗口输入.json', [dict(key=item['id'], reader=item['owner'],
                                         folder=str((root / item['selected']).resolve()),
                                         reference=str((output / item['id']).resolve())) for item in reports])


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
        args.output.mkdir(parents=True, exist_ok=True)
        if args.action == 'baseline':
            cases = read(args.root / '图片样本.json')
            for case in cases:
                trials = scan(command, args.root / case['selected'], args.output / (case['id'] + '.json'))
                assert not any(trial['reader'] == case['owner'] and trial['reason'] == 'accepted' for trial in trials)
            print(len(cases), 'expected baseline misses')
        else:
            library = Path(__file__).resolve().parent
            verify(args.root, args.output, command, library)
