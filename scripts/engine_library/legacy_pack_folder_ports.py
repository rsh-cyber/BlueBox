"""Construct archives with independent expected paths, PCM, text and pixels."""
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import json
import struct
import subprocess
import sys

from PIL import Image

from additional_archive_payload_folder_ports import make_wav
from classic_raster_folder_ports import msb
from legacy_archive_folder_ports import reserve, verify
from legacy_audio_folder_ports import half, pack
from verify_audio_folder_ports import dump, read


def xored(data,key):
    return bytes(value^key for value in data)


def nibble(data):
    return bytes((value>>4)|((value<<4)&255) for value in data)


def lzss(data):
    return b"".join(bytes(((1<<len(data[i:i+8]))-1,))+data[i:i+8] for i in range(0,len(data),8))


def lsb(commands):
    buffer=0
    consumed=0
    output=bytearray()
    for value,width in commands:
        buffer|=value<<consumed
        consumed+=width
        while consumed>=8:
            output.append(buffer&255)
            buffer>>=8
            consumed-=8
    if consumed:output.append(buffer)
    return bytes(output)


def create(root, ffmpeg, broom):
    owners=read(root.parent/"封包第二十批类型.json")
    ags=read(root.parent/"封包第二十批AGS参数.json")
    table=broom.read_bytes()
    cases=[]
    voice=make_wav(1,16000)
    script=b"speaker=Test\r\nsample line\r\n"
    picture=Image.new("RGBA",(8,5))
    picture.putdata([(i*27&255,i*43&255,i*51&255,(i*13+55)&255) for i in range(40)])
    out=BytesIO();picture.save(out,"PNG")
    image=out.getvalue()
    ogg=subprocess.run([str(ffmpeg),"-nostdin","-hide_banner","-loglevel","error","-i","pipe:0","-c:a","libvorbis",
                        "-f","ogg","pipe:1"],input=voice,capture_output=True,check=True,timeout=20).stdout
    assert ogg[26:35]==b"\x01\x1e\x01vorbis"
    wav=("voice_001.wav",voice,"语音")
    pic=("frame.png",image,"其他图像")
    cfg=("event.txt",script,"脚本与配置")
    resources=[wav,pic,cfg]

    def path(name,width):
        data=name.encode("cp932")
        assert len(data)<width
        return data.ljust(width,b"\0")

    def sha(data):
        return sha256(data).hexdigest().upper()

    def row(n,b,k):
        return dict(name=n,sha256=sha(b),category=k)

    def case(tag,leaf,blob,rows,variant,companions=(),scheme=None):
        key=f"pack_{len(cases)+1:02d}"
        folder=root/"构造输入"/key
        folder.mkdir(parents=True,exist_ok=True)
        (folder/leaf).write_bytes(blob)
        rec=dict(id=key,tag=tag,owner=owners[tag],source=f"{key}/{leaf}",sourceSha256=sha(blob).lower(),
                 sample="构造文件",variant=variant,rows=[x if isinstance(x,dict) else row(*x) for x in rows])
        if companions:
            rec["companionFiles"]=[dict(name=n,sha256=sha(b).lower()) for n,b in companions]
            for n,b in companions:(folder/n).write_bytes(b)
        if scheme:rec["referenceScheme"]=scheme
        cases.append(rec)

    for masked in (False,True):
        records=[wav,("scene.dsf",script,"脚本与配置"),pic]
        head=reserve(72,{0:b"PackPlus" if masked else b"PackOnly",64:pack(len(records))})
        at=72+144*len(records)+27
        index=bytearray()
        payload=bytearray()
        for n,b,_ in records:
            index+=path(n,128)+struct.pack("<QII",at,len(b),0)
            payload+=xored(b,255) if masked else b
            at+=len(b)
        case("PD","bundle.pd",head+index+bytes(27)+payload,records,
             "PackPlus 逐条掩码和 64 位偏移" if masked else "PackOnly 与保留字节")

    records=[("voice_001.ogg",ogg,"语音"),("scene.def",script,"脚本与配置"),pic]
    header=reserve(32,{0:b"FlyingShinePDFile\0",18:half(0x8510),20:b"\x3a",28:pack(len(records))})
    offset=32+48*len(records)
    body=bytearray()
    index=bytearray()
    for i,(n,b,_) in enumerate(records):
        value=0x198+i*17
        encrypted=(b[:26]+b"\x03"+b[27:]) if i==0 else xored(b,0xf1) if i==1 else b
        index+=xored(path(n,36)+pack(value,value+offset,len(encrypted)+value),0x3a)
        body+=encrypted;offset+=len(encrypted)
    case("PD/2","bundle.pd",header+index+body,records,"掩码索引、条目偏移换算、脚本及 Vorbis 页头")

    def ags_case(leaf,seed,step,scheme):
        n=len(resources);start=6+24*n;data=bytearray();head=bytearray(b"pack"+half(n))
        for name,plain,_ in resources:
            head+=path(name,16)+pack(start,len(plain))
            data+=bytes(value^((seed+i*step)&255) for i,value in enumerate(plain))
            start+=len(plain)
        case("DAT/AGS",leaf,head+data,resources,"用 RIFF/PNG 消除目录方案歧义" if scheme else "独立普通目录",
             scheme=scheme)
    ags_case("bundle.dat",0,0,None)
    for c in ags["known"]:
        if c["name"]=="bg.dat":ags_case(c["name"],c["seed"],c["step"],c["scheme"])

    data=bytearray(b"PF");index=bytearray(b"IF"+half(len(resources)))
    for n,b,_ in resources:
        index+=path(n,16)+pack(len(data),len(b))
        data+=bytes(v^(0x45 if i%5 else 0) for i,v in enumerate(b))
    case("DATA/UCOM","data02",data,resources,"同目录 data01 伴随表、每 5 字节掩码",companions=[("data01",index)])

    blob=bytearray(reserve(20,{0:b"Pan ver 1.00",16:pack(len(resources))}))
    index=bytearray()
    for n,b,_ in resources:
        packed=lzss(b)
        index+=path(n,32)+pack(len(b),len(blob),len(packed))
        blob+=packed
    case("PAN","bundle.pan",blob+index,resources,"尾部目录与 LZSS 条目")

    body=bytearray()
    for i,(n,b,_) in enumerate(resources):
        stored=lzss(b) if i==1 else b
        body+=path(n,16)+pack(len(b),len(stored),int(i==1))+stored
    for suffix in ("cdt","spt"):
        case("CDT/UMA","bundle."+suffix,body,resources,"顺序条目中同时包含压缩及未压缩内容")

    pcm=voice[44:]
    fmt=voice[20:36]
    data=bytearray()
    rows=[]
    for i,b in enumerate((pcm,lzss(pcm))):
        n=f"voice_{i+1:03d}"
        data+=pack(i,len(b))+n.encode()+b"\0"+pack(len(fmt))+fmt+b
        # The reference outputs this header, including its stored length field.
        reference=b"RIFF"+pack(40+len(b))+voice[8:40]+pack(len(b))+pcm
        rows.append(dict(name=n+".wav",sha256=sha(voice),referenceSha256=sha(reference),category="语音"))
    case("SDT/UMA","voices.sdt",data,rows,"PCM 与压缩 PCM，以实际采样字节补写 WAV 长度")

    dataOne=b"AB"
    dataTwo=b"Canned example\r\n"
    raw=pack(2)+half(6)+pack(0x140050)+dataOne+half(4+len(dataTwo))+pack(1)+dataTwo
    packed=raw[:10]+nibble(dataOne)+raw[12:18]+nibble(dataTwo)
    for wide in (False,True):
        names=18
        start=7+(names+(12 if wide else 8))*3
        header=half(3)+bytes([names])+pack(start)
        rows=[("text.srp",raw,"脚本与配置"),("voice_001.ogg",ogg,"语音"),pic]
        payload=bytearray()
        for (n,b,_),wire in zip(rows,[packed,ogg,image]):
            header+=path(n.replace(".ogg",".dat") if n.endswith(".ogg") else n.replace(".srp",".dat"),names)
            header+=struct.pack("<Q" if wide else "<I",len(payload))+pack(len(wire))
            payload+=wire
        case("PAC/TMR-HIRO","srp.pac",header+payload,rows,
             ("64" if wide else "32")+" 位目录索引、脚本分块、Ogg 自动扩展名")

    header=reserve(26,{0:b"UMPK0001",24:b"\x04"})+b"BANK"
    start=len(header)
    relative=12+sum(20+len(n.encode("cp932")) for n,_,_ in resources)-8
    index=bytearray(pack(0,0,len(resources)))
    data=bytearray()
    for i,(n,b,_) in enumerate(resources):
        encoded=n.encode("cp932")
        id=30000+31*i
        raw=len(b)+id
        step=(sum(map(ord,n))+raw+(raw>>8)+(raw>>16)+(raw>>24))&255
        index+=pack(16+len(encoded),len(b),relative+len(data),id,len(encoded))+encoded
        data+=xored(b,step or 0x37)
    assert start+len(index)==start+8+relative
    case("PAC/UMPK","bundle.pac",header+index+data,resources,"可变目录记录和由长度、编号和名称求得的掩码")

    def broom_index(cpc,code):
        masked=cpc and code is not None
        rows=[wav,pic,("event.Erp",script,"其他资源")]
        if cpc:rows=[wav,pic,cfg]
        head=(b"CPCG" if cpc else b"")+pack(len(rows)^0xff559977)
        if cpc:head+=bytes((0x8b if masked else 0x8a,(code or 0)^0xce,0,0))
        width=56 if cpc else 24
        start=len(head)+width*len(rows);idx=bytearray();payload=bytearray()
        for i,(n,b,_) in enumerate(rows):
            name=(n[:-3]+"er") if n.endswith(".Erp") else n
            raw=path(name,48 if cpc else 14)
            if masked:
                sequence=struct.unpack_from("<H",table,48+2*i)[0]
                a=sequence^struct.unpack_from("<I",table,176+4*code)[0]
                z=sequence^struct.unpack_from("<I",table,196+4*code)[0]
            else:
                checksum=i if cpc else sum(v<<(8*(j&3)) for j,v in enumerate(name.encode("cp932")))&1023
                a=0x35846^checksum;z=0x57982525^checksum
            idx+=pack((start+len(payload))^a,len(b)^z)
            idx+=bytes(left^right for left,right in zip(raw,table[:48] if cpc else table[216:]))
            if not cpc:idx+=bytes(2)
            payload+=b
        tag="CPC" if cpc else "PK/B-ROOM/E"
        case(tag,"bundle.cpc" if cpc else "bundle.pk",head+idx+payload,rows,
             ("定长掩码目录与参数 "+str(code+1)) if masked else "名称掩码和索引变换、内容原样")

    broom_index(False,None)
    broom_index(True,None)
    for version in range(5):broom_index(True,version)

    def sector_name(n):
        a,b=n.split(".")
        text=(a.ljust(12)+b.ljust(4)).encode("ascii")
        packed=bytearray()
        for i in range(0,16,4):
            value=0
            for ch in text[i:i+4]:
                assert 32<=ch<96
                value=(value<<6)|(ch-32)
            packed+=value.to_bytes(3,"big")
        return packed
    note=(script*17)[:512].ljust(512,b" ")
    pcm512=voice[44:512]
    wav512=voice[:4]+pack(504)+voice[8:40]+pack(len(pcm512))+pcm512
    assert len(wav512)==512
    head=reserve(1536,{0:pack(3),1024:sector_name("VOICE_0001.WAV")+pack(3),
                       1040:sector_name("NOTES.TXT")+pack(4),1056:bytes([255]*12)+pack(5)})
    case("DAT/0verflow","bundle.dat",head+wav512+note,[("VOICE_0001.WAV",wav512,"语音"),("NOTES.TXT",note,"脚本与配置")],
         "6 位文件名、扇区寻址和结束记录")

    for width in (12,16):
        r=[("bundle#0002.wav",voice,"其他音频"),("bundle#0021.png",image,"其他图像")]
        head=pack(len(r),width,12+len(r)*width)
        index=bytearray();payload=bytearray()
        for id,(n,b,_) in zip((2,21),r):
            index+=pack(id,len(b),12+len(r)*width+len(payload))+bytes(width-12)
            payload+=nibble(b)
        case("DAT/UNKNOWN","bundle.dat",head+nibble(index)+payload,r,
             str(width)+" 字节目录，半字节重排与载荷类型判断")

    span=255
    index2=16+span*4
    data= index2+16+4*5
    image_bytes=picture.tobytes("raw","BGRA")
    bits=msb("".join("0"+f"{v:08b}" for v in image_bytes))
    figure=pack(picture.width,picture.height,len(image_bytes),len(bits))+bits
    record=pack(len(script))+script
    header=reserve(data,{0:pack(span,2,2),16:path("event.txt",span),16+span:path("frame.png",span),
                         index2:pack(4,2,2,0,0,len(record))})
    result=dict(name="frame.png",referenceSha256=sha(bits),expectedRefPixels=sha(image_bytes).lower(),
                expectedPixels=sha(picture.tobytes()).lower(),previewOwner="GameRes|GameRes.PngFormat",category="其他图像")
    case("ARC/REC","bundle.arc",header+record+figure,[cfg,result],"双层定长目录、原生 BGRA 字面字节及图片尺寸")

    expanded=b"\0"*33+b"R"*390+b"END\r\n"+b"\0"*17
    compressed=b"\x21\xe1\x86R\x45END\r\n\x11"
    assert len(expanded)==33+390+5+17
    lsd=b"LSD\x1a\x00R"+pack(len(expanded))+bytes(2)+compressed
    h0=b"LSDARC V.100"+pack(2)
    h1=pack(0,0,len(image),len(image))+b"frame.png\0"
    h2=pack(1,len(image),len(expanded),len(lsd))+b"event.txt\0"
    case("ARC/LSD","bundle.arc",image+lsd,[pic,("event.txt",expanded,"脚本与配置")],
         "BIN 伴随目录、原样图像、零游程和扩展重复命令",companions=[("bundle.bin",h0+h1+h2)])

    stack=bytearray()
    tableSda=bytearray()
    names=[("notes.txt",b"S"*86+b"XY","脚本与配置"),pic]
    commands=[(0,1),(ord("S"),8),(1,1),(0,1),(0xfc0,12),(15,4),(1,1),(1,1),(0xfc0,12),(63,6),(0,1),(ord("S"),8),
              (0,1),(ord("X"),8),(0,1),(ord("Y"),8)]
    for (n,b,_),packed in zip(names,[lsb(commands),lsb([x for v in image for x in ((0,1),(v,8))])]):
        wire=pack(len(b))+packed
        tableSda+=path(n,12)+pack(len(stack),len(wire))
        stack+=wire
    case("SDA/SD","bundle.sda",b"SA\0\0"+pack(8+len(tableSda))+tableSda+stack,names,
         "LSB 历史环和两种长度回引")

    assert {c["tag"] for c in cases}==set(owners)
    dump(root/"构造样本期望.json",cases)


if __name__=="__main__":
    op,root=sys.argv[1],Path(sys.argv[2])
    if op=="create":create(root,Path(sys.argv[3]),Path(sys.argv[4]))
    else:raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
