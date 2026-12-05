"""Verify older studio archives, including their index and payload transforms."""
from pathlib import Path
import hashlib
import struct
import sys
import zlib

from legacy_archive_folder_ports import field,reserve,verify
from legacy_audio_folder_ports import pack,half
from verify_audio_folder_ports import dump,read


def create(root):
    owners={r["tag"]:r["owner"] for r in read(root.parent/"封包第十一批类型.json")}
    wave=next((root.parent/"音频批次"/"已知载荷").glob("WAZ_*.wav")).read_bytes()
    png=next((root.parent/"图像批次"/"已知图像").glob("KGP_*.png")).read_bytes()
    script=b"scene=03\r\nLINE 'sample'\r\n"
    entries=[("vo_1.wav",wave,"语音"),("bg_1.png",png,"其他图像")]
    cases=[]
    def emit(tag,suffix,archive,rows=entries,variant="",name="bundle"):
        key=f"studio{len(cases)+1:02d}"
        p=root/"构造输入"/key/(name+suffix)
        p.parent.mkdir(parents=True,exist_ok=True)
        p.write_bytes(archive)
        cases.append(dict(id=key,tag=tag,owner=owners[tag],source=f"{key}/{p.name}",sample="构造文件",
                          sourceSha256=hashlib.sha256(archive).hexdigest(),variant=variant,
                          rows=[dict(name=n,sha256=hashlib.sha256(b).hexdigest().upper(),category=k) for n,b,k in rows]))
    def pos(rows,offset):
        for n,b,k in rows:
            yield n,b,k,offset
            offset+=len(b)
    def lzs(x):
        return b"".join(bytes(((1<<len(x[i:i+8]))-1,))+x[i:i+8] for i in range(0,len(x),8))
    def msb(bits):
        return bytes(int(bits[i:i+8].ljust(8,"0"),2) for i in range(0,len(bits),8))
    def huffman(x):
        lookup={}
        def for_chars(a,path):
            if len(a)==1:
                lookup[a[0]]=path
                return "0"+f"{a[0]:08b}"
            m=len(a)//2
            return "1"+for_chars(a[:m],path+"0")+for_chars(a[m:],path+"1")
        tree=for_chars(sorted(set(x)),"")
        return msb(tree+"".join(lookup[c] for c in x))

    tail=bytes(4)+zlib.compress(script)
    state=0x3977141b
    altered=bytearray(tail)
    for i in range(0,len(tail),4):
        state=((state<<3)|(state>>29))&0xffffffff
        for j in range(min(4,len(altered)-i)):altered[i+j]^=(state>>(8*j))&255
        state=(state+0x3977141b)&0xffffffff
    key=0x84
    for i in range(len(altered)):
        altered[i]=(altered[i]+key)&255
        key=(key+0x99*(((i&15)+2)//3))&255
    compressed=b"SNR\x1a"+bytes(8)+altered
    header=b"DAF\x1a"+pack(2)+pack(72,len(wave))+field("vo_1.wav",24)+pack(72+len(wave),len(compressed))+field("scene.snr",24)
    emit("ARC/DAF",".daf",header+wave+compressed,[entries[0],("scene.snr",script,"脚本与配置")],
         "SNR 双层变换及 zlib")

    def ads_name(name):
        return bytes(c^255 for c in name.encode("cp932")).ljust(260,b"\0")
    repeat=b"ABC"*24+b"!\r"
    rle=b"\0ABC\1"+pack(24)+b"\0!\r"
    child=4+8+260+272+264
    data=child+8+272
    header=pack(data,1,1)+ads_name("ROOT")+ads_name("vo_1.wav")+pack(len(wave),data,0)+pack(child)+ads_name("sub")
    leaf=pack(0,1)+ads_name("event.txt")+pack(len(rle),data+len(wave),1)
    emit("PAC/ADS",".pac",header+leaf+wave+rle,[entries[0],("sub/event.txt",repeat,"脚本与配置")],"目录树和三字节 RLE")

    z=zlib.compress(script)
    packed=b"ZLB\0"+pack(0,len(script),len(z))+z
    names=["vo_1.wav","scenario/sub.txt"]
    at=12+sum(13+len(n) for n in names)
    table=b"".join(pack(off,len(data),mode)+n.encode()+b"\0" for n,data,mode,off in
                   ((names[0],wave,1,at),(names[1],packed,0,at+len(wave))))
    emit("AAR",".red",b"AAR\0"+pack(0,2)+table+wave+packed,[entries[0],(names[1],script,"脚本与配置")],
         "可读名称与 ZLB 压缩")

    grp=b"GRP\0"+half(0,0,2,2)+bytes((43,49,77,167))*4
    cmp=zlib.compress(grp)
    text=b"SCR\0"+script
    start=48
    table=pack(21,start,len(grp),len(cmp),68,start+len(cmp),len(text),0)
    emit("AMI",".ami",b"AMI\0"+pack(2,start,0)+table+cmp+text,
         [("00000015.grp",grp,"其他图像"),("00000044.scr",text,"脚本与配置")],"编号、解压和原生图像")

    packed=lzs(script)
    rows=[entries[0],("scenario.scr",script,"脚本与配置")]
    size=4+sum(9+len(n.encode("cp932")) for n,_,_ in rows)
    payload=b""
    idx=b""
    for ((name,data,_),body) in zip(rows,(wave,packed)):
        n=name.encode("cp932")
        idx+=bytes((len(n),))+bytes((b+len(n)+1-i)&255 for i,b in enumerate(n))+struct.pack(">II",size+len(payload),len(body))
        payload+=body
    emit("PK/BANANA",".pk",pack(2)+idx+payload,rows,"变长名字、大端记录与脚本解压")

    text=reserve(104,{0:b"GsWIN SC File",92:pack(0,len(script))})+script
    text_obfuscated=text[:104]+bytes(b^i for i,b in enumerate(text[104:]))
    rows=[entries[0],("layout.txt",text,"脚本与配置")]
    index=field("vo_1.wav",16)+pack(0,len(wave))+field("layout.txt",16)+pack(len(wave),len(text))
    emit("PAK/CHERRY",".pak",pack(2,8+len(index))+index+wave+text_obfuscated,rows,"固定目录及嵌套脚本文本掩码")

    def pairs(cipher):
        out=bytearray(cipher)
        for i in range(0,len(cipher)-1,2):
            out[i],out[i+1]=cipher[i+1]^51,cipher[i]^204
        return bytes(out)
    def cherry_entry(data):
        b=bytearray(data)
        for at,key in ((0,0xa53cc35a),(4,0x35421005),(16,0xcf42355d)):
            b[at:at+4]=pack(int.from_bytes(b[at:at+4],"little")^key)
        return b[:24]+pairs(b[24:])
    records=field("vo_1.wav",16)+pack(0,len(wave))+field("bg_1.png",16)+pack(len(wave),len(png))
    for ver,compress,mapped in ((2,0,0),(2,1,0),(3,1,1)):
        idx=pairs(lzs(records)) if compress else records
        base=28+len(idx)
        count=2^0xbc138744 if mapped else 2
        pos_field=base^0x64e0ba23 if mapped else base
        wire=bytes(cherry_entry(wave)+cherry_entry(png)) if mapped else wave+png
        emit("PAK/CHERRY2",".pak",f"CHERRY PACK {ver}.0".encode()+b"\0"+pack(compress,count,pos_field)+idx+wire,
             variant="声明长度、目录压缩和载荷变换" if mapped else f"第 {ver} 型，"+("压缩目录" if compress else "固定目录"))

    def zlc(data):
        return b"ZLC2"+pack(len(data))+b"".join(bytes(1)+data[i:i+8] for i in range(0,len(data),8))
    for width,locked in ((16,False),(24,False),(24,True)):
        cooked=zlc(zlc(png)) if locked else zlc(png)
        rows=[("vo_1.wav",wave,"语音"),("background12.png" if width==16 else "long_background_12.png",png,"其他图像")]
        if width==16:rows[1]=("bg_1.png",png,"其他图像")
        start=4 if locked else 4+2*(width+8)
        a=pack(start,len(wave))+field(rows[0][0],width)+(bytes(4) if locked else b"")
        b=pack(start+len(wave),len(cooked))+field(rows[1][0],width)+(bytes(4) if locked else b"")
        if locked:
            key=b"\x08\x6b\x2f\xa0"
            idx=bytes(c^key[i%4] for i,c in enumerate(a+b))
            data=pack(0x80000002)+wave+cooked+idx+key+pack(4+len(wave)+len(cooked))
        else:data=pack(2)+a+b+wave+cooked
        emit("FPK",".fpk",data,rows,"尾部异或表与两层 ZLC2" if locked else f"{width} 字节名称与单层 ZLC2")

    for mode in (1,2):
        cmp=lzs(png)
        wire=huffman(cmp) if mode==2 else cmp
        at=16+3*48
        idx=reserve(3*48,{0:field("vo_1.wav",32),36:pack(at,len(wave),len(wave)),
                          48:field("bg_1.png",32),83:bytes((mode,)),84:pack(at+len(wave),len(cmp),len(png)),
                          132:pack(at+len(wave)+len(wire))})
        emit("TPF",".tpf",b"TPF FILE"+pack(0,2)+idx+wave+wire,variant="Huffman 再接 LZSS" if mode==2 else "LZSS 条目")

    wire=b"ABC\0\x18\x03\0\0\0DONE"
    plain=b"ABC"*9+b"\0DONE"
    stored=pack(len(wire),0)+wire
    rows=[entries[0],("rules.txt",plain,"脚本与配置")]
    idx=reserve(96,{0:field("vo_1.wav",16),16:pack(0,0,len(wave)),48:field("rules.txt",16),
                    64:pack(len(wave),len(plain),len(stored))})
    emit("AAP",".aap",reserve(24,{0:b"FPARC10\0",16:pack(24,2)})+idx+wave+stored,rows,"字面量、零和重叠回引")

    assert {c["tag"] for c in cases}==set(owners)
    dump(root/"构造样本期望.json",cases)


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=="recheck"))
