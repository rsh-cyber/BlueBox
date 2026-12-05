"""Folder and nested ZIP tests for Studio Jikkenshitsu and C's Ware images."""
import hashlib
import io
from pathlib import Path
import struct
import sys
import zipfile

from PIL import Image

from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


def encrypted(data, key):
    from cryptography.hazmat.primitives.ciphers import Cipher, modes
    from cryptography.hazmat.decrepit.ciphers.algorithms import TripleDES

    count = len(data) // 8 * 8
    cipher = Cipher(TripleDES(bytes([key, 0, 0, 0, 0, 0, 0, 0])), modes.ECB()).encryptor()
    return cipher.update(data[:count]) + cipher.finalize() + data[count:]


def lzss(data):
    return b''.join(b'\xff' + data[i:i + 8] for i in range(0, len(data), 8))


def canonical(color, width, height):
    result = Image.new('RGBA', (width, height))
    result.putdata(color)
    return result


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    owners = read(root.parent / '图像第三十批类型.json')
    cases = []

    def emit(tag, name, data, image, variant, key=None):
        case = 'g' + str(len(cases)).zfill(2)
        folder = Path('文件夹') / case
        source = folder / name
        (root / folder).mkdir(parents=True, exist_ok=True)
        (root / source).write_bytes(data)
        picture = Path('凭据') / (case + '.png')
        (root / picture.parent).mkdir(exist_ok=True)
        image.save(root / picture)
        cases.append(dict(id=case, owner=owners[tag], tag=tag, selected=folder.as_posix(),
                          source=source.as_posix(), canonical=picture.as_posix(), width=image.width,
                          height=image.height, canonicalOwner='GameRes|GameRes.PngFormat',
                          expectedPixels=hashlib.sha256(image.tobytes()).hexdigest(), variant=variant,
                          referenceKey=[key >> 4, key & 15] if key is not None else None,
                          sample='构造文件', sourceSha256=hashlib.sha256(data).hexdigest(), entries=1))

    colors = [((3*i)%256, (21*i)%256, (51*i)%256, 255) for i in range(256)]
    palette = b''.join(bytes([b, g, r, 0]) for r, g, b, a in colors)
    height = 4

    def image_from_indices(index, w):
        return canonical([colors[code] for row in reversed(range(height)) for code in index[row*w:(row+1)*w]], w, height)

    width = 8
    modes = bytes([0, 1, 2, 3])
    pixels = []
    controls = bytearray()
    literals = bytearray()
    grids = [[0, 0, 0, 0, 0, 1, 2, 3], [0, 1, 2, 3, 1, 2, 3, 0],
             [1, 2, 1, 2, 0, 1, 2, 0], [0, 1, 2, 3, 1, 2, 3, 0]]
    # On the first row, only the previous-pixel reference is valid.
    grids[0][-2:] = [1, 1]
    clocks = [[0, -1, -width, -width-1], [0, -1, -2, -3],
              [0, -width, -2*width, -3*width], [0, -width-1, -width, -width+1]]
    for row, commands in enumerate(grids):
        for x, command in enumerate(commands):
            if command:
                pixels.append(pixels[len(pixels) + clocks[row][command]])
            else:
                val = 31 + 4*row + 13*x
                literals.append(val)
                pixels.append(val)
        controls.extend(sum(commands[i+j] << (6-2*j) for j in range(4)) for i in range(0, width, 4))
    bits_at = 32 + 1024 + len(modes)
    data_at = bits_at + len(controls)
    raw = palette + modes + controls + literals
    expected = image_from_indices(pixels, width)
    for key in (None, 0xc5, 0xa0, 0xf0):
        head = struct.pack('<IHH6i', 8 if key is None else 0x8008, width, height,
                           bits_at, len(controls), data_at, len(literals), 0, 0)
        emit('GRC', 'tile.grc', head + (raw if key is None else encrypted(raw, key)),
             expected, '四类行引用，原始数据' if key is None else '四类行引用，兼容参数 ' + f'{key:02x}', key)

    def grd(depth, w, data, image, suffix, alpha=b'', key=None):
        packed = lzss(bytes(40) + data)
        head = bytearray(24)
        head[:6] = b'GRD ' + bytes([depth, 128 if key is not None else 0])
        struct.pack_into('<HH', head, 6, w, height)
        struct.pack_into('<i', head, 12, len(packed))
        struct.pack_into('<i', head, 20, len(alpha))
        if key is not None:
            packed = encrypted(packed, key)
        emit('GRD/SJ', 'tile.grd', head + packed + lzss(alpha), image, suffix)

    rgb = canonical([colors[17 + i] for i in range(6*height)], 6, height)
    rgb_body = b''.join(bytes([b, g, r]) for y in reversed(range(height)) for r,g,b,a in
                        [rgb.getpixel((x, y)) for x in range(6)])
    grd(24, 6, rgb_body, rgb, '24 位 LZSS')
    grd(24, 6, rgb_body, rgb, '24 位 LZSS 与原版缺省参数', key=0xf0)
    indexes = [(13*y+3*x)%256 for y in range(height) for x in range(8)]
    base = canonical([colors[code] for y in reversed(range(height)) for code in indexes[y*8:y*8+7]], 7, height)
    grd(8, 7, palette+bytes(indexes), base, '索引色末尾行填充')
    edits = [[(1, 7, 3), (6, 22, 25)], [], [(3, 99, 5)], [(1, 5, 0)]]
    locations = []
    values = []
    for row in edits:
        locations.append(len(values))
        values.extend(row)
    alpha = struct.pack('<4H4i', *(len(row) for row in edits), *locations)
    alpha += b''.join(struct.pack('<HBB', *record) for record in values)
    for y in range(height):
        for x in range(7):
            c = base.getpixel((x,y))
            index = indexes[(height-y-1)*8+x]
            base.putpixel((x,y), (*c[:3], 0 if index == 0 else 255))
        for x, c, a in edits[y]:
            chosen = colors[c] if a else base.getpixel((x,y))
            base.putpixel((x,y), (*chosen[:3], min(15, a)*17))
    grd(8, 7, palette+bytes(indexes), base, '索引色透明度表的行号及覆盖顺序', alpha)

    def sjdat(flags, colors_count, data, expected, variant, raw=False, alpha=None, key=None):
        head = bytearray(38)
        head[:3] = bytes((flags, 0, 1))
        struct.pack_into('<HH', head, 22, expected.width, expected.height)
        struct.pack_into('<H', head, 30, colors_count)
        struct.pack_into('<i', head, 34, 0 if raw else len(data))
        if key is not None and not raw:
            data = encrypted(data, key)
        if alpha is not None:
            data += struct.pack('<i', len(alpha)) + (alpha if key is None else encrypted(alpha, key))
        emit('DAT/SPEED', 'layer.dat', head + palette[:4*colors_count] + data, expected, variant, key)

    indexes = [value for value in range(1,5) for _ in range(8)]
    packed = bytes(x for value in range(1, 5) for x in (value, value, 8))
    sjdat(3, 16, bytes(indexes), image_from_indices(indexes, 8), '索引色原始数据', raw=True)
    sjdat(3, 16, packed, image_from_indices(indexes, 8), '索引色游程')
    for key in (0xc5,0xa0,0xf0):
        sjdat(11, 16, packed, image_from_indices(indexes, 8), '索引色游程与兼容参数 ' + f'{key:02x}', key=key)
    alpha_values = [0x12, 0x34, 0x56, 0x78] * 4
    alpha_pixels = [17*value for x in alpha_values for value in (x >> 4, x & 15)]
    expected = canonical([(*colors[indexes[x]][:3], alpha_pixels[x])
                          for y in reversed(range(height)) for x in range(8*y,8*y+8)], 8, height)
    sjdat(7, 16, packed, expected, '索引色与透明度游程', alpha=bytes(alpha_values))
    sjdat(15, 16, packed, expected, '索引色与透明度采用兼容参数', alpha=bytes(alpha_values), key=0xc5)
    gray = bytes([0x01,0x34,0x78,0x9a,0,0,0,0,0x12,0x56,0x9a,0xcd,0,0,0,0,
                  0x23,0x67,0xab,0xde,0,0,0,0,0x34,0x78,0xbc,0xef,0,0,0,0])
    expected = canonical([(17*n,17*n,17*n,255) for y in reversed(range(height))
                          for value in gray[8*y:8*y+4] for n in (value>>4,value&15)], 8, height)
    sjdat(0x46, 0, gray, expected, '没有调色板的四位灰度', raw=True)

    def bpc(depth,w,body,expected,variant):
        header=struct.pack('<IIIHH24x', 40,w,height,1,depth)
        emit('BPC','scene.bpc',header+body,expected,variant)

    mask = [0x86, 0x5a, 0xcc, 0xf0]
    rows = [(x >> (7-b))&1 for x in mask for b in range(8)]
    bpc(1, 8, palette[:8]+bytes(mask), image_from_indices(rows,8), '1 位索引色')
    simple = [2]*4+[12]*4+[1,9,3,8,4,9,5,14]
    body=bytes([2,254,3,12,254,3,*simple[8:]])
    bpc(8,4,palette+struct.pack('<iB',len(body),254)+body,image_from_indices(simple,4),'8 位短控制符')
    ext = [7,7,7,4,245,5,5,5,1,2,3,4]
    body=bytes([7,245,33,2,4,245,5,245,33,2,1,2,3,4])
    bpc(8,3,palette+struct.pack('<iBB',len(body),245,33)+body,image_from_indices(ext,3),
        '8 位双字节控制符与同值普通索引')
    bgra = [(value, (83+value)%256, (17+value)%256,255) for value in ext]
    rgb = canonical([item for row in reversed(range(height)) for item in bgra[row*3:(row+1)*3]],3,height)
    rp = body
    gp = bytes([(83+v)%256 for v in ext])
    bp = bytes([24,254,2,*((17+v)%256 for v in ext[3:])])
    bpc(24,3,struct.pack('<3i6B',len(bp),len(gp),len(rp),254,255,245,0,0,33)+bp+gp+rp,rgb,
        '24 位三通道分别应用游程')

    bad = root / '反例'
    bad.mkdir(exist_ok=True)
    (bad / 'broken.bpc').write_bytes(struct.pack('<IIIHH24x',40,8,4,1,8)+palette+b'\x01\0\0\0\xfe\xfe')
    (bad / 'broken.grc').write_bytes(struct.pack('<IHH6i',8,8,4,bits_at,len(controls),data_at,1,0,0)
                                     + palette + b'\xff\x01\x01\x01' + controls + b'\1')
    (bad / 'broken.grd').write_bytes(b'GRD \x08\0\x01\0\x01\0'+bytes(24))
    nested = root / '混合封包'
    nested.mkdir(exist_ok=True)
    with zipfile.ZipFile(nested / 'pictures.zip', 'w', zipfile.ZIP_DEFLATED) as archive:
        for case in cases:
            source = root / case['source']
            archive.write(source,case['id']+'/'+source.name)
    dump(root / '图片样本.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root)
    else:verify(root,Path(sys.argv[3]),sys.argv[4:])
