"""Generate independent color patterns for older engine images and JPEG masks."""
from pathlib import Path
from io import BytesIO
import hashlib
import sys
import zlib
import zipfile

from PIL import Image

from legacy_archive_folder_ports import reserve
from legacy_audio_folder_ports import half,pack
from picture_folder_ports import verify
from verify_audio_folder_ports import dump,read


def create(root):
    owners=read(root.parent/"图像第七批类型.json")
    cases=[]
    w,h=12,8
    colors=[((13+31*i)&255,(19+23*i)&255,(55+17*i)&255,1+(5+11*i)%254) for i in range(w*h)]
    rgba=Image.new("RGBA",(w,h));rgba.putdata(colors)
    image=rgba.convert("RGB")
    bgr=image.tobytes("raw","BGR")
    bgra=rgba.tobytes("raw","BGRA")
    flip=Image.Transpose.FLIP_TOP_BOTTOM

    def save(path,data):
        p=root/path
        p.parent.mkdir(parents=True,exist_ok=True)
        p.write_bytes(data)

    def encoded(im,codec):
        b=BytesIO()
        im.save(b,format=codec)
        return b.getvalue()

    def emit(tag,ext,raw,im=image,variant="",canonical=None,codec="PNG"):
        key=tag.replace("/","_")+f"_{len(cases)+1:02d}"
        folder=Path("逐项输入")/key
        path=folder/("picture"+ext)
        canon=Path("颜色凭据")/(key+"."+codec.lower())
        save(path,raw)
        save(canon,encoded(im,codec) if canonical is None else canonical)
        cases.append(dict(id=key,tag=tag,owner=owners[tag],source=path.as_posix(),selected=folder.as_posix(),
                          variant=variant,sample="构造文件",sourceSha256=hashlib.sha256(raw).hexdigest(),
                          canonical=canon.as_posix(),canonicalOwner=owners[codec],width=im.width,height=im.height,
                          expectedPixels=hashlib.sha256(im.convert("RGBA").tobytes()).hexdigest(),entries=1,
                          **({"referenceMode":"original-reflection"} if tag=="YPF/NABE" else {})))

    def lz(raw):
        return b"".join(bytes(((1<<len(raw[i:i+8]))-1,))+raw[i:i+8] for i in range(0,len(raw),8))

    def grayscale(raw):
        return Image.frombytes("L",(w,h),raw)

    neutral=Image.new("RGB",(w,h),(67,67,67))
    jpg=encoded(neutral,"JPEG")
    with Image.open(BytesIO(jpg)) as im:
        neutral=im.convert("RGB")
    key=bytes.fromhex("5D91AE874A5641CD83EC4C92B5CB1634")
    def prefix(payload):
        return bytes(c^key[i] if i<16 else c for i,c in enumerate(payload))
    a_raw=bytes((i*i+17*i)&255 for i in range(w*h))
    a_zlib=zlib.compress(a_raw)
    a_index=bytes([51]*36+[23,8]*3+[1,8,0xf9,5,7,0xff]+[51]*48)
    a_commands=bytes((0xfd,8,51,0xff,9,0xfe,9,0xfc,0,23,8,1,8,0xf8,0xf9,5,7,0xf8,0xff,
                      0xfd,44,51))
    pal=bytes(c for i in range(256) for c in (i,255-i,(i+17)&255))
    a_mask=reserve(64,{24:pack(w,h,832,64)})+pal+a_commands
    a_palette=bytes((sum(pal[3*i:3*i+3])//3) for i in a_index)
    for version,mask,raw in ((0,b"",None),(1,a_zlib,a_raw),(0,a_mask,a_palette)):
        base=40 if version else 36
        stream=b"AJP\0"+pack(version,0,w,h,base,len(jpg),base+len(jpg) if mask else 0,len(mask))
        if version:stream+=pack(w*h)
        output=neutral.copy()
        if raw is not None:
            output.putalpha(grayscale(raw))
            emit("AJP",".ajp",stream+prefix(jpg)+prefix(mask),output,"zlib Alpha" if version else "调色板 Alpha 与双行回引")
        else:
            emit("AJP",".ajp",stream+prefix(jpg),neutral,"单独 JPEG",jpg,"JPEG")

    for version,width,height,alpha in ((0,11,7,False),(1,11,7,True),(2,12,8,True)):
        im=rgba.crop((0,0,width,height)) if alpha else image.crop((0,0,width,height))
        pixels=im.convert("RGBA").tobytes("raw","BGRA")
        pw=(width+1)&~1;ph=(height+1)&~1
        planes=bytearray(pw*ph*3)
        transparency=bytearray(pw*height)
        for y in range(height):
            for x in range(width):
                at=4*(y*width+x)
                for c in range(4 if alpha else 3):
                    value=pixels[at+c]
                    if x or y:
                        left=pixels[at+c-4] if x else 0
                        up=pixels[at+c-4*width] if y else 0
                        value=((left+up)//2 if x and y else left+up)-value
                    if c<3:planes[c*pw*ph+(y//2)*2*pw+2*x+y%2]=value&255
                    else:transparency[y*pw+x]=value&255
        wid=0x30 if version==0 else 0x38
        rgb=zlib.compress(planes);alp=zlib.compress(transparency) if alpha else b""
        delta=4 if version else 0
        hdr=reserve(wid,{0:b"QNT\0"+pack(version),16+delta:pack(width,height,24),
                         32+delta:pack(len(rgb),len(alp)),**({8:pack(wid)} if version else {})})
        emit("QNT",".qnt",hdr+rgb+alp,im,f"第 {version} 型，奇偶尺寸颜色预测与{'独立透明面' if alpha else '无透明面'}")

    indices=bytes(i%24 for i in range(w*h))
    rgb_palette=[p[:3] for p in colors[:24]]+[(0,0,0)]*232
    solid=Image.new("RGB",(w,h))
    solid.putdata([rgb_palette[v] for v in indices])
    smooth=bytes((i*19)&255 for i in range(w*h))
    rgbx=b"".join(bytes((*p,0)) for p in rgb_palette)
    bgrx=b"".join(bytes((p[2],p[1],p[0],0)) for p in rgb_palette)
    head=half(2,3,w,h)
    emit("GP8",".gp8",head+bgrx+lz(grayscale(indices).transpose(flip).tobytes()),solid,"含 256 色调色板")
    emit("MSK/AI5",".msk",head+lz(grayscale(smooth).transpose(flip).tobytes()),grayscale(smooth),"反向行的灰度蒙版")

    raw16=b""
    img16=Image.new("RGB",(w,h))
    reduced=[]
    for r,g,b,_ in colors:
        r,g,b=r>>3,g>>3,b>>3
        raw16+=half((r<<10)|(g<<5)|b)
        reduced.append(((r<<3)|(r>>2),(g<<3)|(g>>2),(b<<3)|(b>>2)))
    img16.putdata(reduced)
    def reverse_rows(raw,depth):
        pitch=w*depth
        return b"".join(raw[y*pitch:(y+1)*pitch] for y in range(h-1,-1,-1))
    for ext,raw,im,depth in ((".g16",raw16,img16,2),(".g24",bgr,image,3),(".g32",bgra,rgba,4)):
        emit("G24",ext,head+lz(reverse_rows(raw,depth)),im,f"{8*depth} 位负向行")

    for depth in (1,3,4):
        tx=bytearray(reserve(16,{0:b"TX"+half(2,1),6:bytes((depth,))}))
        im=Image.new("RGBA",(512,256))
        rows=[]
        palette=[(*p[:3],p[3]) for p in colors[:24]]+[(0,0,0,0)]*232
        for x in (0,1):
            if depth==1:
                v=5+7*x
                tx.extend(bytes((v,))*65536)
                color=palette[v]
            else:
                r,g,b,a=colors[5+9*x]
                tx.extend(bytes((b,g,r,a))[:depth]*65536)
                color=(r,g,b,a if depth==4 else 255)
            im.paste(color,(x*256,0,(x+1)*256,256))
        if depth==1:tx.extend(b"".join(bytes((b,g,r,a)) for r,g,b,a in palette))
        emit("TX",".tx",tx,im,f"两个 256 像素行块，{depth*8} 位")

    color=(44,117,86,201)
    canvas=Image.new("RGBA",(w,h),color)
    data=bytes((86,117,44,201));tokens=[(1,bytes((v,))) for v in data]
    offset=4
    while offset<4*w*h:
        length=min(18,4*w*h-offset)
        if length<3:
            tokens.extend((1,bytes((data[(offset+i)%4],))) for i in range(length))
        else:
            back=(4078+offset-4)&4095
            tokens.append((0,bytes((back>>4,((back&15)<<4)|(length-3)))))
        offset+=length
    compressed=b""
    for i in range(0,len(tokens),8):
        block=tokens[i:i+8]
        compressed+=bytes((sum(flag<<j for j,(flag,_) in enumerate(block)),))+b"".join(a for _,a in block)
    sur=reserve(32,{0:b"ESUR",8:pack(w,h)})+compressed
    emit("SUR",".sur",sur,canvas,"半字节回引与环绕")
    emit("BTN/SUR",".btn",reserve(56,{0:b"EBTN"+pack(2)})+sur,canvas,"按钮头及内嵌 SUR")

    for stamp in (b"MWP\x10",b"TEYL"):
        emit("MWP",".mwp",stamp+pack(w,h)+bgra,rgba,stamp.decode().strip())
    for depth,raw,im in ((1,smooth,grayscale(smooth)),(3,bgr,image),(4,bgra,rgba)):
        for packed in (False,True):
            plane=reverse_rows(raw,depth)
            emit("IGF",".igf",b"ZEUS"+pack(w,h,len(plane),depth*8|(int(packed)<<31))+(lz(plane) if packed else plane),
                 im,f"{8*depth} 位，"+("压缩" if packed else "原始块"))
    sparse=Image.new("RGBA",(w,h))
    ant=b""
    for row in range(h):
        s=colors[row]
        sparse.putpixel((4,row),s)
        r,g,b,a=s
        ant+=bytes((0,4,a,b,g,r,0,w-5,0,0))
    emit("ANT",".ant",reserve(24,{0:b"ANTI",12:pack(w,h)})+ant,sparse,"行结束及透明跨度")
    restored=reverse_rows(bgra,4)
    planes=b"".join(restored[q::4] for q in range(3))+bytes(255-a for a in restored[3::4])
    emit("FGP",".fgp",b"FAZEX_GRAPHIC_FILE\0"+pack(w,h)+lz(planes),rgba,"倒序四平面与反相 Alpha")

    for version,pixels,im,depth in ((8,indices,solid,1),(24,raw16,img16,2),(32,bgr,image,3)):
        blocks=reserve(0x428,{0:pack(version,0,1,w*depth),32:pack(w,h),40:rgbx})
        emit("GRP/HERB",".grp",blocks+zlib.compress(pixels),im,f"{depth*8} 位，调色板或真彩")
    layers=[bgr[q::3] for q in range(3)]
    flat=[bytearray(plane) for plane in layers]
    commands=b""
    for i,layer in enumerate(flat):
        layer[20:70]=bytes((171-33*i,))*50
        commands+=bytes((20,))+layer[:20]+bytes((100,layer[20],len(layer)-70))+layer[70:]
    im=Image.new("RGB",(w,h))
    im.putdata(list(zip(flat[2],flat[1],flat[0])))
    emit("GP1",".gp1",pack(w,h)+commands,im,"逐通道字面量及长游程")
    encoded_rbm=bytes((0x7e,))+bytes((44,51,87))+half(15,15,15,15,15,14)
    emit("RBM",".rbm",b"RBM\0"+half(0,w,h)+encoded_rbm,Image.new("RGB",(w,h),(87,51,44)),
         "逐像素回引及长游程")

    for i in (1,3):
        emit("YPF/NABE",".ypf",pack(i,w,h,0)+bgr+(bgra[3::4] if i==3 else b""),rgba if i==3 else image,
             "独立透明面" if i==3 else "不透明颜色")
    for tag,packed in ((b"yga\0",False),(b"epf\0",True)):
        emit("YGA","."+tag[:3].decode(),tag+pack(w,h,int(packed),len(bgra),0)+(lz(bgra) if packed else bgra),
             rgba,"EPF 压缩" if packed else "YGA 原图")

    save(Path("反例")/"bad.pq",b"QNT\0"+pack(9,0,0,100,100)+bytes(40))
    save(Path("反例")/"bad.ajp",b"AJP\0"+pack(1,0,w,h,400,100,0,0,0))
    folder=root/"混合封包"
    folder.mkdir(exist_ok=True)
    with zipfile.ZipFile(folder/"pictures.zip","w",zipfile.ZIP_DEFLATED) as f:
        for c in cases:f.write(root/c["source"],c["id"]+"/"+Path(c["source"]).name)
    assert {c["tag"] for c in cases}==set(owners)-{"PNG","JPEG"}
    dump(root/"图片样本.json",cases)


if __name__=="__main__":
    r=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(r)
    else:
        verify(r,Path(sys.argv[3]),sys.argv[4:])
