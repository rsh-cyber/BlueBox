"""Generate source-format images and independent canonical images for the second raster batch."""
from io import BytesIO
from pathlib import Path
import hashlib
import sys
import zipfile
import zlib

from PIL import Image
from legacy_archive_folder_ports import reserve
from legacy_audio_folder_ports import lzss, half, pack
from picture_folder_ports import verify
from verify_audio_folder_ports import dump,read


def bitbytes(text):
    text += "0"*((-len(text))%8)
    return int(text,2).to_bytes(len(text)//8,"big")


def create(root):
    root.mkdir(parents=True,exist_ok=True)
    owners=read(root.parent/"图像第二批类型.json")
    cases=[]
    w,h=11,7
    colors=[((i*37)&255,(i*93)&255,(i*127)&255) for i in range(w*h)]
    original=Image.new("RGB",(w,h))
    original.putdata(colors)
    r24=original.tobytes("raw","BGR")
    alpha=Image.new("RGBA",(w,h))
    alpha.putdata([(*color,(i*71+5)&255) for i,color in enumerate(colors)])
    r32=alpha.tobytes("raw","BGRA")
    opaque=original.convert("RGBA").tobytes("raw","BGRA")
    gray=Image.new("L",(w,h))
    gray.putdata([(i*13+9)&255 for i in range(w*h)])
    r8=gray.tobytes()
    quantized=Image.new("RGB",(w,h))
    qcolors=[((i%2)*255,((i//2)%2)*255,((i//4)%2)*255) for i in range(w*h)]
    quantized.putdata(qcolors)
    r16=b"".join(half(((r>>3)<<10)|((g>>3)<<5)|(b>>3)) for r,g,b in qcolors)

    def flip(data,bytes_per_line):
        return b"".join(data[y*bytes_per_line:(y+1)*bytes_per_line] for y in reversed(range(h)))

    def pad(data,line,space=4):
        return b"".join(data[y*line:(y+1)*line]+bytes((-line)%space) for y in range(h))

    def write(target,body):
        p=root/target
        p.parent.mkdir(parents=True,exist_ok=True)
        p.write_bytes(body)

    def emit(tag,suffix,raw,im=original,codec="PNG",variant=""):
        key=tag.replace("/","_").replace("'","")+"_"+str(len(cases)+1)
        folder=Path("图像输入")/key
        source=folder/("picture"+suffix)
        canonical=Path("已知图像")/(key+"."+codec.lower())
        stream=BytesIO()
        im.save(stream,codec)
        write(source,raw)
        write(canonical,stream.getvalue())
        cases.append(dict(id=key,source=source.as_posix(),selected=folder.as_posix(),tag=tag,owner=owners[tag],
                          sample="构造文件",variant=variant,entries=1,sourceSha256=hashlib.sha256(raw).hexdigest(),
                          canonical=canonical.as_posix(),canonicalOwner=owners[codec],width=w,height=h,
                          expectedPixels=hashlib.sha256(im.convert("RGBA").tobytes()).hexdigest()))

    for marker,tag,plane,stride,im,suffix in ((b"gpd\0","GPD/ANKH",r24,3,original,".gpd"),(b"msk\0","MSK/ANKH",r8,1,gray,".msk")):
        for extra in (b"",bytes(4)):
            emit(tag,suffix,marker+pack(w,h)+extra+lzss(flip(plane,w*stride)),im,variant=f"头长 {12+len(extra)}")
    for im,depth,pixels in ((original,24,r24),(original,32,opaque)):
        data=flip(pixels,w*(depth//8))
        emit("GPD",".gpd",b"GPD "+pack(0,w,h,0,depth)+pack(0xffffffff)+data,im,variant=f"{depth}bpp 原始像素")
        mixed=lzss(data)
        emit("GPD",".gpd",b"GPD "+pack(0,w,h,0,depth)+pack(len(mixed))+mixed,im,variant=f"{depth}bpp LZSS")
    palette=bytes(v for i in range(256) for v in ((i*17)&255,(i*93)&255,(i*37)&255,0))
    indexed=Image.new("RGB",(w,h))
    indexed.putdata([(palette[4*i+2],palette[4*i+1],palette[4*i]) for i in range(w*h)])
    pixels=flip(bytes(range(w*h)),w)
    emit("GPD",".gpd",b"GPD "+pack(0,w,h,256,8)+palette+pack(0xffffffff)+pixels,indexed,variant="8bpp 调色板")
    for depth,im,pixels in ((24,original,r24),(32,alpha,r32)):
        image=pad(pixels,w*(depth//8),8)
        emit("OPF",".opf",b"OPF "+pack(w,h,depth,len(image)//h,32,len(image),0)+image,im,
             variant=f"{depth}bpp 行填充")
    emit("BPD",".bpd",b"BPD\0"+half(w,h)+r32,alpha)
    emit("PCG",".pcg",b"PCG0"+pack(0,0,w,h)+r32,alpha)
    emit("CGD/CARRIERE",".cgd",b"cgd\0"+pack(0,0,w,h)+r32,alpha)
    emit("ALP/GAMESYSTEM",".alp",pack(w,h)+flip(r8,w),gray)
    emit("TEXB",".texb",pack(w,h)+flip(r32,w*4),alpha)
    for depth,im,pixels in ((16,quantized,r16),(24,original,r24),(32,alpha,r32)):
        emit("GR2",".gr2",b"GR2_"+half(w,h)+pack(0)+half(depth//8,0)+pad(pixels,w*(depth//8)), im,variant=f"{depth}bpp")
    bmp=BytesIO()
    original.save(bmp,"BMP")
    bmp=bmp.getvalue()
    emit("NBMP",".nbmp",b"NBMP"+bmp[14:])
    emit("NBMP",".nbmp",b"NBMP"+reserve(40,{0:pack(40,w,h),12:half(1,8)})+palette+pad(flip(bytes(range(w*h)),w),w),
         indexed,variant="8bpp 调色板及行填充")
    emit("CBF/MA",".cbf",reserve(36,{0:b"MA-CBF",16:pack(w,h)})+flip(r16,w*2),quantized)
    emit("GR1/LUVL",".gr1",reserve(36,{0:b"LUVLLATIO",28:pack(w,h)})+lzss(flip(r16,w*2)),quantized)
    for packed,up in ((False,False),(True,True)):
        raw=pad(flip(r16,w*2) if up else r16,w*2)
        header=reserve(20 if packed else 16,{0:b"HBM\0",4:pack(w,h),12:bytes((48 if up else 0,))})
        emit("HBM",".hbm",header+(zlib.compress(raw) if packed else raw),quantized,variant="zlib 和倒序行" if packed else "未压缩")
    raw=b"".join(bytes(((r16[i]&0xe0)|(r16[i+1]>>2),((r16[i]&31)<<2)|(r16[i+1]&3))) for i in range(0,len(r16),2))
    encrypted=bytearray(reserve(20,{0:pack(16),16:half(w,h)})+raw)
    seed=34567
    for i,c in enumerate(encrypted):
        encrypted[i]=(c+(seed>>8))&255
        seed=(seed*5-1)&0xffffffff
    emit("GRA/KURUMI",".gra",encrypted,quantized)

    def fb_diff(d):
        d=(d+128)%256-128
        n=2*(d+1) if d>=0 else 2*(-d)+1
        length=n.bit_length()-1
        return "1"*(length-1)+"0"+f"{n^(1<<length):0{length}b}"

    body=flip(r24,w*3)
    bits=""
    for i in range(0,len(body),3):
        predecessor=body[i-3:i] if i%6==3 else bytes(3)
        bits+=("000" if i%6==3 else "1")+"".join(fb_diff(body[i+j]-predecessor[j]) for j in range(3))
    emit("FB",".fb",b"FB\x18\0"+half(w,h)+bitbytes(bits),variant="初值及邻像素预测")

    def g24_data(raw,packed):
        if packed:return pack(0x656c,len(raw))+lzss(raw)
        return pack(0x6572,len(raw))+raw.replace(b"\xf0",b"\xf0\0")
    d24=bytes((c-(body[i-3] if i>=3 else 0))&255 for i,c in enumerate(body))
    for packed in (False,True):
        emit("G24A",".g24a",reserve(44,{0:b"g24a",8:pack(w,h)})+g24_data(d24,packed),
             variant="LZSS" if packed else "RLE")
    gray_flip=flip(r8,w)
    for sub in (b"a",b"b"):
        packed=sub==b"a"
        plane=bytes((c-gray_flip[i+1])&255 for i,c in enumerate(gray_flip[:-1]))+gray_flip[-1:] if packed else gray_flip
        emit("G2408A",".g2408"+sub.decode(),reserve(48,{0:b"g2408"+sub,12:pack(w,h)})+g24_data(plane,packed),gray,
             variant=sub.decode())

    flipped=flip(r32,w*4)
    sub=bytes((v-(flipped[i-4] if 4<=i<w*4 else flipped[i-w*4] if i>=w*4 else 0))&255
              for i,v in enumerate(flipped))
    emit("RMT",".rmt",b"RMT "+pack(3,4,w,h)+lzss(sub),alpha,variant="水平及垂直像素差分")

    def gpz(raw):
        if raw==bytes(7):return b"\x00\x42\x0b"
        return b"".join(bytes((255,))+raw[i:i+8] for i in range(0,len(raw),8))
    for has_alpha,gms in ((True,False),(False,True)):
        payload=gpz(r32 if has_alpha else opaque)
        meta=reserve(16,{12:pack(7)})+gpz(bytes(7)) if gms else b""
        emit("PGX",".pgx",reserve(32,{0:b"PGX\0",8:pack(w,h),16:half(int(has_alpha),0x1000 if gms else 0),20:pack(len(payload))})+
            meta+payload,alpha if has_alpha else original,variant="带 GMS 压缩元块" if gms else "BGRA")

    krows=b""
    row_offsets=[]
    rgba=Image.new("RGBA",(w,h))
    rgba.putdata([(0,0,0,0) if i%w<2 else (*c,(i*63)%254+1) for i,c in enumerate(colors)])
    rd=rgba.tobytes()
    for y in range(h):
        row_offsets.append(len(krows))
        krows+=b"\0\x02"
        for x in range(2,w):
            i=4*(y*w+x)
            krows+=bytes((rd[i+3],1))+rd[i:i+3]
    emit("KG",".kg",b"CGKG"+half(w,h)+pack(len(krows),*row_offsets)+krows,rgba,variant="透明区段及彩色像素")
    emit("GT/ApplePie",".gt",b"GT\x10\x06"+half(w,h)+pack(16,0)+r24)
    emit("GT/ApplePie",".gt",b"GT\x10\x01"+half(w,h)+pack(16,0)+r8,gray)
    alpha_body=rgba.tobytes("raw","BGRA")
    encoded=b"".join(pack(2,w-2)+alpha_body[(y*w+2)*4:(y+1)*w*4] for y in range(h))
    emit("GT/ApplePie",".gt",b"GT\x10\x0b"+half(w,h)+pack(16,0)+encoded,rgba,variant="透明跳过及非透明区段")

    def huff_tree(values):
        if len(values)==1:return "0"+f"{values[0]:08b}"
        split=len(values)//2
        return "1"+huff_tree(values[:split])+huff_tree(values[split:])
    emit("HTF",".htf",pack(len(bmp))+bitbytes(huff_tree(list(range(256)))+"".join(f"{c:08b}" for c in bmp)),
         original,"BMP","前序 Huffman 树")
    # Exercise both literal and overlapping forward-copy operations in the Mink bitstream.
    off_bits,count_bits=10,4
    at=0
    parts=[]
    while at<len(bmp):
        if at>26 and bmp[at:at+3]==b"\0\0\0":
            n=bmp.index(b"\0\0\0")
            parts.append("0"+f"{n:0{off_bits}b}"+f"{2:0{count_bits}b}")
            at+=3
        else:
            parts.append("1"+f"{bmp[at]:08b}")
            at+=1
    packed=bytes((off_bits,count_bits))+bitbytes("".join(parts))
    emit("GDF/BMP",".gdf",b"\x03"+pack(len(packed),len(bmp))+packed,original,"BMP")

    for vertical in (False,True):
        result=Image.new("L",(w,h))
        values=list(r8)
        lines=[[y*w+x for y in range(h)] for x in range(w)] if vertical else [[y*w+x for x in range(w)] for y in range(h)]
        commands=""
        for line in lines:
            values[line[-1]]=values[line[-2]]=values[line[-3]]
            commands+="".join("1"+f"{values[i]:08b}" for i in line[:-2])
            commands+="01000010"
        result.putdata(values)
        emit("RMSK/SILKY'S",".msk",b"Rmsk"+half(0,0,w,h,int(vertical))+bitbytes(commands),
             result,variant="按列及回引" if vertical else "按行及回引")

    mixed=root/"混合封包"
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/"pictures.zip","w",zipfile.ZIP_DEFLATED) as archive:
        for c in cases:archive.write(root/c["source"],c["id"]+"/"+Path(c["source"]).name)
    write(Path("反例")/"bad.pgx",reserve(34,{0:b"PGX\0",8:pack(4096,4096),16:half(1,0),32:b"\x00\x00"}))
    write(Path("反例")/"bad.gpd",b"GPD "+pack(0,0xffffffff,h,8,24,0)+bytes(6))
    write(Path("反例")/"bad.htf",pack(55)+b"\xff"*32)
    write(Path("反例")/"bad.nbmp",b"NBMP"+reserve(40,{0:pack(40,w,h),12:half(1,8)})+bytes(88))
    assert {c["tag"] for c in cases}==set(owners)-{"BMP","PNG","JPEG"}
    dump(root/"图片样本.json",cases)


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(root)
    else:
        verify(root,Path(sys.argv[3]),sys.argv[4:])
