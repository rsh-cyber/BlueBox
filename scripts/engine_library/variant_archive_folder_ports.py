"""Build fixtures for linked archives, decoded index layouts and companion engine payloads."""
from pathlib import Path
import hashlib
import struct
import sys

from additional_picture_folder_ports import bitbytes
from legacy_archive_folder_ports import field,reserve,verify
from legacy_audio_folder_ports import half,pack
from verify_audio_folder_ports import dump,read


def create(root):
    root.mkdir(parents=True,exist_ok=True)
    owners={r["tag"]:r["owner"] for r in read(root.parent/"封包第五批类型.json")}
    media=root.parent/"音频批次"/"已知载荷"
    aud=next(media.glob("WAZ_*.wav")).read_bytes()
    ogg=(media/"basis.ogg").read_bytes()
    picture=next((root.parent/"图像批次"/"已知图像").glob("KGP_*.png")).read_bytes()
    bitmap=next((root.parent/"图像批次"/"已知图像").glob("CSF_*.bmp")).read_bytes()
    script="flag=2\n再会。".encode("cp932")
    entries=[("VO_1.wav",aud,"语音"),("BG_1.png",picture,"其他图像")]
    cases=[]

    def emit(tag,suffix,raw,pairs=entries,variant=""):
        key=f"variant{len(cases)+1:02d}"
        loc=root/"构造输入"/key
        loc.mkdir(parents=True,exist_ok=True)
        p=loc/("bundle"+suffix)
        p.write_bytes(raw)
        cases.append(dict(id=key,tag=tag,owner=owners[tag],source=key+"/"+p.name,sample="构造文件",variant=variant,
                          sourceSha256=hashlib.sha256(raw).hexdigest(),rows=[
                             dict(name=n,sha256=hashlib.sha256(b).hexdigest().upper(),category=k) for n,b,k in pairs]))

    def positions(rows,at):
        for name,raw,category in rows:
            yield name,raw,category,at
            at+=len(raw)

    def tree(symbols):
        if len(symbols)==1:return "0"+f"{symbols[0]:08b}"
        n=len(symbols)//2
        return "1"+tree(symbols[:n])+tree(symbols[n:])
    prefix=tree(list(range(256)))
    def huff(raw):return pack(len(raw))+bitbytes(prefix+"".join(f"{b:08b}" for b in raw))
    encoded=huff(script)
    pair=[("scene.scr",script,"脚本与配置"),entries[0]]
    first=field("scene.scr",16)+pack(64,len(encoded))+bytes(8)
    second=field("VO_1.wav",16)+pack(32+len(encoded),len(aud))+bytes(8)
    emit("AOS",".aos",first+second+bytes(32)+encoded+aud,pair,"链式目录和 Huffman 脚本")
    second=huff(picture)
    index=field("scene.scr",32)+pack(0,len(encoded))+field("image.cmp",32)+pack(len(encoded),len(second))
    emit("AOSv2",".aos",reserve(273,{0:pack(0,273+len(index),len(index))})+index+encoded+second,
         [pair[0],("image.abm",picture,"其他图像")],"Huffman 脚本和 .cmp 条目")

    page1=reserve(792,{0:field("scene.scr",12)+pack(1584,len(encoded)),24:b"\xff",36:pack(792)})
    page2=reserve(792,{0:field("VO_1.wav",12)+pack(1584+len(encoded),len(aud))})
    emit("FGA",".fga",page1+page2+encoded+aud,pair,"双页索引链接及 Huffman 载荷")

    emit("BIN/Dogenzaka/2",".bin",pack(3,0,len(aud),len(aud)+len(picture))+aud+picture,
         [("bundle#0000.wav",aud,"其他音频"),("bundle#0001.png",picture,"其他图像")])
    mg=[entries[0],("背景.bmp",bitmap,"其他图像")]
    index=b""
    for n,b,_,off in positions(mg,108):
        index+=field(n,32,"utf-8")+pack(off,0,0,len(b))
    emit("MGPK0",".mgpk",b"MGPK"+pack(0,2)+index+aud+bitmap,mg,"UTF-8 名称和原始条目")

    names=[n.encode("cp932") for n,_,_ in entries]
    table=reserve(80,{0:b"MIKO",10:half(0x1001),16:pack(2),22:b"DFNM",36:b"NDIX",76:b"CTIF"})
    h=bytearray(table)
    nbytes=b""
    for i,name in enumerate(names):
        struct.pack_into("<I",h,42+8*i,len(h)+len(nbytes))
        nbytes+=reserve(10,{0:half(0x1001),6:half(len(name))})+bytes(c^0x56 for c in name)
    ofs=len(h)+len(nbytes)
    struct.pack_into("<Q",h,26,ofs)
    data=b""
    room=bytearray(reserve(30,{0:b"CADR"}))
    for i,(_,b,_) in enumerate(entries):
        struct.pack_into("<Q",room,6+12*i,ofs+len(room)+len(data))
        data+=reserve(30,{0:b"DATA",24:pack(len(b))})+b
    emit("ARC/Xuse",".arc",h+nbytes+room+data,variant="NDIX、CTIF 和 CADR 目录")

    sounds=[entries[0],("VO_2.ogg",ogg,"语音")]
    start=28
    end=start+len(aud)+len(ogg)
    directory=b""
    for idx in (1,0):
        name=sounds[idx][0].encode("cp932")+b"\0"
        directory+=pack(4+len(name),idx)+name
    emit("060/POG",".060",reserve(16,{0:b"POG\0",4:pack(end,2)})+pack(start,start+len(aud),end)+aud+ogg+
         pack(2)+directory,sounds,"逆序名称表、WAV 与 Ogg")

    def dos_name(text):
        nm,ext=text.rsplit(".",1)
        return field(nm,8)+field(ext,4)
    data=aud+picture
    start=50
    table=b"".join(dos_name(n)+pack(pos) for n,_,_,pos in positions(entries,start))
    emit("A98",".pak",half(3)+table+bytes(12)+pack(start+len(data))+data,variant="名称与尾偏移")
    start=52
    offsets=pack(0,start,0,start+len(aud))
    table=b"".join(dos_name(n)+pack(len(b)) for n,b,_ in entries)
    emit("A98",".pak",half(0x4000,2)+offsets+table+data,variant="语音格式独立目录")

    mask=b"\x38\x72\x9b\x36\x00\x5e\x71\x90"
    for schema in read(root.parent/"AVC布局参数.json"):
        start=schema["HeaderOffset"]
        keyAt=schema["KeyOffset"]
        rel=128
        h=bytearray(reserve(start+rel,{start:b"ARCHIVE\0",start+16:pack(rel,276,0,0,2)}))
        for j in range(start,len(h)):h[j]^=mask[(j-start)%8]
        h[keyAt:keyAt+8]=bytes(c^mask[i] for i,c in enumerate(b"packing!"))
        table=b""
        for n,b,_,pos in positions(entries,rel+276*2):
            table+=reserve(276,{1:field(n,256),264:pack(pos,len(b))})
        tail=table+aud+picture
        emit("AVC",".dat",h+bytes(c^mask[(rel+i)%8] for i,c in enumerate(tail)),
             variant=f"头偏移 {start}，目录与载荷同时还原")
    assert set(owners)=={c["tag"] for c in cases}
    dump(root/"构造样本期望.json",cases)


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=="recheck"))
