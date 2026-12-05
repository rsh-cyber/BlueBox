"""Compare console textures from loose folders and ZIP against original pixels."""
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import struct
import sys
import zipfile

from PIL import Image

from picture_folder_ports import verify as verify_pictures
from verify_audio_folder_ports import dump, lines, read, run


OWNERS = {
    'KTX': 'ArcFormats|GameRes.Formats.KtxFormat',
    'TIM': 'ArcFormats|GameRes.Formats.Sony.TimFormat',
    'GIM': 'ArcFormats|GameRes.Formats.Psp.GimFormat',
    'TIM2/PS2 compressed': 'ArcFormats|GameRes.Formats.DigitalWorks.TM2ArkFormat',
    'KLZ/KID PS2 compressed TIM2': 'ArcFormats|GameRes.Formats.Kid.KlzFormat',
    'LBG/PS2-SPC': 'ArcFormats|GameRes.Formats.Kid.LbgFormat',
    'SPC/PS2': 'ArcFormats|GameRes.Formats.Kid.SpcFormat',
    'MAGES PS3/PSV Image Format': 'ArcFormats|GameRes.Formats.MAGES.BinFormat',
}


def rgba(width, height, pixels):
    image = Image.new('RGBA', (width, height))
    image.putdata(pixels)
    return image


def octets(rows):
    return b''.join(bytes(row) for row in rows)


def p16(*values):
    return struct.pack('<' + 'H' * len(values), *values)


def p32(*values):
    return struct.pack('<' + 'I' * len(values), *values)


def ps2_alpha(color, saturate_at=128):
    return (*color[:3], 255 if color[3] >= saturate_at else 2 * color[3])


def make_tim(mode, word_width, height, pixels, palette=()):
    data = p32(0x10, mode | (8 if palette else 0))
    if palette:
        data += p32(12 + 2 * len(palette)) + p16(80, 64, len(palette), 1) + p16(*palette)
    return data + p32(12 + len(pixels)) + p16(128, 90, word_width, height) + pixels


def make_ktx(width, height, internal, body, gl_format=0, metadata=b'', levels=()):
    base = gl_format or (0x1907 if internal == 0x83F0 else 0x1908)
    header = b'\xabKTX 11\xbb\r\n\x1a\n' + p32(
        0x04030201, 0x1401 if gl_format else 0, 1, gl_format, internal, base,
        width, height, 0, 0, 1, 1 + len(levels), len(metadata))
    return header + metadata + b''.join(p32(len(level)) + level for level in (body, *levels))


def gim_section(section, fmt, order, width, height, depth, payload, little):
    order_code = '<' if little else '>'
    info = bytearray(32)
    struct.pack_into(order_code + 'HHHHH', info, 4, fmt, order, width, height, depth)
    struct.pack_into(order_code + 'I', info, 28, 32)
    return struct.pack(order_code + 'HHIII', section, 0, len(info) + len(payload) + 16,
                       0, 16) + info + payload


