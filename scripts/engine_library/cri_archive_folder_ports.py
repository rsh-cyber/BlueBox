"""Independent TOC, ITOC and CRILAYLA vectors for the folder extraction path."""
from pathlib import Path
import hashlib
import struct
import sys

from legacy_archive_folder_ports import reserve, verify
from verify_audio_folder_ports import dump,read


def utf_table(columns,records):
    strings=bytearray()
    offsets={}
    blobs=bytearray()
    def text(value):
        if value not in offsets:
            offsets[value]=len(strings)
            strings.extend(value.encode("utf-8")+b"\0")
        return offsets[value]
    def field(typ,val):
        if typ==10:return struct.pack(">I",text(val))
        if typ==11:
            out=struct.pack(">II",len(blobs),len(val))
            blobs.extend(val)
            return out
        return val.to_bytes({0:1,2:2,4:4,6:8}[typ],"big")
    layout=b"".join(bytes((0x50+kind,))+struct.pack(">I",text(name)) for name,kind in columns)
    rows=[b"".join(field(typ,row[name]) for name,typ in columns) for row in records]
    table_id=text("Fixture")
    table=24+len(layout)
    text_base=table+sum(map(len,rows))
    data=text_base+len(strings)
    size=data+len(blobs)
    header=b"@UTF"+struct.pack(">IIIIIHHI",size,table,text_base,data,table_id,len(columns),len(rows[0]),len(rows))
    return header+layout+b"".join(rows)+strings+blobs


def chunk(tag,data,encrypted):
    if encrypted:
        chars=bytearray(data)
        k=0x655f
        for i,c in enumerate(chars):
            chars[i]=c^(k&255)
            k=(k*0x4115)&0xffffffff
        data=chars
    return tag+bytes(4)+struct.pack("<Q",len(data))+data


def layla():
    prefix=(b"intro=scene\r\n"*30)[:256]
    reversed_tail=(b"CBA"*12)+b"TSERP"
    # Following three literals, an overlapping offset of three emits the remainder of the repeated triplets.
    bits="".join("0"+f"{v:08b}" for v in reversed_tail[:3])
    match=len(reversed_tail)-8
    n=match-3
    bits+="1"+"0"*13
    for width in (2,3,5,8):
        take=min(n,(1<<width)-1)
        bits+=f"{take:0{width}b}"
        n-=take
        if take<(1<<width)-1:break
    assert n==0
    bits+="".join("0"+f"{v:08b}" for v in reversed_tail[-5:])
    encoded=bytes(int(bits[i:i+8].ljust(8,"0"),2) for i in range(0,len(bits),8))[::-1]
    return b"CRILAYLA"+struct.pack("<II",len(reversed_tail),len(encoded))+encoded+prefix,prefix+reversed_tail[::-1]


def create(root):
    owner,=read(root.parent/"封包第十批类型.json")
    wav=next((root.parent/"音频批次"/"已知载荷").glob("WAZ_*.wav")).read_bytes()
    png=next((root.parent/"图像批次"/"已知图像").glob("KGP_*.png")).read_bytes()
    cases=[]
    def emit(key,body,items,variant):
        p=root/"构造输入"/key/"bundle.cpk"
        p.parent.mkdir(parents=True,exist_ok=True)
        p.write_bytes(body)
        rows=[dict(name=name,category=category,sha256=hashlib.sha256(data).hexdigest().upper())
              for name,data,category in items]
        cases.append(dict(id=key,source=f"{key}/bundle.cpk",sourceSha256=hashlib.sha256(body).hexdigest(),
                          sample="构造文件",variant=variant,rows=rows,**owner))
    toc_columns=[("ID",4),("FileOffset",6),("FileSize",4),("ExtractSize",4),("FileName",10),("DirName",10)]
    packed,script=layla()
    for encrypt in (False,True):
        toc,content=0x200,0x800
        main=utf_table([("ContentOffset",6),("TocOffset",6)],[dict(ContentOffset=content,TocOffset=toc)])
        payload=[(1,"","vo_1.wav",wav,wav,"语音"),(3,"graphics","画面.png",png,png,"其他图像"),
                 (5,"scenario","meta.txt",script,packed,"脚本与配置")]
        at=content-toc
        types=[]
        items=[]
        pieces=bytearray()
        for id,folder,name,out,stored,category in payload:
            types.append(dict(ID=id,FileOffset=at,FileSize=len(stored),ExtractSize=len(out),FileName=name,DirName=folder))
            items.append(((folder+"/" if folder else "")+name,out,category))
            at+=len(stored)
            pieces+=stored
        out=reserve(content,{0:chunk(b"CPK ",main,encrypt),toc:chunk(b"TOC ",utf_table(toc_columns,types),encrypt)})
        emit("cri_toc_crypt" if encrypt else "cri_toc_plain",out+pieces,items,
             "TOC，UTF 变换，CRILAYLA 重叠回引" if encrypt else "TOC，UTF-8 子目录，CRILAYLA 重叠回引")
    for named in (False,True):
        toc,itoc,content=0x400,0x800,0x1000
        fields=[("ContentOffset",6),("ItocOffset",6),("Align",2)]
        hdr=dict(ContentOffset=content,ItocOffset=itoc,Align=16)
        extra={}
        table1=utf_table([("ID",2),("FileSize",2),("ExtractSize",2)],[dict(ID=1,FileSize=len(wav),ExtractSize=len(wav))])
        table2=utf_table([("ID",2),("FileSize",4),("ExtractSize",4)],[dict(ID=9,FileSize=len(png),ExtractSize=len(png))])
        desc=utf_table([("DataL",11),("DataH",11)],[dict(DataL=table1,DataH=table2)])
        if named:
            fields.append(("TocOffset",6));hdr["TocOffset"]=toc
            rows=[dict(ID=id,FileOffset=0,FileSize=len(body),ExtractSize=len(body),FileName=name,DirName="")
                  for id,body,name in ((1,wav,"vo_1.wav"),(9,png,"bg.png"))]
            extra[toc]=chunk(b"TOC ",utf_table(toc_columns,rows),False)
        prefix=reserve(content,{0:chunk(b"CPK ",utf_table(fields,[hdr]),False),itoc:chunk(b"ITOC",desc,False),**extra})
        data=prefix+wav+bytes((-len(wav))%16)+png
        items=[("vo_1.wav" if named else "00001.wav",wav,"语音" if named else "其他音频"),
               ("bg.png" if named else "00009.png",png,"其他图像")]
        emit("cri_compound" if named else "cri_index",data,items,"TOC 与 ITOC 合并" if named else "ITOC 的 16/32 位目录及对齐")
    dump(root/"构造样本期望.json",cases)


if __name__=="__main__":
    p=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(p)
    else:
        raise SystemExit(verify(p,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=="recheck"))
