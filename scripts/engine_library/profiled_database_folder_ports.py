"""Exercise PMaster, AIMS, Eve and Cyberworks archive layouts."""
from pathlib import Path
import gzip
import hashlib
import json
import struct
import sys
import zlib

from PIL import Image
from cryptography.hazmat.decrepit.ciphers.algorithms import Blowfish
from cryptography.hazmat.primitives.ciphers import Cipher, modes

from additional_archive_payload_folder_ports import make_wav
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import pack, reserve, lzss, verify
from legacy_audio_folder_ports import half
from supplemental_archive_folder_ports import fixed_bytes
from verify_audio_folder_ports import dump, read

def sha_upper(data):
    return hashlib.sha256(data).hexdigest().upper()

def read_gzip(path):
    with gzip.open(path,"rt",encoding="utf8") as src:
        return json.load(src)

def p_master_wire(data,seed):
    lid=0xffffffff
    x=(2281*seed+59455)&lid
    prev=(x^(x<<17))&lid
    key=[]
    for _ in range(256):
        x=((x>>5)^prev)*471
        x=(x-seed+prev)&lid
        prev=(x+87)&lid
        x^=prev&91
        key.append(x&255)
        x>>=1
    result=bytearray()
    for i,v in enumerate(data):
        term=key[i%256]
        result.append((((v^0x23)+term-key[i%43]-0x4d)&255)^term)
    return bytes(result)

def aims_wire(data):
    key=bytes.fromhex("7D73F6E4F5815F7C7830C236EA3E8A76F7E048B585D777494C3DF50CBBFB2E44"
                      "FE25B7EBC7D933ABA82C64E8F0BDEB8D9D1DA2FC5909AAA4")
    def reverse_words(body):
        return b"".join(body[i:i+4][::-1] for i in range(0,len(body),4))
    encrypted=Cipher(Blowfish(key),modes.ECB()).encryptor()
    aligned=data+bytes((-len(data))%8)
    wire=encrypted.update(reverse_words(aligned))+encrypted.finalize()
    return b"LZSS"+pack(len(data))+reverse_words(wire)

