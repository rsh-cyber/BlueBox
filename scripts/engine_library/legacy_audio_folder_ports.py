"""Exercise the legacy audio readers from folder selection and compare decoded samples."""
from __future__ import annotations

import concurrent.futures
import hashlib
import json
import math
from pathlib import Path
import struct
import subprocess
import sys
import wave
import zipfile
import zlib

from audio_folder_fixtures import header, wav, wavefmt
from verify_audio_folder_ports import dump, read, lines, digest, run, playback

def pack(*values):
    return struct.pack("<" + "I" * len(values), *values)

def half(*values):
    return struct.pack("<" + "H" * len(values), *values)

def xor(data,mask):
    return bytes(value ^ mask for value in data)

def lzss(data, fill=0):
    tokens = []
    window = bytearray([fill])*4096
    pos = 0xfee
    for start in range(len(data)):
        if start >= 8 and data[start:start+3] == bytes([fill])*3:
            break
        tokens.append((True, data[start:start+1]))
        window[pos & 4095] = data[start]
        pos += 1
    else:
        start = len(data)
    if start < len(data):
        offset = window.find(bytes([fill])*3)
        if offset >= 0:
            tokens.append((False, bytes((offset & 255, (offset >> 4) & 240))))
            start += 3
    tokens.extend((True, bytes([value])) for value in data[start:])
    packed = bytearray()
    for start in range(0,len(tokens),8):
        group = tokens[start:start+8]
        packed.append(sum(int(literal) << bit for bit,(literal,_) in enumerate(group)))
        packed.extend(b"".join(part for _,part in group))
    return packed

def ike_literals(data):
    result = bytearray(b"\xff\xff")
    for index,value in enumerate(data,1):
        if index % 16 == 0:
            result.extend(b"\xff\xff")
        result.append(value)
    return result

def codec_file(ff, path, *options):
    args = [ff, "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
            "sine=frequency=523.25:sample_rate=44100:duration=0.23", "-vn", *options, str(path)]
    subprocess.run(args, check=True, timeout=60)
    return path.read_bytes()

def mpeg_rha(stream):
    output = bytearray()
    canonical = bytearray()
    rates = [44100,48000,32000]
    bitrates = [0,32,40,48,56,64,80,96,112,128,160,192,224,256,320]
    at = 0
    while at < len(stream):
        word = int.from_bytes(stream[at:at+4],"big")
        assert word >> 16 == 0xfffb
        length = bitrates[(word >> 12) & 15]*144000//rates[(word >> 10)&3] + ((word>>9)&1)
        assert at+length <= len(stream)
        low = ((word & 0xffff) & ~15) | 4
        output.extend(low.to_bytes(2,"big"))
        output.extend(stream[at+4:at+length])
        canonical.extend(b"\xff\xfb"+low.to_bytes(2,"big"))
        canonical.extend(stream[at+4:at+length])
        at += length
    return bytes(output), bytes(canonical)

