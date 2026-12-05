"""Verify texture layouts, transparency, palettes and dictionary streams."""

from pathlib import Path
import sys
import zipfile
import zlib

from PIL import Image

from compressed_archive_folder_ports import PNG, sha
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import reserve
from legacy_audio_folder_ports import half, pack
from legacy_pack_folder_ports import lzss
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


def reverse_rows(data, pitch):
    return b"".join(data[i:i+pitch] for i in range(len(data)-pitch, -1, -pitch))


def rows_with_padding(data, pitch, aligned):
    return b"".join(data[i:i+pitch].ljust(aligned, b"\0") for i in range(0, len(data), pitch))


def tim_bytes(seed):
    while True:
        seed = (seed*214013+2531011) & 0xffffffff
        yield (seed >> 16) & 255


def make(root):
    owners = read(root.parent / "图像第十九批类型.json")
    rows = []
    root.mkdir(parents=True, exist_ok=False)

    def write(rel, data):
        absolute = root / rel
        absolute.parent.mkdir(parents=True, exist_ok=True)
        absolute.write_bytes(data)

    def emit(tag, ext, raw, image, variant, sides=()):
        key = f"texture_{len(rows):02d}"
        selected = Path("文件夹") / key
        source = selected / ("picture.alt" + ext)
        canon = Path("预期像素") / (key + ".png")
        image = image.convert("RGBA")
        write(source, raw)
        write(canon, blob(image))
        case = dict(id=key, tag=tag, owner=owners[tag], sample="构造文件", source=source.as_posix(),
                    selected=selected.as_posix(), sourceSha256=sha(raw), canonical=canon.as_posix(),
                    canonicalOwner=PNG, width=image.width, height=image.height,
                    expectedPixels=sha(image.tobytes()), variant=variant, entries=1, nested=not sides)
        if sides:
            case["companionFiles"] = [dict(name=n, sha256=sha(body)) for n, body in sides]
            for name, body in sides:
                write(selected / name, body)
        rows.append(case)

    w, h = 7, 4
    count = w*h
    rgba = Image.new("RGBA", (w,h))
    rgba.putdata([((i*37+21)&255, (i*67+55)&255, (i*47+61)&255, (i*17+41)&255) for i in range(count)])
    rgb = rgba.convert("RGB")
    bgr, bgra = rgb.tobytes("raw","BGR"), rgba.tobytes("raw","BGRA")
    rev_bgr, rev_bgra = reverse_rows(bgr,3*w), reverse_rows(bgra,4*w)
    alpha = rgba.getchannel("A").tobytes()
    indexes = bytes((i*7+44)&255 for i in range(count))
    shades = Image.frombytes("L",(w,h),indexes)

    for masked in (0,1):
        padding = b"\0"*6 if masked else b""
        body = bgr + padding
        emit("MTG", ".mtg", pack(w,h,len(body),masked) + body + (alpha if masked else b""),
             rgba if masked else rgb, "偏移后的独立透明平面" if masked else "BGR 原始数据")
        syg_head = reserve(32,{0:b"$SYG",16:pack(w,h),28:pack(len(body) if masked else 0)})
        emit("SYG", ".syg", syg_head + body + (alpha if masked else b""),
             rgba if masked else rgb, "独立透明平面与间隔" if masked else "无透明平面")
        alpha3 = b"".join(bytes((v,11,27)) for v in reverse_rows(alpha,w))
        emit("BIZ/2", ".biz", b"BIZ2"+half(w,h)+lzss(rev_bgr + (alpha3 if masked else b"")),
             rgba if masked else rgb, "LZSS 后按三字节取透明度" if masked else "LZSS 纯 BGR")

    gtx = reserve(144,{0:b"GPC0",12:half(0x2000),80:half(w,h,1)})+bgra
    emit("GTX", ".gtx", gtx, rgba, "0x2000 型原始 BGRA")
    write(Path("反例")/"旧型.gtx", gtx[:12] + half(0x1000) + gtx[14:])

    tw,th = 41,37
    tim = Image.new("RGB",(tw,th))
    tim.putdata([((i*13+99)&255,(i*23+211)&255,(i*41+71)&255) for i in range(tw*th)])
    tp = (3*tw+3)&~3
    tim_body = rows_with_padding(reverse_rows(tim.tobytes("raw","BGR"),3*tw),3*tw,tp)
    for seed in (0, 0xfedcab89):
        keygen = tim_bytes(seed)
        header = reserve(1024,{0x248:pack(tw),0x29c:pack(th),0x2ba:pack(tp),0x2de:b"TIM Data Ver 1.00\0"})
        header = bytearray(header)
        for i,offset in enumerate((18,42,98,118)):
            header[offset] = (seed>>(i*8))&255
        for i in range(512,1024):
            header[i] = (header[i] + next(keygen)) & 255
        key = bytes(next(keygen) for _ in range(4096))
        cipher = bytes((value+key[i%len(key)])&255 for i,value in enumerate(tim_body))
        emit("TIM/SLG", ".tim", bytes(header)+cipher, tim, f"随机状态 0x{seed:08x}、行填充和表重用")
        if seed:
            header[0x2de] ^= 0x20
            write(Path("反例")/"签名不符.tim", bytes(header)+cipher)

    for channels, body, image in ((1,indexes,shades),(3,bgr,rgb),(4,bgra,rgba)):
        comp=zlib.compress(body)
        raw=reserve(260,{0:b"NGP ",18:pack(len(comp),w,h)+half(channels),256:pack(len(body))})
        emit("NGP", ".ngp", raw+comp, image, f"{8*channels} 位，zlib 固定偏移")

    tone1, tone2, tone3, tone4 = (48,79,155), (138,48,80), (217,33,52), (53,38,171)
    marker = tone3[0]
    wire = bytes((*tone1,marker,3,*tone2,marker,0,*tone3[1:],*tone4))
    img=Image.frombytes("RGB",(3,2),reverse_rows(bytes(tone1*3+tone2+tone3+tone4),9),"raw","BGR")
    wbi=reserve(32,{0:b"WBI-V1.00\0",14:half(3,2),28:bytes([marker])})+wire
    emit("WBI", ".wbi", wbi, img, "像素游程、字面值和标记逃逸")

    bank = [((19+13*i)&255,(37+37*i)&255,(157+11*i)&255) for i in range(256)]
    colors3 = b"".join(bytes((b,g,r)) for r,g,b in bank)
    colors4 = b"".join(bytes((b,g,r,0)) for r,g,b in bank)
    clm_img=Image.new("RGB",(w,2),bank[77])
    clm_packed=b"\x01\x4d"+half((10<<12)|0xfee)
    for depth, ch, height, wire, table, canon in (
        (8,1,2,clm_packed,colors4,clm_img),(24,3,h,lzss(bgr),b"",rgb),(32,4,h,lzss(bgra),b"",rgb)
    ):
        head=reserve(64,{0:b"CLM 1.00",16:pack(64),28:pack(w,height,depth,w*height*ch)})
        emit("CLM", ".clm", head+table+wire, canon, f"{depth} 位 F&C 字典和调色板")
    write(Path("反例")/"展开长度不符.clm", head[:40]+pack(0xffffffff)+head[44:]+wire)

    cbm=b"CBM\0"+pack(w,h,count)+indexes
    cg=Image.new("RGB",(w,h))
    cg.putdata([bank[i] for i in indexes])
    emit("CBM", ".cbm", cbm, shades, "没有配色文件时使用灰度")
    emit("CBM", ".cbm", cbm, cg, "三字符前缀的配色", [("pic.pal",colors3)])
    emit("CBM", ".cbm", cbm, cg, "同名配色优先", [("picture.alt.pal",colors3),("pic.pal",bytes(768))])
    emit("CBM", ".cbm", cbm, cg, "编号配色优先", [("pic_2.pal",colors3),("pic_1.pal",bytes(768))])

    tb=reserve(24,{0:b"LEAF64K",12:half(w,h,24)})
    def flip_bytes(data):
        return bytes(value^255 for value in data)
    literal=b"".join(b"\0"+flip_bytes(rev_bgr[i:i+8]) for i in range(0,len(rev_bgr),8))
    emit("TB1", ".tb1", tb+literal, rgb, "位序与反码字面")
    run=b"\x80\x55"+half((0xfee<<4)|15)*5
    emit("TB1", ".tb1", tb+flip_bytes(run), Image.new("RGB",(w,h),(85,85,85)), "反码字典重叠引用")

    iw,ih,tx,ty=6,4,3,2
    rect=Image.new("RGBA",(iw,ih))
    rect.putdata([((i*17+53)&255,(i*57+37)&255,(i*31+133)&255,(i*13+107)&255) for i in range(iw*ih)])
    source=rect.tobytes("raw","BGRA")
    til=b"TIL0"+pack(iw,ih,tx,ty)
    target=bytearray(iw*ih*4)
    for y in range(ih//ty):
        for x in range(iw//tx):
            for row in range(ty):
                if (x+y+row)%3 == 0:
                    til+=pack(8,0)
                else:
                    skip=(y+row)%2
                    cx=tx-skip
                    at=4*((y*ty+row)*iw+x*tx+skip)
                    stripe=source[at:at+4*cx]
                    til+=pack(16+4*cx,1,skip,cx)+stripe
                    target[at:at+4*cx]=stripe
    emit("TIL", ".til", til, Image.frombytes("RGBA",(iw,ih),bytes(target),"raw","BGRA"), "分块空行、稀疏像素与透明度")
    write(Path("反例")/"空记录.til", til[:20]+pack(0)+til[24:])

    gray_pitch=(w+3)&~3
    bgr_pitch=(3*w+3)&~3
    for flag, body, canon, extra in (
        (b"gra\0",rows_with_padding(rev_bgr,3*w,bgr_pitch),rgb,b""),
        (b"mas\0",rows_with_padding(reverse_rows(indexes,w),w,gray_pitch),shades,b""),
        (pack(1),rev_bgra,rgba,pack(32)),
    ):
        packed=lzss(body)
        gra=flag+pack(w,h)+extra+pack(len(packed),len(body))+packed
        emit("GRA",".gra",gra,canon,"灰度、BGR 或显式真彩深度，含行对齐")

    amap=reserve(20,{0:b"AMAP",4:half(w,h),16:pack(count)})
    emit("AMAP",".af",amap+b"\x01\x65"+half(0xf0ee,0xf9ee),
         Image.new("L",(w,h),101),"倒计数字典及重叠回引")

    bmp32=reserve(54,{0:b"BM",2:pack(54+len(rev_bgra)),10:pack(54,40,w,h),26:half(1,32),34:pack(len(rev_bgra))})+rev_bgra
    emit("GR",".gr",lzss(blob(rgb,"BMP")),rgb,"LZSS 内的 24 位 BMP")
    emit("GR",".gr",lzss(bmp32),rgba,"以原生透明度读取 32 位像素")

    mixed=root/"混合封包"
    mixed.mkdir()
    with zipfile.ZipFile(mixed/"pictures.zip","w",zipfile.ZIP_DEFLATED) as stream:
        for case in rows:
            if case["nested"]:
                source=root/case["source"]
                stream.write(source,case["id"]+"/"+source.name)
    assert set(owners)=={case["tag"] for case in rows}
    dump(root/"图片样本.json",rows)


if __name__ == "__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        make(root)
    else:
        verify(root,Path(sys.argv[3]),sys.argv[4:])
