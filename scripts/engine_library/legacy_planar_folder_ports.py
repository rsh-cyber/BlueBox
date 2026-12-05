"""Independent test images for five planar and delta raster readers."""
from pathlib import Path
import hashlib
import struct
import sys
import zipfile

from PIL import Image

from fairytale_and_aqua_folder_ports import lzss
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


def packet_msb(bits):
    bits=bits.ljust(((len(bits)+7)//8)*8,'0')
    return bytes(int(bits[i:i+8],2) for i in range(0,len(bits),8))


def gwd_delta(prev,value):
    for delta in range(256):
        base=255-prev if prev>=128 else prev
        p=delta if delta>2*base else base+(delta+1)//2 if delta&1 else base-delta//2
        result=255-p if prev>=128 else p
        if result==value:return delta
    raise ValueError((prev,value))


def gwd_frame(w,h,planes,use_short_groups):
    code=[]
    for y in range(h):
        for plane in planes:
            row=plane[y*w:(y+1)*w]
            residual=[row[0]]+[gwd_delta(a,b) for a,b in zip(row,row[1:])]
            at=0
            while at<w:
                count=min(3+w%4,w-at) if use_short_groups else w-at
                line=residual[at:at+count]
                bits=max(2,max(line).bit_length()) if any(line) else 0
                net=count+1
                digits=net.bit_length()-1
                code+=f'{bits-1 if bits else 0:03b}'+'0'*(digits-1)+'1'+f'{net-(1<<digits):0{digits}b}'
                if bits:code.extend(f'{v:0{bits}b}' for v in line)
                at+=count
    data=packet_msb(''.join(code))
    return struct.pack('<I',8+len(data))+b'GWD'+struct.pack('>HHB',w,h,24 if len(planes)==3 else 8)+data


def grocer_image(stride,alternate):
    pal=[(i,(i*5)%16,15-i) for i in range(16)]
    catalog=bytes(v for r,g,b in pal for v in (g,r,b))
    head=bytearray(87)
    struct.pack_into('<I',head,0,1)
    head[16:23]=b'Actor98'
    head[33:81]=catalog
    struct.pack_into('<HH',head,83,stride,4)
    if alternate:
        a0=bytes([0x63])*stride
        row0=bytes((1,stride,0x63,3,stride,4,stride,5,stride))
    else:
        assert stride==4
        a0=bytes((240,240,3,0x36))
        row0=bytes((1,2,240,6,3,0x36,3,stride,4,stride,5,stride))
    blue=bytes((0xA0,0xC1,0xE2,0xF3))
    row1=b''.join(bytes((1,stride,v)) for v in blue)
    row2=bytes((2,stride))*4
    row3=row1
    channels=[[a0]*4,[bytes((v,))*stride for v in blue],[a0]*4,[bytes((v,))*stride for v in blue]]
    pixels=[]
    for line in channels:
        for x in range(stride*8):
            color=sum(((plane[x//8]>>(7-x%8))&1)<<id for id,plane in enumerate(line))
            pixels.append(tuple(v*17 for v in pal[color]))
    im=Image.new('RGB',(stride*8,4))
    im.putdata(pixels)
    return head+row0+row1+row2+row3,im


def gpc_frame(width,height,interleave,row_delta):
    palette=[(i,15-i,(i*7)%16) for i in range(16)]
    colors=b''.join(struct.pack('<H',g<<8|r<<4|b) for r,g,b in palette)
    atlas=[[(x+2*y)%16 if y%3 else (x//4+3*y)%16 for x in range(width)] for y in range(height)]
    order=[i for group in range(interleave) for i in range(group,height,interleave)]
    stride=(width+7)//8
    source=[]
    last=None
    for y in order:
        expanded=[]
        for plane in range(4):
            for x in range(stride):
                expanded.append(sum(((atlas[y][i]>>plane)&1)<<(7-i%8)
                                    for i in range(x*8,min((x+1)*8,width))))
        delta=[a^b for a,b in zip(expanded,last)] if last is not None else expanded.copy()
        last=expanded
        if row_delta:
            prev=0
            for offset in range(row_delta):
                for i in range(offset,len(delta),row_delta):
                    next=delta[i]
                    delta[i]^=prev
                    prev=next
        source+=bytes((row_delta,))+bytes(delta)
    chunks=[]
    for offset in range(0,len(source),8):
        part=source[offset:offset+8]
        ctl=sum(128>>i for i,v in enumerate(part) if v)
        chunks.append(bytes((ctl,))+bytes(v for v in part if v) if ctl else b'')
    packed=bytearray()
    for offset in range(0,len(chunks),8):
        block=chunks[offset:offset+8]
        packed.append(sum(128>>i for i,row in enumerate(block) if row))
        packed+=b''.join(block)
    pal=struct.pack('<HH',16,2)+colors
    header=b'PC98)GPCFILE   \0'+struct.pack('<H2xII4x',interleave,32,32+len(pal))
    info=struct.pack('<HH6xhh2x',width,height,-9,13)
    image=Image.new('RGB',(width,height))
    image.putdata([tuple(v*17 for v in palette[index]) for row in atlas for index in row])
    return header+pal+info+packed,image


def kgf_group(data,previous):
    flags=bytearray((len(data)+7)//8)
    symbols=bytearray()
    for i,value in enumerate(data):
        delta=value^previous
        previous=value
        if delta==0:flags[i//8]|=1<<(i%8)
        else:symbols.append(delta)
    return flags,symbols,previous


def kgf_wire(raw,mode):
    if mode<2:return raw
    if mode==2:
        flags=bytearray()
        data=bytearray()
        tokens=0
        at=0
        while at<len(raw):
            value=raw[at]
            end=at+1
            while end<min(at+258,len(raw)) and raw[end]==value:end+=1
            if tokens%8==0:flags.append(0)
            count=end-at
            if count>=3:
                flags[-1]|=1<<(tokens%8)
                data.extend((value,count-3))
                at=end
            else:
                data.append(value)
                at+=1
            tokens+=1
        return struct.pack('<III',tokens,len(flags),len(data))+flags+data
    unit=512 if mode==5 else 256
    body=bytearray()
    p=q=0
    for i in range(0,len(raw),unit):
        part=raw[i:i+unit].ljust(unit,b'\0')
        flags,values,p=kgf_group(part,p)
        sub,meta,q=kgf_group(flags,q)
        body+=sub+meta+values
    return bytes(8)+struct.pack('<I',len(body))+body


def create(root):
    root.mkdir(exist_ok=True,parents=True)
    owners=read(root.parent/'图像第三十五批类型.json')
    cases=[]

    def emit(tag,ext,data,im,scope,offset=None):
        key=f'case{len(cases)+1:03d}'
        parent=Path('文件夹')/key
        (root/parent).mkdir(exist_ok=True,parents=True)
        source=parent/('native'+ext)
        (root/source).write_bytes(data)
        proof=Path('凭据')/(key+'.png')
        (root/proof.parent).mkdir(exist_ok=True)
        im=im.convert('RGBA')
        im.save(root/proof)
        case=dict(id=key,tag=tag,owner=owners[tag],source=source.as_posix(),selected=parent.as_posix(),
                  canonical=proof.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',
                  sample='构造文件',entries=1,variant=scope,sourceSha256=hashlib.sha256(data).hexdigest(),
                  expectedPixels=hashlib.sha256(im.tobytes()).hexdigest(),width=im.width,height=im.height)
        if offset is not None:case['expectedOffset']=offset
        cases.append(case)

    w,h=19,13
    image=Image.new('RGBA',(w,h))
    image.putdata([(y*31%256,(x//5)*67%256,(x*3+y*5)%256,7+(x+y*9)%249) for y in range(h) for x in range(w)])
    for alpha in (0,1):
        bgrx=image.copy()
        if not alpha:bgrx.putalpha(0)
        packed=lzss(bgrx.tobytes('raw','BGRA'))
        header=b'_BMD'+struct.pack('<4I',len(packed),w,h,alpha)
        emit('BMD','.bmd',header+packed,image if alpha else image.convert('RGB'),'LZSS 和'+('透明通道' if alpha else '不透明像素'))

    for stride in (4,80):
        raw,pic=grocer_image(stride,stride==80)
        emit('PIC/GROCER','.pic',raw,pic,'Actor98 四平面、游程、两行历史和同一行跨平面引用')

    px=image.convert('RGB')
    red,green,blue=(p.tobytes() for p in px.split())
    alpha=bytes(255-v for v in image.getchannel('A').tobytes())
    gray=bytes([0]*w+[i%8 for i in range(w*(h-1))])
    emit('GWD','.gwd',gwd_frame(w,h,[gray],True),Image.frombytes('L',(w,h),gray),'单色、多组字长、零差分')
    emit('GWD','.gwd',gwd_frame(w,h,[blue,green,red],False)+b'\0',px,'真彩三通道及不透明标志')
    emit('GWD','.gwd',gwd_frame(w,h,[blue,green,red],True)+b'\x01'+gwd_frame(w,h,[alpha],False),image,
         '真彩与单独灰度附块，逐像素反相透明度')
    for width,interleave,mode in ((16,1,0),(19,2,3),(24,3,2)):
        data,im=gpc_frame(width,7,interleave,mode)
        emit('GPC/PC98','.gpc',data,im,'四位调色、双标志、纵向差分与交错行',[-9,13])

    for mode in range(6):
        depth=24 if mode%2==0 else 32
        canonical=image.convert('RGB') if depth==24 else image
        source=canonical.tobytes('raw','BGR' if depth==24 else 'BGRA')
        channels=depth//8
        if mode not in (0,3):
            planes=[source[c::channels] for c in range(channels)]
            if mode==5:
                planes=[p[:w]+bytes(a^b for a,b in zip(p[w:],p[:-w])) for p in planes]
            source=b''.join(planes)
        raw=b'KGF\0'+struct.pack('<6I',w,h,depth,mode,0,0)+kgf_wire(source,mode)
        emit('KGF','.kgf',raw,canonical,f'模式 {mode}，{depth} 位数据与多段逐像素比对')

    nested=root/'混合封包'
    nested.mkdir(exist_ok=True)
    with zipfile.ZipFile(nested/'images.zip','w',zipfile.ZIP_DEFLATED) as z:
        for file in cases:
            path=root/file['source']
            z.write(path,file['id']+'/'+path.name)
    invalid=root/'反例'
    invalid.mkdir(exist_ok=True)
    (invalid/'truncated.kgf').write_bytes(b'KGF\0'+struct.pack('<9I',64,21,32,5,0,0,0,0,99)+b'\x01\x02')
    (invalid/'overlong.bmd').write_bytes(b'_BMD'+struct.pack('<4I',59,12,12,0)+b'\xff')
    dump(root/'图片样本.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root)
    else:verify(root,Path(sys.argv[3]),sys.argv[4:])
