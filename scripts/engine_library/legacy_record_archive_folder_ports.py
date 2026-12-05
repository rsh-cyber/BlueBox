"""Exercise legacy archive layouts through selected-folder scans and exports."""
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import struct
import sys
import zlib

from PIL import Image

from additional_archive_payload_folder_ports import make_wav
from legacy_archive_folder_ports import reserve, verify
from legacy_audio_folder_ports import half, pack
from legacy_pack_folder_ports import lzss, xored
from verify_audio_folder_ports import dump, read


def fixed_name(name,size):
    text=name.encode("cp932")
    assert len(text)<=size
    return text.ljust(size,b"\0")


def create(root):
    owners=read(root.parent/"封包第二十二批类型.json")
    cases=[]
    pcm=make_wav(1,12000)
    pcm_stereo=make_wav(2,16000)
    png=BytesIO()
    pic=Image.new("RGBA",(6,4))
    pic.putdata([(i*11,i*7,i*3,i*9+30) for i in range(24)])
    pic.save(png,"PNG")
    image=("frame.png",png.getvalue(),"其他图像")
    voice=("voice_1.wav",pcm,"语音")
    script=("台詞.txt",b"line=script data\r\nvoice=voice_1\r\n","脚本与配置")
    quoted=("scene.txt",b"line with CRLF\r\nnext line\r\n","脚本与配置")
    repeated=("repeat.txt",b"Z"*19,"脚本与配置")
    morning_ring=b"\x01Z\xf0\xff"
    space=("space.txt",b" "*18,"脚本与配置")

    def case(tag,leaf,blob,rows,variant,companions=()):
        key=f"legacy_{len(cases)+1:02d}"
        folder=root/"构造输入"/key
        folder.mkdir(parents=True,exist_ok=True)
        (folder/leaf).write_bytes(blob)
        row=dict(id=key,tag=tag,owner=owners[tag],source=f"{key}/{leaf}",
            sourceSha256=sha256(blob).hexdigest(),sample="构造文件",variant=variant,
            rows=[dict(name=n,sha256=sha256(b).hexdigest().upper(),category=k) for n,b,k in rows])
        if companions:
            row["companionFiles"]=[dict(name=n,sha256=sha256(b).hexdigest()) for n,b in companions]
            for name,content in companions:
                (folder/name).write_bytes(content)
        cases.append(row)

    def carrier(body,flags):
        stored=lzss(body) if flags&2 else body
        if flags&1:
            stored=xored(stored,255)
        return pack(12+len(stored),flags,len(body))+stored

    samples=[voice,image,script,quoted]
    for directory_flags in (0,1,2,3):
        index=bytearray(pack(len(samples)))
        payload=bytearray()
        for (name,body,_),flags in zip(samples,(3,2,1,0)):
            wire=carrier(body,flags)
            index+=fixed_name(name,260)+pack(len(payload),len(wire))
            payload+=wire
        case("ARC/~ARCHIVE","scenario.arc",
            bytes.fromhex("BEADBCB7B6A9BAFF")+carrier(index,directory_flags)+payload,
            samples,f"目录处理标志 {directory_flags} 及四种条目模式")

    for stored in (False,True):
        index=bytearray(b"arcx"+pack(2)+bytes(8))
        payload=bytearray()
        rows=[voice,image] if stored else [(script[0],script[1],"剧情脚本"),image]
        for name,body,_ in rows:
            wire=body if stored else pack(len(body))+lzss(body)
            index+=fixed_name(name,16)+pack(len(wire),80+len(payload))+bytes(8)
            payload+=wire
        case("ARC/arcx","wav.arc" if stored else "scene.arc",index+payload,rows,
            "以 wav 封包名识别直接存储" if stored else "目录及压缩条目")

    payload=bytearray()
    index=bytearray(pack(2)+bytes(28))
    for (name,body,_),packed in zip([script,image],[True,False]):
        encoded=lzss(body)
        wire=reserve(36,{0:b"ACMPRS03",20:pack(len(encoded))})+encoded if packed else body
        index+=fixed_name(name+(".pr3" if packed else ""),256)+pack(len(wire),576+len(payload))+bytes(8)
        payload+=wire
    case("DAT/SAKURA","resource.dat",index+payload,[script,image],"PR3 名称和 ACMPRS03 压缩层")

    index=bytearray(pack(2,0x0102)+bytes(24))
    payload=bytearray()
    for name,body,_ in [script,image]:
        index+=fixed_name(name,256)+pack(len(body),576+len(payload))+bytes(8)
        payload+=body
    case("DAT/SAKURA","resource.dat",index+payload,[script,image],"非零目录字段、无 PR3 的明文条目")

    table=bytearray(0xc000)
    payload=bytearray()
    for i,(name,body,_) in enumerate([script,voice]):
        wire=lzss(body) if i==0 else body
        table[16*i:16*(i+1)]=fixed_name(name,16)
        struct.pack_into("<I",table,0x8000+4*i,len(table)+len(payload))
        struct.pack_into("<I",table,0xa000+4*i,len(body))
        payload+=wire
    trailer=b"MUGI-tail"
    struct.pack_into("<II",table,0x8008,len(table)+len(payload),len(table)+len(payload)+len(trailer))
    case("BIN/MUGI","bundle.bin",table+payload+trailer,[script,voice],"分列目录、压缩和末尾不导出的标记槽")

    payload=bytearray()
    index=bytearray()
    for (name,body,_),compressed in zip([image,script],[False,True]):
        wire=lzss(body) if compressed else body
        index+=fixed_name(name,128)+pack(*[v^0xcacaca for v in
            (len(body) if compressed else 0,len(wire),420+len(payload))])
        payload+=wire
    case("DAT/NekoSDK","resource.dat",index+bytes(140)+payload,[image,script],"三处目录字段掩码和混合载荷")

    for suffix in ("cdt","pdt","vdt","ovd"):
        index=bytearray()
        payload=bytearray()
        rows=[image,voice]
        for i,(name,body,_) in enumerate(rows):
            wire=lzss(body) if i==1 else body
            index+=fixed_name(name,16)+pack(len(wire),len(body),i,len(payload))
            payload+=wire
        footer=b"RK1\0"+pack(len(rows),len(payload))
        case("CDT","archive."+suffix,payload+index+footer,rows,f".{suffix} 与尾部目录及 LZSS")

    index=bytearray()
    payload=bytearray()
    for i,(name,body,_) in enumerate([space,image]):
        wire=b"CMP_"+pack(len(body),0)+b"\0\0\x0f" if i==0 else body
        index+=fixed_name(name,16)+pack(64+len(payload),len(wire))
        payload+=wire
    case("IFL","test.ifl",b"IFLS"+pack(64,2)+index+bytes(4)+payload,[space,image],"CMP_ 空格填充字典回引与原样条目")

    index=bytearray()
    payload=bytearray()
    for i,(name,body,_) in enumerate([script,voice]):
        wire=b"LZ"+pack(0,len(body))+lzss(body) if i==0 else body
        index+=fixed_name(name,12)+pack(len(wire))
        payload+=wire
    case("DL1","resource.dl1",
        reserve(16,{0:b"DL1.0\x1a",8:half(2),10:pack(16+len(payload))})+payload+index,
        [script,voice],"连续载荷、尾部目录及 LZ 条目")

    payload=bytearray(bytes(6))
    index=bytearray(reserve(16,{0:b"ARC1.00",8:pack(2)}))
    for i,(name,body,_) in enumerate([repeated,voice]):
        wire=b"LZSS"+pack(len(body))+morning_ring if i==0 else body
        data=name.encode("cp932")
        index+=pack(1-i,len(body),len(wire),len(payload))+xored(data,128).ljust(32,b"\0")
        payload+=wire
    case("BIN/ARC1","resource.bin",payload,[repeated,voice],"LST 伴随目录、异或名称和 0xFF0 字典",[
         ("resource.lst",index)])

    for morning,length in [(False,12),(False,31),(True,32)]:
        rows=[repeated,image]
        start=20 if morning else 12
        index=bytearray()
        payload=bytearray()
        for i,(name,body,_) in enumerate(rows):
            wire=b"DSFF"+pack(0 if morning else len(body))+morning_ring if i==0 else body
            index+=pack(len(wire),start+(12+length)*2+len(payload),0)+fixed_name(name,length)
            payload+=wire
        if morning:
            key=0x921a37f2
            index=bytearray(v^pack(key)[i%4] for i,v in enumerate(index))
            head=b".FRC"+pack(key,0,2,0)
        else:
            head=b"WCW\0"+pack(2,0)
        case("TTD/MORNING" if morning else "TTD/MELONPAN","resource.ttd",head+index+payload,rows,
             "目录四字节掩码及 DSFF 载荷" if morning else f"{length} 字节名称与 DSFF 字典")

    header=b"FILECMB-DATA-LIST-IN\n"
    marked=b"DJCODE NLINE-ENCODE\n"+xored(script[1],255)
    encoded=bytearray(quoted[1])
    skip=False
    for i,b in enumerate(quoted[1]):
        if skip:
            skip=False
        elif quoted[1][i:i+2]==b"\r\n":
            skip=True
        else:
            encoded[i]=b^255
    mixed=b"DJCODE NLINE-NO-ENCODE\n"+encoded
    rows=[script,quoted,image]
    payload=b"".join([marked,mixed,image[1]])
    offset=len(header)+sum(len(r[0].encode("cp932"))+23 for r in rows)+9
    index=bytearray(header)
    for (name,_,_),wire in zip(rows,[marked,mixed,image[1]]):
        index+=name.encode("cp932")+f"\t{offset:010d}\t{offset+len(wire):010d}\n".encode()
        offset+=len(wire)
    index+=b"LIST-END\n"
    assert offset==len(index)+len(payload)
    case("DAT/DJSYSTEM","resource.dat",index+payload,rows,"两种脚本文本掩码和未编码图像")

    rows=[script,quoted,voice]
    index=bytearray(half(len(rows)^0x8080))
    payload=bytearray(bytes(3))
    for (name,body,_),prefix in zip(rows,[7,len(quoted[1]),0]):
        fields=fixed_name(name,34)+half(prefix)+pack(len(body),2+44*len(rows)+len(payload))
        index+=xored(fields,128)
        payload+=xored(body[:prefix],128)+body[prefix:]
    case("DAT/YaneSDK","resource.dat",index+payload,rows,"文件头的部分掩码、整项掩码及明文")

    rows=[("story/台詞.txt",script[1],script[2]),voice,image]
    index=bytearray(pack(len(rows)))
    payload=bytearray()
    for name,_,_ in rows:
        name_bytes=name.encode("cp932")
        full=name_bytes+bytes(11)
        stored=zlib.compress(full)
        index+=pack(len(name_bytes),len(full),len(stored))+stored
    offset=len(index)+12*len(rows)+5
    for _,body,_ in rows:
        wire=zlib.compress(body)
        index+=pack(offset+len(payload),len(wire),len(body))
        payload+=wire
    case("PAC/MyAdv","resource.pac",index+bytes(5)+payload,rows,"zlib 名称字段和独立的载荷流")

    rows=[script,quoted]
    directory=pack(len(rows))+b"".join(fixed_name(name,32)+pack(len(body)) for name,body,_ in rows)
    data=xored(zlib.compress(directory+b"".join(r[1] for r in rows)),0x21)
    case("PMX","scenario.pmx",data,rows,"总载荷 zlib 与 0x21 外层")

    index=bytearray(b"NPSR"+pack(2)+bytes(8))
    payload=bytearray()
    for name,body,_ in [script,image]:
        name_bytes=name.encode("cp932")
        index+=reserve(40,{0:bytes((len(name_bytes),))+name_bytes,28:pack(len(body),96+len(payload))})
        payload+=xored(body,0x66)
    case("IKS","resource.iks",index+payload,[script,image],"长度前缀 CP932 和已登记的 0x66 掩码")

    rows=[voice,("voice_002.wav",pcm_stereo,"语音")]
    index=[]
    payload=bytearray()
    for name,wav,_ in rows:
        leaf=Path(name).stem.encode("cp932")
        index.append(bytes((len(leaf),))+xored(leaf,255)+pack(len(payload)))
        payload+=b"\x40"+wav[20:36]+wav[40:44]+wav[44:]
    case("SND","voice.snd",payload,rows,"SNH 乱序索引、单声道及双声道 PCM",
         [("voice.snh",b"".join(reversed(index)))])

    assert {c["tag"] for c in cases}==set(owners)
    dump(root/"构造样本期望.json",cases)


if __name__=="__main__":
    mode,root=sys.argv[1],Path(sys.argv[2])
    if mode=="create":
        create(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
