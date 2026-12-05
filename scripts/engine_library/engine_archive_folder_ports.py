"""Validate complete folder paths for another set of independent engine archive directories."""
from pathlib import Path
import hashlib
import struct
import sys

from legacy_archive_folder_ports import field,reserve,verify
from legacy_audio_folder_ports import half,pack
from verify_audio_folder_ports import dump,read


def create(root):
    root.mkdir(parents=True,exist_ok=True)
    owners={r["tag"]:r["owner"] for r in read(root.parent/"封包第四批类型.json")}
    aud=next((root.parent/"音频批次"/"已知载荷").glob("WAZ_*.wav")).read_bytes()
    aud=aud[:-12]+bytes(12)
    png=next((root.parent/"图像批次"/"已知图像").glob("KGP_*.png")).read_bytes()
    entries=[("VO_1.wav",aud,"语音"),("BG_1.png",png,"其他图像")]
    media=aud+png
    cases=[]

    def emit(tag,ext,raw,rows=entries,variant="",aux=None):
        key=f"eng{len(cases)+1:02d}"
        leaf="bundle"+ext
        loc=root/"构造输入"/key
        loc.mkdir(parents=True,exist_ok=True)
        (loc/leaf).write_bytes(raw)
        for path,body in (aux or {}).items():
            (loc/path).write_bytes(body)
        cases.append(dict(id=key,tag=tag,owner=owners[tag],source=key+"/"+leaf,sample="构造文件",variant=variant,
                          sourceSha256=hashlib.sha256(raw).hexdigest(),rows=[
                              dict(name=n,sha256=hashlib.sha256(b).hexdigest().upper(),category=c) for n,b,c in rows]))

    def location(start,rows=entries):
        for n,b,k in rows:
            yield n,b,k,start
            start+=len(b)

    def be(*n):return struct.pack(">"+"I"*len(n),*n)

    def sz24(n):return n.to_bytes(3,"little")
    binary=bytearray(1024+16)
    binary[:9]=sz24(1)+sz24(1)+sz24(3)
    for start,(n,b,_) in zip((256,768),entries):
        binary[start:start+32]=reserve(32,{0:pack(32,len(b)),16:field(n,16)})
        binary[start+32:start+32+len(b)]=b
    binary[1024:]=reserve(16,{0:pack(0x014c4e,16),9:half(2)})
    emit("ALD",".ald",binary,variant="24 位分页偏移及尾记录")

    for wide in (False,True):
        enc="utf-16-le" if wide else "cp932"
        rows=[("VO_1.wav",aud,"语音"),("幕.txt","scene=2\r\n".encode("cp932"),"脚本与配置")]
        table=bytearray("AOIMY01\0".encode(enc)+be(2,0))
        width=32 if wide else 16
        binary=bytearray()
        def crypt_byte(value,p):
            state=0xa3371629
            for digit in f"{p:08x}"[::-1]:
                z=int(digit,16)+1
                state=(p+0xa3371629+((state>>z)|(state<<(32-z))))&0xffffffff
            return value^((state>>(p%16))&255)
        for n,b,_,p in location(len(table)+2*(width+8),rows):
            table.extend(field(n,width,enc)+be(p,len(b)))
            binary.extend(crypt_byte(value,p+j) for j,value in enumerate(b))
        emit("AOIMY/UNICODE" if wide else "AOIMY",".box",table+binary,rows,"大端偏移，按源偏移复核载荷")
    for wide in (False,True):
        width=24 if wide else 32
        v=0x200 if wide else 0x100
        names="".join(e[0]+"\0" for e in entries) if wide else ""
        trailer=pack(len(names),0)+names.encode("utf-16-le") if wide else b""
        start=16+2*width+len(trailer)
        data=b""
        idx=0
        for n,b,_,p in location(start):
            row=pack(idx)+bytes(6)+pack(p,len(b),len(b))+bytes(2) if wide else field(n,19)+pack(p,len(b),len(b))+bytes(1)
            data+=row
            idx+=len(n)+1
        maker=b"VF"+half(v,2,width)+pack(2*width+len(trailer),start+len(media))
        emit("VFS/AOI",".vfs",maker+data+trailer+media,variant="UTF-16 索引" if wide else "CP932 固定目录")

    idx=half(8,1)+pack(3)+bytes(8)+b"".join(field(n,8)+pack(p,len(b)) for n,b,_,p in location(0))
    emit("DSK/PFT",".dsk",media,aux={"bundle.pft":idx},variant="伴随集群表及空记录")

    for magic,width in ((0x798af589,20),(0x798af589,52),(0x978fad8f,100)):
        idx=b"".join(field(n,width)+pack(len(b)) for n,b,_ in entries)
        emit("PAK/SYSTEM21",".pak",pack(magic,12+len(idx),0)+idx+media,variant=f"{width} 字节名称字段")
    graphic=[("frame.gpcf",png,"其他图像"),("layout.gpcf",png,"其他图像")]
    texts=[("rule01.txt",b"stage=1\r\n","脚本与配置"),("rule02.txt",b"stage=2\r\n","脚本与配置")]
    for tag,ext,index_ext,rows in (("SNR",".snr",".snh",texts),("GPC",".gpc",".gph",graphic)):
        idx=b""
        for n,b,_,p in reversed(list(location(0,rows))):
            name=(n[:-5] if tag=="GPC" else n).encode("cp932")
            idx+=bytes((len(name),))+bytes(v^255 for v in name)+pack(p)
        emit(tag,ext,b"".join(b for _,b,_ in rows),rows,aux={"bundle"+index_ext:idx},
             variant="异序伴随索引")

    def shs(raw):
        # Use one short previous-byte overlap within a fixed-width header.
        i=next(i for i in range(1,len(raw)-2) if raw[i-1:i+3]==bytes(4))
        return b"\x1f"+be(i)+raw[:i]+b"\x20"+b"\x1f"+be(len(raw)-i-3)+raw[i+3:]
    packed=shs(aud)
    hbody=pack(len(packed),len(aud))+packed
    hbody2=pack(0,len(png))+png
    for tag,magic,named in (("HIM4",b"Him4",False),("HIM5",b"Him5",True),("HIM5",b"SHS7",True)):
        if named:
            size=sum(6+len(n) for n,_,_ in entries)
            start=16+size
            index=b"".join(bytes((6+len(n),))+be(at)+n.encode("cp932")+b"\0"
                           for n,at in zip((e[0] for e in entries),(start,start+len(hbody))))
            header=magic+pack(1,size,16)+index
            want=entries
        else:
            header=magic+pack(2,16,16+len(hbody))
            want=[("00000.wav",aud,"其他音频"),("00001.png",png,"其他图像")]
        emit(tag,".hxp",header+hbody+hbody2,want,
             variant=magic.decode()+" 压缩和普通条目")

    for named in (False,True):
        if not named:
            start=64
            hdr=reserve(32,{0:b"DDP2",4:pack(2)})
            hdr+=pack(start,len(aud),len(packed),0,start+len(packed),len(png),0,0)
            want=[("bundle#00000.wav",aud,"其他音频"),("bundle#00001.png",png,"其他图像")]
        else:
            size=sum(18+len(n) for n,_,_ in entries)
            start=40+size
            hdr=reserve(40,{0:b"DDP3",4:pack(1),32:pack(size,40)})
            for (n,b,_),p,c in zip(entries,(start,start+len(packed)),(len(packed),0)):
                hdr+=bytes((18+len(n),))+pack(p,len(b),c,0)+n.encode("cp932")+b"\0"
            want=entries
        emit("DDP3" if named else "DDP2",".ddp",hdr+packed+png,want,variant="SHS 字面量与重叠回引")

    names=[n.encode("cp932")+b"\0" for n,_,_ in entries]
    length=sum(16+len(n) for n in names)
    data=b"".join(pack(16+len(n),0,p,len(b))+n for n,(_,b,_,p) in zip(names,location(4+length)))
    emit("DAT/EGO/1",".dat",pack(length)+data+media)
    cmp=b"".join(b"\0"+png[i:i+8] for i in range(0,len(png),8))
    emit("DAT/LNK2",".dat",b"LNK2"+pack(1,4+len(aud),6+len(cmp))+pack(0)+aud+half(1)+pack(len(png))+cmp,
         [("bundle#00000.wav",aud,"其他音频"),("bundle#00001.png",png,"其他图像")],
         variant="条目头和反控制位 LZSS")
    assert set(owners)=={c["tag"] for c in cases}
    dump(root/"构造样本期望.json",cases)


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=="recheck"))