def make_gim(width, height, fmt, depth, payload, *, order=0, color_fmt=None, palette=b'', little=True):
    image = gim_section(4, fmt, order, width, height, depth, payload, little)
    colors = b'' if color_fmt is None else gim_section(
        5, color_fmt, 0, min(256, len(palette) // (4 if color_fmt == 3 else 2)), 1,
        32 if color_fmt == 3 else 16, palette, little)
    header = b'MIG.00.1PSP\0' if little else b'GIM.1.00PS3\0'
    return header.ljust(16, b'\0') + image + colors


def make_tim2(width, height, depth, pixels, palette=b''):
    head = bytearray(64)
    head[:8] = b'TIM2\x04\0\x01\0'
    struct.pack_into('<IIIHHBBBBHH', head, 16, 48 + len(pixels) + len(palette), len(palette),
                     len(pixels), 48, len(palette) // 4, 0, 1, 0, depth, width, height)
    return bytes(head) + pixels + palette


def lzss_literal(data, *, backref=False):
    # The final three bytes can repeat the previous bytes with a dictionary reference.
    if backref:
        assert data[-6:-3] == data[-3:]
        literal = data[:-3]
        split = len(literal) // 8 * 8
        slot = (0xFEE + len(literal) - 3) & 0xFFF
        tail = bytes(((1 << (len(literal) - split)) - 1,)) + literal[split:] + bytes((
            slot & 255, (slot >> 8) << 4))
    else:
        literal, split, tail = data, len(data), b''
    return b''.join(bytes(((1 << len(literal[i:i + 8])) - 1,)) + literal[i:i + 8]
                    for i in range(0, split, 8)) + tail


def klz_chunk(data, *, backref=False):
    if backref:
        assert data[-8:-4] == data[-4:]
        literal = data[:-4]
        split = len(literal) // 8 * 8
        tail = bytes((1 << (len(literal) - split),)) + literal[split:] + b'\x00\x61'
        # A match of four bytes uses low bits 1 and reads one additional byte.
    else:
        literal, split, tail = data, len(data), b''
    encoded = b''.join(b'\0' + literal[i:i + 8] for i in range(0, split, 8)) + tail
    return struct.pack('>H', len(encoded)) + encoded


def make_lbg(width, height, pixels, *, overheader=0, padding=0, zero_size=False):
    raster = bytearray()
    for start in range(0, width + 1, 126):
        for y in range(height):
            raster += octets(pixels[y * width + start:y * width + min(width, start + 126)])
            raster += b'\x23' * padding
    header = b'LBG ' + p16(width, height) + bytes(8)
    if overheader:
        header = (p32(overheader, 0 if zero_size else len(raster) + len(header))
                  .ljust(overheader, b'\0')) + header
    return header + raster


def build(root):
    cases = []
    invalid = []

    def write(path, data):
        target = root / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)

    def emit(tag, extension, data, image, variant):
        identifier = f'console_texture_{len(cases):02d}'
        folder = Path('文件夹') / identifier
        source = folder / ('frame' + extension)
        canonical = Path('预期像素') / (identifier + '.png')
        buf = BytesIO()
        image.save(buf, format='PNG')
        write(source, data)
        write(canonical, buf.getvalue())
        cases.append(dict(id=identifier, tag=tag, owner=OWNERS[tag], selected=folder.as_posix(),
                          source=source.as_posix(), canonical=canonical.as_posix(),
                          canonicalOwner='GameRes|GameRes.PngFormat', expectedPixels=sha256(image.tobytes()).hexdigest(),
                          width=image.width, height=image.height, variant=variant, origin=None,
                          sourceSha256=sha256(data).hexdigest(), sample='构造文件', entries=1))

    def reject(name, data):
        path = Path('反例') / name
        write(path, data)
        invalid.append(path)

    def tim_color(value):
        rgb = tuple(((value >> shift) & 31) << 3 for shift in (0, 5, 10))
        return (*rgb, 255 if value else 0)

    def tim_direct_color(value):
        rgb = tuple((component << 3) | (component >> 2)
                    for component in ((value >> shift) & 31 for shift in (10, 5, 0)))
        return (*rgb, 255)

    colors = [0, 0x8000, 0x7FFF, 0x001F, 0x03E0, 0x7C00, 0x8ED9, 0x1B75]
    colors += [((37*i + 181) * 521) & 32767 for i in range(8, 256)]
    small_indices = list(range(8)) + list(range(15, 7, -1))
    tim4 = make_tim(0, 2, 2, bytes(
        a | (b << 4) for a, b in zip(small_indices[::2], small_indices[1::2])), colors[:16])
    emit('TIM', '.tim', tim4, rgba(8, 2, [tim_color(colors[i]) for i in small_indices]),
         'PlayStation 4 位索引、低半字节优先、零色透明')
    tim4_banks = bytearray(make_tim(0, 2, 2, tim4[-8:], colors[:32]))
    struct.pack_into('<HH', tim4_banks, 16, 16, 2)
    emit('TIM', '.tim', bytes(tim4_banks), rgba(8, 2, [tim_color(colors[i]) for i in small_indices]),
         '4 位索引采用多行 CLUT 的首个色表')
    indices = [0, 64, 1, 209, 5, 245, 17, 33, 3, 207, 4, 2]
    tim8 = make_tim(1, 3, 2, bytes(indices), colors)
    emit('TIM', '.tim', tim8, rgba(6, 2, [tim_color(colors[i]) for i in indices]), '8 位索引和完整色表')
    emit('TIM', '.raw', make_tim(2, 4, 2, p16(*colors[:8])),
         rgba(4, 2, [tim_direct_color(c) for c in colors[:8]]), '16 位 BGR555 直色及忽略 STP 位')
    tim_rgb = [(216, 12, 74), (18, 202, 115), (28, 107, 250), (211, 80, 172), (141, 93, 18), (54, 199, 93)]
    dense_rgb = tim_rgb + [(148, 105, 209), (67, 91, 208)]
    tim24 = make_tim(3, 6, 2, octets((b, g, r) for r, g, b in dense_rgb))
    emit('TIM', '.tim', tim24, rgba(4, 2, [(*c, 255) for c in dense_rgb]), '24 位 BGR 紧密行')
    reject('tim_short_clut.tim', tim8[:8] + p32(40) + tim8[12:])
    reject('tim_truncated_row.tim', tim24[:-1])
    reject('tim_missing_palette.tim', p32(0x10, 0) + tim4[52:])

    colors32 = [(255, 0, 0, 255), (0, 255, 0, 255), (0, 0, 255, 255), (0, 0, 0, 0)]
    selector = sum((i % 4) << (2*i) for i in range(16))
    block = p16(0xF800, 0x07E0) + p32(selector)
    metadata_payload = b'author\0fixture\0'
    metadata = p32(len(metadata_payload)) + metadata_payload.ljust((len(metadata_payload) + 3) & ~3, b'\0')
    ktx = make_ktx(5, 3, 0x83F0, block + p16(0x001F, 0) + p32(0), metadata=metadata, levels=(block,))
    palette = [*colors32[:2], (170, 85, 0, 255), (85, 170, 0, 255), colors32[2]]
    emit('KTX', '.ktx', ktx, rgba(5, 3, palette * 3), 'KTX 1 BC1、边缘块、元数据及 mipmap')
    alpha_one = p16(0, 0x001F) + p32(selector)
    emit('KTX', '.ktx', make_ktx(4, 4, 0x83F1, alpha_one),
         rgba(4, 4, [(0, 0, 0, 255), colors32[2], (0, 0, 127, 255), colors32[3]] * 4), 'KTX 1 BC1 透明模式')
    emit('KTX', '.ktx', make_ktx(4, 4, 0x83F0, alpha_one),
         rgba(4, 4, [(0, 0, 0, 255), colors32[2], (0, 0, 127, 255), (0, 0, 0, 255)] * 4), 'KTX 1 BC1 RGB 不透明第四槽')
    alphas = int.to_bytes(sum((15-i) << (4*i) for i in range(16)), 8, 'little')
    emit('KTX', '.ktx', make_ktx(4, 4, 0x83F2, alphas + block),
         rgba(4, 4, [(*palette[i % 4][:3], (15-i) * 17) for i in range(16)]), 'KTX 1 BC2 显式 Alpha')
    alpha_mask = int.to_bytes(sum((i % 8) << (3*i) for i in range(16)), 6, 'little')
    alpha_table = [220, 10, 190, 160, 130, 100, 70, 40]
    emit('KTX', '.ktx', make_ktx(4, 4, 0x83F3, bytes((220, 10)) + alpha_mask + block),
         rgba(4, 4, [(*palette[i % 4][:3], alpha_table[i % 8]) for i in range(16)]), 'KTX 1 BC3 Alpha 插值')
    pixels = [((37*i+7) & 255, (17*i+3) & 255, (53*i+171) & 255, (31*i+12) & 255) for i in range(24)]
    raw_ktx = make_ktx(3, 2, 0x8058, octets(pixels[:6]), gl_format=0x1908)
    emit('KTX', '.ktx', raw_ktx, rgba(3, 2, pixels[:6]), 'KTX 1 8 位 RGBA 线性纹理')
    rgb_ktx = make_ktx(4, 2, 0x8051, octets(p[:3] for p in pixels[:8]), gl_format=0x1907)
    emit('KTX', '.ktx', rgb_ktx, rgba(4, 2, [(*p[:3], 255) for p in pixels[:8]]), 'KTX 1 8 位 RGB 线性纹理')
    reject('ktx_wrong_version.ktx', ktx[:6] + b'2' + ktx[7:])
    reject('ktx_bad_metadata_padding.ktx', ktx[:60] + p32(len(metadata)-1) + ktx[64:])
    reject('ktx_truncated_level.ktx', raw_ktx[:-1])

    direct = octets((b, g, r, a) for r, g, b, a in pixels[:6])
    gim32 = make_gim(3, 2, 3, 32, direct[:12] + bytes(4) + direct[12:] + bytes(4))
    emit('GIM', '.gim', gim32, rgba(3, 2, pixels[:6]), '小端 32 位线性帧及 16 字节行距')
    words = [0xF82A, 0x4D60, 0x1B03, 0x752E, 0x19D3, 0x04AC]
    direct16 = b''.join(struct.pack('>3H', *words[3*y:3*y+3]) + bytes(10) for y in range(2))
    emit('GIM', '.gim', make_gim(3, 2, 2, 16, direct16, little=False),
         rgba(3, 2, [tuple(((value >> shift) & 15) << 4 for shift in (8, 4, 0, 12)) for value in words]),
         '大端 16 位 RGBA4444 及独立行填充')
    indexed = b'\x10\x32\x54' + bytes(13) + b'\x76\x98\xba' + bytes(13)
    gim4 = make_gim(6, 2, 4, 4, indexed, color_fmt=3, palette=octets(pixels[:16]))
    emit('GIM', '.gim', gim4, rgba(6, 2, pixels[:12]), '小端 4 位色表与低半字节优先')
    tile_indices = [((x*13 + y*67) & 255) for y in range(8) for x in range(24)]
    tile_palette = [(i, (i*67) & 255, (i*3) & 255, i ^ 171) for i in range(256)]
    swizzled = bytes(tile_indices[y*24+x] if x < 24 else 0
                     for start in (0, 16) for y in range(8) for x in range(start, start+16))
    emit('GIM', '.gim', make_gim(24, 8, 5, 8, swizzled, order=1, color_fmt=3, palette=octets(tile_palette)),
         rgba(24, 8, [tile_palette[i] for i in tile_indices]), '小端 8 位色表与非方形分块')
    tile_colors = [pixels[(x + y * 17) % len(pixels)] for y in range(8) for x in range(16)]
    swizzled_direct = octets((b, g, r, a) for r, g, b, a in (
        tile_colors[y*16+x] for top in (0, 4) for left in (0, 8)
        for y in range(top, top+4) for x in range(left, left+8)))
    emit('GIM', '.gim', make_gim(16, 8, 3, 32, swizzled_direct, order=1),
         rgba(16, 8, tile_colors), '小端 32 位直色、双向分块')
    reject('gim_invalid_block.gim', gim32[:20] + p32(12) + gim32[24:])
    reject('gim_truncated_palette.gim', gim4[:-3])

    tim_rgb += tim_rgb[-1:] * 2
    tm2 = make_tim2(4, 2, 2, octets(tim_rgb))
    tm2_pixels = rgba(4, 2, [(*p, 255) for p in tim_rgb])
    compressed = b'LZS\0' + p32(len(tm2)) + lzss_literal(tm2, backref=True)
    emit('TIM2/PS2 compressed', '.tm2', compressed, tm2_pixels, 'LZS 头、24 位 TIM2 及字典回引')
    tm2_indices = [0, 8, 16, 31, 10, 27, 6, 21]
    tm2_colors = pixels + [(i*5, i*7, i*9, i*11) for i in range(8)]
    tm2_indexed = make_tim2(4, 2, 5, bytes(tm2_indices), octets(tm2_colors))
    tm2_indexed = b'LZS\0' + p32(len(tm2_indexed)) + lzss_literal(tm2_indexed)
    interchange = list(range(8)) + list(range(16, 24)) + list(range(8, 16)) + list(range(24, 32))
    emit('TIM2/PS2 compressed', '.tm2', tm2_indexed,
         rgba(4, 2, [ps2_alpha(tm2_colors[interchange[i]]) for i in tm2_indices]), 'LZS 包内 8 位 TIM2 跨色表银行')
    rgba_pixels = pixels[:6] + [pixels[7], pixels[7]]
    tm2_rgba = make_tim2(4, 2, 3, octets(rgba_pixels))
    klz = p32(len(tm2_rgba))[::-1] + klz_chunk(tm2_rgba, backref=True)
    img32 = rgba(4, 2, [ps2_alpha(p) for p in rgba_pixels])
    emit('KLZ/KID PS2 compressed TIM2', '.klz', klz, img32, '大端块长度、字面量和回引叠加 32 位 TIM2')
    # First 16 KiB raw, then a compressed tail. Tail pixels cross the chunk boundary.
    more_pixels = [pixels[(i + i//64) % len(pixels)] for i in range(64*65)]
    tm2_large = make_tim2(64, 65, 3, octets(more_pixels))
    klz_multi = (p32(len(tm2_large))[::-1] + b'\x40\x01' + tm2_large[:0x4000] +
                 klz_chunk(tm2_large[0x4000:]))
    emit('KLZ/KID PS2 compressed TIM2', '.klz', klz_multi,
         rgba(64, 65, [ps2_alpha(p) for p in more_pixels]), 'KLZ 16 KiB 原样块后接压缩尾块')
    reject('tm2_wrong_inner_header.tm2', compressed[:9] + b'XXXX' + compressed[13:])
    reject('tm2_wrong_output_size.tm2', compressed[:4] + p32(len(tm2) + 4) + compressed[8:])
    reject('klz_short_chunk.klz', klz[:-2])

    lbg_pixels = [(i*3 & 255, i*29 & 255, i*37 & 255, [0, 34, 126, 127, 129][i % 5])
                  for i in range(130*3)]
    bg = rgba(130, 3, [ps2_alpha(p, 127) for p in lbg_pixels])
    lbg = make_lbg(130, 3, lbg_pixels)
    emit('LBG/PS2-SPC', '.lbg', lbg, bg, '126 像素列段交界与 7 位透明度')
    wrapped = make_lbg(130, 3, lbg_pixels, overheader=16, padding=7)
    emit('LBG/PS2-SPC', '', wrapped, bg, '前置头和逐行填充')
    spc = make_lbg(130, 3, lbg_pixels, overheader=48, padding=8, zero_size=True)
    assert spc[4:48] == bytes(44)
    lzss_spc = b'\x0f' + spc[:4] + b'\x00\x07\x00\x07\x00\x09\x00\x09' + lzss_literal(spc[48:])
    emit('SPC/PS2', '.spc', p32(len(spc)) + lzss_spc, bg, 'LZSS 首部带回引、前置 LBG 零长度字段与固定填充')
    reject('lbg_bad_padding.lbg', wrapped[:-1])
    reject('spc_missing_lbg.spc', p32(len(lbg)) + lzss_literal(b'FAKE' + lbg[4:]))

    mages = 'MAGES PS3/PSV Image Format'
    mages32 = p16(3, 2, 32, 0) + octets((a, r, g, b) for r, g, b, a in pixels[:6])
    emit(mages, '', mages32, rgba(3, 2, pixels[:6]), '无扩展名 32 位 ARGB 帧')
    mages_palette = [(i*7 & 255, (i*13+29) & 255, (i*19+61) & 255, (i*23+15) & 255) for i in range(64)]
    indices = [0, 31, 63, 9, 12, 55]
    mages8 = p16(3, 2, 8, 0) + octets((b, g, r, a) for r, g, b, a in mages_palette) + bytes(indices)
    emit(mages, '', mages8, rgba(3, 2, [mages_palette[i] for i in indices]), '无扩展名 8 位索引及 256 字节色表')
    reject('mages_bad_length', mages32 + b'\0')
    reject('mages_bad_index', mages8[:-1] + b'\x40')

    mixed = root / '混合封包'
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed / 'pictures.zip', 'w', zipfile.ZIP_DEFLATED) as archive:
        for case in cases:
            src = root / case['source']
            archive.write(src, case['id'] + '/' + src.name)
    negative_zip = root / '反例封包'
    negative_zip.mkdir(exist_ok=True)
    with zipfile.ZipFile(negative_zip / 'invalid.zip', 'w', zipfile.ZIP_DEFLATED) as archive:
        for path in invalid:
            archive.write(root / path, path.name)
    assert set(OWNERS) == {case['tag'] for case in cases}
    dump(root / '图片样本.json', cases)


def verify(root, out, cmd):
    result = verify_pictures(root, out, cmd)
    for folder in ('反例', '反例封包'):
        project = out / folder
        run(*cmd, '--extract', root / folder, '--output', project, '--rules-only', '--no-compose')
        rejected = lines(project / 'assets.jsonl')
        assert not any(asset['kind'] == 'image' and not asset['error'] for asset in rejected), rejected
        assert not any(asset.get('payloadReader') in OWNERS.values() and not asset['error']
                       for asset in rejected), rejected
    detail = out / '图片验收明细.json'
    report = read(detail)
    for row in report:
        row['implementation'] = 'ConsoleTextureImages.cs'
        row['scope'] = row['variant']
    dump(detail, report)
    return result


if __name__ == '__main__':
    root = Path(sys.argv[2])
    if sys.argv[1] == 'create':
        build(root)
    else:
        raise SystemExit(verify(root, Path(sys.argv[3]), sys.argv[4:]))
