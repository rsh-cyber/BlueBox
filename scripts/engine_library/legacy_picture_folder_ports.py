"""Build format-specific image fixtures, preserving the expected pixels independently of BlueBox."""
from io import BytesIO
from pathlib import Path
import hashlib
import struct
import sys
import zipfile
import zlib

from PIL import Image
from legacy_audio_folder_ports import half, ike_literals, lzss, pack, xor
from verify_audio_folder_ports import dump, read
from picture_folder_ports import verify


def create(root):
    owners = read(root.parent / "图像类型.json")
    cases = []

    def write(path, content):
        result = root / path
        result.parent.mkdir(parents=True, exist_ok=True)
        result.write_bytes(content)

    def emit(tag, suffix, src, encoded, ext="BMP", variant=""):
        key = tag.replace("/", "_") + "_" + str(len(cases) + 1)
        folder = Path("图片输入") / key
        path = folder / ("picture" + suffix)
        reference = Path("已知图像") / (key + "." + ext.lower())
        write(path, src)
        write(reference, encoded)
        with Image.open(BytesIO(encoded)) as im:
            width, height = im.size
            pixel_hash = hashlib.sha256(im.convert("RGBA").tobytes()).hexdigest()
        cases.append(dict(id=key, tag=tag, owner=owners[tag], source=path.as_posix(), selected=folder.as_posix(),
                          canonical=reference.as_posix(), canonicalOwner=owners[ext], width=width, height=height,
                          expectedPixels=pixel_hash, sourceSha256=hashlib.sha256(src).hexdigest(),
                          entries=1, sample="构造文件", variant=variant))

    w, h = 12, 7
    colors = [((11*n) % 256, (137*n) % 256, (83*n) % 256) for n in range(w*h)]
    im = Image.new("RGB", (w, h))
    im.putdata(colors)

    def encoded(image, codec="PNG"):
        stream = BytesIO()
        image.save(stream, codec)
        return stream.getvalue()

    bmp, png, jpg = (encoded(im, codec) for codec in ("BMP", "PNG", "JPEG"))
    rgba = Image.new("RGBA", im.size)
    rgba.putdata([(*c, (i*71+1)&255) for i, c in enumerate(colors)])
    raw24 = im.tobytes("raw", "BGR")
    raw32 = rgba.tobytes("raw", "BGRA")
    opaque32 = im.convert("RGBA").tobytes("raw", "BGRA")
    apng = encoded(rgba)

    def flip(data, stride):
        return b"".join(data[y*stride:(y+1)*stride] for y in reversed(range(h)))

    def b(tag, suffix, raw, variant=""):
        emit(tag, suffix, raw, bmp, variant=variant)

    def p(tag, suffix, raw, expected=png, variant=""):
        emit(tag, suffix, raw, expected, "PNG", variant)

    b("IMG/BMP", ".img", xor(bmp[:32], 255) + bmp[32:])
    p("IMG/PNG", ".img", xor(png[:32], 255) + png[32:])
    b("MD", ".md", b"MD" + bytes(8) + lzss(bmp))
    b("CSF", ".csf", b"CSF" + bytes(8) + lzss(bmp))
    b("GRD", ".grd", b"CMP_" + bytes(8) + lzss(bmp, 32))
    b("PBM", ".pbm", pack(len(bmp)) + lzss(bmp))
    b("BMP/ADVG", ".bmp", b"ADVG" + lzss(bmp))
    szdd = b"SZDD\x88\xf0\x27\x33A\0" + pack(len(bmp))
    b("BM_", ".bm_", szdd + lzss(bmp, 32))
    zbm = xor(bmp[:100], 255) + bmp[100:]
    b("ZBM", ".zbm", szdd + lzss(zbm, 32))
    ike = b"\x9d\x89ike" + bytes(6) + half(len(bmp))
    b("BMP/IKE", ".ike", ike + ike_literals(bmp))
    moko = bytearray(lzss(bmp, 32))
    for i in range(len(moko)-1):
        moko[i+1] ^= 1^moko[i]
        moko[i] ^= 0x23^moko[i+1]
    b("BMP/NNNN", ".bmp", b"NNNN" + pack(len(bmp)) + moko)
    b("PMP", ".pmp", xor(zlib.compress(bmp), 0x21))
    def cycle_xor(data, key):
        return bytes(value ^ key[i % len(key)] for i, value in enumerate(data))
    b("GRA/VS", ".gra", b"Virgin Snow Compressed Data 1.0".ljust(32,b"\0") + cycle_xor(zlib.compress(bmp), (0x5a, 0xa5)))
    kgp = b"GRPH" + bytes((0x70, 0x27, 0, 0)) + pack(len(png))
    p("KGP", ".kgp", kgp + pack(0, 0) + xor(png, 0x57), variant="普通 PNG 载荷")
    p("KGP", ".kgp", kgp + pack(1, 16, 2, 4) + bytes(16) + xor(png, 0x57), variant="带坐标头")
    ncl = b"CELL" + pack(0x010100) + bytes(16) + pack(w, h, 0)
    b("NCL", ".ncl", ncl + bmp, "无独立 alpha")
    alpha = Image.new("L", im.size)
    alpha.putdata([(i*13)%256 for i in range(w*h)])
    alpha_rgba = im.copy()
    alpha_rgba.putalpha(alpha)
    p("NCL", ".ncl", ncl + bmp + encoded(alpha.convert("RGB"), "BMP"),
      encoded(alpha_rgba), "同尺寸灰度 alpha")

    cp_tokens = [(True, bytes((c,))) for c in bmp]
    use = bmp.index(bytes(3), 15)
    cp_tokens[use:use+3] = [(False, b"\x70\x01")]
    cpdata = bytearray()
    for i in range(0, len(cp_tokens), 8):
        group = cp_tokens[i:i+8]
        cpdata.append(sum(0x80 >> n for n, (literal, _) in enumerate(group) if literal))
        cpdata.extend(b"".join(d for _, d in group))
    b("BMP/CP", ".cp", b"CP" + cpdata, "字面量和回引")
    sc = b"SCPz" + pack(len(bmp) ^ 0x65641538)
    previous = 127
    for i in range(0, len(bmp), 31):
        sc += pack(1)
        for c in bmp[i:i+31]:
            sc += bytes((c ^ previous,))
            previous = c
    b("SCP", ".scp", sc)
    b("GTO", ".gto", bytes((v + 12) & 255 for v in bmp))
    key = b"JKf]A11!"
    ggp = b"GGPFAIKE" + bytes(4) + cycle_xor(b"GGPFAIKE", key) + pack(36, len(png)) + bytes(8)
    p("GGP", ".ggp", ggp + cycle_xor(png, key))
    p("GGA", ".gga", half(2, 3, w, h) + pack(len(raw24)) + lzss(raw24))
    p("GRP", ".grp", b"GRP\0" + half(0, 0, w, h) + flip(raw32, w*4), apng)
    p("BGRA", ".argb", b"BGRA" + pack(0x08080808, w, h) + raw32, apng)
    for extra in (b"", b"\xa9\xab"):
        p("IMG/HF", ".img", pack(w, h) + flip(raw24, w*3) + extra, variant=f"尾部 {len(extra)} 字节")
    b("PIC/SPRITE", ".pic", b"PIC" + bytes(7) + bmp[10:])
    b("PTI", ".pti", bmp[:14] + bytes(2) + bmp[14:])

    def saiki(body):
        dst = bytearray(body)
        dst[0] ^= 255
        dst[1] = (~((body[1] >> 1) | (body[1] << 7))) & 255
        shift, remain = 1, body[0]
        for i in range(2, min(len(dst),202)):
            dst[i] = ((body[i] >> shift) | (body[i] << (8-shift))) & 255
            shift = shift % 6 + 1
            remain -= 1
            if not remain:
                remain = body[1] if shift <= 4 else body[0]
                shift = 1
        return dst

    b("BMX", ".bmx", saiki(bmp))
    emit("JPX", ".jpx", saiki(jpg), jpg, "JPEG")

    def slg(body):
        state, out = 0x7f7f7f7f, bytearray()
        for c in body:
            state = (0x343fd*state + 0x269ec3) & 0xffffffff
            out.append((c + (state >> 16)) & 255)
        return out

    p("TIG", ".tig", slg(png))
    emit("TIC", ".tic", slg(jpg), jpg, "JPEG")
    b("GAM", ".gam", b"GAM\0" + bytes(4) + b"".join(b"\0\0" + bmp[i:i+16] for i in range(0, len(bmp), 16)))
    substitution = bytes((129, 2, 0))
    # Identity table encoded as skip 128 + identity at index 128, skip 126 + identity at index 255.
    table = bytes((255, 128, 253, 255))
    b("EXP/CLIO", ".exp", b"PXEN" + b"fixture.bmp".ljust(32,b"\0") + pack(len(bmp)) +
      table + struct.pack(">H",len(bmp)) + bmp)
    for bits, data in ((24,raw24),(32,opaque32)):
        p("LGF", ".lgf", b"lgf" + bytes((bits,)) + half(w,h) + bytes(4) + data, variant=f"{bits}bpp")
    palette = bytes(v for i in range(256) for v in (i,(i*11)&255,(i*17)&255,255))
    indexed = Image.new("RGB", im.size)
    indexed.putdata([tuple(palette[4*i:4*i+3]) for i in range(w*h)])
    p("LGF", ".lgf", b"lgf\x09" + half(w,h) + bytes(4) + palette + bytes(range(w*h)),
      encoded(indexed), "8bpp 调色板")
    p("KGR", ".kgr", bmp[:54] + flip(raw24,w*3), variant="24bpp")
    quantized = Image.new("RGB", im.size)
    quantized.putdata([((i%2)*255, ((i//2)%2)*255, ((i//4)%2)*255) for i in range(w*h)])
    q = quantized.tobytes()
    raw16 = b"".join(half(((q[i]>>3)<<11)|((q[i+1]>>2)<<5)|(q[i+2]>>3)) for i in range(0,len(q),3))
    b16 = bytearray(bmp[:54])
    b16[2:6] = pack(54+len(raw16))
    b16[28:30] = half(16)
    b16[34:38] = pack(len(raw16))
    p("KGR", ".kgr", b16 + flip(raw16,w*2), encoded(quantized), "RGB565")

    mixed = root / "混合封包"
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed / "pictures.zip", "w", zipfile.ZIP_DEFLATED) as archive:
        for c in cases:
            archive.write(root / c["source"], c["id"] + "/" + Path(c["source"]).name)
    write(Path("反例") / "invalid.kgp", kgp + pack(1, 20000000) + b"broken file".ljust(40,b"\0"))
    write(Path("反例") / "invalid.img", pack(0xffffffff,0x80000001) + bytes(40))
    write(Path("反例") / "invalid.bm_", szdd + b"\xffBM")
    write(Path("反例") / "invalid.lgf", b"lgf\x20" + half(65535,65535) + bytes(32))
    assert {c["tag"] for c in cases} == set(owners) - {"BMP", "PNG", "JPEG"}
    dump(root / "图片样本.json", cases)


if __name__ == "__main__":
    mode, root = sys.argv[1], Path(sys.argv[2])
    if mode == "create":
        create(root)
    else:
        verify(root, Path(sys.argv[3]), sys.argv[4:])
