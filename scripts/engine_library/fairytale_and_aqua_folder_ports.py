"""Construct AGSI, BDT, PKK and CATF examples and replay them from ordinary folder selection."""
from pathlib import Path
import base64
import hashlib
import io
import struct
import subprocess
import sys
import wave

from PIL import Image

from legacy_archive_folder_ports import verify
from verify_audio_folder_ports import dump, read, run


def sha(data):
    return hashlib.sha256(data).hexdigest().upper()


def make_voice():
    b=io.BytesIO()
    with wave.open(b,'wb') as f:
        f.setnchannels(1)
        f.setsampwidth(2)
        f.setframerate(22050)
        f.writeframes(b''.join(struct.pack('<h', ((n*97)%1231)-615) for n in range(1950)))
    return b.getvalue()


def des(payload,key):
    from cryptography.hazmat.primitives.ciphers import Cipher,modes
    from cryptography.hazmat.decrepit.ciphers.algorithms import TripleDES
    worker=Cipher(TripleDES(key*3),modes.ECB()).encryptor()
    return worker.update(payload)+worker.finalize()


def agsi_prefix(body,key,special):
    if special:
        return des(body+bytes((-len(body))%8),key)
    maximum=1024
    if len(body)>maximum:
        size=1032
        visible=body[:maximum]
        suffix=body[maximum:]
    else:
        size=(len(body)+11)&~7
        visible=body
        suffix=b''
    prefix=visible+bytes(size-4-len(visible))+struct.pack('<I',len(visible))
    return des(prefix,key)+suffix


def backrefs(body,mask,bias,max_copy):
    q=0
    while q<len(body):
        n=0
        if q and body[q-1]==body[q]:
            while q+n<len(body) and n<max_copy and body[q+n]==body[q]:
                n+=1
        if n>=bias:
            yield False,n, q&mask
            q+=n
        else:
            yield True,1,body[q]
            q+=1


def lz_msb(data,width,bias):
    entries=backrefs(data,(1<<width)-1,bias,bias+15)
    bits=''.join(f'1{value:08b}' if literal else '0'+f'{value:0{width}b}'+f'{n-bias:04b}'
                 for literal,n,value in entries)
    bits+='0'*((-len(bits))%8)
    return bytes(int(bits[i:i+8],2) for i in range(0,len(bits),8))


def lzss(data,ring_start=0xfee):
    controls=[]
    for literal,n,value in backrefs(data,4095,3,18):
        if literal:
            controls.append((1,bytes([value])))
        else:
            # The encoder index is shifted by the LZSS write cursor and the previous byte.
            pos=(value+ring_start-1)&4095
            controls.append((0,bytes((pos&255,((pos>>8)<<4)|(n-3)))))
    return b''.join(bytes([sum(flag<<j for j,(flag,_) in enumerate(controls[pos:pos+8]))])+
                    b''.join(wire for flag,wire in controls[pos:pos+8])
                    for pos in range(0,len(controls),8))


def agsi_rows(entries,key,width=48):
    table=bytearray()
    data=bytearray()
    for name,method,raw in entries:
        if method in (2,5):
            encoded=lz_msb(raw,12,2)
        elif method in (6,7):
            encoded=lzss(raw)
        else:
            encoded=raw
        if method in (3,5,7):
            encoded=agsi_prefix(encoded,key,name.lower()=='copyright.dat')
        record=struct.pack('<4I',len(raw),len(encoded),method,len(data))+name.encode('cp932')
        table+=record.ljust(width,b'\0')
        data+=encoded
    return bytes(table),bytes(data)


def mt_words(seed):
    mask=0xffffffff
    pool=[]
    for _ in range(624):
        upper=seed&0xffff0000
        seed=(seed*69069+1)&mask
        pool.append(upper | seed>>16)
        seed=(seed*69069+1)&mask
    while True:
        for i in range(624):
            word=(pool[i]&0x80000000)|(pool[(i+1)%624]&0x7fffffff)
            pool[i]=pool[(i+397)%624]^(word>>1)^(0x9908b0df if word&1 else 0)
        for value in pool:
            value^=value>>11
            value^=(value<<7)&0x9d2c5680
            value^=(value<<15)&0xefc60000
            yield value^(value>>18)


def rot_right_byte(x,b):
    return ((x>>b)|(x<<(8-b)))&255


