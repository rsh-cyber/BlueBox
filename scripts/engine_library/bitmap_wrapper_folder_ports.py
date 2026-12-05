"""Verify tiled, wrapped and indexed bitmaps in their folder entry points."""

from pathlib import Path
import io
import struct
import sys
import zipfile

from PIL import Image

from colormap_folder_ports import bitmap_tokens
from compressed_archive_folder_ports import PNG, sha
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import reserve, verify as verify_archives
from legacy_audio_folder_ports import half, pack
from legacy_pack_folder_ports import lzss
from picture_folder_ports import verify as verify_pictures
from texture_folder_ports import reverse_rows, rows_with_padding
from verify_audio_folder_ports import dump, read


def msb_bits(values):
    bits="".join(format(value,f"0{width}b") for value,width in values)
    return int(bits.ljust((len(bits)+7)//8*8,"0"),2).to_bytes((len(bits)+7)//8,"big")


def k2_bitmap(data):
    flags, values = [], []
    for i,token in enumerate(bitmap_tokens(data,17)):
        if isinstance(token,int):
            flags.append((1,1))
            values.append((token,8))
        else:
            count,distance=token
            wide=count>9 or distance>512 or i%2==1
            flags.extend(((0,1),(int(wide),1)))
            values.extend(((distance-1,14 if wide else 9),(count-(3 if wide else 2),4 if wide else 3)))
    ctl=msb_bits(flags)
    return reserve(22,{0:b"K2\x18\0",6:pack(len(data)),18:pack(16+len(ctl))})+ctl+msb_bits(values)


def mgr_compress(data):
    pieces=[]
    offset=0
    for token in bitmap_tokens(data,64):
        if isinstance(token,int):
            pieces.append(token)
            offset+=1
        else:
            count,distance=token
            if distance>=offset:
                pieces.extend(data[offset:offset+count])
            else:
                pieces.append(token)
            offset+=count
    output=bytearray()
    pending=bytearray()
    def literals():
        for at in range(0,len(pending),32):
            section=pending[at:at+32]
            output.append(len(section)-1)
            output.extend(section)
        pending.clear()
    for token in pieces:
        if isinstance(token,int):
            pending.append(token)
            continue
        literals()
        count,distance=token
        count-=2
        distance-=1
        output.append(min(count,7)*32+(distance>>8))
        if count>=7:
            output.append(count-7)
        output.append(distance&255)
    literals()
    return bytes(output)


def prepare(root,picture_root):
    root.mkdir(parents=True,exist_ok=False)
    picture_root.mkdir(parents=True,exist_ok=False)
    owners=read(picture_root.parent/"图像第二十二批类型.json")
    archives=read(root.parent/"封包第三十批类型.json")
    samples=[]
    def write(rel,data):
        path=picture_root/rel
        path.parent.mkdir(parents=True,exist_ok=True)
        path.write_bytes(data)
    def emit(tag,ext,bytes,expected,variant):
        key=f"bitmap_{len(samples):02d}"
        folder=Path("文件夹")/key
        src=folder/("frame"+ext)
        image=expected.convert("RGBA")
        proof=Path("预期像素")/(key+".png")
        write(src,bytes)
        write(proof,blob(image))
        samples.append(dict(id=key,tag=tag,owner=owners[tag],selected=folder.as_posix(),source=src.as_posix(),
                            sourceSha256=sha(bytes),sample="构造文件",canonical=proof.as_posix(),canonicalOwner=PNG,
                            width=image.width,height=image.height,expectedPixels=sha(image.tobytes()),
                            entries=1,variant=variant))

    w,h=8,5
    n=w*h
    rgba=Image.new("RGBA",(w,h))
    rgba.putdata([((i*13+31)&255,(i*79+67)&255,(i*47+57)&255,(i*29+41)&255) for i in range(n)])
    rgb=rgba.convert("RGB")
    bmp=blob(rgb,"BMP")
    palette=[(i,(i*7+42)&255,(i*19+7)&255) for i in range(256)]
    indices=bytes((i*13+71)&255 for i in range(n))
    bgra=rgba.tobytes("raw","BGRA")
    bgr=rgb.tobytes("raw","BGR")

    canvas=Image.new("RGBA",(9,7))
    tiles=[((0,0),None),((1,1),Image.new("RGBA",(4,3),(127,23,97,255))),
           ((2,2),Image.new("RGBA",(4,2),(0,255,0,128))),((3,3),Image.new("RGBA",(1,1),(99,51,67,0)))]
    dpng=b"DPNG"+pack(0,len(tiles),*canvas.size)
    for (left,top),im in tiles:
        if im is None:
            dpng+=bytes(28)
            continue
        pixels=blob(im)
        dpng+=pack(left,top,*im.size,len(pixels),0,0)+pixels
        if im.getpixel((0,0))[3]==0:
            canvas.paste((0,0,0,0),(left,top,left+1,top+1))
        else:
            canvas.paste(im,(left,top))
    emit("DPNG",".png",dpng,canvas,"空块、重叠块和半透明")

    color_run=Image.new("RGB",(w,h))
    color_run.putdata([(11,97,44)]*13+[(74,82,203)]+[(197,89,61)]*(n-14))
    rich=blob(color_run,"BMP")
    rgbs=[rich[i:i+3][::-1] for i in range(54,len(rich),3)]
    words=bytearray()
    i=0
    while i<len(rgbs):
        end=i+1
        while end<len(rgbs) and rgbs[end]==rgbs[i]:
            end+=1
        if end-i==1:
            words+=rgbs[i]
        else:
            words+=rgbs[i]*2+half(end-i-2)
        i=end
    emit("BMP/RLE",".bmp",b"BMP24RLE"+rich[:54]+words,color_run,"相同像素触发重复段")

    for mode,mw,mh,depth in (("mg1",15,12,24),("mg2",64,5,32)):
        columns=5 if mode=="mg1" else mw//32
        im=Image.new("RGB",(mw,mh))
        im.putdata([((i*51+31)&255,(i*17+77)&255,(i*11+69)&255) for i in range(mw*mh)])
        expanded=im.tobytes("raw","BGR") if depth==24 else im.convert("RGBA").tobytes("raw","BGRA")
        pitch=mw*(depth//8)
        step=pitch//columns
        rows=(mh+columns-1)//columns
        container=bytearray()
        for row in range(rows-1,-1,-1):
            for x in range(columns-1,-1,-1):
                for y in range(columns):
                    offset=(y*rows+row)*pitch+x*step
                    block=expanded[offset:offset+step]
                    container+=block if len(block)==step else bytes(step)
        head=reserve(54,{0:b"BM",2:pack(54+len(container)),10:pack(54,40,mw,mh),
                         26:half(1,depth),34:pack(len(container))})
        emit("MG1","."+mode,head+container,im,"行块重排和填充块，"+mode.upper())

    emit("K2",".k2",k2_bitmap(bmp),rgb,"独立位流与短长回引")

    flat=Image.new("RGB",(w,h),(93,93,93))
    for im,fmt,ext in [(rgba,"PNG",".png"),(flat,"JPEG",".jpg")]:
        data=blob(im,fmt)
        key=b"InputOriginalKey"
        protected=bytes(c^key[i%len(key)] if c not in (0,key[i%len(key)]) else c for i,c in enumerate(data))
        with Image.open(io.BytesIO(data)) as orig:
            emit("UTAGE",ext,protected,orig.copy(),fmt+" 原版公开参数与特殊字节保留")

    for depth,table,body,im in ((8,0,indices,Image.frombytes("L",(w,h),indices)),(24,0,bgr,rgb),(32,0,bgra,rgba),
                                 (8,3,indices,None),(8,4,indices,None)):
        channels=depth//8
        pitch=w*channels+4
        pixels=rows_with_padding(body,w*channels,pitch)
        screen=b"".join(bytes((b,g,r))+bytes(table-3) for r,g,b in palette) if table else b""
        if im is None:
            im=Image.new("RGB",(w,h))
            im.putdata([palette[i] for i in indices])
        raw=b"IAR\0SAS5"+pack(w,h,6,8,depth,pitch,len(screen),len(pixels))+screen+pixels
        emit("IAR/IMAGE",".iar",raw,im,f"{depth} 位、{table} 字节配色和行距")

    bgra_rev=reverse_rows(bgra,4*w)
    bmp32=reserve(54,{0:b"BM",2:pack(54+len(bgra_rev)),10:pack(54,40,w,h),26:half(1,32),34:pack(len(bgra_rev))})+bgra_rev
    for body,im in [(bmp,rgb),(bmp32,rgba)]:
        data=mgr_compress(body)
        emit("MGR",".mgr",half(1)+pack(len(body),len(data))+data,im,"单幅 BMP 字典"+("与透明度" if im is rgba else ""))
    other=blob(color_run,"BMP")
    non_alpha=[(bmp,rgb),(other,color_run)]
    parts=[]
    offsets=[]
    at=2+4*len(non_alpha)
    expects=[]
    for index,(body,im) in enumerate(non_alpha):
        packed=mgr_compress(body)
        block=pack(len(body),len(packed))+packed
        offsets.append(at)
        parts.append(block)
        at+=len(block)
        im=im.convert("RGBA")
        expects.append(dict(name=f"pages#{index:04d}.bmp",referenceSha256=sha(body).upper(),geometry=[0,0,w,h],
                            expectedPixels=sha(im.tobytes()),expectedRefPixels=sha(im.tobytes("raw","BGRA")),
                            previewOwner=PNG,category="其他图像"))
    arc=half(2)+pack(*offsets)+b"".join(parts)
    dest=root/"构造输入"/"mgr"/"pages.mgr"
    dest.parent.mkdir(parents=True)
    dest.write_bytes(arc)
    dump(root/"构造样本期望.json",[dict(id="mgr",tag="MGR",owner=archives["MGR"],source="mgr/pages.mgr",
                                        sourceSha256=sha(arc),sample="构造文件",rows=expects,
                                        variant="两条独立偏移、字典与逐图导出")])

    for rotate in (True,False):
        values=[]
        for (value,) in struct.iter_unpack("<H",bmp):
            values.append(((value>>4)|(value<<12))&65535 if rotate else int(f"{value:016b}"[::-1],2))
        encoded=half(*values)
        emit("JMG",".jmg",encoded,rgb,"十六位循环移位" if rotate else "十六位比特反序")

    first=bytes((22,48,84))*w
    literal=bytes((63,73,82,50,92,135))
    run=bytes((33,59,75))
    middle=bytes(9)+run*3+literal
    top=bgr[:3*w]
    residual=[first,middle,bytes(3*w),top]
    a=bytearray()
    output=[]
    for plane in residual:
        if a:
            plane=bytes(x^y for x,y in zip(a,plane))
        a=bytearray(plane)
        output.append(plane)
    steps=b"\xff"+first[:3]+b"\0\0\1\x83"+run+b"\2"+literal+b"\x80\x08"+top
    raw=b"XL24"+pack(0,w,4)+steps
    emit("XL24",".bmp",raw,Image.frombytes("RGB",(w,4),b"".join(reversed(output)),"raw","BGR"),
         "倒序行、跳过、字面、游程和上一行异或")

    def scale(x):
        return (x<<3)|(x>>2)
    coords=[(i%32,i*3%32,i*7%32) for i in range(n)]
    crowd=Image.new("RGB",(w,h))
    crowd.putdata([tuple(map(scale,p)) for p in coords])
    salt=0x259a+5
    cwd=reserve(56,{0:b"cwd format  - version 1.00 -",44:pack((w-salt)&0xffffffff,(h-salt)&0xffffffff),
                    52:b"\x05"})+half(*(r<<10|g<<5|b for r,g,b in coords))
    cw=bytes.fromhex("535a444488f02733")+b"AD"+pack(len(cwd))+lzss(cwd)
    emit("CWL",".cwl",cw,crowd,"SZDD 中的 CWD 与 BGR555")

    mixed=picture_root/"混合封包"
    mixed.mkdir()
    with zipfile.ZipFile(mixed/"pictures.zip","w",zipfile.ZIP_DEFLATED) as packer:
        for case in samples:
            source=picture_root/case["source"]
            packer.write(source,case["id"]+"/"+source.name)
    write(Path("反例")/"尺寸越界.png",dpng[:12]+pack(1)+dpng[16:])
    assert set(owners)=={row["tag"] for row in samples}
    dump(picture_root/"图片样本.json",samples)


if __name__=="__main__":
    mode=sys.argv[1]
    root=Path(sys.argv[2])
    if mode=="create":
        prepare(root,root.parent/sys.argv[3])
    elif mode=="verify-pictures":
        verify_pictures(root,Path(sys.argv[3]),sys.argv[4:])
    else:
        raise SystemExit(verify_archives(root,Path(sys.argv[3]),sys.argv[4:]))
