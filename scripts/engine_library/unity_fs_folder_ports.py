"""Verify UnityFS v6 streaming blocks, typed entries, and recovery of intact members."""
from pathlib import Path
import hashlib
import struct
import sys

from fairytale_and_aqua_folder_ports import make_voice
from legacy_archive_folder_ports import verify
from unity_companion_folder_ports import img
from unity_serialized_folder_ports import (audio_asset,image_pixels,serialized,texture_asset,text_asset)
from verify_audio_folder_ports import dump, lines, read, run


def sha(b):
    return hashlib.sha256(b).hexdigest().upper()


def lz4(body):
    out=bytearray()
    def length(n):
        if n>=15:
            n-=15
            while n>=255:
                out.append(255)
                n-=255
            out.append(n)
    p=0
    start=0
    while p<len(body)-12:
        count=0
        if p>0 and body[p]==body[p-1]:
            while p+count<len(body)-5 and body[p+count]==body[p]:
                count+=1
        if count>=7:
            literal=p-start
            enc=count-4
            out.append((min(15,literal)<<4)|min(15,enc))
            length(literal)
            out+=body[start:p]+b'\1\0'
            length(enc)
            p+=count
            start=p
        else:
            p+=1
    count=len(body)-start
    out.append(min(15,count)<<4)
    length(count)
    out+=body[start:]
    return bytes(out)


def pack(members,index_mode,tail,body_modes,broken=False):
    directory=bytearray()
    logical=bytearray()
    for name,payload in members:
        label=name.encode('utf8')
        directory+=struct.pack('>2qI',len(logical),len(payload),0)+label+b'\0'
        logical+=payload
    stores=[]
    pieces=[]
    chunk_size=173
    for n,i in enumerate(range(0,len(logical),chunk_size)):
        content=logical[i:i+chunk_size]
        mode=body_modes[n%len(body_modes)]
        payload=lz4(content) if mode in (2,3) else bytes(content)
        if broken and n==0:
            payload=b'\xf0'  # Body block ends inside a length field.
            mode=2
        stores.append(struct.pack('>IIH',len(content),len(payload),mode))
        pieces.append(payload)
    index=bytes(16)+struct.pack('>I',len(stores))+b''.join(stores)+struct.pack('>I',len(members))+directory
    meta=lz4(index) if index_mode else index
    base=b'UnityFS\0'+struct.pack('>I',6)+b'5.x.x\0'+b'5.6.0f1\0'
    physical=b''.join(pieces)
    flags=0x40|(0x80 if tail else 0)|index_mode
    s=base+struct.pack('>qIII',len(base)+20+len(physical)+len(meta),len(meta),len(index),flags)
    return s+(physical+meta if tail else meta+physical)


def root_tree(order,version,class_id,protected):
    strings=bytearray()
    pointers={}
    kind={28:'Texture2D',49:'TextAsset',83:'AudioClip'}[class_id]
    def locate(t):
        if t not in pointers:
            pointers[t]=len(strings)
            strings.extend(t.encode()+b'\0')
        return pointers[t]
    def node(ty,name,depth,flags=0):
        return struct.pack('<hBB5i',1,depth,0,locate(ty),locate(name),0,0,flags)
    rows=[node(kind,'Base',0),node('string','m_Name',1)]
    if class_id==49:rows.append(node('TypelessData','m_Script',1,0x04000000 if protected else 0))
    return struct.pack(order+'II',len(rows),len(strings))+b''.join(rows)+strings


def protect(data):
    state=0xbf8766f5
    output=bytearray()
    for x in data:
        state=((0x343fd*state+0x269ec3)>>16)&0x7fff
        output.append(x^(state&255))
    return output


def create(root):
    root.mkdir(exist_ok=True,parents=True)
    owner=read(root.parent/'封包第四十四批类型.json')['UNITY/FS']
    plans=[]
    voice=make_voice()
    texture,pixels=image_pixels(4)
    png=img('PNG',(79,128,95))
    text='メニューの記録です。'.encode()

    def emit(content,items,variant):
        key='case'+str(len(plans)+1).zfill(3)
        relative=Path(key)/'asset.unity3d'
        path=root/'构造输入'/relative
        path.parent.mkdir(exist_ok=True,parents=True)
        path.write_bytes(content)
        plans.append(dict(id=key,source=relative.as_posix(),tag='UNITY/FS',owner=owner,rows=items,
                          variant=variant,sample='构造文件'))
    def row(n,d,c):
        return dict(name=n,sha256=sha(d),category=c)

    for mode in (0,2,3):
        side='shared.resS'
        voice_offset=22
        external=bytes(voice_offset)+voice
        audio=audio_asset('voice/v001.wav',voice,17,'<','archive:/CAB-sample/'+side,voice_offset)
        rgba=texture_asset('scene',4,texture.width,texture.height,pixels,17,'5.6.0f1','<',None)
        masked=mode!=0
        payload=protect(text) if masked else text
        script=text_asset('guide.txt',payload,17,'<')
        ready_png=text_asset('ready.png',png,17,'<')
        data=serialized(17,'5.6.0f1','<',[(26,28,rgba),(88,49,script),(141,83,audio),(170,49,ready_png)],True,
                        lambda o,v,k:root_tree(o,v,k,masked))
        image=dict(name='scene',category='其他图像',referenceSha256=sha(rgba),
                   expectedPixels=sha(texture.tobytes()).lower(),expectedRefPixels=sha(texture.tobytes('raw','BGRA')).lower(),
                   previewOwner='GameRes|GameRes.PngFormat')
        ordered=[image,row('guide.txt',text,'脚本与配置'),row('voice/v001.wav',voice,'语音'),
                 row('ready.png',png,'其他图像')]
        emit(pack([('CAB-sample',data),(side,external)],mode,mode==3,(0,2,3) if mode else (0,)),
             ordered,f'索引方法 {mode}，跨分块纹理、外置语音和脚本标记')

    resources=[('voice.resource',voice),('stills.resS',png)]
    emit(pack(resources,3,True,(2,3,0)),[row('voice.resource',voice,'语音'),row('stills.resS',png,'其他图像')],
         '没有序列化对象，按原始资料通过混合分块提取')

    gap=bytes(173)
    base=pack([('bad.resource',gap),('visual.resS',png)],2,True,(2,0),broken=True)
    broken=root/'分块损坏'
    broken.mkdir(exist_ok=True)
    (broken/'broken.unity3d').write_bytes(base)
    dump(root/'构造样本期望.json',plans)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root)
    else:
        out=Path(sys.argv[3])
        cmd=sys.argv[4:]
        rc=verify(root,out,cmd,sys.argv[1]=='recheck')
        if rc==0:
            dest=out/'分块损坏'
            run(*cmd,'--extract',root/'分块损坏','--output',dest,'--rules-only','--no-compose')
            assert read(dest/'运行结果.json')['unexportedEntries']==1
            retained,=lines(dest/'assets.jsonl')
            assert retained['originalName']=='visual.resS' and retained['kind']=='image'
        raise SystemExit(rc)
