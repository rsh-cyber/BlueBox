"""Test older image headers and pixel layouts with independent color references."""
from io import BytesIO
from pathlib import Path
import hashlib
import struct
import sys
import zipfile
import zlib

from PIL import Image

from archive_extension_folder_ports import lzss_literals
from legacy_archive_folder_ports import reserve
from legacy_audio_folder_ports import half,pack
from picture_folder_ports import verify
from verify_audio_folder_ports import dump,read


def msb(bits):
    return bytes(int(bits[i:i+8].ljust(8,"0"),2) for i in range(0,len(bits),8))


def encode_triplets(data):
    out=bytearray()
    at=0
    while at+3<=len(data):
        pixel=data[at:at+3]
        n=1
        while n<255 and data[at+3*n:at+3*n+3]==pixel:n+=1
        out+=pixel+bytes((n,))
        at+=3*n
    return out+data[at:]


def create(root):
    owners=read(root.parent/"图像第八批类型.json")
    cases=[]
    def save(path,data):
        dest=root/path
        dest.parent.mkdir(parents=True,exist_ok=True)
        dest.write_bytes(data)
    def emit(tag,suffix,raw,expected,variant):
        key=f"{tag.replace('/','_')}_{len(cases)+1:02d}"
        folder=Path("独立图片")/key
        source=folder/("picture"+suffix)
        canon=Path("预期像素")/(key+".png")
        work=BytesIO()
        expected.save(work,format="PNG")
        save(source,raw)
        save(canon,work.getvalue())
        cases.append(dict(id=key,tag=tag,owner=owners[tag],source=source.as_posix(),selected=folder.as_posix(),
                          variant=variant,sample="构造文件",sourceSha256=hashlib.sha256(raw).hexdigest(),
                          canonical=canon.as_posix(),canonicalOwner=owners["PNG"],
                          width=expected.width,height=expected.height,
                          expectedPixels=hashlib.sha256(expected.convert("RGBA").tobytes()).hexdigest(),entries=1))
    w,h=8,4
    colors=[((31+37*i)&255,(23+41*i)&255,(17+29*i)&255,(9+13*i)%255) for i in range(w*h)]
    rgba=Image.new("RGBA",(w,h));rgba.putdata(colors)
    rgb=rgba.convert("RGB")
    indices=bytes((31*i+7)&255 for i in range(w*h))
    palette=bytes(c for i in range(256) for c in ((3*i)&255,(5*i)&255,(7*i)&255,0))
    gray=Image.frombytes("L",(w,h),indices)
    flip=Image.Transpose.FLIP_TOP_BOTTOM
    bgra=rgba.tobytes("raw","BGRA")
    for depth in (8,24):
        head=reserve(22,{0:b"BM2A",8:half(depth),10:struct.pack("<hh",-2,3),14:half(w,h)})
        if depth==8:
            pixels=bytes(c for i,c in enumerate(indices) for c in (colors[i][3],c))
            expected=Image.new("RGBA",(w,h))
            expected.putdata([(palette[4*i+2],palette[4*i+1],palette[4*i],colors[j][3]) for j,i in enumerate(indices)])
            raw=head+palette+pixels
        else:
            expected=rgba;raw=head+b"".join(bgra[i+3:i+4]+bgra[i:i+3] for i in range(0,len(bgra),4))
        emit("BM2",".bm2",raw,expected,f"{depth} 位输入和独立透明通道")

    image=Image.new("RGB",(16,8))
    image.putdata([(73,57,49)]*48+[(49,53,71)]*32+[(66,131,175)]*48)
    stream=BytesIO();image.save(stream,format="BMP");bmp=stream.getvalue()
    def mask(raw):return bytes(c^255 for c in raw[:100])+raw[100:]
    emit("BBM",".bbm",mask(bmp),image,"前 100 字节反相的正式 BMP")
    for recode in (False,True):
        original=mask(bmp) if recode else bmp
        distance=3;n=21
        assert original[-n:]==original[-n-distance:-distance]
        bits="0"
        for at in range(0,len(original)-n,127):
            group=original[at:min(len(original)-n,at+127)]
            bits+=f"{len(group):08b}"+"".join(f"{x:08b}" for x in group)
        bits+=f"{128+n:08b}"+f"{distance:010b}"
        emit("ZBM/BLUEGALE",".zbm",b"amp_"+half(1)+pack(len(original),14)+msb(bits),image,
             "位流字面量、重叠回引"+("和首段反相" if recode else ""))

    pal3=bytes(c for i in range(256) for c in (i,(3*i)&255,(11*i)&255))
    source=bytes((1,6,2,9,12,201,40,19,2,7,18))
    p=pal3[18:21]+pal3[27:30]*12+bytes((201,40,19))+pal3[21:24]*18
    raster=Image.frombytes("RGB",(w,h),p,"raw","BGR").transpose(flip)
    emit("NG3",".ng3",b"NG3\0"+pack(w,h)+pal3+source,raster,"原始颜色、单值调色板与调色板重复")

    for kind,method in (("GPS",0),("GPS",1),("GPS",2),("GPS",3),("GP2",2),("早期 GPS",2)):
        wire={0:bmp,1:encode_triplets(bmp),2:lzss_literals(bmp),3:lzss_literals(encode_triplets(bmp))}[method]
        if kind=="早期 GPS":
            head=reserve(25,{0:b"GPS\0",4:pack(0xcccccccc),9:pack(len(bmp),len(wire))})
        else:
            head=reserve(41,{0:kind.encode()+b"\0",16:bytes((method,)),17:pack(
                len(bmp) if kind=="GPS" else (~len(bmp))&0xffffffff,len(wire),16,8)})
        emit("GPS",".gp2" if kind=="GP2" else ".gps",head+wire,image,f"{kind} 压缩方式 {method}")

    tile=Image.new("RGB",(16,8));tile.putdata([((i*51)&255,(i*97)&255,(i*173)&255) for i in range(128)])
    raw_tile=tile.tobytes("raw","BGR")
    pixels=image.tobytes("raw","BGR")
    for ver in (0,1,2,3):
        if ver==1:
            positions=[]
            for diag in range(15):
                x=list(range(max(0,diag-7),min(diag,7)+1))
                if diag%2:x.reverse()
                positions.extend((diag-col,col) for col in x)
            arranged=b"".join(raw_tile[3*(16*y+x+bx):3*(16*y+x+bx)+3] for bx in (0,8) for y,x in positions)
            wire=lzss_literals(bytes((c-(arranged[i-3] if i>=3 else 0))&255 for i,c in enumerate(arranged)))
            expected=tile
        else:
            wire=pixels if ver==0 else encode_triplets(pixels)
            if ver==3:wire=pack(len(wire))+lzss_literals(wire)
            expected=image
        emit("CBF",".cbf",f"CBF{ver}".encode()+pack(16,8,24,1,0)+wire,expected,
             "彩色主图方式 "+str(ver))

    bg_flip=rgba.transpose(flip).tobytes("raw","BGRA")
    emit("AP",".cg_",b"AP"+pack(w,h)+half(24)+bg_flip,rgba,"早期 AP 的四字节像素、逆行序")
    emit("AP-0",".alp",b"AP-0"+pack(w,h)+gray.transpose(flip).tobytes(),gray,"灰度遮罩")
    point=struct.pack("<ii",-6,7)+pack(w,h)
    emit("AP-2",".alp",b"AP-2"+point+pack(0)+bg_flip,rgba,"含独立透明通道的 BGRA")
    for depth,expected,wire in ((8,gray,gray.transpose(flip).tobytes()),
                                (24,rgb,rgb.transpose(flip).tobytes("raw","BGR")),(32,rgba,bg_flip)):
        emit("AP-3",".alp",b"AP-3"+point+pack(depth)+wire,expected,f"{depth} 位、逆序行")

    variable=rgb.crop((0,0,6,1))
    projected=Image.new("RGB",(262,2),(255,255,255));projected.paste(variable,(256,0))
    row1=b"\xff"+half(256)+b"\0"+half(6)+variable.tobytes("raw","BGR")
    row2=b"\xff"+half(262)
    emit("C24",".c24",b"C24\0"+pack(1,12,262,2,0xfffffff1,9,36,36+len(row1))+row1+row2,
         projected,"首帧逐行索引、白色与字面量的 16 位游程")

    ops=["0","11","10"+f"{31:07b}","10"+f"{89:07b}"]
    values=[0,255,((32*0x28ccccd)&0xffffffff)>>24,((90*0x28ccccd)&0xffffffff)>>24]
    wire="0"*144+"".join(ops[i%4] for i in range(112))
    unc=msb(wire)
    compressed=b"\xfe\x00\xf0"+unc[18:25]+lzss_literals(unc[25:])
    mono=Image.frombytes("L",(16,16),bytes(144)+bytes(values*28))
    emit("ACD",".acd",b"ACD 1.00"+pack(28,len(compressed),len(unc),16,16)+compressed,mono,
         "FC01 字典回引及灰度三类位码")

    def dds_header(flags,fourcc,depth,masks,pitch):
        return reserve(128,{0:b"DDS ",4:pack(124,0x1007|(8 if pitch else 0),h,w,pitch),
                            76:pack(32,flags)+fourcc+pack(depth,*masks),108:pack(0x1000)})
    for depth in (16,24,32):
        if depth==16:
            masks=(0xf800,0x07e0,0x001f,0)
            words=[((r>>3)<<11)|((g>>2)<<5)|(b>>3) for r,g,b,a in colors]
            image=Image.new("RGB",(w,h));image.putdata([tuple((c&m)*255//m for m in masks[:3]) for c in words])
            body=half(*words)
        elif depth==24:
            masks=(0xff0000,0xff00,0xff,0);image=rgb;body=rgb.tobytes("raw","BGR")
        else:
            masks=(0xff0000,0xff00,0xff,0xff000000);image=rgba;body=bgra
        emit("DDS",".dds",dds_header(0x40|int(depth==32),bytes(4),depth,masks,w*(depth//8))+body,image,
             f"像素位掩码，{depth} 位")
    for mode in (1,3,5):
        dest=Image.new("RGBA",(w,h))
        stream=bytearray()
        for bx in range(2):
            low=bx==1
            endpoints=half(0,65535) if low else half(65535,0)
            codes=[(i+(i//4)*2)%4 for i in range(16)]
            if mode==1:
                a=[255]*16
            elif mode==3:
                a=[i*17 for i in range(16)]
                stream+=sum(i<<(4*i) for i in range(16)).to_bytes(8,"little")
            else:
                a0,a1=(20,200) if low else (230,30)
                steps=5 if low else 7
                a_table=[a0,a1]+[((steps-i)*a0+i*a1)//steps for i in range(1,steps)]+([0,255] if low else [])
                a=[a_table[i%8] for i in range(16)]
                stream+=bytes((a0,a1))+sum((i%8)<<(3*i) for i in range(16)).to_bytes(6,"little")
            stream+=endpoints+pack(sum(c<<(2*i) for i,c in enumerate(codes)))
            if mode==1 and low:
                table=(0,255,127,0)
            else:
                table=(0,255,85,170) if low else (255,0,170,85)
            for i,c in enumerate(codes):dest.putpixel((bx*4+i%4,i//4),(table[c],)*3+(0 if mode==1 and low and c==3 else a[i],))
        emit("DDS",".dds",dds_header(4,f"DXT{mode}".encode(),0,(0,0,0,0),0)+stream,dest,
             f"DXT{mode} 颜色索引和透明度")

    for depth,raw,expected,pal in ((24,bgra,rgb,b""),(32,bgra,rgba,b""),(8,indices,None,palette)):
        if expected is None:
            expected=Image.new("RGB",(w,h));expected.putdata([tuple(pal[4*i+j] for j in (2,1,0)) for i in indices])
        wire=zlib.compress(raw)
        emit("CPB/TYP1",".typ",b"TYP1"+bytes((depth,int(bool(pal))))+half(w,h)+pack(len(wire))+pal+wire,expected,
             f"{depth} 位连续 zlib")
    emit("CPB/TYP1",".typ",b"TYP1\x08\0"+half(w,h)+pack(0,1,0,0,0,0)+zlib.compress(indices),gray,"灰度的分离头布局")
    def plane(raw):
        return pack(zlib.crc32(raw))+zlib.compress(raw)
    planes=[plane(bgra[i::4]) for i in range(4)]
    order=[3,0,1,2]
    parts=[planes[n] for n in order]
    lengths=[len(part) for part in reversed(parts)]
    emit("CPB/TYP1",".typ",b"TYP1\x20\0"+half(w,h)+pack(0,*lengths)+b"".join(parts),rgba,"分离数据的通道顺序")

    for ver in (0,1):
        seq=[2,1,0,3] if ver==0 else [3,0,1,2]
        order=[0,1,2,3] if ver==0 else [0,3,1,2]
        lengths=[0]*4
        for i,c in enumerate(seq):lengths[order[i]]=len(planes[c])
        shape=half(w,h)+pack(0) if ver==0 else pack(0)+half(w,h)
        emit("CPB",".cpb",b"CPB\x1a\x00\x20"+half(ver)+shape+pack(*lengths)+b"".join(planes[c] for c in seq),
             rgba,f"版本 {ver} 分别排列的 zlib 通道")
    def segmented(c):
        values=bytes((c+7*i)&255 for i in range(4))
        return pack(0,1,8,0,32)+b"\x78"+half(*([4<<13|3]*4))+b"\x03"+values
    seq=[13,50,99,123]
    streams=[segmented(c) for c in seq]
    expected=Image.new("RGBA",(w,h));expected.putdata([tuple(c+7*(i%4) for c in seq) for i in range(w*h)])
    emit("CPB",".cpb",b"CPB\x1a\x03\x20"+half(0,w,h)+pack(0,*[len(c) for c in streams])+b"".join(streams),
         expected,"三段索引和重叠回引")

    nested=root/"混合封包";nested.mkdir(exist_ok=True,parents=True)
    with zipfile.ZipFile(nested/"classic.zip","w",compression=zipfile.ZIP_DEFLATED) as z:
        for c in cases:z.write(root/c["source"],c["id"]+"/"+Path(c["source"]).name)
    save("反例/incomplete.bm2",b"BM2A"+bytes(26))
    save("反例/truncated.dds",b"DDS "+pack(124)+bytes(128))
    save("反例/without-lz.gps",b"GPS\0"+bytes(96))
    assert {c["tag"] for c in cases}==set(owners)-{"PNG"}
    dump(root/"图片样本.json",cases)


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":create(root)
    else:verify(root,Path(sys.argv[3]),sys.argv[4:])
