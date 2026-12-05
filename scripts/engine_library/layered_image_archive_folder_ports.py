"""Validate layered Will, Pulltop, FrontWing, GameSystem and QLIE resources."""
from io import BytesIO
from pathlib import Path
import struct
import sys
import zipfile

from PIL import Image

from additional_archive_payload_folder_ports import make_wav
from compressed_archive_folder_ports import PNG, sha
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import reserve, verify as verify_archives
from legacy_audio_folder_ports import half, pack
from legacy_pack_folder_ports import lzss
from legacy_record_archive_folder_ports import fixed_name
from picture_folder_ports import verify as verify_pictures
from verify_audio_folder_ports import dump, read


def planar_wip(mode,width,height,x,y,color_seed):
    count=width*height
    if mode==24:
        assert count==12
        b,g,r=(35+color_seed,79+color_seed,134+color_seed)
        encoded=bytes((0x15,b,0x00,0x19,g,0x00,0xd9,r,0x01,0x99))
        image=Image.new("RGBA",(width,height),(r,g,b,255))
        palette=b""
    else:
        colors=[((5*i+color_seed)&255,(7*i+37)&255,(13*i+83)&255,255) for i in range(256)]
        pixels=bytes((19*i+i//width)%256 for i in range(count))
        palette=b"".join(bytes(c[:3]+(0,)) for c in colors)
        encoded=lzss(pixels)
        image=Image.new("RGBA",(width,height))
        image.putdata([colors[k] for k in pixels])
    header=struct.pack("<IIiiII",width,height,x,y,0,len(encoded))
    return header,palette+encoded,image


def game_system_image(has_overlay=False,empty_tail=False):
    w,h=5,3
    plane=[
       (b"\x20\x17\x38\x55\x80\x93\x24\x44\xa0\xff",[(85,56,23,65)]+[(68,36,147,255)]*2+[(0,0,0,0)]*2),
       (b"\x83\x11\x53\x95\xff",[(149,83,17,255)]*5),
       (b"\x9f\x00\x33\x22\x99\x81\x8b\x83\x4b\xff",[(0,0,0,0),(153,34,51,1)]+[(75,131,139,255)]*3),
    ]
    base=Image.new("RGBA",(w,h))
    base.putdata([c for _,row in reversed(plane) for c in row])
    encoded=b"".join(row for row,_ in plane)
    size=32+len(encoded)
    overlay=b""
    overlay_pixels=None
    if has_overlay:
        alpha=[0,42,95,128,52,11,128,66]
        layer=[(42+v*21,12+v*14,33+v*11,a) for v,a in enumerate(alpha)]
        overlay_pixels=Image.new("RGBA",(2,4))
        overlay_pixels.putdata([(r,g,b,a*255//128) for n in (6,4,2,0) for r,g,b,a in layer[n:n+2]])
        overlay=pack(0,2)+half(2,1,2,2)+b"".join(bytes((b,g,r,a)) for r,g,b,a in layer)
        extra=pack(len(overlay))+overlay
    else:
        extra=pack(0) if empty_tail else b""
    header=reserve(32,{0:pack(size+len(extra),size,w,h,1,0)})
    baseline=header+encoded
    return baseline+extra,baseline,base,overlay,overlay_pixels


def binary_pairs(width,units):
    assert width in (2,4)
    def block(data,left,right):
        body=bytes([255,128,253,left,right])
        count=len(data).to_bytes(width,"little")
        return body+count+data
    decoded=units*2
    first=block(b"\xff"*4,ord("A"),ord("B"))
    second=block(b"\xff"*4,ord("C"),ord("D"))
    return reserve(12,{0:b"1PC\xff",4:bytes([int(width==2)]),8:pack(len(decoded))})+first+second


def make(archives,images):
    plan=read(archives.parent/"封包第二十四批类型.json")
    pics=read(images.parent/"图像第十五批类型.json")
    m24=planar_wip(24,4,3,5,-2,0)
    m8=planar_wip(8,5,3,-7,4,5)
    source_a=Image.new("RGBA",(11,7))
    source_a.putdata([(19*i&255,65*i&255,27*i&255,(32+i*13)&255) for i in range(77)])
    source_b=source_a.convert("RGB")
    png,bmp,jpg=blob(source_a),blob(source_b,"BMP"),blob(source_b,"JPEG")
    other=source_a.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
    second_png=blob(other)
    picture_checks=[]

    def picture(tag,ext,data,reference,variant,category=None):
        key="layer_"+str(len(picture_checks)).zfill(2)
        folder=Path("文件夹")/key
        path=folder/("picture"+ext)
        out=Path("标准像素")/(key+".png")
        for p,b in [(path,data),(out,blob(reference))]:
            (images/p).parent.mkdir(parents=True,exist_ok=True)
            (images/p).write_bytes(b)
        row=dict(id=key,owner=pics[tag],tag=tag,source=path.as_posix(),selected=folder.as_posix(),
                 sourceSha256=sha(data),canonical=out.as_posix(),canonicalOwner=PNG,sample="构造文件",
                 expectedPixels=sha(reference.convert("RGBA").tobytes()),width=reference.width,height=reference.height,
                 entries=1,variant=variant)
        if category:row["expectedCategory"]=category
        picture_checks.append(row)

    for mode,ext,d in [(24,".wip",m24),(24,".wi0",m24),(8,".msk",m8),(8,".mos",m8)]:
        row,data,ref=d
        record=b"WIPF"+half(1,mode)+row+data
        picture("WIP",ext,record,ref,f"{mode} 位颜色、原生字典及 {ext} 扩展名","蒙版" if ext==".msk" else None)

    for tail in (False,True):
        data,_,image,_,_=game_system_image(empty_tail=tail)
        picture("CHR",".chr",data,image,"底图及空差分区" if tail else "逐行透明跳过、单色和重复记录","立绘")

    for i,(data,reference) in enumerate([(png,source_a),(bmp,source_b),(jpg,Image.open(BytesIO(jpg)).copy())]):
        # BMP carries its own file length. The wrapper count is authoritative for PNG and JPEG.
        head=reserve(16,{0:b"ABMP6\0",12:pack(5)})
        length=6 if i==1 else len(data)
        picture("B/ABMP6",".b",head+b"layer"+pack(length)+data,reference,
                ["PNG","BMP 内部长度","JPEG"][i]+" 内嵌图像")
    (images/"混合封包").mkdir(parents=True,exist_ok=True)
    with zipfile.ZipFile(images/"混合封包"/"pictures.zip","w",zipfile.ZIP_DEFLATED) as z:
        for row in picture_checks:
            src=images/row["source"]
            z.write(src,row["id"]+"/"+src.name)
    (images/"反例").mkdir(parents=True,exist_ok=True)
    (images/"反例"/"invalid.wip").write_bytes(b"WIPF"+half(1,24)+m24[0]+b"\x00")
    dump(images/"图片样本.json",picture_checks)

    cases=[]
    def archive(tag,ext,wire,rows,note):
        key="layers_"+str(len(cases)).zfill(2)
        source=f"{key}/bundle{ext}"
        full=archives/"构造输入"/source
        full.parent.mkdir(parents=True,exist_ok=True)
        full.write_bytes(wire)
        cases.append(dict(id=key,owner=plan[tag],tag=tag,source=source,sourceSha256=sha(wire),
                          rows=rows,sample="构造文件",variant=note))

    def simple(name,data,category="其他图像"):
        return dict(name=name,sha256=sha(data).upper(),category=category)

    def pixels_ref(name,data,picture,tag=PNG,accept_exact=False,category="其他图像"):
        picture=picture.convert("RGBA")
        row=dict(name=name,referenceSha256=sha(data).upper(),category=category,previewOwner=tag,
                 expectedPixels=sha(picture.tobytes()),expectedRefPixels=sha(picture.tobytes("raw","BGRA")))
        if accept_exact:row["sha256"]=row["referenceSha256"]
        return row

    for depth,ext,frames in [(24,".wip",[m24,planar_wip(24,4,3,-3,6,13)]),(8,".wip",[m8,planar_wip(8,7,4,11,2,9)]),
                              (8,".msk",[m8,planar_wip(8,5,3,11,2,13)])]:
        prefix=b"WIPF"
        directory=prefix+half(len(frames),depth)+b"".join(a for a,_,_ in frames)
        content=directory+b"".join(b for _,b,_ in frames)
        # The reference returns WIP file bytes for each archive entry.
        rows=[simple(f"bundle#{i:04d}.wip",prefix+half(1,depth)+h+b,"蒙版" if ext==".msk" else "其他图像")
              for i,(h,b,ref) in enumerate(frames)]
        for item,(header,_,ref) in zip(rows,frames):
            w,h,x,y=struct.unpack_from("<IIii",header)
            item.update(expectedPixels=sha(ref.tobytes()),previewOwner=pics["WIP"],geometry=[x,y,w,h])
        archive("WIP/MULTI",ext,content,rows,f"{depth} 位，独立帧坐标与原生解码")

    raw,base,base_pixels,layer,layer_pixels=game_system_image(has_overlay=True)
    rows=[pixels_ref("bundle#00",base,base_pixels,category="立绘"),
          pixels_ref("bundle#01",layer,layer_pixels,category="立绘")]
    rows[0]["geometry"]=[1,0,5,3]
    rows[1]["geometry"]=[2,1,2,4]
    archive("CHR/GAMESYSTEM",".chr",raw,rows,"原背景与两帧原生差分条，保留偏移")

    pixels=Image.new("RGBA",(7,5))
    data=[(20+i,25+i*2,14+i*3,64+(i%4)*50) for i in range(35)]
    pixels.putdata(data)
    premult=Image.new("RGBA",pixels.size)
    premult.putdata([(r*a//255,g*a//255,b*a//255,a) for r,g,b,a in data])
    corrected=Image.new("RGBA",pixels.size)
    corrected.putdata([(r*255//a,g*255//a,b*255//a,a) for r,g,b,a in premult.get_flattened_data()])
    render=blob(premult)
    directory=bytearray(reserve(20,{0:b"PNAP",16:pack(3)}))
    directory+=reserve(40,{8:struct.pack("<iiIII",4,-5,*pixels.size,0),36:pack(len(render))})
    directory+=bytes(40)
    directory+=reserve(40,{8:struct.pack("<iiIII",-2,3,*source_b.size,0),36:pack(len(bmp))})
    rows=[pixels_ref("bundle#000",render,corrected),pixels_ref("bundle#002",bmp,source_b)]
    rows[0]["geometry"]=[4,-5,*pixels.size]
    rows[1]["geometry"]=[-2,3,*source_b.size]
    archive("PNA",".pna",directory+render+bmp,rows,"跳过空槽，PNG 反预乘以及 BMP 逐帧")

    index=bytearray(b"FWGI")
    parts=[("folder/scene.bmp",bmp,source_b,(-7,6)),("part.png",second_png,other,(13,-4))]
    payload=bytearray()
    for name,data,img,(x,y) in parts:
        offset=4+428*len(parts)+4+len(payload)
        index+=reserve(428,{0:pack(1),8:struct.pack("<ii",x,y),24:pack(*img.size),
                          32:fixed_name(name,260),292:pack(offset-4,len(data))})
        payload+=data
    rows=[pixels_ref("scene.bmp",bmp,source_b,pics.get("BMP","GameRes|GameRes.BmpFormat"),True),
          pixels_ref("part.png",second_png,other,PNG,True)]
    for row,(_,_,img,xy) in zip(rows,parts):row["geometry"]=[*xy,*img.size]
    archive("FG",".fg",index+bytes(4)+payload,rows,"层目录、负偏移和 BMP、PNG 独立图层")

    alpha=make_wav(1,8000)
    empty="配置".encode("cp932")
    def ansi(name):
        s=name.encode("cp932")
        return half(len(s))+s
    def wide(name):
        s=name.encode("utf-16le")
        return half(len(s)//2)+s
    def marker(name):
        return name.encode("ascii").ljust(16,b"\0")
    def data_item(data):
        return pack(len(data))+data
    fallback="secondary"
    for version,narrow in [(10,2),(11,4),(12,2)]:
        archive_id=f"abmp{version}".encode("ascii").ljust(16,b"\0")
        table=bytearray(archive_id+marker("abdata13")+data_item(empty))
        known=["abimgdat10","abimgdat13","abimgdat14","abimgdat15","abimgdat15"]
        table+=marker("abimage10")+bytes([len(known)])
        output=[simple("bundle#0.dat",empty,"脚本与配置")]
        packed=binary_pairs(narrow,b"AB"*2+b"CD"*2)
        image_records=[("frame.png",png),("body.bmp",bmp),("text.txt",packed),("立絵.png",second_png),("fallback.png",png)]
        for tag,(name,body) in zip(known,image_records):
            table+=marker(tag)
            if tag=="abimgdat15":
                act=2 if name.startswith("立") else 1
                table+=pack(act)+wide(name if act==2 else "")+ansi(fallback if act==2 else name)
                table+=bytes(30 if act==2 else 18)
            else:
                table+=ansi(name)
                if tag!="abimgdat10":
                    table+=half(3)+bytes(3)+bytes(12 if tag=="abimgdat13" else 76)
                table+=b"\0"
            table+=data_item(body)
            raw_bytes=(b"AB"*4+b"CD"*4) if name=="text.txt" else body
            output.append(simple(name,raw_bytes,"脚本与配置" if name=="text.txt" else "其他图像"))
        table+=marker("absound10")+b"\1"+marker("absnddat12")+pack(1)+wide("voice_1.wav")+bytes(7)+data_item(alpha)
        output.append(simple("voice_1.wav",alpha,"语音"))
        archive("ABMP/QLIE",".b",table,output,f"目录 {version}，CP932 和 UTF-16 名称，{8*narrow} 位 1PC 块与音频")

    dump(archives/"构造样本期望.json",cases)


if __name__=="__main__":
    mode,root=sys.argv[1],Path(sys.argv[2])
    if mode=="create":
        make(root,Path(sys.argv[3]))
    elif mode=="verify-archives":
        raise SystemExit(verify_archives(root,Path(sys.argv[3]),sys.argv[4:]))
    else:
        verify_pictures(root,Path(sys.argv[3]),sys.argv[4:])
