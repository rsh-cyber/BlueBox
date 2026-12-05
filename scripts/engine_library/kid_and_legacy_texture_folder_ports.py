"""Verify KID, Artemis, Ikura and TechnoBrain texture readers."""
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import struct
import sys
import zipfile

from PIL import Image

from legacy_archive_folder_ports import lzss, pack, reserve
from legacy_audio_folder_ports import half
from picture_folder_ports import verify as verify_pictures
from verify_audio_folder_ports import dump, lines, read, run


OWNERS = {
    'BIP/PS2': 'ArcFormats|GameRes.Formats.Kid.BipFormat',
    'BIP/PS2 compressed': 'ArcFormats|GameRes.Formats.Kid.BipArkFormat',
    'PNG': 'ArcFormats|GameRes.Formats.Artemis.ImageNekoPNG',
    'GGD': 'ArcFormats|GameRes.Formats.Ikura.DrgIndexedFormat',
    'GG2': 'ArcFormats|GameRes.Formats.Ikura.Gga0Format',
    'IPH': 'ArcFormats|GameRes.Formats.TechnoBrain.IphFormat',
}


def rgba(width, height, pixels):
    image = Image.new('RGBA', (width, height))
    image.putdata(pixels)
    return image


def color(x, y):
    return ((x*17 + y*5)&255, (x*9 + y*31)&255, (x*23 + y*11)&255, (x*7 + y*13)&255)


def bgra(color):
    r, g, b, a = color
    return bytes((b, g, r, a))


def expand_7bit(color):
    return (*color[:3], 255 if color[3] >= 127 else color[3] * 2)


def expand_word(word):
    return (*( (v << 3) | (v >> 2) for v in ((word >> 10) & 31, (word >> 5) & 31, word & 31)), 255)


