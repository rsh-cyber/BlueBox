"""Archive fixtures with independent SAS5, Maika, and Strikes reference output."""
import hashlib
from pathlib import Path
import struct
import sys
from PIL import Image

from fairytale_and_aqua_folder_ports import lzss, make_voice
from legacy_archive_folder_ports import verify
from unity_companion_folder_ports import img
from verify_audio_folder_ports import dump, lines, read, run


def u32(*values):
    return struct.pack('<'+'I'*len(values),*values)


def be(*values):
    return struct.pack('>'+'I'*len(values),*values)


def sha(data):
    return hashlib.sha256(data).hexdigest().upper()


def sas_code(clear):
    previous=0
    transformed=bytearray()
    for b in clear:
        v=b^previous
        transformed.append(v)
        previous=(previous+v+18)&255
    return bytes(transformed)


def sec5(parts):
    return b'SEC5'+u32(0)+b''.join(name.encode('ascii')+u32(len(body))+body for name,body in parts)+b'ENDS'


def z(text):
    return text.encode('cp932')+b'\0'


def resr(rows):
    content=bytearray(u32(len(rows)))
    for name,kind,typecode,path,slot in rows:
        index=z(path)+u32(slot)
        content.extend(z(name)+z(kind)+z(typecode)+u32(len(index))+index)
    return bytes(content)


def res2(rows):
    names=bytearray()
    pointers={}
    def referenced(s):
        if s not in pointers:
            pointers[s]=len(names)
            label=s.encode('cp932')
            names.extend(u32(len(label))+label)
        return b'\x91'+struct.pack('<h',pointers[s])
    table=bytearray(u32(len(rows)))
    for name,kind,typecode,path,slot in rows:
        table.extend(referenced(name)+referenced(kind)+referenced(typecode)+b'\x03')
        table.extend(referenced('unknown-extra')+b'\x81\x02\x00')
        table.extend(referenced('arc-index')+b'\x80'+bytes((slot,)))
        table.extend(referenced('path')+referenced(path))
    return u32(len(names))+names+table


