"""Construct independent fixtures for fixed, linked and companion archive layouts."""
from pathlib import Path
import hashlib
import struct
import sys
import zlib

from legacy_archive_folder_ports import field, reserve, verify
from legacy_audio_folder_ports import half, lzss, pack
from verify_audio_folder_ports import digest, dump, read


def create(root):
    root.mkdir(parents=True,exist_ok=True)
    owners={r["tag"]:r["owner"] for r in read(root.parent/"封包第二批类型.json")}
    media=root.parent/"音频批次"/"已知载荷"
    aud=next(media.glob("WAZ_*.wav")).read_bytes()
    image=next((root.parent/"图像批次"/"已知图像").glob("CSF_*.bmp")).read_bytes()
    png=next((root.parent/"图像批次"/"已知图像").glob("KGP_*.png")).read_bytes()
    tone=(media/"basis.ogg").read_bytes()
    normal=[("VO_1.wav",aud,"语音"),("BG_1.png",png,"其他图像")]
    binary=b"".join(row[1] for row in normal)
    cases=[]

    def emit(tag,suffix,body,rows=normal,filename=None,variant="",companions=None):
        key=f"b{len(cases)+1:03d}"
        leaf=filename or "bundle"+suffix
        folder=root/"构造输入"/key
        folder.mkdir(parents=True,exist_ok=True)
        raw=folder/leaf
        raw.write_bytes(body)
        for name,content in (companions or {}).items():
            (folder/name).write_bytes(content)
        cases.append(dict(id=key,source=key+"/"+leaf,tag=tag,owner=owners[tag],sample="构造文件",variant=variant,
                          sourceSha256=digest(raw),rows=[dict(name=name,sha256=hashlib.sha256(data).hexdigest().upper(),
                                                            category=kind) for name,data,kind in rows]))

    def records(entries,start):
        for name,data,category in entries:
            yield name,data,category,start
            start+=len(data)

    def alternate_name(ext, width=4, prefix="bundle", kind=None):
        return [(f"{prefix}#{i:0{width}d}{ext[i]}",data,group if kind is None else kind[i])
                for i,(_,data,group) in enumerate(normal)]

    def den(v2,compressed_index):
        key=0x8364b0ea if v2 else 0
        mk=52 if v2 else 24
        encoded=[zlib.compress(aud),png]
        count=len(normal)
        size=sum(mk+len(n.encode("cp932"))+1 for n,_,_ in normal)
        start=48+size if v2 else 24+size
        table=b""
        offset=0 if v2 else start
        for i,(name,raw,_) in enumerate(normal):
            n=name.encode("cp932")+bytes(1)
            row=pack(mk+len(n)^key,offset^key,len(encoded[i])^key,len(raw)^key)
            table+=row+bytes(mk-20)+pack(1 if i==0 else 0)+n
            offset+=len(encoded[i])
        if v2:
            written=zlib.compress(table) if compressed_index else table
            head=reserve(48,{0:b"DAF2",8:pack(count^key),16:pack(len(written)^key,size^key,int(compressed_index),start^key),
                             32:b"\x83",37:b"\x64",42:b"\xb0",47:b"\xea"})
            return head+written+b"".join(encoded)
        return reserve(24,{0:b"DAF1",4:pack(24,count),16:pack(start)})+table+b"".join(encoded)

    emit("DAF1",".daf",den(False,False),variant="直接目录，zlib 条目")
    for compressed in (False,True):
        emit("DAF2",".daf",den(True,compressed),variant="压缩目录" if compressed else "直接目录")

    end=4+len(binary)
    emit("FFA/JDAT",".dat",pack(end)+binary+
         b"".join(field(n,32)+pack(o-4,len(d))+bytes(12) for n,d,_,o in records(normal,4)))
    end=16+len(binary)
    footer=reserve(20,{8:pack(48,2)})
    emit("FFA/ARC",".arc",b"M2TYPE_WAV".ljust(16,b"\0")+binary+
         b"".join(field(n,16)+pack(o,len(d)) for n,d,_,o in records(normal,16))+footer)
    start=50
    emit("DRS",".drs",half(48)+b"".join(field(n,12)+pack(o) for n,_,_,o in records(normal,start))+
         bytes(12)+pack(start+len(binary))+binary)

    trk=b"cTRK"+pack(32+len(aud[44:]),1,32,0,22050)+half(0,1,16,0)+aud[44:]
    emit("PX/IVORY",".px",b"fPX "+pack(8+len(trk))+trk,
         [("voice#0001.trk",trk,"语音")],filename="voice.px")
    scrkey=(0x305325a0,0x306f308c,0x672c5742,0x5c0b5343,0x8457306e,0x72694f5c,0x30423067,0x308b)
    for width,crypt in ((4,False),(8,False),(4,True),(8,True)):
        name_lengths=[len(n.encode("cp932"))+1 for n,_,_ in normal]
        chunks=[8+((l+width+1)&-width) for l in name_lengths]
        tab_bytes=sum(chunks)+8
        start=(8+tab_bytes+7)//8*8 if width==8 else 8+tab_bytes
        current=start
        table=b""
        bodies=bytes(start-8-tab_bytes)
        for (name,data,_),n,reclen in zip(normal,name_lengths,chunks):
            table+=pack(current,len(data))+bytes((n,))+field(name,reclen-9)
            bodies+=data
            current+=len(data)
            if width==8:
                pad=(-current)%8
                bodies+=bytes(pad)
                current+=pad
        table+=bytes(8)
        if crypt:
            table=b"".join(pack(struct.unpack_from("<I",table,i)[0]^scrkey[(i//4)%8]) for i in range(0,len(table),4))
        emit("PAK/ScrPlayer",".pak",(b"pac2" if crypt else b"pack")+pack(tab_bytes)+table+bodies,
             variant=f"{width} 字节目录对齐，{'变换' if crypt else '明文'}索引")
    start=8
    tag_rows=[
        ("VO_1.wav",len(aud),start),("BG_1.png",len(png),start+len(aud))
    ]
    name_list=b""
    slg_rows=b""
    for n,length,at in tag_rows:
        slg_rows+=pack(64+len(name_list),length,at,0)
        name_list+=n.encode("cp932")+b"\0"
    emit("SPD/SLG",".spd",b"SFP\0"+bytes(4)+binary,
         companions={"bundle.spl":reserve(32,{0:b"SFP\0",12:pack(1)})+slg_rows+name_list})
    emit("PKG/ARCHIVE",".pkg",b"PKG "+pack(2)+b"".join(pack(o,len(d)) for _,d,_,o in records(normal,24))+binary,
         alternate_name((".wav",".png"),kind=("其他音频","其他图像")))
    emit("SUD",".sud",pack(len(tone))+tone+pack(4)+b"skip"+pack(len(tone))+tone,
         [("00000.ogg",tone,"语音"),("00001.ogg",tone,"语音")],filename="voice.sud",variant="音轨间夹未知区块")
    emit("IFP",".ifp",reserve(32,{0:b"IAGS_IFP_01     ",16:pack(1),24:pack(48)})+
         half(12,11)+pack(64,len(png),len(image))+half(11,0)+pack(64+len(png)+len(image),len(image),0)+png+image+image,
         [("bundle#00000.png",png,"其他图像"),("bundle#00000M.bmp",image,"其他图像"),("bundle#00001.bmp",image,"其他图像")],
         variant="PNG、BMP、同条目蒙版")
    emit("BIN/Xuse",".bin",pack(1)+b"".join(pack(len(d),o,0,0) for _,d,_,o in records(normal,36))+binary,
         alternate_name((".koe",".png"),kind=("其他音频","其他图像")))
    emit("GD/Xuse",".gd",pack(2)+binary,alternate_name((".wav",".png"),5,kind=("其他音频","其他图像")),
         companions={"bundle.dll":pack(2)+b"".join(pack(o,len(d)) for _,d,_,o in records(normal,4))})
    blocks,table=b"",b""
    for n,d,_ in normal:
        name=n.encode("cp932")
        table+=pack(18+len(blocks))
        header=reserve(32,{0:b"DATA",24:half(len(name)),28:pack(len(d))})
        blocks+=header+bytes((v>>4)|(v<<4)&255 for v in name)+bytes(2)+d
    emit("XARC/XUSE",".xarc",b"XARC"+pack(2)+table+bytes(2)+blocks)
    emit("VOL/ELF",".vol",pack(16,16+len(aud),16+len(binary),0)+binary,
         alternate_name((".wav",".png"),kind=("其他音频","其他图像")))

    chunks=b"".join(pack(len(d),i)+half(len(n))+n.encode("cp932")+d for i,(n,d,_) in enumerate(normal,1))
    emit("ARC/ADVSYS3",".dat",chunks,filename="arc004.dat")
    emit("ARC/TYPES",".arc",chunks)

    emit("DAT/BLD",".dat",reserve(16,{0:b"BLD01\x1a",8:half(2),10:pack(16+len(binary))})+binary+
         b"".join(field(n,12)+pack(len(d)) for n,d,_ in normal))
    emit("DAT/BR",".dat",reserve(24,{8:pack(2,24),16:pack(0,36+len(aud))})+
         b"".join(field(n,36)+d for n,d,_ in normal))
    emit("PAC/VC",".pac",reserve(32,{0:pack(1,2,144,144+len(binary))})+
         b"".join(field(n,32)+pack(len(d),o)+bytes(16) for n,d,_,o in records(normal,0))+binary)
    emit("DAT/TRIANGLE",".dat",pack(3,55)+
         b"".join(field(n,13)+pack(o+len(d)) for n,d,_,o in records(normal,55))+bytes(13)+binary)

    for tag,magic,ext in (("FL2/AARU",b"FL2.0",".fl2"),("FL3/AARU",b"FL3.0",".fl3"),("ML2",b"ML20",".ml2")):
        index=b"".join(pack(len(d))+bytes((len(n)+1,))+n.encode("cp932")+bytes(1) for n,d,_ in normal)
        size=28
        if tag=="FL3/AARU":
            fields={0:magic,8:half(size),10:pack(len(index),size+len(binary),2)}
        else:
            fields={0:magic,6:half(size),8:pack(2,len(index),size+len(binary))}
        emit(tag,ext,reserve(size,fields)+binary+index)
    emit("X/AKATOMBO",".x",half(2)+pack(14,14+len(aud),14+len(binary))+binary,
         alternate_name((".wav",".png"),kind=("其他音频","其他图像")))
    emit("DAT/W/VOICE",".dat",pack(2,16,16+len(aud),16+2*len(aud))+aud+aud,
         [(f"voice#{i:04d}.wav",aud,"语音") for i in range(2)],filename="voice.dat")
    emit("DAT/PACK",".dat",binary,
         companions={"index.idx":b"".join(field(n,52)+pack(o,len(d)) for n,d,_,o in records(normal,0))})
    for tag,ext,wide in (("BND/IDX",".bnd",16),("PAC/IDX",".pac",8)):
        short=[("vo.wav",aud,"语音"),("bg.png",png,"其他图像")]
        emit(tag,ext,binary,short,companions={"bundle.idx":b"".join(
            (field(n,16)+pack(len(d),o) if wide==16 else bytes((len(n),))+field(n,7)+pack(o,len(d)))
            for n,d,_,o in records(short,0))})
    emit("PEL",".pel",half(2)+b"".join(field(n,20)+pack(len(d))+d for n,d,_ in normal))
    emit("DAT/YOUKAI/2",".dat",pack(2)+b"".join(field(n,256)+pack(len(d))+d for n,d,_ in normal))
    emit("DAT/YOUKAI/3",".dat",pack(536,2)+
         b"".join(field(n,256)+pack(len(d),o) for n,d,_,o in records(normal,536))+binary)
    emit("PAQ/FORCE",".paq",pack(2,0,len(aud),0,len(png))+binary,
         alternate_name((".wav",".png"),kind=("其他音频","其他图像")))
    idx=b"\x89HDR"+pack(2)+b"".join(field(n,16)+pack(len(d),o) for n,d,_,o in records(normal,8))
    emit("DAT/PAC",".dat",b"\x89PAC"+pack(2)+binary,filename="101.dat",companions={"100.dat":idx})

    data,table=b"",b""
    for n,d,_ in normal:
        pos=48+len(data)
        tail=len(d)%16
        table+=half(pos//16)+bytes((tail,0))+field(n,12)
        data+=d+bytes((-len(d))%16)
    emit("FLK",".flk",table+half((48+len(data))//16)+bytes(14)+data)
    emit("PAC/PLANTECH",".pac",pack(0,len(image))+image,[("bundle.BMP",image,"其他图像")])
    label=b"BinaryCombineData"
    companions={"bundle.bcl":("[BinaryCombineData]\r\nbundle.bcd\r\n\r\n"+
                             "".join(f"[{n}]\r\n{o}\r\n{len(d)}\r\n\r\n" for n,d,_,o in records(normal,len(label)))).encode("cp932")}
    emit("BCD",".bcd",label+binary,companions=companions)
    emit("DAT/MIRIS",".dat",binary,companions={"bundlel.dat":zlib.compress(
         "".join(f"{n},{len(d)},{o}#" for n,d,_,o in records(normal,0)).encode("cp932"))})
    start=16+sum(40+len(n)+1 for n,_,_ in normal)
    emit("ARC/WITCH",".arc",b"ARC ".ljust(16,b"\0")+b"".join(
         reserve(40,{0:b"DIR ",12:pack(len(n)+1),32:pack(len(d),o)})+n.encode("cp932")+bytes(1)
         for n,d,_,o in records(normal,start))+binary)
    for tag,magic,width in (("DAT/yanepkEx",b"yanepkEx",32),("DAT/yanepkDx",b"yanepkDx",256)):
        data,table=b"",b""
        start=12+2*(12+width)
        for i,(n,d,_) in enumerate(normal):
            packed=lzss(d) if i==0 else d
            table+=field(n,width)+pack(start+len(data),len(d),len(packed))
            data+=packed
        emit(tag,".dat",magic+pack(2)+table+data,variant="原始条目与 LZSS")
    sample=aud[44:]
    wsm1_index_size=16+8+2*(4+16)
    block=b""
    for i in range(2):
        block+=b"\x04"+f"v{i}".encode()+b"\0"+b"\0\0\x01\x10"+pack(22050,wsm1_index_size+i*len(sample),len(sample))
    emit("WSM1",".wsm",b"WSM1"+pack(wsm1_index_size,2,0,24,44)+block+sample+sample,
         [(f"v{i}.wav",aud,"语音") for i in range(2)],filename="voice.wsm")
    assert set(owners)=={a["tag"] for a in cases}
    dump(root/"构造样本期望.json",cases)



def reference_unregistered(root):
    """Read the static Weapon layout independently, then compare BlueBox with the fixture payloads."""
    rows_path=root/"原版构造样本.json"
    reference=read(rows_path)
    selected={r["source"]:r for r in read(root/"构造样本期望.json") if r["tag"]=="DAT/W/VOICE"}
    for i, row in enumerate(reference):
        plan=selected.get(row["source"])
        if not plan:
            continue
        if "error" not in row:
            continue
        path=root/"构造输入"/plan["source"]
        raw=path.read_bytes()
        (count,)=struct.unpack_from("<I",raw)
        offsets=struct.unpack_from(f"<{count+1}I",raw,4)
        assert count>0 and offsets[0]>=8+4*count and offsets[-1]==len(raw)
        result=[]
        for n,(pos,end) in enumerate(zip(offsets,offsets[1:])):
            assert 0<=pos<end<=len(raw) and raw[pos:pos+4]==b"RIFF"
            result.append(dict(name=f"{path.stem}#{n:04d}.wav",sha256=hashlib.sha256(raw[pos:end]).hexdigest().upper()))
        reference[i]=dict(source=row["source"],tag=plan["tag"],owner=plan["owner"],rows=result,referenceMode="source-layout")
    dump(rows_path,reference)

if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(root)
    elif sys.argv[1]=="reference":
        reference_unregistered(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=="recheck"))
