"""Folder validation for palette and wrapped bitmap layouts."""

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
from texture_folder_ports import reverse_rows, rows_with_padding
from verify_audio_folder_ports import dump, read


def bitmap_tokens(data,max_count):
    tokens=[]
    pos=0
    while pos<len(data):
        best=(0,0)
        for distance in range(1,min(pos,4095)+1):
            n=0
            while n<max_count and pos+n<len(data) and data[pos+n]==data[pos+n-distance]:
                n+=1
            if n>=3 and n>best[0]:
                best=(n,distance)
        if best[0]:
            tokens.append(best)
            pos+=best[0]
        else:
            tokens.append(data[pos])
            pos+=1
    return tokens


def put_triangle(bmp):
    output=bytearray()
    state,previous=127,0
    tokens=bitmap_tokens(bmp,64)
    for start in range(0,len(tokens),31):
        segment=tokens[start:start+31]
        flags=1+sum(1<<(31-i) for i,value in enumerate(segment) if isinstance(value,tuple))
        output+=pack(flags)
        for i,value in enumerate(segment):
            if isinstance(value,int):
                output.append(value^state)
                previous,state=state,value
                continue
            count,distance=value
            flag_bits=(flags<<(i+1))&0xffff
            code=(0 if count>17 else (count-2)<<12) | (distance-1)
            output+=half((code-flag_bits)&65535)
            if count>17:
                output.append((count-17-previous)&255)
    return b"TRIz"+pack(len(bmp)^0x65641538)+output


def put_yp(bmp):
    output=bytearray()
    tokens=bitmap_tokens(bmp,10)
    for start in range(0,len(tokens),8):
        segment=tokens[start:start+8]
        output.append(sum(1<<(7-i) for i,n in enumerate(segment) if isinstance(n,tuple)))
        for value in segment:
            if isinstance(value,int):
                output.append(value)
            else:
                count,distance=value
                output+=bytes(((distance&15)*16+count-3,distance>>4))
    return b"YP"+pack(len(bmp))[:3]+pack(len(output))[:3]+output


