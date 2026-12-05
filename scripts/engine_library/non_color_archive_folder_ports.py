"""Verify NonColor archive name lookup and payloads with generated data and actual format tables."""
from collections import Counter
from pathlib import Path
import hashlib
import io
import struct
import subprocess
import sys
import zlib
from PIL import Image

from additional_archive_payload_folder_ports import make_wav
from legacy_archive_folder_ports import verify
from verify_audio_folder_ports import dump, read

def sha(body):
    return hashlib.sha256(body).hexdigest().upper()

def wire(data,key):
    mask=key.to_bytes(4,'little')
    aligned=len(data)&~3
    return bytes(v^mask[i&3] for i,v in enumerate(data[:aligned]))+data[aligned:]

def archive(tag,master,entries):
    minato=tag=='DAT/MINATO'
    acv=tag=='ACV'
    head_mask=0x8b6a4e5f if acv else 0x26aca46e
    order='big' if minato else 'little'
    def number(n,w=4):
        return n.to_bytes(w,order)
    def extended(b):
        return (b-256)&0xffffffff if minato and b>=128 else b
    size=(8 if acv else 4)+(17 if minato else 21)*len(entries)
    index=bytearray((b'ACV1' if acv else b'')+number(len(entries)^head_mask))
    payload=bytearray()
    for name,flags,content in entries:
        label=bytes.fromhex(name['raw'])
        h=int(name['hash'],16)
        low=h&0xffffffff
        offset=size+len(payload)
        if flags&2:
            key=(h^master)&0xffffffff if master else low if flags==6 else 0
            stored=wire(zlib.compress(content),key)
            raw_size=len(stored)
            decoded=len(content)
        else:
            span=len(content)//len(label)
            stored=bytearray(content)
            if flags:
                for idx,v in enumerate(label[:-1]):
                    for j in range(span):
                        stored[idx*span+j]^=v
            offset^=extended(label[len(label)>>1])
            raw_size=len(stored)^extended(label[len(label)>>2])
            decoded=len(content)^extended(label[len(label)>>3])
        index+=number(h,4 if minato else 8)+bytes([flags^(low&255)])
        index+=number(offset^low^(head_mask if acv else 0))+number(raw_size^low)+number(decoded^low)
        payload+=stored
    assert len(index)==size
    return bytes(index+payload)

def build(root,ffmpeg):
    root.mkdir(exist_ok=True,parents=True)
    types=read(root.parent/'封包第三十八批类型.json')
    groups=read(root.parent/'NonColor名表构造候选.json')
    use=Counter(x['hash'] for group in groups for x in group['candidates'])
    ogg=subprocess.run([ffmpeg,'-nostdin','-hide_banner','-loglevel','error','-i','pipe:0',
                       '-vn','-c:a','libvorbis','-f','ogg','pipe:1'],
                       input=make_wav(1,22050),capture_output=True,check=True,timeout=12).stdout
    assert ogg.startswith(b'OggS')

    def output(name):
        ext=Path(name).suffix.lower()
        if ext=='.txt':return '案内と音声の関連付け。\r\n'.encode('cp932')
        if ext=='.ogg':return ogg
        if ext=='.wav':return make_wav(1,22050)
        pic=Image.new('RGB',(8,3),(17,25,112))
        with io.BytesIO() as stream:
            pic.save(stream,{'.png':'PNG','.bmp':'BMP','.jpg':'JPEG'}[ext]);return stream.getvalue()

    cases=[]
    for i,profile in enumerate(groups):
        tag='DAT/MINATO' if profile['minato'] else 'ACV' if i%2==0 else 'ARC/noncolor'
        master=int(profile['master'],16)
        # Distinct per-profile names test exact attribution. Decrypted zlib further verifies the master word.
        candidates=[a for a in profile['candidates'] if Path(a['name']).suffix.lower() in
                    ('.png','.jpg','.bmp','.ogg','.wav','.txt') and not a['name'].startswith(('\\','/'))]
        keep=sorted(candidates,key=lambda a:(use[a['hash']],Path(a['name']).suffix.lower()=='.ogg',a['hash']))[:3]
        assert len(keep)==3
        if not master:
            keep.append(next(x for x in candidates if x not in keep))
        named=[(row,flag,output(row['name'])) for flag,row in zip([1,2,0,6],keep)]
        data=archive(tag,master,named)
        key=f'nc_{i:02d}'
        source=Path(key)/'data.dat'
        path=root/'构造输入'/source
        path.parent.mkdir(exist_ok=True,parents=True)
        path.write_bytes(data)
        rows=[]
        for (item,flag,body) in named:
            name=item['name'].replace('\\','/')
            ext=Path(name).suffix.lower()
            head=name.split('/',1)[0].lower()
            if ext in ('.ogg','.wav'):
                cat={'se':'音效','bgm':'音乐'}.get(head,'语音' if name.upper().startswith('VO') else '其他音频')
            else:
                cat='脚本与配置' if ext=='.txt' else '其他图像'
            rows.append(dict(name=name,sha256=sha(body),category=cat))
        cases.append(dict(id=key,source=source.as_posix(),tag=tag,owner=types[tag],sample='构造文件',
                      variant=f'登记名表 {i+1}，文件名字段变换、原样载荷、zlib 核对及名称恢复',
                      referenceScheme=profile['name'],origin=None,rows=rows))
    assert len(cases)==23 and set(types)=={r['tag'] for r in cases}
    dump(root/'构造样本期望.json',cases)

if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root,sys.argv[3])
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=='recheck'))