def make_bip(width, height, form):
    indexed = form in ('i16', 'i32')
    tile = 32 if form in ('r32', 'i32') else 16
    unit = 1 if indexed else 4
    start = 0x500 if indexed else 0x100
    palette = [color(i, i//7) for i in range(256)]
    stored_palette = b''.join(bytes(c) for c in palette) if indexed else b''
    indices = [((x*13 + y*91) & 255) for y in range(height) for x in range(width)]
    colors = [color(x, y) for y in range(height) for x in range(width)]
    expected = ([expand_7bit(palette[i]) if tile == 32 else palette[i] for i in indices]
                if indexed else [expand_7bit(c) for c in colors])
    if form == 'linear':
        encoded = b''.join(bytes(c) for c in colors)
    else:
        stored_tile = 32 if form == 'i16' else tile
        active_tile = stored_tile - 2
        tiles_x = (width + active_tile - 1) // active_tile
        tiles_y = (height + active_tile - 1) // active_tile
        # Build the padded tile grid in tile-height strips and pack into wide rows.
        tiles = [[] for _ in range(2 if form == 'i16' else 1)]
        for ty in range(tiles_y):
            for tx in range(tiles_x):
                for y in range(stored_tile):
                    row = []
                    for x in range(stored_tile):
                        px = tx * active_tile + x - (form == 'i16')
                        py = ty * active_tile + y - (form == 'i16')
                        if 0 <= px < width and 0 <= py < height:
                            p = py*width + px
                            row.append(bytes((indices[p],)) if indexed else bytes(colors[p]))
                        else:
                            row.append(b'\0' * unit)
                    tiles[y//tile].append((ty, tx, y%tile, b''.join(row)))
        # Physical runs cover the padded canvas one tile-width segment at a time.
        halves = []
        for rows in tiles:
            order = sorted(rows, key=lambda r: (r[2], r[0], r[1]))
            planes = [b''.join(r[3] for r in order if r[2] == y) for y in range(tile)]
            span = tile * 32 * unit
            halves.append([b''.join(row[x:x+span].ljust(span, b'\0') for row in planes)
                           for x in range(0, len(planes[0]), span)])
        encoded = b''.join(b''.join(halves[half_index][block] for half_index in range(len(halves)))
                           for block in range(len(halves[0])))
    head = reserve(0x100, {0: pack(5), 0x0C: half(0x100), 0x10: half(start),
                           0x14: half(start | 0x4000, 0x17), 0x88: half(width, height),
                           0x90: half(0, 1)})
    return head + stored_palette + encoded, rgba(width, height, expected)


def make_artemis(widths):
    slices = []
    width = max(widths)
    height = sum(2 + i % 3 for i in range(8))
    image = Image.new('RGBA', (width, height))
    offset_y = 0
    for i, w in enumerate(widths):
        h = 2 + i % 3
        colors = [color(x + i * 13, y + offset_y) for y in range(h) for x in range(w)]
        frame = rgba(w, h, colors)
        image.paste(frame, (0, offset_y))
        offset_y += h
        temp = BytesIO()
        frame.save(temp, format='WEBP', lossless=True, exact=True)
        body = bytearray(temp.getvalue())
        assert len(body) >= 32 and body[:4] == b'RIFF' and body[8:12] == b'WEBP'
        for j in range(16):
            body[j] = (body[j] + j * 0x77) & 255
        slices.append(bytes(body))
    offsets, lengths = [], []
    data = bytearray()
    for i, body in enumerate(slices):
        offsets.append(64 + len(data))
        lengths.append(len(body))
        data += body
        if i < 7:
            data += b'\x26' * (i % 3)
    return struct.pack('<16I', *offsets, *lengths) + data, image


def build(root):
    cases, invalid = [], []

    def write(path, data):
        target = root / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)

    def emit(tag, suffix, data, image, variant, reference_mode='original'):
        key = f'kid_texture_{len(cases):02d}'
        folder = Path('文件夹') / key
        src = folder / ('frame' + suffix)
        canonical = Path('预期像素') / (key + '.png')
        png = BytesIO()
        image.save(png, format='PNG')
        write(src, data)
        write(canonical, png.getvalue())
        cases.append(dict(id=key, tag=tag, owner=OWNERS[tag], selected=folder.as_posix(),
                          source=src.as_posix(), canonical=canonical.as_posix(),
                          canonicalOwner='GameRes|GameRes.PngFormat', expectedPixels=sha256(image.tobytes()).hexdigest(),
                          width=image.width, height=image.height, variant=variant, referenceMode=reference_mode,
                          sourceSha256=sha256(data).hexdigest(), sample='构造文件', entries=1, origin=None))

    def reject(name, data):
        path = Path('反例') / name
        invalid.append(path)
        write(path, data)

    for w, h, form, desc in (
        (512, 32, 'linear', '32 位原样条带与跨条带'),
        (40, 25, 'r16', '32 位 16×16 重叠裁切格'),
        (64, 33, 'r32', '32 位 32×32 重叠裁切格'),
        (480, 16, 'i16', '8 位 16 行双半格与完整 Alpha 色表'),
        (31, 32, 'i32', '8 位 32×32 重叠裁切格与 7 位 Alpha 色表'),
    ):
        data, image = make_bip(w, h, form)
        emit('BIP/PS2', '.bip', data, image, desc, 'original-reflection')
        emit('BIP/PS2 compressed', '.bip', pack(len(data)) + lzss(data), image,
             'LZSS 压缩 ' + desc)
        if form == 'r16':
            reject('bip_short_tail.bip', data[:-3])
            reject('bip_offset_mismatch.bip', data[:0x14] + half(1) + data[0x16:])
            reject('bip_declared_length.bip', pack(len(data) + 4) + lzss(data))
    artemis, artemis_image = make_artemis([4, 7, 5, 8, 3, 8, 6, 5])
    emit('PNG', '.png', artemis, artemis_image, 'Artemis 8 个 WebP 片段、非连续偏移和窄行补齐')
    same_width, equal_image = make_artemis([8] * 8)
    emit('PNG', '.png', same_width, equal_image, 'Artemis 8 个等宽无损 WebP 片段与 Alpha')
    reject('artemis_overlap.png', artemis[:4] + pack(64) + artemis[8:])
    reject('artemis_invalid_riff.png', artemis[:64] + b'N' + artemis[65:])
    reject('artemis_padding.png', artemis[:32] + pack(len(artemis)) + artemis[36:])

    palette = [color(i, (i*3)%17) for i in range(256)]
    palette_bytes = b''.join(bgra(c) for c in palette)
    indices = [13, 49, 200, 96, 7, 107, 255, 61, 188, 6, 0, 26, 2, 88, 90]
    indexed_rows = b''.join(bytes(indices[5*y:5*y+5]) + b'\x43\xff\x40' for y in range(3))
    indexed_head = reserve(32, {0: pack(0xB8C9CACD, 28, 5, 3), 24: pack(len(indexed_rows))})
    ggd = indexed_head + palette_bytes + bytes(4) + lzss(indexed_rows)
    indexed_image = rgba(5, 3, [(*palette[i][:3], 255) for i in indices])
    emit('GGD', '.ggd', ggd, indexed_image, '8 位 256 色盘及独立行对齐')
    emit('GGD', '.ggd', ggd[:12] + struct.pack('<i', -3) + ggd[16:], indexed_image, '有符号负高度存储')
    reject('ggd_wrong_row_size.ggd', ggd[:24] + pack(15) + ggd[28:])
    reject('ggd_truncated_palette.ggd', ggd[:255])

    a,b,c,d,e = [color(i+3, i+7) for i in range(5)]
    cmd = (bytes((16,)) + b''.join(bgra(p) for p in (a,b,c,d,e)) + bytes((8,9,11,10,2,5,3)) +
           half(9) + bytes((0,2,1)) + half(2) + bytes((4,3,2,5,12)) + half(2) +
           bytes((6,)) + half(5) + bytes((2,7)) + half(2,3))
    gg_colors = (a,b,c,d,e,e,a,c,b,e,b,b,b,b,b,b,b,e,a,b,b,b,b,b)
    for flags in (0, 1):
        gg2 = b'GGA00000' + half(6,4,0) + bytes((32,flags)) + pack(24,len(cmd)) + cmd
        emit('GG2', '.gg2', gg2, rgba(6, 4, [p if flags else (*p[:3],255) for p in gg_colors]),
             'Ikura 逐像素命令与 8/16 位回引' + ('、BGRA' if flags else '、BGRX'))
    reject('gg2_impossible_reference.gg2', gg2[:20] + pack(len(cmd)+2) + bytes((2,1)) + cmd)
    reject('gg2_truncated_literal.gg2', gg2[:20] + pack(7) + cmd[:7])

    def iph(payload, compressed, kind=b'IPH '):
        return reserve(0x58, {0:b'RIFF' + pack(0x38) + kind + b'fmt ', 0x38:b'bmp ',
                              0x3C:pack(len(payload)) + half(6,2),
                              0x50:half(16,compressed,0xffff)}) + payload

    words2 = (0x1ebb, 0x11a1, 0x53d6, 0x1f23, 0x6c01, 0x7fff)
    words1 = ((10<<10)|(8<<5)|5, (11<<10)|(8<<5)|4, 0x4622, 0x4622, 0x1905, 0x1905)
    img = rgba(6, 2, [expand_word(word) for word in words1 + words2])
    raw_iph = iph(half(*words1, *words2),0)
    emit('IPH', '.iph', raw_iph, img, '有 RIFF 容器的 16 位 BGR555 原样帧')
    iph_body = (b'\x01' + struct.pack('>H',words1[0]) + b'\xa6\xfe\x01' + half(words1[2]) +
                struct.pack('>H',words1[4]) + b'\x8f\xff\x01\x25\xff\x00' + half(*words2) + b'\xff\x00\xff')
    # Delta 0x8F encodes B-2, G+1, R-2.
    result_words = words1[:5] + (((0x1905 & 31)-2) | ((((0x1905>>5)&31)+1)<<5)
                                       | (((0x1905>>10)-2)<<10),)
    encoded_iph = iph(iph_body,1,b'IPH\0')
    emit('IPH', '.iph', encoded_iph, rgba(6, 2, [expand_word(word) for word in result_words + words2]),
         'RIFF IPH、逐行差分、重复颜色及掩模分段')
    reject('iph_bad_section.iph', raw_iph[:0x38] + b'FAKE' + raw_iph[0x3c:])
    reject('iph_truncated_mask.iph', encoded_iph[:-2])

    mixed = root / '混合封包'
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed / 'pictures.zip','w',zipfile.ZIP_DEFLATED) as archive:
        for c in cases:
            source = root / c['source']
            archive.write(source, c['id'] + '/' + source.name)
    negative_zip = root / '反例封包'
    negative_zip.mkdir(exist_ok=True)
    with zipfile.ZipFile(negative_zip / 'invalid.zip','w',zipfile.ZIP_DEFLATED) as archive:
        for path in invalid:
            archive.write(root / path, path.name)
    assert {c['tag'] for c in cases} == set(OWNERS)
    dump(root / '图片样本.json', cases)


def verify(root, out, cmd):
    result = verify_pictures(root, out, cmd)
    for folder in ('反例','反例封包'):
        project = out / folder
        run(*cmd, '--extract', root / folder, '--output', project, '--rules-only', '--no-compose')
        assets = lines(project / 'assets.jsonl')
        assert not any(a.get('payloadReader') in OWNERS.values() and not a['error'] for a in assets), assets
    detail = out / '图片验收明细.json'
    report = read(detail)
    for row in report:
        row['implementation'] = 'KidAndLegacyTextureImages.cs'
        row['scope'] = row['variant']
    dump(detail, report)
    return result


if __name__ == '__main__':
    root = Path(sys.argv[2])
    if sys.argv[1] == 'create':
        build(root)
    else:
        raise SystemExit(verify(root, Path(sys.argv[3]), sys.argv[4:]))
