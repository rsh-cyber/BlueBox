"""Replay old and extended Unity serialised-file layouts through folder extraction."""
from pathlib import Path
import hashlib
import struct
import sys

from PIL import Image

from fairytale_and_aqua_folder_ports import make_voice
from legacy_archive_folder_ports import verify
from verify_audio_folder_ports import dump, lines, read, run


def sha(b):
    return hashlib.sha256(b).hexdigest().upper()


def align4(b):
    b+=bytes((-len(b))%4)


def text(value,order):
    raw=value.encode('utf-8')
    return struct.pack(order+'i',len(raw))+raw


def types_blob(order,version,class_id):
    kind={28:'Texture2D',49:'TextAsset',83:'AudioClip',128:'Font'}[class_id].encode('ascii')+b'\0'
    if version in (9,11):
        return kind+b'Base\0'+struct.pack(order+'6i',0,0,0,1,0,0)
    string_table=kind+b'Base\0'
    node=struct.pack('<hBB5i',1,0,0,0,len(kind),0,0,0)
    if version>=18:node+=bytes(8)
    return struct.pack(order+'2i',1,len(string_table))+node+string_table+(bytes(4) if version>=21 else b'')


def serialized(version,unity,order,objects,trees,tree_provider=types_blob):
    extended=version==22
    hsize=48 if extended else 20
    meta=bytearray(unity.encode('ascii')+b'\0'+struct.pack(order+'i',5))
    types=list(dict.fromkeys(k for _,k,_ in objects))
    if version>=13:meta+=bytes([trees])
    meta+=struct.pack(order+'i',len(types))
    for kind in types:
        meta+=struct.pack(order+'i',kind)
        if version>=17:meta+=struct.pack(order+'Bh',0,-1)
        if version>=13:meta+=bytes(16)
        if trees or version<13:meta+=tree_provider(order,version,kind)
    if version<14:meta+=bytes(4)
    meta+=struct.pack(order+'i',len(objects))
    payload=bytearray()
    for key,kind,content in objects:
        align4(payload)
        if version>=14 or version==9:align4(meta)
        meta+=struct.pack(order+('q' if version>=14 else 'i'),key)
        meta+=struct.pack(order+('qI' if extended else 'II'),len(payload),len(content))
        if version>=17:meta+=struct.pack(order+'i',types.index(kind))
        else:
            meta+=struct.pack(order+'ihh',kind,kind,0)
            if version in (15,16):meta+=bytes(1)
        payload+=content
    if version>=11:meta+=bytes(4)
    meta+=bytes(5)
    base=(hsize+len(meta)+15)&~15
    size=base+len(payload)
    endian=0 if order=='<' else 1
    if extended:
        header=struct.pack('>4iB3xiqqq',0,0,version,0,endian,len(meta),size,base,0)
    else:
        header=struct.pack('>4IB3x',len(meta),size,version,base,endian)
    return (header+meta).ljust(base,b'\0')+payload


def field_prefix(name,version,order):
    data=bytearray(text(name,order))
    if version>=14 or version==9:align4(data)
    return data


def text_asset(name,payload,version,order):
    return field_prefix(name,version,order)+struct.pack(order+'I',len(payload))+payload


def audio_asset(name,payload,version,order,side,offset):
    data=field_prefix(name,version,order)
    if version==9:
        return data+struct.pack(order+'5I',1,20,0,0,len(payload))+payload
    data+=struct.pack(order+'4if',0,1,22050,16,0.12)+bytes(1)
    if version>=14:align4(data)
    data+=struct.pack(order+'i3B',0,1,0,0)
    if version>=14:align4(data)
    data+=text(side,order)
    if version>=14:align4(data)
    data+=struct.pack(order+'qqI',offset,len(payload),0)
    return data+(b'' if side else payload)


def texture_asset(name,format,w,h,payload,version,unity,order,external):
    modern=unity in ('2017.3.1f1','2017.4.3f1','2019.3.0f1','2021.1.3f1')
    more=unity in ('2019.3.0f1','2021.1.3f1')
    new=unity=='2021.1.3f1'
    data=field_prefix(name,version,order)
    if modern:data+=bytes(8)
    data+=struct.pack(order+'3i',w,h,len(payload))
    if new:data+=bytes(4)
    data+=struct.pack(order+'2i',format,1)
    if modern or version>9:
        data+=b'\1' if modern else b'\1\1'
        if version>=14 or version==9:align4(data)
    if more:data+=bytes(4)
    data+=struct.pack(order+'2i',1,2)
    data+=bytes(32 if modern else 24)
    if new:data+=bytes(4)
    data+=struct.pack(order+'i',0 if external else len(payload))
    if not external:return data+payload
    side,offset=external
    if not modern and unity.startswith('2017.'):data+=bytes(8)
    data+=struct.pack(order+('qI' if version==22 else 'II'),offset,len(payload))
    return data+text(side,order)


