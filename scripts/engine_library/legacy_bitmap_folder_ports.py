"""Verify older raster formats and image containers with known independent pixels."""
from pathlib import Path
import hashlib
import struct
import sys
import zipfile

from PIL import Image

from legacy_archive_folder_ports import reserve, verify as archive_check
from legacy_audio_folder_ports import half, pack
from picture_folder_ports import verify as picture_check
from verify_audio_folder_ports import dump, read


def hash_of(data):
    return hashlib.sha256(data).hexdigest()


def as_image(raw,w,h,color,flip=False):
    mode={"L":"L","BGR":"RGB","BGRA":"RGBA"}[color]
    image=Image.frombytes(mode,(w,h),raw,"raw",color)
    return image.transpose(Image.Transpose.FLIP_TOP_BOTTOM) if flip else image


def indexed(data, palette, w,h,pitch):
    target=Image.new("RGB",(w,h))
    target.putdata([palette[data[y*pitch+x]] for y in range(h) for x in range(w)])
    return target


def rgb555(raw,w,h,flip=False):
    values=struct.unpack(f"<{w*h}H",raw)
    def channel(v):
        return (v<<3)|(v>>2)
    image=Image.new("RGB",(w,h))
    image.putdata([tuple(channel((v>>s)&31) for s in (10,5,0)) for v in values])
    return image.transpose(Image.Transpose.FLIP_TOP_BOTTOM) if flip else image


def lzss(raw):
    return b"".join(bytes(((1<<len(raw[i:i+8]))-1,))+raw[i:i+8] for i in range(0,len(raw),8))


def cp3_record(w,h,mark):
    data=bytes((29*i+mark)&255 for i in range(w*h*4))
    return struct.pack("<iiII",-2,3,w,h)+data,as_image(data,w,h,"BGRA",True)


def tx04(depth):
    width,height=(8,4)
    stride=width*depth
    colors=[((13*i)&255,(113*i)&255,(49*i)&255) for i in range(32)]
    table=b"".join(bytes((b,g,r,0)) for r,g,b in colors) if depth==1 else b""
    if depth==1:
        raw=bytes([7]*width*height)
        source=raw[:2]+b"\x06\xc0\x01\x06\x60\xa0\xeb"+raw[20:]
        image=indexed(raw,colors,width,height,stride)
    else:
        raw=half(*(i*547&0x7fff for i in range(width*height))) if depth==2 else bytes((i*29+128)&255 for i in range(stride*height))
        diff=bytearray(raw)
        for y in range(height):
            for x in range(depth,stride):
                offset=y*stride+x
                diff[offset]=(raw[offset]-raw[offset-depth])&255
        source=bytes(diff[:2])+b"".join(bytes((0xe0+len(diff[i:i+32])-1,))+diff[i:i+32] for i in range(2,len(diff),32))
        image=rgb555(raw,width,height) if depth==2 else as_image(raw,width,height,"BGR" if depth==3 else "BGRA")
    body=b"TX04"+half(stride,height)+source
    start=54+len(table)
    h=reserve(54,{0:b"BC",2:pack(start+len(body)),10:pack(start),18:pack(width,height),28:half(depth*8),46:pack(len(colors))})
    return h+table+body,image.transpose(Image.Transpose.FLIP_TOP_BOTTOM)