def create(root):
    owners=read(root.parent/"图像第二十批类型.json")
    rows=[]
    root.mkdir(parents=True,exist_ok=False)
    def write(rel,body):
        path=root/rel
        path.parent.mkdir(parents=True,exist_ok=True)
        path.write_bytes(body)
    def emit(tag,extension,raw,image,variant,category=None,leaf=None):
        key=f"color_{len(rows):02d}"
        folder=Path("文件夹")/key
        leaf=leaf or ("figure"+extension)
        sample=folder/leaf
        canonical=Path("预期像素")/(key+".png")
        im=image.convert("RGBA")
        write(sample,raw)
        write(canonical,blob(im))
        row=dict(id=key,tag=tag,owner=owners[tag],sample="构造文件",selected=folder.as_posix(),source=sample.as_posix(),
                 sourceSha256=sha(raw),canonical=canonical.as_posix(),canonicalOwner=PNG,
                 width=im.width,height=im.height,expectedPixels=sha(im.tobytes()),variant=variant,entries=1)
        if category:
            row["expectedCategory"]=category
        rows.append(row)

    w,h=7,4
    count=w*h
    image=Image.new("RGBA",(w,h))
    image.putdata([((i*11+65)&255,(i*39+83)&255,(i*77+71)&255,(i*53+51)&255) for i in range(count)])
    rgb=image.convert("RGB")
    bgr=rgb.tobytes("raw","BGR")
    bgra=image.tobytes("raw","BGRA")
    indexes=bytes(i*5 for i in range(count))
    rgb_bank=[((11*i+33)&255,(43*i+9)&255,(7*i+177)&255) for i in range(256)]
    bank=b"".join(bytes((b,g,r,0)) for r,g,b in rgb_bank)
    indexed=Image.new("RGB",(w,h))
    indexed.putdata([rgb_bank[i] for i in indexes])

    special=[0x000000,0x00007f,0x007f00,0x007f7f,0x7f0000,0x7f007f,0x7f7f00,0x7f7f7f,
             0x0000ff,0x00ff00,0x00ffff,0xff0000,0xff00ff,0xffff00,0xffffff,0xff007f,
             0xff7f7f,0x7f00ff,0xffff7f]
    hover=Image.frombytes("RGB",(w,h),b"".join((special[i] if i<len(special) else i*0x10101).to_bytes(3,"big") for i in range(count)))
    emit("HMP",".hmp",pack(w,h)+bytes(range(count)),hover,"交互区编号配色","蒙版")

    for channels in (3,4):
        planes=[bytes([v])*5+bytes((i*29+v)&255 for i in range(count-5)) for v in (31,59,79,109)[:channels]]
        flagged=[bytes((252,p[0],count-6))+p[5:] for p in planes]
        raw=b"PB00"+pack(channels,w,h)+pack(*(len(s) for s in flagged),*([0]*(4-channels)))+b"".join(flagged)
        kind="RGBA" if channels==4 else "RGB"
        emit("PB00",".pb",raw,Image.frombytes(kind,(w,h),bytes(n for item in zip(*planes) for n in item)),
             "逐通道字面和重复记录")

    for depth in (8,24):
        codes=[((13,49,79) if depth==24 else 13,5),((53,118,193) if depth==24 else 79,27)]
        color=lambda p:bytes(p) if depth==24 else bytes([p])
        wire=b"".join(color(p)+bytes([n]) for p,n in codes)
        raw=b"".join(color(p)*n for p,n in codes)
        if depth==24:
            canon=Image.frombytes("RGB",(8,4),raw,"raw","BGR")
        else:
            canon=Image.new("RGB",(8,4))
            canon.putdata([rgb_bank[x] for x in raw])
        emit("DZP",".dzp",pack(depth,2,1)+(bank if depth==8 else b"")+wire,canon,
             f"{depth} 位 4 倍尺寸与重复像素")

    leaf="画面.alt.bjr"
    name=leaf.encode("cp932")
    line_xor=0
    for b in name:
        line_xor^=b
    for depth,topdown in ((24,False),(32,True),(8,True)):
        channels=depth//8
        pitch=(channels*w+3)&~3
        data=(bgr if depth==24 else bgra if depth==32 else indexes)
        expanded=rows_with_padding(data if topdown else reverse_rows(data,w*channels),w*channels,pitch)
        body=bytearray(pitch*h)
        for y in range(h):
            mapped=(line_xor+7*(y+1))%h
            for x in range(pitch):
                px=expanded[y*pitch+x]
                body[mapped*pitch+x]=(px+sum(name) if x&1 else 255+sum(name)-px)&255
        header=reserve(54,{0:b"BM",2:pack(54+len(body)),10:pack(54,40,w),
                           22:pack((-h if topdown else h)&0xffffffff),26:half(1,depth),34:pack(len(body))})
        canon=Image.frombytes("L",(w,h),indexes) if depth==8 else rgb
        emit("BJR",".bjr",header+body,canon,f"CP932 文件名、{depth} 位和行顺序",leaf=leaf)

    rw,rh=640,480
    pixel_count=rw*rh
    wire_color=bytearray((14,47,96))
    wire_color+=b"".join(b"\0\0\0"+bytes([n]) for n in [200]*(pixel_count//200-1)+[199])
    color=bytes((14,47,96))+bytes(3*(pixel_count-1))
    alpha=bytes([175])*pixel_count
    wire_alpha=bytes((175,200))*(pixel_count//200)
    for compressed,masked in ((0,0),(0,1),(1,0),(1,1)):
        data=(bytes(wire_color) if compressed else color)+(wire_alpha if compressed else alpha) if masked else (bytes(wire_color) if compressed else color)
        value=Image.frombytes("RGB",(rw,rh),reverse_rows(color,3*rw),"raw","BGR")
        if masked:
            value.putalpha(175)
        emit("RAD",".rad",(b"RA0\0" if compressed else b"RAD\0")+data,value,
             f"{'零游程' if compressed else '原样'}与{'透明平面' if masked else 'BGR'}")

    motion=bytes(3*(count//2))
    raw=b"".join(bytes([2+i])*3 for i in range(count))
    canon=Image.frombytes("RGB",(w,h),reverse_rows(raw,3*w),"raw","BGR")
    emit("BGD",".bgd",pack(len(motion),w,h,0)+motion,canon,"二像素分组与滚动色彩差值","背景")

    for cut in (17,len(bgra)):
        left=zlib.compress(bgra[:cut])
        right=zlib.compress(bgra[cut:])
        ycg=reserve(56,{0:b"YCG\0",4:pack(w,h,32,1),32:pack(cut,len(left)),
                        48:pack(len(bgra)-cut,len(right))})+left+right
        emit("YCG",".ycg",ycg,image,"双 zlib 分块" if cut!=len(bgra) else "尾部空块")
    write(Path("反例")/"未核压缩.ycg",ycg[:16]+pack(2)+ycg[20:])

    for indexed_mode in (False,True):
        for use_alpha in (False,True):
            alpha=image.getchannel("A")
            mask=bytes(255-a for a in alpha.tobytes()) if use_alpha else b""
            direct=indexes if indexed_mode else bgr
            depth=8 if indexed_mode else 24
            body=reserve(24,{0:b"KGD1",6:half(depth),8:pack(w,h,len(mask))})+mask+(bank if indexed_mode else b"")+direct
            canon=(indexed if indexed_mode else rgb).copy()
            if use_alpha:
                canon.putalpha(alpha)
            emit("KGD1",".kgd",body,canon,f"{depth} 位像素"+("与反向透明度" if mask else ""))

    begin=20
    programs=[b"\2\2\x11\x22\3",b"\xff"+half(0)+b"\0"+half(w)+bytes(range(w)),
              bytes([w]),b"\1\3\1\2\3\3"]
    offset=begin+16+4*h
    locations=[]
    for p in programs:
        locations.append(offset)
        offset+=len(p)
    header=b"CHD\0"+pack(2,0,0,begin,w,h,3,2,*locations)
    reference=b"\x68\x79"+bytes(w-2)+bytes(v+0x57 for v in range(w))+bytes(w)+b"\x58\x59\x5a"+bytes(w-3)
    emit("CHD",".chd",header+b"".join(programs),Image.frombytes("L",(w,h),reference),
         "跳过空帧、行目录、短长两种游程","蒙版")

    for depth,raw,canon in [(8,indexes,indexed),(24,bgr,rgb)]:
        body=reverse_rows(raw,w*(depth//8))
        data=pack(w,h)+half(depth)+(bank if depth==8 else b"")+bytes(n^255 for n in body)
        emit("BET",".bet",data,canon,f"原样头与 {depth} 位倒序像素")
        szdd=bytes.fromhex("535a444488f02733")+b"AT"+pack(len(data))+lzss(data)
        emit("BET/SZDD",".bet",szdd,canon,f"SZDD 字典封装与 {depth} 位像素")

    bmp=blob(rgb,"BMP")
    emit("PRS/YP",".prs",put_yp(bmp),rgb,"高位标记、字面 BMP 与近距离回引")
    tri=blob(Image.new("RGB",(19,13),(81,81,81)),"BMP")
    emit("TRI",".tri",put_triangle(tri),Image.new("RGB",(19,13),(81,81,81)),
         "滚动异或字面、短回引和加长回引")

    mixed=root/"混合封包"
    mixed.mkdir()
    with zipfile.ZipFile(mixed/"pictures.zip","w",zipfile.ZIP_DEFLATED) as out:
        for case in rows:
            source=root/case["source"]
            out.write(source,case["id"]+"/"+source.name)
    assert set(owners)=={case["tag"] for case in rows}
    dump(root/"图片样本.json",rows)


if __name__=="__main__":
    folder=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(folder)
    else:
        verify(folder,Path(sys.argv[3]),sys.argv[4:])
