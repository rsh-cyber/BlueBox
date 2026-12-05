"""Verify legacy bank indexes, script payloads and uncommon archive codecs."""

from pathlib import Path
import sys
import zlib

from PIL import Image

from additional_archive_payload_folder_ports import make_wav
from bitmap_wrapper_folder_ports import msb_bits
from colormap_folder_ports import bitmap_tokens
from compressed_archive_folder_ports import PNG, sha
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import reserve, verify
from legacy_audio_folder_ports import half, pack
from legacy_pack_folder_ports import lzss
from supplemental_archive_folder_ports import fixed_bytes, pe_prefix
from verify_audio_folder_ports import dump, read


def butterfly_wire(plain):
    result=bytearray()
    at=0
    while at<len(plain):
        value=plain[at]
        run=1
        while at+run<len(plain) and run<287 and plain[at+run]==value:
            run+=1
        if value==0 and run>=3:
            result+=bytes((0xff,run-32)) if run>=32 else bytes((0xe0+run-1,))
        elif value!=0 and run>=2:
            run=min(run,33)
            result+=bytes((0xc0+run-2,value))
        else:
            wings=0
            while wings<32 and at+2*wings+1<len(plain) and plain[at+2*wings]==0 and plain[at+2*wings+1]!=0:
                wings+=1
            if wings>=2:
                result+=bytes((0xa0+wings-1,))+plain[at+1:at+2*wings:2]
                run=2*wings
            elif at>=3 and plain[at:at+3]==plain[at-3:at] and at+3<=len(plain):
                run=3
                g=1024-3
                result+=bytes((((run-2)<<2)|(g>>8),g&255))
            else:
                run=1
                result+=bytes((0x80,value))
        at+=run
    return pack(len(plain))+result+b"\x7f\xff"


