"""Exercise Tamamo, MangaGamer, TanukiSoft and Circus formats through the normal project flow."""
import base64
import bz2
import hashlib
from io import BytesIO
from pathlib import Path
import struct
import sys
import zlib

from cryptography.hazmat.decrepit.ciphers.algorithms import Blowfish
from cryptography.hazmat.primitives.ciphers import Cipher,modes
from PIL import Image

from companion_graphic_archive_folder_ports import uint
from fairytale_and_aqua_folder_ports import make_voice
from legacy_archive_folder_ports import verify
from unity_companion_folder_ports import img
from verify_audio_folder_ports import dump, lines, read, run


def enc_blowfish(data,key,bytes_to_encode):
    assert bytes_to_encode%8==0 and bytes_to_encode<=len(data)
    reverse_words=lambda buf:b''.join(buf[i:i+4][::-1] for i in range(0,len(buf),4))
    bf=Cipher(Blowfish(key),modes.ECB()).encryptor()
    wire=bf.update(reverse_words(data[:bytes_to_encode]))+bf.finalize()
    return reverse_words(wire)+data[bytes_to_encode:]


def aligned(raw):
    return raw+bytes(-len(raw)%8)


def tamamo_pack(files,key):
    table=bytearray()
    body=bytearray()
    for name,mode,plain in files:
        if mode:
            wire=aligned(bz2.compress(plain) if mode==3 else plain)
            wire=enc_blowfish(wire,key,len(wire))
        else:wire=plain
        table+=uint(len(plain))+name.encode('cp932')+b'\0'+uint(len(wire))
        body+=bytes((mode,))+wire
    table=aligned(table)
    return b'PACK_FILE001'+uint(len(files),len(table))+enc_blowfish(table,key,len(table))+body