def create_archives(root):
    owners=read(root.parent/"封包第十八批类型.json")
    rows=[]
    def case(tag,suffix,data,items,variant):
        key=f"bitmap_pack{len(rows)+1:02d}"
        path=root/"构造输入"/key/("bundle"+suffix)
        path.parent.mkdir(parents=True,exist_ok=True)
        path.write_bytes(data)
        specs=[]
        for name,wire,im in items:
            sha=hash_of(wire).upper()
            if im is None:
                spec=dict(name=name,sha256=sha,category="脚本与配置")
            else:
                im=im.convert("RGBA")
                spec=dict(name=name,referenceSha256=sha,expectedRefPixels=hash_of(im.tobytes("raw","BGRA")),
                          expectedPixels=hash_of(im.tobytes()),category="其他图像",
                          previewOwner="GameRes|GameRes.PngFormat" if tag=="CP3/FRAMES" else "ArcFormats|GameRes.Formats.Will.BcFormat")
            specs.append(spec)
        rows.append(dict(id=key,tag=tag,owner=owners[tag],source=f"{key}/{path.name}",sourceSha256=hash_of(data),
                         variant=variant,sample="构造文件",rows=specs))
    raw1,img1=cp3_record(8,5,99)
    raw2,img2=cp3_record(10,6,190)
    data=reserve(44,{0:b"CP3X",8:pack(3)})+raw1+bytes(16)+raw2
    case("CP3/FRAMES",".cp3",data,[("bundle#0000",raw1,img1),("bundle#0002",raw2,img2)],
         "原始图像、空帧和保留序号的另一图像")
    bc,im=tx04(4)
    code=b"$SEQ"+pack(21)+b"test sequence"
    dirs=[half(len(i)+3)+i+b"\0" for i in (b"scene.bc",b"test.seq")]
    for version in (0,1):
        names=b"".join(dirs)
        if version==1:names=half(8)+b"INDEX\0"+names
        head=reserve(32,{0:b"MBF"+str(version).encode(),4:pack(2+version,32+len(names)),12:bytes((version,))})
        case("MBF",".mbf",head+names+bc+code,[("scene.bc",bc,im),("test.seq",code,None)],
             f"MBF{version} 名称表、BC 颜色差分及单独的顺序记录")
    dump(root/"构造样本期望.json",rows)


