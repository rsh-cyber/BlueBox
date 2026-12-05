"""Verify the Cyberworks companion indexes and shared SMV TX04 palette."""
from pathlib import Path
import hashlib
import io
import sys
from PIL import Image

from additional_archive_payload_folder_ports import make_wav
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import pack, reserve, lzss, verify
from legacy_audio_folder_ports import half
from verify_audio_folder_ports import dump, read

def digest(data):return hashlib.sha256(data).hexdigest()

def bell_toc(content,digits):
    compressed=lzss(content)
    def numeric(value):
        return bytes(255 if x=='0' else 127^int(x) for x in f'{value:0{digits}d}')
    return numeric(len(content))+numeric(len(compressed))+compressed

def create(root):
    root.mkdir(exist_ok=True)
    types=read(root.parent/'封包第三十七批类型.json')
    cases=[]
    voice=make_wav(1,22050)
    visual=Image.new('RGBA',(11,4),(18,35,56,193))
    image=blob(visual)
    audio=('000012.j0',voice,'其他音频')
    picture=('000014.n0',image,'其他图像')
    guide=('000015.t0','利用案内'.encode('cp932'),'其他资源')
    def case(tag,name,contents,rows,variant,sidecars=()):
        label=f'bell_{len(cases):02d}'
        folder=root/'构造输入'/label
        folder.mkdir(exist_ok=True,parents=True)
        (folder/name).write_bytes(contents)
        for leaf,body in sidecars:(folder/leaf).write_bytes(body)
        entries=[]
        for name_out,payload,category,*details in rows:
            item=dict(name=name_out,category=category)
            if payload is not None:item['sha256']=digest(payload).upper()
            if details:item.update(details[0])
            entries.append(item)
        row=dict(id=label,tag=tag,owner=types[tag],source=(Path(label)/name).as_posix(),
                 sample='构造文件',origin=None,rows=entries,variant=variant)
        if tag.startswith('ARC/C'):row['referenceScheme']='bell-standard'
        cases.append(row)

    def indexed(items,split=False,volume=0,old=False):
        index=bytearray()
        payload=bytearray()
        if split:
            previous=pack(41,len(voice),len(voice),900000)+b'j0'+pack(0)+bytes([volume-1])
            index+=pack(len(previous))+previous
        for (name,body,cat),stored in zip(items,[voice,lzss(image)]):
            id,ext=name.split('.')
            tail=ext.encode('ascii')
            if not old:
                tail=tail.ljust(2,b'\0')+(pack(0)+bytes([volume]) if split else b'')
            row=pack(int(id),len(body),len(stored),len(payload))+tail
            payload+=stored
            index+=pack(len(row))+row
        return bytes(index),bytes(payload)

    for main,companion,volume,note in (
        ('Arc04.dat','Arc01.dat',0,'数字伴随表'),
        ('Arc04b.dat','Arc01.dat',2,'同一目录跨分卷，用第二个分卷字段筛选'),
        ('dvoicea.dat','dvoiceh.dat',1,'字母命名的第一分卷'),
        ('patch02.dat','patch01.dat',0,'补丁卷与伴随表'),
        ('mugen_sample.app','mugen_sample.dat',0,'APP 正文带 DAT 索引'),
    ):
        rows,body=indexed([audio,picture],volume>0,volume)
        case('ARC/Cyberworks',main,body,[audio,picture],'8 位长度 '+note,
             [(companion,bell_toc(rows,8))])

    title='サンプル'.encode('cp932')
    meta=bell_toc(pack(len(title))+title,8)
    rows,body=indexed([audio,picture])
    case('ARC/Cyberworks','Arc05.dat',body,[audio,picture],'元数据验证后采用旧式索引位置',
         [('Arc04.dat',bell_toc(rows,8)),('Arc06.dat',meta)])

    rows=[('vo_0010.wav',voice,'语音'),('背景.png',image,'其他图像')]
    stored=lzss(image)
    items=f'vo_0010,{len(voice)},{len(voice)},0,wav\r\n背景,{len(image)},{len(stored)},{len(voice)},png\n'
    case('ARC/Csystem','Arc02.dat',voice+stored,rows,'4 位长度与文本目录',[
            ('Arc00.dat',bell_toc(items.encode('utf8'),4))])

    rows=[('000012.j',voice,'其他音频'),('000014.b',image,'其他图像')]
    index,body=indexed(rows,old=True)
    case('ARC/Csystem/2','Arc03.dat',body,rows,'4 位长度、17 字节旧版记录、单字符类型',[
            ('Arc01.dat',bell_toc(index,4))])

    palette=[((31*i+17)&255,(11*i+9)&255,(7*i+19)&255) for i in range(256)]
    pal=bytes(v for r,g,b in palette for v in (b,g,r,0))
    frames=[]
    rows=[]
    for i,(w,h) in enumerate(((5,3),(8,4))):
        if i==0:
            target=bytes((v*11+5)%256 for v in range(w*h))+bytes(9)
            codes=target[:2]+bytes([0xe0+len(target)-3])+target[2:]
        else:
            target=bytes([7,19])*16
            codes=bytes([7,19,0x08,0xc1,0x10,12,0x63,16])
        frames.append(b'TX04'+half(w,h)+codes)
        rgb=Image.new('RGBA',(w,h))
        rgb.putdata([(*palette[n],255) for y in range(h-1,-1,-1) for n in target[y*w:(y+1)*w]])
        rows.append((f'frames#{i:02d}',None,'其他图像',dict(
            expectedPixels=digest(rgb.tobytes()),expectedRefPixels=digest(rgb.tobytes('raw','BGRA')),
            referenceSha256=digest(frames[-1]).upper(),geometry=[0,0,w,h],previewOwner='GameRes|GameRes.PngFormat')))
    palette_at=0x58
    position=palette_at+len(pal)+16*len(frames)
    table=bytearray()
    for frame in frames:
        table+=pack(position,len(frame),0,0)
        position+=len(frame)
    smv=reserve(palette_at,{0:b'SMV1',4:pack(position,len(frames)),0x40:pack(20),0x4e:pack(8)})
    case('SMV','frames.smv',smv+pal+table+b''.join(frames),rows,'共享配色与两张不同宽度的 TX04 帧')

    assert set(types)=={c['tag'] for c in cases}
    dump(root/'构造样本期望.json',cases)

if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=='recheck'))
