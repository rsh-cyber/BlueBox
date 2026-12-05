"""Exercise named archive variants from folder discovery through organized output."""
from pathlib import Path
import hashlib
import struct
import sys

from legacy_archive_folder_ports import field, reserve, verify
from legacy_audio_folder_ports import half, pack
from verify_audio_folder_ports import dump, read


def lzss_literals(data):
    groups = (data[i:i+8] for i in range(0, len(data), 8))
    return b"".join(bytes(((1 << len(group)) - 1,)) + group for group in groups)


def create(root, substitution_table):
    owners = {row["tag"]: row["owner"] for row in read(root.parent/"封包第十二批类型.json")}
    wave = next((root.parent/"音频批次"/"已知载荷").glob("WAZ_*.wav")).read_bytes()
    png = next((root.parent/"图像批次"/"已知图像").glob("KGP_*.png")).read_bytes()
    scripts = b"image=bg_1.png\r\nvoice=vo_1.wav\r\n"
    voice = ("vo_1.wav", wave, "语音")
    picture = ("bg_1.png", png, "其他图像")
    text = ("event.txt", scripts, "脚本与配置")
    base = [voice, picture]
    cases = []

    def emit(tag, suffix, data, rows, variant, name="bundle", companions=()):
        key = f"layout{len(cases)+1:02d}"
        target = root/"构造输入"/key/(name+suffix)
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        for filename, content in companions:
            (target.parent/filename).write_bytes(content)
        cases.append(dict(id=key,tag=tag,owner=owners[tag],source=f"{key}/{target.name}",sample="构造文件",
                          sourceSha256=hashlib.sha256(data).hexdigest(),variant=variant,
                          rows=[dict(name=n,sha256=hashlib.sha256(b).hexdigest().upper(),category=k) for n,b,k in rows]))

    def xor(data, mask):
        return bytes(value^mask for value in data)

    for ver in (1, 2):
        members=base+[("scene.txt",bytes(18)+scripts,"脚本与配置")] if ver==2 else base
        payloads=[wave,xor(png,255),b"\xfe\x00\x0f"+xor(scripts[:7],255)+lzss_literals(xor(scripts[7:],255))] if ver==2 else [wave,png]
        start=8+sum(9+len(n) for n,_,_ in members)
        index=bytearray()
        for (name,plain,_),payload in zip(members,payloads):
            name_bytes=name.encode("ascii")
            index+=pack(start,len(plain))+bytes([len(name_bytes)])+(xor(name_bytes,255) if ver==2 else name_bytes)
            start+=len(payload)
        emit("AST",".ast",f"ARC{ver}".encode()+pack(len(members))+index+b"".join(payloads),members,
             "原始 ARC1" if ver==1 else "变换名称、反相 PNG 和使用初始字典的 LZSS")

    acd=b"ACD\0"+pack(len(scripts))+scripts
    wrapped=lzss_literals(png)
    cmp_data=b"CMP\0"+pack(0,12)+reserve(17,{5:pack(len(wrapped))})+wrapped
    payloads=[wave,cmp_data,acd[:8]+xor(acd[8:],255)]
    members=[voice,("bg_1.cmp",png,"其他图像"),("entry.acd",acd,"脚本与配置")]
    index=lzss_literals(b"".join(field(row[0],30)+pack(sum(map(len,payloads[:i])),len(wire))
        for i,(row,wire) in enumerate(zip(members,payloads))))
    emit("ARC/ADVENGINE",".arc",b"arc\0"+pack(1,3,24+len(index),len(index),3*38)+index+b"".join(payloads),
         members,"LZSS 目录、CMP 压缩与 ACD 字节反相")

    tables=substitution_table.read_bytes()
    for mode in (0, 1):
        index=bytearray()
        data=bytearray()
        for i,(name,raw,k) in enumerate(base):
            offset=4+2*72+len(data)
            index+=field(name,64)+pack(offset,len(raw))
            if mode==1:
                key=0 if i==0 else 127
                table=tables[key*256:key*256+256]
                inverse=bytes(table.index(j) for j in range(256))
                data+=raw.translate(inverse)+pack(key)
            else:data+=raw
        emit("PAK/ABOGADO",".pak",half(2,mode)+index+data,base,
             "第 0 和 127 号查表变换" if mode else "明文目录及载荷")

    nested=[voice,("chapter/bg_1.png",png,"其他图像")]
    cmp_img=lzss_literals(png)
    b=b"\x87\x9b\x94\x8f\x9a\x91\x9e\x86"+pack(2)
    start=12+2*272
    b+=field(voice[0],260)+pack(start,len(wave),len(wave))
    b+=field(nested[1][0],260)+pack(start+len(wave),len(png),len(cmp_img))
    emit("ARC/CARRIERE",".arc",b+wave+cmp_img,nested,"子目录、大于源长的 LZSS")

    for compressed in (False,True):
        stored=lzss_literals(wave) if compressed else wave
        outer=pack(1,12,len(stored)|(0 if compressed else 0x80000000))+stored
        idx=pack(2,20,len(outer),20+len(outer),len(outer))
        names=[(f"voice#{i:05d}"+(".waz" if compressed else ".wav"),wave,"语音") for i in range(2)]
        emit("BIN/Dogenzaka",".bin",idx+outer+outer,names,
             "嵌套记录及 LZSS 音频" if compressed else "嵌套记录及直接 PCM 文件",name="voice")

    for version,width in ((b"K",16),(b"2",32)):
        source=b"PJADV\0"+scripts
        wire=bytes(c^((0xc5+0x5c*i)&255) for i,c in enumerate(source))
        members=[voice,("textdata.bin",source,"脚本与配置")]
        names=b"".join(field(t[0],width) for t in members)
        idx=pack(0,len(wave),len(wave),len(wire))
        emit("GAMEDAT",".dat",b"GAMEDAT PAC"+version+pack(2)+names+idx+wave+wire,members,f"{width} 字节名称及文本掩码")

    start=4+272*2
    idx=bytearray()
    for (name,raw,_),storage,pos in zip(nested,(wave,cmp_img),(start,start+len(wave))):
        n=name.encode("ascii")
        enc=bytes((c+len(n)+1-i)&255 for i,c in enumerate(n))
        idx+=enc.ljust(260,b"\0")+struct.pack(">3I",len(storage),len(raw),pos)
    emit("ARC/AI6WIN",".arc",pack(2)+idx+wave+cmp_img,nested,"变化名称、大端位移与 LZSS")

    start=16+2*272
    idx=field("vo_1.wav",256)+struct.pack("<qII",start,len(wave),0)
    idx+=field("chapter;bg_1.png",256)+struct.pack("<qII",start+len(wave),len(png),0)
    emit("SZS",".szs",b"SZS130__"+pack(0,2)+idx+xor(wave+png,0x90),nested,"64 位偏移、路径分号及全条目掩码")

    def name_field(value):
        b=value.encode("ascii")
        return bytes((len(b),))+b

    for method in (1,2):
        story=bytes((i*17)&255 for i in range(1059))
        plain=b"SCR "+pack(1,method,6,len(story))+story
        masked=bytearray(story)
        state=6
        for i in range(len(story)//4):
            if i%256==0:state=(~state if method==2 else int(state==0))&0xffffffff
            state=(state+0x7654321)&0xffffffff
            for j in range(4):masked[4*i+j]^=(state>>(j*8))&255
        changes=plain[:20]+masked
        n=name_field("chapter")+name_field("vo_1.wav")+name_field("entry.txt")
        start=16+16+32+len(n)
        idx=pack(0xffffffff,1,0,2)+pack(start,len(wave),0,0)+pack(start+len(wave),len(changes),0,0)
        emit("PAK0/EGO",".dat",b"PAK0"+pack(start,2,2)+idx+n+wave+changes,
             [voice,("chapter/entry.txt",plain,"脚本与配置")],f"目录树及 SCR 方式 {method} 跨 256 字循环")

    for variant in ("PD","PD2A","RD1.0"):
        if variant.startswith("PD"):
            length=16 if variant=="PD2A" else 10
            wire=reserve(length,{0:variant.encode(),length-4:pack(len(scripts))})+lzss_literals(scripts)
            plain=scripts
        else:
            first=b"CHAPTER"
            wire=reserve(14,{0:b"RD1.0",6:half(14),10:pack(3)})+bytes((0,len(first)))+first+b"\x03\x0d\x00!\x05?"
            plain=first+b"!"*13+b"?"*5
        idx=pack(4)
        for off,n,payload in ((0,voice[0],wave),(len(wave),text[0],wire)):
            n=n.encode("ascii")
            idx+=pack(off,len(payload))+bytes((len(n),))+n
        idx+=pack(0xffffffff)
        data=reserve(28,{0:b"FL4.0",8:half(28),10:pack(len(idx),28+len(wave)+len(wire))})+wave+wire+idx
        emit("FL4/AARU",".fl4",data,[voice,(text[0],plain,text[2])],variant+" 条目及独立原始音频")

    setup=b"AB"+(b"\x00AB"*6)[:16]
    cmp=b"\x03AB\x0d\x00"
    payload=reserve(10,{6:pack(len(setup))})+cmp
    for version in (0,1):
        start=6+2*22 if version==0 else 6
        index=field(voice[0],12)+half(0)+pack(len(wave),start)
        index+=field(text[0],12)+half(1)+pack(len(payload),start+len(wave))
        catalog=b"Cat0"+half(2) if version==0 else b"Cat1"+half(2)+lzss_literals(index)
        data=b"Lib0"+half(0)+(index if version==0 else b"")+wave+payload
        emit("LIB/SYSTEM98",".lib",data,[voice,(text[0],setup,text[2])],
             f"Cat{version} 伴随索引及大小端不同的 LZSS 回引",companions=[("bundle.cat",catalog)])

    for major,flags,layout in ((4,0,b"GsPack4"),(5,3,b"DataPack5"),(5,2,b"GsPack5")):
        width=72 if major==4 else 104
        idx=b"".join(reserve(width,{0:field(name,64),64:pack(at,len(raw))})
                     for (name,raw,_),at in zip(base,(0,len(wave))))
        if flags&1:
            encoded=lzss_literals(idx)
            packed=bytes(v^(i&255) for i,v in enumerate(encoded))
            stored=len(packed)
        else:packed,stored=idx,0
        def transform(raw,name):
            h=0
            for c in name:h=(h*37+(ord(c)|32))&0xffffffff
            key=pack(h)
            end=len(raw)//4*4
            return bytes(v^key[i%4] for i,v in enumerate(raw[:end]))+raw[end:]
        data=b"".join(transform(raw,name) if flags&2 else raw for name,raw,k in base)
        emit("GsPack",".pak",reserve(72,{0:layout,48:half(1,major),52:pack(stored,flags,2,72+len(packed),72)})+packed+data,
             base,"版本 "+str(major)+"，目录和载荷标志 "+str(flags))

    wires=[lzss_literals(wave),lzss_literals(png)]
    idx=reserve(48,{0:pack(0,len(wires[0]),len(wave)),24:pack(len(wires[0]),len(wires[1]),len(png))})
    cipher=0xa9
    packed=bytes(v^(i&cipher) for i,v in enumerate(lzss_literals(idx)))
    head=reserve(208,{0:b"GsSYMBOL5BINDATA",164:pack(208,2),184:pack(208,len(packed),cipher,48,208+len(packed))})
    emit("GsData",".dat",head+packed+b"".join(wires),[("00000",wave,"语音"),("00001",png,"其他图像")],
         "数字目录索引和两个原生载荷",name="voice")

    def linname(n):
        n=n.encode("ascii")
        return half(len(n))+xor(n,255)
    first=linname(voice[0]);second=linname(text[0])
    out=b"ABABABABABA"
    payload=pack(len(out))+b"\xc0AB\xef\x32\xf3"
    start=8+len(first)+len(second)+20
    emit("ARC/LIN2",".arc",b"LIN2"+pack(2)+first+pack(start,len(wave))+half(2)+second+
         pack(start+len(wave),len(payload))+half(1)+wave+payload,[voice,(text[0],out,text[2])],
         "压缩与普通声轨，验证两个高低位半字节回引")

    def uf_name(n,size,flag):
        n=n.encode("ascii")
        return pack(len(n))+xor(n,255)+half(flag)+pack(size)
    bits="1"+f"{ord('A'):08b}"+"1"+f"{ord('B'):08b}"+"0"+f"{1:012b}"+f"{8:04b}"
    packed=bytes(int(bits[i:i+8].ljust(8,"0"),2) for i in range(0,len(bits),8))
    out=b"AB"*6
    idx=uf_name(voice[0],len(wave),0)+uf_name("/event.txt",len(packed),1)
    payload=idx[:len(uf_name(voice[0],len(wave),0))]+wave+uf_name("/event.txt",len(packed),1)+pack(len(out))+packed
    emit("ARC/UF01",".arc",b"UF01"+pack(len(payload)+8)+payload+pack(len(idx))+idx,
         [voice,(text[0],out,text[2])],"位级回引、去除路径前导符及后置目录")

    for with_size in (False,True):
        payload=pack(len(scripts))+lzss_literals(scripts)
        if with_size:payload=pack(len(payload)+4)+payload
        idx=b""
        for (name,raw,k),flag,offset in zip((voice,text),(0,1),(88,88+len(wave))):
            field_name=xor(name.encode("ascii"),255).ljust(31,b"\0")
            idx+=field_name+bytes((flag,))+pack(len(payload) if flag else len(raw),offset)
        emit("PAK/LAC",".pak",b"LAC\0"+pack(2)+idx+wave+payload,[voice,text],
             "带存储长度的 LZSS" if with_size else "单长度字段的 LZSS")

    assert {c["tag"] for c in cases}==set(owners)
    dump(root/"构造样本期望.json",cases)


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":create(root,Path(sys.argv[3]))
    else:raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=="recheck"))
