"""Write independent predicted-row and palette image fixtures."""
from pathlib import Path
import hashlib
import struct
import sys
import zipfile
import zlib

from PIL import Image

from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


def picture(w,h,alpha=False):
    im=Image.new('RGBA' if alpha else 'RGB',(w,h))
    im.putdata([((x*39+y*11)%251,(x*18+y*21)%253,(x*9+y*17)%249)+
                ((21+(x*8+y*13)%211,) if alpha else ())
                for y in range(h) for x in range(w)])
    return im


def crx_head(w,h,version,flags,colors,layout):
    return b'CRXG'+struct.pack('<hh6H',-10,23,w,h,version,flags,colors,layout)


def crx_image(mode,version):
    im=picture(17,5,True)
    bands=[(12,41,173,201),(25,77,114,233),(97,15,69,61),(59,220,113,99)]
    im.paste(bands[0],(0,4,8,5))
    im.paste(bands[1],(8,4,9,5))
    im.paste(bands[2],(9,4,16,5))
    im.paste(bands[3],(16,4,17,5))
    flat=bytes(v for r,g,b,a in zip(*(channel.tobytes() for channel in im.split())) for v in ((b,g,r,a) if mode==1 else (a if mode==2 else 255-a,b,g,r)))
    pitch=4*im.width
    lines=[flat[i:i+pitch] for i in range(0,len(flat),pitch)]
    delta=bytearray()
    for y,row in enumerate(lines):
        delta.append(y)
        if y==4:
            for c in range(4):
                a,b,d,e=[row[4*i+c] for i in (0,8,9,16)]
                if a==b or b==d or d==e:
                    raise ValueError((c,a,b,d,e))
                delta.extend((a,a,7,b,d,d,6,e))
            continue
        for i,p in enumerate(row):
            ref=0
            if y==0 and i>=4:ref=row[i-4]
            if y==1:ref=lines[y-1][i]
            if y==2 and i>=4:ref=lines[y-1][i-4]
            if y==3 and i+4<len(row):ref=lines[y-1][i+4]
            delta.append((p-ref)&255)
    compressed=zlib.compress(delta)
    prefix=struct.pack('<I',2)+bytes(32) if version==3 else b''
    flags=16 if version==3 else 0
    if flags:prefix+=struct.pack('<I',len(compressed))
    return crx_head(im.width,im.height,version,flags,1,mode)+prefix+compressed,im


def crx_indexed(flag):
    colors=0x102 if flag else 4
    rgb=[(200,16,17),(255,0,255),(47,209,58),(1,16,18)]
    palette=rgb+[tuple((v*m)%256 for m in (7,8,9)) for v in range(252)] if flag else rgb
    im=Image.new('RGB',(29,3))
    indices=bytes((x+2*y)%len(palette) for y in range(im.height) for x in range(im.width))
    normalized=[(255,255,255) if item==(255,0,255) else item for item in palette]
    im.putdata([normalized[i] for i in indices])
    raw=bytes(v for color in palette for v in color+((137,) if flag else ()))
    data=crx_head(im.width,im.height,2,0,colors,0)+raw+zlib.compress(indices)
    return data,im


def crx_window():
    im=Image.new('RGB',(12,4),(54,154,231))
    controls=[(1,b'\xe7'),(1,b'\x9a'),(1,b'\x36'),(0,b'\x83'),(0,b'\xa0\x03'),
              (0,b'\xcc\x03'),(0,b'\x09\x03\0'),(0,b'\x7f\x72\0\x03\0')]
    flags=sum(literal<<i for i,(literal,_) in enumerate(controls))
    encoded=bytes([flags])+b''.join(value for _,value in controls)
    return crx_head(im.width,im.height,1,0,0,0)+encoded,im


class SgfPlanes:
    def __init__(self):
        self.data=bytearray()
        self.positions={}

    def add(self,name,bits,value):
        at,present=self.positions.get(name,(0,32))
        if present==32:
            at,present=len(self.data),0
            self.data.extend(bytes(4))
        word=struct.unpack_from('<I',self.data,at)[0]
        struct.pack_into('<I',self.data,at,word|value<<present)
        self.positions[name]=(at,present+bits)


def sgf_plane(lines,channels,block):
    out=bytearray()
    for start in range(0,len(lines),block):
        prefix=bytes([14,27,49][:channels])
        prev=list(prefix)
        stream=SgfPlanes()
        for row in lines[start:start+block]:
            for i,value in enumerate(row):
                c=i%channels
                d=value-prev[c]
                stream.add('same',1,int(d==0))
                if d:
                    stream.add('small',1,int(abs(d)<=16))
                    if abs(d)<=16:
                        stream.add('negative',1,int(d<0))
                        stream.add('delta',4,abs(d)-1)
                    else:stream.add('absolute',8,value)
                prev[c]=value
            prev=list(row[:channels])
        out.extend(struct.pack('<I',len(stream.data)+8)+prefix.ljust(4,b'\0')+stream.data)
    return bytes(out)


