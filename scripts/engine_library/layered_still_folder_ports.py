"""Check indexed, planar and combined pictures in loose and extracted folders."""
from pathlib import Path
import io
import sys
import zipfile

from PIL import Image

from compressed_archive_folder_ports import PNG, sha
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import lzss, pack, reserve, verify as verify_archive
from legacy_audio_folder_ports import half
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


def bgr555(v):
    return tuple(((v>>p)&31)*255//31 for p in (10,5,0))


def bgr565(v):
    return ((v>>11)*255//31,((v>>5)&63)*255//63,(v&31)*255//31)


def png_image(data,size,mode='BGR'):
    return Image.frombytes('RGBA' if mode=='BGRA' else 'RGB',size,data,'raw',mode)


def join_rows(image,fmt,pad=1,flip=False):
    raw=image.tobytes('raw',fmt)
    width=len(raw)//image.height
    return b''.join(raw[i*width:(i+1)*width].ljust((width+pad-1)//pad*pad,b'\0')
                    for i in (range(image.height-1,-1,-1) if flip else range(image.height)))


def grx(bits,width,height,body,compressed=False,alpha=None):
    return b'GRX\x1a'+bytes((int(compressed),int(alpha is not None)))+half(bits,width,height)+pack(len(body) if alpha else 0)+body+(alpha or b'')


def build(root):
    root.mkdir(parents=True,exist_ok=False)
    tags=read(root.parent/'图像第二十五批类型.json')
    rows=[]

    def write(relative,data):
        target=root/relative
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(data)

    def emit(tag,ext,data,image,variant):
        image=image.convert('RGBA')
        key=f'layered_{len(rows):02d}'
        directory=Path('文件夹')/key
        source=directory/('img'+ext)
        expected=Path('预期像素')/(key+'.png')
        write(source,data)
        write(expected,blob(image))
        rows.append(dict(id=key,tag=tag,owner=tags[tag],selected=directory.as_posix(),source=source.as_posix(),
                         canonical=expected.as_posix(),canonicalOwner=PNG,expectedPixels=sha(image.tobytes()),
                         width=image.width,height=image.height,variant=variant,origin=None,
                         sourceSha256=sha(data),sample='构造文件',entries=1))

    palette=[((13*i+37)&255,(31*i+12)&255,(7*i+172)&255) for i in range(256)]
    palette_bgr=bytes(x for r,g,b in palette for x in (b,g,r))
    palette_bgra=bytes(x for r,g,b in palette for x in (b,g,r,0))
    palette_brg=bytes(x for r,g,b in palette for x in (b,r,g))
    img=Image.new('RGBA',(5,3))
    img.putdata([((17*i+33)&255,(37*i+91)&255,(71*i+23)&255,(43*i+18)&255) for i in range(15)])
    gray=Image.new('L',img.size)
    gray.putdata([15*i for i in range(15)])
    opaque=img.convert('RGB')
    a=grx(8,5,3,join_rows(gray,'L',8))
    emit('GRX','.grx',a,gray,'8 位原样灰度与四像素行对齐')
    c565=(0xf800,0x07e0,0x001f,0xffff)
    c555=(0x7c00,0x03e0,0x001f,0x7fff)
    for bits,values,to_rgb in ((15,c555,bgr555),(16,c565,bgr565)):
        im=Image.new('RGB',(4,2))
        im.putdata([to_rgb(v) for v in values+values[::-1]])
        data=grx(bits,4,2,half(*values,*values[::-1]))
        emit('GRX','.grx',data,im,f'{bits} 位原生通道')
    a16=grx(16,4,2,half(*c565,*c565[::-1]),alpha=b'\x0b\x0c\x5f\x93\xba\x1b')
    im=Image.new('RGBA',(4,2))
    im.putdata([(*bgr565(word),val) for word,val in zip(c565+c565[::-1],[12,95,147,186]*2)])
    emit('GRX','.grx',a16,im,'565 位色与逐行 Alpha')
    rgb=list(zip(*(iter(opaque.tobytes('raw','BGR')),)*3))
    f1=b'\x02'+bytes(rgb[0])+b'\x0c\x01'+bytes(v for p in rgb[1:6] for v in p)
    f2=b'\x1f\x01'
    f3=b'\x57\x01'
    row_alpha=bytes((33,65,97,129,151,177,209,255))
    alpha=b'\x0f\x01'+row_alpha+b'\x1f\x01\x07\x01\x00'
    data=grx(24,8,3,f1+f2+f3,compressed=True,alpha=alpha)
    points=(rgb[0],)*3+tuple(rgb[1:6])
    plane=row_alpha*2+bytes(8)
    preview=Image.frombytes('RGB',(8,3),bytes(x for px in (points*2+(rgb[0],)*8) for x in px),'raw','BGR')
    preview.putalpha(Image.frombytes('L',(8,3),plane))
    emit('GRX','.grx',data,preview,'重复色、字面色、行参考与分离 Alpha')
    emit('GRX','.grx',grx(32,5,3,join_rows(img,'BGRA',32)),opaque,'原样四字节色和未标记 Alpha')
    emit('MGX','.grx',b'MGX\x1a'+pack(1,12)+data,preview,'单幅 MGX 内的 GRX')
    emit('SGX','.grx',b'SGX\x1a'+pack(12,0)+data,preview,'SGX 单幅偏移区')

    for bits,palette_width,img0,fmt in ((8,0,gray,'L'),(8,3,gray,'L'),(8,4,gray,'L'),
                                        (24,0,opaque,'BGR'),(32,0,img,'BGRA')):
        first=64+256*palette_width
        pack_data=bits!=24
        pixels=join_rows(img0,fmt,4,True)
        stored=lzss(pixels) if pack_data else pixels
        head=reserve(64,{0:b'GFB ',12:pack(len(stored) if pack_data else 0,len(pixels),first),28:pack(5,3),38:half(bits)})
        if palette_width:
            img1=Image.new('RGB',img0.size)
            img1.putdata([palette[k] for k in img0.tobytes()])
        else:
            img1=img0
        palette_data=palette_bgr if palette_width==3 else palette_bgra if palette_width==4 else b''
        emit('GFB','.gfb',head+palette_data+stored,img1,
             f'{bits} 位、配色条目间距 {palette_width}，'+('LZSS' if pack_data else '原样数据'))
    data16=b''.join(half(*c565) for _ in range(2))
    im=Image.new('RGB',(4,2))
    im.putdata([bgr565(x) for x in c565*2])
    emit('GFB','.gfb',reserve(64,{0:b'GFB ',12:pack(0,len(data16),64),28:pack(4,2),38:half(16)})+data16,im,
         '565 原样色')

    for depth in (1,3,4):
        shape=5,2
        body=bytearray()
        image=Image.new('RGBA',shape)
        values=[]
        for j in range(2):
            if depth==1:
                a,c,d=[bytes([i]) for i in (3+j,8+j,10+j)]
                pixel=lambda v:(*palette[v[0]],255)
            else:
                a,c,d=[bytes((20+n,50+n,90+n,100+n)[:depth]) for n in (3+j,8+j,10+j)]
                pixel=lambda v:(v[2],v[1],v[0],v[3] if depth==4 else 255)
            body+=b'\x05'+a+b'\x02'+c+d+bytes((-shape[0]*depth)%4)
            values=[pixel(a)]*3+[pixel(c),pixel(d)]+values
        image.putdata(values)
        head=reserve(42,{0:b'GP',2:pack(40,5,2),16:half(depth*8),34:pack(16 if depth==1 else 0)})
        emit('GPC','.gpc',head+(palette_bgra[:64] if depth==1 else b'')+body,image,
             f'{8*depth} 位倒序行，字面、游程与对齐填充')

    xmg_head=bytes(4)+half(8,2)+bytes(4)+palette_brg
    coded=bytes(((value^0xf3)+7*i)&255 for i,value in enumerate(xmg_head))
    body=b'\x02\x13\x85\x45\x90\x01\x03\x31\x47\x53\x41'
    values=[19,133]+[133]*6+[133]*3+[49,71,83]+[83]*2
    image=Image.new('RGB',(8,2))
    image.putdata([palette[v] for v in values])
    emit('XMG','.xmg',coded+body,image,'ZyX 名称识别、滚动头和独立行参考')

    start=[(32,65,70),(77,81,136)]
    also=(92,185,76)
    deltas=[(7,-13,21),(-3,5,-24)]
    def bgr(c):return bytes(c)
    def delta(v):return half(((v[0]&31)<<11)|((v[1]&31)<<6)|(v[2]&63))
    body=b'\x01'+b''.join(bgr(v) for v in start)+b'\x11'+bgr(also)+b'\x41'+half(3)+b'\x81'+b''.join(delta(d) for d in deltas)
    values=start+[also,also,start[1],start[1]]
    for v in deltas:values.append(tuple((color+d)&255 for color,d in zip(values[-1],v)))
    im=png_image(b''.join(map(bgr,values)),(4,2))
    emit('RSG','.rsg',b'RS\0\0'+half(4,2)+pack(4)+body,im,
         '字面、游程、固定距离重复与有符号差分')

    def cgd_diff(r,g,b):return (((r&31)<<10)|((g&31)<<5)|(b&31)).to_bytes(2,'big')
    body=b'\xc1'+b''.join(bgr(x) for x in start)+cgd_diff(-3,11,5)+b'\x85\xc1'+bgr(also)+bgr(start[0])+b'\xff'
    changed=(82,92,133)
    points=start+[changed]*7+[also,start[0]]+[(0,0,0)]*5
    picture=png_image(b''.join(bgr(c) for c in points[8:]+points[:8]),(8,2))
    for header in (len(body),len(body)+16):
        emit('CGD','.cgd',pack(header,8,2,0)+body,picture,
             '头记录全长' if header>len(body) else '头记录载荷，字面、差分、重复及结束')

    bmp=blob(opaque,'BMP')
    original=b'frame\0\0\0'+pack(1)+bytes(16)+bmp
    first=original.index(bytes(3))
    fields=[q for v in original[:first] for q in ((1,1),(v,8))]
    fields.extend(((0,1),(0x780,12),(1,4)))
    fields.extend(q for v in original[first+3:] for q in ((1,1),(v,8)))
    acc=pos=0
    for value,width in fields:acc|=value<<pos;pos+=width
    emit('MGO','.mgo',b'MGOB'+pack(5,len(original))+acc.to_bytes((pos+7)//8,'little'),opaque,
         '名称和可跳过记录后的 BMP，字面与初始字典引用')

    w,h=5,4
    line0=bytes((i*17+24)&255 for i in range(w*3))
    line1=bytearray(line0)
    flag=bytearray(2)
    changes=bytearray()
    for i in (0,2,8,14):
        flag[i//8]|=128>>(i&7)
        line1[i]^=255
        changes.append(line1[i])
    line2=bytes(v for x in range(5) for v in (37,x*15+17,85))
    rle=bytes((5,37,0,0,0,5,17,32,47,62,77,0,0,5,85,0,0))
    wire=b'\x01'+line0+b'\x02'+flag+changes+b'\x03'+rle+b'\x00'
    data=reserve(32,{0:b'NG/B',20:pack(w,h,2)})+wire
    emit('NGC','.ngc',data,png_image(line2+line2+line1+line0,(w,h)),
         '直接行、按位替换、分面 RLE 和复制上一行')

    def mrl_pack(values):
        wire=bytearray()
        differences=bytes(a^b for a,b in zip(values,b'\0'+values))
        i=0
        while i<len(differences):
            if differences[i]!=0:wire.append(differences[i]);i+=1;continue
            end=i+1
            while end<len(differences) and differences[end]==0:end+=1
            blocks,n=divmod(end-i-1,255)
            wire+=b'\0'+bytes([255])*blocks+bytes([n])
            i=end
        return bytes(v^((i+8)&255) for i,v in enumerate(wire))

    for depth in (1,3,4):
        if depth==1:
            width,height=17,20
            values=bytes([7])*(width*height-8)+bytes(range(8,16))
            preview=Image.new('RGB',(width,height))
            preview.putdata([palette[values[y*width+x]] for y in range(height-1,-1,-1) for x in range(width)])
        else:
            picture=img if depth==4 else opaque
            width,height=picture.size
            data=join_rows(picture,'BGRA' if depth==4 else 'BGR',1,True)
            values=b''.join(data[i::depth] for i in range(depth))
            preview=picture
        head=reserve(24,{0:b'MuMRL',8:pack(8 if depth==4 else 0),12:half(min(depth,3)),16:pack(width,height)})
        emit('MRL','.mrl',head+(palette_bgra if depth==1 else b'')+mrl_pack(values),preview,
             f'{depth*8} 位颜色平面、连续值与递增异或')

    color=Image.new('RGB',(8,5),(127,127,127))
    compressed=blob(color,'JPEG')
    luminance=Image.new('L',color.size)
    luminance.putdata([(i*11+7)&255 for i in range(40)])
    alpha=blob(luminance)
    jpeg=Image.open(io.BytesIO(compressed)).convert('RGBA')
    jpeg.putalpha(luminance)
    head=reserve(25,{0:b'ARGBSaveData1\0',16:b'\x03',17:pack(len(compressed),len(alpha))})
    emit('ARGB','.argb',head+compressed+alpha,jpeg,'QLIE JPEG 颜色及同尺寸八位灰度 PNG 蒙版')

    zipped=root/'混合封包'
    zipped.mkdir()
    with zipfile.ZipFile(zipped/'pictures.zip','w',zipfile.ZIP_DEFLATED) as f:
        for case in rows:
            path=root/case['source']
            f.write(path,case['id']+'/'+path.name)
    write(Path('反例')/'truncated.grx',b'GRX\x1a'+bytes([1,0])+half(32,3,2)+pack(0)+b'\x04')
    assert set(tags)=={c['tag'] for c in rows}
    dump(root/'图片样本.json',rows)

    owner='ArcFormats|GameRes.Formats.UMeSoft.MgxOpener'
    grx_owner=tags['GRX']
    playable=[]
    packs=[]
    for c in [rows[x] for x in (0,4)]:
        source=(root/c['source']).read_bytes()
        im=Image.open(root/c['canonical']).convert('RGBA')
        sha0=sha(source).upper()
        playable.append(dict(name=f'frames#{len(packs):04d}.GRX',category='其他图像',sha256=sha0,
                             expectedPixels=sha(im.tobytes()),expectedRefPixels=sha(im.tobytes('raw','BGRA')),
                             previewOwner=grx_owner))
        packs.append(source)
    full=b'MGX\x1a'+pack(2,16,16+len(packs[0]))+b''.join(packs)
    path=Path('多帧')/'构造输入'/'multi'/'frames.grx'
    write(path,full)
    dump(root/'多帧'/'构造样本期望.json',[dict(id='multi',tag='MGX',owner=owner,
         source='multi/frames.grx',sourceSha256=sha(full),rows=playable,
         sample='构造文件',variant='已有 MGX 封包读取器的逐帧 GRX 转图像')])


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root)
    else:
        out=Path(sys.argv[3])
        verify(root,out,sys.argv[4:])
        raise SystemExit(verify_archive(root/'多帧',out/'多帧验收',sys.argv[4:]))