def mask_mg(raw,key):
    if not key:return raw
    return bytes(value^((key[i%len(key)]+27*(i//len(key)))&255) for i,value in enumerate(raw))


def mgpk_pack(files,key,version):
    at=12+48*len(files)
    table=bytearray()
    data=bytearray()
    for name,wire in files:
        label=name.encode('utf-8')
        assert len(label)<=31
        table+=bytes((len(label),))+label.ljust(31,b'\0')+uint(at+len(data),len(wire))+bytes(8)
        data+=mask_mg(wire,key)
    return b'MGPK'+uint(version,len(files))+table+data


def hash_name(name,seed):
    code=0
    for c in name.upper():
        code=(ord(c)+0x19919*code+seed)&0xffffffffffffffff
    return code


def tac_pack(files,version,seed):
    buckets={}
    offset=0
    data=bytearray()
    for name,plain,packed,partial,is_known in files:
        code=hash_name(name,seed)
        if packed:wire=zlib.compress(plain)
        else:
            key=f'{code}_tlib_secure_'.encode()
            stop=(min(len(plain),10240) if partial else len(plain))&~7
            wire=enc_blowfish(plain,key,stop)
        bucket=buckets.setdefault(code&65535,[])
        bucket.append(struct.pack('<Q4I',code>>16,packed,len(plain),offset,len(wire)))
        data+=wire
        offset+=len(wire)
    index=bytearray()
    rows=bytearray()
    at=0
    for key,bucket in buckets.items():
        index+=struct.pack('<HHI',key,len(bucket),at)
        rows+=b''.join(bucket)
        at+=len(bucket)
    wire=zlib.compress(index+rows)
    head=b'TArc'+version+bytes(12)+uint(len(files),len(buckets),len(wire),seed)
    if version==b'1.10':head+=bytes(8)
    return head+enc_blowfish(wire,b'TLibArchiveData',len(wire)&~7)+data


def vc_bits(fields):
    bits=[]
    for v,n in fields:
        bits+=list((v>>s)&1 for s in range(n-1,-1,-1))
    return bytes(sum(bit<<i for i,bit in enumerate(bits[at:at+8])) for at in range(0,len(bits),8))


def cps(plain,mode):
    word=uint((0x0a415fcf^len(plain))+(mode<<28))
    if mode==0 or mode==3 and len(plain)<=128:
        raw=bytearray(word+plain)
    elif mode==1:
        at=0
        fields=[]
        while at<len(plain):
            repeated=1
            while repeated<15 and at+repeated<len(plain) and plain[at+repeated]==plain[at]:repeated+=1
            if repeated>=4:
                fields.extend(((repeated,4),(0,1),(plain[at],8)))
                at+=repeated
            else:
                length=min(16,len(plain)-at)
                fields.extend(((length-1,4),(1,1)))
                fields.extend((x,8) for x in plain[at:at+length])
                at+=length
        raw=bytearray(word+vc_bits(fields))
    elif mode==2:
        groups=[plain[i:i+2] for i in range(0,len(plain),2)]
        assert all(len(x)==2 for x in groups)
        table=[b'\0\0',b'\xff\xff',b'\xff\0',b'\0\xff']+[b'\0\0']*12
        fields=[]
        for pair in groups:
            if pair in table:
                i=table.index(pair)
                fields.extend(((0,1),(0,i),(1,1)))
            else:fields.extend(((1,1),(pair[1],8),(pair[0],8)))
        raw=bytearray(word+b''.join(table)+bytes(2)+vc_bits(fields))
    else:
        fields=[]
        at=128
        while at<len(plain):
            distance=3
            run=0
            while run<17 and at+run<len(plain) and plain[at+run]==plain[at+run-distance]:run+=1
            if run>=2:
                fields.extend(((1,1),(distance-1,7),(run-2,4)))
                at+=run
            else:
                fields.extend(((0,1),(plain[at],8)))
                at+=1
        raw=bytearray(word+plain[:128]+vc_bits(fields))
    if len(raw)>=0x308:
        n=len(raw)-8
        a,b=8+255+2*(n//512),8+n-510
        raw[a],raw[b]=raw[b],raw[a]
        a,b=8+n-255,8+n//512+255
        raw[a],raw[b]=raw[b],raw[a]
        raw[4]^=raw[-1]
    return raw


def vc_pack(entries,trial):
    key=0x38 if trial else 0x58
    mask=0x25 if trial else 0x24
    labels=[name.encode('cp932') for name,_ in entries]
    names=b''.join(x+b'\0' for x in labels)
    length=len(entries)*16+len(names)
    at=32+length
    table=bytearray(uint(0))
    body=bytearray()
    for label,(name,plain) in zip(labels,entries):
        table+=uint(len(label),at+len(body),len(plain))
        if len(table)<16*len(entries):table+=uint(0)
        body+=bytes(v^mask for v in plain)
    table+=names
    assert len(table)==length
    word=key*0x01010101
    head=('ＶＣ体験版' if trial else 'ＶＣ製品版').encode('cp932')+bytes(14)+uint(len(entries)^word,length^word)
    return head+bytes(v^key for v in table)+body


def create(root,parameters):
    root.mkdir(exist_ok=True,parents=True)
    types=read(root.parent/'封包第五十一批类型.json')
    keys=read(Path(parameters))
    rows=[]
    wav=make_voice()
    png=img('PNG',(21,34,90))
    bm=img('BMP',(70,101,192))
    setup=b'Title=Guide\nlayout=sample\n' + b'Z'*360
    def row(n,data,category):
        return dict(name=n,sha256=hashlib.sha256(data).hexdigest().upper(),category=category)
    def emit(tag,leaf,blob,items,variant,scheme=None):
        id=f'case{len(rows)+1:03d}'
        source=id+'/'+leaf
        file=root/'构造输入'/source
        file.parent.mkdir(parents=True,exist_ok=True)
        file.write_bytes(blob)
        rows.append(dict(id=id,source=source,tag=tag,owner=types[tag],rows=items,
                         sample='构造文件',variant=variant,referenceScheme=scheme))

    for i,key in enumerate(keys['tamamo']):
        files=[('voice.wav',0,wav),('資料.txt',1+i%2,setup),('bg.png',3,png)]
        emit('PCK/TAMAMO','demo.pck',tamamo_pack(files,base64.b64decode(key['value'])),
             [row(n,b,c) for (n,_,b),c in zip(files,('语音','脚本与配置','其他图像'))],
             '按完整目录确认方案，包含原样、分块和 BZip2',key['title'])

    initial=b'Replay note\r\nZ'
    commands=bytes((len(initial)-1,))+initial+bytes((0xe0,250,0,0x20,0))
    expected=initial+b'Z'*(259+3)
    for i,key in enumerate(keys['mg']+[{ 'title':'plain','value':'' }]):
        clear=key['title']=='plain'
        files=[('voice.wav',wav),('カット.png',png),('dialogue.txt',setup if clear else commands)]
        expected_rows=[row('voice.wav',wav,'语音'),row('カット.png',png,'其他图像'),
                       row('dialogue.txt',setup if clear else expected,'脚本与配置')]
        emit('MGPK','demo.pac',mgpk_pack(files,base64.b64decode(key['value']),1+i%2),expected_rows,
             'UTF-8 名称、滚动字节和 LZF 长短回引' if not clear else '明确匹配原样媒体头及文本',key['title'])

    color=Image.new('RGBA',(96,48))
    color.putdata([(x*43%256,y*77%256,(x*53+y*17)%256,255) for y in range(48) for x in range(96)])
    output=BytesIO()
    color.save(output,'PNG',compress_level=0)
    full=output.getvalue()
    assert len(full)>10240
    for version,seed in ((b'1.00',33721),(b'1.10',0xca18d2a7)):
        files=[('r01.png',full,False,True,True),('bgm01.wav',wav,False,False,True),
               ('parts/font/font_common.txt',setup,True,False,True),('temporary-verification-frame.png',png,False,True,False),
               ('tool-readback-pending.a',setup,True,False,False)]
        expect=[row(name if known else f'{hash_name(name,seed):016X}'+('' if packed else '.png'),body,cat)
                for (name,body,packed,partial,known),cat in zip(files,('其他图像','音乐','脚本与配置','其他图像','其他资源'))]
        emit('TAC','demo.tac',tac_pack(files,version,seed),expect,
             '名称名单、哈希序号、压缩与超过 10,240 字节的图像首段变换')

    big=Image.new('RGB',(27,23),(63,114,87))
    output=BytesIO()
    big.save(output,'BMP')
    big_bmp=output.getvalue()
    for i,mode in enumerate((0,1,2,3,3)):
        plain=big_bmp if i==0 else png if i==4 else bm
        entries=[('vn.cs',bytes((b+1)&255 for b in setup)),('c001.cps',cps(plain,mode)),('voice.wav',wav)]
        expect=[row('vn.cs',setup,'脚本与配置'),row('c001.cps',plain,'其他图像'),row('voice.wav',wav,'语音')]
        emit('PAK/VC','demo.pak',vc_pack(entries,i%2==0),expect,
             f'版本签名、脚本和 CPS 模式 {mode}；'+('更大载荷的首位和位置变换' if i==0 else '直读/字面量/字典输入'))

    negative=root/'无MG方案'
    negative.mkdir(exist_ok=True)
    # Keep the ordinary WAV readable while the two unknown new assets stay pending.
    wire=[('voice.wav',wav),('image.png',bytes([21^b for b in png])),('metadata.txt',b'\x00\x01\x02'+setup)]
    (negative/'broken.pac').write_bytes(mgpk_pack(wire,b'',1))
    dump(root/'构造样本期望.json',rows)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root,sys.argv[3])
    else:
        output=Path(sys.argv[3])
        cmd=sys.argv[4:]
        code=verify(root,output,cmd,sys.argv[1]=='recheck')
        if not code:
            dest=output/'无MG方案'
            run(*cmd,'--extract',root/'无MG方案','--output',dest,'--rules-only','--no-compose')
            assert read(dest/'运行结果.json')['unexportedEntries']==2
            row,=lines(dest/'assets.jsonl')
            assert row['kind']=='audio'
        raise SystemExit(code)
