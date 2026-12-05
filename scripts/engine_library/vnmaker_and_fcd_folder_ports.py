"""Verify shared VnMaker wrapping and both FCD audio layouts."""
from io import BytesIO
from pathlib import Path
import hashlib
import struct
import sys
import zipfile

from PIL import Image

from legacy_archive_folder_ports import verify as archive_check
from legacy_audio_folder_ports import verify as audio_check
from picture_folder_ports import verify as image_check
from verify_audio_folder_ports import dump,read,run


VNKEY=bytes.fromhex("0a2b366f0b")
PNGTAG="PNG/VnMaker Encrypted PNG Image"
ZIPTAG="ZIP/VnMaker Encrypted ZIP Archive"
MP3TAG="MP3/VnMaker Encrypted MP3 Audio"
OGGTAG="OGG/VnMaker Encrypted OGG Audio"


def xor(data):
    return bytes(v^VNKEY[i%5] for i,v in enumerate(data))


def write(path,data):
    path.parent.mkdir(parents=True,exist_ok=True)
    path.write_bytes(data)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def cipher_fcd(raw,salt,context,addition):
    words=struct.unpack(">1042I",context)
    table=list(words[:18])+[0]*268
    for i in range(4):
        table[18+4*i:18+4*i+256]=words[18+256*i:18+256*(i+1)]
    def enc(a,b):
        for i in range(16):
            a^=table[i]
            data=[(a>>shift)&255 for shift in (24,16,8,0)]
            n=((table[18+data[0]]+table[22+data[1]])&0xffffffff)^table[26+data[2]]^table[30+data[3]]
            a,b=b^n,a
        return b^table[17],a^table[16]
    key=struct.unpack(">4I",hashlib.md5(salt+addition).digest())
    for i in range(18):table[i]^=key[i%4]
    l=r=0
    for i in range(0,18,2):
        l,r=enc(l,r);table[i:i+2]=l,r
    for b in range(4):
        for i in range(0,256,2):
            l,r=enc(l,r);at=18+4*b+i;table[at:at+2]=l,r
    padded=raw+b"\0"*((-len(raw))%8)
    return b"FCD\0"+struct.pack(">HHII",2,1,28,2)+salt+b"".join(
        struct.pack(">II",*enc(*v)) for v in struct.iter_unpack(">II",padded))


def audio(root):
    owners=read(root.parent/"音频第五批类型.json")
    examples=root.parent/"音频批次"/"已知载荷"
    ogg=(examples/"basis.ogg").read_bytes()
    mpeg=(examples/"basis.mp3").read_bytes()
    parameters=root.parent/"余下音频布局"
    table=(parameters/"FCD-Context.bin").read_bytes()
    postfix=(parameters/"FCD-Md5Addition.bin").read_bytes()
    rows=[]
    def emit(tag,suffix,raw,plain,ext,variant):
        key="track"+f"{len(rows)+1:02d}"
        folder=Path("选择游戏目录")/key
        source=folder/("voice_001"+suffix)
        expected=Path("对照音轨")/(key+ext)
        write(root/source,raw);write(root/expected,plain)
        rows.append(dict(id=key,tag=tag,owner=owners[tag],sample="构造文件",variant=variant,extension=ext,entries=1,
                         source=source.as_posix(),selected=folder.as_posix(),expected=expected.as_posix(),sourceSha256=digest(raw)))
    emit(OGGTAG,".ogg",xor(ogg),ogg,".ogg","VnMaker 音频封装与逐页校验")
    bare=mpeg
    if mpeg.startswith(b"ID3"):
        skip=0
        for c in mpeg[6:10]:skip=(skip<<7)|c
        bare=mpeg[10+skip+(10 if mpeg[3]>=4 and mpeg[5]&16 else 0):]
    emit(MP3TAG,".mp3",xor(bare),bare,".mp3","无 ID3 的 MPEG 帧")
    title=b"\0Verified audio"
    frame=b"TIT2"+struct.pack(">I",len(title))+bytes(2)+title
    tagged=b"ID3\x03\0\0"+bytes((0,0,0,len(frame)))+frame+bare
    emit(MP3TAG,".mp3",xor(tagged),tagged,".mp3","带 ID3v2.3 标题和完整 MPEG 帧")
    emit("FCD",".fcd",b"FCD\0"+struct.pack(">HHI",2,0,12)+ogg,ogg,".ogg","普通 Vorbis 载荷")
    alternate=bytearray(ogg)
    # The nonce is part of the FCD wrapper. The two inputs have independently encrypted blocks.
    for nonce in (bytes(range(12)),b"FCD-NONCE-02"):
        assert len(nonce)==12
        emit("FCD",".fcd",cipher_fcd(alternate,nonce,table,postfix),ogg,".ogg","Mk2 变换与完整 Ogg 页")
    folder=root/"混合输入";folder.mkdir(exist_ok=True,parents=True)
    with zipfile.ZipFile(folder/"audio.zip","w",zipfile.ZIP_DEFLATED) as z:
        for c in rows:z.write(root/c["source"],"voice/"+c["id"]+"/"+Path(c["source"]).name)
    corrupt=bytearray((root/rows[-1]["source"]).read_bytes());corrupt[-30]^=5
    write(root/"错误音频"/"voice_001.fcd",corrupt)
    dump(root/"本轮样本.json",rows)


