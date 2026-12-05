"""Check layered image pixels and native frames found inside independent containers."""
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import struct
import sys
import zipfile

from PIL import Image

from additional_archive_payload_folder_ports import make_wav
from legacy_archive_folder_ports import reserve, verify as verify_archives
from legacy_audio_folder_ports import half, pack
from legacy_bitmap_folder_ports import tx04
from legacy_pack_folder_ports import lsb, lzss
from picture_folder_ports import verify as verify_pictures
from verify_audio_folder_ports import dump, read


def dig(data):
    return sha256(data).hexdigest()


def blob(im,kind="PNG"):
    output=BytesIO()
    im.save(output,kind)
    return output.getvalue()


def ivory_encode(plain,initial):
    data=bytearray(plain)
    seed=initial
    for start in range(0,len(data)-3,4):
        value=struct.unpack_from("<I",data,start)[0]^seed
        switched=0
        for shift in range(0,32,2):
            pair=(value>>shift)&3
            key=(seed>>shift)&3
            if key in (1,2):pair=((pair>>1)|((pair&1)<<1))
            switched|=pair<<shift
        struct.pack_into("<I",data,start,switched)
        seed=((seed<<1)|(seed>>31))&0xffffffff
    return data


def repeats(raw,size):
    return bytes((0x83,))+raw[:size]+bytes((len(raw)//size-3,))+raw[3*size:]


def sg(mode,channels):
    width,height=8,5
    def rgba(x,y):
        x=0 if x<3 else x
        return ((61+13*x+11*y)&255,(47+37*x+8*y)&255,(99+31*x+9*y)&255,(32+51*x+7*y)&255)
    picture=Image.new("RGBA",(width,height))
    picture.putdata([rgba(x,y) for y in range(height) for x in range(width)])
    if channels==3:picture=picture.convert("RGB")
    raw=picture.tobytes("raw","BGRA" if channels==4 else "BGR")
    if mode==0:payload=raw
    elif mode==1:
        payload=b"".join(repeats(raw[y*width*channels+j:(y+1)*width*channels:channels],1)
                         for y in range(height) for j in range(channels))
    elif mode==3:
        blocks=[repeats(raw[y*width*channels:(y+1)*width*channels],channels) for y in range(height)]
        payload=table_rows(blocks)
    else:
        palette=[(i*13&255,i*7&255,i*51&255) for i in range(256)]
        colors=b"".join(bytes((b,g,r,0)) for r,g,b in palette)
        blocks=[]
        out=[]
        for y in range(height):
            repeated=y+20
            sequence=[y*11+i*2 for i in range(width-3)]
            if channels==3:
                blocks.append(bytes((13,repeated,20,*sequence)))
                out.extend([palette[repeated]]*3+[palette[x] for x in sequence])
            else:
                base_alpha=(y+3)%16
                vals=[((1+j*3+y)%16,color) for j,color in enumerate(sequence)]
                commands=[(1,2),(3,2),(base_alpha,4),(repeated,8),(2,2),(5,10)]
                for opacity,c in vals:commands.extend(((opacity,4),(c,8)))
                blocks.append(lsb(commands))
                out.extend([(*palette[repeated],expand4(base_alpha))]*3+
                           [(*palette[c],expand4(a)) for a,c in vals])
        picture.putdata(out)
        payload=colors+table_rows(blocks)
    head=reserve(44,{0:b"fSG ",4:pack(44+len(payload)),8:b"cRGB",16:pack(36,len(payload)),24:half(mode),
                     32:struct.pack("<hhHHHH",-5,3,width,height,0,channels*8)})
    return head+payload,picture


def table_rows(blocks):
    offsets=[]
    pos=0
    for block in blocks:
        offsets.append(pos)
        pos+=len(block)
    return pack(*offsets)+b"".join(blocks)


def expand4(n):
    return 0 if n==0 else (n*16+15)


def sg_jpg():
    picture=Image.new("RGB",(16,16),(101,101,101))
    jpeg=blob(picture,"JPEG")
    seed=0x7845ca29
    head=reserve(44,{0:b"fSG ",4:pack(44+len(jpeg)),8:b"cJPG",16:pack(36,len(jpeg)),32:half(16,16),40:pack(seed)})
    return head+ivory_encode(jpeg,seed),picture


def zit(format):
    w,h=8,4
    if format==0x2084:
        im=Image.new("RGBA",(w,h))
        im.putdata([(i*31&255,i*9&255,i*17&255,i*3&255) for i in range(w*h)])
        data=im.tobytes("raw","BGRA")
        colors=0
    else:
        rgb=[(211,40,90),(0,255,0),(70,130,21),(19,46,220)]
        actual=[(*c,255) if c!=(0,255,0) else ((0,255,255,0) if format==0x1803 else (0,255,0,0)) for c in rgb]
        indices=[(n+n//7)&3 for n in range(w*h)]
        im=Image.new("RGBA",(w,h));im.putdata([actual[i] for i in indices])
        if format==0x8803:
            colors=len(rgb)
            data=b"".join(bytes((b,g,r)) for r,g,b in rgb)+bytes(indices)
        else:
            colors=0
            data=b"".join(bytes((rgb[i][2],rgb[i][1],rgb[i][0])) for i in indices)
    return reserve(16,{0:b"ZT"+half(format,colors),8:half(w,h)})+data,im


def iaf(layout,codec,variant=""):
    im=Image.new("RGB",(8,5))
    im.putdata([(i*17&255,i*29&255,i*73&255) for i in range(40)])
    data=blob(im,"BMP")
    if variant=="alpha":
        mask=Image.new("L",im.size)
        mask.putdata([(i*31+49)&255 for i in range(40)])
        data+=blob(mask,"BMP")
        im.putalpha(mask.point(lambda x:255-x))
    if variant=="planes":
        start=struct.unpack_from("<I",data,10)[0]
        data=b"C"+data[1:start]+b"".join(data[start+n::3] for n in range(3))
    if codec==0:packed=lzss(data)
    elif codec==1:packed=data
    elif variant=="byte-pairs":packed=b"".join(bytes((n,1)) for n in data)
    else:packed=b"".join(bytes((0,len(data[i:i+180])))+data[i:i+180] for i in range(0,len(data),180))
    code=len(data)|(codec<<30)
    offsets=struct.pack("<ii",-2,7)
    if layout==25:result=b"\x01"+pack(len(packed))+packed+offsets+bytes(8)+pack(code)
    elif layout==17:result=b"\x01"+pack(len(packed))+packed+offsets+pack(code)
    elif layout==16:result=pack(len(packed))+packed+offsets+pack(code)
    else:result=offsets+pack(code)+packed
    return result,im


def create_archives(root):
    owners=read(root.parent/"封包第二十一批类型.json")
    cases=[]
    def frame(name,source,image,tag):
        image=image.convert("RGBA")
        return dict(name=name,referenceSha256=dig(source).upper(),sha256=dig(source).upper(),
                    expectedRefPixels=dig(image.tobytes("raw","BGRA")),expectedPixels=dig(image.tobytes()),
                    previewOwner=tag,category="其他图像")
    def basic(name,b,k):
        return dict(name=name,sha256=dig(b).upper(),category=k)
    def emit(tag,leaf,data,items,variant):
        key=f"graphics{len(cases)+1:02d}"
        target=root/"构造输入"/key/leaf
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(data)
        cases.append(dict(id=key,tag=tag,owner=owners[tag],sample="构造文件",variant=variant,
                          source=f"{key}/{leaf}",sourceSha256=dig(data),rows=items))
    decoded=read(root.parent/"图像第十三批类型.json")
    a1,img1=sg(3,4)
    a2,img2=sg(2,4)
    wav=make_wav(1,22050)
    script=b"hero says line\r\n"
    inputs=[("art/cg_01.sg",a1,img1),("voice/voice_002.wav",wav,None),("story/config.txt",script,None)]
    for width in (4,8):
        fmt="<Q" if width==8 else "<I"
        def number(v):return struct.pack(fmt,v)
        body,data,dir_=bytearray(),bytearray(),bytearray()
        seed,seed2=0x763c39bd,0x00af8c57
        for n,raw,im in inputs:
            dir_+=number(len(data))+number(len(body))+number(len(raw))
            data+=n.encode("cp932")+b"\0";body+=raw
        def section(n,options,b):
            h=4+2*width+len(options)
            return n+number(h+len(b))+number(h)+options+b
        idx=section(b"cLST",pack(0,len(inputs),seed),ivory_encode(dir_,seed))
        names=section(b"cNAM",pack(0,seed2),ivory_encode(data,seed2))
        payload=section(b"cDAT",b"",bytes(body))
        total=4+width+len(idx)+len(names)+len(payload)
        archive=(b"fPK2" if width==8 else b"fPK ")+number(total)+idx+names+payload
        rows=[frame(*inputs[0],decoded["SG"]),basic(inputs[1][0],wav,"语音"),
              basic(inputs[2][0],script,"脚本与配置")]
        emit("PK/IVORY","bundle.pk",archive,rows,f"{width*8} 位段表、目录字序变换、SG 图像及语音")
    def object_(value):return b"cOBJ"+pack(16+len(value))+bytes(8)+value
    archive=b"fSGX"+pack(2)+object_(a1)+object_(b"INFO"+bytes(8))+object_(a2)
    emit("SG/cOBJ","bundle.sg",archive,[frame("bundle#0",a1,img1,decoded["SG"]),frame("bundle#1",a2,img2,decoded["SG"])],
         "多个对象和非图像对象的跳过")
    m1,p1=iaf(25,0);m2,p2=iaf(25,1,"alpha")
    emit("IAF/MULTI","bundle.iaf",m1+m2,
         [frame("bundle#000.IAF",m1,p1,decoded["IAF"]),frame("bundle#001.IAF",m2,p2,decoded["IAF"])],
         "独立帧边界、LZSS 和附带透明蒙版")
    m1,p1=zit(0x1803);m2,p2=zit(0x8803)
    header=reserve(84,{0:pack(84,len(m1)),48:pack(84+len(m1),len(m2))})
    emit("CHR/TIGERMAN/FRAMES","bundle.chr",header+m1+m2,
         [frame("bundle#0.ZIT",m1,p1,decoded["ZIT"]),frame("bundle#1.ZIT",m2,p2,decoded["ZIT"])],
         "底图、空差分槽、索引色补充帧")

    bc,im=tx04(4)
    bits=bytearray()
    positions=[]
    for data in (bc,wav,script):
        positions.append(22+len(bits))
        bits+=data
    start=22+len(bits)
    def field(text):
        raw=text.encode("cp932")
        return bytes([len(raw)+2])+raw+b"\0"
    names=[field("cg"),field("voice"),field("")]
    items=[field("scene.bc")+pack(positions[0],len(bc)),
           field("voice_003.wav")+pack(positions[1],len(wav)),
           field("script.txt")+pack(positions[2],len(script))]
    begin=start+sum(len(x)+8 for x in names)
    table=bytearray()
    for n,index in zip(names,items):
        table+=n+pack(begin,1)
        begin+=len(index)
    for i in items:table+=i
    head=b"ARCG"+pack(0x10000,start,len(table))+half(3)+pack(3)
    rows=[frame("cg/scene.bc",bc,im,"ArcFormats|GameRes.Formats.Will.BcFormat"),
          basic("voice/voice_003.wav",wav,"语音"),basic("script.txt",script,"脚本与配置")]
    emit("ARCG","bundle.arc",head+bits+table,rows,"内置多目录、原样 BC 图像和声音路径")
    dump(root/"构造样本期望.json",cases)


def create_images(root):
    owners=read(root.parent/"图像第十三批类型.json")
    (root/"混合封包").mkdir(exist_ok=True,parents=True)
    (root/"预期像素").mkdir(exist_ok=True)
    (root/"反例").mkdir(exist_ok=True)
    rows=[]
    def emit(tag,suffix,data,image,variant,category=None):
        key="graphic_"+str(len(rows)+1).zfill(2)
        folder=Path("独立图片")/key
        source=folder/("frame"+suffix)
        (root/folder).mkdir(exist_ok=True,parents=True)
        (root/source).write_bytes(data)
        canonical=Path("预期像素")/(key+".png")
        image.save(root/canonical)
        record=dict(id=key,tag=tag,owner=owners[tag],source=source.as_posix(),selected=folder.as_posix(),
                   sample="构造文件",canonical=canonical.as_posix(),canonicalOwner="GameRes|GameRes.PngFormat",
                   width=image.width,height=image.height,expectedPixels=dig(image.convert("RGBA").tobytes()),
                   sourceSha256=dig(data),variant=variant,entries=1)
        if category:record["expectedCategory"]=category
        archive.writestr(key+"/frame"+suffix,data)
        rows.append(record)
    with zipfile.ZipFile(root/"混合封包"/"pictures.zip","w",zipfile.ZIP_DEFLATED) as archive:
        for mode in range(4):
            for depth in (3,4):
                data,img=sg(mode,depth)
                emit("SG",".sg",data,img,f"cRGB 模式 {mode} 和 {depth*8} 位色")
        data,img=sg_jpg()
        emit("SG",".sg",data,img,"cJPG 字序还原及标准 JPEG")
        width,height=8,4
        for channels in (1,3):
            if channels==1:
                data=bytes((i%17 for i in range(width*height)))
                im=Image.frombytes("L",(width,height),bytes(v*255//16 for v in data))
            else:
                data=bytes(((i*41+28)&255 for i in range(width*height*3)))
                im=Image.frombytes("RGB",(width,height),data,"raw","BGR")
            data=data[:channels]*3+data[3*channels:]
            for i in range(1,3):im.putpixel((i,0),im.getpixel((0,0)))
            wire=half(width,height)+bytes((3,))+data[:channels]+bytes((0x80+width*height-3,))+data[3*channels:]
            emit("MOE",".shw" if channels==1 else ".moe",wire,im,"定长颜色样本及游程","蒙版" if channels==1 else None)
        values=bytes([0,3,1,7,5,2,6,4,3,2,1,7,6,7,3,2])
        palette=[(i*9+20,i*17+21,i*25+7) for i in range(8)]
        img=Image.new("RGB",(8,4));img.putdata([palette[v] for v in values[:8]*3+values[8:]])
        flags=b"\x33";control=b"\x44"*4
        data=(b"MMD\x1a"+half(8,4)+pack(len(flags),len(flags)+len(control),len(values),8)+flags+control+values+
              b"".join(bytes(x) for x in palette))
        emit("MOE/MMD",".mmd",data,img,"分离位图、垂直差分状态与调色板")
        for mode in (0x1803,0x2084,0x8803):
            data,img=zit(mode)
            emit("ZIT",".zit",data,img,f"布局 {mode:04X} 和透明度")
            wrapped=reserve(12,{0:pack(12,len(data))})+data
            emit("CHR/TIGERMAN",".chr",wrapped,img,f"基图偏移和 ZIT 布局 {mode:04X}")
        for layout,codec,kind in ((25,0,""),(17,1,""),(16,2,""),(12,2,"byte-pairs"),(25,1,"planes"),(25,1,"alpha")):
            data,img=iaf(layout,codec,kind)
            emit("IAF",".iaf",data,img,f"头尾间隔 {layout}、压缩 {codec}"+(" 和独立蒙版" if kind=="alpha" else ""))
    (root/"反例"/"short.sg").write_bytes(b"fSG "+pack(44)+bytes(40))
    (root/"反例"/"short.iaf").write_bytes(bytes(50))
    assert {c["tag"] for c in rows}==set(owners)
    dump(root/"图片样本.json",rows)


if __name__=="__main__":
    op,root=sys.argv[1],Path(sys.argv[2])
    if op=="create":
        create_archives(root)
        create_images(Path(sys.argv[3]))
    elif op=="verify-archives":
        raise SystemExit(verify_archives(root,Path(sys.argv[3]),sys.argv[4:]))
    elif op=="verify-pictures":
        verify_pictures(root,Path(sys.argv[3]),sys.argv[4:])
