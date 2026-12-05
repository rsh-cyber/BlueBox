"""Independent material for the TopCat SPD image branches."""
from pathlib import Path
from io import BytesIO
import hashlib
import struct
import sys
import zipfile

from PIL import Image

from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


OWNER='ArcFormats|GameRes.Formats.TopCat.SpdFormat'


def u32(*ints):
    return struct.pack('<'+'I'*len(ints),*ints)


def spd_literal(data):
    wire=bytearray()
    for at in range(0,len(data),8):
        part=data[at:at+8]
        wire.append((1<<len(part))-1)
        wire.extend(part)
    return bytes(wire)


def encode_ops(parts):
    wire=bytearray()
    for at in range(0,len(parts),8):
        group=parts[at:at+8]
        wire.append(sum(int(lit)<<i for i,(lit,_) in enumerate(group)))
        wire.extend(b''.join(value for _,value in group))
    return wire


def spd_repeated(pixel, count):
    data=[(True,bytes([x])) for x in pixel]
    left=len(pixel)*(count-1)
    while left>=3:
        n=min(18,left)
        data.append((False,struct.pack('<H',len(pixel)<<4 | n-3)))
        left-=n
    if left:
        data.extend((True,bytes([x])) for x in pixel[:left])
    return encode_ops(data)


def rgb_pattern(count):
    return [(21+i*9%213,29+i*7%191,17+i*5%227) for i in range(count)]


def picture(w,h,colors):
    im=Image.new('RGBA',(w,h))
    im.putdata(colors)
    return im


def head(stamp,w,h,depth,method,size):
    return stamp+u32((depth<<16)+method+((size<<4)&65535),
                     w+((size<<2)&0x137f),h+((size>>2)&0xf731),size)


def color_run(stamp,mode,alpha):
    w,h=13,7
    color=(19,161,222,147 if alpha else 255)
    wire=bytes(reversed(color[:3]))+(bytes([color[3]]) if alpha else b'')
    size=len(wire)*w*h
    return head(stamp,w,h,32 if alpha else 24,mode,size)+spd_repeated(wire,w*h),picture(w,h,[color]*(w*h))


def opaques(stamp,mode):
    counts=[5,13,2,15]
    visible=sum(counts[1::2])
    colors=rgb_pattern(visible)
    commands=u32(*counts)
    if stamp==b'SPD7':
        table=u32(0,8+len(commands))+commands
    else:
        table=u32(12+len(commands),0,0)+commands
    encoded=table+bytes(b for p in colors for b in p[::-1])
    color=iter(colors)
    pixels=[(0,0,0,0) if j%2==0 else (*next(color),255) for j,n in enumerate(counts) for _ in range(n)]
    return head(stamp,7,5,32,mode,len(encoded))+spd_literal(encoded),picture(7,5,pixels)


def transparency(stamp,mode):
    w,h=8,4
    alpha=[0]*3+[255]*9+[65,105,140,200,210,221,254]+[0]*2+[255]*11
    if stamp==b'SPDC':
        commands=struct.pack('<HHH',3,0x4009,0x8007)+bytes(alpha[12:19])+struct.pack('<HH',2,0x400b)
    else:
        commands=bytes((0,2,1,8,*[256-a for a in alpha[12:19]],0,1,1,10))
    lead=4 if stamp==b'SPD7' else 8
    table=u32(lead+len(commands))+bytes(lead-4)+commands
    source=rgb_pattern(sum(a>0 for a in alpha))
    encoded=table+bytes(b for p in source for b in p[::-1])
    color=iter(source)
    pixels=[(*next(color),a) if a else (0,0,0,0) for a in alpha]
    return head(stamp,w,h,32,mode,len(encoded))+spd_literal(encoded),picture(w,h,pixels)