def agsi_pack(entries,key,cipher_index):
    table,data=agsi_rows(entries,key)
    head=b'PACK'+struct.pack('<II',len(entries),48)
    if not cipher_index:
        return head+table+data
    seed,turn=141,5
    meta=bytes(rot_right_byte(v^((seed+i)&255),turn) for i,v in enumerate(head))
    table=bytes(rot_right_byte(v^(k&255),(k&7) or 1) for v,k in zip(table,mt_words(7524)))
    return meta+table+data+bytes((seed,0,0,turn,0,0,0,0,0))


def pkk(version,entries,key):
    def mask(src):
        return bytes(v^key[i%512] for i,v in enumerate(src))
    directory=bytearray()
    content=bytearray()
    for name,body in entries:
        directory+=struct.pack('<II32s',len(body),len(content),name.encode('cp932'))
        content+=mask(body)
    header=struct.pack('<5I',version,0,0,23,len(entries))
    return mask(header)+b'pad'+mask(directory)+content


def catf(entries,tail_index):
    body=bytearray()
    rows=bytearray()
    body_at=20 if tail_index else 20+8*len(entries)
    for raw in entries:
        rows+=struct.pack('<II',len(raw),body_at+len(body))
        body+=raw
    header=struct.pack('<4s4I',b'CATF',0,20+len(body) if tail_index else 20,0,len(entries))
    return header+(body+rows if tail_index else rows+body)


def catf_entry(data,kind):
    coded=bytes(rot_right_byte(c,4)^255 for c in kind) if kind!=b'000' else kind
    prefix=b'LZe4'+struct.pack('<II3s',0,len(data),coded)
    fields=b''
    if kind==b'BMP':
        w,h=struct.unpack_from('<II',data,18)
        size=struct.unpack_from('<I',data,34)[0]
        wp=int.from_bytes(struct.pack('>HH',w,h),'little')
        hp=rot_right_byte(data[28],4)
        fields=struct.pack('<IIII',0,~wp&0xffffffff,~hp&0xffffffff,~((size<<16)|(size>>16))&0xffffffff)
        data=data[54:]
    return prefix.ljust(64,b'\0')+fields+lz_msb(data,14,3)


