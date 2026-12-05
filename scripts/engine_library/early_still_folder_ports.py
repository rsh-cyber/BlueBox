"""Check the individual picture files and the same payloads inside a ZIP."""
from pathlib import Path
import struct
import sys
import zipfile

from PIL import Image

from compressed_archive_folder_ports import PNG, sha
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import lzss, pack, reserve
from legacy_audio_folder_ports import half
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


def build(root):
    root.mkdir(parents=True,exist_ok=False)
    owners=read(root.parent/'图像第二十四批类型.json')
    rows=[]

    def write(rel,data):
        target=root/rel
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(data)

    def emit(tag,suffix,data,image,variant):
        key=f'early_{len(rows):02d}'
        folder=Path('文件夹')/key
        source=folder/('frame'+suffix)
        canonical=Path('预期像素')/(key+'.png')
        image=image.convert('RGBA')
        write(source,data)
        write(canonical,blob(image))
        rows.append(dict(id=key,owner=owners[tag],tag=tag,selected=folder.as_posix(),
                         source=source.as_posix(),canonical=canonical.as_posix(),canonicalOwner=PNG,
                         expectedPixels=sha(image.tobytes()),width=image.width,height=image.height,
                         variant=variant,origin=None,sample='构造文件',sourceSha256=sha(data),entries=1))

    w,h=8,4
    rgba=Image.new('RGBA',(w,h))
    rgba.putdata([((31*i+20)&255,(7*i+80)&255,(73*i+19)&255,(43*i+17)&255) for i in range(w*h)])
    raw=rgba.tobytes('raw','BGRA')
    for schema in (0,16,17):
        version=half(schema) if schema==16 else half(schema,0) if schema else b''
        data=pack(0x29f6cba4)+version+half(0xffff,0,4)+b'CS5i'+bytes(8)+half(w,h)+bytes(8)
        emit('S5I','.s5i',data+(pack(len(raw)) if schema else b'')+raw,rgba,
             f'显式类名与框架模式 {schema}')

    gray=Image.new('L',(w,h))
    gray.putdata([(25*n+18)&255 for n in range(w*h)])
    for depth,scramble,img,mode in ((1,False,gray,'L'),(3,True,rgba.convert('RGB'),'BGR'),(4,True,rgba,'BGRA')):
        plain=img.tobytes('raw',mode)
        stored=bytearray()
        if scramble:
            for ch in range(depth):
                prior=0
                for y in range(h):
                    for x in (range(w-1,-1,-1) if y%2 else range(w)):
                        value=plain[(y*w+x)*depth+ch]
                        stored.append((value-prior)&255)
                        prior=value
        else:
            stored+=plain
        emit('BGI','.bgi',half(w,h,depth*8,int(scramble))+bytes(8)+stored,img,
             f'{8*depth} 位'+(' 蛇形累加分面' if scramble else ' 原样灰阶'))

    def color555(word):
        def channel(v):
            return (v<<3)|(v>>2)
        return tuple(channel((word>>n)&31) for n in (10,5,0))

    for endian in (b'w',b'b'):
        tint=(0x7c1f,0x03e0)
        packed=tint if endian==b'w' else tuple(((s&31)<<10)|(s&992)|(s>>10) for s in tint)
        data=b'b5'+endian+b'\0'+half(8,2,packed[0]|0x8000,0x0003,packed[1]|0x8000,0x0003,0x0e08)
        img=Image.new('RGB',(8,2))
        img.putdata([color555(tint[(i%8)//4]) for i in range(16)])
        emit('B5','.b5',data,img,'当前行游程和上一行直列参考 '+endian.decode())

    palette=[((i*11+45)&255,(i*17+31)&255,(i*3+15)&255) for i in range(256)]
    do_palette=bytes(x for r,g,b in palette for x in (b,r,g))
    for dim,values,stored,variant in [
        ((w,h),None,b'', '窄计数、长计数和前一像素'),
        ((3,43),list(range(64))+[63]*65,bytes(2)+bytes(range(64))+b'\x40\0','扩展字面和扩展重复')
    ]:
        if values is None:
            values=[3,9]+[9]*4
            for distance,count in ((5,3),(4,10)):
                for _ in range(count):values.append(values[-distance])
            tail=list(range(32-len(values)))
            values.extend(tail)
            stored=b'\x02\x03\x09\x43\x90\x04\x80\x03\0'+bytes([len(tail),*tail])
        img=Image.new('RGB',dim)
        img.putdata([palette[i] for i in values])
        emit('VRS/DO','.vrs',b'DO\0\0'+half(*dim)+bytes(4)+do_palette+stored,img,variant)

    source=bytearray(half(15,29,8,2))
    chans=[]
    for i in range(3):
        start=14+i*41
        tail=list(range(70+i*9,74+i*9))
        source+=bytes((6,start,start+1,0,4,start+2,1,2,3,2,2))+half(6)
        source+=bytes((3,3,4))+half(3)+bytes((8,*tail))
        chans.append([start,start+1]+[start+2]*8+[0,0]+tail)
    img=Image.new('RGB',(8,2))
    img.putdata(list(zip(*chans[::-1])))
    emit('GGS','.ggs',source,img,'分面字面、连续值、两种回引和两种跳过')

    pixels=[raw[i:i+4] for i in range(0,len(raw),4)]
    for kind in (1,2):
        if kind==1:
            stored=raw
            img=rgba
        else:
            stored=b'\xc0\x01'+b''.join(pixels[:2])+bytes((0x43,0x83,2,0xa5))+half(6)
            out=pixels[:2]+[pixels[1]]*4
            for distance,n in ((2,4),(6,6)):
                for _ in range(n):out.append(out[-distance])
            img=Image.frombytes('RGBA',(8,2),b''.join(out),'raw','BGRA')
        prefix=reserve(24,{0:b'YGP\0',6:bytes((kind,0 if kind==1 else 5)),8:pack(24),20:half(9,6)})
        emit('YGP','.ygp',prefix+pack(len(stored))+half(*img.size)+stored,img,
             '原样 BGRA' if kind==1 else '单像素游程、两档回引以及带坐标的头')

    def bitstring(fields):
        bits=''.join(f'{value:0{width}b}' for value,width in fields)
        return int(bits+'0'*((-len(bits))%8),2).to_bytes((len(bits)+7)//8,'big')

    bits=[(0,2),(1,4),(19,8),(1,3),(2,3),(6,3),(0,2),(2,4),(3,3),(0,3),
          (0,2),(6,4),(19,8),(5,3),(0,3),(0,2),(0,4)]
    w0,h0=640,400
    paints={0:19,640:19,1281:19,3200:19,6:19,644:19}
    indices=bytearray(w0*h0)
    color=0
    for at in range(len(indices)):
        color=0 if paints.get(at)==color else paints.get(at,color)
        indices[at]=color
    img=Image.new('RGB',(w0,h0))
    img.putdata([palette[indices[y*w0+x]] for y in range(h0-1,-1,-1) for x in range(w0)])
    emit('HHP','.hhp',bytes(x for color in palette for x in color)+bitstring(bits),img,
         '跨行和斜向标记，扫描线区间着色与倒序行')

    dar_palette=bytes(v for r,g,b in palette for v in (b,g,r,0))
    for version in (0,1):
        depth=3 if version else 1
        w1,h1=5,4
        pixel_rows=[]
        stored=[]
        for i in range(h1):
            data=bytes((9*x+17*i)&255 for x in range(depth*(i+1)))
            x=depth*(i%2)
            byte_count=w1*depth
            pixel_rows.append(bytes(x)+data+bytes(byte_count-x-len(data)))
            stored.append(half(x,len(data))+data.ljust(byte_count,b'\0'))
        head=half(w1,h1,4+w1*depth,0)
        if version:
            head=half(20)+head+bytes(6)+bytes((1,24))+bytes(4)
        if depth==1:
            img=Image.new('RGB',(w1,h1))
            img.putdata([palette[i] for line in pixel_rows[::-1] for i in line])
        else:
            img=Image.frombytes('RGB',(w1,h1),b''.join(pixel_rows[::-1]),'raw','BGR')
        emit('DAR','.dar',b'DAR:8'+bytes([version])+half(1)+bytes(4)+dar_palette+head+b''.join(stored),
             img,'延伸行头 24 位位图' if version else '原始行头 8 位稀疏调色板')

    for method,alpha in ((100,50),(230,20)):
        data=bytearray(raw)
        for i in range(0,len(data),4):
            if alpha==50:
                data[i+3]^=255
            if method==100 and i//(w*4)>0 and i//4%w:
                for j in range(i,i+3):
                    data[j]=(raw[j]-raw[j-4]-raw[j-w*4]+raw[j-w*4-4])&255
        emit('GEM','.gem',half(10,alpha,method,32,h,w)+bytes(4)+lzss(data),
             rgba if alpha==50 else rgba.convert('RGB'),'二维差分与反相透明度' if alpha==50 else '原样颜色')

    img=rgba.convert('RGB')
    bmp=blob(img,'BMP')
    prefix=bytes((255,128,251,ord('B'),ord('M'),0,253,bmp[2],0,255))
    block=prefix+struct.pack('>H',len(bmp[3:][:20])+1)+bytes([254])+bmp[3:23]
    block2=bytes((255,128,254))+struct.pack('>H',len(bmp[23:]))+bmp[23:]
    emit('BPE','.bpe',pack(len(bmp))+block+block2,img,'两块独立码表和嵌套符号对')
    size=12+len(bmp)
    emit('LZS','.lzs',b'LZSS'+pack(0,size,0)+bytes(12)+bmp,img,'直接位图')
    body=b'\x80\0'+half(0x18)+half(15)+bytes([len(bmp)-31])+bmp
    emit('LZS','.lzs',b'LZSS'+pack(len(body),size,1)+body,img,'高位优先控制、重叠回引和长字面')
    png=blob(rgba)
    for content,offset,note in ((bmp,64,'BMP'),(png,0,'PNG 回退偏移'),(b'\x89GNP'+png[4:],64,'GNP 文件标记修复')):
        header=reserve(64,{0:b'YKG000\0\0',8:pack(64),40:pack(offset,len(content) if offset else 0)})
        emit('YKG','.ykg',header+content,img if content==bmp else rgba,note)

    mixed=root/'混合封包'
    mixed.mkdir()
    with zipfile.ZipFile(mixed/'pictures.zip','w',zipfile.ZIP_DEFLATED) as archive:
        for case in rows:
            path=root/case['source']
            archive.write(path,case['id']+'/'+path.name)
    write(Path('反例')/'truncated.lzs',b'LZSS'+pack(3,66,1)+b'\x80\0\0')
    write(Path('反例')/'cyclic.bpe',pack(len(bmp))+bytes((1,1,0,0,1,255,130,252,0,1,0)))
    assert set(owners)=={r['tag'] for r in rows}
    dump(root/'图片样本.json',rows)


if __name__=='__main__':
    path=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(path)
    else:
        verify(path,Path(sys.argv[3]),sys.argv[4:])
