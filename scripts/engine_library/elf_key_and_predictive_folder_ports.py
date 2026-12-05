"""Verify Elf GPH, Key CZ, Abogado KG, KAAS PIC and Primel GBC images."""
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import struct
import sys
import zipfile

from PIL import Image

from legacy_archive_folder_ports import pack, reserve
from legacy_audio_folder_ports import half
from picture_folder_ports import verify as verify_pictures
from verify_audio_folder_ports import dump, lines, read, run


OWNERS = {
    'GPH': 'ArcFormats|GameRes.Formats.Elf.GphFormat',
    'CZ': 'ArcFormats|GameRes.Formats.Key.CzFormat',
    'KG/ABOGADO': 'ArcFormats|GameRes.Formats.Abogado.KgFormat',
    'PIC/KAAS': 'ArcFormats|GameRes.Formats.KAAS.PicFormat',
    'GBC': 'ArcFormats|GameRes.Formats.Primel.GbcFormat',
}


def rgba(n):
    return ((n*17+43)&255, (n*31+21)&255, (n*19+63)&255, (n*43+87)&255)


def bgr(c):
    return bytes(c[2::-1])


def opaque(c):
    return (*c[:3], 255)


def field(value, size):
    return [(value >> i) & 1 for i in range(size-1, -1, -1)]


def msb(bits):
    bits = bits+[0]*((-len(bits)) % 8)
    return bytes(sum(bit << (7-i) for i, bit in enumerate(bits[j:j+8]))
                 for j in range(0, len(bits), 8))


def tree(node, size):
    if isinstance(node, int):
        return [0]+field(node, size)
    left, right = node
    return [1]+tree(left, size)+tree(right, size)