def spdc_predict():
    w,h=8,5
    s=rgb_pattern(w*h)
    stream=[]
    def emit(n,b):
        stream.append(f'{n:0{b}b}')
    for n in s[0][::-1]:
        emit(n,8)
    pixels=[s[0]]
    for i in range(1,w*h):
        x,y=i%w,i//w
        if i%5==3:
            emit(7,3)
            for n in s[i]:emit(n,8)
            pixels.append(s[i])
        elif y>0 and x>0 and x<w-1 and (x+y)%4==0:
            emit(24 if y%2 else 26,5)
            pixels.append(pixels[i-w-(1 if y%2 else -1)])
        elif y>0 and (x+y)%3==0:
            emit(4,3)
            pixels.append(pixels[i-w])
        elif (x+y)%2==0:
            emit(1,2)
            stream += ['100','110','01']
            r,g,b=pixels[-1]
            pixels.append(((r+2)&255,(g+1)&255,(b+2)&255))
        else:
            emit(0,2)
            pixels.append(pixels[-1])
    wire=''.join(stream)+'00000000'
    wire+='0'*(-len(wire)%8)
    return head(b'SPDC',w,h,24,257,w*h*3)+bytes(int(wire[i:i+8],2) for i in range(0,len(wire),8)),picture(w,h,[(*p,255) for p in pixels])


def as_jpeg():
    source=BytesIO()
    Image.new('RGB',(19,11),(132,51,191)).save(source,'JPEG',quality=99,subsampling=0)
    original=source.getvalue()
    encrypted=bytearray(original)
    for i in range(0,60,4):
        struct.pack_into('<I',encrypted,i,(struct.unpack_from('<I',original,i)[0]-0xa8961ef1)&0xffffffff)
    return head(b'SPD8',19,11,24,259,19*11*3)+bytes(4)+encrypted,Image.open(BytesIO(original)).convert('RGBA'),original


def create(root):
    root.mkdir(exist_ok=True,parents=True)
    cases=[]
    def add(data,im,variant,jpg=None):
        key=f'case{len(cases)+1:03d}'
        folder=Path('文件夹')/key
        source=folder/'tile.spd'
        canonical=Path('凭据')/(key+('.jpg' if jpg else '.png'))
        (root/folder).mkdir(exist_ok=True,parents=True)
        (root/canonical.parent).mkdir(exist_ok=True,parents=True)
        (root/source).write_bytes(data)
        if jpg:
            (root/canonical).write_bytes(jpg)
        else:
            im.save(root/canonical)
        cases.append(dict(id=key,tag='SPD',owner=OWNER,source=source.as_posix(),selected=folder.as_posix(),
            canonical=canonical.as_posix(),canonicalOwner='GameRes|GameRes.JpegFormat' if jpg else 'GameRes|GameRes.PngFormat',
            sample='构造文件',entries=1,variant=variant,width=im.width,height=im.height,expectedCategory='其他图像',
            expectedPixels=hashlib.sha256(im.tobytes()).hexdigest(),sourceSha256=hashlib.sha256(data).hexdigest()))

    for stamp,alpha in ((b'SPD8',False),(b'SPDC',True)):
        add(*color_run(stamp,1,alpha),'LZ 重叠回引、24 位/32 位')
    for stamp,mode in ((b'SPD7',0),(b'SPDC',256)):
        add(*opaques(stamp,mode),'跳过透明段及不透明游程')
    for stamp,mode in ((b'SPD7',2),(b'SPD8',258),(b'SPDC',258)):
        add(*transparency(stamp,mode),'三种透明度控制布局')
    add(*spdc_predict(),'SPDC 的原样、水平、上下行与色差')
    coded,im,jpeg=as_jpeg()
    add(coded,im,'JPEG 头部恢复',jpeg)

    mixed=root/'混合封包'
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/'pictures.zip','w',zipfile.ZIP_DEFLATED) as writer:
        for case in cases:
            file=root/case['source']
            writer.write(file,case['id']+'/'+file.name)
    bad=root/'反例'
    bad.mkdir(exist_ok=True)
    data=color_run(b'SPDC',1,True)[0]
    (bad/'broken.spd').write_bytes(data[:23])
    dump(root/'图片样本.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(root)
    else:
        verify(root,Path(sys.argv[3]),sys.argv[4:])
