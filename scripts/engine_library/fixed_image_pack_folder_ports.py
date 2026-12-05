"""Check selected-folder extraction of fixed image packs and standalone raster variants."""
from heapq import heappop, heappush
from pathlib import Path
import struct
import sys
import zipfile

from PIL import Image

from classic_raster_folder_ports import msb
from compressed_archive_folder_ports import PNG, sha
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import reserve, verify as verify_archives
from legacy_audio_folder_ports import half, pack
from legacy_pack_folder_ports import lzss
from legacy_record_archive_folder_ports import fixed_name
from legacy_resource_pack_folder_ports import fixture_wave
from picture_folder_ports import verify as verify_pictures
from verify_audio_folder_ports import dump, read


class FosterStream:
    def __init__(self):
        self.data=bytearray()
        self.bits_left=0
        self.bit_offset=0
        self.flags=0

    def control(self,value):
        for bit in value:
            if not self.bits_left:
                self.bit_offset=len(self.data)
                self.data+=bytes(4)
                self.bits_left=32
                self.flags=0
            self.bits_left-=1
            self.flags|=int(bit)<<self.bits_left
            struct.pack_into("<I",self.data,self.bit_offset,self.flags)

    def literal(self,data):
        for v in data:
            self.control("1")
            self.data.append(v)

    def emit(self,value):
        self.data.append(value)


def fa2_all_forms():
    encoded=FosterStream()
    decoded=bytearray()
    def short(n,wide=False):
        encoded.control("011" if wide else "010")
        if wide:
            encoded.emit((n-256)>>3)
            encoded.control(f"{(n-256)&7:03b}")
        else:
            encoded.emit(n)
        for _ in range(2):decoded.append(decoded[-n-1])
    def copy(n,width,mode,step=0):
        if width==0:
            encoded.control("001")
            width=1
            offset=n
        else:
            encoded.control("000"+("0"*(width-1))+("1" if width<4 else ""))
            offset=n-(256<<width)
        encoded.emit(offset>>width)
        encoded.control(f"{offset&((1<<width)-1):0{width}b}")
        encoded.control("0"*mode+("1" if mode<5 else ""))
        base,count_bits=((3,0),(4,0),(5,1),(7,2),(11,4),(27,8))[mode]
        if mode==5:encoded.emit(step)
        elif count_bits:encoded.control(f"{step:0{count_bits}b}")
        for _ in range(base+step):decoded.append(decoded[-n-1])
    fixed=b"color row!\r\n"
    encoded.literal(fixed);decoded+=fixed
    short(2)
    for n in range(15):copy(4,0,5,254)
    short(511,True)
    for width,offset in [(1,647),(2,1103),(3,2309),(4,4105)]:
        copy(offset,width,width-1,1 if width>=3 else 0)
    copy(1,0,4,8)
    return encoded.data,bytes(decoded)


