"""Build independent folder fixtures for indexed game archives and their payloads."""
from io import BytesIO
from pathlib import Path
import hashlib
import math
import struct
import subprocess
import sys
import zlib

from PIL import Image

from legacy_archive_folder_ports import reserve, verify
from legacy_audio_folder_ports import half, pack
from verify_audio_folder_ports import dump, read


def make_wav(channels, rate):
    values = [int(14000*math.sin(2*math.pi*311*i/rate)) for i in range(320)]
    pcm = b"".join(struct.pack("<h", sample)*channels for sample in values)
    fmt = half(1,channels)+pack(rate,rate*2*channels)+half(2*channels,16)
    return b"RIFF"+pack(36+len(pcm))+b"WAVEfmt "+pack(16)+fmt+b"data"+pack(len(pcm))+pcm


def deflate(raw):
    comp=zlib.compressobj(wbits=-15)
    return comp.compress(raw)+comp.flush()


def nibble(data):
    return bytes((value>>4)|((value<<4)&255) for value in data)


def u29(value):
    assert 0 <= value < 0x20000000
    if value > 0x1fffff:
        return bytes((128|((value>>22)&127),128|((value>>15)&127),128|((value>>8)&127),value&255))
    if value > 0x3fff:
        return bytes((128|(value>>14),128|((value>>7)&127),value&127))
    if value > 127:
        return bytes((128|(value>>7),value&127))
    return bytes((value,))


def seraph_lz(raw):
    return pack(len(raw))+b"".join(bytes((len(raw[i:i+128])-1,))+raw[i:i+128] for i in range(0,len(raw),128))


