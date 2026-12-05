"""Run first-generation PC-98 palette and bitplane formats through folder selection."""

from pathlib import Path
import struct
import sys
import zipfile

from PIL import Image

from compressed_archive_folder_ports import PNG, sha
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import reserve
from legacy_audio_folder_ports import half
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


def binary(bits):
    return int(bits+"0"*((-len(bits))%8),2).to_bytes((len(bits)+7)//8,"big")


def run(n):
    if n==1:
        return "0"
    low=format(n,"b")[1:]
    return "1"+"1"*(len(low)-1)+"0"+low


def pc98_sequence(width,height,indices):
    table=[[(color-rank)&15 for rank in range(16)] for color in range(16)]
    def code(color,previous):
        lane=table[previous]
        rank=lane.index(color)
        lane.remove(color)
        lane.insert(0,color)
        if rank<=1:
            return "1"+str(rank)
        if rank<=3:
            return "00"+str(rank-2)
        if rank<=7:
            return "010"+format(rank-4,"02b")
        return "011"+format(rank-8,"03b")
    assert indices[:2]==[15,15]
    sequence=code(15,0)+code(15,15)+"01"+run(1)+"01"
    for offset in range(2,width*height,2):
        previous=indices[offset-1]
        sequence+=code(indices[offset],previous)+code(indices[offset+1],indices[offset])
        sequence+=str(int(offset+2<width*height))
    return binary(sequence)


def build(root):
    root.mkdir(parents=True,exist_ok=False)
    owners=read(root.parent/"图像第二十三批类型.json")
    rows=[]

    def write(rel,data):
        p=root/rel
        p.parent.mkdir(parents=True,exist_ok=True)
        p.write_bytes(data)

    def emit(tag,ext,data,image,variant,reflection=False):
        key=f"pc98_{len(rows):02d}"
        folder=Path("文件夹")/key
        source=folder/("frame"+ext)
        target=Path("预期像素")/(key+".png")
        image=image.convert("RGBA")
        write(source,data)
        write(target,blob(image))
        case=dict(id=key,tag=tag,owner=owners[tag],sample="构造文件",selected=folder.as_posix(),
                  source=source.as_posix(),sourceSha256=sha(data),canonical=target.as_posix(),canonicalOwner=PNG,
                  width=image.width,height=image.height,expectedPixels=sha(image.tobytes()),variant=variant,entries=1)
        if reflection:
            case["referenceMode"]="original-reflection"
        rows.append(case)

    rgb=[(i*11+17,i*9+37,i*13+19) for i in range(16)]
    palette=bytes(p for row in rgb for p in row)
    be=lambda *values:struct.pack(">"+"H"*len(values),*values)

    base=binary("1110"+"10"+run(16))
    emit("DES98","",be(8,4)+palette+base,Image.new("RGB",(8,4),rgb[15]),"无扩展名源图与固定距离回引")
    cross=binary("1110"+"00"+run(32))
    emit("DES98","",be(8,8)+palette+cross,Image.new("RGB",(8,8),rgb[15]),"跨输出块的重叠参考")
    sequence=[15,15]+[(i*7+4)&15 for i in range(30)]
    gradient=Image.new("RGB",(8,4))
    gradient.putdata([rgb[color] for color in sequence])
    emit("G/SYSTEM98",".g",bytes(6)+be(8,4)+palette+pc98_sequence(8,4,sequence),gradient,
         "移动到首位的颜色表、相邻历史行及字面像素")

    hardware=[(i&15,(i*3)&15,(i*7)&15) for i in range(16)]
    for alpha in (False,True):
        colors=hardware.copy()
        if alpha:
            colors[15]=(0,0,0)
        table=half(*[(g<<12)|(r<<7)|(b<<2)|int(alpha and i==15) for i,(r,g,b) in enumerate(colors)])
        striped=Image.new("RGBA",(16,4))
        striped.putdata([(*[17*c for c in colors[i]],0 if alpha and i==15 else 255)
                         for i in [15,14]*32])
        meta=table+half(5,7,16,4)
        emit("DPC",".dpc",meta+binary("1111"+"10"+run(32)),striped,
             "硬件调色板的单比特透明度" if alpha else "硬件色表与像素对")

    for explicit in (False,True):
        name=b"TI-Tiare\x1atitle\0"
        header=reserve(10,{0:bytes([0 if explicit else 128]),3:b"\x04",8:be(3)})
        content=name+header+bytes(3)+be(8,4)+(palette if explicit else b"")+base
        content=content.ljust(48,b"\0")
        expected=Image.new("RGB",(8,4),rgb[15] if explicit else (255,255,255))
        emit("GRA/TIARE",".gra",content,expected,"文件内 RGB 色表" if explicit else "默认 PC-98 配色")

    table=half(*[(g<<8)|(r<<4)|b for r,g,b in hardware])
    first=binary("1110"+"00"+run(16)+"111"+run(16))
    ucom=half(4,5,5,8)+table+first
    emit("UG",".ug",ucom,Image.new("RGB",(16,4),tuple(17*c for c in hardware[15])),
         "两个纵向列块、统一色表和不同参考距离")

    def bits(color):
        return bytes(255 if color&(1<<plane) else 0 for plane in range(4))
    manual=b"\x84\x37\x92\x61"
    pattern=[bits(9),bits(4),bits(11),manual]
    tail=[bits(5),bits(3),bits(15),bits(0)]
    wire=(b"\0"+manual+b"\x20\0"+b"\x44"+bits(2)+b"\x62\0"+
          b"\x81"+bits(3)+bits(12)+b"\xa3\0"+
          b"\xc3"+b"".join(pattern)+b"\xe7\x03"+
          b"\x03"+b"".join(tail))
    output=([manual,manual]+[bits(2)]*8+[bits(3),bits(12)]+[bits(3),bits(12)]*2+
            pattern+[pattern[3],*pattern[:3]]*2+tail)
    assert len(output)==32
    hardware_palette=bytes(value for r,g,b in hardware for value in (g,r,b))
    def flatten(groups):
        return [sum(((tile[plane]>>(7-index))&1)<<plane for plane in range(4))
                for tile in groups for index in range(8)]
    for horizontal in (True,False):
        cells,h=4,8
        storage=[None]*len(output)
        for i,b in enumerate(output):
            storage[i if horizontal else (i%h)*cells+i//h]=b
        im=Image.new("RGB",(8*cells,h))
        im.putdata([tuple(17*c for c in hardware[i]) for i in flatten(storage)])
        header=bytes((int(horizontal),255))+half(7,8,0,cells,h)
        emit("PR1",".pr1",header+hardware_palette+wire,im,
             "按行遍历的四组缓存" if horizontal else "按列遍历的码流")

    cells,frames=4,2
    h=32*frames
    planes=[bits(i%16) for i in range(cells*h)]
    planes[2]=bytes((frames,0,0,0))
    planes[3]=bytes(4)
    sequence=b"".join(b"\x1f"+b"".join(planes[i:i+32]) for i in range(0,len(planes),32))
    lower=6+22*frames
    expected=flatten(planes[lower:])+[0]*(8*lower)
    picture=Image.new("RGB",(32,h))
    picture.putdata([tuple(17*c for c in hardware[i]) for i in expected])
    emit("AN1",".an1",bytes((1,255))+half(0,0,0,cells,h)+hardware_palette+sequence,
         picture,"场景记录与两帧预览条带",True)

    mixed=root/"混合封包"
    mixed.mkdir()
    with zipfile.ZipFile(mixed/"pictures.zip","w",zipfile.ZIP_DEFLATED) as compressed:
        for c in rows:
            path=root/c["source"]
            compressed.write(path,c["id"]+"/"+path.name)
    write(Path("反例")/"损坏.ug",half(0,0,79,20)+table+b"\0")
    assert set(owners)=={r["tag"] for r in rows}
    dump(root/"图片样本.json",rows)


if __name__=="__main__":
    path=Path(sys.argv[2])
    if sys.argv[1]=="create":
        build(path)
    else:
        verify(path,Path(sys.argv[3]),sys.argv[4:])
