"""Exercise in-archive offsets, remapped records and verified game-format profiles."""
import base64
import hashlib
from io import BytesIO
import json
from pathlib import Path
import struct
import sys
import zlib

from PIL import Image

from additional_archive_payload_folder_ports import make_wav
from classic_raster_folder_ports import msb
from legacy_archive_folder_ports import reserve, verify
from legacy_audio_folder_ports import half, pack
from verify_audio_folder_ports import dump, read


def apply_mask(data,key,start=0):
    return bytes(x^key[(start+i)%len(key)] for i,x in enumerate(data))


def lzss(data):
    return b"".join(bytes(((1<<len(data[i:i+8]))-1,))+data[i:i+8] for i in range(0,len(data),8))


def create(root):
    folder=root.parent
    owners=read(folder/"封包第十九批类型.json")
    profiles=read(folder/"封包第十九批参数.json")
    pkg2=base64.b64decode(profiles["pkg2"][0])
    cases=[]
    image=Image.new("RGB",(13,7))
    image.putdata([((i*29)&255,(i*51)&255,(i*93)&255) for i in range(91)])
    def raster(fmt):
        b=BytesIO();image.save(b,fmt);return b.getvalue()
    png,bmp=raster("PNG"),raster("BMP")
    voice=make_wav(1,22050)
    script=b"Name=sample\r\nvoice=voice_001\r\ntext=sample message\r\n"
    wav=("voice_001.wav",voice,"语音")
    picture=("picture.png",png,"其他图像")
    config=("script.txt",script,"脚本与配置")
    items=[wav,picture,config]

    def case(tag,name,raw,rows,details,companions=()):
        key=f"profiled_{len(cases)+1:02d}"
        target=root/"构造输入"/key/name
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(raw)
        sha=lambda x:hashlib.sha256(x).hexdigest()
        row=dict(id=key,source=f"{key}/{name}",sample="构造文件",tag=tag,owner=owners[tag],
                 sourceSha256=sha(raw),variant=details,
                 rows=[dict(name=n,sha256=sha(data).upper(),category=k) for n,data,k in rows])
        if companions:
            row["companionFiles"]=[dict(name=n,sha256=sha(data)) for n,data in companions]
            for n,data in companions:(target.parent/n).write_bytes(data)
        cases.append(row)

    def zname(name,n):
        raw=name.encode("cp932")
        assert len(raw)<n
        return raw.ljust(n,b"\0")

    catalog={"files":{"chapter":{"files":{"script.txt":{"size":len(script),"offset":"0"}}},
                      "picture.png":{"size":len(png),"offset":str(len(script))},
                      "picture_copy.png":{"size":len(png),"offset":str(len(script))}}}
    b=json.dumps(catalog,separators=(",",":")).encode("utf8")
    padded=b.ljust((len(b)+3)&~3,b"\0")
    case("ASAR","bundle.asar",pack(4,8+len(padded),4+len(padded),len(b))+padded+script+png,
         [("chapter/script.txt",script,"脚本与配置"),picture,("picture_copy.png",png,"其他图像")],
         "Pickle 宽度、分层 JSON 索引和共用载荷")
    for version in (3,4):
        payload=bytearray()
        data=bytearray()
        rows=[]
        if version==4:
            title=b"chapter\0"
            data+=pack(len(title))+title+pack(1)+bytes(20)
        for n,b,k in items:
            name=n.encode("ascii")+b"\0"
            data+=pack(len(name))+name
            if version==4:data+=pack(0)
            wire=zlib.compress(b) if n=="script.txt" else b
            data+=pack(len(payload),len(b),0,int(n=="script.txt"),len(wire))
            payload+=wire
            rows.append((f"chapter/{n}" if version==4 else n,b,"语音" if n=="voice_001.wav" else k))
        index=zlib.compress(data)
        fixed=reserve(0x118,{0:pack(version,len(items)+(version==4),0,len(index))})
        case("PAK/MAGI","bundle.pak",fixed+index+payload,rows,
             f"版本 {version} 的压缩目录、存储媒体与压缩脚本")
    for compressed in (False,True):
        rows=[picture,config]
        parts=[]
        idx=[]
        pos=0
        for n,raw,_ in rows:
            data=raw
            if compressed:
                data=pack(len(raw))+msb("".join("0"+f"{value:08b}" if not i or value!=raw[i-1] else "11"
                                               for i,value in enumerate(raw)))
            idx.append(zname(n,20)+pack(pos,len(data)))
            pos+=len(data)
            parts.append(data)
        case("VFS/VNSYSTEM","bundle.vfs",b"VFS File"+pack(compressed,len(rows))+b"".join(idx+parts),rows,
             "16 字节历史环、回引和独立索引" if compressed else "未压缩目录和媒体")

    size=sum(len(b) for _,b,_ in items)
    key=pack(0xd62b5381)
    pos=8+136*len(items)
    index=bytearray()
    store=bytearray()
    for n,b,_ in items:
        index+=zname(n,128)+pack(len(b),pos)
        store+=apply_mask(b,key)
        pos+=len(b)
    case("PKG","bundle.pkg",pack(0,len(items)^int.from_bytes(key,"little"))+apply_mask(index,key)+store,items,
         "目录尾部定位重复掩码，名称、偏移与逐条掩码")
    mask=int.from_bytes(pkg2[:4],"little")
    pos=8+128*len(items);index=bytearray();store=bytearray()
    for count,(n,data,_) in enumerate(items):
        limit=17 if count==1 else 0
        index+=zname(n,116)+pack(len(data),pos,limit)
        encrypted=(limit+3)&~3 if limit else len(data)
        counter=(len(data)//4)&7
        store+=bytes(v^pkg2[((i//4)&counter)*4+(i&3)] if i<encrypted else v for i,v in enumerate(data))
        pos+=len(data)
    case("PKG/2","bundle.pkg",pack(pos^mask,len(items)^mask)+apply_mask(index,pkg2)+store,items,
         "格式参数选择及整段、非四字节部分掩码")

    def lazy_audio(wave):
        key=0x4b5ab4a5
        pcm=wave[44:]
        out=bytearray()
        for value in pcm:
            out.append(value^(key&255))
            key=(value^((key<<9)|((key>>23)&0x1f0)))&0xffffffff
        return pack(0x10000)+wave[20:36]+bytes(2)+pack(len(out))+out
    a=lazy_audio(voice)
    b=pack(1)+voice
    def lazy_index(start,ordinal,offsets):
        groups=[(b"image",(png,)),(b"sound",(a,b))]
        end=4+16*len(groups)
        header=pack(len(groups));records=bytearray()
        i=0
        for group,entries in groups:
            header+=group.ljust(8,b"\0")+pack(end+len(records),len(entries))
            for data in entries:
                records+=half(ordinal)+pack(start+offsets[i],len(data));i+=1
        return header+records
    content=png+a+b
    offsets=[0,len(png),len(png)+len(a)]
    rows=[("image/00000",png,"其他图像"),("sound/00000",voice,"其他音频"),("sound/00001",voice,"其他音频")]
    h=lazy_index(66,1,offsets)
    case("DAT/LAZYCREW","0001.dat",h+content,rows,"同卷目录，原样图像与两种语音头")
    h=lazy_index(0,2,offsets)
    case("DAT/LAZYCREW","data2",content,rows,"第二卷及独立的首卷名称表",[("data",h)])

    def actress_pack(masked, cg=False):
        count=3
        data=bytearray()
        index=bytearray()
        pos=16+32*count
        raw_script=b"N"+script
        packed=b"PAK "+pack(len(lzss(png)),len(png))+lzss(png)
        rows=[wav,picture,("event.scr",raw_script,"脚本与配置")]
        wires=[voice,packed,b"X"+apply_mask(script,actress)] if masked else [voice,png,raw_script]
        for (name,_,_),wire in zip(rows,wires):
            index+=pack(pos,len(wire))+zname(name,24)
            data+=wire
            pos+=len(wire)
        if masked:index=apply_mask(index,actress)
        head=pack(count)+bytes(12)
        if cg:head=apply_mask(head,actress)
        return head+index+data,rows
    for profile_index, encoded in enumerate(profiles["actgs"]):
        actress=base64.b64decode(encoded)
        for variant in ((0,1,2) if profile_index==0 else (1,2)):
            raw,rows=actress_pack(variant!=0,variant==2)
            case("CG/ACTGS" if variant==2 else "DAT/ACTGS","bundle.dat",raw,rows,
                 ["未掩码目录","首偏移选择目录参数、解码脚本与 PAK","头部选参数、解码脚本与 PAK"][variant]+(f"（参数 {profile_index+1}）" if variant else ""))
        frames=[("scene.bmp",bmp,"其他图像"),picture]
        body=bytearray(reserve(0x1000,{0:pack(2)}))
        for n,p,_ in frames:
            data=p if n.endswith(".bmp") else pack(len(p))+lzss(p)
            protected=apply_mask(data[:32],actress)+data[32:]
            body+=apply_mask(pack(len(data))+zname(n,28),actress)+protected
            body+=bytes((-len(data))%16)
        case("CG/ACTGS/2","bundle.cg",body,frames,f"0x1000 起始表、定长对齐、原样位图及展开图像（参数 {profile_index+1}）")

    assert {row["tag"] for row in cases}==set(owners)
    dump(root/"构造样本期望.json",cases)


if __name__=="__main__":
    op,root=sys.argv[1],Path(sys.argv[2])
    if op=="create":create(root)
    else:raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