def create(root,ffmpeg):
    root.mkdir(parents=True,exist_ok=True)
    profiles=read(root.parent/'AGSI和PKK参考参数.json')
    owners=read(root.parent/'封包第四十批类型.json')
    cases=[]
    voice=make_voice()
    text='解包確認用データです。'.encode('cp932')
    long_text=b'Header\r\n'+b'X'*180+b'\r\n'+b'Z'*360+b'\r\n'
    image=Image.new('RGB',(10,6))
    image.putdata([((13*n)%256,(26*n)%256,(33*n)%256) for n in range(60)])
    canvas=io.BytesIO()
    image.save(canvas,'BMP')
    bitmap=bytearray(canvas.getvalue())
    struct.pack_into('<ii',bitmap,38,0xb12,0xb12)
    bitmap=bytes(bitmap)

    def emit(tag, name, packed, items, variant, extra=None, compare=None):
        key='case'+str(len(cases)+1).zfill(3)
        source=Path(key)/name
        path=root/'构造输入'/source
        path.parent.mkdir(parents=True,exist_ok=True)
        path.write_bytes(packed)
        if extra:
            for filename,data in extra.items():
                (path.parent/filename).write_bytes(data)
        rows=[]
        for label,data,category,*flags in items:
            row=dict(name=label,sha256=sha(data),category=category)
            if flags:row['expectedVideo']=True
            rows.append(row)
        case=dict(id=key,tag=tag,owner=owners[tag],source=source.as_posix(),
                  sample='构造文件',variant=variant,rows=rows)
        if compare:
            case.update(primaryPackage=name,companionRows=compare)
        cases.append(case)
    for i,p in enumerate(profiles['agsi']):
        known=p['keys'][0]
        key=base64.b64decode(known['base64'])
        items=[('voice/v0001.wav',3,voice),('caption.txt',5,long_text),
               ('manual.txt',7,long_text),('Copyright.Dat',3,text)]
        # The original reads short protected prefixes, trailing unencrypted data and legacy dictionary streams.
        emit('PAK/AGSI',known['leaf'],agsi_pack(items,key,bool(i%2)),
             [('voice/v0001.wav',voice,'语音'),('caption.txt',long_text,'脚本与配置'),
              ('manual.txt',long_text,'脚本与配置'),('Copyright.Dat',text,'脚本与配置')],
             '加密目录' if i%2 else '明文目录，共同载荷 ' + str(i+1),
             {p['names'][0]:b'TEST-SB\0'})
    items=[('scene.bmp',0,bitmap),('notes.txt',2,long_text),('steps.txt',6,long_text)]
    emit('PAK/AGSI','plain.pak',agsi_pack(items,b'',False),
         [('scene.bmp',bitmap,'其他图像'),('notes.txt',long_text,'脚本与配置'),('steps.txt',long_text,'脚本与配置')],
         '未加密、MSB 字典和 LZSS 三支')

    master_key=base64.b64decode(profiles['bdt'][4])
    for volume in (1,5):
        key=base64.b64decode(profiles['bdt'][volume])
        items=[('voice/v0001.wav',3,voice),('caption.txt',2,long_text)]
        index,content=agsi_rows(items,key)
        label='vom'+str(volume-1 if volume>4 else volume).zfill(3)+'.dat'
        meta=[(label,3,index)]
        master=agsi_pack(meta,master_key,False)
        emit('BDT','dt'+str(volume).zfill(3)+'.bdt',b'PACK'+struct.pack('<II',len(items),48)+bytes(len(index))+content,
             [('voice/v0001.wav',voice,'语音'),('caption.txt',long_text,'脚本与配置')],
             '外置 VOM 主索引 · '+label,{'dt004.bdt':master},
             [dict(name=label,package='dt004.bdt',sha256=sha(index))])
        if volume==1:
            emit('BDT','dt004.bdt',master,[(label,index,'脚本与配置')],'主索引直接选择与保护前缀')

    options=[ffmpeg,'-nostdin','-hide_banner','-loglevel','error']
    ogg=subprocess.run([*options,'-i','pipe:0','-c:a','libvorbis','-fflags','+bitexact',
                        '-f','ogg','pipe:1'],input=voice,capture_output=True,check=True,timeout=10).stdout
    emit('BDT','theme.bdt',ogg,[('theme.ogg',ogg,'其他音频')],'直存 Ogg 载荷')
    scratch=root/'视频基准.avi'
    subprocess.run([*options,'-y','-f','lavfi','-i','color=c=blue:s=20x16:r=5:d=0.6',
                    '-c:v','mpeg4','-an',str(scratch)],capture_output=True,check=True,timeout=12)
    movie=scratch.read_bytes()
    emit('BDT','intro.bdt',movie,[('intro.avi',movie,'视频',True)],'直存 AVI 与整理后 MP4')

    secret=base64.b64decode(profiles['pkk'])
    for version in (0,1):
        choices=[('効果.wav',voice),('scene.bmp',bitmap),('caption.txt',text)]
        emit('PKK','sound'+('.pkk' if version else '.skn'),pkk(version,choices,secret),
             [('効果.wav',voice,'其他音频'),('scene.bmp',bitmap,'其他图像'),('caption.txt',text,'脚本与配置')],
             f'版本 {version}，512 字节循环及独立条目起点')
    for tail_index in (False,True):
        items=[bitmap,catf_entry(bitmap,b'BMP'),catf_entry(voice,b'WAV'),catf_entry(voice,b'000')]
        emit('DAT/CATF','sound.cat',catf(items,tail_index),
             [('sound#0000.bmp',bitmap,'其他图像'),('sound#0001.bmp',bitmap,'其他图像'),
              ('sound#0002.wav',voice,'其他音频'),('sound#0003',voice,'其他音频')],
             ('尾部' if tail_index else '前置')+'目录，重建 BMP、WAV、未命名音频与回引')
    dump(root/'构造样本期望.json',cases)

    bad=root/'反例'
    bad.mkdir(exist_ok=True)
    (bad/'dt003.bdt').write_bytes(b'PACK'+struct.pack('<II',1,48)+bytes(60))


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(root,sys.argv[3])
    else:
        out=Path(sys.argv[3])
        code=verify(root,out,sys.argv[4:],sys.argv[1]=='recheck')
        if code==0:
            run(*sys.argv[4:],'--scan',root/'反例','--report',out/'反例.json','--rules-only')
            trials=read(out/'反例.json')['readerTrials']
            assert any('dt004.bdt' in (row.get('detail') or row.get('description') or str(row)) and
                       row.get('reason')!='accepted' for row in trials),trials
        raise SystemExit(code)