def xuse_bitmap(w,h,masked):
    colors=[((17+31*i)&255,(45+15*i)&255,(50+5*i)&255,255) for i in range(256)]
    visible=bytes((i//17+i//w*7)&255 for i in range(w*h))
    stored=b"".join(visible[y*w:(y+1)*w] for y in reversed(range(h)))
    palette=b"".join(bytes((b,g,r,0)) for r,g,b,_ in colors)
    image=Image.new("RGBA",(w,h))
    if not masked:
        image.putdata([colors[i] for i in visible])
        return stored+palette,image
    stride=(w//8+1)&~1
    mask=bytearray(stride*h)
    pixels=[]
    for y in range(h):
        for x in range(w):
            opaque=((x+y)%7)>1
            if not opaque:mask[(h-y-1)*stride+x//8]|=128>>(x&7)
            pixels.append(colors[visible[y*w+x]][:3]+(255 if opaque else 0,))
    image.putdata(pixels)
    return stored+mask+palette,image


def bgr555_frame(width,height):
    def pixel(x,y):
        return (x//9+3*y)%32,(x//5+y)%32,(x//7+4*y)%32
    def scale(v):
        return v*8+(v>>2)
    raw=bytearray()
    image=Image.new("RGBA",(width,height))
    image.putdata([tuple(scale(v) for v in pixel(x,y))+(255,) for y in range(height) for x in range(width)])
    for y in reversed(range(height)):
        for x in range(width):
            r,g,b=pixel(x,y)
            raw+=half((r<<10)|(g<<5)|b)
    return raw,image


def prt(version,bits,has_alpha):
    w,h=7,5
    pixels=[]
    rows=[]
    unit=bits//8
    def palette(i):
        return (i*21&255,(i*7+13)&255,(i*9+65)&255)
    for y in range(h):
        row=bytearray()
        for x in range(w):
            code=(x*19+y*23)&255
            color=palette(code)
            a=((x*53+y*11)&255) if has_alpha else 255
            pixels.append(color+(a,))
            if bits==8:row.append(code)
            else:
                row+=bytes(reversed(color))
                if bits==32:row.append(83)
        rows.append(bytes(row)+bytes((-len(row))%4))
    head=28 if version==102 else 20
    shades=b"".join(bytes(tuple(reversed(palette(i)))+(0,)) for i in range(256)) if bits==8 else b""
    header=reserve(head,{0:b"PRT\0",4:half(version,bits,head if shades else 0,head+len(shades),w,h),
                        16:pack(int(has_alpha)),**({20:struct.pack("<ii",-8,9)} if version==102 else {})})
    image=Image.new("RGBA",(w,h))
    image.putdata(pixels)
    alpha=bytes(p[3] for p in pixels) if has_alpha else b""
    return header+shades+b"".join(reversed(rows))+alpha,image


def ark_cmp(has_alpha):
    w,h=9,5
    pixels=[((3*x+y+4)&31,(2*y+7)&31,((x+y)*7)&31)
            for y in range(h) for x in range(w)]
    def scale(v):return (v<<3)|(v>>2)
    image=Image.new("RGBA",(w,h))
    image.putdata([tuple(scale(v) for v in rgb)+(255,) for rgb in pixels])
    stored=[item for y in reversed(range(h)) for item in pixels[y*w:(y+1)*w]]
    planes=[v[c] for c in (2,1,0) for v in stored]
    delta=[(a-b)&31 for a,b in zip(planes,[0]+planes[:-1])]
    freq=[3+delta.count(i) for i in range(32)]
    pool=[]
    for serial in range(255):
        heappush(pool,(freq[serial] if serial<32 else 0,-serial,serial))
    for serial in range(255,509):
        a,_,left=heappop(pool)
        b,_,right=heappop(pool)
        heappush(pool,(a+b,-serial,(left,right)))
    codes={}
    def build(node,value=0,width=0):
        if isinstance(node,int):codes[node]=(value,width)
        else:
            build(node[0],(value<<1)|1,width+1)
            build(node[1],value<<1,width+1)
    build(pool[0][2])
    body=msb("".join(f"{value:0{width}b}" for value,width in (codes[i] for i in delta)))
    return half(w,h)+bytes([int(has_alpha)])+(half(w,h) if has_alpha else b"")+pack(*freq,len(body))+body,image


def abm(mode):
    w,h=4,3
    image=Image.new("RGBA",(w,h))
    table=b""
    if mode in (8,-8):
        colors=[((i*11+33)&255,(i*17+91)&255,(i*21+27)&255) for i in range(256)]
        table=b"".join(bytes(tuple(reversed(c))+(0,)) for c in colors)
        indices=bytes((i*7+6)&255 for i in range(w*h))
        alpha=bytes((i*11+52)&255 for i in range(w*h))
        if mode==8:
            body=indices;alpha=b"\xff"*(w*h)
        else:
            body=b"\0\x03"+b"".join(bytes((a,idx)) for a,idx in zip(alpha[3:7],indices[3:7]))+b"\xff\x05"+indices[7:]
            indices=bytes(3)+indices[3:]
            alpha=bytes(3)+alpha[3:7]+b"\xff"*5
        image.putdata([colors[idx]+(a,) for idx,a in zip(indices,alpha)])
    elif mode==32:
        colors=[(9+i*9,121+i*9,33+i*9,255) for i in range(w*h)]
        body=b"\0\x03"+b"\x03\x31\x44\x35\x95\x36"+bytes((255,3*(w*h-2)))+b"".join(bytes(tuple(reversed(c[:3]))) for c in colors[2:])
        image.putdata([(0,0,0,0),(0x36,0x35,0x31,0x95)]+colors[2:])
    else:
        colors=[(11+i*9,122+i*9,34+i*9,255) for i in range(w*h)]
        raw=b"".join(bytes(tuple(reversed(i[:3]))) for i in colors)
        if mode==24:
            body=b"\0\x03\x40"+raw[3:4]+b"\xff"+bytes([len(raw)-4])+raw[4:]
            colors[0]=(0,0,0,255)
        else:body=raw
        image.putdata(colors)
    offset=54+len(table) if table else 70
    header=reserve(54,{0:b"BM",2:pack(2000),10:pack(offset),18:pack(w,h),28:struct.pack("<h",mode)})
    if mode==1:
        header+=reserve(16,{4:half(1),12:pack(offset)})
    elif not table:header+=bytes(16)
    return header+table+body,image


def create(root,images):
    arch=read(root.parent/"封包第二十六批类型.json")
    pics=read(images.parent/"图像第十七批类型.json")
    pictures=[]
    packs=[]
    blue=Image.new("RGBA",(6,4))
    blue.putdata([(i*9+7,255-i*6,24+i*5,33+i*8) for i in range(24)])
    plain_png=blob(blue)
    wav=fixture_wave(16,1,16000)[2]

    def add_picture(tag,ext,wire,image,note):
        key=f"raster_{len(pictures):02d}"
        folder=Path("文件夹")/key
        file=folder/("picture"+ext)
        canonical=Path("预期图像")/(key+".png")
        for name,data in [(file,wire),(canonical,blob(image))]:
            output=images/name
            output.parent.mkdir(parents=True,exist_ok=True)
            output.write_bytes(data)
        pictures.append(dict(id=key,owner=pics[tag],tag=tag,sample="构造文件",source=file.as_posix(),
                             sourceSha256=sha(wire),selected=folder.as_posix(),canonical=canonical.as_posix(),
                             canonicalOwner=PNG,expectedPixels=sha(image.tobytes()),width=image.width,
                             height=image.height,entries=1,variant=note))

    for version,mode,alpha in ((101,8,False),(102,8,True),(101,24,False),(102,24,True),(101,32,False),(102,32,True)):
        data,img=prt(version,mode,alpha)
        add_picture("PRT",".prt" if version==101 else ".cps",data,img,
                    f"PRT{version} 的 {mode} 位图像"+("和 Alpha" if alpha else ""))
    for mask in (False,True):
        data,img=ark_cmp(mask)
        add_picture("CMP/ARK",".cmp",data,img,"差分 Huffman 和 BGR555"+(" 含附加尺寸字段" if mask else ""))
    for mode in (1,8,-8,24,32):
        data,img=abm(mode)
        add_picture("ABM",".abm",data,img,f"LiLiM ABM {mode} 型的颜色与透明度")
    (images/"混合封包").mkdir(parents=True,exist_ok=True)
    with zipfile.ZipFile(images/"混合封包"/"images.zip","w",zipfile.ZIP_DEFLATED) as z:
        for row in pictures:
            source=images/row["source"]
            z.write(source,row["id"]+"/"+source.name)
    (images/"反例").mkdir(exist_ok=True)
    (images/"反例"/"wrong.prt").write_bytes(prt(102,32,True)[0][:-5])
    dump(images/"图片样本.json",pictures)

    def archive(tag,leaf,data,rows,note,companions=()):
        key=f"classic_{len(packs):02d}"
        source=f"{key}/{leaf}"
        file=root/"构造输入"/source
        file.parent.mkdir(parents=True,exist_ok=True)
        file.write_bytes(data)
        entry=dict(id=key,tag=tag,owner=arch[tag],source=source,sourceSha256=sha(data),sample="构造文件",
                   variant=note,rows=rows)
        if companions:
            entry["companionFiles"]=[dict(name=n,sha256=sha(b)) for n,b in companions]
            for n,b in companions:(file.parent/n).write_bytes(b)
        packs.append(entry)

    def payload(name,data,category):
        return dict(name=name,sha256=sha(data).upper(),category=category)

    def picture_row(name,raw,picture,category="其他图像"):
        return dict(name=name,referenceSha256=sha(raw).upper(),
                    expectedRefPixels=sha(picture.tobytes("raw","BGRA")),expectedPixels=sha(picture.tobytes()),
                    previewOwner=PNG,category=category)

    packed,raw=fa2_all_forms()
    for packed_index in (False,True):
        table=bytearray()
        chunks=bytearray()
        for i,(name,data,size) in enumerate([("voice_1.wav",wav,len(wav)),("story.txt",packed,len(raw))]):
            table+=fixed_name(name,15)+bytes([i*2])+bytes(8)+pack(size,len(data))
            chunks+=data+bytes((-len(data))%16)
        if packed_index:
            codec=FosterStream()
            codec.literal(table)
            table=codec.data
        header=reserve(16,{0:b"FA2\0",4:bytes([packed_index]),8:pack(16+len(chunks),2)})
        archive("FA2","bundle.fa2",header+chunks+table,[payload("voice_1.wav",wav,"语音"),
                payload("story.txt",raw,"脚本与配置")],"带压缩目录的回引" if packed_index else "明文目录与全部长度字段")

    table=bytearray(reserve(8,{0:b"EP1\0"}))
    rows=[]
    for mode in (0,4,5,6,7):
        source=blue if mode<5 else blue.transpose(Image.Transpose.FLIP_TOP_BOTTOM)
        raw=source.tobytes("raw","BGRA")
        data=lzss(raw) if mode else raw
        name=f"layer{mode}.img"
        table+=fixed_name(name,32)+pack(*source.size,mode,len(data))+data
        rows.append(picture_row(name,data,source))
    archive("EP1","bundle.ep1",table,rows,"普通 BGRA 与四个 FF0 LZSS 标志")

    parts=[("frame.png",plain_png,"其他图像"),("voice_1.wav",wav,"语音")]
    index=bytearray(pack(len(parts)))
    body=bytearray(b"Padding")
    for name,data,_ in parts:
        index+=pack(len(body),len(data))+bytes(1)+fixed_name(name,15)
        body+=data
    archive("LB5","bundle.lb5",body,[payload(*p) for p in parts],"伴随 IDX 的普通 PNG、WAV",[("bundle.idx",index)])

    for name,masked,(w,h) in [("bg001",False,(640,480)),("sbg002",False,(640,960)),("H001",True,(280,480)),
                              ("H002W",True,(320,480))]:
        data,reference=xuse_bitmap(w,h,masked)
        category="其他图像" if masked else "背景"
        archive("H/Xuse" if masked else "BG/Xuse",name,data,
                [picture_row(name+"#0000",data,reference,category)],
                f"{w} × {h} 调色板"+("与单比特透明" if masked else ""))

    for width,height in ((200,256),(320,480),(640,480)):
        data,reference=bgr555_frame(width,height)
        archive("CHR/AIRYU","bundle.chr",data,[picture_row("00000",data,reference)],
                f"{width} × {height} 倒序 BGR555")

    width,height=blue.size
    first=blue.convert("RGB").tobytes("raw","BGR")
    new_colors=bytes((199,155,87,34,53,67))
    changed=first[:3]+new_colors+first[9:]
    second=b"\0\3\xff\x06"+new_colors+bytes([0,len(first)-9])
    def render(data):
        return Image.frombytes("RGB",(width,height),data,"raw","BGR").convert("RGBA")
    header=reserve(74,{0:b"BM",2:pack(400),18:pack(width,height),28:half(1),58:half(2),66:pack(74,74+len(first))})
    archive("ABM/FRAMES","bundle.abm",header+first+second,
            [picture_row("bundle#0000",first,render(first)),picture_row("bundle#0001",second,render(changed))],
            "第一型基图与稀疏差分帧")

    assert {a["tag"] for a in packs}==set(arch)
    assert {a["tag"] for a in pictures}==set(pics)
    dump(root/"构造样本期望.json",packs)


if __name__=="__main__":
    mode,root=sys.argv[1],Path(sys.argv[2])
    if mode=="create":
        create(root,Path(sys.argv[3]))
    elif mode=="verify-archives":
        raise SystemExit(verify_archives(root,Path(sys.argv[3]),sys.argv[4:]))
    else:
        verify_pictures(root,Path(sys.argv[3]),sys.argv[4:])
