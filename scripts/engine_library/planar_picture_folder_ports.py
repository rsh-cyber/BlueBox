"""Check strided and planar images as loose files and as entries within a game package."""
from io import BytesIO
from pathlib import Path
import hashlib
import struct
import sys
import zipfile
import zlib

from PIL import Image, PngImagePlugin

from legacy_archive_folder_ports import reserve
from legacy_audio_folder_ports import half, pack
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


def create(root):
    owners=read(root.parent/"图像第四批类型.json")
    cases=[]
    w,h=12,8
    colors=[((3+31*i)&255,(9+19*i)&255,(6+7*i)&255,1+(5+11*i)%254) for i in range(w*h)]
    rgba=Image.new("RGBA",(w,h))
    rgba.putdata(colors)
    image=rgba.convert("RGB")
    flip=Image.Transpose.FLIP_TOP_BOTTOM

    def encode(img,codec="PNG",**kwargs):
        stream=BytesIO()
        img.save(stream,format=codec,**kwargs)
        return stream.getvalue()

    def save(relative,data):
        file=root/relative
        file.parent.mkdir(parents=True,exist_ok=True)
        file.write_bytes(data)

    def emit(tag,ext,raw,im=image,variant=""):
        key=tag.replace("/","_")+f"_{len(cases)+1:02d}"
        folder=Path("逐项输入")/key
        path=folder/("picture"+ext)
        reference=Path("期望图像")/(key+".png")
        save(path,raw)
        save(reference,encode(im))
        cases.append(dict(id=key,tag=tag,owner=owners[tag],source=path.as_posix(),selected=folder.as_posix(),
                          variant=variant,sample="构造文件",sourceSha256=hashlib.sha256(raw).hexdigest(),
                          canonical=reference.as_posix(),canonicalOwner=owners["PNG"],width=im.width,height=im.height,
                          expectedPixels=hashlib.sha256(im.convert("RGBA").tobytes()).hexdigest(),entries=1))

    def gray(plane):
        return Image.frombytes("L",(w,h),plane)

    def ar(pic,ch):
        return pic.tobytes("raw",ch)

    def lz(raw):
        return b"".join(bytes(((1<<len(raw[i:i+8]))-1,))+raw[i:i+8] for i in range(0,len(raw),8))

    bgr=ar(image,"BGR")
    bgra=ar(rgba,"BGRA")
    gray8=bytes((i*17+63)&255 for i in range(w*h))
    nibbles=bytes((i*i+i//3)&15 for i in range(w*h))
    gray4=bytes((nibbles[i]<<4)|nibbles[i+1] for i in range(0,len(nibbles),2))
    rowmap=b"".join(pack(1,2,3) if i%2==0 else pack(0) for i in range(h))
    for stamp,depth,im,raw in ((b"DTL_",4,gray(bytes(v*17 for v in nibbles)),gray4),
                                (b"DTL_",8,gray(gray8),gray8),(b"DTL_",24,image,bgr),(b"DTL_",32,rgba,bgra),
                                (b"DTLC",24,image,bgr),(b"DTLA",32,rgba,bgra)):
        pitch=w*depth//8+4
        src=b"".join(raw[i:i+pitch-4]+bytes(4) for i in range(0,len(raw),pitch-4))
        emit("DTL/SOHFU" if stamp==b"DTL_" else "DTLC/SOHFU",".ls8",stamp+pack(0,w,h,depth,pitch)+
             (b"" if stamp==b"DTL_" else rowmap)+src,im,stamp.decode()+f" {depth} 位与行间距")

    for depth,im,raw in ((1,gray(gray8),gray8),(3,image,image.tobytes()),(4,rgba,rgba.tobytes())):
        emit("BPIC",".bpic",b"BPIC"+pack(w,h,depth)+raw,im,f"{depth*8} 位")

    for signature,depth,im,raw in ((b"MFG_",3,image,bgr),(b"MFGA",4,rgba,bgra),(b"MFGC",4,rgba,bgra)):
        emit("MFG",".mfp",signature+pack(len(raw),w,h,w*depth)+(rowmap if signature!=b"MFG_" else b"")+raw,im,signature.decode())

    def planes(im,fmt,depth):
        raw=ar(im.transpose(flip),fmt)
        return [raw[i::depth] for i in range(depth)]

    for stamp,width in ((b"REB ",w),(b"BR\0\0",w-1)):
        im=image.crop((0,0,width,h))
        src=image if width==w else Image.new("RGB",(w,h))
        if width!=w:src.paste(im)
        body=b""
        for p in planes(src,"BGR",3):
            body+=bytes((p[i]>>4)|(p[i+1]&240) for i in range(0,len(p),2))
            body+=bytes((p[i]&15)|(p[i+1]<<4&255) for i in range(0,len(p),2))
        emit("CFP",".cfp",reserve(28,{0:stamp,20:pack(width,h)})+body,im,"半字节平面，成对像素")

    tail=b"".join(planes(rgba,"BGRA",4))
    for off in (28,40):
        emit("CFP/REB2",".reb",reserve(off,{0:b"REB2",16:pack(0x36,w,h),**({28:pack(off-32)} if off>=32 else {})})+tail,
             rgba,f"{off} 字节起点")

    palette=[p[:3] for p in colors[:16]]+[(0,0,0)]*240
    indexes=bytes(i%16 for i in range(w*h))
    indexed=Image.new("RGB",(w,h))
    indexed.putdata([palette[i] for i in indexes])
    palRGB=b"".join(bytes((*p,0)) for p in palette)
    palBGR=b"".join(bytes((*p[::-1],0)) for p in palette)
    emit("IES/RAW",".ies",reserve(0x414,{0:pack(w,h,32,0)})+bgra,rgba,"直接 BGRA")
    emit("IES/RAW",".ies",reserve(0x414,{0:pack(w,h,8,0),20:palRGB})+indexes,indexed,"RGBX 调色板")

    v=bytearray(5)
    for i in range(4):
        v[i+1]=((w>>(4*i)&15)<<(4*(i&1)))|((h>>(4*i)&15)<<(4*(1-(i&1))))
    emit("BMP/PISCKISS",".1",v+ar(image.transpose(flip),"BGR"),variant="交织宽高与倒序像素")

    for depth in (3,4):
        raw=bytearray()
        want=[]
        for i,(r,g,b,_) in enumerate(colors):
            alpha=i%64
            if depth==3:
                raw.extend(half((r>>3)<<11|(g>>2)<<5|b>>3))
                want.append((r&248,g&252,b&248,alpha*255//63))
            else:
                raw.extend((b,g,r))
                want.append((r,g,b,alpha*255//63))
            raw.append(alpha)
        im=Image.new("RGBA",(w,h))
        im.putdata(want)
        emit("RBP",".rbp",b"RBP1"+pack(1 if depth==3 else 0,w,h,20)+raw,im,f"{depth*8} 位输入")

    red=Image.new("RGBA",(800,600))
    red.putpixel((0,0),(71,117,218,209))
    red.putpixel((5,0),(19,1,20,255))
    emit("RED",".red",b"RE0\0"+bytes((218,117,71,209))+bytes(4)+b"\4"+bytes((20,1,19,255)),
         red,"稀疏像素与透明跳过")

    rows=bytes(bgra[i] for c in range(4) for i in range(c,len(bgra),4))
    hiz=reserve(76,{0:b"hiz\0",4:pack(100,w^0xaa5a5a5a,h^0xac9326af,0,len(rows)^0x19739d6a)})+lz(rows)
    emit("HIZ",".hiz",hiz,rgba,"LZSS 四个颜色面")
    for field_at in (12,16):
        emit("HIP",".hip",reserve(24,{0:b"hip\0",field_at:pack(24)})+hiz,rgba,f"嵌入图像偏移表 {field_at}")

    pixels=ar(image.transpose(flip),"BGR")
    for packed in (False,True):
        body=lz(pixels) if packed else pixels
        hdr=reserve(33,{0:b"DM"+bytes((int(packed),0)),4:pack(33+len(body)),10:half(w,h),24:bytes((int(packed),))+pack(9+len(body),len(pixels))})
        emit("DBM",".dbm",hdr+body,variant="LZSS" if packed else "原始像素")

    for depth in (8,16,24,32):
        im=rgba if depth==32 else image
        if depth==8:raw=palBGR+indexes;im=indexed
        elif depth==16:
            raw=b"";want=[]
            for r,g,b,_ in colors:
                r,g,b=r>>3,g>>2,b>>3
                raw+=half(r<<11|g<<5|b)
                want.append(((r<<3)|(r>>2),(g<<2)|(g>>4),(b<<3)|(b>>2)))
            im=Image.new("RGB",(w,h))
            im.putdata(want)
        elif depth==24:raw=bgr
        else:raw=bgra
        body=lz(raw)
        hdr=pack(0x40000,len(body),len(raw),44,0,w,h,depth,int(depth==32),0,0)
        emit("GsPIC",".pic",hdr+body,im,f"{depth} 位颜色")

    for depth in (1,2,3,4):
        if depth in (2,4):
            a=bytes((i*11)%145 for i in range(w*h))
            im=gray(gray8).convert("RGB") if depth==2 else image.copy()
            im.putalpha(gray(bytes(min(255,v*255//128) for v in a)))
            plane=gray8 if depth==2 else image.tobytes()
            raw=b"".join(plane[i*(depth-1):(i+1)*(depth-1)]+bytes((a[i],)) for i in range(w*h))
        elif depth==1:raw=gray8;im=gray(gray8)
        else:raw=image.tobytes();im=image
        header=bytearray(reserve(64,{0:b"ZAW\0",12:bytes(({1:0,2:2,3:1,4:3}[depth],)),16:pack(w,h)}))
        header[4:8]=pack(zlib.crc32(header))
        emit("ZAW",".zaw",header+zlib.compress(raw),im,f"{depth*8} 位与 CRC")

    zone=reserve(0x424,{0:pack(0,w,h),24:palBGR})
    emit("BM_/ZONE",".bm_",zone+ar(gray(indexes).transpose(flip),"L"),indexed,"未压缩索引")
    pattern=bytes((3,3,3,14))+bytes(i%16 for i in range(w*h-4))
    im=Image.new("RGB",(w,h))
    im.putdata([palette[i] for i in pattern])
    zone=reserve(0x424,{0:pack(1,w,h),24:palBGR,0x418:b"\x0e"})
    raw=b"\x0e\x03\x00\x03\x0e\x00"+b"".join(bytes((14,0)) if b==14 else bytes((b,)) for b in pattern[4:])
    emit("BM_/ZONE",".bm_",zone+raw,im,"压缩索引与标记自身转义")

    bmp=encode(image,"BMP")
    off=0x1b0
    emit("FG/FWGI",".fg",reserve(off,{0:b"FWGI"+pack(1),0x1c:pack(w,h),0x128:pack(off-4,len(bmp))})+bmp,variant="封装标准位图")

    for compression in ("raw","tiff_adobe_deflate","tiff_lzw"):
        emit("TIFF",".tiff",encode(image,"TIFF",compression=compression),variant=compression)

    png=encode(image)
    key=hashlib.sha1(b"Hlk9D28p").digest()[:16]
    s=list(range(256))
    j=0
    for i in range(256):
        j=(j+s[i]+key[i%16])%256
        s[i],s[j]=s[j],s[i]
    i=j=0
    cipher=[]
    for b in png:
        i=(i+1)%256
        j=(j+s[i])%256
        s[i],s[j]=s[j],s[i]
        cipher.append(b^s[(s[i]+s[j])%256])
    emit("PNG/RC4",".a",bytes(cipher),variant="还原完整 PNG 后校验")

    text=PngImagePlugin.PngInfo()
    text.add_text("Comment","".join(chr(33+((i*i+29*i)%61)) for i in range(500)))
    png=encode(rgba,pnginfo=text)
    key=bytearray((9+17*i)&255 for i in range(16))
    result=bytearray(b"\0\0\0\1"+key)
    # Apply the state updates to the plaintext block marker.
    rules=[
        [(0,0,-1,0),(3,3,-1,2),(4,2,-1,11),(8,6,-2,7)],
        [(2,9,10,0),(6,7,15,0),(8,8,1,0),(15,3,5,0)],
        [(1,1,2,0),(5,5,6,0),(7,7,8,0),(10,10,11,0)],
        [(9,1,2,0),(11,5,6,0),(12,7,8,0),(13,10,11,0)],
        [(0,1,-2,111),(3,4,-2,71),(4,5,-2,17),(14,15,-2,64)],
        [(2,2,10,0),(4,5,12,0),(6,8,14,0),(8,0,11,0)],
        [(9,1,11,0),(11,3,13,0),(13,5,15,0),(15,7,9,0)],
        [(1,5,9,0),(2,6,10,0),(3,7,11,0),(4,8,12,0)],
    ]
    for at in range(0,len(png),16):
        block=png[at:at+16]
        result+=bytes(c^k for c,k in zip(block,key))
        if len(block)!=16:continue
        m=block[14]
        i=m&7
        steps=rules[i]+(rules[7] if i==6 else [])
        for write,left,right,add in steps:
            key[write]=(key[left]+(key[right] if right>=0 else m if right==-1 else 0)+add)&255
    emit("GAX",".gax",result,rgba,"16 字节状态转换")

    mix=root/"混合封包"
    mix.mkdir(parents=True,exist_ok=True)
    with zipfile.ZipFile(mix/"pictures.zip","w",zipfile.ZIP_DEFLATED) as archive:
        for c in cases:archive.write(root/c["source"],c["id"]+"/"+Path(c["source"]).name)
    save("反例/short.ls8",b"DTLC"+pack(0,w,h,32,w*4)+pack(0x10000))
    save("反例/crc.zaw",reserve(64,{0:b"ZAW\0",16:pack(w,h)})+zlib.compress(gray8))
    save("反例/short.tiff",b"II*\0"+pack(0x1000000,0,0))
    assert {c["tag"] for c in cases}==set(owners)-{"PNG"}
    dump(root/"图片样本.json",cases)


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(root)
    else:
        verify(root,Path(sys.argv[3]),sys.argv[4:])