def create(root, ff):
    root.mkdir(parents=True,exist_ok=True)
    owners = read(root.parent/"第一批音频类型.json")
    media = root/"已知载荷"
    media.mkdir(exist_ok=True)
    fmt = wavefmt(22050)
    pcm = struct.pack("<128h",*(int(((n*719)%27001)-13500) for n in range(128)))
    wave_bytes = wav(fmt,pcm)
    ogg = codec_file(ff,media/"basis.ogg","-c:a","libvorbis")
    mp3 = codec_file(ff,media/"basis.mp3","-c:a","libmp3lame","-write_xing","0","-id3v2_version","0","-b:a","64k")
    opus = codec_file(ff,media/"basis.opus","-c:a","libopus")
    asf = codec_file(ff,media/"basis.wma","-c:a","wmav2","-ar","44100")
    cases = []
    def emit(tag, suffix, data, ext=".wav", expected=None, variant="", origin=None):
        key = tag.replace("/","_") + "_" + str(len(cases)+1)
        folder = Path("逐项输入")/key
        relative = folder/("voice_001" + suffix)
        src = root/relative
        src.parent.mkdir(parents=True,exist_ok=True)
        src.write_bytes(data)
        target = None
        if expected is not None:
            target = media/(key+ext)
            target.write_bytes(expected)
        cases.append(dict(id=key,owner=owners[tag],tag=tag,source=relative.as_posix(),selected=folder.as_posix(),
                          expected=target.relative_to(root).as_posix() if target else "",extension=ext,variant=variant,
                          sourceSha256=digest(src),entries=1,sample="实物原件" if origin else "构造文件",origin=origin))
    for mode in (4,6,10,11):
        c=(mode&1)+1
        bit=8 if mode==4 else 16
        rate=44100 if mode>=10 else 22050
        fmt_local=struct.pack("<HHIIHH",1,c,rate,rate*c*(bit//8),c*(bit//8),bit)
        emit("PCM/AGS",".pcm",b"WAV"+bytes([mode])+pcm, expected=wav(fmt_local,pcm),variant=f"类型 {mode}")
    emit("WAV/TMR-HIRO","",b"D"+bytes(4)+pack(len(pcm))+pcm,
         expected=wav(struct.pack("<HHIIHH",1,2,44100,176400,4,16),pcm))
    emit("DWV",".dwv",b"DW\0\0"+pack(28+len(pcm))+fmt+pack(len(pcm))+pcm,expected=wave_bytes)
    for wrapper, ty, payload in [(b"",0,pcm),(b"fPX "+pack(len(ogg)+32),3,ogg)]:
        h=header(32,{0:b"cTRK",4:pack(32+len(payload)),12:pack(32),20:pack(22050),26:half(1,16,ty)})
        emit("PX/cTRK",".trk",wrapper+h+payload,".ogg" if ty else ".wav",payload if ty else wave_bytes,f"类型 {ty}")
    packed=bytearray(lzss(ogg,0x20))
    for i in range(len(packed)-1):
        packed[i+1]^=1^packed[i]
        packed[i]^=0x23^packed[i+1]
    emit("OGG/NNNN",".ogg",b"NNNN"+pack(len(ogg))+packed,".ogg",ogg)
    emit("VOI",".voi",header(39,{30:b"\x07"})+ogg,".ogg",ogg)
    emit("VMD",".vmd",xor(mp3,0xe5),".mp3",mp3)
    emit("MRG",".mrg",xor(mp3,255),".mp3",mp3)
    for base in (320,356):
        emit("EDIM",".edim",struct.pack(">I",base)+bytes(base)+mp3,".mp3",mp3,str(base))
    emit("OPUS",".opus",opus,".opus",opus)
    emit("WMA",".wma",asf,".wma",asf)
    emit("WAZ",".waz",lzss(wave_bytes),expected=wave_bytes,variant="LZSS 字面量和回引")
    emit("PMW",".pmw",xor(zlib.compress(wave_bytes),0x21),expected=wave_bytes)
    cwv=bytearray()
    rolling=0x4b5ab4a5
    for b in wave_bytes:
        cwv.append((rolling ^ b)&255)
        rolling=(((rolling<<9)&0xffffffff)|((rolling>>23)&0x1f0))^b
    emit("CWV",".cwv",cwv,expected=wave_bytes)
    ags=bytearray()
    key=0x66424047 ^ 0x46464952
    for w in range(0,len(wave_bytes),4):
        quotient,shift=divmod(w//4,31)
        sequence=key+quotient
        mask=((sequence<<shift)|(sequence>>(32-shift)))&0xffffffff
        ags.extend(pack(int.from_bytes(wave_bytes[w:w+4],"little")^mask))
    emit("WAV/AGS32I",".wav",ags,expected=wave_bytes)
    for flag,body,ext in [(2,wave_bytes,".wav"),(0x42,ogg,".ogg")]:
        k=(flag & 0xbd) ^ 0x6a8cd4e7
        data=bytearray([flag])
        for v in body:
            data.append(v^(k&255))
            k=((k<<1)|(((k&0x10000)^(k>>15))>>16))&0xffffffff
        if flag==0x42:
            data.extend(bytes(2))
        emit("WAV/0",".bin",data,ext,body,f"标志 {flag}")
    chunks = [b"\0"+wave_bytes[i:i+16] for i in range(0,len(wave_bytes)-15,16)]
    last = wave_bytes[len(chunks)*16:]
    emit("PWV",".pwv",b"".join(chunks)+bytes([15,len(last)])+last,expected=wave_bytes)
    n=len(wave_bytes)
    emit("WAV/IKE",".ike",header(13,{0:b"\x9d\x89ike",10:bytes([(n>>16)<<2,n&255,n>>8&255])})+
         ike_literals(wave_bytes),expected=wave_bytes)
    seed=13
    secret=(101*seed+778)&65535
    fields=pack(len(pcm))+fmt+pack(0)
    encrypted=b"".join(half(int.from_bytes(fields[i:i+2],"little")^secret) for i in range(0,24,2))
    emit("MSF",".msf",header(24,{0:b"MSF ",4:half(seed)})+encrypted+pcm,expected=wave_bytes)
    mask=0xdd
    extra=0x2500|mask
    avg=44100
    align=2
    h=header(27,{0:pack(len(pcm)),4:bytes([mask]),5:half(1^16,1^align),9:pack(22050^1,avg^(extra&0xff00)),
                 17:half(align^(avg&65535),16^mask,extra)})
    emit("EZS",".ezs",h+pcm,expected=wave_bytes)
    def riff_codec(codec,payload,fmt_size=16,rate=22050,channels=1,extra=b""):
        f=struct.pack("<HHIIHH",codec,channels,rate,rate*channels,channels,8)+extra
        return wav(f,payload)
    emit("WAV/CSWARE",".wav",riff_codec(0xff01,bytes(range(256)),fmt_size=18,extra=half(0)))
    vochead=b"Creative Voice File\x1a"+half(26,0x114,0x111f)
    def block(kind,body):return bytes([kind])+len(body).to_bytes(3,"little")+body
    raw8=bytes(i%113+14 for i in range(512))
    emit("VOC",".voc",vochead+block(1,b"\xa6\0"+raw8)+block(2,raw8)+bytes(1),
         variant="PCM 类型 1 和 2")
    emit("VOC",".voc",vochead+block(9,pack(22050)+b"\x10\0"+half(4)+pack(0)+pcm)+bytes(1),
         expected=wave_bytes,variant="PCM 类型 9")
    director=header(36,{0:half(0x200),4:struct.pack(">HHhI",1,0x8051,0,14),
                        18:struct.pack(">IH",len(raw8),22050),35:b"\x3c"})
    emit("SND",".snd",director+mp3,".mp3",mp3,"Director 封装 MP3")
    wpx=header(16,{0:b"WPX\x1aWAV",12:bytes([1,0,2,16])})
    sections=b"\x20\x80\0\0"+pack(48,len(fmt),len(fmt))+b"\x21\x80\0\0"+pack(64,len(pcm),len(pcm))
    emit("WWA",".wwa",wpx+sections+fmt+pcm,expected=wave_bytes,variant="原始 PCM section")
    coef=struct.pack("<14h",256,0,512,-256,0,0,192,64,240,0,460,-208,392,-232)
    wst=header(40,{0:b"WST2",12:coef})+header(2048,{0:bytes([0,0]),2:half(16,16,125,222,100,180)})
    emit("WST",".wst",wst,variant="立体声块")
    waf=header(56,{0:b"WAF\0",6:half(1),8:pack(22050,11025),16:half(32,4,52,7),24:coef,52:pack(32)})
    emit("WAF",".waf",waf+header(32,{0:bytes(1)+half(16,120,100),7:b"\x12\x88\x10"}),variant="单声道块")
    ffa=wav(fmt,bytes(96))
    ffa=ffa[:44]+bytes([0x01,0x30,0x92,0x74,0x8a,0x11])*4
    emit("WA1",".wa1",pack(0)+ffa,variant="类型 0")
    raw_lzss=lzss(wave_bytes)
    emit("WA1",".wa1",pack(len(raw_lzss),len(wave_bytes))+raw_lzss,expected=wave_bytes,variant="LZSS 包装 WAVE")
    emit("WA2",".wa2",b"APCM"+ffa[4:],variant="APCM 四位差分")
    pw=wav(struct.pack("<HHIIHH",1,1,22050,22050,1,8),bytes(range(256)))
    emit("WAV/PW",".pw",b"PW10"+pw[4:],variant="全部压扩码值")
    emit("PCM/KAAS","",pack(256)+half(0x800,0)+pack(22050,0x84be2329)+bytes(range(256)),variant="全部压扩码值")
    comp=bytes([0x13,0x28,0x71,0x49,0x8a,0x31,0x12,0x8a])
    emit("WV1",".wv1",header(48,{0:b"WV1.0\0",10:half(2),14:pack(22050),38:pack(len(comp)*2)})+comp)
    emit("WV5",".wv5",b"WV5A"+half(2)+pack(22050,6,2)+b"\0\x08"+comp+b"\x03\x04\0\x87")
    emit("ADP",".adp",header(196,{0:pack(22050),4:half(2),188:pack(len(comp),196)})+comp)
    emit("ADP/HYPATIA",".adp",b"ADP1"+pack(len(comp),22050)+half(2,0)+comp)
    emit("ADP/CROSSNET",".adp",riff_codec(0xffff,comp,channels=2))
    bits="0"+format(42,"07b")+"10"+"11"+"110"+"00"+"111"+"00011"
    bdat=int(bits.ljust((len(bits)+7)&~7,"0"),2).to_bytes((len(bits)+7)//8,"big")
    wape=wav(struct.pack("<HHIIHH",1,1,22050,22050,1,8),pack(7)+bdat)
    emit("WAPE",".wav",wape[:8]+b"WAPE"+wape[12:],variant="字面量、两级差分和重复")
    way=header(48,{0:b"WADY",5:b"\x02",12:pack(256),32:fmt})+bytes(range(256))
    emit("WAY",".way",way,variant="标量差分和重置")
    adx=header(64,{0:struct.pack(">HHBBBBIIHH",0x8000,60,3,18,4,1,22050,64,500,0x400),58:b"(c)CRI"})
    emit("ADX",".adx",adx+(struct.pack(">H",24)+comp*2)*2+b"\x80\x01\0\x0e"+bytes(14),variant="版本 4 ADPCM")
    rha,mpe=mpeg_rha(mp3)
    emit("RHA",".rha",rha,".mp3",mpe,"模式 0")
    capture=root/"实物来源"/"来源.json"
    if capture.exists():
        origin=read(capture)
        src=root/"实物来源"/origin["payload"]
        assert digest(src)==origin["sha256"]
        emit("OPUS",".opus",src.read_bytes(),".opus",src.read_bytes(),"XP3 真游戏音轨",origin)
        cases[-1]["sample"]="实物原始载荷"
    assert set(owners) == {c["tag"] for c in cases}
    nested=root/"混合输入"
    nested.mkdir(exist_ok=True)
    with zipfile.ZipFile(nested/"audio.zip","w",zipfile.ZIP_DEFLATED) as out:
        for c in cases:
            out.write(root/c["source"],f"voice/{c['id']}/{Path(c['source']).name}")
    dump(root/"本轮样本.json",cases)

def wav_digest(path):
    try:
        with wave.open(str(path),"rb") as w:
            pcm=w.readframes(w.getnframes())
            return dict(channels=w.getnchannels(),rate=w.getframerate(),bits=w.getsampwidth()*8,
                        bytes=len(pcm),codec=1,digest=hashlib.sha256(pcm).hexdigest())
    except wave.Error:
        data=path.read_bytes()
        assert data[:4]==b"RIFF" and data[8:16]==b"WAVEfmt "
        fmt,channels,rate=struct.unpack_from("<HHI",data,20)
        assert fmt==3 and data[36:40]==b"data" and len(data)==44+struct.unpack_from("<I",data,40)[0]
        bits=struct.unpack_from("<H",data,34)[0]
        assert bits==32
        pcm=data[44:]
        return dict(channels=channels,rate=rate,bits=bits,bytes=len(pcm),codec=fmt,digest=hashlib.sha256(pcm).hexdigest())


def verify(root, result, ff, command, prepare=False):
    cases = read(root/"本轮样本.json")
    ref = {r["id"]:r for r in read(root/"原版音频对照.json")}
    result.mkdir(parents=True,exist_ok=True)
    def select(row):
        key=row["id"]
        folder=root/row["selected"]
        run(*command,"--scan",folder,"--report",result/(key+".json"),"--rules-only")
        run(*command,"--extract",folder,"--output",result/key,"--rules-only","--no-compose")
    if not prepare:
        with concurrent.futures.ThreadPoolExecutor(max_workers=3) as pool:
            list(pool.map(select,cases + [dict(id="mix",selected="混合输入")]))
    mix=result/"mix"
    nested={Path(a["name"]).parts[1]:a for a in lines(mix/"assets.jsonl")}
    nested_org={a["id"]:a for a in lines(mix/"整理结果"/"资源清单.jsonl")}
    expected_cases={}
    failures=[]
    for item in cases:
        try:
            key=item["id"]
            project=result/key
            scan=read(result/(key+".json"))
            assert any(r["reader"]==item["owner"] and r["reason"]=="accepted" for r in scan["readerTrials"]),scan["readerTrials"][:3]
            direct,=lines(project/"assets.jsonl")
            entry,=lines(project/"整理结果"/"资源清单.jsonl")
            sub=nested[key]
            playback_result=None
            max_float_error=0.0
            category=item.get("category","语音")
            for asset,row,base in [(direct,entry,project),(sub,nested_org[sub["id"]],mix)]:
                valid = asset["kind"]=="audio" and not asset["error"] and asset.get("payloadReader")==item["owner"]
                assert valid,(asset["kind"],asset["error"],asset.get("payloadReader"))
                assert digest(Path(asset["rawPath"]))==item["sourceSha256"]
                assert row["category"]==category,row
                validated=base/"整理结果"/row["output"]
                assert validated.suffix==item["extension"] and digest(validated)==digest(Path(asset["previewPath"]))
                if item["expected"]:
                    assert digest(validated)==digest(root/item["expected"]), (digest(validated),item["expected"])
                if base==project:playback_result=playback(ff,validated)
                original=ref[key]
                if validated.suffix==".wav":
                    sample=wav_digest(validated)
                    if item["tag"]=="HCA":
                        match=original["decoded"]
                        assert {k:v for k,v in sample.items() if k!="digest"}=={k:v for k,v in match.items() if k!="digest"}
                        count=sample["bytes"]//4
                        observed=struct.unpack(f"<{count}f",validated.read_bytes()[44:])
                        expected=struct.unpack(f"<{count}f",(root/original["referencePcm"]).read_bytes())
                        assert all(math.isfinite(v) for v in observed) and max(abs(v) for v in expected)>0
                        error=max(abs(a-b) for a,b in zip(observed,expected))
                        assert error<=1e-7,error
                        max_float_error=max(error,max_float_error)
                    else:
                        assert sample==original.get("decoded"), (sample,original)
                else:
                    assert original.get("decoded") and original.get("expected")==original["decoded"],original
            coverage=read(project/"运行结果.json")
            assert coverage["unreadablePackages"]==coverage["unexportedEntries"]==0
            tag=item["tag"]
            scopes={"ADX":"版本 4、18 字节通道块和 4 位预测差分。","WA1":"模式 0 和 LZSS 包装标准 WAVE。","WST":"2048 字节立体声 MS ADPCM 块。","WAF":"PCM 整理使用现有 MS ADPCM 通道和块参数。","PWV":"16 字节块和可变长度尾块。","WWA":"原始 PCM 的 0x20/0x21 区段。","OPUS":"单流 Ogg Opus，页序、CRC 和实际播放验证。","RHA":"无附加模式头的 MPEG 重建。","VOC":"8/16 位 PCM 类型 1、2、9。","SND":"Director 结构内的完整 MP3 音轨。","PX/cTRK":"裸 cTRK PCM 和 fPX 内的 Vorbis。"}
            expected_cases[key]={**item,"scope":scopes.get(tag,"已核验所列头部布局与音频样本，导出可试听的标准音频。"),
                    "implementation":"LegacyAudio.cs","category":category,"packaged":True,
                    "reference":"GARbro PCM 采样或标准媒体流一致，并完整试听解码" if tag!="ADX" else
                                "原版从 ADX 格式字段起点解码采样一致，文件夹走标准文件头",**playback_result}
            if tag=="HCA":
                expected_cases[key].update(implementation="HcaAudioPayload.cs、KirikiriMedia.cs",
                    reference="与 GARbro 的 32 位浮点采样逐点核对，误差不超过 1e-7，使用附带 FFmpeg 还原",
                    maxSampleError=max_float_error)
        except (AssertionError,FileNotFoundError,ValueError,KeyError) as e:
            print(item["id"],str(e)[:600])
            failures.append(dict(id=item["id"],error=str(e)[:850]))
    dump(result/"通过.json",list(expected_cases.values()))
    dump(result/"待修.json",failures)
    print(len({r["owner"] for r in expected_cases.values()}),"types passed",len(expected_cases),"samples",len(failures),"failed")
    return int(bool(failures))

if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(root,sys.argv[3])
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4],sys.argv[5:],sys.argv[1]=="recheck"))
