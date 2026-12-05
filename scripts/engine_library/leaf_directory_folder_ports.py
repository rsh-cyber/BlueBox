"""Proof fixtures for Leaf ar21 masks and the KCAP directory versions."""
from pathlib import Path
import hashlib
import struct
import sys

from PIL import Image

from companion_graphic_archive_folder_ports import uint, fixed
from fairytale_and_aqua_folder_ports import lzss, make_voice
from legacy_archive_folder_ports import verify
from unity_companion_folder_ports import img
from verify_audio_folder_ports import dump, read


def sha(data):
    return hashlib.sha256(data).hexdigest().upper()


def ar21(entries,mask):
    data=bytearray()
    table=bytearray(b'ar21'+uint(len(entries)))
    for name,raw,start in entries:
        label=name.encode('utf-16le')
        units=len(label)//2
        table.append(units)
        table+=bytes(n^units if i%2==0 else n for i,n in enumerate(label))
        table+=uint(len(data),len(raw))+bytes((start,0,0,0))
        data+=bytes(v^mask[start+i%256] for i,v in enumerate(raw))
    return table+data


def kcap(version,entries):
    header_len,row_len=((8,32),(8,36),(12,36),(16,44))[version]
    table=bytearray()
    body=bytearray()
    at=header_len+row_len*len(entries)
    for name,data,packed in entries:
        if packed:
            wire=lzss(data)
            wire=uint(8+len(wire),len(data))+wire
        else:wire=data
        table+=((uint(packed) if row_len!=32 else b'')+fixed(name,24)+
                (uint(0,len(data)) if row_len==44 else b'')+uint(at+len(body),len(wire)))
        body+=wire
    head=b'KCAP'+bytes(header_len-8)+uint(len(entries))
    return head+table+body


def create(root,mask_path):
    root.mkdir(parents=True,exist_ok=True)
    owners=read(root.parent/'封包第五十批类型.json')
    mask=Path(mask_path).read_bytes()
    assert len(mask)==511
    rows=[]
    png=img('PNG',(90,27,63))
    wav=make_voice()
    script=b'voices=057\nchapter=1\nmenu_title=Example UI\n'+b'Notes test '*31
    nested_png='絵/案内.png'
    def row(label,raw,cat):return dict(name=label,sha256=sha(raw),category=cat)

    def emit(tag,leaf,blob,expect,variant):
        key=f'case{len(rows)+1:03d}'
        src=key+'/'+leaf
        path=root/'构造输入'/src
        path.parent.mkdir(exist_ok=True,parents=True)
        path.write_bytes(blob)
        rows.append(dict(id=key,source=src,tag=tag,owner=owners[tag],rows=expect,variant=variant,sample='构造文件'))

    for variant in ((0,17,255),(255,129,3)):
        data=[(nested_png,png,variant[0]),('voice_057.wav',wav,variant[1]),('text/menu.txt',script,variant[2])]
        expected=[row(n,c,k) for (n,c,_),k in zip(data,('其他图像','语音','脚本与配置'))]
        emit('AR2','res.ar2',ar21(data,mask),expected,'UTF-16 目录、相对偏移与跨 256 字节载荷片段')

    src=Image.new('RGBA',(9,5))
    src.putdata([((x*31)%256,(y*123)%256,66+(x+y)%45,(x*9+y*13+8)%256) for y in range(5) for x in range(9)])
    pixels=src.tobytes('raw','BGRA')
    rows_reverse=b''.join(pixels[i:i+36] for i in range(len(pixels)-36,-1,-36))
    tga=struct.pack('<3B2HB4H2B',0,0,2,0,0,0,0,0,*src.size,0,0)+rows_reverse
    tga_proof=dict(name='body.tga',referenceSha256=sha(tga),previewOwner='GameRes|GameRes.PngFormat',category='其他图像',
                   expectedRefPixels=sha(pixels).lower(),expectedPixels=sha(src.tobytes()).lower())
    for variant in range(4):
        data=[('voice.wav',wav,variant==0),('intro.sdt',script,True),('body.tga',tga,variant%2==0),
              ('unused.raw',b'',False)]
        expected=[row('voice.wav',wav,'语音'),row('intro.sdt',script,'脚本与配置'),tga_proof]
        emit('PAK/KCAP','assets.pak',kcap(variant,data),expected,
             f'第 {variant+1} 类目录，空项、混用压缩和缺省 TGA 色深字段')
    dump(root/'构造样本期望.json',rows)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root,sys.argv[3])
    else:raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=='recheck'))
