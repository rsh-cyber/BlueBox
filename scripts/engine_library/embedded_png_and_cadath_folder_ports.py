"""Verify Cadath planar color and the CWP/BIP embedding of PNG pixels."""
from pathlib import Path
import io
import struct
import sys
import zipfile
import zlib
from PIL import Image

from legacy_archive_folder_ports import pack, reserve
from legacy_audio_folder_ports import half
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read, digest

def png(image):
    stream=io.BytesIO()
    image.save(stream,format="PNG")
    return stream.getvalue()

def rgb(size,layout):
    image=Image.new("RGBA",size)
    image.putdata(layout)
    return image

def cadath_wire(raw):
    seed=0x3977141b
    state=seed
    out=bytearray(raw)
    for at in range(0,len(out),4):
        state=((state<<3)|(state>>29))&0xffffffff
        key=state.to_bytes(4,"little")
        for i in range(min(4,len(out)-at)):out[at+i]^=key[i]
        state=(state+seed)&0xffffffff
    return out

def cadath_rle(raw):
    body=bytearray(pack(len(raw)))
    at=0
    prior=0
    while at<len(raw):
        b=raw[at]
        body.append(b)
        at+=1
        if prior==b:
            count=0
            while at+count<len(raw) and count<255 and raw[at+count]==b:count+=1
            body.append(count)
            at+=count
        prior=b
    return body

def create(root):
    owners=read(root.parent/"图像第二十八批类型.json")
    cases=[]
    def emit(tag,ext,source,expected,note):
        label=f"embedded_{len(cases):02d}"
        folder=Path("文件夹")/label
        src=folder/("image"+ext)
        ref=Path("像素")/(label+".png")
        for path,data in [(src,source),(ref,png(expected))]:
            p=root/path
            p.parent.mkdir(parents=True,exist_ok=True)
            p.write_bytes(data)
        mem=expected.convert("RGBA").tobytes()
        import hashlib
        cases.append(dict(id=label,tag=tag,owner=owners[tag],selected=folder.as_posix(),source=src.as_posix(),
            canonical=ref.as_posix(),canonicalOwner="GameRes|GameRes.PngFormat",width=expected.width,height=expected.height,
            expectedPixels=hashlib.sha256(mem).hexdigest(),sourceSha256=digest(root/src),
            variant=note,sample="构造文件",origin=None,entries=1))

    dim=(7,3)
    count=dim[0]*dim[1]
    colors=bytes(c for i in range(count) for c in (i*17%256,0 if i<5 else i*13%256,37 if i<5 else i*5%256,227-i*5))
    for depth in (3,4):
        for method in (1,2,3):
            header=b"CGF\x1a"+bytes([method,depth*8])+half(*dim)
            data=bytearray(header)
            for channel in range(depth):
                b=colors[channel::4]
                if method==2:packed=cadath_rle(b)
                else:
                    encoded=b if method==1 else bytes(x^y for x,y in zip(b,bytes([0])+b))
                    packed=pack(count)+zlib.compress(encoded)
                    if method==1:packed=cadath_wire(packed)
                data+=pack(len(packed))+packed
            target=rgb(dim,[(colors[i+2],colors[i+1],colors[i],colors[i+3] if depth==4 else 255)
                        for i in range(0,len(colors),4)])
            emit("CGF/CADATH",".cgf",bytes(data),target,f"{method} 型、{8*depth} 位逐通道读取")

    source=rgb((6,4),[(i*3, i*7, 255-i*8, 123+i*5) for i in range(24)])
    for key,ext,mode in ((b"CWDP",".cwp","RGBA"),(b"AMNP",".amp","RGB")):
        raw=png(source.convert(mode))
        p=raw.index(b"IDAT")
        assert p==37 and raw[-8:-4]==b"IEND"
        stored=key+raw[16:33]+raw[p-4:p]+raw[p+4:-12]+bytes(1)
        target=rgb(source.size,[(b,g,r,255) for r,g,b,a in source.getdata()])
        emit("CWP",ext,stored,target,f"{key.decode()} 包头、PNG 像素流及通道交换")

    def tile(img,alpha,dx,dy):
        raw=png(img)
        head=reserve(0x7c,{0:b"PNGFILE2",0x18:pack(0x7c+len(raw)),
                            0x68:struct.pack("<iii",alpha,dx,dy)})
        return head+raw

    for form in (5,10):
        first=rgb((3,2),[(11,128,49,17),(13,27,241,40),(32,29,118,96),
                         (62,168,99,111),(88,19,107,128),(54,213,167,240)])
        second=Image.new("RGB",(2,2),(12,22,247))
        shapes=[(0,0,4,3),(4,2,2,2)]
        payloads=[tile(first,1,1,1),tile(second,0,0,0)]
        index_at=4*form
        data_at=index_at+12+28*len(shapes)
        top=reserve(index_at,{0:pack(form,index_at),index_at-4:pack(data_at-8)})
        index=half(len(shapes),0)+pack(0)+half(4,3)
        payload=bytearray()
        for (x,y,w,h),raw in zip(shapes,payloads):
            index+=bytes(8)+half(x,y,w,h)+bytes(8)+pack(len(payload))
            payload+=raw
        canvas=Image.new("RGBA",(6,4))
        canvas.paste(rgb(first.size,[(b,g,r,min(255,a*255//128)) for r,g,b,a in first.getdata()]),(1,1))
        canvas.paste(Image.new("RGBA",second.size,(247,22,12,255)),(4,2))
        emit("BIP",".bip",top+index+payload,canvas,f"{form} 型索引、双片 PNG、来源坐标和 Alpha")

    assert set(owners)=={c["tag"] for c in cases}
    mixed=root/"混合封包"
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/"pictures.zip","w",zipfile.ZIP_DEFLATED) as archive:
        for case in cases:
            source=root/case["source"]
            archive.write(source,case["id"]+"/"+source.name)
    bad=root/"反例"
    bad.mkdir(exist_ok=True)
    (bad/"short.cwp").write_bytes(b"CWDP"+bytes(27))
    (bad/"truncated.bip").write_bytes(pack(5,20,0,0,29,1,0,3))
    dump(root/"图片样本.json",cases)

if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
