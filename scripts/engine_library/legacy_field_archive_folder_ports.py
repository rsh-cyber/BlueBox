"""Archive proof fixtures for Elf, DxLib, Rain Software and Jam Creation."""
import base64
import hashlib
from pathlib import Path
import struct
import sys
import zlib

from PIL import Image

from advdx_ngs_stack_folder_ports import pe_resource
from fairytale_and_aqua_folder_ports import lzss, make_voice
from legacy_archive_folder_ports import verify
from unity_companion_folder_ports import img
from verify_audio_folder_ports import dump, lines, read, run


def sha(raw):
    return hashlib.sha256(raw).hexdigest().upper()


def ai5(width,name_key,size_key,offset_key,entries):
    table=bytearray()
    body=bytearray()
    start=4+(width+8)*len(entries)
    for n,raw,compressed in entries:
        payload=lzss(raw) if compressed else raw
        label=n.encode('cp932').ljust(width,b'\0')
        table+=bytes(b^name_key for b in label)
        table+=struct.pack('<2I',len(payload)^size_key,(start+len(body))^offset_key)
        body+=payload
    return struct.pack('<I',len(entries))+table+body


def med(files):
    record_width=36
    source=bytearray()
    rows=bytearray()
    start=16+record_width*len(files)
    for name,body in files:
        rows+=struct.pack('<28sII',name.encode('cp932'),len(body),start+len(source))
        source+=body
    return b'MD\0\0'+struct.pack('<HH8x',record_width,len(files))+rows+source


def pris(pixels,w,h,alpha):
    if alpha:
        data=pixels.tobytes('raw','BGRA')
        depth=4
    else:
        data=pixels.convert('RGB').tobytes('raw','BGR')
        depth=3
    raw=b''.join(bytes(1)+data[i:i+8] for i in range(0,len(data),8))
    return struct.pack('<2sBBIIHH',b'YB',0,depth,len(raw),0,w,h)+raw


def rain_pack(entries,plain):
    storage=bytearray()
    index=bytearray()
    for tag,data in entries:
        index+=struct.pack('<3I',tag,4+12*len(entries)+len(storage),len(data))
        storage+=data
    return struct.pack('<I',len(entries)|(0x80000000 if plain else 0))+index+storage


def rain_picture(mode):
    width,height=16,8
    body=bytes((i*47+8)%256 for i in range(width*height*3))
    table=bytearray()
    pad=b'RG16'
    if mode==1:
        table+=struct.pack('<4I',(1<<16)|(2<<8),0,(1<<16)|(1<<8),0)
    elif mode:
        table+=struct.pack('<4I',(mode<<16)|(1<<8),0,1<<8,0)
        body=body[:256]
    else:
        table=b''
    canonical=body+bytes(width*height*3-len(body))
    image=Image.frombytes('RGB',(width,height),canonical,'raw','BGR').convert('RGBA')
    at=44+len(table)
    rgb24=at+len(pad)
    header=struct.pack('<3I20x3I',rgb24+len(body),width,height,44 if mode else 0,at,rgb24)
    return header+table+pad+body,image


def jam_encode(data):
    if not data:return data
    b=bytes(data)
    return b[:1]+bytes((v+i+b[i-1])&255 for i,v in enumerate(b[1:],start=1))