def sgf_image(with_alpha):
    w,h=23,11
    im=Image.new('RGBA' if with_alpha else 'RGB',(w,h))
    im.putdata([((x//4)*15+y*3,(x//2)*7+y*2,((w-x)//3)*11+y)+
                ((20+((x//4+y)%9)*13,) if with_alpha else ()) for y in range(h) for x in range(w)])
    raw=im.convert('RGB').tobytes('raw','BGR')
    color=sgf_plane([raw[i:i+3*w] for i in range(0,len(raw),3*w)],3,4)
    alpha=b''
    if with_alpha:
        plane=im.getchannel('A').tobytes()
        rows=[plane[i:i+w] for i in range(0,len(plane),w)]
        alpha=b'A '+bytes(6)+struct.pack('<H',3)+bytes(6)+struct.pack('<I',20)+sgf_plane(rows[::-1],1,3)
    head=struct.pack('<2sHHHIH2x4I',b'SG',100,w,h,int(with_alpha),4,len(color),32,len(alpha),32+len(color))
    return head+color+alpha,im


def bsg_plane(raw,codec):
    if codec==1:
        data=bytearray()
        start=0
        while start<len(raw):
            size=min(8,len(raw)-start)
            chunk=raw[start:start+size]
            if chunk==chunk[:1]*size and size>1:data.extend(bytes((257-size,chunk[0])))
            else:data.extend(bytes((size-1,))+chunk)
            start+=size
        return struct.pack('<I',len(data))+data
    assert codec==2
    e=251
    residual=bytes([raw[0]])+bytes((b-a)&255 for a,b in zip(raw,raw[1:]))
    data=bytearray()
    at=0
    while at<len(residual):
        v=residual[at]
        n=at
        if at and v==residual[at-1]:
            while n<len(residual) and residual[n]==v and n-at<255:n+=1
        if n-at>=3:
            data.extend((e,1,n-at))
            at=n
        else:
            data.append(v)
            if v==e:data.append(e)
            at+=1
    return bytes([e])+struct.pack('<I',len(data)+5)+data


def bsg_image(color,codec,wrapped):
    w,h=16,6
    palette=[]
    if color==2:
        palette=[((i*13)%256,(i*5)%256,(i*3)%256) for i in range(256)]
        values=bytes((x if y==0 else 8+(x//8)*2+y) for y in range(h-1,-1,-1) for x in range(w))
        im=Image.frombytes('P',(w,h),values).transpose(Image.Transpose.FLIP_TOP_BOTTOM)
        im.putpalette([v for color in palette for v in color])
        channels=1
    else:
        im=Image.new('RGBA' if color==0 else 'RGB',(w,h))
        im.putdata([((17+4*x+2*y)%253,(175-5*x+y)%247,(6+(x//8)*71+y)%251)+
                    ((23+(x//8)*89+y*13,) if color==0 else ())
                    for y in range(h) for x in range(w)])
        values=im.transpose(Image.Transpose.FLIP_TOP_BOTTOM).tobytes('raw','BGRA' if color==0 else 'BGR')
        channels=4 if color==0 else 3
    colors=bytes(v for r,g,b in palette for v in (b,g,r,0))
    data=values if codec==0 else b''.join(bsg_plane(values[i::channels],codec) for i in range(channels))
    head=bytearray(96)
    head[:13]=b'BSS-Graphics\0'
    struct.pack_into('<IHH',head,18,w*h*(1 if color==2 else 4),w,h)
    struct.pack_into('<hh',head,32,-24,8)
    struct.pack_into('<BBIII',head,48,color,codec,len(head)+len(colors),len(data),len(head))
    wrapper=b'BSS-Composition\0'.ljust(32,b'\0') if wrapped else b''
    return wrapper+head+colors+data,im


def msb(bits,pad=8):
    bits=bits.ljust((len(bits)+pad-1)//pad*pad,'0')
    return int(bits,2).to_bytes(len(bits)//8,'big')


def gh_image(mode):
    w,h=11,5
    palette=[(13,113,238),(26,88,49),(34,172,97),(238,14,83),(33,181,3),(77,99,12),(14,67,141),(98,15,23)]
    p0='000'
    p1='001'
    p2='010'
    p3='011'
    p4='100'
    codes=p0+p1
    markers=[(0,1)]
    if mode==0:
        # Three horizontal chunks, with both short and long position codes.
        codes+='101'+'100011'+p2+'101'+'011'+p3+'101'+p0+p4
        markers.extend(((8,2),(12,3)))
        chunks=3
    else:
        codes+='010'
        markers.append((w,1))
        if mode==2:
            codes+='110'
            markers.append((w*2,1))
        codes+='101'+p2+p2+'101'+p1+p3
        markers.append((3,2))
        chunks=2
    by_position=dict(markers)
    cur=0
    pixels=[]
    for n in range(w*h):
        cur=by_position.get(n,cur)
        pixels.append(palette[cur])
    im=Image.new('RGB',(w,h));im.putdata(pixels)
    raw=msb(codes,32)
    data=b''.join(raw[i:i+4][::-1] for i in range(0,len(raw),4))
    head=bytearray(40);head[:4]=b'GHP2'
    struct.pack_into('<3H',head,12,w,h,len(palette))
    struct.pack_into('<3I',head,20,40,chunks,40+3*len(palette))
    return head+bytes(v for item in palette for v in item)+data,im


def gd_skip(value):
    if value<=1:return f'{value:02b}'
    if value<=5:return '10'+f'{value-2:02b}'
    n=(value+2).bit_length()-1
    return '11'+'1'*(n-3)+'0'+f'{value+2-(1<<n):0{n}b}'


def gd_image(flavor,version,mode):
    w,h=(640,480) if version==2 else (800,600)
    rate=w*h
    rgb=[(23,71,145),(99,213,17),(11,16,25),(187,29,202)]
    if mode=='b':
        im=picture(w,h)
        data=im.transpose(Image.Transpose.FLIP_TOP_BOTTOM).tobytes('raw','BGR')
    elif mode=='l':
        value=rgb[0]
        im=Image.new('RGB',(w,h),value)
        literal=''.join('1'+f'{component:08b}' for component in value[::-1])
        amount=rate*3-3
        pos=4
        codes=[literal]
        while amount:
            count=min(18,amount)
            assert count>=3
            fetch=(pos-3)&0xffff
            codes.append('0'+f'{fetch:016b}'+f'{count-3:04b}')
            amount-=count
            pos+=count
        data=msb(''.join(codes))
    else:
        table=[(4,rgb[0],[-2,-1,0,1,2]),(19,rgb[1],[]),(20,rgb[2],[]),(rate-1,rgb[3],[])]
        marks={}
        codes=[]
        previous=-1
        for position,color,steps in table:
            codes.extend([gd_skip(position-previous-1),''.join(f'{x:08b}' for x in color[::-1]),str(int(bool(steps)))])
            marks[position]=color
            target=position
            if steps:
                for step in steps:
                    target+=w+step
                    marks[target]=color
                    codes.append({-2:'0010',-1:'01',0:'10',1:'11',2:'0011'}[step])
                codes.append('000')
            previous=position
        data=msb(''.join(codes))
        shown=[]
        color=(0,0,0)
        for n in range(rate):
            color=marks.get(n,color)
            shown.append(color)
        im=Image.new('RGB',(w,h));im.putdata(shown)
        im=im.transpose(Image.Transpose.FLIP_TOP_BOTTOM)
    prefix=b''
    if flavor=='C4':
        prefix=b'GD'+str(version).encode()+b'\x1a'+bytes(3*(w//10)*(h//10-1))
    return prefix+mode.encode()+b'\x1a'+data,im


def create(root):
    root.mkdir(exist_ok=True,parents=True)
    owners=read(root.parent/'图像第三十六批类型.json')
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
    emit('CRX','.crx',*crx_window(),'第一版字典和五种距离编码',[-10,23])
    for mode,version in ((0,2),(1,2),(2,3)):
        emit('CRX','.crx',*crx_image(mode,version),f'{version} 版五种行过滤及 {mode} 型透明度',[-10,23])
    for flag in (False,True):
        emit('CRX','.crx',*crx_indexed(flag),'调色表、索引像素和对齐行',[-10,23])
    for alpha in (False,True):
        emit('SGF','.sgf',*sgf_image(alpha),'块内重复、差分、绝对值，带透明度' if alpha else '多块 RGB 差分')
    for mode in range(3):
        emit('GH','.gh',*gh_image(mode),f'GHP2 稀疏调色及定位模式 {mode}')
    for color,codec,wrapped in ((0,0,False),(1,0,True),(2,0,False),(0,1,False),(1,2,True),(2,2,False)):
        emit('BSG','.bsg',*bsg_image(color,codec,wrapped),f'通道类型 {color}、压缩模式 {codec} 与合成头 {wrapped}',[-24,8])
    for flavor,version,mode in (('C4',2,'b'),('C4',3,'l'),('C4',3,'p'),('XEX',2,'l'),('XEX',2,'p')):
        emit('GD/'+flavor,'.gd',*gd_image(flavor,version,mode),f'尺寸版 {version}，方法 {mode} 和底起图像')
    mixed=root/'混合封包'
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/'images.zip','w',zipfile.ZIP_DEFLATED) as z:
        for item in cases:
            src=root/item['source']
            z.write(src,item['id']+'/'+src.name)
    invalid=root/'反例'
    invalid.mkdir(exist_ok=True)
    (invalid/'bad.crx').write_bytes(crx_head(2,0,1,0,0,0)+b'\x00\x01\x02')
    (invalid/'bad.sgf').write_bytes(b'SG\x64\0'+bytes(28))
    (invalid/'bad.gh').write_bytes(b'GHP2'+bytes(39))
    dump(root/'图片样本.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root)
    else:verify(root,Path(sys.argv[3]),sys.argv[4:])
