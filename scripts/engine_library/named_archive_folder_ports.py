"""Verify owner-specific archive layouts and transformed entries through folder selection."""
from pathlib import Path
import hashlib
import struct
import sys
import zipfile
import io
import zlib

from legacy_archive_folder_ports import field, reserve, verify
from legacy_audio_folder_ports import half, pack
from verify_audio_folder_ports import dump, read


def create(root):
    owners={r["tag"]:r["owner"] for r in read(root.parent/"封包第九批类型.json")}
    wav=next((root.parent/"音频批次"/"已知载荷").glob("WAZ_*.wav")).read_bytes()
    png=next((root.parent/"图像批次"/"已知图像").glob("KGP_*.png")).read_bytes()
    script=b"event_start\r\nline=2\r\n" +bytes(18)+b"done\r\n"
    cases=[]

    def emit(tag,name,raw,entries,variant="",side=None):
        key=f"named{len(cases)+1:02d}"
        d=root/"构造输入"/key
        d.mkdir(parents=True,exist_ok=True)
        (d/name).write_bytes(raw)
        for path,data in (side or {}).items():
            (d/path).write_bytes(data)
        want=[dict(name=n,sha256=hashlib.sha256(data).hexdigest().upper(),category=category)
              for n,data,category in entries]
        cases.append(dict(id=key,tag=tag,owner=owners[tag],source=f"{key}/{name}",sample="构造文件",
                          sourceSha256=hashlib.sha256(raw).hexdigest(),variant=variant,rows=want))

    standard=[("vo_1.wav",wav,"语音"),("bg_1.png",png,"其他图像")]

    def positions(entries,start=0):
        for name,data,category in entries:
            yield name,data,category,start
            start+=len(data)

    def join(entries):
        return b"".join(data for _,data,_ in entries)

    def lz(data):
        return b"".join(bytes(((1<<len(data[i:i+8]))-1,))+data[i:i+8] for i in range(0,len(data),8))

    for version in (1,2,3):
        entries=[standard[0],standard[1],("stem.mjo",script,"脚本与配置")]
        names=b"".join(n.encode("cp932")+b"\0" for n,_,_ in entries)
        count=len(entries);width=4*(version+1)
        at=28+width*(count+int(version==1))
        start=at+len(names)
        idx=b""
        for i,(_,b,_,pos) in enumerate(positions(entries,start)):
            if version==1:idx+=pack(i,pos)
            elif version==2:idx+=pack(i,pos,len(b))
            else:idx+=struct.pack("<QII",i,pos,len(b))
        if version==1:idx+=pack(0,start+len(join(entries)))
        hdr=f"MajiroArcV{version}.000".encode()+b"\0"+pack(count,at,start)
        emit("MAJIRO","bundle.arc",hdr+idx+names+join(entries),entries,f"第 {version} 型目录与脚本资源")

    for longname in ("bg_1.png","graph/sub/幕.png"):
        entries=[standard[0],(longname,png,"其他图像")]
        names=b"".join(n.encode("cp932")+b"\0" for n,_,_ in entries)
        off=0;idx=b""
        for name,b,_,pos in positions(entries,84+2*16+len(names)):
            idx+=struct.pack("<IIq",off,len(b),pos)
            off+=len(name.encode("cp932"))+1
        emit("FJSYS","bundle",reserve(84,{0:b"FJSYSS",12:pack(len(names),2)})+idx+names+join(entries),
             entries,"名称分区及 64 位位置")

    payload=b"IEL1"+pack(len(png))+lz(png)
    idx=field("vo_1.wav",36)+pack(96,len(wav))+field("bg_1.png",36)+pack(96+len(wav),len(payload))
    emit("PAK/IPAC","bundle.pak",b"IPAC"+half(2,0)+idx+wav+payload,standard,"普通与 IEL1 压缩项")

    for stage in (1,2):
        comp=b"LZS\0"+pack(len(png))+lz(png)
        if stage==2:comp=b"LZS\0"+pack(len(comp))+lz(comp)
        idx=b"PPAC-HED"+bytes(8)+field("vo_1.wav",16)+pack(0,len(wav),0,0)+field("bg_1.png",16)+pack(len(wav),len(comp),0,0)
        emit("PAC/HED","bundle.pac",b"PPAC-PAC"+bytes(8)+wav+comp,standard,f"HED 伴随索引，{stage} 层 LZS",
             {"bundle.hed":idx})

    def varuint(num):
        digits=[num&127];num>>=7
        while num:
            digits.append(num&127)
            num>>=7
        digits.reverse()
        return bytes((digit<<1)|(i+1==len(digits)) for i,digit in enumerate(digits))

    table=b"";names=b"";payload=b""
    entries=[standard[0],("scene.s",script,"脚本与配置"),standard[1]]
    for name,b,_,off in positions(entries):
        table+=varuint(len(names))+varuint(off)+varuint(len(b))
        names+=b"".join(varuint(n) for n in name.encode("cp932"))
        modifier=255 if name.endswith(".s") else 0
        payload+=bytes(c^(((i+2)^modifier)&255) for i,c in enumerate(b))
    emit("IGA","bundle.iga",b"IGA0"+bytes(12)+varuint(len(table))+table+varuint(len(names))+names+payload,entries,
         "变长位置、单字节名称与脚本/普通条目")

    def rot(b):
        return bytes(((i<<2)|(i>>6))&255 for i in b)

    for model in (False,True):
        songs=[("sub/voice.png",png,"其他图像"),("幕.ws2",script,"脚本与配置"),("vo_1.psp",wav,"语音")]
        where=(("ModelFiles" if model else "bundle")+".ar2")
        data=[png,script if model else rot(script),pack(len(wav))+lz(wav)]
        wire=[(n,b,c) for (n,_,c),b in zip(songs,data)]
        rows=b"".join(pack(len(b),pos)+n.encode("utf-16le")+b"\0\0" for n,b,_,pos in positions(wire))
        emit("ARC/WillV2",where,pack(len(songs),len(rows))+rows+join(wire),songs,
             "模型包内脚本原样及 PSP 压缩" if model else "UTF-16 路径，脚本恢复、PSP 压缩")

    for width in (9,13):
        a="vo_1" if width==9 else "vo_12345678"
        b="chapter" if width==9 else "chapter_123"
        entries=[(a+".wav",wav,"语音"),(b+".wsc",script,"脚本与配置")]
        hdr=pack(2)+field("WAV",4)+pack(1,28)+field("WSC",4)+pack(1,28+width+8)
        payloads=join(entries);start=len(hdr)+2*(width+8)
        idx=b"".join(field(n.rsplit(".",1)[0].upper(),width)+pack(len(b),pos)
                     for n,b,_,pos in positions(entries,start))
        emit("ARC/Will","bundle.arc",hdr+idx+wav+rot(script),entries,f"{width} 字节名称分组及脚本恢复")

    comp=lz(png)
    names=[n.encode("cp932")+b"\0" for n,_,_ in standard]
    table_end=16+32+sum(map(len,names))
    directory=pack(len(wav),len(wav),table_end,len(names[0]))+names[0]+pack(len(png),len(comp),table_end+len(wav),len(names[1]))+names[1]
    emit("TLZ","bundle.tlz",b"TLZ1"+pack(16,0,2)+directory+wav+comp,standard,"变长名称和 LZSS")

    entries=[standard[0],("config.txt",(script+b"\n")*20,"脚本与配置")]
    start=0x10008+2*264
    table=b"";payload=b""
    for name,b,_,pos in positions(entries,start):
        table+=bytes(c^i for i,c in enumerate(field(name,256)))+pack(len(b),pos)
        number=len(b) if name.endswith(".txt") else min(len(b),256)
        payload+=bytes(c^(i&255) for i,c in enumerate(b[:number]))+b[number:]
    emit("ARC0","bundle.arc",reserve(0x10008,{0:b"ARC0",0x10004:pack(2)})+table+payload,entries,
         "固定目录及脚本全段、资源前缀恢复")

    def xfl(rows):
        table=b"".join(field(n,32)+pack(pos,len(b)) for n,b,_,pos in positions(rows))
        return b"LB\x01\0"+pack(len(table),len(rows))+table+join(rows)

    child=xfl([standard[1]])
    emit("XFL","bundle.xfl",xfl([standard[0],("inner.xfl",child,"")]),
         [standard[0],("inner.xfl/bg_1.png",png,"其他图像")],"内置子目录")

    def wave(data,rate,channels,bits):
        pitch=channels*(bits//8)
        return b"RIFF"+pack(len(data)+36)+b"WAVEfmt "+pack(16)+half(1,channels)+pack(rate,rate*pitch)+half(pitch,bits)+b"data"+pack(len(data))+data

    formats=[(16000,1,8),(44100,2,16)]
    sound=[bytes(range(40)),bytes((17*i)&255 for i in range(64))]
    table=b""
    for rate,channels,bits in formats:
        pitch=channels*bits//8
        table+=half(1,channels)+pack(rate,rate*pitch)+half(bits,pitch)+bytes(4)
    table+=half(0)+field("vo_1",10)+struct.pack("<Iq",len(sound[0]),0)
    table+=half(1)+field("bgm_1",10)+struct.pack("<Iq",len(sound[1]),len(sound[0]))
    entries=[("vo_1.wav",wave(sound[0],*formats[0]),"语音"),("bgm_1.wav",wave(sound[1],*formats[1]),"音乐")]
    emit("PKWV","audio.pck",b"PKWV"+half(2,2)+table+b"".join(sound),entries,"两种 PCM 配置以及 64 位相对位置")

    for version in (2,3):
        def key(v):
            n=0
            for q in v:n=(n*137+(q if q<128 else q-256))&0xffffffff
            return n
        mixed=[standard[0],("画像/sub.png",png,"其他图像")]
        idx=b"";payload=b""
        for i,(name,b,_) in enumerate(mixed):
            n=name.encode("cp932");mask=key(n) if version==3 else 0
            stored=zlib.compress(b) if i==1 else bytes(c^((mask>>((j&3)*8))&255) if j<16 else c for j,c in enumerate(b))
            idx+=pack(len(n))+n+pack(*(v^mask for v in [len(payload),len(b),len(b),int(i==1),len(stored)]))
            payload+=stored
        comp=zlib.compress(idx)
        if version==3:
            label=b"TestMedia"
            header=reserve(276,{0:pack(3),4:label,260:pack(100,len(idx)^key(label),2^key(label),len(comp)^100)})
        else:
            header=reserve(276,{0:pack(2,2,len(idx),len(comp))})
        emit("PAK/NITRO+","bundle.pak",header+comp+payload,mixed,f"第 {version} 型目录，普通或前缀变换、zlib 条目")

    b=io.BytesIO()
    with zipfile.ZipFile(b,"w",zipfile.ZIP_DEFLATED) as archive:
        archive.writestr("vo_1.wav",wav)
        archive.writestr("graphics/場面.png",png)
    emit("AIR","game.air",b.getvalue(),[standard[0],("graphics/場面.png",png,"其他图像")],"Adobe AIR 的 UTF-8 名称和普通 ZIP 载荷")
    assert set(owners)=={r["tag"] for r in cases}
    dump(root/"构造样本期望.json",cases)


if __name__=="__main__":
    r=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(r)
    else:
        raise SystemExit(verify(r,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=="recheck"))
