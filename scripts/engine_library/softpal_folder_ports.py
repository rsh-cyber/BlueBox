"""Exercise the original Softpal image layouts and their old PAC index."""
from io import BytesIO
from pathlib import Path
import hashlib
import sys
import zipfile

from PIL import Image

from legacy_archive_folder_ports import field, reserve, verify as verify_archives
from legacy_audio_folder_ports import pack, half
from picture_folder_ports import verify as verify_pictures
from verify_audio_folder_ports import read,dump


def put(root,name,blob):
    f=root/name
    f.parent.mkdir(parents=True,exist_ok=True)
    f.write_bytes(blob)


def pgd_commands(raw,window):
    tokens=[]
    pos=0
    backrefs=0
    sliding=0
    while pos<len(raw):
        if pos>0 and raw[pos]==raw[pos-1]:
            end=min(len(raw),pos+255)
            run=pos+1
            while run<end and raw[run]==raw[pos-1]:
                run+=1
            tokens.append((1,half(min(pos,window)-1)+bytes((run-pos,))))
            backrefs+=1
            sliding+=pos>window
            pos=run
        else:
            end=min(pos+90,len(raw))
            run=pos+1
            while run<end and raw[run]!=raw[run-1]:
                run+=1
            tokens.append((0,bytes((run-pos,))+raw[pos:run]))
            pos=run
    blob=b""
    for at in range(0,len(tokens),8):
        block=tokens[at:at+8]
        blob+=bytes((sum(bit<<i for i,(bit,_) in enumerate(block)),))+b"".join(body for _,body in block)
    return pack(len(raw),len(blob))+blob,backrefs,sliding


def pictures(root):
    owners=read(root.parent/"图像第五批类型.json")
    cases=[]

    def emit(tag,name,data,want,variant):
        key=tag.replace("/","_")+f"_{len(cases)+1:02d}"
        folder=Path("逐项输入")/key
        path=folder/name
        target=Path("参考颜色")/(key+".png")
        png=BytesIO()
        want.save(png,format="PNG")
        put(root,path,data)
        put(root,target,png.getvalue())
        cases.append(dict(id=key,source=path.as_posix(),selected=folder.as_posix(),tag=tag,owner=owners[tag],
                          canonical=target.as_posix(),canonicalOwner=owners["PNG"],width=want.width,height=want.height,
                          sourceSha256=hashlib.sha256(data).hexdigest(),expectedPixels=hashlib.sha256(want.convert("RGBA").tobytes()).hexdigest(),
                          sample="构造文件",entries=1,variant=variant))

    color=(87,51,26,191)
    for w,h in ((4,3),(40,36)):
        im=Image.new("RGBA",(w,h),color)
        im.putpixel((w-1,h-1),(21,190,152,117))
        raw=im.tobytes("raw","BGRA")
        planar=b"".join(raw[plane::4] for plane in range(4))
        tga=reserve(18,{2:b"\x02",12:half(w,h),16:b"\x20\x28"})+raw
        v=pack(2,3,w,h)
        c,ref,slide=pgd_commands(planar,4092)
        if w>10:assert ref>0 and slide>0
        emit("PGD/11_C","picture.pgd",b"GE\x1c\0"+v+bytes(8)+b"11_C"+c,im,
             "四平面和移动回溯窗口" if slide else "四颜色平面")
        c,refs,slide=pgd_commands(tga,3000)
        if w>10:
            # A flat region makes the TGA parser exercise both literal and copied data.
            flat=bytes((11,11,11,11))*w*h
            raw=flat[:-4]+bytes((39,193,13,57))
            tga=reserve(18,{2:b"\x02",12:half(w,h),16:b"\x20\x28"})+raw
            im=Image.frombytes("RGBA",(w,h),raw,"raw","BGRA")
            c,refs,slide=pgd_commands(tga,3000)
            assert refs>0 and slide>0
        emit("PGD/00_C","picture.pgd",v+bytes(8)+b"00_C"+c,im,
             "TGA 载荷和移动回溯窗口" if slide else "TGA 字面量")
        emit("PGD/TGA","picture.pgd",v+bytes(8)+tga,im,"无调色板 32 位位图")

    # Exercise the common TGA run packet path through PGD, including the original file offsets.
    w,h=11,4
    im=Image.new("RGB",(w,h),(19,21,90))
    tga=reserve(18,{2:b"\x0a",12:half(w,h),16:b"\x18\x20"})+bytes((0x80+w*h-1,90,21,19))
    emit("PGD/TGA","compressed.pgd",pack(5,7,w,h)+bytes(8)+tga,im,"RLE 24 位位图")
    put(root,"反例/range.pgd",pack(2,3,10,10)+bytes(8)+b"00_C"+pack(20,4)+b"\x01\0\0\x13")
    mix=root/"混合封包"
    mix.mkdir(parents=True,exist_ok=True)
    with zipfile.ZipFile(mix/"pictures.zip","w",zipfile.ZIP_DEFLATED) as z:
        for c in cases:z.write(root/c["source"],c["id"]+"/"+Path(c["source"]).name)
    assert set(owners)-{"PNG"}=={r["tag"] for r in cases}
    dump(root/"图片样本.json",cases)


def archives(root):
    owner,=read(root.parent/"封包第七批类型.json")
    base=next((root.parent/"音频批次"/"已知载荷").glob("WAZ_*.wav")).read_bytes()
    script=b"$SCRIPT_HEADER_\0"+bytes(range(64,90))+b"!"
    protected=bytearray(script)
    for shift,at in enumerate(range(16,len(protected)-3,4),4):
        word=int.from_bytes(protected[at:at+4],"little")^0x084df873^0xff987dee
        mask=shift%8
        first=word&255
        word=(word&~255)|(((first>>mask)|(first<<(8-mask)))&255)
        protected[at:at+4]=pack(word)
    cases=[]
    for width in (16,32):
        key=f"softpal{width}"
        start=0x3fe+2*(width+8)
        archive=reserve(0x3fe,{0:pack(2)})+field("vo_1.wav",width)+pack(len(base),start)+field("text.txt",width)+pack(len(script),start+len(base))+base+protected
        path=f"{key}/resource.pac"
        put(root/"构造输入",path,archive)
        rows=[dict(name=name,sha256=hashlib.sha256(data).hexdigest().upper(),category=category)
              for name,data,category in (("vo_1.wav",base,"语音"),("text.txt",script,"脚本与配置"))]
        cases.append(dict(id=key,source=path,sourceSha256=hashlib.sha256(archive).hexdigest(),sample="构造文件",
                          variant=f"{width} 字节名称及脚本逐字变换",rows=rows,**owner))
    dump(root/"构造样本期望.json",cases)


if __name__=="__main__":
    mode=sys.argv[1]
    root=Path(sys.argv[2])
    if mode=="create-pictures":pictures(root)
    elif mode=="create-archives":archives(root)
    elif mode=="verify-pictures":verify_pictures(root,Path(sys.argv[3]),sys.argv[4:])
    else:raise SystemExit(verify_archives(root,Path(sys.argv[3]),sys.argv[4:]))