def build(root):
    root.mkdir(exist_ok=True)
    owners=read(root.parent/"封包第三十六批类型.json")
    samples=[]
    voice=make_wav(1,22050)
    im=Image.new("RGB",(12,5))
    im.putdata([((i*23)%256,(i*19)%256,(i*7)%256) for i in range(60)])
    image=blob(im)
    script="場面と効果音の対応を確認する。\r\n".encode("cp932")
    wave=("VO_0001.wav",voice,"语音")
    pic=("picture.png",image,"其他图像")
    txt=("案内.txt",script,"脚本与配置")

    def emit(tag,leaf,data,items,note):
        name=f"database_{len(samples):02d}"
        source=Path(name)/leaf
        output=root/"构造输入"/source
        output.parent.mkdir(parents=True,exist_ok=True)
        output.write_bytes(data)
        rows=[dict(name=n,sha256=sha_upper(v),category=category)
              for n,v,category in items]
        samples.append(dict(id=name,source=source.as_posix(),tag=tag,owner=owners[tag],variant=note,
                            sample="构造文件",rows=rows,origin=None))

    for bucket,items in [((0,0),[wave,pic]),((1,2),[wave,pic,txt])]:
        names=bytearray()
        rows=bytearray()
        payload=bytearray()
        labels=[name.encode("cp932")+b"\0" for name,_,_ in items]
        start=1024+16*len(items)+sum(map(len,labels))
        seeds=[0x0a9623e4,0x88bb1230,0x21012025]
        for i,((_,body,_),label) in enumerate(zip(items,labels)):
            rows+=pack(len(names),start+len(payload),len(body),seeds[i])
            names+=label
            payload+=p_master_wire(body,seeds[i])
        head=reserve(1024,{0:pack(len(items)-sum(bucket)),0x5c:pack(bucket[0]),0xd4:pack(bucket[1])})
        assert sum(struct.unpack("<256I",head))==len(items)
        content=head+p_master_wire(rows,bucket[1])+p_master_wire(names,bucket[0])+payload
        emit("DAT/PMASTER","game.dat",content,items,"计数桶、名称池与目录分别取种子，载荷按条目变换")

    items=[wave,("scene/picture.png",image,"其他图像")]
    encrypted=aims_wire(image)
    assert len(encrypted)>len(image)
    head=b"PACK"+pack(len(items))
    at=len(head)+80*len(items)
    directory=bytearray()
    data=bytearray()
    for (name,body,_),encoded in zip(items,[voice,encrypted]):
        label=fixed_bytes(name,64)
        directory+=label+pack(zlib.crc32(label.split(b"\0",1)[0]),zlib.crc32(body),at+len(data),len(encoded))
        data+=encoded
    emit("PACK/AIMS","test.pac",head+directory+data,items,"明文及以 LZSS 标记承载的小端 Blowfish 数据块")

    # The C/B variants use an ordinary dictionary. D holds a second BPR stream. E reorders four bytes.
    base="記録をつなぐ".encode("cp932")
    bpr=b"BPR01\0"+pack(len(base))+base+b"\x01"+pack(13)+b"!"+b"\xff"
    states=[("B",image),("C",image),("D",bpr),("E",voice)]
    def eve_wrap(marker,body):
        payload=bytearray(marker.encode("ascii")+b"1"+bytes(4)+pack(len(body))+lzss(body))
        assert len(payload)>=25
        if marker=="E":
            payload[17],payload[23]=payload[23],payload[17]
            payload[19],payload[24]=payload[24],payload[19]
        return payload
    items=[wave,("sprite.png",image,"其他图像"),("flower.png",image,"其他图像"),
           ("scene.txt",base+b"!"*13,"脚本与配置"),("vo_0002.wav",voice,"语音")]
    payloads=[voice,*[eve_wrap(flag,body) for flag,body in states]]
    directory=bytearray()
    final=bytearray()
    for (name,_,_),wire in zip(items,payloads):
        enc=name.encode("cp932")+b"\0"
        directory+=pack(len(final),len(wire))+bytes([len(enc)])+enc
        final+=wire
    head=reserve(0x1000,{0:b"GM1.0\0",8:half(0x1000),10:pack(len(directory),0,len(items)),
                       0xc00:directory})
    emit("DAT/GM","sample.dat",head+final,items,"B1、C1、D1、E1、LZSS、BPR 字面及重复，原样音轨")

    for start_units in (47,60):
        items=[("000004.u0",voice,"其他音频"),("000008.n0",image,"其他图像")]
        index=bytearray()
        data=bytearray()
        for (label,body,_),wire in zip(items,[voice,lzss(image)]):
            number=int(label.split(".")[0])
            suffix=label.split(".")[1].encode("ascii")
            index+=pack(18,number,len(body),len(wire),len(data))+suffix
            data+=wire
        packed_index=lzss(index)
        def number(n):
            return bytes(255 if ch=="0" else 127^int(ch) for ch in f"{n:08d}")
        start=4+2*start_units
        content=reserve(start,{0:pack(start_units)})+number(len(index))+number(len(packed_index))+packed_index+data
        emit("APP/Csystem","bonus.appendix",content,items,"数据前导后带两套目录位置，原样 WAV 与 LZSS 图像")
        samples[-1]["referenceScheme"]="bell-standard"

    profiles=read_gzip(Path(__file__).resolve().parents[2]/"src"/"BlueBox.Core"/"Profiles"/"StaticArchiveLists.json.gz")

    def png_slot(raw,size):
        assert size>=len(raw)+19
        payload=b"layout\0"+b"s"*(size-len(raw)-19)
        assert len(payload)>=7
        chunk=b"tEXt"+payload
        return raw[:-12]+struct.pack(">I",len(payload))+chunk+struct.pack(">I",zlib.crc32(chunk))+raw[-12:]

    def bmp_slot(raw,size):
        assert len(raw)>=54 and size>=len(raw)
        hdr=bytearray(raw[:54])
        hdr[2:6]=pack(size)
        hdr[10:14]=pack(54+size-len(raw))
        return hdr+bytes(size-len(raw))+raw[54:]

    def slid(raw,window):
        pos=raw.index(bytes(3),8)
        assert pos<100
        tokens=[(1,bytes([b])) for b in raw[:pos]]
        tokens.append((0,b"\0\0"))
        tokens.extend((1,bytes([b])) for b in raw[pos+3:])
        data=bytearray()
        for i in range(0,len(tokens),8):
            part=tokens[i:i+8]
            data.append(sum(flag<<n for n,(flag,_) in enumerate(part)))
            for _,value in part:data+=value
        return b"SLID"+pack(len(raw),len(data))+half(window,0)+data

    for profile in profiles:
        tag=profile["Tag"]
        leaf=profile["Filename"] if tag=="PACK/BONK" else "bodies.mbm"
        if tag=="PACK/BONK" and leaf!="data_002.pack":continue
        name=f"database_{len(samples):02d}"
        source=Path(name)/leaf
        target=root/"构造输入"/source
        target.parent.mkdir(parents=True,exist_ok=True)
        rows=[]
        with target.open("wb") as stream:
            for i,record in enumerate(profile["Regions"]):
                stem=record["Name"]
                size=record["Size"]
                pic=Image.new("RGB",(6,3),((i*23)%256,(i*17)%256,(i*9)%256))
                if tag=="MBM":
                    raw=bmp_slot(blob(pic,"BMP"),size)
                    stored=raw
                elif i<2:
                    raw=blob(pic)
                    packed=slid(raw,[1024,4096][i])
                    assert len(packed)<=size
                    stored=packed+bytes(size-len(packed))
                else:
                    raw=png_slot(blob(pic),size)
                    stored=raw
                assert len(stored)==size
                stream.seek(record["Offset"])
                stream.write(stored)
                rgba=pic.convert("RGBA")
                rows.append(dict(name=stem,sha256=sha_upper(raw),category="其他图像",previewOwner=
                    "GameRes|GameRes.BmpFormat" if tag=="MBM" else "GameRes|GameRes.PngFormat",
                    expectedRefPixels=sha_upper(rgba.tobytes("raw","BGRA")).lower(),
                    expectedPixels=sha_upper(rgba.tobytes()).lower()))
            stream.truncate(profile["Length"])
        samples.append(dict(id=name,source=source.as_posix(),tag=tag,owner=owners[tag],sample="构造文件",rows=rows,origin=None,
            variant="按静态名表铺入 311 个标准 BMP" if tag=="MBM" else "静态目录，146 个 PNG，含两种窗口的 SLID"))

    assert set(owners)=={i["tag"] for i in samples}
    dump(root/"构造样本期望.json",samples)

if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        build(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=="recheck"))