def images(root):
    owners=read(root.parent/"图像第十批类型.json")
    rows=[]
    for i,mode in enumerate(("RGB","RGBA"),1):
        im=Image.new(mode,(9,5))
        im.putdata([tuple((n*b+18)%256 for b in ((13,17,23,53) if mode=="RGBA" else (13,17,23))) for n in range(45)])
        stream=BytesIO();im.save(stream,format="PNG")
        raw=stream.getvalue()
        key=f"vn_image{i}";folder=Path("选择游戏目录")/key
        source=folder/"image.png";canonical=Path("预期像素")/(key+".png")
        write(root/source,xor(raw));write(root/canonical,raw)
        rows.append(dict(id=key,tag=PNGTAG,owner=owners[PNGTAG],sample="构造文件",variant=mode,
                         source=source.as_posix(),selected=folder.as_posix(),sourceSha256=digest(xor(raw)),
                         canonical=canonical.as_posix(),canonicalOwner=owners["PNG"],width=im.width,height=im.height,
                         expectedPixels=digest(im.convert("RGBA").tobytes()),entries=1))
    folder=root/"混合封包";folder.mkdir(exist_ok=True)
    with zipfile.ZipFile(folder/"pictures.zip","w",zipfile.ZIP_DEFLATED) as z:
        for c in rows:z.write(root/c["source"],c["id"]+"/image.png")
    write(root/"反例"/"image.png",xor(b"\x89PNG\r\n\x1a\n"+bytes(48)))
    dump(root/"图片样本.json",rows)


def archives(root):
    owner=read(root.parent/"封包第十五批类型.json")[0]["owner"]
    wave=next((root.parent/"音频批次"/"已知载荷").glob("WAZ_*.wav")).read_bytes()
    png=next((root.parent/"图像批次"/"已知图像").glob("KGP_*.png")).read_bytes()
    rows=[("vo_01.wav",wave,"语音"),("scenes/bg_001.png",png,"其他图像"),
          ("story/setting.txt",b"scene=begin\nvoice=vo_01.wav\n","脚本与配置")]
    out=[]
    for j in (0,1):
        z=BytesIO()
        with zipfile.ZipFile(z,"w") as f:
            for i,(n,b,k) in enumerate(rows):
                f.writestr(n,b,compress_type=zipfile.ZIP_DEFLATED if (i+j)%2 else zipfile.ZIP_STORED)
            f.comment=b"verified archive fixture"
        data=xor(z.getvalue())
        key=f"vnzip{j+1:02d}";target=Path(key)/"game.zip"
        write(root/"构造输入"/target,data)
        out.append(dict(id=key,tag=ZIPTAG,owner=owner,source=target.as_posix(),sample="构造文件",sourceSha256=digest(data),
                        variant="随机寻址解包、混合压缩与 CRC",rows=[dict(name=n,sha256=digest(b).upper(),category=k) for n,b,k in rows]))
    dump(root/"构造样本期望.json",out)


if __name__=="__main__":
    mode,root=sys.argv[1],Path(sys.argv[2])
    if mode=="create":
        for key,func in (("音频第五批",audio),("图像第十批",images),("封包第十五批",archives)):
            func(root/key)
    elif mode=="create-audio":
        audio(root)
    elif mode=="verify-audio":
        out=Path(sys.argv[3])
        result=audio_check(root,out,sys.argv[4],sys.argv[5:])
        if result==0:
            run(*sys.argv[5:],"--scan",root/"错误音频","--report",out/"错误音频.json","--rules-only")
            assert not any(r["reason"]=="accepted" and r["reader"].endswith("FcdAudio") for r in read(out/"错误音频.json")["readerTrials"])
        raise SystemExit(result)
    elif mode=="verify-pictures":
        image_check(root,Path(sys.argv[3]),sys.argv[4:])
    else:
        raise SystemExit(archive_check(root,Path(sys.argv[3]),sys.argv[4:],mode=="recheck"))