def gph(width, height, left, top, palette, offset_symbol, codes, copy_length):
    data = tree((0xaa, (0x55, 0x100+copy_length-3)), 9) + tree((offset_symbol, 0), 8)
    data += [int(bit) for bit in codes]
    frame = half(4 if palette is None else 0)
    if palette is not None:
        frame += bytes(value for r, g, b, _ in palette for value in ((r//17)*16+b//17, g//17))
    frame += struct.pack('<4h', left, top, left+width//2-1, top+height-1)
    frame += msb(data)+bytes(2)
    return b'GPH\x1d'+half(1)+pack(10, len(frame))+frame


def kg_channel(a, b, c, *, dictionary=None, row_copy=False):
    bits = field(a, 8)+field(b, 8)+[0, 1]+field(c, 8)
    if row_copy:
        return bits+[1, 1, 0, 0, 1, 1]
    return bits+[0, 0]+field(dictionary, 3)+[1, 0, 1, 0]


def pic(mode, width, height, first, second=b'', third=b'', key=0):
    sections = pack(len(first), len(second)) if mode != 6 else bytes(8)
    return reserve(18, {0: bytes((mode, key))+half(width, height), 8: sections})+first+second+third


def cz_part(parts):
    index = b''.join(pack(len(words), output) for words, output in parts)
    return pack(len(parts))+index+b''.join(half(*words) for words, _ in parts)


def cz(version, width, height, depth, data, offset=None):
    header = 16 if offset is None else 28
    entries = {0: b'CZ'+bytes((ord('0')+version, 0))+pack(header)+half(width, height, depth)}
    if offset is not None:
        entries[16] = struct.pack('<hh', *offset)
    return reserve(header, entries)+data


def delta_rows(plane, stride, rows):
    third = (rows+2)//3
    return bytes(value if (i//stride) % third == 0 else (value-plane[i-stride]) & 255
                 for i, value in enumerate(plane))


def gbc_int(n):
    if 0 <= n <= 1:
        return field(n, 4)
    if n in (-1, -2):
        return field(7-n, 4)
    count = n.bit_length() if n > 0 else (-n-1).bit_length()-1
    if n > 0:
        return field(count, 4)+field(n-(1 << (count-1)), count-1)
    return field(9+count, 4)+field(n+(2 << count), count)


def gbc(width, height, depth, flags, bits):
    return reserve(48, {0:b'GBCF', 8:pack(width, height)+half(depth, flags)})+msb(bits)


def build(root):
    cases, invalid = [], []

    def write(path, data):
        target = root/path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)

    def emit(tag, ext, data, width, height, colors, variant, offset=None):
        key = f'elf_key_predictive_{len(cases):02d}'
        directory = Path('文件夹')/key
        source = directory/('frame'+ext)
        expected = Path('预期像素')/(key+'.png')
        image = Image.new('RGBA', (width, height))
        image.putdata(colors)
        png = BytesIO()
        image.save(png, format='PNG')
        write(source, data)
        write(expected, png.getvalue())
        row = dict(id=key, tag=tag, owner=OWNERS[tag], source=source.as_posix(),
                   selected=directory.as_posix(), canonical=expected.as_posix(),
                   canonicalOwner='GameRes|GameRes.PngFormat', expectedPixels=sha256(image.tobytes()).hexdigest(),
                   width=width, height=height, sourceSha256=sha256(data).hexdigest(), entries=1,
                   sample='构造文件', origin=None, variant=variant)
        if offset is not None:
            row['expectedOffset'] = list(offset)
        cases.append(row)

    def reject(name, data):
        path = Path('反例')/name
        write(path, data)
        invalid.append(path)

    indices = [15, 0, 0, 15]*2
    first = gph(8, 2, -2, 5, None, 1, '010110010', 4)
    emit('GPH', '.gph', first, 8, 2, [(255,255,255,255) if i else (0,0,0,255) for i in indices*2],
         'ELF GPH 默认 EGA 色表、两棵前缀树、双像素位顺序和重叠回引', (-4, 5))
    colors = [(i*17, (15-i)*17, (i^3)*17, 255) for i in range(16)]
    wide = gph(36, 2, 1, -3, colors, 15, '010'*9+'110', 18)
    emit('GPH', '.gph', wide, 36, 2, [colors[i] for i in [15,0,0,15]*18],
         'ELF GPH 自定义色表及宽行的偏移表回引', (2, -3))
    reject('gph_missing_tree_data.gph', first[:27])
    reject('gph_bad_frame_offset.gph', first[:6]+pack(len(first)-1)+first[10:])

    w, h = 3, 2
    stored = [(18,62,121,22), (37,85,142,55), (49,95,163,89),
              (3,5,2,7), (3,5,2,7), (3,5,2,7)]
    color_bits = []
    for channel in (2, 1, 0):
        values = [p[channel] for p in stored]
        color_bits += kg_channel(*values[:3], dictionary=values[3])
    alpha = msb(kg_channel(22, 55, 89, dictionary=7))
    data = msb(color_bits)
    kg = reserve(48, {0: b'KG\x02\x02'+half(w, h), 16: pack(48), 44: pack(48+len(data))})+data+alpha
    emit('KG/ABOGADO', '.kg', kg, w, h, stored[3:]+stored[:3],
         'Abogado KG 真彩图的滚动字典、末像素重叠复制和独立 Alpha')
    palette = [opaque(rgba(i)) for i in range(256)]
    palette_data = b''.join(bgr(c)+b'\x52' for c in palette)
    old = reserve(48, {0: b'KG\x01\x00'+half(w, h), 12: pack(48, 48+len(palette_data))})
    old += palette_data+msb(kg_channel(9, 19, 39, row_copy=True))
    emit('KG/ABOGADO', '.kg', old, w, h, [palette[i] for i in (9, 19, 39)*2],
         'Abogado KG 256 色索引及上一行回引')
    reject('kg_short_alpha.kg', kg[:-3])
    reject('kg_bad_palette.kg', old[:12]+pack(len(old)-7)+old[16:])

    raw = b'\x14\xac\x6a\x57\x38\xc7'
    encrypted = bytes((v+k)&255 for v,k in zip(raw, (0xbe,0x84,0xe1,0x6c,0xd6,0xae)))
    raw_pic = pic(6, 2, 1, encrypted, key=2)
    emit('PIC/KAAS', '', raw_pic, 2, 1, [(106,172,20,255), (199,56,87,255)],
         'KAAS 模式 6 字节减法解扰与无扩展名发现')
    pic5 = pic(5, 2, 1, b'\x90', b'\x19\x65\0\0\0', b'\x02')
    emit('PIC/KAAS', '', pic5, 2, 1, [(25,101,25,255), (101,25,101,255)],
         'KAAS 模式 5 半字节长度的重叠回引与显式结束')
    pic8 = pic(8, 2, 1, b'\x34', raw[:3]+bytes(3), b'\0')
    emit('PIC/KAAS', '', pic8, 2, 1, [(106,172,20,255)]*2,
         'KAAS 模式 8 整像素回引及三段数据读取')
    pic9 = pic(9, 3, 1, b'\xe4', raw+bytes(4), b'\0')
    emit('PIC/KAAS', '', pic9, 3, 1, [(106,172,20,255), (199,56,87,255), (199,56,87,255)],
         'KAAS 模式 9 批量整像素字面和整像素回引')
    reject('kaas_raw_short', raw_pic[:-1])
    reject('kaas_invalid_match', pic(8, 2, 1, b'\x31', bytes(6), bytes(1)))
    reject('kaas_wrong_section_sizes', pic9[:8]+pack(4096)+pic9[12:])

    palette = [rgba(i) for i in range(256)]
    samples = [9, 242, 51, 9, 238, 29]
    cz0 = cz(0, 3, 2, 8, b''.join(bytes(color) for color in palette)+bytes(samples))
    emit('CZ', '.cz0', cz0, 3, 2, [palette[i] for i in samples], 'Key CZ0 原样 RGBA 调色板索引')
    colors = [rgba(7), rgba(33)]
    raw_cz = cz(0, 2, 1, 32, b''.join(bytes(color) for color in colors), (-2, 13))
    emit('CZ', '.cz0', raw_cz, 2, 1, colors, 'Key CZ0 原样真彩与有符号坐标', (-2, 13))
    c = rgba(17)
    cz1 = cz(1, 3, 1, 32, cz_part([([*c, 0x101, 0x103, 0x101, 0x103], 12)]))
    emit('CZ', '.cz1', cz1, 3, 1, [c]*3, 'Key CZ1 字面、两字节短语与重复引用')
    colors = [rgba(i+73) for i in range(8)]
    linear = delta_rows(b''.join(bytes(c) for c in colors), 8, 4)
    cz3 = cz(3, 2, 4, 32, cz_part([(linear[:13], 13), (linear[13:], 19)]))
    emit('CZ', '.cz3', cz3, 2, 4, colors, 'Key CZ3 分段解包及每三分之一图像单独预测')
    color_plane = delta_rows(b''.join(bytes(c[:3]) for c in colors), 6, 4)
    alpha_plane = delta_rows(bytes(c[3] for c in colors), 2, 4)
    cz4 = cz(4, 2, 4, 32, cz_part([(color_plane+alpha_plane, 32)]))
    emit('CZ', '.cz4', cz4, 2, 4, colors, 'Key CZ4 RGB 与独立 Alpha 平面的逐行差分')
    reject('cz0_pixel_truncated.cz0', raw_cz[:-1])
    reject('cz_match_cycle.cz1', cz(1, 1, 1, 32, cz_part([([0x102, 0x101, 2, 3], 4)])))
    reject('cz4_wrong_depth.cz4', cz4[:12]+half(8)+cz4[14:])

    def coefficients(values):
        return [bit for n in [*values, *([0]*(64-len(values)))] for bit in gbc_int(n)]

    v1 = gbc(3, 2, 24, 0, coefficients([25, 7, -9])+coefficients([4, 3, -1])+coefficients([]))
    reds, greens = [153, 160, 151, 151, 151, 151], [132, 135, 135, 131, 132, 135]
    emit('GBC', '.gbc', v1, 3, 2, [(r,g,128,255) for r,g in zip(reds,greens)],
         'Primel GBC V1 带符号系数、Z 字遍历与对角预测')
    controls = []
    end = field(0, 4)+[1]*15
    bases = [(17,49,22,94), (71,83,59,161)]
    for r,g,b,a in bases:
        controls += gbc_int(r)+gbc_int(3)+gbc_int(-2)+end
        controls += gbc_int(g)+field(0,4)+[1,0]+gbc_int(1)+end
        controls += gbc_int(b)+end+gbc_int(a if a<128 else a-256)+end
    v2 = gbc(9, 3, 32, 0x800, controls)
    expected = []
    for y in range(3):
        for x in range(9):
            r,g,b,a = bases[x//8]
            expected.append((r+3*bool(x%8)-2*bool(y), g+int(y==2), b, a))
    emit('GBC', '.gbc', v2, 9, 3, expected,
         'Primel GBC V2 零游程、分通道矩形预测、边缘块及 Alpha')
    reject('gbc_truncated_v2.gbc', v2[:-9])
    reject('gbc_wrong_depth.gbc', v1[:16]+half(16)+v1[18:])

    for folder, name in [('混合封包', 'pictures.zip'), ('反例封包', 'invalid.zip')]:
        (root/folder).mkdir(exist_ok=True)
        with zipfile.ZipFile(root/folder/name, 'w', zipfile.ZIP_DEFLATED) as archive:
            if folder == '混合封包':
                for row in cases:
                    source = root/row['source']
                    archive.write(source, row['id']+'/'+source.name)
            else:
                for source in invalid:
                    archive.write(root/source, source.name)
    assert set(OWNERS)=={case['tag'] for case in cases}
    dump(root/'图片样本.json', cases)


def verify(root, out, cmd):
    result = verify_pictures(root, out, cmd)
    for stage in ('反例', '反例封包'):
        project = out/stage
        run(*cmd, '--extract', root/stage, '--output', project, '--rules-only', '--no-compose')
        assets = lines(project/'assets.jsonl')
        assert not any(a.get('payloadReader') in OWNERS.values() and not a['error'] for a in assets), assets
    report = out/'图片验收明细.json'
    records = read(report)
    for row in records:
        row['implementation'] = 'ElfAndKeyPictures.cs' if row['tag'] in ('GPH', 'CZ') else 'PredictiveEnginePictures.cs'
        row['scope'] = row['variant']
    dump(report, records)
    return result


if __name__ == '__main__':
    root = Path(sys.argv[2])
    if sys.argv[1] == 'create':
        build(root)
    else:
        raise SystemExit(verify(root, Path(sys.argv[3]), sys.argv[4:]))
