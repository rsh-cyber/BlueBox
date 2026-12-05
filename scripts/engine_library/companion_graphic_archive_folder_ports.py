"""End-to-end samples for named and contextual image archives."""
import bz2
import hashlib
from pathlib import Path
import struct
import sys
import zlib

from PIL import Image

from fairytale_and_aqua_folder_ports import make_voice
from legacy_archive_folder_ports import verify
from unity_companion_folder_ports import img
from verify_audio_folder_ports import dump, lines, read, run


def uint(*values):
    return struct.pack('<'+'I'*len(values),*values)


def fixed(name,width):
    label=name.encode('cp932')
    assert len(label)<width
    return label.ljust(width,b'\0')


def sha(data):
    return hashlib.sha256(data).hexdigest().upper()


def acp_bits(tokens,raw):
    width=9
    stream=''
    for symbol in tokens:
        stream+=f'{symbol:0{width}b}'
        if symbol==0x101:width+=1
        elif symbol==0x102:width=9
    bits=len(stream)
    return b'acp\0'+struct.pack('>I',len(raw))+(int(stream,2)<<(-bits%8)).to_bytes((bits+7)//8,'big')


def favorite(signature,files):
    table=bytearray()
    body=bytearray()
    start=12+40*len(files)
    for name,data in files:
        table+=fixed(name,32)+uint(start+len(body),len(data))
        body+=data
    return signature+uint(len(files))+table+body


def groover_pack(volumes,row_width):
    header=bytearray(0x198)
    total=sum(len(items) for items in volumes.values())
    struct.pack_into('<2I',header,0,len(volumes),total)
    table=bytearray()
    payloads={}
    count=0
    for i,(part,items) in enumerate(volumes.items()):
        header[8+i*32:8+(i+1)*32]=fixed(part,32)
        struct.pack_into('<I',header,0x148+4*i,count)
        content=bytearray()
        for name,payload in items:
            width=64 if row_width>=72 else 32
            table+=fixed(name,width)+uint(len(payload),len(content))+bytes(row_width-width-8)
            content+=payload
            count+=1
        struct.pack_into('<I',header,0x170+4*i,count)
        payloads[part+'.dat']=content
    return header+table,payloads


def witch_pcd(rows):
    payload=[]
    fields=[]
    for name,part,(x,y),mode,raster in rows:
        pixels=raster.tobytes('raw','BGRA')
        def mask(label):return bytes(b^255 for b in label.encode('cp932')+b'\0')
        a,b=mask(name),mask(part)
        w,h=raster.size
        fields.append(struct.pack('<2I4i',0,0,x,y,x+w,y+h)+uint(len(a))+a+uint(len(b))+b)
        wire={0:lambda:pixels,1:lambda:zlib.compress(pixels),2:lambda:bz2.compress(pixels)}[mode]()
        payload.append(uint(mode,len(pixels))+bytes(24)+wire)
    start=14+sum(len(f)+4 for f in fields)
    table=bytearray()
    for field,data in zip(fields,payload):
        table+=field+uint(start)
        start+=len(data)
    return b'IMAGEDATE '+uint(len(rows))+table+b''.join(payload)


def flk_lzss(data):
    tokens=[]
    at=0
    while at<len(data):
        run=0
        if at and data[at-1]==data[at]:
            while run<66 and at+run<len(data) and data[at+run]==data[at-1]:run+=1
        if run>=3:
            index=(0x3be+at-1)&1023
            tokens.append((1,bytes((index&255,((index>>2)&192)+(run-3)))))
            at+=run
        else:
            tokens.append((0,bytes((data[at],))))
            at+=1
    wire=bytearray()
    for i in range(0,len(tokens),8):
        group=tokens[i:i+8]
        wire.append(sum(ctl<<n for n,(ctl,_) in enumerate(group)))
        wire+=b''.join(item for _,item in group)
    return wire


def swg_planes(image,modes):
    w,h=image.size
    colors=image.tobytes()
    header=bytearray(48)
    header[:4]=b'SWG\0'
    struct.pack_into('<I',header,16,32)
    struct.pack_into('<HH',header,32,w,h)
    header[40]=2
    header[47]=1
    body=bytearray()
    for channel,mode in zip((3,0,1,2),modes):
        rows=[colors[4*y*w+channel:4*(y+1)*w:4] for y in range(h)]
        body+=struct.pack('>H',mode)
        if not mode:
            body+=b''.join(reversed(rows))
        else:
            packed=[bytes((257-w,row[0])) if len(set(row))==1 else bytes((w-1,))+row for row in rows]
            body+=struct.pack('>'+'H'*h,*map(len,packed))+b''.join(packed)
    return header+body


def flk_pack(items):
    table=bytearray()
    content=bytearray()
    start=32+16*len(items)
    for mode,data in items:
        body=flk_lzss(data) if mode&1 else data
        table+=uint(start+len(content),len(body))+bytes(7)+bytes((mode,))
        content+=body
    header=b'FLK\0'+bytes(16)+uint(start+len(content),len(items),0)
    return header+table+content


def elf_hed(voice,items):
    out=bytearray()
    index=bytearray(b'hed\0'+uint(len(items)))
    for body in items:
        index+=uint(len(out),len(body))+bytes(16 if voice else 0)
        out+=body
    return out,index


def create(root):
    root.mkdir(parents=True,exist_ok=True)
    owners=read(root.parent/'封包第四十七批类型.json')
    rows=[]
    wav=make_voice()
    png=img('PNG',(21,88,211))
    picture=Image.new('RGBA',(7,3))
    picture.putdata([(i*11%256,y*82,255-i*9,170+i*4%86) for y in range(3) for i in range(y*7,(y+1)*7)])
    notes=b'root_title=Sample choices\nchapter=01\n'
    png_owner='GameRes|GameRes.PngFormat'

    def row(name,raw,category):
        return dict(name=name,sha256=sha(raw),category=category)

    def pixel(name,raw,image,owner,converted=False,shape=None):
        expected=dict(name=name,expectedRefPixels=sha(image.tobytes('raw','BGRA')).lower(),
                      expectedPixels=sha(image.tobytes()).lower(),previewOwner=owner,category='其他图像')
        expected['referenceSha256' if converted else 'sha256']=sha(raw)
        if shape:expected['geometry']=shape
        return expected

    def emit(tag,filename,raw,expect,variant,sidecars=None,**fields):
        case=f'case{len(rows)+1:03d}'
        src=case+'/'+filename
        target=root/'构造输入'/src
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(raw)
        for label,data in (sidecars or {}).items():
            p=root/'构造输入'/case/label
            p.parent.mkdir(exist_ok=True,parents=True)
            p.write_bytes(data)
        for key,value in fields.items():
            if isinstance(value,str):
                fields[key]=value.replace('{case}',case)
        rows.append(dict(id=case,tag=tag,owner=owners[tag],source=src,rows=expect,variant=variant,
                         sample='构造文件',**fields))

    for sig in (b'ACPXPK01',b'ACP_PK.1'):
        raw=b'ABABBACddd'
        encoded=acp_bits([65,66,259,260,257,67,258,100,259],raw)
        names=[('voices/voice_001.wav',wav),('scene/choice.txt',encoded),('image.png',png)]
        emit('BIN/ACPXPK','media.bin',favorite(sig,names),
             [row(names[0][0],wav,'语音'),row(names[1][0],raw,'脚本与配置'),row(names[2][0],png,'其他图像')],
             sig.decode()+'，明文、字典回引、位宽切换及字典复位')

    plain=picture.convert('RGB').convert('RGBA')
    bgr=plain.convert('RGB').tobytes('raw','BGR')
    simple=b'NCMP'+uint(0,*plain.size,len(bgr),len(bgr))+bgr
    solid=Image.new('RGBA',(11,2),(49,121,245,255))
    rle=b'RCB\0'+uint(0,*solid.size,66,3)+bytes((1,2,3,0,245,121,49,7,245,121,49,15))
    names={'media00':[('shots/normal.bin',simple),('shots/repeated.bin',rle)],
           'media01':[('voice.wav',wav),('scene.txt',notes)]}
    for width,suffix in ((48,'.pcg'),(72,'.spf')):
        index,volumes=groover_pack(names,width)
        for i,key in enumerate(names):
            leaf=key+'.dat'
            if i==0:
                expect=[pixel(names[key][0][0],simple,plain,owners['DAT/PCG']),
                        pixel(names[key][1][0],rle,solid,owners['DAT/PCG'])]
            else:
                expect=[row('voice.wav',wav,'语音'),row('scene.txt',notes,'脚本与配置')]
            emit('DAT/PCG',leaf,volumes[leaf],expect,
                 f'{suffix} 分卷名和起止条目，{width} 字节目录及两种专有图像',
                 {'media'+suffix:index})

    witch=[('symbol', 'NO NAME', (-2,4),0,picture),('character','目/閉', (25,-8),1,picture),
           ('chapter/frames','NO NAME',(2,1),2,picture)]
    expect=[]
    for name,part,(x,y),mode,raster in witch:
        label=name if part=='NO NAME' else name+'/'+part.replace('/','／')
        expect.append(pixel(label,raster.tobytes('raw','BGRA'),raster,png_owner,True,[x,y,*raster.size]))
    emit('PCD/IMAGE','layers.pcd',witch_pcd(witch),expect,'两段名称、图层坐标、BGRA 原样/zlib/bzip2')

    for modes in ((0,0,0,0),(1,0,1,1)):
        planar=swg_planes(picture,modes)
        blob=flk_pack([(0,wav),(1,png),(0x11,planar)])
        expect=[row('sound#0000',wav,'其他音频'),row('sound#0001',png,'其他图像'),
                pixel('sound#0002',planar,picture,png_owner,True)]
        emit('DAT/FLK','sound.dat',blob,expect,'四通道分块 SWG、长度对齐及 1 KiB 压缩字典')

    mapping=b'//BG FILES = 1\r\nbg/view.png\r\n//CHR FILES = 1\r\nactors/lead.png\r\n//VOICE FILES = 2\r\nvoice/line001.wav\r\nvoice/line002.wav\r\n//OTHER FILES = 1\r\nmeta\r\n'
    for voice,subfolder in ((False,''),(True,'voices/')):
        name='voice' if voice else 'cg'
        raw,idx=elf_hed(voice,[wav,wav] if voice else [png,png])
        expected=[row(f'voice/line00{i}.wav',wav,'语音') for i in (1,2)] if voice else \
                 [row('bg/view.png',png,'背景'),row('actors/lead.png',png,'立绘')]
        emit('BIN/HED',subfolder+name+'.bin',raw,expected,
             '从所选文件夹寻找配套 avking.map，按段落区分背景、立绘与语音',
             {subfolder+name+'.pak':idx,'avking.map':mapping},selected='构造输入/{case}')
    dump(root/'构造样本期望.json',rows)

    broken=root/'不支持的PCD条目'
    broken.mkdir(exist_ok=True)
    data=bytearray(witch_pcd(witch))
    pattern=uint(0,len(picture.tobytes()))+bytes(24)+picture.tobytes('raw','BGRA')
    start=data.index(pattern)
    struct.pack_into('<I',data,start,19)
    (broken/'unknown.pcd').write_bytes(data)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(root)
    else:
        output=Path(sys.argv[3])
        cmd=sys.argv[4:]
        rc=verify(root,output,cmd,sys.argv[1]=='recheck')
        if not rc:
            dest=output/'不支持的PCD条目'
            run(*cmd,'--extract',root/'不支持的PCD条目','--output',dest,'--rules-only','--no-compose')
            assert read(dest/'运行结果.json')['unexportedEntries']==1
            assert len(lines(dest/'assets.jsonl'))==2
        raise SystemExit(rc)