def create_images(root):
    owners=read(root.parent/"图像第十二批类型.json")
    (root/"混合封包").mkdir(exist_ok=True,parents=True)
    (root/"预期像素").mkdir(exist_ok=True)
    (root/"反例").mkdir(exist_ok=True)
    rows=[]
    width,height=9,6
    gray=bytes((i*67+25)&255 for i in range(width*height))
    gray_image=as_image(gray,width,height,"L")
    def emit(tag,suffix,data,image,variant,category=None,companion=None):
        key="bitmap_"+str(len(rows)+1).zfill(2)
        selected=Path("独立图片")/key
        source=selected/("picture"+suffix)
        (root/selected).mkdir(exist_ok=True,parents=True)
        (root/source).write_bytes(data)
        canonical=Path("预期像素")/(key+".png")
        image.save(root/canonical)
        cases=dict(id=key,tag=tag,owner=owners[tag],source=source.as_posix(),selected=selected.as_posix(),
                   sample="构造文件",canonical=canonical.as_posix(),canonicalOwner="GameRes|GameRes.PngFormat",
                   width=image.width,height=image.height,expectedPixels=hash_of(image.convert("RGBA").tobytes()),
                   sourceSha256=hash_of(data),variant=variant,entries=1)
        if category:cases["expectedCategory"]=category
        if companion:
            (root/selected/"data.act").write_bytes(companion)
            cases["companionFiles"]=[dict(name="data.act",sha256=hash_of(companion))]
            cases["nested"]=False
        else:
            archive.writestr(f"{key}/picture{suffix}",data)
        rows.append(cases)

    with zipfile.ZipFile(root/"混合封包"/"pictures.zip","w",zipfile.ZIP_DEFLATED) as archive:
        for tag,suffix,data in (
                ("TBL/PAN",".tbl",b"tbl\0"+bytes(8)+pack(width,height)+gray),
                ("MSK0",".msk",b"MSK0"+bytes(4)+pack(width,height)+gray),
                ("WMK",".wmk",pack(width,height)+gray+bytes(8)),
                ("KSL",".ksl",b"KSLM\x73\x21"+bytes(2)+pack(len(gray),width,height)+bytes(v^0x52 for v in gray))):
            emit(tag,suffix,data,gray_image,"灰度和兼容头字段","蒙版")
        values=bytes(i%9 for i in range(width*height))
        emit("MSK/G16",".msk",half(width,height)+values,as_image(bytes(v*255//8 for v in values),width,height,"L"),
             "八档蒙版展开","蒙版")
        values=bytes(i%65 for i in range(320*480))
        emit("ALP/BeF",".alp",values,as_image(bytes(v*255//64 for v in values),320,480,"L"),"固定尺寸 320×480 蒙版","蒙版")
        raw=bytes((31*i+87)&255 for i in range(640*480*4))
        ard=bytearray(raw)
        ard[::4],ard[1::4],ard[2::4],ard[3::4]=raw[3::4],raw[::4],raw[1::4],raw[2::4]
        emit("ARD",".ard",bytes(ard),as_image(raw,640,480,"BGRA"),"固定尺寸、四个色道轮换")
        frame,img=cp3_record(width,height,27)
        emit("CP3",".cp3",reserve(44,{0:b"CP3X",8:pack(1)})+frame,img,"有偏移的单幅 BGRA")
        raw=half(*(i*1103&0x7fff for i in range(width*height)))
        high=rgb555(raw,width,height)
        emit("MBP",".mbp",pack(width,height)+raw,high,"15 位 BGR555")
        salt=0x259a+43
        emit("CWD",".cwd",reserve(56,{0:b"cwd format  - version 1.00 -",44:pack((width-salt)&0xffffffff,(height-salt)&0xffffffff),
                                     52:bytes((43,))})+raw,high,"带偏移尺寸的 15 位 BGR555")

        table=[((37*i)&255,(111*i)&255,(91*i)&255) for i in range(256)]
        wire_palette=b"".join(bytes((b,g,r,0)) for r,g,b in table)
        rgb_palette=b"".join(bytes(p) for p in table)
        pitch=12
        indices=bytes((i*31)&255 for i in range(pitch*height))
        emit("FRM",".frm",b"FRM\0"+pack(width,height,pitch)+wire_palette+indices,indexed(indices,table,width,height,pitch),
             "256 色调色板和带填充的扫描行")
        wbm=b"!WBM"+half(width,height)+bytes(4)+gray
        emit("WBM/HYPATIA",".wbm",wbm,gray_image,"没有伴随调色板的灰度图")
        emit("WBM/HYPATIA",".wbm",wbm,indexed(gray,table,width,height,width),"同源 data.act 调色板",companion=rgb_palette)

        for depth in (1,2,3,4):
            data,img=tx04(depth)
            emit("BC",".bc",data,img,f"{depth*8} 位，验证压缩位置和底向像素")

        raw24=bytes((29*i+101)&255 for i in range(width*height*3))
        raw32=bytes((13*i+87)&255 for i in range(width*height*4))
        for raw,ch in ((gray,1),(raw24,3)):
            comp=lzss(raw)
            encrypted=bytes(v^(i&255) for i,v in enumerate(comp))
            start=24+(1024 if ch==1 else 0)
            base=pack(width,height,ch*8,len(comp),len(raw),start)
            pixels=indexed(gray,table,width,height,width) if ch==1 else as_image(raw24,width,height,"BGR")
            pixels=pixels.transpose(Image.Transpose.FLIP_TOP_BOTTOM)
            emit("GRP/CHERRY",".grp",base+(wire_palette if ch==1 else b"")+encrypted,pixels,
                 f"早期 {ch*8} 位字典编码")
        emit("GRP/CHERRY",".grp",pack(width,height,24,0,len(raw24),0x0f0f0f0f)+raw24,
             as_image(raw24,width,height,"BGR",True),"V2 无压缩")
        comp=lzss(raw32)
        for alpha in (0,1):
            base=reserve(40,{0:pack(len(comp),len(raw32),0xffff),16:pack(width,height,32),36:pack(alpha)})
            true=as_image(raw32,width,height,"BGRA")
            emit("GRP/CHERRY3",".grp",base+comp,true if alpha else true.convert("RGB"),
                 "V3 正向和透明通道" if alpha else "V3 正向和不透明像素")
        comp=lzss(wire_palette+gray)
        enc=bytearray(comp)
        for i in range(0,len(comp)-1,2):
            enc[i],enc[i+1]=comp[i+1]^0x33,comp[i]^0xcc
        base=pack(width^0xa53cc35a,height^0x35421005,8,len(comp),(1024+len(gray))^0xcf42355d,0x818)
        emit("GRP/ENC",".grp",base+enc,indexed(gray,table,width,height,width).transpose(Image.Transpose.FLIP_TOP_BOTTOM),
             "幅面字段异或、成对字节交换与调色板")

    (root/"反例"/"bad.msk").write_bytes(b"MSK0"+bytes(4)+pack(16000,16000)+bytes(12))
    (root/"反例"/"bad.frm").write_bytes(b"FRM\0"+pack(8,9,1)+bytes(16))
    assert {c["tag"] for c in rows}==set(owners)
    dump(root/"图片样本.json",rows)


if __name__=="__main__":
    command,root=sys.argv[1],Path(sys.argv[2])
    if command=="create":
        create_images(root)
        create_archives(Path(sys.argv[3]))
    elif command=="verify-pictures":
        picture_check(root,Path(sys.argv[3]),sys.argv[4:])
    elif command=="verify-archives":
        raise SystemExit(archive_check(root,Path(sys.argv[3]),sys.argv[4:]))
