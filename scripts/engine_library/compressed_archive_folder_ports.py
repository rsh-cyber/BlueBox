"""Reproduce Pandora, Uran, and CRI/XTX reader checks."""
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import bz2
import random
import struct
import sys
import zipfile
import zlib

from PIL import Image

from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import reserve, verify as verify_archives
from legacy_audio_folder_ports import half, pack
from legacy_pack_folder_ports import lzss
from legacy_record_archive_folder_ports import fixed_name
from picture_folder_ports import verify as verify_pictures
from verify_audio_folder_ports import dump, read


XTX="ArcFormats|GameRes.Formats.Cri.XtxFormat"
PNG="GameRes|GameRes.PngFormat"


def sha(data):
    return sha256(data).hexdigest()


def tiled_coordinates(index, pitch, unit):
    power={2:1,4:2,16:4}[unit]
    offset=index*unit
    tiled=(offset&63)+((offset>>2)&0x1c0)+((offset>>3)&0x1ffffe00)
    rows,columns=divmod(tiled>>(power+7),(pitch+31)//32)
    small_x=(((tiled>>1)^((tiled^(tiled>>1))&15))&((unit<<3)-1))>>power
    small_y=((tiled>>4)&1)+(((((tiled&((unit<<6)-1)&-32)+
            ((((offset&63)+((offset>>2)&192))&15)<<1)))>>(power+3))&-2)
    x_cluster=(((offset>>6)&255)+((tiled>>(power+5))&254))&3
    y_cluster=((offset>>10)&2)+((tiled>>(power+6))&1)
    return 32*columns+8*x_cluster+small_x,32*rows+8*y_cluster+small_y


def texture(mode,width,height,prelude=0):
    stride=rows=64 if mode!=2 else 128
    header=reserve(32,{0:b"xtx\0",4:bytes([mode]),8:struct.pack(">iiiiii",stride,rows,width,height,3,-2)})
    if prelude:
        header=pack(prelude)+bytes(prelude-4)+header
    payload=bytearray()
    picture=Image.new("RGBA",(width,height))
    block_width,block_height=(stride,rows) if mode!=2 else (stride//4,rows//4)
    unit={0:4,1:2,2:16}[mode]
    coverage=set()
    for i in range(block_width*block_height):
        x,y=tiled_coordinates(i,block_width,unit)
        if mode==0:
            color=((x*9+y*3+17)&255,(x*21+y*7+31)&255,(x*4+y*17+5)&255,(x*11+y+32)&255)
            r,g,b,a=color
            payload+=bytes((a,r,g,b))
            if x<width and y<height:
                assert (x,y) not in coverage
                coverage.add((x,y))
                picture.putpixel((x,y),color)
        elif mode==1:
            r5=(x+2*y+5)&31
            g6=(x*3+y+14)&63
            b5=(x*5+y*3+22)&31
            payload+=struct.pack(">H",(r5<<11)|(g6<<5)|b5)
            if x<width and y<height:
                assert (x,y) not in coverage
                coverage.add((x,y))
                color=((r5<<3)|(r5>>2),(g6<<2)|(g6>>4),(b5<<3)|(b5>>2),255)
                picture.putpixel((x,y),color)
        else:
            c0,c1=((255,0,0),(0,255,255)) if (x+y)%2==0 else ((0,0,255),(0,255,0))
            def color_word(rgb):
                r,g,b=rgb
                return ((r>>3)<<11)|((g>>2)<<5)|(b>>3)
            a0,a1=220,80
            ab=[a0,a1]+[((7-n)*a0+n*a1)//7 for n in range(1,7)]
            aa=sum(((n+x+3*y)%8)<<(3*n) for n in range(16))
            cc=sum((n%2)<<(2*n) for n in range(16))
            block=bytes((a0,a1))+aa.to_bytes(6,"little")+struct.pack("<HHI",color_word(c0),color_word(c1),cc)
            payload+=b"".join(block[j:j+2][::-1] for j in range(0,16,2))
            for n in range(16):
                px,py=4*x+n%4,4*y+n//4
                if px<width and py<height:
                    assert (px,py) not in coverage
                    coverage.add((px,py))
                    picture.putpixel((px,py),((c0,c1)[n%2]+(ab[(n+x+3*y)%8],)))
    assert len(coverage)==width*height,(mode,width,height,len(coverage))
    return header+payload,picture


def randomized_bzip(data):
    intervals=(619,720,127,481,931)
    scrambled=bytearray(data)
    remaining=index=0
    for n in range(len(scrambled)):
        if not remaining:
            remaining=intervals[index]
            index+=1
        remaining-=1
        if remaining==1:
            scrambled[n]^=1
    # The generated input has no runs to expand before the rotation step.
    assert all(len(set(scrambled[i:i+4]))>1 for i in range(len(scrambled)-3))
    packed=bz2.compress(scrambled,compresslevel=1)
    bits="".join(f"{v:08b}" for v in packed)
    footer=bits.rindex(f"{0x177245385090:048b}")+48
    crc=0xffffffff
    for byte in data:
        crc^=byte<<24
        for _ in range(8):
            crc=((crc<<1)^(0x04c11db7 if crc>>31 else 0))&0xffffffff
    checksum=f"{crc^0xffffffff:032b}"
    bits=bits[:80]+checksum+"1"+bits[113:footer]+checksum+bits[footer+32:]
    result=int(bits,2).to_bytes(len(packed),"big")
    assert bz2.decompress(result)==data
    return result


def new_picture_cases(root, alternatives):
    rows=[]
    for i,(data,canonical,note,mode) in enumerate(alternatives):
        key=f"xtx_{i:02d}"
        folder=Path("文件夹")/key
        picture=folder/"texture.xtx"
        expect=Path("像素基准")/(key+".png")
        for p,b in [(picture,data),(expect,blob(canonical))]:
            target=root/p
            target.parent.mkdir(parents=True,exist_ok=True)
            target.write_bytes(b)
        rows.append(dict(id=key,tag="XTX",owner=XTX,source=picture.as_posix(),selected=folder.as_posix(),
                         canonical=expect.as_posix(),canonicalOwner=PNG,sample="构造文件",variant=note,
                         sourceSha256=sha(data),expectedPixels=sha(canonical.tobytes()),width=canonical.width,
                         height=canonical.height,referenceMode="source-layout" if mode==1 else "original",entries=1))
    (root/"混合封包").mkdir(parents=True,exist_ok=True)
    with zipfile.ZipFile(root/"混合封包"/"textures.zip","w",zipfile.ZIP_DEFLATED) as z:
        for row in rows:
            z.write(root/row["source"],row["id"]+"/texture.xtx")
    (root/"反例").mkdir(parents=True,exist_ok=True)
    (root/"反例"/"invalid.xtx").write_bytes(alternatives[0][0][:50])
    dump(root/"图片样本.json",rows)


def create(archives,images):
    presets=[
        (*texture(0,23,18),"纹理色彩、透明度与可见区域裁切",0),
        (*texture(0,38,47,144),"偏移后出现的纹理头与跨瓦片像素",0),
        (*texture(1,23,17),"RGB565，解析原版仅登记的读取分支",1),
        (*texture(2,128,8),"DXT5 索引及透明度",2),
    ]
    new_picture_cases(images,presets)
    cases=[]
    owners=read(archives.parent/"封包第二十三批类型.json")
    def archive(tag,ext,wire,rows,variant):
        key=f"compression_{len(cases)+1:02d}"
        source=f"{key}/bundle{ext}"
        dest=archives/"构造输入"/source
        dest.parent.mkdir(parents=True,exist_ok=True)
        dest.write_bytes(wire)
        cases.append(dict(id=key,tag=tag,owner=owners[tag],source=source,sourceSha256=sha(wire),
                          sample="构造文件",variant=variant,rows=rows))
    def asset(name,data,category):
        return dict(name=name,sha256=sha(data).upper(),category=category)

    src=Image.new("RGBA",(4,3),(170,95,23,218))
    image=blob(src)
    normal=b"line=old game\r\n"
    multi=random.Random(8823).randbytes(218000)
    control=bytes((i*31+i//7)%251 for i in range(2100))
    variants=[
        [
            ("readme.txt",normal,1,normal,"脚本与配置"),
            ("picture.png",image,2,zlib.compress(image),"其他图像"),
            ("picture2.png",image,3,bz2.compress(image),"其他图像"),
        ],
        [
            ("multiple.bin",multi,3,bz2.compress(multi,compresslevel=1),"其他资源"),
            ("randomized.bin",control,3,randomized_bzip(control),"其他资源"),
            ("repeats.txt",b"K"*12526,3,bz2.compress(b"K"*12526),"脚本与配置"),
        ]
    ]
    for n,items in enumerate(variants):
        payload=bytearray()
        refs=[]
        for name,raw,codec,stored,category in items:
            name_bytes=name.encode("cp932")
            side=b"\1\2\3" if codec==3 else b""
            body=bytes([codec+10])+bytes((v+10)&255 for v in stored)
            payload+=(pack(len(body),len(raw))+half(len(name_bytes))+name_bytes+
                bytes(4)+half(len(side))+side+body)
            refs.append(asset(name,raw,category))
        archive("NCL/URAN",".ncl",payload+(bytes(4) if n==0 else b""),refs,
                "存储、zlib、BZip2 连续条目" if n==0 else "BZip2 多块、随机化块和长重复序列")

    wire=bytearray(b"Q")
    target=bytearray(b"Q")
    def copy(command,distance,count):
        wire.extend(command)
        for _ in range(count):
            target.append(target[-distance])
    def literal(command,data):
        wire.extend(command+data)
        target.extend(data)
    copy(b"\x80\0",1,3)
    literal(b"\x40\0",bytes((65+i%26 for i in range(65))))
    copy(b"\xa0\xb5\0",1,200)
    copy(b"\xc0\0",257,3)
    copy(b"\x90\0\0",257,3)
    copy(b"\xa8\5\0\0",257,24)
    copy(b"\xb0\0\0\0",1,2067)
    copy(b"\xb8\0\1\0\0",257,2068)
    literal(b"\x60\0\0\0",b"V"*65)
    literal(b"\3",b"tail")
    restored=reserve(16,{0:b"MvDc",8:pack(len(target))})+wire
    index=fixed_name("frame.png",12)+pack(48+len(image))+fixed_name("content.txt",12)+pack(48+len(image)+len(restored))
    archive("PBX",".pbx",b"Pandora.box\0"+pack(48)+index+image+restored,
        [asset("frame.png",image,"其他图像"),asset("content.txt",target,"脚本与配置")],
        "普通条目、三组游程及近远距回引")

    def xtx_directory(members):
        pos=16*len(members)
        index=bytearray()
        for b in members:
            index+=pack(pos,len(b),0,0)
            pos+=len(b)
        return bytes(index)+b"".join(members)
    subset=[presets[0],presets[3]]
    flat=xtx_directory([spec[0] for spec in subset])
    nested=xtx_directory([subset[0][0],xtx_directory([subset[1][0]])])
    for depth,body in enumerate([flat,nested]):
        rows=[]
        for n,(data,canonical,_,_) in enumerate(subset):
            label=("0000/" if depth==1 and n==1 else "")+f"bundle#{n:04d}.xtx"
            row=asset(label,data,"其他图像")
            row.update(expectedPixels=sha(canonical.tobytes()),previewOwner=XTX,
                       expectedRefPixels=sha(canonical.tobytes("raw","BGRA")))
            rows.append(row)
        archive("SPC/CRI",".spc",pack(len(body))+lzss(body),rows,
            "平面目录与 ARGB、DXT5 纹理" if depth==0 else "递归目录分组，内嵌纹理逐像素核对")
    dump(archives/"构造样本期望.json",cases)


def source_pixel_references(root):
    rows=read(root/"图片样本.json")
    path=root/"原版像素对照.json"
    results=read(path)
    for plan,row in zip(rows,results,strict=True):
        if plan["referenceMode"]!="source-layout":
            continue
        assert row.get("error") and ("not implemented" in row["error"].lower() or
            "尚未实现" in row["error"]),row
        note=row["error"]
        with Image.open(root/plan["canonical"]) as im:
            value=dict(w=im.width,h=im.height,bgra=sha(im.tobytes("raw","BGRA")))
        row.update(owner=plan["owner"],decoded=value,expected=value,referenceMode="source-layout",
            originalError=note)
        del row["error"]
    dump(path,results)


if __name__=="__main__":
    op,root=sys.argv[1],Path(sys.argv[2])
    if op=="create":
        create(root,Path(sys.argv[3]))
    elif op=="pixel-reference":
        source_pixel_references(root)
    elif op=="verify-archives":
        raise SystemExit(verify_archives(root,Path(sys.argv[3]),sys.argv[4:]))
    elif op=="verify-pictures":
        verify_pictures(root,Path(sys.argv[3]),sys.argv[4:])
