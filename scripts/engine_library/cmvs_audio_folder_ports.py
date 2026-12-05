"""Build signed CMVS coefficients and compare the resulting PCM with the original reader."""
from pathlib import Path
import hashlib
import struct
import sys
import wave
import zipfile

from legacy_audio_folder_ports import pack, half, verify
from verify_audio_folder_ports import dump,lines,run,read


def create(root):
    cases=[]
    def put(p,body):
        p.parent.mkdir(parents=True,exist_ok=True)
        p.write_bytes(body)
    def encode_spectra(streams,bits_per_table_index):
        fields=[]
        for scale,counts in streams:
            fields.append(f"{len(counts):010b}{scale:0{bits_per_table_index}b}")
            at=0
            while at<len(counts):
                v=counts[at]
                if v:
                    n=abs(v).bit_length()
                    packed=v if v>0 else v+(1<<n)-1
                    fields.append("1"*n+"0"+f"{packed:0{n}b}")
                    at+=1
                else:
                    run=1
                    while run<8 and at+run<len(counts) and not counts[at+run]:run+=1
                    fields.append("0"+f"{run-1:03b}")
                    at+=run
        bits="".join(fields)
        return b"".join(int(bits[at:at+8].ljust(8,"0")[::-1],2).to_bytes(1,"little")
                        for at in range(0,len(bits),8)).ljust(((len(bits)+31)//32)*4,b"\0")

    for version,rate,frames,target,shift in ((1,22050,2,640,0),(1,44100,3,960,0),
                                            (2,22050,2,640,2),(2,44100,3,759,5)):
        tag="MV2" if version==2 else "MV"
        mark=b"MV2X" if version==2 else b"MKVS"
        source=mark+pack(target)+half(0,rate)+bytes((1,shift))+pack(frames)
        values=[]
        for i in range(frames):
            counts=[35+i*3,-11-i,7]*(3+i)+[0]*7+[19,-9,0,0,8,5,-21]+[0]*22+[3,-7]
            values.append(((193+i*3) if version==2 else (457+i*3),counts))
        source+=encode_spectra(values,9 if version==2 else 10)
        case=f"{tag}_{len(cases)+1}"
        folder=Path("选择游戏目录")/case
        leaf=folder/("voice_001."+tag.lower())
        put(root/leaf,source)
        cases.append(dict(id=case,owner=f"ArcFormats|GameRes.Formats.Purple.Mv{2 if version==2 else ''}Audio",
                          tag=tag,sample="构造文件",selected=folder.as_posix(),source=leaf.as_posix(),sourceSha256=hashlib.sha256(source).hexdigest(),
                          extension=".wav",expected="",entries=1,variant=f"单声道 {rate} Hz，{frames} 帧，{target} 采样"))
    mixed=root/"混合输入"
    mixed.mkdir(parents=True,exist_ok=True)
    with zipfile.ZipFile(mixed/"audio.zip","w",zipfile.ZIP_DEFLATED) as archive:
        for row in cases:archive.write(root/row["source"],"voice/"+row["id"]+"/"+Path(row["source"]).name)
    corrupt=b"MKVS"+pack(320)+half(0,22050)+bytes((1,0))+pack(1)+b"\xff\xff\xff\xff"
    put(root/"反例/voice_001.mv",corrupt)
    put(root/"反例/voice_002.mv",corrupt[:12]+b"\x02"+corrupt[13:])
    dump(root/"本轮样本.json",cases)


def validate(root,result,ff,cmd):
    state=verify(root,result,ff,cmd)
    if state:return state
    for case in read(root/"本轮样本.json"):
        base=result/case["id"]
        asset,=lines(base/"assets.jsonl")
        with wave.open(asset["previewPath"],"rb") as stream:
            pcm=stream.readframes(stream.getnframes())
            assert len({struct.unpack_from("<h",pcm,i)[0] for i in range(0,len(pcm),2)})>=10
    run(*cmd,"--scan",root/"反例","--rules-only","--report",result/"错误配置检查.json")
    hdr=read(result/"错误配置检查.json")
    assert not any(t["reason"]=="accepted" and t["reader"].endswith(".MvAudio") for t in hdr["readerTrials"])
    return 0


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(root)
    else:
        raise SystemExit(validate(root,Path(sys.argv[3]),sys.argv[4],sys.argv[5:]))
