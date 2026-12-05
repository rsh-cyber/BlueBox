"""Folder tests for Nexas PAC, HSP DPM, SPACK, OMI and C's Ware PCS."""
from collections import Counter
from pathlib import Path
import hashlib
import io
import struct
import sys
import zlib

from PIL import Image

from advdx_ngs_stack_folder_ports import pe_resource
from fairytale_and_aqua_folder_ports import lzss, make_voice, mt_words
from legacy_archive_folder_ports import verify
from verify_audio_folder_ports import dump, read, run


def sha(b):
    return hashlib.sha256(b).hexdigest().upper()


def nexus_huff(data):
    order=sorted(Counter(data),key=lambda x:(-data.count(x),x))
    codes={}
    def tree(values,code):
        if len(values)==1:
            codes[values[0]]=code
            return '0'+f'{values[0]:08b}'
        pivot=len(values)//2
        return '1'+tree(values[:pivot],code+'0')+tree(values[pivot:],code+'1')
    tree_bits=tree(order,'')
    bits=tree_bits+''.join(codes[b] for b in data)
    bits+='0'*((-len(bits))%8)
    return bytes(int(bits[i:i+8],2) for i in range(0,len(bits),8))


def nexas(entries, mode, layout):
    payload=bytearray()
    width=32 if layout=='front32' else 64
    offset=12+(width+12)*len(entries) if layout!='tail64' else 12
    index=bytearray()
    for i,(name,plain) in enumerate(entries):
        if mode==0 or mode==4 and i==0:body=plain
        elif mode==1:body=lzss(plain)
        elif mode==2:body=nexus_huff(plain)
        else:body=zlib.compress(plain)
        assert mode!=4 or i==0 or len(body)!=len(plain)
        index+=name.encode('cp932').ljust(width,b'\0')
        index+=struct.pack('<III',offset+len(payload),len(plain),len(body))
        payload+=body
    header=b'PAC\0'+struct.pack('<II',len(entries),mode)
    if layout!='tail64':
        return header+index+payload
    directory=bytes(v^255 for v in nexus_huff(bytes(index)))
    return header+payload+directory+struct.pack('<I',len(directory))


