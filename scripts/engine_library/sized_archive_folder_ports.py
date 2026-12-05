"""Exercise fixed-entry archives, compact script directories and indexed bitmaps."""
from pathlib import Path
from io import BytesIO
import hashlib
import struct
import sys

from PIL import Image

from classic_raster_folder_ports import msb
from legacy_archive_folder_ports import field,reserve,verify
from legacy_audio_folder_ports import half,ike_literals,pack
from archive_extension_folder_ports import lzss_literals
from verify_audio_folder_ports import dump,read


def digest(data):
    return hashlib.sha256(data).hexdigest()


def create(root):
    owners={x["tag"]:x["owner"] for x in read(root.parent/"封包第十四批类型.json")}
    wave=next((root.parent/"音频批次"/"已知载荷").glob("WAZ_*.wav")).read_bytes()
    png=next((root.parent/"图像批次"/"已知图像").glob("KGP_*.png")).read_bytes()
    im=Image.new("RGB",(20,12))
    im.putdata([((i*13+57)&255,(i*19+97)&255,(i*3+31)&255) for i in range(240)])
    out=BytesIO();im.save(out,format="BMP");bmp=out.getvalue()
    story=b"EVENT=voice_test\r\nSOUND=vo_1.wav\r\n"
    voice=("vo_1.wav",wave,"语音")
    picture=("assets/bg_1.png",png,"其他图像")
    base=[voice,picture]
    cases=[]

    def entry(n,b,k):
        return dict(name=n,sha256=digest(b).upper(),category=k)
    def raster(n,b,image):
        rgba=image.convert("RGBA")
        return dict(name=n,category="其他图像",referenceSha256=digest(b).upper(),
                 expectedRefPixels=digest(rgba.tobytes("raw","BGRA")),
                 expectedPixels=digest(rgba.tobytes()),previewOwner="GameRes|GameRes.PngFormat")
    def emit(tag,ext,data,rows,variant,name="bundle",mode=None):
        key=f"sizes{len(cases)+1:02d}"
        dst=root/"构造输入"/key/(name+ext)
        dst.parent.mkdir(parents=True,exist_ok=True);dst.write_bytes(data)
        row=dict(id=key,tag=tag,owner=owners[tag],source=f"{key}/{dst.name}",sample="构造文件",
                 sourceSha256=digest(data),variant=variant,rows=[x if isinstance(x,dict) else entry(*x) for x in rows])
        if mode:row["referenceMode"]=mode
        cases.append(row)
    wrapped=lzss_literals(png)
    for tag,magic,ext,width in (("ARCX",b"ARCX",".arc",128),("DAT/TASKFORCE",b"tskforce",".dat",268),
                                ("PAK/ASURA",b"AsuraPak",".dat",268)):
        head=magic+pack(2)+(bytes(8) if tag=="ARCX" else b"")
        index=bytearray()
        start=len(head)+2*width
        for (n,b,_),body,f in zip(base,(wave,wrapped),(0,1)):
            if tag=="ARCX":
                index+=reserve(width,{0:field(n,100),100:pack(start,len(body),len(b)),119:bytes((f,))})
            else:
                index+=field(n,256)+pack(start,len(b),len(body))
            start+=len(body)
        emit(tag,ext,head+index+wave+wrapped,base,"普通条目、LZSS 与子目录")

    src=b" "*18+story
    cmp=b"\xfe\0\x0f"+story[:7]+lzss_literals(story[7:])
    rows=[voice,("chapter.txt",src,"脚本与配置")]
    start=8+240
    idx=reserve(240,{0:field(voice[0],62),76:pack(len(wave),len(wave)),88:struct.pack("<q",start),
                     120:field(rows[1][0],62),182:b"\x01",196:pack(len(cmp),len(src)),208:struct.pack("<q",start+len(wave))})
    emit("LAC",".lac",b"LAC\0"+pack(2)+idx+wave+cmp,rows,"64 位位置与空格初始化字典")

    start=8+288
    index=reserve(288,{0:pack(start,len(wave),len(wave)),80:field(voice[0],64),
                       144:pack(start+len(wave),len(wrapped),len(png)),156:half(1),
                       160:field("assets",64),224:field("bg_1.png",64)})
    emit("NPP",".npp",b"nitP"+pack(2)+index+wave+wrapped,base,"分开的子目录名、条目名与 LZSS")

    files=[voice,("event.ns5",story,"脚本与配置"),("event.ns6",story+b"NEXT\n","脚本与配置")]
    start=12+120;idx=bytearray();data=bytearray()
    for row,div in zip(files,(0,13,7)):
        n,b,_=row
        idx+=field(n,32)+pack(len(b),start+len(data))
        data+=bytes(c^(len(b)//div) for c in b) if div else b
    emit("KAR",".bin",b"KAR\0"+pack(3,0)+idx+data,files,"两个不同脚本掩码和普通语音")

    files=[voice,("event.scb",story,"脚本与配置")]
    key=len(files);index=field(voice[0],24)+pack(0,len(wave))+field(files[1][0],24)+pack(len(wave),len(story))
    emit("NFS",".nfs",pack(2)+bytes(c^key for c in index)+wave+bytes(c^255 for c in story),
         files,"以条目数为索引掩码，SCB 独立反相")

    def lzbits(data):return "".join("1"+f"{c:08b}" for c in data)
    raw=b" "*17+story
    wire=msb("0"+f"{0:011b}{15:04b}"+lzbits(story))
    cmp=b"CMP1"+pack(len(raw),len(wire))+wire
    idx=field(voice[0],16)+pack(len(wave),0,0,0)+field("event.scp",16)+pack(len(cmp))+b"CMP1"+pack(len(raw),0)
    emit("PAC1",".pac",b"PAC1"+pack(2)+idx+wave+cmp,[voice,("event.scp",raw,"脚本与配置")],
         "两级 CMP1 标记及空格字典")

    members=[voice,picture,("event.txt",story,"脚本与配置")]
    cmp=lzss_literals(story)
    bodies=[wave,reserve(32,{0:b"CCWF",16:pack(len(png))})+png,reserve(32,{0:b"SCWF",16:pack(len(story))})+cmp]
    head=reserve(32,{0:b"1AWF",12:pack(3,20)})
    start=32+3*64
    index=bytearray()
    for row,body in zip(members,bodies):
        index+=pack(64,start,len(body),0)+field(row[0],48)
        start+=len(body)
    emit("DAT/FWA",".dat",head+index+b"".join(bodies),members,"普通条目、CCWF 内嵌和 SCWF 压缩")

    ike=reserve(13,{0:b"\x9d\x89ike",10:bytes(((len(bmp)>>16)<<2,len(bmp)&255,(len(bmp)>>8)&255))})+ike_literals(bmp)
    idx=pack(2,1,28,len(bmp),5,28+len(bmp),len(ike))
    emit("PAC/PENGUIN",".pac",idx+bmp+ike,[("VIS0001.BMP",bmp,"其他图像"),("VIS0005.BMP",bmp,"其他图像")],
         "VIS 编号、实色位图和 IKE 压缩",name="VIS")

    head=reserve(20,{0:b"SQDARC",16:pack(2)})
    a=reserve(24,{0:pack(68,1),8:field("voices",10),18:field("wav",4)})
    b=reserve(24,{0:pack(116,1),8:field("assets",10),18:field("png",4)})
    index=field("vo_1.sound",40)+pack(164,len(wave))+field("bg_1.graphic",40)+pack(164+len(wave),len(png))
    emit("SDA/yane",".sda",head+a+b+index+wave+png,
         [("voices/vo_1.wav",wave,"语音"),picture],"两目录及固定用途扩展名")

    for sig,key in ((0x69695669,0x07),(0x8492e36f,0x9c)):
        lines=[story,story+b"PAGE=2\n"]
        def transform(data):return bytes((((c<<2)|(c>>6))&255)^key for c in data)
        wire=pack(sig,2,0,len(lines[0]))+b"".join(transform(p) for p in lines)
        emit("PAK/SP",".pak",wire,[(f"bundle#{i:04d}",v,"脚本与配置") for i,v in enumerate(lines)],"两个已知签名之一及逐字节旋转")

    line=b"XYZ"*7+story
    masked_backref=msb(lzbits(bytes(c^255 for c in b"XYZ"))+"0"+f"{1:010b}{16:05b}"+lzbits(bytes(c^255 for c in story)))
    masked_png=msb(lzbits(bytes(c^255 for c in png)))
    for stored,decoded,kind in ((masked_backref,line,"其他资源"),(masked_png,png,"其他图像")):
        rows=[voice,("event.gpa",decoded,kind)]
        pos=8+len(wave)+len(stored)
        index=pack(2,8,len(wave),len(wave))+field(voice[0],260)
        index+=pack(8+len(wave),len(stored),len(decoded))+field("event.gpa",260)
        encoded=msb(lzbits(index))
        emit("DAT/BK",".dat",pack(pos,len(encoded))+wave+stored+encoded,rows,
             "位级索引与 GPA 反相，"+("重叠回引" if decoded==line else "载荷确认后归入图像栏"))

    patterns=[bytes((i*17+13)&255 for i in range(24)),bytes((i*41+22)&255 for i in range(24))]
    names=[b"gray_1.raw",b"gray_2.raw"]
    start=8+sum(20+len(n) for n in names)
    index=b"".join(pack(len(n))+n+pack(6,4,24,start+24*i) for i,n in enumerate(names))
    emit("DAT/MK",".dat",b"MK\x14\x00"+pack(2)+index+b"".join(patterns),
        [raster(n.decode("ascii"),p,Image.frombytes("L",(6,4),p)) for n,p in zip(names,patterns)],
        "目录记录中的图像宽高，两个非相同灰度帧")

    for guarded in (False,True):
        idx=bytearray();pos=68
        for (n,b,_),body in zip(base,(wave,wrapped)):
            field_name=field(n,20)
            if guarded:field_name=bytes(c^255 for c in field_name)
            idx+=field_name+pack(len(b),len(body),pos)
            pos+=len(body)
        emit("ARC/LIBIDO",".arc",pack(2)+idx+wave+wrapped,base,
              "反相名称索引和 LZSS" if guarded else "明文名称索引和 LZSS")

    raw=[]
    decoded=[]
    for pairs in (((0x7fff,0x001f),(0x7c00,0x03e0)),((0,0x7fff),(0x001f,0x7c00))):
        color_map={0:(0,0,0),0x7fff:(255,255,255),0x7c00:(255,0,0),0x03e0:(0,255,0),0x001f:(0,0,255)}
        a=pairs[0]*320;b=pairs[1]*320
        rows=[a]*240+[b]*240
        raw.append(b"".join(half(*row) for row in reversed(rows)))
        img=Image.new("RGB",(640,480));img.putdata([color_map[c] for row in rows for c in row]);decoded.append(img)
    emit("BIN/EBG_SYSTEM",".bin",b"".join(raw),
         [raster(f"{i:04d}.bmp",b,im) for i,(b,im) in enumerate(zip(raw,decoded))],
         "固定 640×480 记录、RGB555 和上下行序",name="0000",mode="original-reflection")

    assert {c["tag"] for c in cases}==set(owners)
    dump(root/"构造样本期望.json",cases)


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":create(root)
    else:raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=="recheck"))
