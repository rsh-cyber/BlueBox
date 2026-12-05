"""Construct Masys AGd images with independent colors and alpha."""
from pathlib import Path
import hashlib
import struct
import sys
import zipfile

from PIL import Image
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


def low_bits(stream,width):
    group=8//width
    return bytes(sum(n<<(i*width) for i,n in enumerate(stream[start:start+group]))
                 for start in range(0,len(stream),group))


def create(root):
    root.mkdir(exist_ok=True,parents=True)
    owner=read(root.parent/'图像第三十三批类型.json')['ACG']
    result=[]
    for mode in range(4):
        w,h=7,5
        start=(51,27,243)
        last=list(start)
        streams=[[],[],[],[],[]]
        expected=[]
        for y in range(h):
            first_pixel=None
            for x in range(w):
                for c in range(3):
                    kind=(mode*2+x+3*y+c)%4 if mode else 0
                    streams[0].append(int(kind==0))
                    if kind==0:
                        value=(37*x+53*y+19*c)%256
                        streams[4].append(value)
                    else:
                        streams[2].append(int(kind==1))
                        value=last[c]
                        if kind>=2:
                            delta=(x+c+2*y)%16
                            streams[3].append(delta)
                            streams[1].append(kind==2)
                            value=(value+(-1 if kind==2 else 1)*(delta+1))%256
                    last[c]=value
                if x==0:first_pixel=last.copy()
                expected.append((last[2],last[1],last[0],255))
            last=first_pixel
        alpha=b''
        if mode>=2:
            alpha=bytes((12,0x80|25,16,0,0x80|71,18,0))
            colors=[12]+[25]*16+[71]*18
            expected=[(*p[:3],min(255,c*255//64)) for p,c in zip(expected,colors)]
        wire=[low_bits(s,4 if i==3 else 8 if i==4 else 1) for i,s in enumerate(streams)]+[alpha]
        at=63
        header=b'AGd\0'+struct.pack('<II',w,h)
        for seg in wire:
            header+=struct.pack('<II',at if seg else 0,len(seg))
            at+=len(seg)
        data=header+bytes(start)+b''.join(wire)
        key=f'case{mode+1:03d}'
        source=Path('文件夹')/key/'raster.acg'
        (root/source.parent).mkdir(exist_ok=True,parents=True)
        (root/source).write_bytes(data)
        im=Image.new('RGBA',(w,h))
        im.putdata(expected)
        canonical=Path('凭据')/(key+'.png')
        (root/canonical.parent).mkdir(exist_ok=True)
        im.save(root/canonical)
        result.append(dict(id=key,tag='ACG',owner=owner,source=source.as_posix(),selected=source.parent.as_posix(),
                           canonical=canonical.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',sample='构造文件',
                           width=w,height=h,expectedPixels=hashlib.sha256(im.tobytes()).hexdigest(),entries=1,
                           sourceSha256=hashlib.sha256(data).hexdigest(),
                           variant=('全字面量' if not mode else '原样、前值与双向小差分')+('，包含独立透明度' if alpha else '')))
    nested=root/'混合封包'
    nested.mkdir(exist_ok=True)
    with zipfile.ZipFile(nested/'rasters.zip','w',zipfile.ZIP_DEFLATED) as z:
        for case in result:z.write(root/case['source'],case['id']+'/raster.acg')
    invalid=root/'反例'
    invalid.mkdir(exist_ok=True)
    (invalid/'broken.acg').write_bytes(b'AGd\0'+struct.pack('<2I',48,16)+bytes(60))
    dump(root/'图片样本.json',result)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root)
    else:verify(root,Path(sys.argv[3]),sys.argv[4:])
