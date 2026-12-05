"""Exercise indexed and split archives, including the archive-to-image path."""
from pathlib import Path
from io import BytesIO
import hashlib
import struct
import sys
import zipfile

from PIL import Image

from classic_raster_folder_ports import msb
from legacy_archive_folder_ports import reserve,verify
from legacy_audio_folder_ports import half,pack
from verify_audio_folder_ports import dump,read,run,lines
from picture_folder_ports import verify as verify_images


def hash_of(data):
    return hashlib.sha256(data).hexdigest()


def lsb_literals(data):
    groups=(data[i:i+8] for i in range(0,len(data),8))
    return b"".join(bytes(((1<<len(group))-1,))+group for group in groups)


def bmr(data,step=0,size=0):
    rotations=sorted(data[i:]+data[:i] for i in range(len(data)))
    first=rotations.index(data)
    table=list(range(256))
    indices=[]
    for x in (s[-1] for s in rotations):
        p=table.index(x)
        indices.append(p)
        table.insert(0,table.pop(p))
    code={}
    def huff(numbers,branch):
        if len(numbers)==1:
            code[numbers[0]]=branch
            return "0"+f"{numbers[0]:08b}"
        mid=len(numbers)//2
        return "1"+huff(numbers[:mid],branch+"0")+huff(numbers[mid:],branch+"1")
    tree=huff(sorted(set(indices)),"")
    bits=tree+"".join(code[n] for n in indices)
    return b"BMR"+bytes((step,))+pack(size,first,len(data),0)+msb(bits)


def make_frame(shape,offset,mode):
    w,h=shape
    if mode==24:
        image=Image.new("RGB",shape,(255,255,255))
        out=[]
        for y in range(h):
            row=[(59+y*25,(77+i*37)&255,(43+i*53)&255) for i in range(w-2)]
            for i,px in enumerate(row,1):image.putpixel((i,y),px)
            out.append(bytes((1,w-2))+bytes(x for r,g,b in row for x in (b,g,r))+b"\x01")
    else:
        image=Image.new("RGBA",shape,(0,0,0,0))
        out=[]
        for y in range(h):
            image.putpixel((1,y),(251,17+y,34,255));image.putpixel((2,y),(22,64,95,103+3*y))
            out.append(b"\x01\x81"+bytes((34,17+y,251))+b"\xf1"+bytes((95,64,22,103+3*y))+b"\x00"+half(w-3))
    cursor=offset+16+4*h
    rows=[]
    for item in out:
        rows.append(cursor);cursor+=len(item)
    return pack(w,h,3,4,*rows)+b"".join(out),image


def make_c25_images(root,owner):
    folder=Path("独立图片")/"C25_01"
    source=folder/"picture.c25"
    (root/folder).mkdir(exist_ok=True,parents=True)
    (root/"预期像素").mkdir(exist_ok=True)
    data,im=make_frame((8,4),12,25)
    wire=b"C25\0"+pack(1,12)+data
    (root/source).write_bytes(wire)
    canon=Path("预期像素")/"C25.png"
    im.save(root/canon)
    dump(root/"图片样本.json",[dict(id="C25_01",tag="C25",owner=owner,source=source.as_posix(),selected=folder.as_posix(),
       variant="24 位实色、32 位透明和两种空白编码",sample="构造文件",sourceSha256=hash_of(wire),
       canonical=canon.as_posix(),canonicalOwner="GameRes|GameRes.PngFormat",width=im.width,height=im.height,
       expectedPixels=hash_of(im.convert("RGBA").tobytes()),entries=1)])
    z=root/"混合封包";z.mkdir(exist_ok=True)
    with zipfile.ZipFile(z/"picture.zip","w",zipfile.ZIP_DEFLATED) as archive:
        archive.writestr("C25_01/picture.c25",wire)
    bad=root/"反例";bad.mkdir(exist_ok=True);(bad/"invalid.c25").write_bytes(b"C25\0"+pack(1,12)+bytes(32))


