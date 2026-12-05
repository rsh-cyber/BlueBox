"""Construct Caramel BOX and Kogado packages with independent expected payloads."""
from pathlib import Path
import hashlib
import struct
import sys
import zipfile
import zlib

from PIL import Image

from fairytale_and_aqua_folder_ports import lzss, make_voice
from legacy_archive_folder_ports import verify as verify_archive
from picture_folder_ports import verify as verify_pictures
from unity_companion_folder_ports import img
from verify_audio_folder_ports import dump, lines, read, run


def uint(*data):
    return struct.pack('<'+'I'*len(data),*data)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def gamma(value):
    binary=f'{value:b}'
    return '0'*(len(binary)-1)+binary


def be24(value):
    return value.to_bytes(3,'big')


def inverse(body):
    return bytes(b^255 for b in body)


def lze_parts(parts):
    out=bytearray(b'lz'+struct.pack('>I',sum(len(plain) for plain,_ in parts)))
    for plain,back in parts:
        amount=len(plain) if back is None else back[0]
        bits=gamma(amount+1)+''.join(f'{v:08b}' for v in plain[:amount])
        if back:bits+=gamma(back[1])+gamma(len(plain)-amount)
        bits=bits.ljust((len(bits)+15)//16*16,'0')
        out.extend(b'ze'+struct.pack('>H',len(plain))+int(bits,2).to_bytes(len(bits)//8,'big'))
    return bytes(out)


def name_map(items):
    text=bytearray();table=bytearray(uint(len(items)))
    for pair in items:
        for value in pair:
            table.extend(uint(len(text)))
            text.extend(value.encode('cp932')+b'\0')
    return table+text


def arc3_bytes(files,version,offset_form=False):
    width=64
    loc=4
    base=2
    index=bytearray()
    body=bytearray(width*loc)
    for ordinal,(short,raw,encrypted,descriptor) in enumerate(files):
        leaf,ext=short.rsplit('.',1)
        name=(ext+leaf).encode('cp932')
        record=bytes([len(name)])+name+be24(loc-base)
        if descriptor=='reset':record=bytes([0xf0|len(name)])+name+be24(loc-base)+bytes(3)
        if descriptor=='increment':record=b'\xff'+be24(loc-base)
        if descriptor=='patch':record=b'\xa1'+name[10:11]+be24(loc-base)
        if offset_form and ordinal==0:
            record=bytes([len(name)])+name+be24(loc-base+3)
        if offset_form and ordinal==1:
            assert short==files[0][0] and loc-base==4
            record=b'\xf0'+be24(loc-base)
        index+=record
        entry=bytearray(32)
        struct.pack_into('>I',entry,8,len(raw))
        struct.pack_into('>I',entry,20,2 if encrypted else 0)
        data=entry+(inverse(raw) if encrypted else raw)
        body+=data+bytes(-len(data)%width)
        loc+=len(data+bytes(-len(data)%width))//width
    assert len(index)<=len(body)-width
    index_cluster=2 if offset_form else 1
    body[:32]=b'arc3'+struct.pack('>7I',version,width,base,0,0,index_cluster,len(index))
    index_at=index_cluster*width
    body[index_at:index_at+len(index)]=index
    return body


def tz_bytes(blocks):
    result=bytearray(b'tZ'+uint(sum(length for _,_,length in blocks)))
    for i,(kind,raw,length) in enumerate(blocks):
        key=(1023+i*601)&65535
        result+=kind+struct.pack('<3H',len(raw),length,key)
        data=bytearray(raw)
        for p in range(0,len(data)-1,2):
            key=(key*0x1465d9+0x0fb5)&0xffffffff
            value=struct.unpack_from('<H',data,p)[0]
            struct.pack_into('<H',data,p,(value+(key>>16))&65535)
        result+=data
    return bytes(result)


def tz_literal(raw):
    return b''.join(bytes([len(part)])+part for at in range(0,len(raw),120) if (part:=raw[at:at+120]))+b'\0'


def tz_standard(raw,compressed):
    if compressed:
        return tz_bytes([(b'Zt',tz_literal(raw),len(raw))])
    return tz_bytes([(b'St',raw,len(raw))])


def arc4_bytes(files,packed_index):
    width=128 if packed_index else 64
    names=bytearray();index=bytearray();table=bytearray()
    base=0x800//width
    data=bytearray()
    for name,wire,parts in files:
        string=name.encode('cp932')
        name_at=len(names)
        names+=string+bytes(len(string)&1)
        if parts==1:s=0
        else:s=len(table)//3
        index+=be24(name_at//2)+bytes((len(string),parts))
        if parts==1:index+=be24(len(data)//width)
        else:index+=be24(s)
        fragments=[wire] if parts==1 else [wire[:9],wire[9:19],wire[19:]] if parts==3 else [wire[:17],wire[17:]]
        assert len(fragments)==parts and all(fragments)
        if parts>1:
            old=len(table)
            table+=bytes(3*parts)
        for j in reversed(range(parts)):
            segment=fragments[j]
            if parts>1:table[old+3*j:old+3*j+3]=be24(len(data)//width)
            block=b'DATA'+struct.pack('>I',len(segment))+bytes(8)+segment
            data+=block+bytes(-len(block)%width)
    packed=tz_standard(index+names+table,packed_index)
    head=bytearray(0x800)
    head[:4]=b'ARC4'
    struct.pack_into('<11I',head,4,0x10000,len(packed),width,len(files),48,0,48+len(index),
                     0,48+len(index)+len(names),0,base)
    head[48:48+len(packed)]=packed
    return head+data


def kg_arc(blocks):
    names=bytearray()
    body=bytearray()
    sections=[]
    for kind,header,files in blocks:
        pointers=bytearray()
        entries=bytearray()
        for name,payload,size,id in files:
            pointers+=uint(len(names))
            names+=name.encode('utf-16le')+b'\0\0'
            start=len(body)
            if kind==b'OVA\0':
                entries+=uint(start,size,id)
                body+=inverse(payload)
            else:
                coded=lzss(payload)
                entries+=uint(start,len(coded),0,len(payload))
                body+=inverse(coded)
                if kind==b'DDS\0':entries+=uint(id)
        block=pointers+header+entries
        sections.append(kind+uint(0,len(files),len(block))+block)
    def packet(src):
        coded=inverse(lzss(src))
        return uint(len(coded)+12,1,len(src))+coded
    tables=packet(names)+packet(uint(len(sections))+b''.join(sections))
    head=bytes.fromhex('BEADBCA8')+uint(0,0,16+len(tables))
    return head+tables+body


def fcb_fixture(mode):
    w,h=14,5
    residual=bytearray()
    initial=[128,128,128,255]
    values=[]
    specs=[
        (0x00,1,[-2,1,-1,0]),
        (0x80,2,[12,-4,6,0]),
        (0xC0,3,[-24,-17,23,0]),
        (0xE0,3,[17,-7,-2,-31]),
        (0xF0,4,[38,16,-19,7]),
        (0xFE,4,[-26,55,-44,0]),
        (0xFF,5,[-46,-28,78,-10]),
    ]
    for y in range(h):
        pixel=initial.copy()
        for x in range(w):
            prefix,width,delta=specs[(x+y)%len(specs)]
            g,b,r,a=delta
            val=prefix<<((width-1)*8)
            if width==1:val|=(g+4)<<4|(b+2)<<2|r+2
            elif width==2:val|=(g+32)<<8|(b+8)<<4|r+8
            elif prefix==0xc0:val|=(g+128)<<13|(b+32)<<7|r+64
            elif prefix==0xe0:val|=(g+32)<<14|(b+8)<<10|(r+8)<<6|a+32
            elif prefix==0xf0:val|=(g+64)<<20|(b+32)<<14|(r+32)<<8|a+128
            elif prefix==0xfe:val|=(g+128)<<16|(b+128)<<8|r+128
            else:val|=(g+128)<<24|(b+128)<<16|(r+128)<<8|a+128
            residual.extend(val.to_bytes(width,'big'))
            pixel=[(v+d)&255 for v,d in zip(pixel,(g+b,g,g+r,a))]
            values.append(tuple(pixel[i] for i in (2,1,0,3)))
            if x==0:initial=pixel.copy()
    im=Image.new('RGBA',(w,h));im.putdata(values)
    if mode==0:
        at=128
        data=tz_bytes([(b'St',residual[:at],at),(b'Zt',tz_literal(residual[at:]),len(residual)-at)])
    else:
        coded=zlib.compress(residual)
        data=b'zlib'+struct.pack('>2I',len(residual),len(coded))+coded
    return b'fcb1'+uint(w,h,mode)+data,im


def create_archive(root):
    root.mkdir(exist_ok=True,parents=True)
    owners=read(root.parent/'封包第五十二批类型.json')
    wav=make_voice()
    png=img('PNG',(42,97,185))
    notes=b'FILE=readback\ncolor=blue\n'
    cases=[]
    def emit(tag,leaf,blob,items,variant):
        id=f'case{len(cases)+1:03d}'
        source=id+'/'+leaf
        path=root/'构造输入'/source
        path.parent.mkdir(exist_ok=True,parents=True)
        path.write_bytes(blob)
        cases.append(dict(id=id,source=source,tag=tag,owner=owners[tag],rows=items,
                          sample='构造文件',variant=variant))

    def row(name,blob,category):
        return dict(name=name,sha256=sha(blob).upper(),category=category)

    def raster(name,raw,pic,preview='GameRes|GameRes.PngFormat'):
        return dict(name=name,referenceSha256=sha(raw).upper(),previewOwner=preview,
                    expectedPixels=sha(pic.convert('RGBA').tobytes()),
                    expectedRefPixels=sha(pic.convert('RGBA').tobytes('raw','BGRA')),
                    category='其他图像')

    mappings=[('voice001.wav','voice/再生001.wav'),('cls.png','Chapter＊one.png')]
    info=name_map([(a,b.replace('＊','*')) for a,b in mappings])
    raw=b'line'+b'XY'*37
    files=[
        ('voice001.wav',wav,False,'reset'),
        ('voice002.wav',lze_parts([(wav[:300],None),(wav[300:],None)]),True,'increment'),
        ('voice003.wav',wav,True,'patch'),
        ('cls.png',lze_parts([(png,None)]),False,None),
        ('log.txt',lze_parts([(raw,(6,2))]),False,None),
        ('longinfo.$$$',lze_parts([(info,None)]),True,'reset')]
    emit('ARC3','sample.ar3',arc3_bytes(files,2),
         [row(mappings[0][1],wav,'语音'),row('voice002.wav',wav,'语音'),row('voice003.wav',wav,'语音'),
          row(mappings[1][1],png,'其他图像'),row('log.txt',raw,'脚本与配置'),row('longinfo.$$$',info,'其他资源')],
         '版本二，完整/增量名称、长名表、逐位取反和分块字典')

    # An index-relative offset record amends the preceding row even with the same short name.
    tiny_png=img('PNG',(30,40,50))
    assert len(tiny_png)<=96
    dup=[('sheet.png',tiny_png,False,None),('sheet.png',tiny_png,False,None)]
    emit('ARC3','sample.ac3',arc3_bytes(dup,1,offset_form=True),
         [row('sheet.png',tiny_png,'其他图像')]*2,'版本一，沿用名称的相对簇修正')

    tz_raw=b'[Readback]\ntoken='
    codes=bytes((2,88,89,0x83,1,90,0xc0,6,1,70,0xe0,0,62,0))
    # Each copy follows one emitted byte that seeds its repeated value.
    extra=b'X'+b'Y'*6+b'Z'*10+b'F'*67
    packed=tz_bytes([(b'St',tz_raw,len(tz_raw)),(b'Zt',codes,len(extra))])
    clear=tz_raw+extra
    fcb,im=fcb_fixture(1)
    for index in (False,True):
        files=[('voice/001.wav',wav,3),('settings.ini',packed,2),('幕間.png',png,1),('cut.fcb',fcb,3)]
        emit('ARC4','scene.dat',arc4_bytes(files,index),[
             row('voice/001.wav',wav,'语音'),row('settings.ini',clear,'脚本与配置'),row('幕間.png',png,'其他图像'),
             {**raster('cut.fcb',fcb,im,'ArcFormats|GameRes.Formats.CaramelBox.FcbFormat'),'sha256':sha(fcb).upper()}],
             '分段目录与载荷，St/Zt、三种回引距离，带 FCB 内嵌图像')

    art=Image.new('RGBA',(14,7))
    art.putdata([(3*x%256,11*y%256,(13*x+47*y)%256,(40+x*8+y*3)%256)
                 for y in range(7) for x in range(14)])
    for opaque in (False,True):
        rgba=art.copy()
        if opaque:rgba.putalpha(255)
        pixels=(art if opaque else rgba).tobytes('raw','BGRA')
        bins=[(b'BIN\0',b'',[('台本.txt',notes,len(notes),0),('cover.png',png,len(png),0)]),
              (b'OVA\0',uint(0,1,0,0,44)+wav[:44],[('voice/01.ova',wav[44:],len(wav),0)]),
              (b'DDS\0',uint(1,0 if opaque else 1,*art.size),[('cut.dds',pixels,len(pixels),0)])]
        emit('ARC/KOGADO','archive.arc',kg_arc(bins),[
             row('台本.txt',notes,'脚本与配置'),row('cover.png',png,'其他图像'),row('voice/01.ova',wav,'语音'),
             raster('cut.dds',pixels,rgba)],'逆向 LZSS 名称表和目录，拼接头音频及'+('BGRX' if opaque else '带 Alpha')+'图像')
    negative=root/'反例'
    negative.mkdir(exist_ok=True)
    corrupted=bytearray(arc4_bytes([('voice.wav',wav,1),('unknown.txt',b'tZ'+uint(8)+b'XX'+bytes(15),1)],False))
    (negative/'slice.dat').write_bytes(corrupted)
    dump(root/'构造样本期望.json',cases)


def create_image(root):
    root.mkdir(exist_ok=True,parents=True)
    owner=read(root.parent/'图像第三十七批类型.json')['FCB']
    cases=[]
    for mode in (0,1):
        data,pic=fcb_fixture(mode)
        id=f'case{mode+1:03d}'
        selected=Path('文件夹')/id
        source=selected/'cut.fcb'
        canonical=Path('凭据')/(id+'.png')
        (root/selected).mkdir(exist_ok=True,parents=True)
        (root/canonical.parent).mkdir(exist_ok=True)
        (root/source).write_bytes(data)
        pic.save(root/canonical)
        cases.append(dict(id=id,tag='FCB',owner=owner,source=source.as_posix(),selected=selected.as_posix(),
                          canonical=canonical.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',
                          sample='构造文件',entries=1,variant='七种残差和行预测；'+('zlib' if mode else 'tZ'),
                          sourceSha256=sha(data),expectedPixels=sha(pic.tobytes()),width=pic.width,height=pic.height))
    mixed=root/'混合封包';mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/'images.zip','w',zipfile.ZIP_DEFLATED) as z:
        for item in cases:
            p=root/item['source']
            z.write(p,item['id']+'/'+p.name)
    broken=root/'反例';broken.mkdir(exist_ok=True)
    (broken/'miss.fcb').write_bytes(b'fcb1'+uint(0,3,0)+bytes(10))
    dump(root/'图片样本.json',cases)


if __name__=='__main__':
    mode,root=sys.argv[1],Path(sys.argv[2])
    if mode=='create':create_archive(root)
    elif mode=='create-picture':create_image(root)
    elif (root/'图片样本.json').exists():verify_pictures(root,Path(sys.argv[3]),sys.argv[4:])
    else:
        output=Path(sys.argv[3])
        command=sys.argv[4:]
        result=verify_archive(root,output,command,mode=='recheck')
        if result==0:
            folder=output/'反例'
            run(*command,'--extract',root/'反例','--output',folder,'--rules-only','--no-compose')
            row,=lines(folder/'assets.jsonl')
            assert row['originalName']=='voice.wav' and row['kind']=='audio'
            assert read(folder/'运行结果.json')['unexportedEntries']==1
        raise SystemExit(result)