def image_pixels(fmt):
    w,h=8,4
    top=[]
    blocks=bytearray()
    if fmt in (10,12):
        for x,color in enumerate((0xf800,0x001f)):
            alpha=47 if x==0 else 169
            if fmt==12:blocks+=bytes([alpha,0])+bytes(6)
            blocks+=struct.pack('<HHI',color,0,0)
        for _ in range(h):
            top.extend([(255,0,0,47 if fmt==12 else 255)]*4+[(0,0,255,169 if fmt==12 else 255)]*4)
    else:
        rgba=[((i*7)%256,(i*25)%256,(i*43)%256,(i*11+7)%256) for i in range(w*h)]
        for row in reversed(range(h)):
            for col in range(w):
                i=row*w+col
                r,g,b,a=rgba[i]
                if fmt==2:
                    r,g,b,a=(x//17*17 for x in (r,g,b,a))
                    blocks+=struct.pack('<H',((a//17)<<12)|((r//17)<<8)|((g//17)<<4)|(b//17))
                elif fmt==3:
                    blocks+=bytes((r,g,b))
                    a=255
                elif fmt==4:
                    blocks+=bytes((r,g,b,a))
                elif fmt==5:
                    blocks+=bytes((a,r,g,b))
                elif fmt==14:
                    blocks+=bytes((b,g,r,a))
                elif fmt in (1,6):
                    v=i*7%256
                    r=g=b=v
                    a=255
                    blocks+=bytes([v]) if fmt==1 else struct.pack('<H',257*v)
                elif fmt==7:
                    r,g,b=((255 if v else 0) for v in (i&1,i&2,i&4))
                    a=255
                    blocks+=struct.pack('<H',(0xf800 if r else 0)|(0x07e0 if g else 0)|(0x001f if b else 0))
                top.append((r,g,b,a))
        top=[px for y in reversed(range(h)) for px in top[y*w:(y+1)*w]]
    image=Image.new('RGBA',(w,h))
    image.putdata(top)
    return image,bytes(blocks)


def create(root):
    root.mkdir(parents=True,exist_ok=True)
    owner=read(root.parent/'封包第四十三批类型.json')['ASSETS/UNITY']
    voice=make_voice()
    caption='注意事項。設定の確認ができます。'.encode()
    plans=[]
    versions=[
        (9,'3.5.0f1','<',True,[1,3]),
        (11,'4.5.1f1','<',True,[2,4]),
        (13,'5.2.1f1','>',True,[5,6,7]),
        (17,'2017.3.1f1','<',False,[10,12,14]),
        (17,'2017.2.0f3','<',True,[4]),
        (21,'2019.3.0f1','>',True,[3,4]),
        (22,'2021.1.3f1','<',False,[2,4,14]),
    ]
    for v,unity,order,trees,formats in versions:
        index=len(plans)+1
        parts=[]
        rows=[]
        def append(key,kind,obj,name,expect,cat,image=None):
            parts.append((key,kind,obj))
            row=dict(name=name,category=cat)
            if image is None:
                row['sha256']=sha(expect)
            else:
                row.update(referenceSha256=sha(expect),expectedPixels=sha(image.tobytes()).lower(),
                           expectedRefPixels=sha(image.tobytes('raw','BGRA')).lower(),
                           previewOwner='GameRes|GameRes.PngFormat')
            rows.append(row)
        external_name='shared.resS'
        out=bytearray(b'OFFSET!')
        case='case'+str(index).zfill(3)
        for i,fmt in enumerate(formats):
            im,data=image_pixels(fmt)
            h,w=im.height,im.width
            name='素材/絵'+str(fmt)
            ext=None
            if v>=17 and i==0:
                ext=(external_name,len(out))
                out+=data+b'abc'
            obj=texture_asset(name,fmt,w,h,data,v,unity,order,ext)
            append(102+i,28,obj,name,data if ext else obj,'其他图像',im)
        # Repeated texture names keep both distinct object IDs and both rasters.
        if v==22:
            im,data=image_pixels(4)
            raw_name='素材/絵4'
            obj=texture_asset(raw_name,4,im.width,im.height,data,v,unity,order,None)
            append(170,28,obj,raw_name+'-170',obj,'其他图像',im)
        tx='guide.txt'
        append(200,49,text_asset(tx,caption,v,order),tx,caption,'脚本与配置')
        name='voice/item001.wav'
        source=external_name if v>=17 else ''
        offset=len(out) if source else 0
        append(250,83,audio_asset(name,voice,v,order,source,offset),name,voice,'语音')
        if source:out+=voice
        raw=b'\0\1\0\0FONT-TEST-DATA'
        append(300,128,raw,'0300 [128]',raw,'其他资源')
        source=Path(case)/'sharedassets0.assets'
        target=root/'构造输入'/source
        target.parent.mkdir(exist_ok=True,parents=True)
        target.write_bytes(serialized(v,unity,order,parts,trees))
        if v>=17:(target.parent/external_name).write_bytes(out)
        plans.append(dict(id=case,source=source.as_posix(),owner=owner,tag='ASSETS/UNITY',sample='构造文件',
                          variant=f'序列化版本 {v}，Unity {unity}，'+('小端' if order=='<' else '大端')+'与实际图音字节',
                          rows=rows))

    broken=root/'缺外置资源'
    broken.mkdir(exist_ok=True)
    original=root/'构造输入'/plans[-1]['source']
    (broken/original.name).write_bytes(original.read_bytes())
    dump(root/'构造样本期望.json',plans)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(root)
    else:
        output=Path(sys.argv[3])
        command=sys.argv[4:]
        code=verify(root,output,command,sys.argv[1]=='recheck')
        if code==0:
            folder=output/'缺外置资源'
            run(*command,'--extract',root/'缺外置资源','--output',folder,'--rules-only','--no-compose')
            assert read(folder/'运行结果.json')['unexportedEntries']==2
            rows=lines(folder/'assets.jsonl')
            assert any(row['originalName']=='guide.txt' and row['sha256']==sha('注意事項。設定の確認ができます。'.encode()) for row in rows)
        raise SystemExit(code)