def little(values):
    result=0
    length=0
    for value,width in values:
        result|=value<<length
        length+=width
    return result.to_bytes((length+7)//8,"little")


def rare_bitmap(data):
    values=[]
    offset=0
    for word in bitmap_tokens(data,30):
        if isinstance(word,int):
            values.extend([(1,1),(word,8)])
            offset+=1
        else:
            count,distance=word
            values.extend([(0,1),((offset-distance+1)&1023,10),(count-2,5)])
            offset+=count
    return msb_bits(values)


def build(root):
    root.mkdir(exist_ok=False)
    owners=read(root.parent/"封包第三十一批类型.json")
    cases=[]
    w,h=8,4
    image=Image.new("RGBA",(w,h))
    image.putdata([((19*i+13)&255,(73*i+58)&255,(17*i+83)&255,(49*i+61)&255) for i in range(w*h)])
    rgb=image.convert("RGB")
    bmp=blob(rgb,"BMP")
    png=blob(image)
    voice=make_wav(1,16000)
    script="数値と配置を記録する\n".encode("cp932")
    rows=[("vo_0001.wav",voice,"语音"),("figure.png",png,"其他图像")]

    def emit(tag,leaf,data,choices,variant,sides=()):
        key=f"secondary_{len(cases):02d}"
        target=root/"构造输入"/key/leaf
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(data)
        entries=[]
        for name,body,category,*extra in choices:
            entry=dict(name=name,category=category)
            if body is not None:
                entry["sha256"]=sha(body).upper()
            if extra:
                entry.update(extra[0])
            entries.append(entry)
        case=dict(id=key,tag=tag,owner=owners[tag],source=f"{key}/{leaf}",sourceSha256=sha(data),
                  sample="构造文件",rows=entries,variant=variant)
        if sides:
            case["companionFiles"]=[dict(name=n,sha256=sha(b)) for n,b in sides]
            for name,body in sides:
                (target.parent/name).write_bytes(body)
        cases.append(case)

    stored=lzss(png)
    wrapped=pack(0,12,len(png),len(stored))+stored
    flagged=pack(0,12,0x80000000|len(voice))+voice
    pos=28;packed=bytearray(pack(3));payload=bytearray()
    for item in (png,wrapped,flagged):
        packed+=pack(pos,len(item));payload+=item;pos+=len(item)
    emit("BIN/?","voice.bin",packed+payload,
         [("voice#00000",png,"其他图像"),("voice#00001.png",png,"其他图像"),("voice#00002.wav",voice,"语音")],
         "普通条目、原样包装和 LZSS 包装")
    compressed_script=lzss(script)
    emit("BIN/?","msg.bin",pack(1,12,len(script),len(compressed_script))+compressed_script,
         [("msg#00000",script,"脚本与配置")],"独立消息包布局")

    for wide in (False,True):
        for scramble in (False,True):
            name_size=64 if wide else 32
            pos=12+2*(name_size+12)
            table=bytearray();payload=bytearray()
            names=[rows[0],("背景.png",png,"其他图像")]
            for i,(name,data,_) in enumerate(names):
                n=name.encode("utf-16le" if wide else "cp932").ljust(name_size,b"\0")
                packed=lzss(data) if i else data
                table+=n+pack(len(data),len(packed) if i else 0,pos)
                payload+=packed;pos+=len(packed)
            if scramble:
                table=bytearray(((v<<4)&255)|(v>>4) for v in table)
            head=b"PACK"+pack(len(names),int(scramble))
            emit("PAK/HCSYSTEM","archive.pak",head+table+payload,names,
                 ("UTF-16" if wide else "CP932")+(" 半字节交换目录" if scramble else " 原样目录"))

    zipped=zlib.compress(png)
    yox_body=b"YOX\0"+pack(2,len(png),0)+zipped
    for width in (8,16):
        pos=16+len(voice)+len(yox_body)
        table=pack(16,len(voice))+bytes(width-8)+pack(16+len(voice),len(yox_body))+bytes(width-8)
        emit("DAT/YOX","bundle.dat",b"YOX\0"+pack(0,pos,2)+voice+yox_body+table,
             [("00000.wav",voice,"其他音频"),("00001.png",png,"其他图像")],f"{width} 字节尾表和 zlib")

    bmp_blank=blob(Image.new("RGB",(16,8),(0,0,0)),"BMP")
    packed_frames=[butterfly_wire(data) for data in (bmp,bmp_blank)]
    piso=16+4*3
    table=pack(piso,piso+len(packed_frames[0]),piso+sum(map(len,packed_frames)))
    emit("DAT/PITA","scene.dat",b"PITA"+pack(2,0,0)+table+b"".join(packed_frames),
         [("00000.bmp",bmp,"其他图像"),("00001.bmp",bmp_blank,"其他图像")],"位图游程、长零填充与回引")

    ume="scene.scr"
    out=b"A"*10
    u=pack(len(out))+bytes((0x40,65^0x42,0x16,0))
    def ume_row(name,at,data):
        label=name.encode("ascii")
        return bytes([len(label)])+label+bytes(6)+pack(len(data),at)
    directory=ume_row(rows[0][0],0,voice)+ume_row(ume,len(voice),u)
    emit("PK","bundle.pk",voice+u+directory+pack(len(directory)),
         [rows[0],(ume,out,"脚本与配置")],"变长尾目录与脚本 LZ 回引及异或")

    arch_script=pack(len(script))+bytes([len(script)-1])+script
    base=2+12+18
    tables=(half(3)+pack(len(png),len(arch_script),len(voice))+
            pack(base)+half(0)+pack(base+len(png))+half(1)+pack(base+len(png)+len(arch_script))+half(2))
    emit("DAT/ARCH","ARCHPAC.DAT",tables+png+arch_script+voice,
         [("0-000000",png,"其他图像"),("1-000001",script,"脚本与配置"),("2-000002",voice,"其他音频")],
         "三段索引、脚本长度、图像和音频自动归档")

    for sig,key,alpha in ((0x3d66,0xce032adb,True),(0x59e8,0xd36050ec,False)):
        raw=image.tobytes("raw","BGRA")
        parsed=lzss(raw)
        key=pack(key)
        stored=bytes(v^key[i&3] for i,v in enumerate(parsed))
        frame=pack(w,h,len(stored),int(alpha))+stored
        source=pack(sig,0)+pack(*([len(frame)]*255))+frame
        canon=(image if alpha else rgb.convert("RGBA"))
        row=dict(geometry=[0,0,w,h],referenceSha256=sha(frame).upper(),expectedPixels=sha(canon.tobytes()),
                 expectedRefPixels=sha(canon.tobytes("raw","BGRA")),previewOwner=PNG)
        emit("IMP","gallery.imp",source,[("gallery#000",None,"其他图像",row)],
             "对应头参数、RGBA" if alpha else "对应头参数、BGRX")

    ska_plain=b"Z"*10
    ska=b"LS8B"+pack(len(ska_plain),0)+bytes((2,90,0xf6,0xff))
    row=bytearray()
    for name,ext,data,offset in (("vo_0001","wav",voice,56),("scene","txt",ska,56+len(voice))):
        row+=fixed_bytes(name+"\0"+ext,16)+pack(offset,len(data))
    emit("SKA/SOHFU","bundle.ska",b"IPF2"+pack(2)+row+voice+ska,
         [rows[0],("scene.txt",ska_plain,"脚本与配置")],"分字段扩展名、普通数据和 LS8B 交叠回引")

    def ncmb(data,length,codec):
        return reserve(44,{0:b"NCMB01",16:pack(len(data)),36:pack(length,codec)})+data
    letters=b"AB"*16
    tree=pack(256,2,32,65,0xffffffff,0,66,0xffffffff,0,256,65,66)+b"\x55"*4
    nor_rows=[(rows[1],png),(rows[0],ncmb(voice,len(voice),0x1f4)),
              (("config.txt",script,"脚本与配置"),ncmb(script,len(script),0x67)),
              (("script.txt",letters,"脚本与配置"),ncmb(tree,len(letters),2))]
    names=[r[0][0].encode("ascii")+b"\0" for r in nor_rows]
    pos=16+sum(8+len(n) for n in names)
    table=bytearray();body=bytearray()
    for label,(_,piece) in zip(names,nor_rows):
        table+=pack(pos,len(piece))+label
        body+=piece;pos+=len(piece)
    emit("NOR","bundle.nor",reserve(16,{0:pack(len(names)),4:b"NRCOMB01\0"})+table+body,
         [r[0] for r in nor_rows],"无包装、NCMB01 两种存储头和显式 Huffman 树")

    packed= little([(0,1),(81,8),(1,1),(0,1),(0,1),(0,8),
                    (1,1),(15,4),(0,2),(0,1),(0,8),
                    (1,1),(15,4),(3,2),(5,10),(0,1),(0,8)])
    arf_rows=[("voice/vo.wav",voice,voice,"语音"),("",b"skip",b"",""),("scene.txt",packed,b"Q"*40,"脚本与配置")]
    names=[name.encode("cp932") for name,_,_,_ in arf_rows]
    pos=4+sum(9+len(n) for n in names)
    table=bytearray(pack(len(names)));data=bytearray()
    for label,(_,stored,plain,_) in zip(names,arf_rows):
        table+=pack(pos,len(plain))+bytes([len(label)])+label
        data+=stored;pos+=len(stored)
    emit("ARF","voice.arf",table+data,[(name,plain,col) for name,_,plain,col in arf_rows if name],
         "分层条目名、空槽与 LSB 式字面和回引")

    r=rare_bitmap(bmp)
    table=pack(0,len(r),len(bmp))*715
    index=pe_prefix().ljust(0x3a9a0,b"\0")+table
    emit("X/RARE","PP.X",r,[(f"PP#{i:05d}.BMP",bmp,"其他图像") for i in range(715)],
         "固定 PE 伴随表、715 个地址及 1KiB 字典", [("seisen.exe",index)])

    assert set(owners)=={c["tag"] for c in cases}
    dump(root/"构造样本期望.json",cases)


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        build(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=="recheck"))
