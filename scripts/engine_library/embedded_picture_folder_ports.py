"""Exercise proprietary image payloads in their loose and packaged forms."""
from io import BytesIO
from pathlib import Path
import hashlib
import struct
import sys
import zipfile

from PIL import Image
from additional_picture_folder_ports import bitbytes
from legacy_audio_folder_ports import half,pack
from picture_folder_ports import verify
from verify_audio_folder_ports import dump,read


def create(root,archive_root):
    root.mkdir(parents=True,exist_ok=True)
    archive_root.mkdir(parents=True,exist_ok=True)
    owners=read(root.parent/"图像第三批类型.json")
    mask=bytes.fromhex((root.parent/"G00JPEG固定格式表.txt").read_text("utf8"))
    cases=[]
    w,h=12,8
    pixels=[((i*3+17)&255,(i*33+3)&255,(i*79+4)&255) for i in range(w*h)]
    image=Image.new("RGB",(w,h))
    image.putdata(pixels)
    alpha=Image.new("L",(w,h))
    alpha.putdata([(i*13+2)&255 for i in range(w*h)])
    rgba=image.copy()
    rgba.putalpha(alpha)

    def as_fmt(im,fmt="PNG"):
        target=BytesIO()
        im.save(target,fmt)
        return target.getvalue()

    def save(relative,data):
        p=root/relative
        p.parent.mkdir(parents=True,exist_ok=True)
        p.write_bytes(data)

    def emit(tag,extension,raw,im=image,target=None,fmt="PNG",variant=""):
        key=tag.replace("/","_")+"_"+str(len(cases)+1)
        folder=Path("逐项输入")/key
        path=folder/("picture"+extension)
        canonical=Path("已知图像")/(key+"."+fmt.lower())
        body=as_fmt(im,fmt) if target is None else target
        save(path,raw)
        save(canonical,body)
        with Image.open(BytesIO(body)) as probe:
            want=hashlib.sha256(probe.convert("RGBA").tobytes()).hexdigest()
        row=dict(id=key,tag=tag,owner=owners[tag],source=path.as_posix(),selected=folder.as_posix(),variant=variant,
                 sample="构造文件",sourceSha256=hashlib.sha256(raw).hexdigest(),canonical=canonical.as_posix(),
                 canonicalOwner=owners[fmt],width=w,height=h,expectedPixels=want,entries=1)
        cases.append(row)
        return row

    jpeg=as_fmt(image,"JPEG")
    v=b"\x03"+half(w,h)+bytes(c^mask[i%len(mask)] for i,c in enumerate(jpeg))
    emit("G00/JPEG",".g00",v,target=jpeg,fmt="JPEG",variant="第 3 型，Siglus 固定格式字节")
    block=b"RPGMV\0\0\0\0\x03\x01\0\0\0\0\0"
    source=as_fmt(rgba)
    fixed=bytes.fromhex("39dd15b2e86a88205ebf81015f72026e")
    case=emit("RPGMVP",".rpgmvp",block+bytes(c^fixed[i] for i,c in enumerate(source[:16]))+source[16:],rgba,
              variant="带游戏目录 System.json 的 PNG 载荷")
    save(Path(case["selected"])/"data"/"System.json",('{"encryptionKey":"'+fixed.hex()+'"}').encode("utf8"))

    td=Image.Transpose.FLIP_TOP_BOTTOM
    keys=[]
    for version,has_alpha in ((1,False),(1,True),(2,False),(2,True)):
        base=image.transpose(td) if version==2 else image
        mate=alpha.transpose(td) if version==2 else alpha
        raw=as_fmt(base)
        a=as_fmt(mate) if has_alpha else b""
        def bits(data):
            modified=bytearray(data)
            for at in range(min(25,len(data)) if version==2 else len(data)//5):
                modified[at]^=(len(data)*int(version==2)+at)&255
            return modified
        contents=b"MICO" + b"CG01"+pack(len(raw),len(a))+bits(raw)+bits(a)
        keys.append(emit("MG2",".mg2",contents,rgba if has_alpha else image,variant=f"第 {version} 型"+("带灰度 alpha" if has_alpha else "")))

    planar=Image.new("RGBA",(w,h))
    groups=[(*pixels[i//3],(25+i//3*13)%255+1) for i in range(w*h)]
    planar.putdata(groups)
    raw=planar.tobytes("raw","BGRA")
    data=b""
    for plane in (2,0):
        words=[struct.unpack_from("<H",raw,4*i+plane)[0]^(0xff00 if plane else 0) for i in range(w*h)]
        palette=list(dict.fromkeys(words))
        codes={v:i for i,v in enumerate(palette)}
        chunks=[]
        offset=0
        while offset<len(words):
            word=words[offset]
            run=1
            while run<17 and offset+run<len(words) and words[offset+run]==word:run+=1
            if run>1:chunks.append("000"+f"{run-2:04b}")
            i=codes[word]
            n=max(0,i.bit_length()-1)
            chunks.append(f"{n+1:03b}"+(f"{i:01b}" if n==0 else f"{i^(1<<n):0{n}b}"))
            offset+=run
        body=bitbytes("".join(chunks))
        data+=pack(w*h*2,len(body))+half(len(palette),7)+half(*palette)+body
    emit("WCG",".wcg",b"WG\x71\x02\x20\0\0\x40"+pack(w,h)+data,planar,variant="双平面，重复项及 Alpha")

    palette=[pixels[i*2] for i in range(12)]
    indexed=Image.new("RGB",(w,h))
    indices=bytes((i*7)%12 for i in range(w*h))
    indexed.putdata([palette[i] for i in indices])
    planar_colors=bytes(c for a in palette for c in a)
    def straight(data):
        return b"".join(bytes((len(data[i:i+64])-1,))+data[i:i+64] for i in range(0,len(data),64))
    def meta(sign,unpacked_size):
        return sign+half(1,2,w,h)+pack(unpacked_size)
    raw=Image.frombytes("L",(w,h),indices).transpose(td).tobytes()
    index_payload=straight(raw)
    emit("CB",".cb",meta(b"CB"+half(len(palette)),len(index_payload))+planar_colors+index_payload,indexed,
         variant="RGB 调色板及索引")
    bgr=image.transpose(td).tobytes("raw","BGR")
    direct=straight(bgr)
    emit("CF",".cts",meta(b"CF\0\0",len(direct))+direct,variant="BGR24")
    bgra=rgba.transpose(td).tobytes("raw","BGRA")
    both=straight(bgra)
    emit("CX",".cx",meta(b"CX\0\0",len(both))+both,rgba,variant="原版图像头与 BGRA32")
    avalues=bytes((i*7)%120 for i in range(w*h))
    target=image.copy()
    target.putalpha(Image.frombytes("L",(w,h),bytes(255-min(c*255//100,255) for c in avalues)))
    encoded_mask=straight(Image.frombytes("L",(w,h),avalues).transpose(td).tobytes())
    emit("CT",".ct",meta(b"CT\0\0",len(direct))+direct+pack(len(encoded_mask))+encoded_mask,target,
         variant="原版图像头及独立反向 alpha 面")

    mixed=root/"混合封包"
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/"pictures.zip","w",zipfile.ZIP_DEFLATED) as out:
        for c in cases:out.write(root/c["source"],c["id"]+"/"+Path(c["source"]).name)
    save(Path("反例")/"bad.mg2",b"MICO" + b"CG01"+pack(1298,210)+bytes(12))
    save(Path("反例")/"bad.wcg",b"WG\x71\x02\x20\0\0\x40"+pack(w,h)+bytes(20))
    save(Path("反例")/"bad.cb",meta(b"CB"+half(8),32)+bytes(27)+b"\x7f")
    assert set(owners)-{"PNG","JPEG","BMP"}=={c["tag"] for c in cases}
    dump(root/"图片样本.json",cases)

    selected=[keys[i] for i in (1,2)]
    bodies=[(root/c["source"]).read_bytes() for c in selected]
    start=12+12*len(bodies)
    rows=pack(0,len(bodies[0]),0,len(bodies[0]),len(bodies[1]),0)
    blob=pack(start-12,len(bodies),0)+rows+b"".join(bodies)
    folder=archive_root/"构造输入"/"am2"
    folder.mkdir(parents=True,exist_ok=True)
    p=folder/"images.am2"
    p.write_bytes(blob)
    wanted=[]
    for i,(raw,case) in enumerate(zip(bodies,selected)):
        wanted.append(dict(name=f"images#{i:04d}.MG2",sha256=hashlib.sha256(raw).hexdigest().upper(),
                           category="其他图像",expectedPixels=case["expectedPixels"],previewOwner=case["owner"]))
    dump(archive_root/"构造样本期望.json",[dict(id="am2",source="am2/images.am2",tag="AM2",
         owner="ArcFormats|GameRes.Formats.Valkyria.Am2Opener",sample="构造文件",variant="两种 MG2 变体",
         sourceSha256=hashlib.sha256(blob).hexdigest(),rows=wanted)])


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(root,Path(sys.argv[3]))
    else:
        verify(root,Path(sys.argv[3]),sys.argv[4:])
