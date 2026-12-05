"""Compare index layouts and their organizer outputs with the original reader and independent payloads."""
from pathlib import Path
import hashlib
import io
import struct
import subprocess
import sys
import zlib

from PIL import Image

from legacy_archive_folder_ports import reserve, field, verify
from legacy_audio_folder_ports import half, pack
from verify_audio_folder_ports import dump, read


def create(root, ffmpeg):
    root.mkdir(parents=True, exist_ok=True)
    owners = {r["tag"]: r["owner"] for r in read(root.parent/"封包第六批类型.json")}
    audio = next((root.parent/"音频批次"/"已知载荷").glob("WAZ_*.wav")).read_bytes()
    png = next((root.parent/"图像批次"/"已知图像").glob("KGP_*.png")).read_bytes()
    ogg = (root.parent/"音频批次"/"已知载荷"/"basis.ogg").read_bytes()
    entries = [("vo_1.wav", audio, "语音"), ("bg_1.png", png, "其他图像")]
    both = audio + png
    cases = []

    def sha(b):
        return hashlib.sha256(b).hexdigest().upper()

    def emit(tag, leaf, content, rows=entries, variant="", companions=None, extras=None):
        key = f"index{len(cases)+1:02d}"
        folder = root/"构造输入"/key
        folder.mkdir(parents=True, exist_ok=True)
        (folder/leaf).write_bytes(content)
        for name, sidecar in (companions or {}).items():
            (folder/name).write_bytes(sidecar)
        want = [dict(name=name, sha256=sha(b), category=category) for name,b,category in rows]
        for i, extra in (extras or {}).items():
            want[i].update(extra)
        cases.append(dict(id=key, tag=tag, owner=owners[tag], source=f"{key}/{leaf}",
                          sourceSha256=sha(content), sample="构造文件", variant=variant, rows=want))

    def ranges(rows, start=0):
        for name, body, category in rows:
            yield name, body, category, start
            start += len(body)

    def lzss_literals(data):
        return b"".join(bytes(((1 << len(data[i:i+8]))-1,)) + data[i:i+8] for i in range(0,len(data),8))

    for version in (1,2):
        mask = bytes.fromhex("C8BB8FB7ED43994AA27E5BB06818F888")
        aff = b"AFF\0"+bytes(12)+bytes(value^mask[i%16] if i<64 else value for i,value in enumerate(png))
        archive = [("声_1.wav",audio,"其他音频"),("bg_1.png",png,"其他图像")]
        index = b""
        for (name, body, _, pos), size in zip(ranges(archive),(len(audio),len(aff))):
            n = name.encode("cp932")
            padded = (len(n)+3)&~3
            index += pack(len(n),padded) + field(name,padded) + bytes(12 if version==1 else 8) + pack(pos,size)
        table = zlib.compress(index)
        header = reserve(44,{0:b"AFAH"+pack(28)+b"AlicArch"+pack(version,0,44+len(table)),28:b"INFO"+pack(len(table),len(index),2)})
        emit("AFA", "bundle.afa",header+table+audio+aff,archive,f"第 {version} 型及 AFF 载荷")

    base = 12+24*2
    alphabet = "_0123456789abcdefghijklmnopqrstuvwxyz_"
    table = b""
    for name, body, _, pos in ranges(entries,base):
        stem, _, extension = name.partition(".")
        text = stem.ljust(16,"\0") + extension.ljust(14,"\0")
        words = []
        for at in range(0,30,6):
            out=0
            for char in text[at:at+6]:
                out = out*40 + (alphabet.index(char,1) if char!="\0" else 0)
            words.append(out)
        table += pack(*words, words[0]^words[1]^(pos+len(body)))
    emit("DAT/CSPACK","bundle.dat",b"CsPack2\0"+pack(base)+table+both,variant="40 进制名称与偏移")

    for width in (36,48,60):
        base = 4+3*(width+4)
        table = b"".join(field(n,width)+pack(pos) for n,_,_,pos in ranges(entries,base))+bytes(width+4)
        emit("DAT/CIRCUS","bundle.dat",pack(3)+table+both,variant=f"{width} 字节名称和哨兵")

    for version in (1,2):
        seed = 0x3a71a253
        def step():
            nonlocal seed
            seed ^= 0x65ac9365
            seed ^= (((seed>>1)^seed)>>3)^(((seed<<1)^seed)<<3)
            seed &= 0xffffffff
            return seed
        header = b"ESC-ARC"+str(version).encode()+pack(seed,2^step())
        names = b""
        table = b""
        archive=[entries[0],("pic/sub/bg_1.png",png,"其他图像")]
        if version==1:
            for name,body,_,pos in ranges(archive,16+2*136):
                table+=field(name,128)+pack(pos,len(body))
        else:
            names=b"".join(n.encode()+b"\0" for n,_,_ in archive)
            offs=0
            header+=pack(len(names)^step())
            for name,body,_,pos in ranges(archive,20+24+len(names)):
                table+=pack(offs,pos,len(body))
                offs+=len(name)+1
        masked=pack(*(value^step() for (value,) in struct.iter_unpack("<I",table)))
        emit("BIN/ESC-ARC","bundle.bin",header+masked+names+both,archive,f"第 {version} 型名称表")

    for tag, filename, offset in ((b"S3IN","sys3ini.bin",0x12c),(b"S4IC","sys4ini.bin",0x134),(b"S4AC","bundle.aai",0x114)):
        base = pack(1)+field("bundle.alf",256)+pack(3)
        table = b"".join(field(n,64)+pack(0,i,pos,len(b)) for i,(n,b,_,pos) in enumerate(ranges(entries)))
        table += field("@",64)+pack(0,0,0,0)
        if tag!=b"S3IN":
            compressed=lzss_literals(base+table)
            side=reserve(offset,{0:tag})+pack(len(compressed))+compressed
        else:
            side=reserve(offset,{0:tag})+base+table
        emit("ALF","bundle.alf",both,variant=tag.decode()+" 伴随索引和删除记录",companions={filename:side})

    for bank in (1,2):
        sub=0x01000000
        alternate = pack(1,1,0,1,0,0) if bank==2 else b""
        index=b"AiFS"+pack(0,0,bank)+alternate+pack(sub,bank,120,0,3,0,len(ogg),0,0,len(ogg),len(ogg))
        aux={"res0000.grp":index}
        if bank==2:
            aux["res0001.grp"]=b"Reserved bank with no playable slots."
        rows=[("00120.ogg",ogg,"其他音频"),("00122.ogg",ogg,"其他音频")]
        emit("GRP/EXHIBIT",f"res{bank:04d}.grp",ogg+ogg,rows,f"定位第 {bank} 个数据包和空槽",aux)

    names=b""
    for name, _,_ in entries:
        b=bytes(ch^0x69 for ch in name.encode("cp932"))
        names+=reserve(12,{6:half(len(b))})[:10]+b+bytes(2)
    dataStart=60+2*16+8+len(names)
    address=dataStart+4+2*12
    header=reserve(60,{0:b"ARCC",20:pack(2),42:b"NAME"+struct.pack("<q",dataStart),56:b"NIDX"})
    table=bytes(16)+b"EIDX"+bytes(16)+b"CINF"+names+b"ADDR"
    emit("ARCC","bundle.arcc",header+table+half(0)+struct.pack("<q",address)+half(0)+half(0)+
         struct.pack("<q",address+34+len(audio))+half(0)+reserve(34,{0:b"FILE",24:pack(len(audio))})+audio+
         reserve(34,{0:b"FILE",24:pack(len(png))})+png)

    emit("PX/LEAF","bundle.px",reserve(40,{0:pack(2),16:half(0x80),20:b"Leaf",32:pack(0,len(png))})+png+png,
         [("bundle#0000",png,"其他图像"),("bundle#0001",png,"其他图像")])

    desc=b"revision=7\r\n"
    emit("ABMP7","bundle.abmp",reserve(12,{0:b"ABMP7\0"})+pack(len(desc))+desc+pack(len(png))+png+pack(0),
         [("bundle#0.dat",desc,"脚本与配置"),("bundle#1.png",png,"其他图像")])

    emit("SERAPH/VOICE","Voice1.dat",half(2)+pack(10,10+len(audio))+audio*2,
         [(f"{i:05d}.wav",audio,"语音") for i in range(2)],"顺序 PCM 槽")
    emit("SERAPH/VOICE","Voicepac.dat",half(2)+pack(0,30,len(ogg),0,30+len(ogg),len(ogg),0)+ogg*2,
         [(f"{i:05d}.ogg",ogg,"语音") for i in range(2)],"Ogg 变长槽")

    base=28
    table=pack(base+(16<<8),base+len(audio)+(16<<9),base+len(both))
    names=b"".join(bytes((c+0x57)&255 for c in n.encode("cp932"))+b"\0" for n,_,_ in entries)
    emit("TCD1","bundle.tcd",b"TCD1"+pack(2,16,base+len(both))+table+both+names)
    key=0x3a85bb7a
    encName=lambda n: bytes(c^0x65 for c in field(n,20))
    table=b"".join(pack(len(b)^key,pos^key)+encName(n) for n,b,_,pos in ranges(entries,64))
    emit("DAT/AI5WIN","bundle.dat",pack(2^key,key)+table+both)

    video=subprocess.run([ffmpeg,"-v","error","-f","lavfi","-i","testsrc2=s=32x32:r=25:d=0.24",
                          "-c:v","mpeg1video","-f","mpeg","pipe:1"],check=True,capture_output=True).stdout
    emit("VSD/AI5WIN","opening.vsd",b"VSD1"+pack(32)+bytes(32)+video,[("opening.mpg",video,"视频")],
         extras={0:dict(expectedVideo=True)})

    table=reserve(96,{0:b"PACKFILE100DATA",16:bytes((46,92,92,92)),22:half(2),24:pack(32),
                      32:b".wav"+half(0,1)+pack(64,16),48:b".png"+half(0,1)+pack(80,16),
                      64:field("vo_1",8)+pack(96,len(audio)),80:field("bg_1",8)+pack(96+len(audio),len(png))})
    emit("256/DMOTION","bundle.pak",table+both)

    suffix=pack(0,len(png))
    emit("DAT/HOT","bundle.hot",reserve(32,{0:b"HOT\0",8:pack(32+len(png)+32,2)})+png+bytes(32)+suffix,
         [("bundle#00000.png",png,"其他图像"),("bundle#00001",bytes(32)+suffix,"其他资源")])

    emit("CMB/VOICE","bundle.cmb",reserve(52,{0:pack(52),36:pack(2,52,52+len(audio),52+2*len(audio))})+audio*2,
         [(f"bundle#{i:05d}",audio,"语音") for i in range(2)])

    bmp=io.BytesIO()
    with Image.open(io.BytesIO(png)) as im:
        im=im.convert("RGB")
        im.save(bmp,format="BMP")
        pixels=hashlib.sha256(im.convert("RGBA").tobytes()).hexdigest()
    bmp=bmp.getvalue()
    d=bmp[14:];base=48
    table=pack(0,2,0,0)+field("bg_1.bmp",12)+pack(base)+field("bg_2.png",12)+pack(base+len(d))
    emit("UCA","bundle.uca",table+d+png,[("bg_1.bmp",bmp,"其他图像"),("bg_2.png",png,"其他图像")],
         "DIB 像素和完整 PNG",extras={0:dict(referenceSha256=sha(d),expectedPixels=pixels,previewOwner="GameRes|GameRes.BmpFormat")})
    table=b"".join(field(n,12)+pack(pos) for n,_,_,pos in ranges(entries,32))
    emit("USF","bundle.usf",table+both)
    pcm=bytes(range(24))
    fmt=struct.pack("<HHIIHH",1,1,22050,44100,2,16)
    voice=half(len(fmt))+fmt+pack(len(pcm))+pcm
    wave=b"RIFF"+pack(36+len(pcm))+b"WAVEfmt "+pack(16)+fmt+b"data"+pack(len(pcm))+pcm
    original=wave[:4]+pack(len(wave))+wave[8:]
    table=reserve(0x1510,{0x14f0:field("vo_1.wav",12)+pack(0x1510),0x1500:field("vo_2.wav",12)+pack(0x1510+len(voice))})
    emit("UWF","bundle.uwf",table+voice+voice,[("vo_1.wav",wave,"语音"),("vo_2.wav",wave,"语音")],
         "还原 PCM 并校正 RIFF 长度",extras={0:dict(referenceSha256=sha(original)),1:dict(referenceSha256=sha(original))})

    r=reserve(32,{24:pack(32)})+bytes((2,))+pack(0,len(audio))+bytes((2,))+pack(len(audio),len(audio))
    emit("DAT/PAPRIKA","WAVPK2.DAT",audio*2,[(f"{i:04d}.WAV",audio,"语音") for i in range(2)],
         "独立场景索引中的语音分包",companions={"SCNPK.DAT":r})

    assert set(owners)=={c["tag"] for c in cases}
    dump(root/"构造样本期望.json",cases)


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(root,sys.argv[3])
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=="recheck"))
