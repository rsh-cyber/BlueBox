"""Folder and ZIP checks for FrontWing, Pochette, Cotton Club and legacy images."""
from pathlib import Path
import hashlib
import io
import struct
import sys
import zipfile
import zlib

from PIL import Image

from picture_folder_ports import verify
from verify_audio_folder_ports import dump, lines, read


def encoded(image, fmt):
    buffer = io.BytesIO()
    image.save(buffer, fmt)
    return buffer.getvalue()


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    owners = read(root.parent / '图像第二十九批类型.json')
    cases = []

    def emit(tag, variant, name, body, expected, fmt='PNG', side=None, geometry=None):
        key = 'p' + str(len(cases)).zfill(2)
        folder = Path('文件夹') / key
        path = folder / name
        (root / folder).mkdir(parents=True, exist_ok=True)
        (root / path).write_bytes(body)
        if side is not None:
            (root / path.with_suffix('.fge')).write_bytes(side)
        canonical = Path('凭据') / (key + '.' + fmt.lower())
        (root / canonical.parent).mkdir(exist_ok=True)
        (root / canonical).write_bytes(expected)
        with Image.open(io.BytesIO(expected)) as img:
            w, h = img.size
            sha = hashlib.sha256(img.convert('RGBA').tobytes()).hexdigest()
        cases.append(dict(id=key, owner=owners[tag], tag=tag, selected=folder.as_posix(),
                          source=path.as_posix(), canonical=canonical.as_posix(), width=w, height=h,
                          canonicalOwner='GameRes|GameRes.' + {'BMP':'Bmp','PNG':'Png','JPEG':'Jpeg'}[fmt] + 'Format',
                          expectedPixels=sha, variant=variant, nested=side is None, geometry=geometry,
                          sample='构造文件', sourceSha256=hashlib.sha256(body).hexdigest(), entries=1))

    rgb = Image.new('RGB', (6, 3))
    rgb.putdata([((n * 17) % 256, (n * 27) % 256, (n * 51) % 256) for n in range(18)])
    bmp = encoded(rgb, 'BMP')
    for base in ('', 'BASE001'):
        head = struct.pack('<hh4xB7s', -3, 7, len(base), base.encode('ascii'))
        emit('GDT', '带底图标识' if base else '独立位图', 'tile.gdt', head + bmp, bmp, 'BMP',
             geometry=[-3, 7, base])

    fwgi = bytearray(0x1b0)
    fwgi[:4] = b'FWGI'
    struct.pack_into('<i', fwgi, 4, 1)
    struct.pack_into('<ii', fwgi, 12, -11, 9)
    struct.pack_into('<ii', fwgi, 28, *rgb.size)
    struct.pack_into('<ii', fwgi, 0x128, len(fwgi) - 4, len(bmp))
    for compressed in (0, 1):
        logical = bytes(fwgi) + bmp
        whole = zlib.compress(logical) if compressed else logical
        side = bytearray(0x818)
        struct.pack_into('<i', side, 0, 9)
        side[4:13] = whole[:9]
        struct.pack_into('<ii', side, 0x404, 18, 13)
        side[0x40c:0x419] = whole[18:31]
        struct.pack_into('<i', side, 0x810, compressed)
        emit('FG/FWEI', 'FGE 双段' + ('与 zlib' if compressed else ''), 'layer.fg',
             b'FWEI\0' + whole[9:18] + whole[31:], bmp, 'BMP', side, [-11, 9, ''])

    def lmg(mode, image, name, payload, fmt='PNG'):
        seed = 0
        for char in name.lower():
            seed ^= ord(char) & 255
        encrypted = bytearray()
        for value in payload:
            seed ^= value
            encrypted.append(seed)
        header = b'LMG' + bytes([mode]) + struct.pack('<II', *image.size)
        emit('LMG', 'LMG 模式 ' + str(mode), name, header + encrypted,
             encoded(image, fmt), fmt)

    bgr = lambda p: bytes(p[2::-1])
    lmg(1, rgb, 'LAYER_絵.LMG', b''.join(map(bgr, rgb.getdata())))
    argb = Image.new('RGBA', (6, 1))
    pix = [(0, 0, 0, 0), (61, 85, 29, 255), (54, 100, 22, 255),
           (60, 10, 50, 11), (7, 40, 90, 255), (9, 20, 50, 123)]
    argb.putdata(pix)
    runs = b'\0\1\0\xff\2\0' + bgr(pix[1]) + bgr(pix[2])
    runs += bytes((11, 3)) + bgr(pix[3]) + bytes([255]) + bgr(pix[4]) + bytes([123]) + bgr(pix[5])
    lmg(2, argb, 'LAYER2.LMG', runs + b'\0')
    grey = Image.new('L', (8, 8), color=79)
    lmg(3, grey, 'LAYER3.LMG', encoded(grey, 'JPEG'), 'JPEG')

    def egn_payload(flag, compact):
        shifts = (12, 11, 10, 9, 6, 5, 6, 5, 8, 7, 0, 0, 8, 2, 0, 0)
        biases = (3, 3, 3, 3, 3, 3, 2, 2, 4, 4, 64, 16, 4, 1, 0, 0)
        if compact:
            header = bytes([255 ^ (128 | flag)]) + bytes(b ^ 255 for b in len(bmp).to_bytes(3, 'big'))
        else:
            header = struct.pack('<I', ~flag & 0xffffffff) + struct.pack('>I', len(bmp))
        packet = []
        position = 0
        while position < len(bmp):
            shift = shifts[flag]
            if position >= 2 and (not shift or bmp[position - 1] == 0):
                n = 0
                while position + n < len(bmp) and n < max(1, biases[flag] + (65535 >> shift)) and bmp[position + n] == 0:
                    n += 1
                if n >= max(1, biases[flag]):
                    count = min(n, biases[flag] + (65535 >> shift))
                    if shift and count == biases[flag] + (65535 >> shift):
                        count -= 1
                    word = max(0, count - biases[flag]) << shift
                    packet.append((0, struct.pack('>H', word | int(bool(shift)))))
                    n = count
                    position += n
                    continue
            packet.append((1, bytes([bmp[position]])))
            position += 1
        return header + b''.join(
            bytes([sum(bit << (7 - j) for j, (bit, _) in enumerate(packet[i:i + 8]))]) +
            b''.join(value for _, value in packet[i:i + 8]) for i in range(0, len(packet), 8))

    for flag in range(16):
        emit('EGN', f'模式 0 参数 {flag:02d}，' + ('紧凑头' if flag % 2 else '扩展头'),
             'scene.egn', egn_payload(flag, flag % 2), bmp, 'BMP')

    def swg(image, variant, depth, method):
        header = bytearray(48)
        header[:4] = b'SWG\0'
        w, h = image.size
        struct.pack_into('<HH', header, 32, w, h)
        header[40] = depth
        header[47] = method is not None
        p = list(image.getdata())
        size = 48
        palette = b''
        if image.mode == 'P':
            table = image.getpalette()
            palette = b''.join(bytes((table[k + 2], table[k + 1], table[k], 0)) for k in range(0, 768, 3))
            struct.pack_into('<i', header, 20, 48 - 16)
            size += len(palette)
            pixels = bytes(p)
        else:
            pixels = b''.join(bgr(color) + bytes(color[3:]) for color in p)
        struct.pack_into('<i', header, 16, size - 16)
        row_bytes = w if image.mode == 'P' else w * len(p[0])
        flipped = b''.join(pixels[row * row_bytes:(row + 1) * row_bytes] for row in reversed(range(h)))
        if method is None:
            data = flipped
        elif method == 0:
            channels = len(p[0])
            data = bytes(6) + b''.join(flipped[c::channels] for c in range(channels))
        else:
            def rle(row):
                return bytes((257 - len(row), row[0])) if len(set(row)) == 1 else bytes((len(row) - 1, *row))
            rows = [rle([p[row * w + col][c] for col in range(w)]) for c in range(len(p[0])) for row in range(h)]
            data = (b'\0' * 4 if method == 2 else b'') + b'\0\1'
            data += b''.join(struct.pack('>H', len(row)) for row in rows) + b''.join(rows)
        emit('SWG', variant, 'scene.swg', bytes(header) + palette + data,
             encoded(image.convert('RGBA'), 'PNG'))

    palette = Image.new('P', rgb.size)
    palette.putpalette([x for n in range(256) for x in ((3*n)%256, (53*n)%256, (131*n)%256)])
    palette.putdata(range(18))
    color = rgb.convert('RGBA')
    color.putalpha(Image.new('L', rgb.size, 47))
    swg(rgb, '原始 24 位', 1, None)
    swg(color, '原始 32 位', 2, None)
    swg(palette, '原始索引调色板', 0, None)
    swg(rgb, '平面 0', 1, 0)
    swg(color, '平面 0 含透明度', 2, 0)
    swg(color, '平面 1 行游程与直接头', 2, 1)
    swg(rgb, '平面 1 填充头', 1, 2)

    bad = root / '反例'
    bad.mkdir(exist_ok=True)
    (bad / 'without.fg').write_bytes(b'FWEI\0' + bytes(60))
    (bad / 'broken.lmg').write_bytes(b'LMG\x01' + struct.pack('<II', 20, 20) + bytes(30))
    (bad / 'broken.egn').write_bytes(egn_payload(1, True)[:27])
    (bad / 'broken.swg').write_bytes(b'SWG\0' + bytes(44))
    nested = root / '混合封包'
    nested.mkdir(exist_ok=True)
    with zipfile.ZipFile(nested / 'pictures.zip', 'w', zipfile.ZIP_DEFLATED) as archive:
        for case in cases:
            if case['nested']:
                source = root / case['source']
                archive.write(source, case['id'] + '/' + source.name)
    dump(root / '图片样本.json', cases)


if __name__ == '__main__':
    root = Path(sys.argv[2])
    if sys.argv[1] == 'create':
        create(root)
    else:
        out = Path(sys.argv[3])
        verify(root, out, sys.argv[4:])
        for c in read(root / '图片样本.json'):
            if c['geometry'] is None:
                continue
            a, = lines(out / c['id'] / 'assets.jsonl')
            assert [a['offsetX'], a['offsetY'], a['dependency']] == c['geometry'], (c, a)
