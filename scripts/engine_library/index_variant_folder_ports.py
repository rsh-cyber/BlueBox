"""Construct and verify Nexton, FrontWing, Ail, Rit's, and Tail packages."""
from pathlib import Path
import hashlib
import struct
import subprocess
import sys
import zlib

from fairytale_and_aqua_folder_ports import lzss, make_voice
from legacy_archive_folder_ports import verify
from unity_companion_folder_ports import img
from verify_audio_folder_ports import dump, lines, read, run


def words(*values):
    return struct.pack('<'+'I'*len(values),*values)


def sha(data):
    return hashlib.sha256(data).hexdigest().upper()


def lst_package(items,moon,key):
    width=36 if moon else 64
    mask=key*0x01010101
    directory=bytearray(words(len(items)^mask))
    data=bytearray()
    for label,body,type in items:
        name=label.encode('cp932')
        coded=bytes(v if v==key else v^key for v in name)
        directory.extend(words(len(data)^mask,len(body)^mask)+coded.ljust(width,b'\0'))
        if not moon:directory.extend(struct.pack('<i',type))
        data.extend(bytes(x^((key+1)&255) for x in body) if not moon and type==1 else body)
    return data,directory


def flt_package(items,profile=None):
    at=256*(len(items)+1)
    table=bytearray()
    data=bytearray()
    for name,raw,compressed,masked in items:
        offset=at+len(data)
        packet=zlib.compress(raw) if compressed else raw
        if masked:
            key=0
            for b in offset.to_bytes(8,'little'):key^=b
            packet=bytes(v^key for v in packet)
        label=name.encode('utf-16le')
        assert len(label)<232
        index=bytearray(256)
        index[:len(label)]=label
        index[234]=int(compressed)
        index[235]=int(masked)
        struct.pack_into('<IIQ',index,240,len(packet),len(raw),offset)
        table+=index;data+=packet
    if profile:
        inverse=bytes(profile.index(v) for v in range(256))
        table=bytearray(table.translate(inverse))
    hdr=bytearray(256)
    hdr[:16]=b'LIB_PACKDATA0000'
    struct.pack_into('<I',hdr,20,len(items))
    struct.pack_into('<I',hdr,28,int(bool(profile)))
    assert len(hdr)+len(table)==at
    return hdr+table+data


def invert_lz_flags(source):
    body=bytearray(source)
    cursor=0
    while cursor<len(body):
        header=body[cursor]
        body[cursor]^=255
        cursor+=1
        for bit in range(8):
            if cursor==len(body):break
            cursor+=1 if header&(1<<bit) else 2
    return body


def ail_package(chunks,tail=b''):
    sizes=[0 if block is None else 0xffffffff if block is False else len(block) for block in chunks]
    return words(len(chunks),*sizes)+b''.join(b for b in chunks if b)+tail


def saf_package(items,where,id,flat=False):
    v6=id>=0x600
    names=bytearray()
    content=bytearray(2048)
    layout=[]
    def typeddir(name,first,total):
        layout.append((name,True,first,0,total))
    def typedfile(name,typ,raw):
        pos=len(content)//2048
        packed=(lzss(raw) if id&2 else zlib.compress(raw)) if typ else raw
        content.extend(packed+bytes(-len(packed)%2048))
        layout.append((name,False,pos,len(packed),len(raw) if typ else 0))
    if flat:
        for name,typ,raw in items:typedfile(name,typ,raw)
    else:
        typeddir('root',1,2)
        typeddir(where,3,len(items)-1)
        typedfile(*items[0])
        for item in items[1:]:typedfile(*item)
    records=bytearray()
    for name,isdir,pos,packed,original in layout:
        label=name.encode('cp932')
        if v6:
            records+=words(len(names)|(0x80000000 if isdir else 0),pos,packed,original)
            names+=label+b'\0'
        else:
            tag=bytes((label[0]|128,))+label[1:] if isdir else label
            records+=tag.ljust(20,b' ')+words(pos,packed,original)
    if id==0x501 or v6 and id&1:
        unit=16 if v6 else 32
        records=bytes(v^((239 if v6 else 223)+(i%unit)) for i,v in enumerate(records))
        names=bytes(v^((255-i)&255) for i,v in enumerate(names))
    header=struct.pack('<HH',id,len(layout))+(words(len(names)) if v6 else b'')
    head=header+records+names
    assert len(head)<=2048
    content[:len(head)]=head
    return content