def pack_dpm(entries, overlay=None):
    enabled=overlay is not None
    byte_count=sum(len(data) for name,key,data in entries)+4
    seed1,seed2=170,85
    if enabled:
        k=overlay
        seed1=((((k>>16)&255)*(k&255)//3)^byte_count)&255
        seed2=((((k>>8)&255)*(k>>24)//5)^byte_count^170)&255
    index=bytearray()
    items=bytearray()
    for name,key,data in entries:
        index+=struct.pack('<16sIIII',name.encode('cp932'),0,key,len(items),len(data))
        if not key:
            items+=data
            continue
        p=(seed1+((key>>16)^(key+90)))&255
        q=(seed2+((key>>24)^((key>>8)+165)))&255
        data=bytes(data)
        items+=bytes(((right-left+q)&255)^p for left,right in zip(b'\0'+data,data))
    return (b'DPMX'+struct.pack('<III',16+7+len(index)+4,len(entries),7)+
            bytes(7)+index+bytes(4)+items)


def spack_commands(parts):
    tokens=[]
    expanded=bytearray()
    for item in parts:
        if isinstance(item,bytes):
            expanded+=item
            tokens.extend((0,bytes([v])) for v in item)
            continue
        distance,count,bytes_in_count=item
        offset=distance-1 if distance<=10 else 10+(distance>>8)
        high=15 if bytes_in_count==2 else 14 if bytes_in_count==1 else count-1
        encoded=bytes([(high<<4)|offset])
        if bytes_in_count:
            encoded+=count.to_bytes(bytes_in_count,'little')
        if distance>10:
            encoded+=bytes([distance&255])
        tokens.append((1,encoded))
        for _ in range(count):
            expanded.append(expanded[-distance])
    data=bytearray()
    for i in range(0,len(tokens),32):
        chunk=tokens[i:i+32]
        data+=struct.pack('<I',sum(flag<<(31-j) for j,(flag,b) in enumerate(chunk)))
        data+=b''.join(b for flag,b in chunk)
    return bytes(data),bytes(expanded)


def spack(entries):
    rows=bytearray()
    body=bytearray()
    for name,method,data,raw in entries:
        rows+=struct.pack('<32sIIIBBH8x',name.encode('cp932'),len(body),len(raw),len(data),method,0,0)
        body+=data
    return b'SPack\0\1\0'+struct.pack('<4I',len(body),0,len(entries),0)+body+rows


def omi_rle(data):
    assert len(data)%2==0
    units=[data[i:i+2] for i in range(0,len(data),2)]
    marker=b'\x13\xbe'
    groups=bytearray(struct.pack('<I',len(units))+marker)
    i=0
    while i<len(units):
        n=1
        while i+n<len(units) and units[i+n]==units[i] and n<65535:
            n+=1
        groups+=(marker+units[i]+struct.pack('<H',n)) if n>2 or units[i]==marker else units[i]*n
        i+=n
    return groups


def omi(entries):
    header=[str(len(entries)).encode('ascii')]
    for name,image,content in entries:
        data=omi_rle(content) if image else content
        header.extend([name.encode('cp932'),str(len(data)).encode('ascii')])
    body=b''.join(omi_rle(data) if image else data for _,image,data in entries)
    data=b'\n'.join(header)+b'\n'+body
    key=7654321
    out=bytearray()
    for x in data:
        v=(x+key)&255
        out.append(((v<<1)|(v>>7))&255)
        key=(5*key-3)&0xffffffff
    return bytes(out)


def shuffle_pcs(data, key):
    blocks=len(data)//32
    if not blocks:return data
    transformed=bytearray(data)
    source=set()
    words=mt_words(key)
    for i in range(32):
        slot=next(words)%32
        while slot in source:
            slot=(slot+1)%32
        source.add(slot)
        transformed[slot*blocks:(slot+1)*blocks]=data[i*blocks:(i+1)*blocks]
    return transformed


def pcs(version, entries):
    seed=0x8799
    index=bytearray()
    body=bytearray()
    for name,raw in entries:
        if version>1:
            alternate=b'unused\0'
            index+=struct.pack('<IB',len(alternate),0)+alternate
        text=name.encode('cp932')
        mask=sum(text)&255
        encoded_name=bytes(((v<<4)|(v>>4))&255 for v in text)+bytes(1)
        index+=struct.pack('<IB',len(encoded_name),0)+encoded_name
        values=bytearray(struct.pack('<4I',len(body),len(raw),0,0))
        if version>=4:
            for j in range(4):
                k=(-1-mask)+((mask+(17<<j))&0x33)
                values[j]=(k-values[j])&255
                values[j+4]=(k-values[j+4])&255
        index+=values
        if version<4:
            body+=raw
        else:
            first=bytes((mask-v-1)&255 for v in raw[:512])
            if version==6:
                first=shuffle_pcs(first,int.from_bytes(hashlib.sha1(text).digest()[:4],'big'))
            body+=first+raw[512:]
    if version==6:
        index=shuffle_pcs(index,seed)
    return b'PCCS'+struct.pack('<HHII',version,seed,len(entries),16+len(index))+index+body


def pictures():
    im=Image.new('RGB',(12,4))
    im.putdata([((9*n)%256,(29*n)%256,(65*n)%256) for n in range(48)])
    def image_bytes(fmt):
        b=io.BytesIO()
        im.save(b,fmt)
        return b.getvalue()
    return image_bytes('BMP'),image_bytes('PNG'),image_bytes('TGA')


def create(root):
    root.mkdir(parents=True,exist_ok=True)
    types=read(root.parent/'封包第四十一批类型.json')
    cases=[]
    bmp,png,tga=pictures()
    voice=make_voice()
    text=b'Label test.\r\n'+b'Y'*81+b'\r\n'
    def emit(tag,name,data,items,label):
        key='case'+str(len(cases)+1).zfill(3)
        relative=Path(key)/name
        target=root/'构造输入'/relative
        target.parent.mkdir(exist_ok=True,parents=True)
        target.write_bytes(data)
        rows=[dict(name=n,sha256=sha(b),category=c) for n,b,c in items]
        cases.append(dict(id=key,tag=tag,owner=types[tag],source=relative.as_posix(),
                          sample='构造文件',variant=label,rows=rows))

    entries=[('scene.bmp',bmp),('voice/v01.wav',voice),('文案.txt',text)]
    categories=['其他图像','语音','脚本与配置']
    for layout in ('front32','front64','tail64'):
        for mode in range(5):
            emit('PAC/NEXAS','game.pac',nexas(entries,mode,layout),
                 [(name,body,category) for (name,body),category in zip(entries,categories)],
                 f'{layout} 目录，数据方法 {mode}')

    members=[('scene.bmp',0,bmp),('sample.wav',0x86756a1d,voice),('notes.txt',123456,text)]
    expected=[('scene.bmp',bmp,'其他图像'),('sample.wav',voice,'其他音频'),('notes.txt',text,'脚本与配置')]
    emit('DPM','game.dpm',pack_dpm(members),expected,'独立 DPMX 与混合保护条目')
    program=bytes(pe_resource(b'spare'))
    emit('DPM','game.exe',program+pack_dpm(members,0xac52ae58),expected,'PE 附带区与固定缺省参数')
    program=bytearray(program)
    start=0x200
    program[0x178:0x180]=b'.rdata\0\0'
    address=str((len(program)-0x10000)&0xffffffff).encode('ascii')+b'\0'
    program[start:start+len(address)]=address
    key=0x7e19b42d
    struct.pack_into('<I',program,start+23,key)
    emit('DPM','game.exe',program+pack_dpm(members,key),expected,'PE .rdata 字段确认配套参数')

    seed=b'ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789\r\nstage----'
    compressed,expanded=spack_commands([seed,(1,12,0),(24,37,1),(65,301,2),b'\r\nlast'])
    emit('SPACK','game.dat',spack([('scene.png',0,png,png),
         ('voice.dat',1,bytes(v^255 for v in voice),voice),('stage.txt',2,compressed,expanded)]),
         [('scene.png',png,'其他图像'),('voice.dat',voice,'语音'),('stage.txt',expanded,'脚本与配置')],
         '明文、逐字节变换及 3 类回引长度，含多标志字和 .dat 音频')

    for ext,body in [('bmp',bmp),('tga',tga)]:
        name='立ち絵.'+ext
        emit('DAT/OMI','scrdat',omi([(name,True,body),('sample.wav',False,voice),('notes.txt',False,text)]),
             [(name,body,'其他图像'),('sample.wav',voice,'其他音频'),('notes.txt',text,'脚本与配置')],
             f'CP932 名表，绝对偏移状态，逐字 RLE {ext.upper()}')

    for ver in range(1,7):
        entries=[('背景.bmp',bmp),('sample.wav',voice),('notes.txt',text)]
        emit('PCS','assets.pcs',pcs(ver,entries),[('背景.bmp',bmp,'其他图像'),('sample.wav',voice,'其他音频'),
             ('notes.txt',text,'脚本与配置')],f'版本 {ver}，独立名称与首段参数')

    bad=root/'反例'
    bad.mkdir(exist_ok=True)
    (bad/'game.dat').write_bytes(b'SPack\0\2\0'+bytes(24))
    (bad/'scrdat').write_bytes(b'not a directory\n'*3)
    (bad/'broken.pac').write_bytes(b'PAC\0\1\0\0\0\5\0\0\0'+bytes(90))
    dump(root/'构造样本期望.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(root)
    else:
        out=Path(sys.argv[3])
        code=verify(root,out,sys.argv[4:],sys.argv[1]=='recheck')
        if code==0:
            run(*sys.argv[4:],'--scan',root/'反例','--report',out/'反例.json','--rules-only')
            assert not any(x['reason']=='accepted' for x in read(out/'反例.json')['readerTrials'])
        raise SystemExit(code)