def create(root):
    owners={row["key"]:row["owner"] for row in read(root.parent/"封包第十三批类型.json")}
    wave=next((root.parent/"音频批次"/"已知载荷").glob("WAZ_*.wav")).read_bytes()
    png=next((root.parent/"图像批次"/"已知图像").glob("KGP_*.png")).read_bytes()
    text=b"picture=chapter/bg_1.png\r\nvoice=vo_1.wav\r\n"
    rgb=Image.new("RGB",(11,7));rgb.putdata([((i*3+17)&255,(i*7+30)&255,(i*13+61)&255) for i in range(77)])
    f=BytesIO();rgb.save(f,format="BMP");bmp=f.getvalue()
    voice=("vo_1.wav",wave,"语音")
    pic=("chapter/bg_1.png",png,"其他图像")
    script=("chapter/event.txt",text,"脚本与配置")
    base=[voice,pic]
    cases=[]
    def record(name,data,category):
        return dict(name=name,sha256=hash_of(data).upper(),category=category)
    def frame_row(name,data,im):
        return dict(name=name,category="其他图像",referenceSha256=hash_of(data).upper(),
                    expectedRefPixels=hash_of(im.convert("RGBA").tobytes("raw","BGRA")),
                    expectedPixels=hash_of(im.convert("RGBA").tobytes()),previewOwner="GameRes|GameRes.PngFormat")
    def emit(tag,ext,data,rows,variant,name="bundle",parts=()):
        key=f"compound{len(cases)+1:02d}"
        dest=root/"构造输入"/key/(name+ext)
        dest.parent.mkdir(parents=True,exist_ok=True)
        dest.write_bytes(data)
        for n,b in parts:(dest.parent/n).write_bytes(b)
        c=dict(id=key,tag=tag,owner=owners[tag],source=f"{key}/{dest.name}",sample="构造文件",sourceSha256=hash_of(data),
               rows=[r if isinstance(r,dict) else record(*r) for r in rows],variant=variant)
        if tag=="PACK/FACTOR":c["referenceMode"]="original-reflection"
        if parts:c["companionFiles"]=[dict(name=n,sha256=hash_of(b)) for n,b in parts]
        cases.append(c)
        return dest

    more=("chapter/readme.txt",text+b"\r\npayload=PK\x03\x04\r\n","脚本与配置")
    memory=BytesIO()
    with zipfile.ZipFile(memory,"w") as z:
        for i,(n,b,_) in enumerate(base+[more]):
            z.writestr(n,b,compress_type=zipfile.ZIP_STORED if i!=1 else zipfile.ZIP_DEFLATED)
        z.comment=b"archive fixture"
    wrapped=bytearray(memory.getvalue())
    with zipfile.ZipFile(memory,"r") as z:
        position=z.start_dir
        for entry in z.infolist():
            wrapped[entry.header_offset:entry.header_offset+2]=b"AR"
            assert wrapped[position:position+4]==b"PK\x01\x02"
            a,b,c=struct.unpack_from("<HHH",wrapped,position+28)
            wrapped[position:position+2]=b"AR";position+=46+a+b+c
        assert wrapped[position:position+4]==b"PK\x05\x06"
        wrapped[position:position+2]=b"AR"
    emit("ARC/AR",".arc",wrapped,base+[more],"分辨目录签名与载荷内 ZIP 字样，存储与 Deflate")

    def ari_field(name,len_data,mode):
        raw=name.encode("cp932")
        return pack(len(raw))+bytes(c^255 for c in raw)+half(mode)+pack(len_data)
    image_bits=msb("".join("1"+f"{c:08b}" for c in png))
    for external in (False,True):
        filename="chapter/bg_1.png"
        header=ari_field(filename,len(image_bits),1)
        h1=ari_field(voice[0],len(wave),2)
        h2=ari_field(filename.replace("bg_1","bg_2"),len(image_bits),1) if external else header
        archive=b"WFL1"+h1+wave+h2+pack(len(png))+image_bits
        emit("ARC/ARI",".arc",archive,base,"独立 .ari 名称覆盖和压缩" if external else "内嵌目录和压缩",
             parts=[("bundle.ari",h1+header)] if external else [])

    names=b"vo_1.wav\0bg_1.bmp\0"
    lin=b"".join(b"\xff"+bmp[i:i+8] for i in range(0,len(bmp),8))
    wire=pack(len(bmp))+lin
    start=12+len(names)+16
    legacy=b"LINK"+pack(2,len(names))+names+pack(start,len(wave),start+len(wave),len(wire))+wave+wire
    emit("ARC/LINK",".arc",legacy,[voice,("bg_1.bmp",bmp,"其他图像")],"旧目录和未标志 LIN 图像载荷")

    for ver in (3,4,5,6):
        if ver==3:head=b"LINK3"+bytes(3)
        elif ver<6:head=b"LINK"+str(ver).encode()+bytes(5)
        else:head=b"LINK6"+bytes(2)+b"\x03"+b"abc"
        n="chapter/物語.txt" if ver==6 else script[0]
        output=b"A"*160+b"\nXYZ\n" if ver==5 else text
        compressed=bmr(b"AA\x80\x1e\nXYZ\n",1,len(output)) if ver==5 else bmr(output)
        def item(name,data,flags):
            code=name.encode("utf-16le" if ver==6 else "cp932")
            name_info=half(len(code)) if ver==6 else bytes((len(code),0,0))
            return pack(13+len(name_info)+len(code)+len(data))+half(flags)+bytes(7)+name_info+code+data
        archive=head+item(voice[0],wave,0)+item(n,compressed,1)+pack(0)
        emit("ARC/LINK",".arc",archive,[voice,(n,output,"脚本与配置")],
             f"LINK{ver} 顺序目录和 BMR"+(" 含长游程" if ver==5 else ""))

    runs=[b"\x10\x10\x8d\x14",b"\xea\x13\x31\x11"]
    images=[Image.frombytes("L",(9,4),bytes(v for i in range(0,len(r),2) for v in [r[i]]*r[i+1])) for r in runs]
    emit("GAF/ORIGIN","",pack(9,4,2)+b"".join(runs),
         [frame_row(f"gaf#{i:04d}",r,im) for i,(r,im) in enumerate(zip(runs,images))],"无扩展名的两个顺序灰度帧",name="gaf")

    for mode in (24,25):
        f0,im0=make_frame((6,4),20,mode)
        f1,im1=make_frame((8,5),20+len(f0),mode)
        name=f"C{mode}"
        head=name.encode()+b"\0"+pack(3,20+len(f0),0,20)
        emit(name+"/FRAMES",f".{name.lower()}",head+f0+f1,
             [frame_row("bundle@0002",f0,im0),frame_row("bundle@0000",f1,im1)],
             "空索引、目录顺序与实际存储顺序不同的多帧文件")

    for ext,n,payload,category in ((".bmp","pack2",bmp,"其他图像"),(".res","pack3",text,"脚本与配置")):
        raw=bytes(x^128 for x in payload) if ext==".res" else payload
        part=pack(len(raw))+raw
        emit("PACK/FACTOR",ext,part*2,[(f"{n}#{i:04d}{ext}",payload,category) for i in range(2)],
             "连续长度块"+("与脚本掩码" if ext==".res" else ""),name=n)

    for mode in (0,1):
        stored=[wave,png] if mode==0 else [lsb_literals(raw) for _,raw,_ in base]
        start=16+76*2
        header=b"PACK"+pack(2,mode,0)
        for (n,raw,_),wire in zip(base,stored):
            enc=n.encode("ascii").ljust(64,b"\0")
            header+=enc+pack(len(raw),len(wire),start)
            start+=len(wire)
        emit("PAK/NEKOPUNCH",".pak",header+b"".join(stored),base,"LZSS" if mode else "无压缩固定目录")

    for multipart in (False,True):
        all_rows=[voice,script,pic]
        names=[pack(len(n))+bytes(c^255 for c in n.encode("ascii")) for n,_,_ in all_rows]
        index_size=32+40*len(names)+sum(map(len,names))
        n_at=32+40*len(names);pos=index_size
        table=b""
        for rec,name in zip(all_rows,names):
            table+=reserve(40,{8:pack(n_at),16:struct.pack("<Q",pos),24:pack(len(rec[1]))})
            n_at+=len(name);pos+=len(rec[1])
        archive=reserve(32,{0:b"EPK ",4:pack(index_size),24:pack(len(names))})+table+b"".join(names)+wave+text+png
        if multipart:
            start=index_size+len(wave)+9
            mid=start+len(text)-9
            emit("EPK",".epk",archive[:start],all_rows,"首包、跨界脚本、后续分卷图像",
                 parts=[("bundle.e01",archive[start:mid]),("bundle.e02",archive[mid:])])
            bad=root/"负例缺分卷"
            bad.mkdir(exist_ok=True);(bad/"bundle.epk").write_bytes(archive[:start])
            (bad/"bundle.e02").write_bytes(archive[mid:])
        else:emit("EPK",".epk",archive,all_rows,"完整的单文件布局")

    assert {c["tag"] for c in cases}==set(owners)
    dump(root/"构造样本期望.json",cases)
    make_c25_images(root.parent/"图像第九批",read(root.parent/"图像第九批类型.json")["C25"])


if __name__=="__main__":
    command,root=sys.argv[1],Path(sys.argv[2])
    if command=="create":create(root)
    elif command=="verify-pictures":verify_images(root,Path(sys.argv[3]),sys.argv[4:])
    elif command=="verify-missing":
        out=Path(sys.argv[3]);out.mkdir(exist_ok=True,parents=True)
        run(*sys.argv[4:],"--extract",root/"负例缺分卷","--output",out,"--rules-only","--no-compose")
        report=read(out/"运行结果.json")
        rows=lines(out/"assets.jsonl")
        assert len(rows)==1 and rows[0]["originalName"]=="vo_1.wav" and report["unexportedEntries"]==2,report
        print("EPK missing volume: 1 retained, 2 reported")
    else:raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],command=="recheck"))
