"""Check legacy masks, palettes, alpha planes and wrapped textures from game folders."""
from itertools import groupby
from pathlib import Path
import struct
import sys
import zipfile
import zlib

from PIL import Image

from compressed_archive_folder_ports import PNG, sha, texture
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import reserve
from legacy_audio_folder_ports import half, pack
from legacy_pack_folder_ports import lzss
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


def make(root):
    owners=read(root.parent/"图像第十八批类型.json")
    rows=[]
    def emit(tag,ext,raw,img,variant,category=None,nested=True,companions=()):
        key=f"mask_{len(rows):02d}"
        folder=Path("文件夹")/key
        leaf="picture.alt"+ext
        s=folder/leaf
        ref=Path("预期像素")/(key+".png")
        image=img.convert("RGBA")
        for f,data in ((s,raw),(ref,blob(image)),*((folder/n,b) for n,b in companions)):
            path=root/f
            path.parent.mkdir(parents=True,exist_ok=True)
            path.write_bytes(data)
        row=dict(id=key,tag=tag,owner=owners[tag],sample="构造文件",selected=folder.as_posix(),source=s.as_posix(),
                 sourceSha256=sha(raw),canonical=ref.as_posix(),canonicalOwner=PNG,width=image.width,height=image.height,
                 expectedPixels=sha(image.tobytes()),variant=variant,entries=1,nested=nested)
        if category:row["expectedCategory"]=category
        if companions:row["companionFiles"]=[dict(name=n,sha256=sha(b)) for n,b in companions]
        rows.append(row)

    w,h=7,4
    rgb=Image.new("RGBA",(w,h))
    rgb.putdata([((17*i+18)&255,(7*i+47)&255,(23*i+55)&255,(i*17+52)&255) for i in range(w*h)])
    plain=rgb.convert("RGB")
    bmp=blob(plain,"BMP")
    bgr=plain.tobytes("raw","BGR")
    bgra=rgb.tobytes("raw","BGRA")
    rgba=rgb.tobytes()
    shades=[((i*11+19)&255,(i*13+31)&255,(i*17+48)&255,(i*3+81)&255) for i in range(256)]
    palette=b"".join(bytes((b,g,r,a)) for r,g,b,a in shades)
    indexed=bytes((i*7+23)&255 for i in range(w*h))
    as_image=lambda data:Image.frombytes("L",(w,h),data[:w*h])

    first=bytes((57,92,13,199))
    extent=w*h-len(first)-5
    for extra in (0,5):
        packed=half(0x8000+len(first))+first+half(5)+bytes([78])+half(extent+extra)+bytes([222])
        pixels=first+bytes([78])*5+bytes([222])*extent
        raw=reserve(14,{0:b"MICOMSK00",10:half(w,h)})+packed
        emit("MAL",".mal",raw,as_image(pixels),"字面和重复游程"+(" 含行后填充" if extra else ""),"蒙版")

    plane=bytearray(w*h)
    table=bytearray(b"2.0\0"+pack(w,h))
    body=b"\x84\x31\x99\x12\x49"
    for y,section in enumerate([(1,3,3,0),(0,0,0,0),(1,1,2,3),(1,0,2,1)]):
        active,x,count,at=section
        table+=pack(active,x,count,at)
        if active:plane[y*w+x:y*w+x+count]=body[at:at+count]
    emit("WM2",".wm2",table+body,as_image(plane),"空行、偏移列和共享颜色片段","蒙版")

    vals=[(1,2,3),(11,13,7),(22,26,27)]
    runs=[w,1,w*h-w-1]
    def bgr555(c):r,g,b=c;return r<<10|g<<5|b
    def expand5(v):return v<<3|v>>2
    packed=half(0x8000|bgr555(vals[0]))+bytes([runs[0]])+half(bgr555(vals[1]))+half(0x8000|bgr555(vals[2]))+bytes([runs[2]])
    img=Image.new("RGB",(w,h))
    img.putdata([tuple(expand5(c) for c in v) for v,n in zip(vals,runs) for _ in range(n)])
    emit("HOT",".hot",reserve(32,{0:b"HOT\0",7:b"\x21",12:half(w,h)})+packed,img,"BGR555 字面和重复")

    for depth in (1,4):
        n=Image.new("RGBA",(w,h))
        if depth==1:
            n.putdata([shades[i] for i in indexed])
            body=palette+indexed
        else:
            body=bgra;n=rgb
        emit("SFG",".sfg",reserve(8,{0:half(depth,w,h)})+body,n,f"{8*depth} 位真彩或透明调色板")

    for side in (5,8):
        count=side*side
        pix=bytes([12])*8+bytes((31+i*7)&255 for i in range(count-8))
        code=bytearray()
        for color,span in groupby(pix):
            n=sum(1 for _ in span)
            code+=bytes([color]) if n==1 else bytes((color,color,n-1))
        body=half(side,side)+b"".join(bytes((b,g,r)) for r,g,b,a in shades)+code
        stride=(side+3)&~3
        padded=pix.ljust(side*stride,b"\0")
        img=Image.new("RGB",(side,side))
        img.putdata([shades[v][:3] for y in reversed(range(side))
                     for v in padded[y*stride:y*stride+side]])
        emit("THP",".thp",body,img,f"方形尺寸 {side} 和四字节对齐")

    controls=[(17,6),(64,8),(0,1),(14,w*h-15)]
    payload=bytearray()
    alpha=bytearray()
    for v,n in controls:
        payload+=bytes([v]) if n==1 else bytes([128|v])+half(n)
        alpha+=bytes([v*255//64])*n
    data=reserve(21,{0:b"ALPd\0",5:pack(w,h),17:pack(w*h)})+payload
    emit("ALP/MEGU",".alp",data,as_image(alpha),"单点、16 位游程及 64 级蒙版","蒙版")

    source_words=[0xf800,0x07e0,0x001f,0xffff]
    remaining=w*h-4
    wire=bytearray(bytes([0x30])+half(*source_words,14,remaining-16-2))
    expected=[source_words[i%4] for i in range(w*h)]
    img=Image.new("RGB",(w,h))
    img.putdata([(expand5(v>>11),((v>>5)&63)*4+((v>>9)&3),expand5(v&31)) for v in expected])
    emit("UNH",".unh",reserve(68,{0:b"UNH0",4:pack(1),16:pack(w,h)})+wire,img,"BGR565 字面、16 位字典及重叠回引")

    for mode in (24,32):
        data=bytearray()
        indx=bytes((i*11+17)&255 for i in range(w*h))
        pixels=[shades[v][:3]+((i*21+26)&255 if mode==32 else 255,) for i,v in enumerate(indx)]
        for j in reversed(range(h)):
            for i in range(j*w,j*w+w):
                data.append(indx[i])
                if mode==32:data.append(pixels[i][3])
        im=Image.new("RGBA",(w,h));im.putdata(pixels)
        file=reserve(28,{0:pack(1,mode),16:pack(w,h)})+palette+data
        emit("LPG",".lpg",file,im,"原版 24 型索引" if mode==24 else "索引及每像素 Alpha")

    w_lsg,h_lsg=8,4
    indices=bytes((i*7+19)&255 for i in range(w_lsg*h_lsg))
    pre=b"BM\0\0"+pack(len(indices),8,w_lsg,h_lsg)
    base_rgb=b"".join(bytes(s[:3]) for s in shades)
    local_rgb=bytes((v+33)&255 for v in base_rgb)
    for which in ("none","base","local"):
        if which=="none":
            frame=Image.frombytes("L",(w_lsg,h_lsg),indices)
            companion=()
        else:
            data=base_rgb if which=="base" else local_rgb
            frame=Image.new("RGB",(w_lsg,h_lsg))
            frame.putdata([tuple(data[3*d:3*d+3]) for d in indices])
            companion=(("base.pal",base_rgb),)
            if which=="local":companion+=(("picture.alt.pal",local_rgb),)
        emit("LSG",".lsg",pre+indices,frame,{"none":"灰度","base":"目录通用调色板","local":"同名调色板优先"}[which],
             nested=which=="none",companions=companion)
    emit("LSG",".lsg",b"BM\0\0"+pack(len(bgr),24,w,h)+bgr,plain,"24 位直色")

    rgb_indices=[]
    for y in reversed(range(h)):rgb_indices.extend(range(y*w,(y+1)*w))
    packed=b"".join(bgr[3*i:3*i+3] for i in rgb_indices)
    alpha=bytes(255-rgba[4*i+3] for i in rgb_indices)
    for padding in (0,13):
        file=pack(0,8+len(packed)+padding,w,h)+packed+bytes(padding)+alpha
        emit("IMA",".ima",file,rgb,"倒序颜色和反转 Alpha"+(" 含颜色区间隔" if padding else ""))

    def dds_header(depth,flags,fourcc,masks,pitch):
        return reserve(128,{0:b"DDS ",4:pack(124,0x1007|(8 if pitch else 0),h,w,pitch),
                       76:pack(32,flags)+fourcc+pack(depth,*masks),108:pack(0x1000)})
    for depth in (24,32):
        body=bgr if depth==24 else bgra
        dds=dds_header(depth,64+int(depth==32),bytes(4),(0xff0000,0xff00,0xff,0xff000000 if depth==32 else 0),w*(depth//8))+body
        header=b"SZDD\x88\xf0\x27\x33A_"+pack(len(dds)+4)
        compressed=b"\xfe\0\1"+dds[:7]+lzss(dds[7:]) if depth==32 else lzss(b"HEAD"+dds)
        emit("TEX/SZDD",".tex",header+compressed,rgb if depth==32 else plain,
             "DDS "+str(depth)+" 位"+(" 与空格预填回引" if depth==32 else ""))

    for trans in (0,2):
        data,pixels=texture(trans,19 if trans==0 else 128,7 if trans==0 else 8)
        emit("SPC/Xbox360",".spc",pack(len(data))+lzss(data),pixels,
             "单纹理 LZSS 和 "+("BGRA" if trans==0 else "DXT5"))

    for method in (1,2):
        body=bmp if method==1 else zlib.compress(bmp)
        name=b"layer.bmp" if method==1 else (b"old_layer_"*8)+b".BmP"
        head=pack(len(body)+1,len(bmp))+half(len(name))+name+bytes(4)+half(9)+b"\0"+pack(w,h)
        raw=head+bytes([method+10])+bytes((b+10)&255 for b in body)+(bytes(4) if method==2 else b"")
        emit("NCL/URAN",".ncl",raw,plain,"BMP 明文" if method==1 else "zlib BMP 和长条目名称")

    controls=b"".join(bytes([len(bmp[i:i+63])])+bmp[i:i+63] for i in range(0,len(bmp),63))
    emit("IBM/ICE",".ibm",b"TPW\x01"+pack(len(bmp))+half(7)+controls,plain,
         "TPW 还原为标准 BMP，并从脚本路径分流")

    (root/"混合封包").mkdir(parents=True,exist_ok=True)
    with zipfile.ZipFile(root/"混合封包"/"images.zip","w",zipfile.ZIP_DEFLATED) as z:
        for row in rows:
            if row["nested"]:z.write(root/row["source"],row["id"]+"/"+Path(row["source"]).name)
    (root/"反例").mkdir(parents=True,exist_ok=True)
    (root/"反例"/"broken.alp").write_bytes(b"ALPd\0"+pack(100,100,0,10000)+b"\xff")
    assert {a["tag"] for a in rows}==set(owners)
    dump(root/"图片样本.json",rows)


if __name__=="__main__":
    mode,root=sys.argv[1],Path(sys.argv[2])
    if mode=="create":
        make(root)
    else:
        verify(root,Path(sys.argv[3]),sys.argv[4:])
