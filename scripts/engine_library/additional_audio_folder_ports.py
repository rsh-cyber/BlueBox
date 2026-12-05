"""End-to-end audio vectors for ADP, Leaf and additional speech decoders."""
from pathlib import Path
import hashlib
import struct
import sys
import zipfile
import zlib

from legacy_archive_folder_ports import reserve
from legacy_audio_folder_ports import pack,half,verify
from audio_folder_fixtures import wav,wavefmt
from verify_audio_folder_ports import dump,read


def create(root):
    root.mkdir(parents=True,exist_ok=True)
    owners=read(root.parent/"第二批音频类型.json")
    media=root/"期望音频"
    media.mkdir(exist_ok=True)
    cases=[]

    def emit(tag,suffix,raw,expected=None,ext=".wav",variant=""):
        key=tag.replace("/","_")+"_"+str(len(cases)+1)
        folder=Path("音频输入")/key
        relative=folder/("voice_001"+suffix)
        source=root/relative
        source.parent.mkdir(parents=True,exist_ok=True)
        source.write_bytes(raw)
        canonical=None
        if expected is not None:
            canonical=media/(key+ext)
            canonical.write_bytes(expected)
        cases.append(dict(id=key,tag=tag,owner=owners[tag],sample="构造文件",variant=variant,
                          selected=folder.as_posix(),source=relative.as_posix(),sourceSha256=hashlib.sha256(raw).hexdigest(),
                          extension=ext,expected=canonical.relative_to(root).as_posix() if canonical else "",entries=1))

    mono=struct.pack("<180h",*(int(((i*697)%26001)-13000) for i in range(180)))
    pcm=b"\x01\x02"+half(22050,16)+pack(44100,len(mono))+bytes(4)
    emit("W/Leaf",".w",pcm+mono,wav(wavefmt(22050),mono),variant="18 字节头及 PCM16")

    ogg=(root.parent/"音频批次"/"已知载荷"/"basis.ogg").read_bytes()
    def leaf_ogg(data):
        pos,state=0,0
        modified=bytearray()
        while pos<len(data):
            count=data[pos+26]
            seg=bytearray(data[pos+27:pos+27+count])
            start=pos+27+count
            body=data[start:start+sum(seg)]
            assert data[pos:pos+4]==b"OggS" and len(body)==sum(seg)
            modified.extend(b"Leaf"+data[pos+4:pos+27])
            raw=bytearray()
            consumed=0
            while state<3 and consumed<len(body):
                assert body[consumed:consumed+7]==bytes((2*state+1,))+b"vorbis"
                end=len(body) if state==2 else consumed+seg[0]
                raw.extend(body[consumed:consumed+1]+b"x"+body[consumed+7:end])
                seg[-1 if state==2 else 0]-=5
                consumed=end
                state+=1
                if state==1:break
            raw.extend(body[consumed:])
            assert len(raw)==sum(seg)
            modified.extend(seg+raw)
            pos=start+len(body)
        assert state==3
        return bytes(modified)
    emit("G/Leaf",".g",leaf_ogg(ogg),ogg,".ogg","还原 Vorbis 三个起始包及 Ogg 页校验")

    encoded=(0x31,0x42,0x45,0xed)
    adp=b"\x02\x81"+bytes((encoded[0],encoded[1]^1))+b"\x80\0\x01"+bytes((encoded[2]^2,encoded[3]^3))
    emit("ADP4",".adp4",pack(5)+adp,variant="两种长度字段、单声道复制和静音段")
    adps=pack(8)+bytes(12)+pack(6)+bytes((0x15,0x21,0x41,0x33,0x12,0x35))
    emit("ADP4",".adps",adps,variant="交错立体声预测")

    for channels in (1,2):
        count=32*channels
        offset=60
        data=bytes((37+i*13)&255 for i in range((count-channels+1)//2))
        header=reserve(60,{0:b"WAV\x81",4:pack(56),8:bytes((channels,)),10:half(100),12:b"\x03",
                           14:struct.pack("<h",-200),16:b"\x0a",20:pack(offset-56,count),32:b"\x04",
                           33:half(1,channels)+pack(22050,44100*channels)+half(channels*2,16),56:b"RIFF"})
        emit("VOC/UK2",".voc",header+data,variant=f"{channels} 声道的 4 位差分")

    signs=bytes((0x45,0x55,0x1c,0x77))
    nibbles=bytes((0x71,0x22,0x08,0x7a,0xb6,0x83,0x55,0x45,0x12,0x3a,0x15,0xa2,0x74,0xa7,0x93,0x27))
    first=pack(len(signs))+zlib.compress(signs)
    second=pack(len(nibbles))+zlib.compress(nibbles)
    payload=bytearray(first+second)
    key=0x3977141b
    for i in range(0,len(first),4):
        key=((key<<3)|(key>>29))&0xffffffff
        struct.pack_into("<I",payload,i,struct.unpack_from("<I",payload,i)[0]^key)
        key=(key+0x3977141b)&0xffffffff
    vwf=reserve(35,{0:b"VWF\x1a",5:pack(64),13:pack(22050),17:half(472),19:pack(len(first),len(second))})
    emit("VWF",".vwf",vwf+payload,variant="两路 zlib、符号面及自适应差分")

    block=bytes((0x12,0x3a))+bytes((i*13+23)&255 for i in range(70))
    block2=bytes((0x07,0x51))+bytes((i*7+102)&255 for i in range(70))
    emit("WV3",".wv3",reserve(38,{0:b"WV3.0",6:pack(38),14:pack(44100),26:pack(2)})+block+block2,
         variant="连续两个立体声预测块")

    for channels in (1,2):
        size=2*28*channels*2
        head=bytearray(wav(struct.pack("<HHIIHH",1,channels,22050,44100*channels,2*channels,16),bytes(size))[:44])
        head[:4]=b"PAD\0"
        payload=b""
        for i in range(2):
            payload+=bytes((0x01,0x15+i))
            if channels==2:payload+=bytes((0x01,0x23+i))
            payload+=bytes((n*3+i*17)&255 for n in range(14*channels))
        emit("PAD",".pad",head+payload+b"\xff",variant=f"{channels} 声道，跨块历史及预测滤波")

    assert set(owners)=={c["tag"] for c in cases}
    mixed=root/"混合输入"
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/"audio.zip","w",zipfile.ZIP_DEFLATED) as archive:
        for c in cases:archive.write(root/c["source"],"voice/"+c["id"]+"/"+Path(c["source"]).name)
    dump(root/"本轮样本.json",cases)


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4],sys.argv[5:],sys.argv[1]=="recheck"))
