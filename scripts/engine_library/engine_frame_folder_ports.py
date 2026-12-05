"""Exercise single images and multi-frame versions with preserved palette and geometry."""

from pathlib import Path
import sys
import zipfile

from PIL import Image

from compressed_archive_folder_ports import PNG, sha
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import reserve, verify as verify_archives
from legacy_audio_folder_ports import half, pack
from picture_folder_ports import verify as verify_pictures
from verify_audio_folder_ports import dump, read


def spiel_rle(data,step):
    result=bytearray()
    for index in range(step):
        lane=data[index::step]
        for start in range(0,len(lane),127):
            rest=lane[start:start+127]
            if len(set(rest))==1:
                result+=bytes([len(rest),rest[0]])
            else:
                result+=bytes([(-len(rest))&255])+rest
        result.append(0)
    return bytes(result)


def rio_document(frames,segments):
    start=8+4*len(frames)
    slots=[]
    for frame in frames:
        slots.append(start if frame else 0)
        if frame:
            start+=20+4*len(frame[5])
    rows={}
    body=bytearray()
    for label,commands in segments.items():
        pos=start+len(body)
        rows[label]=pos
        padding=b"\0" if pos&1 else b""
        body+=half(len(commands)+len(padding))+padding+commands
    file=bytearray(b"S25\0"+pack(len(slots),*slots))
    for frame in frames:
        if not frame:
            continue
        w,h,x,y,delta,labels=frame
        file+=pack(w,h,x&0xffffffff,y&0xffffffff,(1<<31) if delta else 0)
        file+=pack(*(rows[label] for label in labels))
    return bytes(file+body),slots


