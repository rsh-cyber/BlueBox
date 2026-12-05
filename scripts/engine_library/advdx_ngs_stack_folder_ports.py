"""Verify stand-alone ADS, NPF and Stack GPK extraction from selected folders."""
import base64
import hashlib
import hmac
import io
from pathlib import Path
import struct
import sys
import zlib

from PIL import Image

from additional_archive_payload_folder_ports import make_wav
from legacy_archive_folder_ports import verify
from verify_audio_folder_ports import dump, read, run


def digest(body):
    return hashlib.sha256(body).hexdigest().upper()


def picture(w=11,h=7):
    image=Image.new('RGBA',(w,h))
    image.putdata([((17*i)%256,(111*i)%256,(71*i)%256,255) for i in range(w*h)])
    return image


def payload(im,fmt='PNG'):
    buf=io.BytesIO()
    im.save(buf,fmt)
    return buf.getvalue()


def ads_key(key, size):
    out=bytearray()
    for block in range((size+1023)//1024):
        num=struct.pack('<Q',block)
        signature=bytes(m^s for m,s in zip(hashlib.md5(num).digest(),hashlib.sha1(num).digest()))
        wire=hmac.digest(signature,key,'sha512')
        box=list(range(256))
        j=0
        for i in range(256):
            j=(j+box[i]+wire[i%len(wire)])%256
            box[i],box[j]=box[j],box[i]
        i=j=0
        for x in range(300+min(1024,size-len(out))):
            i=(i+1)%256
            j=(j+box[i])%256
            box[i],box[j]=box[j],box[i]
            if x>=300:
                out.append(box[(box[i]+box[j])%256])
    return bytes(out)


def ads(version,key,entries):
    base=16+(len(entries)+1)*4
    body=bytearray()
    offsets=[0xffffffff]
    for name,raw in entries:
        offsets.append(len(body))
        body+=struct.pack('<32sI',name.encode('cp932'),len(raw))+raw
    data=struct.pack('<4I',version,0,len(offsets),base)+struct.pack('<'+'I'*len(offsets),*offsets)+body
    return bytes(b^k for b,k in zip(data,ads_key(key,len(data))))


def s32(x):
    return (x+0x80000000)%0x100000000-0x80000000


def npf_crypto(body, seed, variant):
    def stream():
        if variant==1:
            k=seed
            for n in range(32+len(body)):
                base=s32(k^0x65ac9365)
                k=s32(base ^ (((base>>1)^base)>>3) ^ ((((base<<1)^base)<<3)&0xffffffff))
                if n>=32:
                    yield k&255
        else:
            state=s32(((seed>>12)^(seed<<18))-0x579e2b8d)
            f=s32((seed>>10)^(seed<<14))
            for _ in body:
                state=s32(state+f-0x15633649+((state>>12)^(state<<18)))
                yield state&255
    return bytes(v^c for v,c in zip(body,stream()))


def npf(variant, entries):
    data_at=32+20*len(entries)+sum(len(n.encode('cp932')) for n,b in entries)
    index=bytearray()
    names=bytearray()
    raws=bytearray()
    seeds=(0x402014fd, -123465781, 0x196083)
    for i,(n,b) in enumerate(entries):
        name=n.encode('cp932')
        seed=seeds[i]
        index+=struct.pack('<IIiII',0,data_at+len(raws),seed,len(name),len(b))
        names+=npf_crypto(name,seed,variant)
        raws+=npf_crypto(b,seed,variant)
    header=npf_crypto(struct.pack('<4sIIII',b'FAT ',0,len(entries),0,0),0x46415420,variant)
    return b'PACK'+struct.pack('<II',4,1)+header+npf_crypto(index,len(entries),variant)+names+raws


def lzw_pix(body):
    values=[]
    width=9
    # Split the source into two dictionary generations and exercise the bit-width control.
    for index,chunk in enumerate((body[:19],body[19:])):
        if index:
            values.append((258,width))
            width=9
        dictionary={bytes([value]):value for value in range(256)}
        phrase=bytes([chunk[0]])
        for b in chunk[1:]:
            candidate=phrase+bytes([b])
            if candidate in dictionary:
                phrase=candidate
                continue
            if width==9 and len(dictionary)>=272:
                values.append((257,width))
                width=10
            if dictionary[phrase]>=1<<width:
                values.append((257,width))
                width+=1
            values.append((dictionary[phrase],width))
            dictionary[candidate]=len(dictionary)+3
            phrase=bytes([b])
        values.append((dictionary[phrase],width))
    values.append((256,width))
    reservoir=0
    bits=0
    packed=bytearray()
    for value,width in values:
        reservoir|=value<<bits
        bits+=width
        while bits>=8:
            packed.append(reservoir&255)
            bits-=8
            reservoir>>=8
    if bits:
        packed.append(reservoir&255)
    return bytes(packed)


def npf_image(indexed):
    w,h=11,7
    if indexed:
        colors=[((i*5)&255,(i*7)&255,(i*3)&255,255) for i in range(16)]
        indexes=bytes((i*7)%16 for i in range(w*h))
        im=Image.new('RGBA',(w,h))
        im.putdata([colors[i] for i in indexes])
        tail=b''.join(bytes([b,g,r,0]) for r,g,b,_ in colors)+indexes
        depth=8
        count=len(colors)
    else:
        im=picture(w,h)
        tail=im.convert('RGB').tobytes('raw','BGRX')
        depth=32
        count=0
    dib=struct.pack('<IIIHHIIiiII',40,w,h,1,depth,0,len(tail),0,0,count,0)
    data=dib+tail
    n=len(data)
    stored=~((n>>16)|((n&65535)<<16))&0xffffffff
    return b'IMGX'+struct.pack('<I',stored)+lzw_pix(data),im


def pe_resource(code):
    rs=bytearray(512)
    def directory(at, named, integer):
        struct.pack_into('<IIHHHH',rs,at,0,0,0,0,named,integer)
    directory(0,1,0)
    struct.pack_into('<II',rs,16,0x80000058,0x80000018)
    directory(24,1,0)
    struct.pack_into('<II',rs,40,0x80000062,0x80000030)
    directory(48,0,1)
    struct.pack_into('<II',rs,64,0x409,72)
    struct.pack_into('<IIII',rs,72,0x1000+128,len(code),0,0)
    rs[88:98]=struct.pack('<H',4)+'CODE'.encode('utf-16le')
    rs[98:120]=struct.pack('<H',10)+'CIPHERCODE'.encode('utf-16le')
    rs[128:128+len(code)]=code
    exe=bytearray(512)
    exe[:2]=b'MZ'
    struct.pack_into('<I',exe,0x3c,128)
    exe[128:132]=b'PE\0\0'
    struct.pack_into('<HHIIIHH',exe,132,0x14c,1,0,0,0,224,0x2102)
    o=152
    struct.pack_into('<H',exe,o,0x10b)
    struct.pack_into('<IIIIII',exe,o+16,0,0,0x1000,0x400000,0x1000,0x200)
    struct.pack_into('<HHHHHH',exe,o+40,4,0,1,0,4,0)
    struct.pack_into('<IIIHHIIIIII',exe,o+56,0x2000,0x200,0,2,0,0x100000,0x1000,0x100000,0x1000,0,16)
    struct.pack_into('<II',exe,o+112,0x1000,len(rs))
    struct.pack_into('<8sIIIIIIHHI',exe,o+224,b'.rsrc',len(rs),0x1000,len(rs),0x200,0,0,0,0,0x40000040)
    return exe+rs


def gpk(key, entries):
    data=bytearray()
    index=bytearray()
    for name,body,method,prefix_len in entries:
        encoded=zlib.compress(body) if method else body
        prefix=encoded[:prefix_len]
        stored=encoded[prefix_len:]
        text=name.encode('utf-16le')
        index+=struct.pack('<H',len(text)//2)+text
        index+=struct.pack('<IHIIIIB',0,0,len(data),len(stored),0,len(body) if method else 0,len(prefix))
        index+=prefix
        data+=stored
    zipped=bytes(4)+zlib.compress(index+b'\0\0')
    masked=bytes(x^key[i%len(key)] for i,x in enumerate(zipped))
    return bytes(data)+masked+b'STKFile0PIDX'+struct.pack('<I',len(masked))+b'STKFile0PACKFILE'


def create(root):
    root.mkdir(parents=True,exist_ok=True)
    owners=read(root.parent/'封包第三十九批类型.json')
    profiles=read(root.parent/'ADS参考参数.json')
    voice=make_wav(1,22050)
    text='案内と音声の照合。'.encode('cp932')
    png=payload(picture())
    cases=[]

    def emit(tag, name, data, entries, variant, companion=None, nested=False):
        key='case'+str(len(cases)+1).zfill(3)
        selected=Path('构造输入')/key
        folder=selected/'archives' if nested else selected
        (root/folder).mkdir(parents=True,exist_ok=True)
        (root/folder/name).write_bytes(data)
        if companion is not None:
            (root/selected/'stack.exe').write_bytes(companion)
        rows=[]
        for item,raw,category,*image in entries:
            row=dict(name=item,sha256=digest(raw),category=category)
            if image:
                im,=image
                row.update(expectedPixels=digest(im.tobytes()).lower(),
                           expectedRefPixels=digest(im.tobytes('raw','BGRA')).lower(),
                           previewOwner=owners[tag])
            rows.append(row)
        source=(folder.relative_to('构造输入')/name).as_posix()
        cases.append(dict(id=key,tag=tag,owner=owners[tag],source=source,selected=selected.as_posix(),
                          variant=variant,sample='构造文件',rows=rows))
    for k in profiles:
        key=base64.b64decode(k['base64'])
        for version in (2,4,5):
            data=ads(version,key,[('voice/v001.wav',voice),('',png),('caption.txt',text)])
            emit('ADS','data.ads',data,[('voice/v001.wav',voice,'语音'),('data#00001',png,'其他图像'),
                 ('caption.txt',text,'脚本与配置')],f'版本 {version}，{k["title"]} 参数，跨块音频与无名条目')

    for variant in (1,2):
        img,im=npf_image(variant==1)
        entries=[('voice/v001.wav',voice),('名札.imgx',img),('caption.txt',text)]
        emit('NPF','game.npf',npf(variant,entries),[('voice/v001.wav',voice,'语音'),
             ('名札.imgx',img,'其他图像',im),('caption.txt',text,'脚本与配置')],
             f'目录、名称与有符号变换 {variant}，IMGX 字典与位宽')

    for wrapped in (0,1):
        key=bytes((i*23+63)&255 for i in range(16 if wrapped else 11))
        entries=[('voice/v001.wav',voice,0,5),('場面.png',png,1,4),('caption.txt',text,0,0)]
        data=gpk(key,entries)
        exe=pe_resource(b'\x01\0\0\0'+key if wrapped else key)
        emit('GPK/STACK','game.gpk',data,[('voice/v001.wav',voice,'语音'),('場面.png',png,'其他图像'),
             ('caption.txt',text,'脚本与配置')],f'CIPHERCODE 参数 {wrapped+1}，UTF-16 名表、前缀和 zlib',exe,bool(wrapped))

    dump(root/'构造样本期望.json',cases)
    bad=root/'反例'
    bad.mkdir(exist_ok=True)
    (bad/'game.gpk').write_bytes(data)
    (bad/'fake.npf').write_bytes(b'PACK'+struct.pack('<II',4,1)+bytes(48))
    (bad/'fake.ads').write_bytes(bytes(96))


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(root)
    else:
        out=Path(sys.argv[3])
        code=verify(root,out,sys.argv[4:],sys.argv[1]=='recheck')
        if code==0:
            run(*sys.argv[4:],'--scan',root/'反例','--report',out/'反例.json','--rules-only')
            trials=read(out/'反例.json')['readerTrials']
            assert not any(row.get('result')=='header-read' or row.get('reason')=='accepted' for row in trials),trials
        raise SystemExit(code)