def create(root, ffmpeg):
    owners=read(root.parent/"封包第十七批类型.json")
    cases=[]
    voice=make_wav(1,16000)
    stereo=make_wav(2,22050)
    music=make_wav(2,44100)
    audio_args=[str(ffmpeg),"-nostdin","-hide_banner","-loglevel","error","-i","pipe:0"]
    def encode(codec, container, *more):
        return subprocess.run(audio_args+["-c:a",codec,*more,"-f",container,"pipe:1"],input=voice,stdout=subprocess.PIPE,
                              stderr=subprocess.PIPE,timeout=20,check=True).stdout
    ogg=encode("libvorbis","ogg")
    mp3=encode("libmp3lame","mp3","-write_xing","0")
    image=Image.new("RGB",(9,5))
    image.putdata([(i*17%256,i*67%256,i*57%256) for i in range(45)])
    def picture(fmt):
        output=BytesIO()
        image.save(output,format=fmt)
        return output.getvalue()
    png,bmp=picture("PNG"),picture("BMP")
    text='[Scene]\\nname=\\u30c6\\u30b9\\u30c8\\nvoice=voice_0001\\n'.encode('cp932').replace(b"\n",b"\r\n")
    items=[("voice_0001.wav",voice,"语音"),("scene.png",png,"其他图像"),("event.txt",text,"脚本与配置")]

    def digest(payload):
        return hashlib.sha256(payload).hexdigest()
    def emit(tag, filename, src, rows, label, sides=()):
        key=f"additional{len(cases)+1:02d}"
        target=root/"构造输入"/key/filename
        target.parent.mkdir(exist_ok=True,parents=True)
        target.write_bytes(src)
        case=dict(id=key,tag=tag,owner=owners[tag],source=f"{key}/{filename}",sourceSha256=digest(src),
                  variant=label,sample="构造文件",rows=[dict(name=n,sha256=digest(b).upper(),category=c) for n,b,c in rows])
        if sides:
            case["companionFiles"]=[dict(name=n,sha256=digest(b)) for n,b in sides]
            for n,b in sides:(target.parent/n).write_bytes(b)
        cases.append(case)
    def name(text,size,fill=b"\0"):
        name=text.encode("cp932")
        assert len(name)<size
        return name.ljust(size,fill)
    def xor(data,key):
        return bytes(value^key for value in data)

    base=4+268*len(items)
    index=bytearray(pack(len(items)))
    ofs=base
    for label,data,_ in items:
        index+=xor(name(label,260),255)+pack(ofs,len(data))
        ofs+=len(data)
    emit("ARK","bundle.ark",bytes(index)+b"".join(xor(x[1],255) for x in items),items,"CP932 定长异或名称及逐条解码")

    rows=[("event.S",text,"脚本与配置"),("system.S",b"window argument set\r\n","脚本与配置")]
    idx=bytearray()
    offset=0x8000
    payload=bytearray()
    for n,b,_ in rows:
        idx+=name(n[:-2],8)+pack(offset,len(b))
        payload+=bytes((-v)&255 for v in b)
        offset+=len(b)
    emit("DNS","scriptdata.dns",bytes(idx).ljust(0x8000,b"\0")+payload,rows,
         "固定边界的脚本目录和字节取反数")

    for width,ext in ((16,".atm"),(20,".atm"),(20,".at2")):
        rows=[("voice/voice_0001.wav",voice,"语音"),("chapter/event.txt",text+b"!"*6+b"\xff","脚本与配置")]
        payload=[voice.replace(b"\xff",b"\xff\xff"),text+b"!\xff\x02\xff\xff"]
        directory=bytearray()
        names=bytearray()
        pos=0
        for (n,b,_),wire in zip(rows,payload):
            directory+=pack(len(names),pos,len(wire),0)
            if width==20:directory+=pack(len(b))
            names+=n.encode("ascii")+b"\0"
            pos+=len(wire)
        emit("DET","bundle.det",b"".join(payload),rows,f"{width} 字节 {ext} 目录、名称伴随表及输出字节核对",
             [("bundle.nme",bytes(names)),("bundle"+ext,bytes(directory))])

    packed=b"ONCE"+bytes(40)+nibble(ogg)
    emit("BIN/ODIO","bundle.bin",b"ODIO"+bytes(6)+pack(0xccae01ff)+bytes(4)+pack(30)+half(0)+pack(30+len(ogg))+
         half(0)+ogg+packed,[("bundle#0000.ogg",ogg,"其他音频"),("bundle#0001.ogg",ogg,"其他音频")],
         "相邻偏移、普通音频及 ONCE 命令字")

    def simple_lz(raw):
        return b"".join(bytes(((1<<len(raw[i:i+8]))-1,))+raw[i:i+8] for i in range(0,len(raw),8))
    compressed=simple_lz(png)
    wrapped=reserve(36,{0:b"ACMPRS03",20:pack(len(compressed))})+compressed
    offset=32+272*2
    index=name(items[0][0],256)+pack(len(voice),offset,0,0)+name(items[1][0],256)+pack(len(wrapped),offset+len(voice),0,0)
    emit("DAT/YOUKAI/1","bundle.dat",pack(2)+bytes(28)+index+voice+wrapped,items[:2],
         "256 字节名称、存储音频和 ACMPRS03 压缩图像")

    embedded_wave=pack(16,len(voice)-44)+voice[20:36]+voice[44:]
    for newer in (False,True):
        if newer:
            blocks=(b"\x40"+bytes(12)+embedded_wave,b"\x02"+ogg)
            head=b"war2"+pack(16,0,2)+bytes(8)
            offset=36
            raw=head+pack(offset,offset+len(blocks[0]),offset+sum(map(len,blocks)))+b"".join(blocks)
            rows=[("voice#00000",voice,"语音"),("voice#00001",ogg,"语音")]
        else:
            offset=16+48
            raw=b"war "+pack(0,2,24)+reserve(24,{0:pack(offset,len(embedded_wave))})+\
                reserve(24,{0:pack(offset+len(embedded_wave),len(ogg)),20:b"\x02"})+embedded_wave+ogg
            rows=[("voice#00000.wav",voice,"语音"),("voice#00001.ogg",ogg,"语音")]
        emit("WAR2/SAS5" if newer else "WAR/SAS5","voice.war",raw,rows,
             "位置映射、可选条目头与 WAV 重建" if newer else "定长索引、格式标记及 WAV 重建")

    packed=pack(8)+b"\x00A\x80\x06"
    raw=b"normal mode: script sample\r\n"
    emit("SCN/ARCH","SCNPAC.DAT",pack(8,len(packed),len(raw))+packed+raw,
         [("00000",b"A"*8,"脚本与配置"),("00001",raw,"脚本与配置")],"长度目录、字面字节及重叠回引")
    blocks=[packed,pack(1)+zlib.compress(text),zlib.compress(seraph_lz(text+raw)),raw]
    pos=4+4*(len(blocks)+1)
    offsets=[pos]
    for block in blocks:offsets.append(offsets[-1]+len(block))
    emit("SERAPH/SCN","SCNPAC.DAT",pack(len(blocks),*offsets)+b"".join(blocks),
         [(f"{i:05d}",b,"脚本与配置") for i,b in enumerate((b"A"*8,text,text+raw,raw))],
         "偏移目录、裸脚本、原生回引、Zlib 和嵌套解码")

    rows=[("event.def",text,"脚本与配置"),("voice_0001.wav",voice,"语音")]
    a=reserve(284,{0:name(rows[0][0],260),264:pack(len(text),0)})
    b=reserve(284,{0:name(rows[1][0],260),264:pack(len(voice),len(text))})
    emit("PD/3","bundle.pd",pack(3,2,0,len(text)+len(voice),0,0)+a+bytes(284)+b+nibble(text)+voice,
         rows,"包含空槽、脚本半字节换位及独立音轨")

    w1,w2=voice[16:],stereo[16:]
    emit("WVB","voice.wvb",pack(len(w1)+8,17,len(w2)+8,17+len(w1))+w1+w2,
         [("voice#00",voice,"语音"),("voice#01",stereo,"语音")],
         "两个有相邻偏移的 RIFF 音轨及完整 fmt 和 data")

    encoded=zlib.compress(bmp)
    width=24
    payload=encoded+bmp
    emit("MBL/GRA","mg_gra.mbl",pack(width,2)+name("A.GR",width)+pack(72,len(encoded))+
         name("B.GR",width)+pack(72+len(encoded),len(bmp))+payload,
         [("a.bmp",bmp,"其他图像"),("b.bmp",bmp,"其他图像")],"大小写归一与普通、压缩位图")

    coded=reserve(32,{0:b"MADSCR",8:half(0x7e83)})+xor(text,0x66)
    meta=reserve(32,{0:b"MADSCR",8:half(0x7e83)})+text
    offset=8+32*2
    emit("GRP/MINK","bundle",pack(2,8)+name("evt.msc",24)+pack(offset,len(coded))+
         name("scene.png",24)+pack(offset+len(coded),len(png))+coded+png,
         [("evt.msc",meta,"脚本与配置"),items[1]],"无扩展名、MADSCR 载荷和常规图像")

    title=b"opening"
    row=bytes((len(title)+1,))+title+bytes(8)+pack(44,len(music)-44)
    header=b"WSM0"+pack(44,1,0,20)+row
    assert len(header)==44
    emit("WSM0","music.wsm",header+music[44:],[("opening.wav",music,"音乐")],"索引转址和 44.1 kHz 立体声")
    for version in (2,3):
        names=pack(8,27)+b"\0\x0fopening_title"+bytes(4)+b"\0\x0fclosing_title"+bytes(3)+b"\x01"
        assert len(names)==46
        index=names+bytes(64)
        offset=64+len(index)
        cuts=[0,16] if version==3 else [0,0]
        index=names+reserve(32,{0:pack(offset+20,cuts[0],len(music)-20-cuts[0])})+\
            reserve(32,{0:pack(offset+len(music)+20,cuts[1],len(stereo)-20-cuts[1])})
        file=reserve(64,{0:("WSM"+str(version)).encode(),4:pack(len(index),0,2,len(names),2)})
        emit("WSM2","music.wsm",file+index+music+stereo,
             [("opening_title.wav",music,"音乐"),("closing_title.wav",stereo,"音乐")],f"WSM{version} 音轨槽位及多字段长度")

    repeated=b"a"*20+b"zebra\n"
    payload=b"LL5\0\x14a\xfa"+b"zebra\n"
    offset=16+48
    emit("GR2/PACK","bundle.pac",b"PACK"+pack(2,offset,0)+name("notes.txt",16)+pack(len(payload),offset)+
         name("scene.png",16)+pack(len(png),offset+len(payload))+payload+png,
         [("notes.txt",repeated,"脚本与配置"),items[1]],"LL5 字面段、重复段和普通图像")

    def cs_mask(data,key):
        p,q=key
        chunks=[]
        for i in range(0,len(data),4):
            p,q=q,(p+q)&0xffffffff
            chunk=data[i:i+4]
            chunks.append(pack((int.from_bytes(chunk,"little")+q)&0xffffffff)[:len(chunk)])
        return b"".join(chunks)
    offset=12+32*3
    a,b=0xfc3cc540,0x48ee32f3
    masked=cs_mask(text,(a,b))
    head=b"arc2"+pack(3,12)
    index=name("event.txt",16)+pack(offset,len(masked),a,b)+name("event.txt",16)+pack(offset,len(masked),a,b)+\
          name("scene.bin",16)+pack(offset+len(masked),len(png),0,0)
    emit("DAT/ARC2","bundle.dat",head+index+masked+png,[("event.txt",text,"脚本与配置"),items[1]],
         "目录重名去重、递推字掩码、末尾零填充及签名重命名")

    for voices in (False,True):
        dst="voice.awf" if voices else "effect.awf"
        label="line001" if voices else "se_001.wav"
        data=mp3 if voices else stereo[44:]
        head=pack(1)+name(label,32)+pack(56,len(data))+bytes(12)
        assert len(head)==56
        emit("AWF",dst,head+data,[(label+".mp3" if voices else label,mp3 if voices else stereo,
                                  "语音" if voices else "音效")],
             "语音包 MP3 条目名" if voices else "原始 16 位立体声补写标准 WAV")

    rows=[("chapter/story.txt",text*16,"脚本与配置"),("scene.png",png,"其他图像")]
    payload=bytearray()
    table=bytearray(b"\x0a\x0b\x01")
    for n,b,_ in rows:
        wire=deflate(b)
        name_bytes=n.encode("utf8")
        table+=bytes(((len(name_bytes)<<1)|1,))+name_bytes+b"\x09\x05\x01\x04"+u29(4+len(payload))+b"\x04"+u29(len(wire))
        payload+=wire
    table+=b"\x01"
    emit("DAT/AIR","bundle.dat",struct.pack(">I",4+len(payload))+payload+deflate(table),rows,
         "大端目录指针、变长整数及两层裸 Deflate")

    assert {c["tag"] for c in cases}==set(owners),(len(cases),len(owners))
    dump(root/"构造样本期望.json",cases)


if __name__=="__main__":
    action,root=sys.argv[1],Path(sys.argv[2])
    if action=="create":create(root,Path(sys.argv[3]))
    elif action=="verify":raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
