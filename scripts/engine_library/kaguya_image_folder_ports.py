"""Verify KaGuYa frame containers and tiled images from a selected directory."""
from pathlib import Path
import hashlib
import struct
import sys
import zipfile

from PIL import Image

from classic_raster_folder_ports import msb
from legacy_archive_folder_ports import verify as archives
from legacy_audio_folder_ports import half, pack
from picture_folder_ports import verify as pictures
from verify_audio_folder_ports import dump


def frame_data(width, height, depth, pixels):
    mode = {1: "L", 3: "RGB", 4: "RGBA"}[depth]
    order = {1: "L", 3: "BGR", 4: "BGRA"}[depth]
    return Image.frombytes(mode, (width, height), bytes(pixels), "raw", order).transpose(Image.Transpose.FLIP_TOP_BOTTOM)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def differential_rle(values, step):
    out = bytearray()
    for lane in range(step):
        plane = values[lane::step]
        previous = plane[0]
        out.append(previous)
        pos = 1
        while pos < len(plane):
            nxt = plane[pos]
            out.append(nxt)
            pos += 1
            if nxt == previous:
                additional = 0
                while pos < len(plane) and plane[pos] == nxt:
                    pos += 1
                    additional += 1
                if additional >= 128:
                    value = additional - 128
                    out.extend((128 | (value >> 8), value & 255))
                else:
                    out.append(additional)
                if pos < len(plane):
                    nxt = plane[pos]
                    out.append(nxt)
                    pos += 1
            previous = nxt
    return bytes(out)


