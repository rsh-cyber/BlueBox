"""Folder acceptance for the Unity BIN/IDX reader, including typed metadata and failure isolation."""
from pathlib import Path
import base64
import hashlib
import struct
import sys

from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

from fairytale_and_aqua_folder_ports import make_voice
from legacy_archive_folder_ports import verify
from unity_companion_folder_ports import img
from verify_audio_folder_ports import dump, lines, read, run


def sha(raw):
    return hashlib.sha256(raw).hexdigest().upper()


def make_tables(rows,key,iv):
    def aes(raw):
        n=16-len(raw)%16
        job=Cipher(algorithms.AES(key),modes.CBC(iv)).encryptor()
        return job.update(raw+bytes([n])*n)+job.finalize()
    def name(value,wide=False):
        v=value.encode('utf-8')
        if wide:
            return b'\xda'+struct.pack('>H',len(v))+v
        assert len(v)<=31
        return bytes([0xa0+len(v)])+v
    def number(value):
        if 0<=value<=127:
            return bytes([value])
        if -128<=value<=127:
            return b'\xd0'+struct.pack('b',value)
        if -32768<=value<=32767:
            return b'\xd1'+struct.pack('>h',value)
        return b'\xd2'+struct.pack('>i',value)

    carrier=bytearray()
    index=bytearray()
    spans=[]
    for label,body,start,detached in rows:
        assert len(carrier)<=start
        carrier+=bytes(start-len(carrier))
        stored=aes(body)
        carrier+=stored
        fields=[name('size')+number(len(stored)),name('fileName')+name(label,detached),
                name('index')+number(start),name('comment')+name('確認用'),name('flags')+number(-1)]
        wire=aes(bytes([0x80+len(fields)])+b''.join(fields))
        index+=struct.pack('<I',len(wire))+wire
        spans.append((start,len(stored)))
    return carrier,index,spans


def create(root):
    root.mkdir(exist_ok=True,parents=True)
    owner=read(root.parent/'封包第四十四批类型.json')['BIN/IDX']
    profile,=read(root.parent/'UnityBin参考参数.json')
    params=[base64.b64decode(profile[k]) for k in ('key','iv')]
    png=img('PNG',(17,81,26))
    wav=make_voice()
    note='オプションの確認です。'.encode()
    plans=[]
    for i in range(2):
        case='case'+str(i+1).zfill(3)
        at=Path(case)/'resources.bin'
        file=root/'构造输入'/at
        file.parent.mkdir(exist_ok=True,parents=True)
        names=['/portrait.png','\\voice\\sample.wav','文書/設定項目'.ljust(9,'a')+'_説明_項目.txt']
        rows=[(names[0],png,0,False),(names[1],wav,196 if i==0 else 66048,False),
              (names[2],note,14400 if i==0 else 74000,True)]
        body,index,spans=make_tables(rows,*params)
        file.write_bytes(body)
        file.with_suffix('.idx').write_bytes(index)
        pats=[dict(name=name.lstrip('/\\'),category=cat,sha256=sha(raw))
              for (name,raw,_,__),cat in zip(rows,['其他图像','语音','脚本与配置'])]
        value=('目录记录固定短字符串与长字符串、多个整数宽度、逐条 CBC' if i==0 else
               '目录的 32 位偏移、UTF-8 层级、逐条填充')
        plans.append(dict(id=case,source=at.as_posix(),owner=owner,tag='BIN/IDX',sample='构造文件',
                          variant=value,rows=pats))
    target=root/'损坏条目'
    target.mkdir(exist_ok=True)
    at,size=spans[1]
    # Alter the final block's original padding by changing its previous block.
    body[at+size-17]^=1
    (target/'resources.bin').write_bytes(body)
    (target/'resources.idx').write_bytes(index)
    dump(root/'构造样本期望.json',plans)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root)
    else:
        out=Path(sys.argv[3])
        cmd=sys.argv[4:]
        rc=verify(root,out,cmd,sys.argv[1]=='recheck')
        if rc==0:
            dest=out/'损坏条目'
            run(*cmd,'--extract',root/'损坏条目','--output',dest,'--rules-only','--no-compose')
            assert read(dest/'运行结果.json')['unexportedEntries']==1
            assert len(lines(dest/'assets.jsonl'))==2
        raise SystemExit(rc)