class InlineBits:
    def __init__(self):
        self.wire=bytearray()
        self.pos=0
        self.branch=16

    def add(self,*values):
        for value in values:
            if self.branch==16:
                self.branch=0
                self.pos=len(self.wire)
                self.wire.extend(b'\0\0')
            if value:
                self.wire[self.pos+self.branch//8]|=1<<(self.branch&7)
            self.branch+=1
        return self

    def byte(self, n):
        self.wire.append(n)

    def word_bits(self, n, count):
        self.add(*(n>>(count-1-i)&1 for i in range(count)))


def iar_bits(w,h,depth,pitch):
    size=pitch*h
    assert size>510
    source=InlineBits()
    data=bytearray()
    def emit(n):
        source.add(1).byte(n)
        data.append(n)
    def copy(distance,n):
        if n==2:
            if distance<=255:
                source.add(0,0,0).byte(distance-1)
            else:
                source.add(0,0,1).word_bits((distance-256)>>8,3)
                source.byte((distance-256)&255)
        else:
            number=distance-1
            source.add(0,1,number>>8,1).byte(number&255)
            if 3<=n<=6:
                source.add(*([0]*(n-3)),1)
            elif n<=8:
                source.add(0,0,0,0,1,n-7)
            elif n<=16:
                source.add(0,0,0,0,0,0)
                source.word_bits(n-9,3)
            else:
                source.add(0,0,0,0,0,1).byte(n-17)
        for _ in range(n):data.append(data[-distance])
    for i in range(300):emit((i*37+i//64*9)%256)
    copy(12,2)
    copy(280,2)
    for n in (3,4,5,6,7,8,9,16,17,37):copy(3,n)
    for i in range(len(data),size):emit((i*23+i//5*3)%256)
    assert len(data)==size
    return bytes(source.wire),bytes(data)


def iar_frame(version,depth,compressed,palette,offset,flags=0):
    w,h=27,19
    pitch=(w*(depth//8)+3)&~3
    colors=[((i*9)%256,(i*13)%256,(i*3)%256,255) for i in range(256)]
    pal=bytes(v for r,g,b,_ in colors for v in (b,g,r)) if palette else b''
    if compressed:
        body,decoded=iar_bits(w,h,depth,pitch)
    else:
        decoded=bytes((n*11+n//9*7)%256 for n in range(pitch*h))
        body=decoded
    header=bytearray(48 if version==1 else 64 if version<4 else 72)
    struct.pack_into('<H',header,0,{8:2,24:28,32:60}[depth]|flags)
    header[3]=int(compressed)
    struct.pack_into('<3I',header,8,len(decoded),len(pal),len(body))
    struct.pack_into('<iiIII',header,24,*offset,w,h,pitch)
    ref=b'IAR\0SAS5'+struct.pack('<IIiiIIII',w,h,*offset,depth,pitch,len(pal),len(decoded))+pal+decoded
    pixels=[]
    for y in range(h):
        for x in range(w):
            at=y*pitch+x*(depth//8)
            b=decoded[at]
            if depth==8:
                pixels.append(colors[b] if palette else (b,b,b,255))
            else:
                g,r=decoded[at+1:at+3]
                a=decoded[at+3] if depth==32 else 255
                pixels.append((r,g,b,a))
    image=Image.new('RGBA',(w,h)); image.putdata(pixels)
    return header+pal+body,ref,image


def iar_archive(version, images):
    h=bytearray(32)
    h[:4]=b'iar '
    index_format='<I' if version<3 else '<Q'
    struct.pack_into('<H',h,4,version)
    struct.pack_into('<II',h,24,len(images),len(images))
    at=32+struct.calcsize(index_format)*len(images)
    index=bytearray()
    for row in images:
        index.extend(struct.pack(index_format,at))
        at+=len(row)
    return h+index+b''.join(images)


def maika_layer(magic,kind,expanded,version=0):
    if version:
        first=expanded[:-32]
        rep=expanded[-1:]
        expanded=b'BPR0'+bytes((48+version,))+bytes((2,))+u32(len(first))+first+bytes((1 if version==1 else 3,))+u32(32)+rep+b'\xff'
    compressed=bytearray(lzss(expanded))
    if kind=='E1':
        a,b=(13,14) if magic==b'AR2.0' else (11,12)
        compressed[9],compressed[b]=compressed[b],compressed[9]
        compressed[7],compressed[a]=compressed[a],compressed[7]
    return kind.encode('ascii')+u32(len(compressed),len(expanded))+compressed


def maika_archive(magic, rows):
    header=bytearray(64)
    header[:5]=magic
    payload=bytearray()
    names=bytearray()
    locations=[]
    for name,data in rows:
        title=name.encode('cp932')
        locations.append(len(names))
        names.extend(u32(len(payload),len(data))+bytes((len(title),))+title)
        payload.extend(data)
    split=len(rows)-1
    table=u32(18)+struct.pack('<H',split)+u32(18+locations[split])+struct.pack('<H',1)+u32(18+len(names))+b'\0\0'
    table+=names+b'\xff\xff\xff\xff'
    struct.pack_into('<HIII',header,8,64,len(table),64+len(payload),len(rows))
    return header+payload+table


def strikes_footer(length,index,seed):
    body=bytearray(100)
    x=length^0xdefd32d3
    body[:4]=bytes((x>>16&255,x&255,x>>8&255,x>>24))
    struct.pack_into('>II',body,24,length,index)
    values=[0]*56
    values[55]=seed
    n=1
    for i in range(1,55):
        a=21*i%55
        values[a],n,seed=n,(seed-n)%1000000000,n
    for _ in range(4):
        for j in range(1,56):
            values[j]=(values[j]-values[(j+30)%55+1])%1000000000
    return bytes(a^b for a,b in zip(body,be(*values[1:26])))


def strikes_mask(data):
    mask=(b'\x6c\x9a\x3a\xc5' if len(data)>=16 else b'\xc5\x3a\x9a\x6c')
    return bytes(v^(mask[i&3] if i<16 else 0) for i,v in enumerate(data))


def strikes_chunk(data,at,flag=0):
    return data[:at]+be(len(data)|flag)+data[at:]


def strikes_archive(groups,zipped,seed):
    payload=bytearray()
    directory=bytearray()
    for group in groups:
        directory+=bytes(12)+be(len(group))
        for name,raw,use_zip,encrypted,insert in group:
            codec=lzss(raw) if use_zip else raw
            if encrypted:codec=strikes_mask(codec)
            if insert:codec=strikes_chunk(codec,insert)
            label=name.encode('cp932').ljust(40,b'\0')
            directory+=label+be(len(payload),len(codec))+u32(int(encrypted),len(raw))
            payload.extend(codec)
    at=len(payload)
    index=lzss(directory) if zipped else directory
    idx=be(len(directory))+strikes_chunk(index,32,0x80000000 if zipped else 0)
    length=at+len(idx)
    return payload+idx+be(seed)+strikes_footer(length,at,seed)


def create(root):
    root.mkdir(exist_ok=True,parents=True)
    owners=read(root.parent/'封包第五十八批类型.json')
    cases=[]
    wav=make_voice()
    png=img('PNG',(31,139,222))
    script=bytes((123,2,125,51,1,3,0,0,64,111,7,5,201))
    sms=[('CODE',sas_code(script)),('DATA',b'Binary tag for the test\0'),('RESR',resr([('unused.bin','data','file-extra','base.arc',0)]))]
    def row(name,data,category):
        return dict(name=name,sha256=sha(data),category=category)
    def add(tag,leaf,wire,rows,note,side=None):
        c=f'case{len(cases)+1:03d}'
        target=root/'构造输入'/c/leaf
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(wire)
        plan=dict(id=c,tag=tag,owner=owners[tag],source=c+'/'+leaf,rows=rows,
                  sample='构造文件',variant=note)
        if side:
            next_file,body,fields=side
            (target.parent/next_file).write_bytes(body)
            plan['primaryPackage']=leaf
            plan['companionRows']=[dict(package=next_file,name=name,sha256=sha(data)) for name,data in fields]
        cases.append(plan)

    add('SEC5','startup.sec5',sec5(sms),
        [row(n,script if n=='CODE' else data,'脚本与配置' if n in ('CODE','RESR') else '其他资源') for n,data in sms],
        '四字标签、尾标识、CODE 串行恢复')
    for v,depth,compressed,palette in ((1,8,False,False),(2,24,False,False),(3,8,True,True),(4,32,True,False)):
        offset=(-19+v,27-v)
        image,expected,im=iar_frame(v,depth,compressed,palette,offset)
        side=None
        name='album#00000'
        if v in (2,3):
            name='illustration.png'
            labels=[(name,'image','file-iar','system/album.iar',0),('irrelevant.png','image','file-iar','other.iar',2)]
            fields=[('RES2' if v==3 else 'RESR',res2(labels) if v==3 else resr(labels))]
            side=('scene.sec5',sec5(fields),fields)
        validate=dict(name=name,referenceSha256=sha(expected),expectedRefPixels=sha(im.tobytes('raw','BGRA')).lower(),
            expectedPixels=sha(im.tobytes()).lower(),previewOwner='ArcFormats|GameRes.Formats.Sas5.IarFormat',
            geometry=[-offset[0],-offset[1],*im.size],category='其他图像')
        add('IAR','album.iar',iar_archive(v,[image]),[validate],f'版本 {v}，{depth} 位色，索引与精确像素',side)

    for signature in ('MK2.0','BL2.0','SL1.0','LS2.0','AR2.0','MP2.0'):
        magic=signature.encode('ascii')
        theme=b'[Theme]\nAuto=1\nColor=255\n' + b' '*32
        number=1 if signature in ('MK2.0','BL2.0','SL1.0') else 2
        rows=[('voice.wav',wav),('clear.png',maika_layer(magic,'D1' if number==1 else 'F1',png)),
              ('theme.ini',maika_layer(magic,'E1',theme,number))]
        add('DAT/MK2','bundle.dat',maika_archive(magic,rows),
            [row('voice.wav',wav,'语音'),row('clear.png',png,'其他图像'),row('theme.ini',theme,'脚本与配置')],
            signature+' 组索引、LZSS 及 BPR0'+str(number))

    short=b'[A]\nk=2\n'
    for pack_index,seed in ((False,1231093),(True,78121321)):
        groups=[[('voice.wav',wav,False,False,0),('parts.png',png,True,True,16)],
                [('short.ini',short,False,True,0)]]
        add('PCK/AVG','AVGDatas.pck',strikes_archive(groups,pack_index,seed),
            [row('0000/voice.wav',wav,'其他音频'),row('0000/parts.png',png,'其他图像'),
             row('0001/short.ini',short,'脚本与配置')],
            '尾索引、分组与两种加密长度，'+('索引压缩' if pack_index else '索引原样'))

    paired=root/'同作多入口'
    paired.mkdir(exist_ok=True)
    voice=paired/'voice.war'
    body=u32(16,len(wav)-44)+wav[20:36]+wav[44:]
    voice.write_bytes(b'war '+u32(0,1,24,40,len(body))+bytes(16)+body)
    pic,_,_=iar_frame(4,32,True,False,(0,0))
    (paired/'album.iar').write_bytes(iar_archive(4,[pic]))
    glue=res2([('v001','audio','file-war','voice.war',0),('cut_1.png','image','file-iar','album.iar',0)])
    (paired/'scene.sec5').write_bytes(sec5([('RES2',glue)]))

    negative=root/'IAR待核'
    negative.mkdir(exist_ok=True)
    good=iar_frame(1,8,False,False,(0,0))[0]
    diff=iar_frame(1,8,False,False,(0,0),flags=0x800)[0]
    (negative/'image.iar').write_bytes(iar_archive(1,[good,diff]))
    dump(root/'构造样本期望.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(root)
    else:
        out=Path(sys.argv[3]); cmd=sys.argv[4:]
        status=verify(root,out,cmd,sys.argv[1]=='recheck')
        if not status:
            paired=out/'同作多入口'
            run(*cmd,'--extract',root/'同作多入口','--output',paired,'--rules-only','--no-compose')
            items={a['originalName']:a for a in lines(paired/'assets.jsonl')}
            assert items['v001.wav']['category']=='语音' and items['cut_1.png']['kind']=='image'
            result=out/'IAR待核'
            run(*cmd,'--extract',root/'IAR待核','--output',result,'--rules-only','--no-compose')
            assert read(result/'运行结果.json')['unexportedEntries']==1
            item,=lines(result/'assets.jsonl')
            assert item['kind']=='image'
        raise SystemExit(status)