def tail_run(raw,sig=b'PREN'):
    marker=247
    output=bytearray()
    i=0
    while i<len(raw):
        b=raw[i];n=i+1
        while n<len(raw) and raw[n]==b and n-i<255:n+=1
        count=n-i
        if count>=3:output.extend((marker,count,b))
        elif b==marker:output.extend((marker,count))
        else:output.extend(raw[i:n])
        i=n
    return sig+words(0,len(raw))+bytes((marker,0,0,0))+output


def tail_records():
    a=b'[Section]\nvalue='
    b=b'raster\nalias='
    clear=a+b+bytes((86,))*7+bytes((93,))*11+bytes((93,))*19
    ctl=bytes((0,len(a)))+a+bytes((1,))+words(len(b))+b+bytes((2,7,86,3))+words(11)+bytes((93,))
    ctl+=bytes((6,1,0,19,0,15))
    return b'CFP0'+words(0,len(clear))+ctl,clear


def tail_tree():
    raw=bytes(0x81 if x==66 else 0x17 for x in b'ABABBABBBAAABAABA')
    bits=''.join('1' if v==0x81 else '0' for v in raw)
    bits=bits.ljust((-len(bits))%8+len(bits),'0')
    wire=b'HP\0\0'+words(0,len(raw),256,2,len(raw))
    wire+=struct.pack('<9i',0x17,-1,-1,0x81,-1,-1,256,0x17,0x81)
    return wire+int(bits,2).to_bytes(len(bits)//8,'big'),raw


def tail_package(entries):
    text=bytearray();rows=bytearray();data=bytearray();dirs={}
    for name,raw in entries:
        folder,_,leaf=name.rpartition('/')
        folder_at=0xffffffff
        if folder:
            if folder not in dirs:
                dirs[folder]=len(text)
                text+=folder.encode('cp932')+b'\0'
            folder_at=dirs[folder]
        rows+=words(0,folder_at,len(text),len(data),len(raw))
        text+=leaf.encode('cp932')+b'\0'
        data+=raw
    hdr=b'CAF0'+words(0,len(entries),28,len(rows),28+len(rows),len(text))
    return hdr+rows+text+data


def create(root,table,ffmpeg):
    root.mkdir(exist_ok=True,parents=True)
    owners=read(root.parent/'封包第五十三批类型.json')
    wave=make_voice();png=img('PNG',(52,74,93));config=b'[Readback]\nEnabled=Yes\n'
    tone=subprocess.run([ffmpeg,'-v','error','-f','lavfi','-i','sine=frequency=380:sample_rate=22050:duration=0.12',
                         '-c:a','libvorbis','-f','ogg','pipe:1'],capture_output=True,check=True).stdout
    cases=[]
    def item(name,data,category):
        return dict(name=name,sha256=sha(data),category=category)
    def emit(tag,leaf,data,expected,scope,companion=None):
        id=f'case{len(cases)+1:03d}'
        path=root/'构造输入'/id/leaf
        path.parent.mkdir(exist_ok=True,parents=True)
        path.write_bytes(data)
        if companion is not None:path.with_name(path.name+'.lst').write_bytes(companion)
        cases.append(dict(id=id,source=id+'/'+leaf,tag=tag,owner=owners[tag],rows=expected,
                          sample='构造文件',variant=scope))

    payload=[('voice/試聴.wav',wave,-1),('image/場面.png',png,-1)]
    raw,idx=lst_package(payload,True,0xcc)
    emit('LST','media.bin',raw,[item('voice/試聴.wav',wave,'语音'),item('image/場面.png',png,'其他图像')],
         'MOON 44 字节定长表和日文路径',idx)
    payload=[('voice/line.tmp',wave,4),('art/画面.tmp',png,3),('rules.cfg',config,1),('options.ini',config,-1)]
    for key in (0x72,0xcc,0xff):
        raw,idx=lst_package(payload,False,key)
        emit('LST','archive.bin',raw,[item('voice/line.WAV',wave,'语音'),item('art/画面.PNG',png,'其他图像'),
            item('rules.SNX',config,'脚本与配置'),item('options.ini',config,'脚本与配置')],
            'Nexton 76 字节表、条目类型、Script XOR 和未标号资源',idx)

    flt=[('voice/0001.wav',wave,False,True),('背景/資料.png',png,True,True),('settings.ini',config,True,False)]
    for profile in (None,table.read_bytes()):
        emit('FLT','demo.flt',flt_package(flt,profile),[
            item(name,raw,category) for (name,raw,_,_),category in zip(flt,('语音','其他图像','脚本与配置'))],
            '查表目录和位置掩码组合，经 zlib 读回' if profile else '明文目录、明文与位置掩码，含压缩')

    for leaf,tail in (('voice.dat',b''),('voice.snl',bytes(129))):
        chunks=[b'\0'*4+wave,None,b'\x24\x19\x33\x41'+tone,False,
                b'\x34\x12\x66\x89\0\0'+png,b'\x01\0'+words(len(wave))+invert_lz_flags(lzss(wave)),b'EOF']
        emit('DAT/Ail',leaf,ail_package(chunks,tail),[
             item('voice#00000.wav',wave,'语音'),item('voice#00002.ogg',tone,'语音'),
             item('voice#00004.png',png,'其他图像'),item('voice#00005.wav',wave,'语音'),
             item('voice#00006',b'EOF','其他资源')],
             '缺位表和填充尾，四/六字节头、Ogg 和逆标志 LZSS')

    for version in (0x500,0x501,0x502,0x600,0x601,0x602,0x603):
        flat=version in (0x500,0x600)
        entries=[('settings.ini',True,config),('0001.wav',True,wave),('layout.png',False,png)]
        base='' if flat else 'voice/'
        expected=([item('settings.ini',config,'脚本与配置'),
                   item(base+'0001.wav',wave,'其他音频' if flat else '语音'),
                   item(base+'layout.png',png,'其他图像')])
        if not flat:expected=expected[1:]+expected[:1]
        emit('SAF','sample.saf',saf_package(entries,'voice',version,flat),expected,
             f'{version:04x} 版本，扇区、分组、文件名表和压缩')

    cfp,plain=tail_records()
    hp,decoded=tail_tree()
    grouped=[
        ('voice/line.wav',tail_run(wave,b'RP\0\0')),
        ('pictures/draw.png',tail_run(tail_run(png))),
        ('settings.ini',tail_run(cfp)),
        ('encoded.chunk',hp),
        ('notes.txt',config)
    ]
    emit('CAF','demo.caf',tail_package(grouped),[
        item('voice/line.wav',wave,'语音'),item('pictures/draw.png',png,'其他图像'),item('settings.ini',plain,'脚本与配置'),
        item('encoded.chunk',decoded,'其他资源'),item('notes.txt',config,'脚本与配置')],
         '名称表、目录相对地址、PREN/RP/CFP0/HP 和多层包装')
    negative=root/'载荷破损';negative.mkdir(exist_ok=True)
    (negative/'damage.snl').write_bytes(ail_package([b'\0'*4+wave,b'\x01\0'+words(800)+b'\x01\x25']))
    dump(root/'构造样本期望.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root,Path(sys.argv[3]),sys.argv[4])
    else:
        out=Path(sys.argv[3]);cmd=sys.argv[4:]
        result=verify(root,out,cmd,sys.argv[1]=='recheck')
        if not result:
            dest=out/'载荷破损'
            run(*cmd,'--extract',root/'载荷破损','--output',dest,'--rules-only','--no-compose')
            assert read(dest/'运行结果.json')['unexportedEntries']==1
            asset,=lines(dest/'assets.jsonl')
            assert asset['kind']=='audio'
        raise SystemExit(result)