def create_archives(root):
    cases = []
    def emit(tag, cls, file_magic, extension, wire, frames, variant):
        case = f"kag_anim{len(cases)+1:02d}"
        leaf = f"bundle.{extension}"
        p = root/"构造输入"/case/leaf
        p.parent.mkdir(parents=True, exist_ok=True)
        assert wire.startswith(file_magic)
        p.write_bytes(wire)
        rows = []
        for index, (reference_data, image) in enumerate(frames):
            rgba = image.convert("RGBA")
            rows.append(dict(name=f"bundle#{index:02d}", category="其他图像",
                             referenceSha256=digest(reference_data).upper(),
                             expectedRefPixels=digest(rgba.tobytes("raw", "BGRA")),
                             expectedPixels=digest(rgba.tobytes()),
                             previewOwner="GameRes|GameRes.PngFormat"))
        cases.append(dict(id=case, tag=tag, owner=f"ArcFormats|GameRes.Formats.Kaguya.{cls}",
                          source=f"{case}/{leaf}", sourceSha256=digest(wire),
                          sample="构造文件", rows=rows, variant=variant))

    table = half(3)+bytes(2)+b"\x00\x01"+pack(20, 11)+b"\x05"+pack(17)+half(1)+pack(2, 3)
    simple = (
        ("ANM/KAGUYA", "AnmOpener", b"AN00", "anm", [4,4]),
        ("AN10/KAGUYA", "An10Opener", b"AN10", "anm", [3,4]),
        ("AN20/KAGUYA", "An20Opener", b"AN20", "anm", [1,3,4]),
        ("PLT/KAGUYA", "Pl00Opener", b"PL00", "plt", [3,4]),
    )
    for tag, cls, marker, suffix, depths in simple:
        origin = struct.pack("<iiII", 9,-4,27,35)
        if marker in (b"AN00",b"AN10"):
            header = marker+origin+half(1,0)+pack(11)+half(len(depths))
        elif marker == b"AN20":
            header = marker+table+half(len(depths))+origin
        else:
            header = marker+half(len(depths))+origin
        wire = bytearray(header)
        frames = []
        for i, depth in enumerate(depths):
            w,h=7+i,5
            shape=struct.pack("<iiII",-3+i,2,w,h)
            if marker!=b"AN00":
                shape+=pack(depth)
            pixels=bytes((31+j*13)%256 for j in range(w*h*depth))
            payload=shape+pixels
            wire+=payload
            frames.append((payload,frame_data(w,h,depth,pixels)))
        emit(tag,cls,marker,suffix,bytes(wire),frames,"多帧、帧偏移、底向扫描行及不同色深")

    for marker, cls, tag, suffix, depths in (
            (b"AN21","An21Opener","AN21/KAGUYA","anm",(1,4)),
            (b"PL10","Pl10Opener","PL10","plt",(3,4))):
        for depth in depths:
            w,h=32,9
            if marker==b"AN21":
                header=marker+table+b"[PIC]10"+half(3)+bytes(16)
            else:
                header=marker+half(3)+pack(0,0,w,h)
            header+=pack(0,0,w,h,depth)
            pixels=bytes((j*11+32)&255 for j in range(w*h*depth))
            frames=[(pixels,frame_data(w,h,depth,pixels))]
            wire=bytearray(header+pixels)
            for index, step in enumerate((depth,1)):
                size=w*h*depth
                if index==0:
                    diff=bytes(22 if j//depth<220 else ((j*7+41)&255) for j in range(size))
                else:
                    diff=bytes((19+(j//5)*17)&255 for j in range(size))
                stored=differential_rle(diff,step)
                wire+=bytes((step,))+pack(len(stored))+stored
                pixels=bytes((x+y)&255 for x,y in zip(pixels,diff))
                frames.append((diff,frame_data(w,h,depth,pixels)))
            emit(tag,cls,marker,suffix,bytes(wire),frames,
                 f"{depth*8} 位，长游程压缩与连续差分帧")

    dump(root/"构造样本期望.json", cases)


def create_images(root):
    cases = []
    (root/"混合封包").mkdir(parents=True,exist_ok=True)
    (root/"预期像素").mkdir(parents=True,exist_ok=True)
    w,h=9,4
    pixels=bytes((19+29*j)&255 for j in range(w*h*4))
    ap=b"AP"+pack(w,h)+half(32)+pixels
    image=frame_data(w,h,4,pixels)
    def emit(tag, cls, suffix, wire, variant):
        key=f"kag_img{len(cases)+1:02d}"
        folder=Path("独立图片")/key
        source=folder/("picture"+suffix)
        canonical=Path("预期像素")/(key+".png")
        (root/folder).mkdir(parents=True,exist_ok=True)
        (root/source).write_bytes(wire)
        image.save(root/canonical)
        cases.append(dict(id=key,tag=tag,owner=f"ArcFormats|GameRes.Formats.Kaguya.{cls}",
                          source=source.as_posix(),selected=folder.as_posix(),sample="构造文件",
                          canonical=canonical.as_posix(),sourceSha256=digest(wire),variant=variant,
                          canonicalOwner="GameRes|GameRes.PngFormat",width=w,height=h,
                          expectedPixels=digest(image.tobytes()),entries=1))
        archive.writestr(f"{key}/picture{suffix}",wire)
    with zipfile.ZipFile(root/"混合封包"/"picture.zip","w",zipfile.ZIP_DEFLATED) as archive:
        for bits in (24,32):
            emit("AO/KAGUYA","AoFormat",".sp_",b"AO"+pack(w,h)+half(bits)+struct.pack("<ii",-3,11)+pixels,
                 f"{bits} 位标记、独立偏移和透明像素")

        for is_packed in (False,True):
            if is_packed:
                # Copy the upper bytes of the AP height from the zero-filled dictionary.
                offset=7
                packed=msb("".join("1"+f"{v:08b}" for v in ap[:offset])+"0"+
                           f"{4091:012b}"+f"{0:04b}"+"".join("1"+f"{v:08b}" for v in ap[offset+2:]))
                assert ap[offset:offset+2]==bytes(2)
                wrapped=half(1)+pack(len(packed),len(ap))+packed
            else:
                wrapped=half(0)+pack(len(ap))+ap
            aps=half(1)+pack(4)+b"tile"+half(1)+pack(4)+b"tile"+bytes(12)+pack(0,0,w,h)+bytes(40)
            aps3=b"\x04APS3"+pack(1)+pack(9)+b"\x04tile"+pack(0,0,w,h)+bytes(12)+pack(len(wrapped))
            mode="压缩字典回引和透明图像" if is_packed else "无压缩切片与透明图像"
            emit("APS","ApsFormat",".aps",aps+wrapped,mode)
            emit("APS3","Aps3Format",".ap3",aps3+wrapped,mode)
    negative=root/"反例"
    negative.mkdir(exist_ok=True)
    (negative/"short.sp_").write_bytes(b"AO"+pack(8,8)+half(24)+bytes(9))
    (negative/"invalid.aps").write_bytes(half(1)+pack(7)+bytes(10))
    (negative/"invalid.ap3").write_bytes(b"\x04APS3"+pack(1)+bytes(36))
    dump(root/"图片样本.json",cases)


if __name__ == "__main__":
    cmd,root=sys.argv[1],Path(sys.argv[2])
    if cmd=="create":
        create_archives(root)
        create_images(Path(sys.argv[3]))
    elif cmd=="verify-archives":
        raise SystemExit(archives(root,Path(sys.argv[3]),sys.argv[4:]))
    elif cmd=="verify-pictures":
        pictures(root,Path(sys.argv[3]),sys.argv[4:])