def jam(archives):
    records=bytearray()
    labels=bytearray()
    names=bytearray()
    pack_names=bytearray()
    pack_offsets=bytearray()
    payloads={}
    for arc,(folder,filename,items) in enumerate(archives):
        parts=bytearray()
        pack_offsets+=struct.pack('<I',len(pack_names))
        pack_names+=filename.encode('cp932')+b'\0'
        records+=struct.pack('<6I',0,0,0,0,0x80000000,len(items))
        labels+=struct.pack('<I',len(names))
        names+=folder.encode('cp932')+b'\0'
        for label,data,flags in items:
            body=zlib.compress(data) if flags&256 else jam_encode(data) if flags&512 else data
            records+=struct.pack('<6I',arc,len(parts),len(body),len(data),flags,0)
            labels+=struct.pack('<I',len(names))
            names+=label.encode('cp932')+b'\0'
            parts+=body
        payloads[filename]=parts
    sections=[struct.pack('<I',len(records)//24)+jam_encode(records),
              struct.pack('<I',len(labels)//4)+jam_encode(labels),jam_encode(names),
              struct.pack('<I',len(pack_offsets)//4)+jam_encode(pack_offsets),jam_encode(pack_names)]
    marker=bytearray(20)+struct.pack('<I',1)
    header=bytearray()
    body=bytearray()
    for field in sections:
        header+=struct.pack('<II',64+len(body),len(field))
        body+=field
    return marker+header+body,payloads


def create(root):
    root.mkdir(exist_ok=True,parents=True)
    types=read(root.parent/'封包第四十六批类型.json')
    schemes=read(root.parent/'AI5与MED参考参数.json')
    wav=make_voice()
    png=img('PNG',(23,88,45))
    text='メニューから好きな案内を選べます。'.encode('cp932')+b' '*90
    cases=[]

    def row(name,source,category):
        return dict(name=name,sha256=sha(source),category=category)

    def pixel_row(name,source,image,owner,category='其他图像'):
        return {**row(name,source,category),'expectedRefPixels':sha(image.tobytes('raw','BGRA')).lower(),
                'expectedPixels':sha(image.tobytes()).lower(),'previewOwner':owner}

    def emit(tag,leaf,data,rows,scope,extras=None,scheme=None):
        id='case'+str(len(cases)+1).zfill(3)
        src=Path(id)/leaf
        path=root/'构造输入'/src
        path.parent.mkdir(exist_ok=True,parents=True)
        path.write_bytes(data)
        if extras:
            for name,blob in extras.items():
                (path.parent/name).write_bytes(blob)
        cases.append(dict(id=id,source=src.as_posix(),tag=tag,owner=types[tag],rows=rows,variant=scope,
                          referenceScheme=scheme,sample='构造文件'))
    inputs=[('01.png',png,False),('voice.wav',wav,False),('scenario.mes',text,True)]
    for p in schemes['ai5']:
        data=ai5(p['width'],p['nameKey'],p['sizeKey'],p['offsetKey'],inputs)
        emit('ARC/AI5WIN','data.arc',data,[row('01.png',png,'其他图像'),row('voice.wav',wav,'语音'),
             row('scenario.mes',text,'剧情脚本')],f'{p["width"]} 字节名表，'+p['title'])
    for w in (20,30,32,256):
        data=ai5(w,0x78,0xfd84b991,0xacdc5e33,inputs)
        emit('ARC/AI5WIN','unknown.arc',data,[row('01.png',png,'其他图像'),row('voice.wav',wav,'语音'),
             row('scenario.mes',text,'剧情脚本')],f'新参数，{w} 字节名表、连续起点和 LZSS')
    picture=Image.new('RGBA',(8,3))
    picture.putdata([(n*9%256,n*55%256,n*29%256,n*7%256) for n in range(24)])
    prs=pris(picture,*picture.size,True)
    emit('MED','actors.med',med([('sprite.prs',prs),('sample.wav',wav)]),
         [pixel_row('sprite.prs',prs,picture,'ArcFormats|GameRes.Formats.Marble.PrsFormat'),
          row('sample.wav',wav,'其他音频')],'内嵌 Marble PRS 和原样 WAV')
    for p in schemes['med']:
        if not p['names']:continue
        key=base64.b64decode(p['base64'])
        plain=struct.pack('<I12x',len(text))+text
        data=plain[:16]+bytes((v-key[i%len(key)])&255 for i,v in enumerate(plain[16:],16))
        emit('MED','game_scr.med',med([('notes.txt',data),('voice.wav',wav)]),
             [row('notes.txt',plain,'脚本与配置'),row('voice.wav',wav,'语音')],
             '同作方案、16 字节前缀和未保护语音',{p['names'][0]:pe_resource(b'dummy-unused')},p['title'])
    for plain,forms in ((True,(0,1)),(False,(0,2,3))):
        expected=[]
        values=[]
        for n,mode in enumerate(forms,1):
            data,image=rain_picture(mode)
            raw=data if plain or n%2==0 else b'SZDD'+bytes(8)+lzss(data,ring_start=0xff0)
            values.append((n,raw))
            expected.append(pixel_row(f'{n:05d}.cgd',data,image,types['BIN/RAIN']))
        emit('BIN/RAIN','packcgd.bin',rain_pack(values,plain),expected,'CGD 原始及分块图像'+('、明文' if plain else '、SZDD'))
    emit('BIN/RAIN','packwav.bin',rain_pack([(1,wav)],False),[row('00001.wav',wav,'其他音频')],'编号 WAV')

    test_archives=[('media','00000001.dat',[('voice/v001.wav',wav,0),('scene.png',png,0x100),('caption.txt',text,0x200)]),
                   ('extras','00000002.dat',[('alternate.png',png,0),('data.txt',text,0x300)])]
    table,records=jam(test_archives)
    for folder,leaf,items in test_archives:
        expected=[]
        for name,body,flags in items:
            cat={'voice/v001.wav':'语音','.png':'其他图像','.txt':'脚本与配置'}
            expected.append(row(folder+'/'+name,body,cat[name] if name in cat else cat[Path(name).suffix]))
        emit('DAT/JAM',leaf,records[leaf],expected,'五段名表、卷号、层级、原样与压缩/变换',
             {'00000000.dat':table})
    dump(root/'构造样本期望.json',cases)

    unknown=root/'缺方案'
    unknown.mkdir(exist_ok=True)
    last=next(p for p in schemes['med'] if p['names'])
    key=base64.b64decode(last['base64'])
    prefix=struct.pack('<I12x',len(text))
    enc=prefix+bytes((v-key[i%len(key)])&255 for i,v in enumerate(text,16))
    (unknown/'game_scr.med').write_bytes(med([('notes.txt',enc),('voice.wav',wav)]))


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(root)
    else:
        output=Path(sys.argv[3])
        cmd=sys.argv[4:]
        rc=verify(root,output,cmd,sys.argv[1]=='recheck')
        if rc==0:
            dest=output/'缺方案'
            run(*cmd,'--extract',root/'缺方案','--output',dest,'--rules-only','--no-compose')
            assert read(dest/'运行结果.json')['unexportedEntries']==1
            asset,=lines(dest/'assets.jsonl')
            assert asset['originalName']=='voice.wav' and asset['kind']=='audio'
        raise SystemExit(rc)
