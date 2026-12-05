"""Verify standalone and packaged rasters against original readers and independent pixels."""
from pathlib import Path
import hashlib
import struct
import sys
import zipfile
import zlib

from PIL import Image

from fairytale_and_aqua_folder_ports import lzss
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


def palette_set():
    rgb=[(i*13%256,i*17%256,i*37%256) for i in range(256)]
    return rgb,bytes(value for r,g,b in rgb for value in (b,g,r,0))


def rows_backwards(data,pitch):
    return b''.join(data[i:i+pitch] for i in range(len(data)-pitch,-1,-pitch))


def aquarium_pack(data):
    stream=bytearray()
    at=0
    while at<len(data):
        run=0
        if at and data[at-1]==data[at]:
            while run<255 and at+run<len(data) and data[at+run]==data[at-1]:run+=1
        if run>=4:
            stream+=bytes((0,run,1,0))
            at+=run
        else:
            value=data[at]
            stream.extend((0,0) if value==0 else (value,))
            at+=1
    return struct.pack('<II',len(stream),len(data))+stream


def mask_ags(data,key):
    result=bytearray()
    for offset in range(0,len(data),4):
        block=offset//4
        value=(key+block//31)&0xffffffff
        shift=block%31
        mask=((value<<shift)|(value>>(32-shift)))&0xffffffff
        result+=bytes(a^b for a,b in zip(data[offset:offset+4],struct.pack('<I',mask)))
    return result


def marker_rle(data,marker):
    at=0
    result=bytearray()
    while at<len(data):
        value=data[at]
        end=at+1
        while end<min(len(data),at+255) and value==data[end]:end+=1
        if value==marker or end-at>=3:result+=bytes((marker,end-at,value))
        else:result+=data[at:end]
        at=end
    return result


def create(root):
    root.mkdir(exist_ok=True,parents=True)
    owners=read(root.parent/'图像第三十二批类型.json')
    cases=[]
    colors,palette=palette_set()
    rgba=Image.new('RGBA',(9,5))
    rgba.putdata([(255-y*39,x*19%256,76+y*21,(x*29+y*13)%245+10) for y in range(5) for x in range(9)])
    rgb=rgba.convert('RGB')
    gray=Image.new('L',rgba.size)
    gray.putdata([(57,221,9)[(i//6)%3] for i in range(45)])

    def emit(tag,ext,data,picture,scope,category=None):
        key=f'case{len(cases)+1:03d}'
        source=Path('文件夹')/key/('raster'+ext)
        (root/source.parent).mkdir(exist_ok=True,parents=True)
        (root/source).write_bytes(data)
        canonical=Path('凭据')/(key+'.png')
        (root/canonical.parent).mkdir(exist_ok=True)
        picture=picture.convert('RGBA')
        picture.save(root/canonical)
        case=dict(id=key,tag=tag,owner=owners[tag],source=source.as_posix(),selected=source.parent.as_posix(),
                  canonical=canonical.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',sample='构造文件',
                  width=picture.width,height=picture.height,expectedPixels=hashlib.sha256(picture.tobytes()).hexdigest(),
                  sourceSha256=hashlib.sha256(data).hexdigest(),variant=scope,entries=1)
        if category:case['expectedCategory']=category
        cases.append(case)

    w,h=rgb.size
    stride=w*3
    raw=rows_backwards(rgb.tobytes('raw','BGR'),stride)
    delta=bytearray(raw)
    for i in range(3,len(raw)):
        delta[i]=(raw[i]-raw[i-(stride if i>=stride else 3)])&255
    packed=lzss(delta)
    for with_alpha in (False,True):
        x,y,full_w,full_h=(2,3,14,11) if with_alpha else (-3,5,14,11)
        header=struct.pack('<9i',x,y,x+w,y+h,0,0,full_w,full_h,len(packed) if with_alpha else 0)
        plane=bytes((37*i+15)%256 for i in range(full_w*full_h))
        picture=rgb.convert('RGBA')
        if with_alpha:
            mask=Image.frombytes('L',(full_w,full_h),plane).crop((x,y,x+w,y+h))
            picture.putalpha(mask)
        emit('MAG','.mag',header+packed+(lzss(rows_backwards(plane,full_w)) if with_alpha else b''),picture,
             '色彩差分、LZSS'+('、画布裁剪独立透明度' if with_alpha else '、相对坐标'))

    for mode in range(6):
        header=b'MCG'+bytes((mode,))+bytes(4)+struct.pack('>2h2H',-7,15,w,h)
        bgra=rows_backwards(rgba.tobytes('raw','BGRA'),w*4)
        marker=221
        if mode in (4,5):
            raw_gray=rows_backwards(gray.tobytes(),w)
            wire=raw_gray if mode==4 else bytes((marker,))+marker_rle(raw_gray,marker)
            picture=gray
        elif mode==1:
            wire=bgra
            picture=rgb
        elif mode==0:
            wire=b''.join(bgra[c::4] for c in range(3))
            picture=rgb
        else:
            channels=4 if mode==3 else 3
            wire=bytes((marker,))+b''.join(marker_rle(bgra[c::4],marker) for c in range(channels))
            picture=rgba if mode==3 else rgb
        emit('MCG/MEBIUS','.msk' if mode>=4 else '.mcg',header+wire,picture,
             f'模式 {mode}，通道、行方向及有符号坐标','蒙版' if mode>=4 else None)

    for magic,depth,header_size in ((0x20575a52,24,40),(0x20574242,32,40),(0x20574346,24,48),(0x1938af82,32,56)):
        header=bytearray(header_size)
        struct.pack_into('<IIIHH',header,0,header_size,w,h,1,depth)
        picture=rgb if depth==24 else rgba
        raw=rows_backwards(picture.tobytes('raw','BGR' if depth==24 else 'BGRA'),w*depth//8)
        body=b'GSS\0'+struct.pack('<I',len(header)+len(raw))+zlib.compress(header+raw,0)
        body+=bytes(-len(body)%4)
        emit('GSS','.gss',mask_ags(body,magic^0x00535347),picture,
             f'滚动字掩码 0x{magic:08X}、zlib、BGR{depth}')

    for mode in (2,3,0x8002,0x8003):
        nibble=(mode&0x7fff)==2
        width,height=8,5
        count=16 if nibble else 256
        if nibble:
            raw=bytes((0x24,0x24,0x24,0x35,0x98,0xab,0xcd,0xef))*3
            indices=bytes(a for b in raw for a in (b>>4,b&15))
        else:
            raw=bytes((4,4,4,16,215,84,11,15))*6
            indices=raw
        if mode&0x8000:
            if nibble:
                packed=b''.join(bytes((0x82,0x24,4))+raw[i+3:i+8] for i in range(0,len(raw),8))
            else:
                packed=b''.join(bytes((0x82,4,4))+raw[i+3:i+8] for i in range(0,len(raw),8))
        else:packed=raw
        picture=Image.new('RGB',(width,height))
        picture.putdata([colors[i] for i in indices[:width*height]])
        wire=struct.pack('<4H',mode,width,height,count)+palette[:4*count]+packed
        emit('CII','.cii',wire,picture,'索引'+(' 4 位' if nibble else ' 8 位')+('、RLE' if mode&0x8000 else '、原样')+'；奇数行填充')

    for width,height in ((10,4),(8,5)):
        picture=Image.new('RGB',(width,height))
        pixels=bytearray(struct.pack('<3H',5,width,height))
        for y in range(0,height-1,2):
            for x in range(0,width-1,2):
                u,v=3+22*x-60,11*y-24
                luma=(84+x*4,141+y*7,207-x*5,33+y*5)
                pixels+=struct.pack('<bb4B',u,v,*luma)
                dr=(18651*u+10638*v)>>14
                dg=(-5312*u-11083*v)>>14
                db=(29145*v-21601*u)>>14
                for cell,l in enumerate(luma):
                    picture.putpixel((x+(cell&1),y+(cell>>1)),tuple(max(0,min(255,t)) for t in (l+dr,l+dg,l+db)))
        emit('CII','.cii',pixels,picture,'24 位、2×2 的不同色度与四个亮度')

    for depth,compressed,alpha_on in ((8,False,False),(8,True,True),(24,False,True),(24,True,True),(32,True,False)):
        pitch=32*(depth//8)
        header=struct.pack('<8I',0x00325043,w,h,depth,0,int(compressed)|(32 if alpha_on else 0),0,0)
        picture=rgb.copy().convert('RGBA')
        if depth==8:
            indices=bytes(i*13%256 for i in range(w*h))
            picture.putdata([(*colors[i],255) for i in indices])
            raw=indices
        else:raw=rgb.tobytes('raw','BGR') if depth==24 else rgba.tobytes('raw','BGRA')
        lines=[raw[y*w*(depth//8):(y+1)*w*(depth//8)].ljust(pitch,b'\0') for y in range(h)]
        color=b''.join(reversed(lines))
        pack=aquarium_pack if compressed else bytes
        data=header+(palette if depth==8 else b'')+pack(color)
        if alpha_on:
            alpha=rgba.getchannel('A')
            al=alpha.tobytes()
            alpha_body=b''.join(al[y*w:(y+1)*w].ljust(32,b'\0') for y in range(h))
            data+=pack(alpha_body)
            picture.putalpha(alpha)
        emit('CP2','.cp2',data,picture,f'{depth} 位行距、'+('LZ 回引' if compressed else '明文')+('、独立透明度' if alpha_on else ''))

    a,b=(21,40,230),(84,67,15)
    pixels=[a,b]
    wire=bytearray((6,*reversed(a),*reversed(b)))
    for code,count,distance in ((0,2,1),(1,2,3),(2,3,4),(3,1,2),(4,1,5)):
        wire+=bytes((code,))
        if code<3:wire+=bytes((count,))
        if code in (1,3):wire+=bytes((distance,))
        if code in (2,4):wire+=struct.pack('<H',distance)
        for _ in range(count):pixels.append(pixels[-distance])
    for tiles in ([],[(0,0,7,1),(7,0,len(pixels),1)]):
        picture=Image.new('RGB',(len(pixels),1))
        picture.putdata(pixels)
        header=struct.pack('<H',len(tiles))+b''.join(struct.pack('<4H',*t) for t in tiles)+struct.pack('<2H',*picture.size)
        emit('SPL','.spl',header+wire,picture,'长短回引、重用前一像素及'+('有' if tiles else '无')+'分块表')

    for mode in ('L1','L2','L4','L8','RGB','LA','RGBA'):
        if mode.startswith('L') and mode!='LA':
            depth=int(mode[1:])
            color=0
            max_level=(1<<depth)-1
            rows=[]
            values=[]
            for y in range(h):
                row=bytearray((w*depth+7)//8)
                for x in range(w):
                    value=(x*17+y*3)%(max_level+1)
                    values.append(255*value//max_level)
                    at=x*depth
                    row[at//8]|=value<<(8-depth-at%8)
                rows.append(bytes(row))
            picture=Image.new('L',(w,h))
            picture.putdata(values)
        else:
            depth=8
            color={'RGB':2,'LA':4,'RGBA':6}[mode]
            picture={'RGB':rgb,'RGBA':rgba,'LA':rgba.convert('LA')}[mode]
            raw=picture.tobytes('raw',{'RGB':'BGR','RGBA':'BGRA','LA':'LA'}[mode])
            pitch=len(raw)//h
            rows=[raw[y*pitch:(y+1)*pitch] for y in range(h)]
        stream=zlib.compress(b''.join(b'\0'+row for row in rows))
        chunks=[stream[:8],stream[8:]]
        header=b'\x89KGD'+struct.pack('<IBIIBB',16,1,w,h,depth,color)+bytes(6)
        assert len(header)==25
        wire=header+b''.join(struct.pack('<IB',len(chunk),2)+chunk for chunk in chunks)
        emit('KGD','.kgd',wire,picture,'两段图像数据及颜色模式 '+mode)

    nested=root/'混合封包'
    nested.mkdir(exist_ok=True)
    with zipfile.ZipFile(nested/'rasters.zip','w',zipfile.ZIP_DEFLATED) as output:
        for case in cases:
            p=root/case['source']
            output.write(p,case['id']+'/'+p.name)
    invalid=root/'反例'
    invalid.mkdir(exist_ok=True)
    (invalid/'short.cp2').write_bytes(struct.pack('<8I',0x00325043,15,9,8,0,0,0,0)+b'\0'*10)
    (invalid/'short.spl').write_bytes(struct.pack('<3H',0,6,7)+bytes((4,20,0,1,2,3,4,5,6,7)))
    dump(root/'图片样本.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root)
    else:verify(root,Path(sys.argv[3]),sys.argv[4:])
