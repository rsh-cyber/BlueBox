"""Folder fixtures for relative records, indexed frames, and split archives."""

from pathlib import Path
import struct
import sys
import zlib

from PIL import Image

from additional_archive_payload_folder_ports import make_wav
from compressed_archive_folder_ports import sha
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import reserve, verify
from legacy_audio_folder_ports import half, pack
from legacy_pack_folder_ports import lzss
from supplemental_archive_folder_ports import fixed_bytes, xor_key
from texture_folder_ports import reverse_rows, rows_with_padding
from verify_audio_folder_ports import dump, read


def make(root):
    owners=read(root.parent/"封包第二十八批类型.json")
    samples=[]
    root.mkdir(exist_ok=False)
    w,h=7,4
    image=Image.new("RGBA",(w,h))
    image.putdata([((23*i+53)&255,(71*i+58)&255,(39*i+91)&255,(29*i+73)&255) for i in range(w*h)])
    png=blob(image)
    bmp=blob(image.convert("RGB"),"BMP")
    voice=make_wav(1,16000)
    ordinary=[("vo_0002.wav",voice,"语音"),("scene.png",png,"其他图像")]

    def emit(tag,leaf,wire,entries,variant,sides=()):
        key=f"vol_{len(samples):02d}"
        base=root/"构造输入"/key
        base.mkdir(parents=True)
        (base/leaf).write_bytes(wire)
        rows=[]
        for name,data,category,*spec in entries:
            row=dict(name=name,sha256=sha(data).upper(),category=category)
            if spec:
                row.update(spec[0])
            rows.append(row)
        case=dict(id=key,tag=tag,owner=owners[tag],source=f"{key}/{leaf}",sourceSha256=sha(wire),
                  variant=variant,rows=rows,sample="构造文件")
        if sides:
            case["companionFiles"]=[dict(name=name,sha256=sha(data)) for name,data in sides]
            for name,data in sides:
                (base/name).write_bytes(data)
        samples.append(case)
        return base

    def pixel_proof(image,reference):
        color=image.convert("RGBA")
        return dict(geometry=[0,0,*color.size],expectedPixels=sha(color.tobytes()),
                    expectedRefPixels=sha(color.tobytes("raw","BGRA")),referenceSha256=sha(reference).upper(),
                    previewOwner="GameRes|GameRes.PngFormat")

    stored_bmp=b"\xbd\xb2"+bmp[2:]
    def electr(rows):
        offset=4+44*len(rows);directory=bytearray(pack(len(rows)));body=bytearray()
        for name,data in rows:
            directory+=fixed_bytes(name,16)+bytes(20)+pack(offset,len(data))
            body+=data
            offset+=len(data)
        return directory+body
    emit("DAT/electr","sound.dat",electr([(n,b) for n,b,c in ordinary]),ordinary,"CP932 定长表，原样条目")
    emit("DAT/electr","b_scene.dat",electr([("screen.raw",stored_bmp)]),
         [("screen.raw",bmp,"其他图像",dict(referenceSha256=sha(stored_bmp).upper()))],
         "位图标记复原")

    stored=b"\x40Q"+half(0xb001)
    sgs_header=b"SGS.DAT 1.00"+pack(2)
    sgs_rows=[(ordinary[0],voice,0),(("chap.txt",b"Q"*13,"脚本与配置"),stored,1)]
    offset=80;directory=bytearray();payload=bytearray()
    for (name,plain,_),data,packed in sgs_rows:
        directory+=fixed_bytes(name,16)+bytes((0,0,0,packed))+pack(len(data),len(plain),offset)
        payload+=data;offset+=len(data)
    emit("DAT/SGS","sgs.dat",sgs_header+directory+payload,[t[0] for t in sgs_rows],"原样及输出相对距离回引")

    idx=bytes(i*8 for i in range(w*h))
    colors=[((i*19+73)&255,(i*29+41)&255,(i*53+61)&255) for i in range(256)]
    chart=Image.new("RGB",(w,h))
    chart.putdata([colors[i] for i in idx])
    palette=b"".join(bytes((b,g,r,0)) for r,g,b in colors)
    frame=lzss(palette+rows_with_padding(reverse_rows(idx,w),w,(w+3)&~3))
    table=reserve(0x6000,{0:fixed_bytes("surface",32)+pack(0,w,h,len(frame))})
    spec=pixel_proof(chart,frame)
    emit("CG/PARSLEY/2","CG",table+frame,
         [("surface",b"","其他图像",spec|{"sha256":None})],"原生调色板、倒序行和压缩画面")
    del samples[-1]["rows"][0]["sha256"]

    def rune_wire(data,key):
        if not key:
            return data
        result=bytearray()
        for i,b in enumerate(data):
            shift=7-((92*key*i*(i+key)) & 0xffffffff)%7
            result.append(((b>>shift)|(b<<(8-shift)))&255)
        return bytes(result)

    rune_rows=[ordinary[0],("scene/素材.png",png,"其他图像")]
    for key in (0,0x81234ab):
        names=pack(19)+rune_rows[1][0].encode("cp932")+b"\0"+pack(7)+rune_rows[0][0].encode("cp932")+b"\0"
        files=[(0,names),(7,voice),(19,png)]
        position=24+12*len(files)
        wire=bytearray(pack(0,0,0,0,key,len(files)))
        body=bytearray()
        for node,data in files:
            wire+=pack(node,position,len(data))
            body+=rune_wire(data,key)
            position+=len(data)
        emit("YK","resources.yk",wire+body,rune_rows,"ID 名称池与随位置轮转" if key else "原样名称与条目")

    dice_row=("scene.txt",b"D"*14,"脚本与配置")
    dice=bytes((1,68,0xef,0x7b))
    index=fixed_bytes(ordinary[0][0],32)+pack(len(voice),len(voice),0,0,0)
    index+=fixed_bytes(dice_row[0],32)+pack(len(dice),len(dice_row[1]),1,len(voice),0)
    emit("RLZ","resource.rlz",b"RLZ2"+pack(2,0,0)+index+voice+dice,[ordinary[0],dice_row],"2 KiB 字典起点与重复引用")

    def emic_xor(b,key,start):
        return bytes(n^key[(i+start)%len(key)] for i,n in enumerate(b))
    key=bytes((i*91+17)&255 for i in range(32))
    for layout in (1,2):
        for enabled in (0,1):
            enc_key=xor_key(key,0xaa if layout==1 else 0xab)
            if layout==1:
                header=b"PACK"+pack(enabled)+enc_key+pack(2)
            else:
                header=b"PACK"+pack(2,enabled)+enc_key
            names=[n.encode("ascii")+b"\0" for n,_,_ in ordinary]
            pos=44+sum(len(n)+12 for n in names);index=bytearray();body=bytearray()
            for name,(_,data,_) in zip(names,ordinary):
                index+=pack(len(name))+name+pack(len(data),pos)
                body+=data;pos+=len(data)
            data=index+body
            wire=header+(emic_xor(data,key,44) if enabled else data)
            emit("PAC/EMIC","data.pac",wire,ordinary,f"第 {layout} 型头部，"+("绝对偏移相关掩码" if enabled else "原样条目"))

    wire=bytearray(b"HG-W"+pack(1)+pack(16,len(voice))+voice)
    emit("MPK/HG","voice.mpk",wire,[("voice#0000",voice,"语音")],"有长度字段，无外置文件名")
    image_wire=bmp[2:]
    wire=bytearray(b"HG-P"+pack(1)+pack(12)+image_wire)
    emit("MPK/HG","art.mpk",wire,[("見本.bmp",bmp,"其他图像",dict(referenceSha256=sha(image_wire).upper()))],
         "外置 CP932 伴随名称与恢复 BMP 文件头",[("00.mpk",xor_key("見本.bmp\r\n".encode("cp932"),10))])

    nmi_raw=b"X"*14
    nmi=b"lz1_"+b"T"+pack(len(nmi_raw))+b"\x01X"+half(10)
    index_pos=19
    body_start=index_pos+48
    def record(core,ext,size,offset):
        return fixed_bytes(core,8)+ext+bytes(1)+pack(size,0,offset)
    table=record("VO_001",b"WAV",len(voice),body_start)+record("SCENE",b"TXZ",len(nmi),body_start+len(voice))
    emit("BND/NMI","voice.bnd",reserve(index_pos,{0:b"Bind ver.0",13:half(2),15:pack(index_pos)})+table+voice+nmi,
         [("VO_001.WAV",voice,"语音"),("SCENE.TXT",nmi_raw,"脚本与配置")],"原样 WAV 与 lz1_ 扩展名恢复")

    comp=zlib.compress(png)
    floor=4096
    def mpf_row(name,offset,size,unpacked,deleted=False):
        label=name.encode("utf-16le")
        return pack(528+len(label),int(deleted))+struct.pack("<q",offset)+pack(0,size,unpacked)+bytes(500)+label
    index=(mpf_row(ordinary[0][0],0,len(voice),len(voice))+
           mpf_row("old.txt",0,0,0,True)+
           mpf_row(ordinary[1][0],len(voice),len(comp),len(png)))
    compressed=zlib.compress(index)
    whole=reserve(floor,{0:b"MPF2",8:pack(len(compressed)),16:pack(floor),32:compressed})+voice+comp
    emit("DAT/MPF2","pack.dat",whole,ordinary,"单文件、原样、删除条目和 zlib")
    cut=floor+len(voice)+3
    part_1,part_2=whole[cut:cut+35],whole[cut+35:]
    emit("DAT/MPF2","pack.dat",whole[:cut],ordinary,"单个图像流横跨主包及两个分卷",
         [("pack.a01",part_1),("pack.a02",part_2)])
    missing=root/"缺卷输入"
    missing.mkdir()
    (missing/"pack.dat").write_bytes(whole[:cut])
    (missing/"pack.a02").write_bytes(part_2)

    native=image.tobytes("raw","BGRA")
    frames=[image,Image.frombytes("RGBA",(w,h),reverse_rows(native,w*4),"raw","BGRA")]
    rows=[];pos=36;directory=bytearray();body=bytearray()
    for i,im in enumerate(frames):
        wire=zlib.compress(im.tobytes("raw","BGRA"))
        directory+=pack(pos,len(wire));body+=wire;pos+=len(wire)
        rows.append((f"frames#{i:04d}",b"","其他图像",pixel_proof(im,wire)))
    for legacy in (True,False):
        fields = pack(2,w,h,75) if legacy else pack(32,w,h,1)
        emit("SQZ", "frames.sqz", b"SQZ1"+fields+directory+body, rows,
             "本机原版的总帧数布局" if legacy else "公开源码的成对帧数布局")
        for row in samples[-1]["rows"]:
            del row["sha256"]
        if not legacy:
            samples[-1]["referenceMode"]="source-layout"

    assert set(owners)=={row["tag"] for row in samples}
    dump(root/"构造样本期望.json",samples)


def paired_sqz_oracle(root):
    cases = [case for case in read(root/"构造样本期望.json") if case.get("referenceMode")=="source-layout"]
    output = read(root/"原版构造样本.json")
    for case in cases:
        source = case["source"]
        raw = (root/"构造输入"/source).read_bytes()
        assert raw[:4]==b"SQZ1"
        _, w, h, pairs = struct.unpack_from("<IIII",raw,4)
        rows = []
        for n, (offset, length) in enumerate(struct.iter_unpack("<II",raw[20:20+16*pairs])):
            stored = raw[offset:offset+length]
            pixels = zlib.decompress(stored)
            assert len(pixels)==4*w*h
            rows.append(dict(name=f"frames#{n:04d}",sha256=sha(stored).upper(),pixels=sha(pixels)))
        assert len(rows)==2*pairs
        output = [row for row in output if row["source"]!=source]
        output.append(dict(source=source,tag="SQZ",owner=case["owner"],referenceMode="source-layout",rows=rows))
    dump(root/"原版构造样本.json",output)


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        make(root)
    elif sys.argv[1]=="reference":
        paired_sqz_oracle(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=="recheck"))