def build(root,folder_pictures):
    pictures=root.parent/folder_pictures
    root.mkdir(parents=True,exist_ok=False)
    pictures.mkdir(parents=True,exist_ok=False)
    arc_owners=read(root.parent/"封包第二十九批类型.json")
    img_owners=read(root.parent/"图像第二十一批类型.json")
    archives=[]
    images=[]

    def emit_image(tag,ext,data,expected,variant):
        key=f"frame_img_{len(images):02d}"
        folder=Path("文件夹")/key
        source=folder/("frame"+ext)
        reference=Path("预期像素")/(key+".png")
        im=expected.convert("RGBA")
        for at,binary in ((source,data),(reference,blob(im))):
            target=pictures/at
            target.parent.mkdir(parents=True,exist_ok=True)
            target.write_bytes(binary)
        images.append(dict(id=key,tag=tag,owner=img_owners[tag],source=source.as_posix(),selected=folder.as_posix(),
                           sample="构造文件",sourceSha256=sha(data),canonical=reference.as_posix(),canonicalOwner=PNG,
                           expectedPixels=sha(im.tobytes()),width=im.width,height=im.height,variant=variant,entries=1))

    def emit_archive(tag,leaf,data,frames,variant):
        key=f"frame_arc_{len(archives):02d}"
        target=root/"构造输入"/key/leaf
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(data)
        rows=[]
        for name,wire,im,x,y in frames:
            canon=im.convert("RGBA")
            rows.append(dict(name=name,referenceSha256=sha(wire).upper(),expectedPixels=sha(canon.tobytes()),
                             expectedRefPixels=sha(canon.tobytes("raw","BGRA")),previewOwner=PNG,
                             geometry=[x,y,*canon.size],category="其他图像"))
        archives.append(dict(id=key,tag=tag,owner=arc_owners[tag],source=f"{key}/{leaf}",
                             sourceSha256=sha(data),rows=rows,variant=variant,sample="构造文件"))

    w,h=7,4
    count=w*h
    gradient=Image.new("RGBA",(w,h))
    gradient.putdata([((i*13+37)&255,(i*47+17)&255,(i*97+67)&255,(i*57+87)&255) for i in range(count)])
    rgb=gradient.convert("RGB")
    palette_colors=[((i*31+57)&255,(i*83+53)&255,(i*11+23)&255) for i in range(256)]
    palette=b"".join(bytes((b,g,r,0)) for r,g,b in palette_colors)

    def colored(source):
        return Image.frombytes("RGB",(w,h),b"".join(bytes(palette_colors[i]) for i in source))

    def techno_header(tag,with_palette):
        meta=reserve(56,{0:b"RIFF",8:tag+b" fmt ",16:pack(36),24:pack(int(with_palette)),40:pack(1)})
        if not with_palette:
            return meta
        keys=range(10,41)
        mask=bytearray(32)
        for i in keys:
            mask[i//8]|=128>>(i%8)
        colors=bytes(n for i in keys for n in palette_colors[i])
        return meta+b"pal "+pack(36+len(colors))+bytes(4)+mask+colors

    def techno_bitmap(payload,packed,x,y):
        header=reserve(24,{0:half(w,h),8:half(x&65535,y&65535),18:bytes([int(packed)])})
        return b"bmp "+pack(len(header)+len(payload))+header+payload

    def riff(data):
        return data[:4]+pack(len(data)-8)+data[8:]

    linear=bytes(range(13,13+count))
    px=bytes([14])+bytes([19])*13+bytes([26])*14
    wire=bytes((14,0,4,19,16,0,7,0x2a,0,12,26))
    raw_chunk=techno_bitmap(linear,False,-1,8)
    packed_chunk=techno_bitmap(wire,True,3,-5)
    emit_image("IPF",".ipf",riff(techno_header(b"IPF",False)+raw_chunk),
               Image.frombytes("L",(w,h),linear),"未压缩灰度")
    emit_image("IPF",".ipf",riff(techno_header(b"IPF",True)+packed_chunk),
               colored(px),"标志位调色板、字面、游程和回引")
    header=techno_header(b"IPQ",True)
    data_at=len(header)+20
    ipq=header+b"anim"+pack(12,2,data_at,data_at+len(raw_chunk))+raw_chunk+packed_chunk
    emit_archive("IPQ","views.ipq",riff(ipq),
                 [("views#000",raw_chunk,colored(linear),-1,8),("views#001",packed_chunk,colored(px),3,-5)],
                 "公共配色与各帧独立坐标和压缩形式")

    old=bytes([45])*12+bytes(range(16,32))
    tan1=bytes((0,4,45,1,4,4,2,4,4,0,20))+old[12:]
    tan2=bytes((3,7,4,10,0,0,11,183))
    tan_prefix=half(1)+pack(0)+half(w,h)+palette
    emit_image("TAN",".tan",tan_prefix+half(1)+pack(0)+tan1,colored(old),"八位配色、三种写入和拷贝指令")
    tan_wire=tan_prefix+half(2)+pack(0,len(tan1))+tan1+tan2
    emit_archive("TAN/DO","motion.tan",tan_wire,
                 [("motion#00",tan1,colored(old),0,0),("motion#01",tan2,colored(old[:17]+bytes([183])*11),0,0)],
                 "前帧保留、单字节与双字节跳过")

    def rio_command(method,count,body=b"",skip=0,extended=False):
        returns=half((method<<13)|(skip<<11)|(0 if extended else count))+bytes(skip)
        return returns+(pack(count) if extended else b"")+body

    def rio_row(command_list):
        row=bytearray()
        for command in command_list:
            if len(row)&1:
                row.append(0)
            row+=command
        return bytes(row)

    literal_bgr=bytes((37,91,53,17,74,195))
    fixed_bgr=bytes((8,131,151))
    literal_abgr=bytes((97,185,23,199,51,77,29,91))
    fixed_abgr=bytes((41,84,220,155))
    commands=rio_row([rio_command(0,1),rio_command(2,2,literal_bgr),rio_command(3,2,fixed_bgr,1),
                      rio_command(4,2,literal_abgr),rio_command(5,1,fixed_abgr,extended=True)])
    sample_row=bytes(4)+literal_bgr[:3]+b"\xff"+literal_bgr[3:]+b"\xff"+(fixed_bgr+b"\xff")*2
    for a,b,g,r in (tuple(literal_abgr[:4]),tuple(literal_abgr[4:]),tuple(fixed_abgr)):
        sample_row+=bytes((b,g,r,a))
    frame=(8,1,-6,4,False,["normal"])
    single,positions=rio_document([frame],{"normal":commands})
    emit_image("S25",".s25",single,Image.frombytes("RGBA",(8,1),sample_row,"raw","BGRA"),
               "透明跳过、BGR、ABGR、定值、对齐和长计数")
    delta=bytes((10,20,30,1,2,3,1,2,3,1,2,3))
    wire=rio_command(2,4,delta)
    incremental=Image.frombytes("RGB",(4,1),bytes((10,20,30,21,42,63,33,66,99,46,92,138)),"raw","BGR")
    normal=Image.frombytes("RGBA",(8,1),sample_row,"raw","BGRA")
    targets=[None,frame,(4,1,11,3,True,["shared"]),(4,1,-4,2,True,["shared"])]
    doc,offsets=rio_document(targets,{"normal":commands,"shared":wire})
    active=[pos for pos in offsets if pos]+[len(doc)]
    pictures_for_rio=[normal,incremental,incremental]
    emit_archive("S25","motion.s25",doc,
                 [(f"motion@{i+1:04d}",doc[active[i]:active[i+1]],im,targets[i+1][2],targets[i+1][3])
                  for i,im in enumerate(pictures_for_rio)],"空目录槽、共享行、增量与图层位置")

    bgr=rgb.tobytes("raw","BGR")
    bgra=gradient.tobytes("raw","BGRA")
    recovered=Image.new("RGB",(w,h),(71,71,71))
    dict_data=bytearray(256)
    dict_data[71]=1
    huffman=spiel_rle(dict_data,1)+bytes((len(bgr)+7)//8)
    spiel_cases=[
        (0,24,bgr,rgb),(1,24,spiel_rle(bgr,1),rgb),(2,24,spiel_rle(bgr,2),rgb),
        (3,24,spiel_rle(bgr,3),rgb),(4,32,spiel_rle(bgra,4),gradient),(16,24,huffman,recovered)
    ]
    for method,depth,data,im in spiel_cases:
        header=reserve(32,{0:b"spiel100",8:pack(1),16:pack(32,len(data)),24:half(w,h),30:bytes((depth,method))})
        emit_image("CGD/SPIEL",".cgd",header+data,im,f"Spiel 压缩模式 {method:02x}")
    table=bytearray()
    body=bytearray()
    rows=[]
    selected=[spiel_cases[i] for i in (0,4,5)]
    for i,(method,depth,data,im) in enumerate(selected):
        table+=pack(16+16*len(selected)+len(body),len(data))+half(w,h,0)+bytes((depth,method))
        body+=data
        rows.append((f"gallery#{i:04d}",data,im,0,0))
    emit_archive("CGD/SPIEL","gallery.cgd",b"spiel100"+pack(len(selected),0)+table+body,rows,
                 "多张图、原样、分通道游程和频数树")

    mixed=pictures/"混合封包"
    mixed.mkdir()
    with zipfile.ZipFile(mixed/"pictures.zip","w",zipfile.ZIP_DEFLATED) as stream:
        for case in images:
            source=pictures/case["source"]
            stream.write(source,case["id"]+"/"+source.name)
    (pictures/"反例").mkdir()
    (pictures/"反例"/"截断.tan").write_bytes(tan_wire[:1045])
    assert set(img_owners)=={case["tag"] for case in images}
    assert set(arc_owners)=={case["tag"] for case in archives}
    dump(pictures/"图片样本.json",images)
    dump(root/"构造样本期望.json",archives)


if __name__=="__main__":
    mode=sys.argv[1]
    root=Path(sys.argv[2])
    if mode=="create":
        build(root,sys.argv[3])
    elif mode=="verify-pictures":
        verify_pictures(root,Path(sys.argv[3]),sys.argv[4:])
    else:
        raise SystemExit(verify_archives(root,Path(sys.argv[3]),sys.argv[4:]))
