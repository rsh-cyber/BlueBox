"""Verify console texture and Vitamin picture layouts from ordinary folder selection."""
from pathlib import Path
import base64
import io
import struct
import sys
import zipfile

from PIL import Image

from legacy_archive_folder_ports import pack, reserve
from legacy_audio_folder_ports import half, lzss
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read

def rgba(size, colors):
    image=Image.new("RGBA",size)
    image.putdata(colors)
    return image

def png(image):
    data=io.BytesIO()
    image.save(data,format="PNG")
    return data.getvalue()

def sha(data):
    import hashlib
    return hashlib.sha256(data).hexdigest()

def expand5(n):
    return (n<<3)|(n>>2)

def expand6(n):
    return (n<<2)|(n>>4)

def bytes_of(rows):
    return b"".join(bytes(row) for row in rows)

def build(root):
    owners=read(root.parent/"图像第二十七批类型.json")
    keys=read(root.parent/"CRZ参考参数.json")
    cases=[]
    def write(path,data):
        out=root/path
        out.parent.mkdir(parents=True,exist_ok=True)
        out.write_bytes(data)

    def emit(tag,extension,content,image,note):
        identifier=f"console_{len(cases):02d}"
        folder=Path("文件夹")/identifier
        source=folder/("frame"+extension)
        expected=Path("预期像素")/(identifier+".png")
        write(source,content)
        write(expected,png(image))
        cases.append(dict(id=identifier,tag=tag,owner=owners[tag],selected=folder.as_posix(),
            source=source.as_posix(),canonical=expected.as_posix(),canonicalOwner="GameRes|GameRes.PngFormat",
            expectedPixels=sha(image.tobytes()),width=image.width,height=image.height,
            variant=note,sourceSha256=sha(content),sample="构造文件",origin=None,entries=1))

    dim=(5,3)
    n=dim[0]*dim[1]
    palette=[(i*9%256,i*17%256,i*11%256,255-i%173) for i in range(256)]
    linear=[(min(253,7*i+15),i*11%255,i*37%255,50+i*6) for i in range(n)]
    pix555=[(i*3%32,i*7%32,i*11%32) for i in range(n)]
    # Distinct output across all four groups of a 32-color bank and several banks.
    indexes=[(i*19+1)%256 for i in range(n)]

    def tm2(type_id,body,pal_data=b""):
        return reserve(64,{0:b"TIM2\x04\0"+half(1),16:pack(48+len(body)+len(pal_data),
                len(pal_data),len(body)),28:half(48,len(pal_data)//4),
                32:bytes((0,1,0,type_id)),36:half(*dim)})+body+pal_data

    color16=b"".join(half((r<<10)|(g<<5)|b) for r,g,b in pix555)
    expected16=rgba(dim,[(expand5(r),expand5(g),expand5(b),255) for r,g,b in pix555])
    emit("TIM2",".tm2",tm2(1,color16),expected16,"16 位原样 BGR555")
    emit("TIM2",".ext",tm2(2,bytes_of(x[:3] for x in linear)),
         rgba(dim,[(*p[:3],255) for p in linear]),"24 位 RGB 及第二种扩展名")
    emit("TIM2",".tm2",tm2(3,bytes_of(linear)),rgba(dim,[(*p[:3],min(p[3]*2,255)) for p in linear]),"32 位颜色与 PS2 透明度转换")
    switched=[palette[(i&~31)+[0,16,8,24][(i>>3)&3]+(i&7)] for i in range(256)]
    emit("TIM2",".tm2",tm2(5,bytes(indexes),bytes_of(palette)),rgba(dim,[(*switched[i][:3],min(switched[i][3]*2,255)) for i in indexes]),
         "8 位色表跨度、32 色银行和透明度")

    def gxt(width,height):
        xblocks,yblocks=width//4,height//4
        cols=[(255,0,0),(0,255,0),(0,0,255),(255,255,0),(0,255,255),(255,0,255),(0,0,0),(255,255,255)]
        alphas=[255,230,211,190,165,128,72,45]
        colour_words=[0xf800,0x07e0,0x001f,0xffe0,0x07ff,0xf81f,0,0xffff]
        def block(i):
            return bytes([alphas[i],0])+bytes(6)+half(colour_words[i],0)+pack(0)
        expected = Image.new("RGBA",(width,height))
        stored=[]
        # Tile order proceeds in four-block groups, walking the short axis first.
        for base in range(2):
            for local,(x,y) in enumerate(((0,0),(0,1),(1,0),(1,1))):
                index=base*4+local
                x+=2*base if xblocks>yblocks else 0
                y+=2*base if yblocks>xblocks else 0
                expected.paste((*cols[index],alphas[index]),(x*4,y*4,x*4+4,y*4+4))
                stored.append(block(index))
        data=b"".join(stored)
        return reserve(64,{0:b"GXT\0",4:pack(0x10000003,1,64,128),32:pack(64,128,0xffffffff,0,0,0x87000000),
                            56:half(width,height)})+data,expected

    for width,height in ((16,8),(8,16)):
        wire,image=gxt(width,height)
        emit("GXT",".gxt",wire,image,f"{width}×{height} UBC3 非方形块顺序及透明度")

    def storage(raw,dim,depth,packed):
        w,h=dim
        tight=w*depth
        backwards=b"".join(raw[y*tight:(y+1)*tight] for y in range(h-1,-1,-1))
        if packed:
            # A literal that straddles rows followed by a repeat and another literal.
            need=2*depth
            at=backwards.find(backwards[3*depth:4*depth]*2,3*depth)
            if at<0 or at%depth:
                return bytes([w*h])+backwards
            assert at>=depth
            return bytes([at//depth])+backwards[:at]+bytes([0x82])+backwards[at:at+depth]+bytes([(len(backwards)-at-need)//depth])+backwards[at+need:]
        pitch=(tight+3)&~3
        return b"".join(backwards[i:i+tight]+bytes(pitch-tight) for i in range(0,len(backwards),tight))

    def sbi(dim,depth,raw,packed,palette_data=b""):
        data=storage(raw,dim,depth,packed)
        little=reserve(32,{0:b"SBI\n\x01\0"+bytes([depth*8]),7:half(*dim),
                           11:pack(32+len(palette_data)+len(data)),15:bytes([not palette_data,packed])})
        return little+palette_data+data

    colors8=[(i*11)%256 for i in range(n)]
    colors8[-1]=colors8[-2]
    colors8[-4]=colors8[-5]
    palette_rgb=bytes_of(p[:3] for p in palette)
    colors16=[(r,(i*13)%64,b) for i,(r,_,b) in enumerate(pix555)]
    bgr565=b"".join(half((r<<11)|(g<<5)|b) for r,g,b in colors16)
    samples=[
        (1,bytes(colors8),b"",[(g,g,g,255) for g in colors8],"灰阶"),
        (1,bytes(colors8),palette_rgb,[(*palette[i][:3],255) for i in colors8],"RGB 调色板"),
        (2,bgr565,b"",[(expand5(r),expand6(g),expand5(b),255) for r,g,b in colors16],"565 直色"),
        (3,bytes_of((b,g,r) for r,g,b,_ in linear),b"",[(*p[:3],255) for p in linear],"BGR"),
        (4,bytes_of((b,g,r,11) for r,g,b,_ in linear),b"",[(*p[:3],255) for p in linear],"BGRX"),
    ]
    for depth,body,colors,pixels,label in samples:
        for packed in (False,True):
            emit("SBI",".cmp",sbi(dim,depth,body,packed,colors),rgba(dim,pixels),
                 "SBI 倒序 "+label+(" 字面与重复游程" if packed else " 四字节行距"))
    dim2=(6,2)
    bs=dim2[0]*dim2[1]
    alpha=[8,9,4,7,4,7,2,11,0,1,15,6]
    assert len(alpha)==bs
    alpha_bytes=bytes(a+(b<<4) for a,b in zip(alpha[::2],alpha[1::2]))
    assert alpha_bytes[1]==alpha_bytes[2]
    arle=b"\x01"+alpha_bytes[:1]+b"\x82"+alpha_bytes[1:2]+b"\x03"+alpha_bytes[3:]
    for depth,body,color,pixels,label in samples[1:]:
        base=sbi(dim2,depth,body[:bs*depth],depth<4,color)
        header=reserve(24,{0:b"MFC\n\x01\0\x01\x04",12:pack(24+len(arle))})
        want=rgba(dim2,[(*p[:3],alpha[i]*17) for i,p in enumerate(pixels[:bs])])
        emit("MFC",".mfc",header+arle+base,want,"独立四位透明度压缩及 SBI "+label)

    for i,(title,b64) in enumerate(keys.items()):
        word=title.encode("ascii")+b"\0"
        mask=base64.b64decode(b64)
        seed=bytes((j*37+9+i)%256 for j in range(16))
        fields=reserve(36,{4:pack(dim[0]),16:pack(dim[1]),24:pack(i*4)})
        encoded=bytes(v^mask[j]^seed[j%16] for j,v in enumerate(fields))
        raw=word+seed+encoded+bytes(i*4)+color16
        prefix=b"SZDD\x88\xf0\x27\x33A\0"+pack(len(raw))
        emit("CRZ",".crz",prefix+lzss(raw),expected16,"已登记参数 "+str(i+1)+" 与原始 BGR555")

    assert set(owners)=={c["tag"] for c in cases}
    mixed=root/"混合封包"
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/"pictures.zip","w",zipfile.ZIP_DEFLATED) as archive:
        for c in cases:
            source=root/c["source"]
            archive.write(source,c["id"]+"/"+source.name)
    invalid=b"TIM2"+bytes(70)
    write(Path("反例")/"invalid.tm2",invalid)
    dump(root/"图片样本.json",cases)

if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        build(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
