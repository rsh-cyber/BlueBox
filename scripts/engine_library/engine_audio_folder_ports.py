"""Test PCM sample-bank variants and the companion settings used by RPG Maker audio."""
from pathlib import Path
import hashlib
import json
import struct
import sys
import zipfile

from audio_folder_fixtures import wav
from legacy_archive_folder_ports import reserve
from legacy_audio_folder_ports import pack,verify
from verify_audio_folder_ports import dump,run,read


def create(root):
    root.mkdir(parents=True,exist_ok=True)
    cases=[]
    owners={"HCA":"ArcFormats|GameRes.Formats.Cri.HcaAudio","OGG/TINK":"ArcFormats|GameRes.Formats.Cyberworks.TinkAudio","FSB5":"ArcFormats|GameRes.Formats.Fmod.Fsb5Audio","RPGMVO":"ArcExtra|GameRes.Formats.RPGMaker.RpgmvoAudio"}
    key=bytes.fromhex("39dd15b2e86a88205ebf81015f72026e")
    settings=json.dumps({"encryptionKey":key.hex()}).encode("utf8")
    def save(p,data):
        p.parent.mkdir(parents=True,exist_ok=True)
        p.write_bytes(data)
    def emit(tag,suffix,raw,decoded,ext,variant,companion=False):
        identifier=tag.replace("/","_")+"_"+str(len(cases)+1)
        folder=Path("选择游戏目录")/identifier
        source=folder/(Path("www/audio/voice") if companion else Path("."))/("voice_001"+suffix)
        canon=Path("对照音轨")/(identifier+ext)
        save(root/source,raw)
        if decoded is not None:save(root/canon,decoded)
        if companion:save(root/folder/"www/data/System.json",settings)
        cases.append(dict(id=identifier,tag=tag,owner=owners[tag],sample="构造文件",variant=variant,
                          selected=folder.as_posix(),source=source.as_posix(),sourceSha256=hashlib.sha256(raw).hexdigest(),
                          extension=ext,expected=canon.as_posix() if decoded is not None else "",entries=1))

    length=192
    for version,mode,fmt,bit,ch in ((0,1,"B",8,1),(1,2,"h",16,2),(1,4,"i",32,1),(1,5,"f",32,2)):
        rate=22050 if mode==2 else 44100
        width=bit//8
        series=[(((i*513)%3307)-1654)/2000 if fmt=="f" else i%256 if fmt=="B" else ((i*513)%3307)-1654
               for i in range(length*ch)]
        pcm=struct.pack("<"+str(length*ch)+fmt,*series)
        names=pack(4)+b"voice_001\0"
        rate_bits=5 if rate==22050 else 8
        fields=(length<<34)|((ch-1)<<5)|(rate_bits<<1)
        optional=pack((2<<25)|(4<<1),rate) if mode==2 else b""
        if optional:fields|=1
        sample=struct.pack("<Q",fields)+optional
        header=reserve(64 if version==0 else 60,{0:b"FSB5"+pack(version,1,len(sample),len(names),len(pcm),mode)})
        standard=wav(struct.pack("<HHIIHH",3 if mode==5 else 1,ch,rate,rate*width*ch,width*ch,bit),pcm)
        emit("FSB5",".fsb",header+sample+names+pcm,standard,".wav",
             f"版本 {version}，{bit} 位{'浮点' if mode==5 else '整数'}，{ch} 声道")

    ogg=(root.parent/"音频批次"/"已知载荷"/"basis.ogg").read_bytes()
    header=b"RPGMV\0\0\0\0\x03\x01\0\0\0\0\0"
    cipher=bytes(c^key[i] for i,c in enumerate(ogg[:16]))+ogg[16:]
    for ext in (".rpgmvo",".ogg_"):
        emit("RPGMVO",ext,header+cipher,ogg,".ogg","通过同作 System.json 检查 Ogg 页",True)

    parameters=read(root.parent/"Tink格式参数.json")
    for marker,value in sorted(parameters.items()):
        sig=int(marker,16).to_bytes(4,"little")
        scheme=bytes.fromhex(value)
        modified=bytearray(ogg)
        modified[:4]=sig
        for i in range(4,min(len(modified),0xe1f)):
            n=0 if i==4 else (i-5)%(len(scheme)-1)+1
            modified[i]^=scheme[n]
        for head in (b"",b"0123456789ab"):
            emit("OGG/TINK",".j0",head+modified,ogg,".ogg",
                 "两类代号，带 12 字节前缀" if head else "两类代号，直接包头")

    def crc(data):
        state=0
        for b in data:
            state^=b<<8
            for _ in range(8):state=((state<<1)^(0x8005 if state&0x8000 else 0))&65535
        return data+struct.pack(">H",state)

    for channels in (1,2):
        format_block=b"fmt\0"+bytes((channels,))+int(44100).to_bytes(3,"big")+struct.pack(">IHH",2,0,0)
        params=b"comp"+struct.pack(">H",64)+bytes((1,15,1,0,8,8,0,0,0,0))
        flags=b"ciph\0\0"
        header=b"HCA\0"+struct.pack(">HH",0x200,10+len(format_block)+len(params)+len(flags))
        frames=[]
        for block in range(2):
            fields="1"*16+"0"*16+("111"+f"{45:06b}"+"0"*42)*channels
            for sub in range(8):
                for channel in range(channels):
                    coefficient=2*(28+4*sub+27*channel+13*block)+(sub+channel+block)%2
                    fields+=f"{coefficient:012b}"
            frames.append(crc(int(fields.ljust(62*8,"0"),2).to_bytes(62,"big")))
        emit("HCA",".hca",crc(header+format_block+params+flags)+b"".join(frames),None,
             ".wav",f"v2 免参数布局，{channels} 声道、非静音频谱、两帧 CRC")

    folder=root/"混合输入"
    folder.mkdir(exist_ok=True)
    save(folder/"data"/"System.json",settings)
    with zipfile.ZipFile(folder/"audio.zip","w",zipfile.ZIP_DEFLATED) as box:
        for c in cases:box.write(root/c["source"],"voice/"+c["id"]+"/"+Path(c["source"]).name)
    save(root/"无配置反例"/"audio"/"voice"/"example.rpgmvo",header+cipher)
    save(root/"无配置反例"/"data"/"System.json",json.dumps({"encryptionKey":"ab"*16}).encode("utf8"))
    dump(root/"本轮样本.json",cases)


if __name__=="__main__":
    mode,root=sys.argv[1],Path(sys.argv[2])
    if mode=="create":
        create(root)
    else:
        result=Path(sys.argv[3])
        flag=verify(root,result,sys.argv[4],sys.argv[5:],mode=="recheck")
        if not flag:
            run(*sys.argv[5:],"--scan",root/"无配置反例","--rules-only","--report",result/"不匹配配置.json")
            rejected=read(result/"不匹配配置.json")["readerTrials"]
            assert not any(r["reader"].endswith(".RpgmvoAudio") and r["reason"]=="accepted" for r in rejected)
        raise SystemExit(flag)
