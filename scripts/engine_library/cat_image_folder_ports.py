"""Build HG-2 images and frame archives with independently calculated pixels."""
from pathlib import Path
from io import BytesIO
import hashlib
import sys
import zlib
import zipfile

from PIL import Image

from legacy_archive_folder_ports import reserve, verify as verify_archive
from legacy_audio_folder_ports import pack, half
from picture_folder_ports import verify as verify_pictures
from verify_audio_folder_ports import read, dump


def delta_payload(raw,w,h,channels):
    pitch=w*channels
    aligned=(len(raw)+3)&~3
    delta=[0]*aligned
    for i,b in enumerate(raw):
        previous=i-pitch if i>=pitch else i-channels
        delta[i]=(b-(raw[previous] if previous>=0 else 0))&255
    zig=[v<<1 if v<128 else ((255-v)<<1)|1 for v in delta]
    planes=bytearray()
    for top in (6,4,2,0):
        for at in range(0,aligned,4):
            planes.append(sum(((zig[at+j]>>top)&3)<<(2*j) for j in range(4)))
    def gamma(value):
        bits=f"{value:b}"
        return "0"*(len(bits)-1)+bits
    bitstring="1"+gamma(aligned)+gamma(aligned)
    commands=bytes(sum((bit=="1")<<i for i,bit in enumerate(bitstring[at:at+8]))
                   for at in range(0,len(bitstring),8))
    rawzip=zlib.compress(planes);ctlzip=zlib.compress(commands)
    return pack(len(rawzip),len(planes),len(ctlzip),len(commands)),rawzip+ctlzip


def frame(ver,channels,step,quantization=0):
    w,h=5,3
    generated=[((23+step+19*i)&255,(2+8*i+step*3)&255,(34+29*i+step)&255,(151+7*i)&255) for i in range(w*h)]
    im=Image.new("RGBA",(w,h))
    if quantization:
        mask=(1<<quantization)-1
        generated=[(r&mask,g&mask,b&mask,a) for r,g,b,a in generated]
    if channels==3:generated=[(r,g,b,255) for r,g,b,_ in generated]
    im.putdata(generated)
    source=im.transpose(Image.Transpose.FLIP_TOP_BOTTOM) if ver>0x10 else im
    if ver<=0x10 and channels==4:
        source=source.copy()
        source.putalpha(source.getchannel("A").point(lambda x:255-x))
    if channels==3:source=source.convert("RGB")
    if quantization:
        im.putdata([(r*255//mask,g*255//mask,b*255//mask,a) for r,g,b,a in generated])
    raw=source.tobytes("raw","BGR" if channels==3 else "BGRA")
    sizes,data=delta_payload(raw,w,h,channels)
    width=0x24 if ver==0x10 else 0x44 if ver==0x20 else 0x4c
    headers={0:pack(w,h)+half(8*channels,quantization),20:sizes}
    if width>=0x44:headers[44]=pack(w+4,h+2,2,1)
    return bytes(reserve(width,headers)+data),im


def stem(ver):
    return b"HG-2"+pack(12,ver)


def build_cases(picture_root,archive_root):
    owners=read(picture_root.parent/"HG2类型.json")
    images=[]
    cases=[]
    def put(root,path,data):
        p=root/path;p.parent.mkdir(parents=True,exist_ok=True);p.write_bytes(data)
    def sha(v):return hashlib.sha256(v).hexdigest()
    for ver,channels,q in ((0x10,3,0),(0x10,4,5),(0x20,3,0),(0x20,4,0),(0x25,4,0)):
        processed,image=frame(ver,channels,13,q)
        key=f"HG2_{len(images)+1:02d}"
        folder=Path("逐项输入")/key
        path=folder/"sample.hg2"
        canonical=Path("颜色凭据")/(key+".png")
        blob=stem(ver)+processed
        buffer=BytesIO();image.save(buffer,format="PNG")
        put(picture_root,path,blob)
        put(picture_root,canonical,buffer.getvalue())
        images.append(dict(id=key,tag="HG2",owner=owners["ImageFormat"],source=path.as_posix(),
                           selected=folder.as_posix(),sample="构造文件",sourceSha256=sha(blob),
                           canonical=canonical.as_posix(),canonicalOwner="GameRes|GameRes.PngFormat",
                           expectedPixels=sha(image.tobytes()),width=image.width,height=image.height,
                           entries=1,variant=f"单图 0x{ver:X}，{8*channels} 位"))
    dump(picture_root/"图片样本.json",images)
    mixed=picture_root/"混合封包"
    mixed.mkdir(parents=True,exist_ok=True)
    with zipfile.ZipFile(mixed/"pictures.zip","w",zipfile.ZIP_DEFLATED) as z:
        for row in images:
            z.write(picture_root/row["source"],row["id"]+"/sample.hg2")
    put(picture_root,"反例/short.hg2",stem(0x20)+bytes(40))

    for length in (2,3):
        entries=[]
        payload=bytearray(stem(0x25))
        for i in range(length):
            depth=3 if i%2 else 4
            raw,im=frame(0,depth,i*19)
            body=bytearray(raw)
            if i+1<length:body[64:68]=pack(len(body))
            payload+=body
            entries.append(dict(name=f"frames#{i:04d}",sha256=sha(body).upper(),category="其他图像",
                                expectedPixels=sha(im.tobytes()),expectedRefPixels=sha(im.tobytes("raw","BGRA")),
                                previewOwner=owners["ImageFormat"]))
        key=f"catframes{length}"
        path=f"{key}/frames.hg2"
        put(archive_root/"构造输入",path,payload)
        cases.append(dict(id=key,source=path,tag="HG2",owner=owners["ArchiveFormat"],sample="构造文件",
                          sourceSha256=sha(payload),variant=f"{length} 帧，各行按真实跨度还原",rows=entries))
    dump(archive_root/"构造样本期望.json",cases)


if __name__=="__main__":
    mode=sys.argv[1]
    p=Path(sys.argv[2])
    q=Path(sys.argv[3])
    if mode=="create":
        build_cases(p,q)
    elif mode=="verify-pictures":
        verify_pictures(p,q,sys.argv[4:])
    else:
        raise SystemExit(verify_archive(p,q,sys.argv[4:],mode=="recheck"))
