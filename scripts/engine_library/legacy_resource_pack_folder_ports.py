"""Check resource packs, paired indices and standalone image transforms."""
from itertools import groupby
from pathlib import Path
import struct
import sys
import zipfile
import zlib

from PIL import Image

from compressed_archive_folder_ports import PNG, sha
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import reserve, verify as verify_archives
from legacy_audio_folder_ports import half, pack
from legacy_pack_folder_ports import lzss, xored
from legacy_record_archive_folder_ports import fixed_name
from picture_folder_ports import verify as verify_pictures
from verify_audio_folder_ports import dump, read


def swap(data):
    return bytes(((v&15)<<4)|(v>>4) for v in data)


def fixture_wave(bits,channels,rate,extension=False):
    unit=channels*bits//8
    samples=bytes((i*11+i//7+19)&255 for i in range(128*unit))
    fmt=struct.pack("<HHIIHH",1,channels,rate,rate*unit,unit,bits)
    fmt+=b"\0\0" if extension else b""
    body=b"WAVEfmt "+pack(len(fmt))+fmt+b"data"+pack(len(samples))+samples
    return fmt,samples,b"RIFF"+pack(len(body))+body


def chunk(name,data=b""):
    return struct.pack(">I",len(data))+name+data+struct.pack(">I",zlib.crc32(name+data))


def mng(images):
    sample=images[0]
    return (bytes.fromhex("8a4d4e470d0a1a0a")+chunk(b"MHDR",struct.pack(">IIIIIII",
                sample.width,sample.height,10,0,len(images),0,1))+
            b"".join(chunk(b"FRAM",b"\0")+blob(image)[8:] for image in images)+chunk(b"MEND"))


def imgd(data,center=False):
    tail=b"CNTR"+struct.pack("<ii",-13,4)+b"\0\0" if center else b""
    return b"IMGD"+pack(len(data)+len(tail),0,0)+data+tail


def pkt(version,masked=False):
    w,h=7,4
    n=w*h
    groups=[(3,0),(5,64),(8,171),(n-16,255)]
    mask=bytes(a for length,a in groups for _ in range(length))
    packed=b"".join(bytes((n,v)) for n,v in groups)
    if version==99:
        image=Image.frombytes("L",(w,h),mask).convert("RGBA")
        pixels=b""
        alpha=b"\0"*8+packed
    elif version==10:
        colors=[((i*3+17)&255,(i*7+21)&255,(i*11+91)&255) for i in range(256)]
        indices=bytes((n*13+17)&255 for n in range(n))
        pixels=b"".join(bytes((b,g,r)) for r,g,b in colors)+indices
        image=Image.new("RGBA",(w,h))
        image.putdata([colors[code]+(mask[i] if masked else 255,) for i,code in enumerate(indices)])
        alpha=packed if masked else b""
    else:
        image=Image.new("RGBA",(w,h))
        image.putdata([(i*9+1,i*3+28,i*6+47,mask[i] if masked else 255) for i in range(n)])
        pixels=image.convert("RGB").tobytes("raw","BGR")
        alpha=packed if masked else b""
    header=reserve(48,{0:f"PKT{version:02d}".encode("ascii")+b"\0",20:pack(w,h),
                        32:pack(48,48+len(pixels),int(masked),len(groups))})
    return header+pixels+alpha,image


def ctf(width,height,mask):
    count=width*height
    channels=[bytes((12+i//7)&255 for i in range(count)),
              bytes([183])*count,
              bytes((i*3)&255 for i in range(count))]
    opacity=bytes((i*7+57)&255 for i in range(count)) if mask else b"\xff"*count
    data=b"".join(channels)+(opacity if mask else b"")
    rle=bytearray(reserve(24,{5:b"\x03"}))
    for value,run in groupby(data):
        repeats=sum(1 for _ in run)
        rle+=bytes([value])*min(3,repeats)
        if repeats>=3:
            extra=repeats-3
            if extra<128:rle.append(extra)
            else:rle+=struct.pack(">H",0x8000+extra-128)
    header=reserve(72,{0:b"CTFF",4:half(width,height),12:pack(len(data),count,0,count*2,count*3 if mask else 0),
                       32:b"\x18",34:b"\xff"})
    image=Image.new("RGBA",(width,height))
    image.putdata(list(zip(channels[1],channels[0],channels[2],opacity)))
    return header+lzss(rle),image


def create(root,images):
    archive_types=read(root.parent/"封包第二十五批类型.json")
    picture_types=read(images.parent/"图像第十六批类型.json")
    archive_rows=[]
    picture_rows=[]
    image=Image.new("RGBA",(9,5))
    image.putdata([(15*i&255,45*i&255,93*i&255,(64+11*i)&255) for i in range(45)])
    alternate=image.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
    png=blob(image)
    wave8=fixture_wave(8,1,11025)
    wave16=fixture_wave(16,2,22050)
    wave18=fixture_wave(16,1,16000,True)
    scene=b"line=Example\r\n"

    def picture(tag,leaf,raw,pixels,variant,category=None):
        key=f"resource_{len(picture_rows):02d}"
        folder=Path("文件夹")/key
        source=folder/leaf
        canonical=Path("标准像素")/(key+".png")
        for f,b in [(source,raw),(canonical,blob(pixels))]:
            dest=images/f
            dest.parent.mkdir(parents=True,exist_ok=True)
            dest.write_bytes(b)
        row=dict(id=key,tag=tag,owner=picture_types[tag],source=source.as_posix(),selected=folder.as_posix(),
                 sample="构造文件",sourceSha256=sha(raw),canonical=canonical.as_posix(),canonicalOwner=PNG,
                 expectedPixels=sha(pixels.tobytes()),width=pixels.width,height=pixels.height,entries=1,variant=variant)
        if category:row["expectedCategory"]=category
        picture_rows.append(row)

    picture("MNG","picture.mng",mng([image]),image,"普通 MNG 的首个 PNG 帧")
    picture("IMGD/WAG","picture.png",imgd(png,True),image,"带 CNTR 尾信息的 PNG 载荷")
    picture("IMGD/WAG","picture.png",imgd(png),image,"无附加尾信息的 PNG 载荷")
    native_pkt,computed=pkt(10,True)
    for version,masked in ((10,False),(10,True),(20,False),(20,True),(99,False)):
        raw,pixels=pkt(version,masked)
        mask=version==99
        picture("PKT/DM","picture.msk" if mask else "picture.pkt",raw,pixels,
                f"{version} 型"+("及透明度" if masked else ""),"蒙版" if mask else None)
    for width,height,has_alpha in ((9,5,False),(17,13,True)):
        raw,pixels=ctf(width,height,has_alpha)
        picture("CTF","picture.ctf",raw,pixels,"LZSS 后短游程" if not has_alpha else "长游程、三色分面和 Alpha")

    (images/"混合封包").mkdir(parents=True,exist_ok=True)
    with zipfile.ZipFile(images/"混合封包"/"pictures.zip","w",zipfile.ZIP_DEFLATED) as z:
        for row in picture_rows:
            source=images/row["source"]
            z.write(source,row["id"]+"/"+source.name)
    (images/"反例").mkdir(parents=True,exist_ok=True)
    (images/"反例"/"invalid.mng").write_bytes(mng([image])[:-5])
    dump(images/"图片样本.json",picture_rows)

    def archive(tag,leaf,raw,entries,variant,companions=()):
        key=f"pack_{len(archive_rows):02d}"
        source=f"{key}/{leaf}"
        target=root/"构造输入"/source
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(raw)
        row=dict(id=key,tag=tag,owner=archive_types[tag],source=source,sourceSha256=sha(raw),
                 sample="构造文件",rows=entries,variant=variant)
        if companions:
            row["companionFiles"]=[dict(name=n,sha256=sha(b)) for n,b in companions]
            for name,data in companions:(target.parent/name).write_bytes(data)
        archive_rows.append(row)

    def simple(name,data,category):
        return dict(name=name,sha256=sha(data).upper(),category=category)

    def pixels_ref(name,raw,img,owner=PNG,geometry=None,normalized=None):
        row=dict(name=name,referenceSha256=sha(raw).upper(),category="其他图像",previewOwner=owner,
                 expectedPixels=sha(img.tobytes()),expectedRefPixels=sha(img.tobytes("raw","BGRA")))
        if geometry:row["geometry"]=geometry
        if normalized is not None:row["sha256"]=sha(normalized).upper()
        return row

    raw=mng([image,alternate])
    still=[pixels_ref(f"bundle#{i:02d}.png",blob(frame)[8:],frame,normalized=blob(frame))
           for i,frame in enumerate([image,alternate])]
    archive("MNG/FRAMES","bundle.mng",raw,still,"MHDR、控制块与两个独立 PNG")

    for leaf,names in [("image.dm",[("sprite.pkt",native_pkt,"其他图像"),("normal.png",png,"其他图像")]),
                       ("sound.dm",[("voice_001.wav",wave16[2],"语音"),("scene.txt",scene,"脚本与配置")])]:
        index=bytearray(pack(len(names)))
        payload=bytearray()
        for name,body,_ in names:
            packed=zlib.compress(body)
            index+=fixed_name(name,32)+pack(len(body),len(packed),4+44*len(names)+len(payload))
            payload+=packed
        records=[simple(*item) for item in names]
        if leaf=="image.dm":
            records[0].update(expectedPixels=sha(computed.tobytes()),previewOwner=picture_types["PKT/DM"])
        archive("DM",leaf,index+payload,records,"zlib 载荷，压缩图片或 PCM 和文本")

    names=[("voice_001.wav",wave8[2],"语音"),("image.png",png,"其他图像")]
    mask=("パブロ・ディエゴ・ホセ・フランチスコ・ド・ポール・ジャン・ネボムチェーノ・クリスバン・ "
          "クリスピアノ・ド・ラ・ンチシュ・トリニダット・ルイス・イ・ピカソのシプリアーノ･サンティシマ･"
          "トリニダードは三位一体の事だったりする").encode("cp932")
    table=bytearray()
    payload=bytearray()
    for i,(name,body,_) in enumerate(names):
        wire=b"\0"+bytes(v^(255^mask[j%len(mask)]) for j,v in enumerate(body)) if i==0 else body
        table+=name.encode("cp932").ljust(24,b" ")+pack(len(payload),len(wire))
        payload+=wire
    table=table.ljust(0x40000,b" ")
    archive("PAC/TERIOS","bundle.pac",table+payload,[simple(*r) for r in names],
            "定长目录、明文和循环 CP932 掩码")

    neon=[]
    labels=[("始まり.txt",scene,"脚本与配置"),("image.png",png,"其他图像")]
    at=0
    table=bytearray(pack(len(labels)))
    for name,data,_ in labels:
        raw=name.encode("cp932")
        neon.append(xored(pack(len(data),len(data),0,len(raw))+raw+data,85))
        new=("別"+name).encode("cp932")
        table+=pack(len(data),len(data),0,len(new),at)+xored(new,85)
        at+=len(neon[-1])
    neon.append(bytes([85])*16)
    archive("AR2/NEON","bundle.ar2",b"".join(neon),[simple(*v) for v in labels],"连续目录及全段异或")
    archive("AR2/IDX","bundle.ar2",b"".join(neon),[simple("別"+n,b,c) for n,b,c in labels],
            "验证 IDX 目录后采用其名称和范围，避免等形布局的误匹配",[("bundle.idx",table)])

    def wag_frame(name,img):
        label=name.encode("cp932")
        named=b"FNNE"+pack(len(label)+2)+b"\0\0"+label+b"\0\0"
        part=b"MOZA"+pack(3)+bytes(5)
        return b"DATA"+pack(3)+bytes(2)+named+part+img
    frames=[imgd(png),imgd(blob(alternate),True)]
    files=[wag_frame(n,d) for n,d in zip(["first.png","second.png"],frames)]
    wire=reserve(74,{0:b"IAF_",4:half(0),6:pack(len(files))})
    wire+=swap(pack(82,82+len(files[0]))+b"".join(files))
    items=[pixels_ref(n,d,i,picture_types["IMGD/WAG"],normalized=d) for n,d,i in
           zip(["first.png","second.png"],frames,[image,alternate])]
    archive("WAG/IAF","bundle.wag",wire,items,"编码目录、FNNE 名称、MOZA 表及带尾信息的 IMGD")

    payload=bytearray()
    rows=[]
    for i,(fmt,samples,wav) in enumerate([wave8,wave16]):
        name=f"voice_{i+1}.wav"
        payload+=fixed_name(name,16)+fmt+pack(len(samples))+samples
        rows.append(simple(name,wav,"语音"))
    archive("PCD/NEJII","bundle.pcd",payload,rows,"8 位单声道和 16 位双声道 PCM")

    first_bitmap=image.convert("RGB").convert("RGBA")
    raw=first_bitmap.convert("RGB").tobytes()
    plain=half(*first_bitmap.size)+b"\0"+pack(len(raw))+raw
    transparent=Image.new("RGBA",(4,3))
    expanded=[(0,0,0,0)]*4+[(98,111,177,127)]*8
    transparent.putdata(expanded)
    raw=b"\0\4\x7f\x08"+bytes((98,111,177))*8
    packed=half(*transparent.size)+b"\1"+pack(len(raw))+raw
    rows=[pixels_ref("FIRST.BMP",plain,first_bitmap,geometry=[0,0,*first_bitmap.size]),
          pixels_ref("SECOND.BMP",packed,transparent,geometry=[0,0,*transparent.size])]
    archive("PAK/MINA/BMP","bitmap.pak",b"FIRST.BMP\0"+plain+b"SECOND.BMP\0"+packed,rows,
            "RGB 图像和透明游程图像")

    payload=bytearray()
    rows=[]
    for i,(fmt,data,wave) in enumerate([wave8,wave18]):
        name=f"VOICE_{i+1}.WAV"
        payload+=pack(len(data))+name.encode()+b"\0"+pack(len(fmt))+fmt+data
        rows.append(simple(name,wave,"语音"))
    archive("PAK/MINA/WAV","voice.pak",payload,rows,"16、18 字节 WAV 格式块")

    payload=bytearray()
    rows=[]
    for i,contents in enumerate([(scene[:-2],b"say=one",b"end"),(b"line=two",b"end")]):
        name=f"SCRIPT{i+1}.SCR"
        data=b"".join(bytes([len(line)-1])+half(j+10)+swap(line) for j,line in enumerate(contents))
        payload+=name.encode()+b"\0"+pack(len(data))+data
        rows.append(simple(name,b"\r\n".join(contents)+b"\r\n","脚本与配置"))
    archive("PAK/MINA/SPT","SCRIPT.PAK",payload,rows,"台词行长度与双半字节转码")

    payload=bytearray()
    rows=[]
    for i,(pic,origin) in enumerate([(image,(-3,4)),(alternate,(13,-1))]):
        data=pack(0)+struct.pack("<ii",*origin)+pack(*pic.size)+pic.tobytes("raw","BGRA")
        payload+=data
        rows.append(pixels_ref(f"{i:04d}",data,pic,geometry=[*origin,*pic.size]))
    archive("ABB/RAW","bundle.raw",b"RAW\4"+pack(len(payload))+payload,rows,"BGRA 动画帧和有符号坐标")

    assert {c["tag"] for c in archive_rows}==set(archive_types)
    assert {c["tag"] for c in picture_rows}==set(picture_types)
    dump(root/"构造样本期望.json",archive_rows)


if __name__=="__main__":
    mode,root=sys.argv[1],Path(sys.argv[2])
    if mode=="create":
        create(root,Path(sys.argv[3]))
    elif mode=="verify-archives":
        raise SystemExit(verify_archives(root,Path(sys.argv[3]),sys.argv[4:]))
    else:
        verify_pictures(root,Path(sys.argv[3]),sys.argv[4:])
