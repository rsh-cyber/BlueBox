"""Verify Mink FD, HyperWorks G and I24, Paprika NP and Sarang ABC images."""
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import struct
import sys
import zipfile

from PIL import Image

from legacy_archive_folder_ports import pack, reserve
from legacy_audio_folder_ports import half
from picture_folder_ports import verify as verify_pictures
from verify_audio_folder_ports import dump, lines, read, run


OWNERS = {
    'BMP/FD':'ArcLegacy|GameRes.Formats.Mink.FdFormat',
    'G':'ArcLegacy|GameRes.Formats.HyperWorks.GFormat',
    'I24':'ArcLegacy|GameRes.Formats.HyperWorks.I24Format',
    'PIC/NP':'ArcLegacy|GameRes.Formats.Paprika.NpFormat',
    'ABC':'ArcLegacy|GameRes.Formats.Sarang.AbcFormat',
}


def rgba(n):
    return ((17*n+43)&255, (31*n+21)&255, (19*n+63)&255, (43*n+87)&255)


def opaque(c):
    return (*c[:3],255)


def bgr(c):
    return bytes(c[2::-1])


def bit(n,size):
    return f'{n:0{size}b}' if size else ''


def mp(s):
    return bytes(int(s[i:i+8].ljust(8,'0'),2) for i in range(0,len(s),8))


def fd_num(n):
    binary=f'{n:b}'
    return '1'*(len(binary)-2)+'0'+binary[1:]


def fd_literal(c):
    return fd_num(4)+''.join(bit(v,8) for v in c[:3])


def fd_delta(r,g,b):
    return fd_num(2)+''.join(fd_num(2*v+2 if v>=0 else 1-2*v) for v in (r,g,b))


def fd_copy(y,x,count,predicted=False):
    return ''.join(fd_num(n) for n in (8 if predicted else 3,y,x,count+1))


def fd(w,h,depth,flags,low=False):
    return reserve(16,{0:(b'Fd' if low else b'FD')+bytes((depth,0))+half(w,h)})+mp(flags)+b'\0'


def hyper_g(w,h,x,y,palette,bits_,match_signature=True):
    stamp=0x7d00 if match_signature else 0x421e
    header=struct.pack('<2Hhh2H',stamp,0x1a47,x,y,w,h)
    order=(0,1,4,5,2,3,6,7,8,9,12,13,10,11,14,15)
    stored=[None]*16
    for i,j in enumerate(order): stored[j]=palette[i]
    body=b''.join(bytes(v//17 for v in p[:3]) for p in stored)
    return header+body+bytes(4)+mp(bits_)+bytes(2)


def i24_num(n):
    if n<=1:
        return '1'
    raw=f'{n:b}'
    return '0'*(len(raw)-1)+raw


def i24_tree(entries):
    wire=i24_num(len(entries)+1)+'010'
    pos=0
    for i,depth in entries:
        if i>pos:
            wire+='0'+i24_num(i-pos)
        wire+='1'+bit(depth,2)
        pos=i+1
    return wire


def i24(w,h,revision,body):
    header=reserve(24,{0:b'I24'+revision,12:half(w,h,24)})
    tables=(i24_tree([(0,2),(43,2),(216,1)])+i24_tree([(0,1),(1,2),(2,2)])
            +i24_tree([(0,2),(1,2),(2,1)]))
    return header+mp(tables+body)+bytes(2)


NP_WORDS=[*range(256,272),0,0x20,0x30,255,*[i for i in range(1,255) if i not in (0x20,0x30)],272,273]
NP_WIDTHS=[2,3,3,4,4,4,4,4,4,4,4,4,4,5,5,5]


def np_bits(symbol,words=NP_WORDS,widths=NP_WIDTHS):
    n=words.index(symbol)
    for i,k in enumerate(widths):
        if n<1<<k: return bit(i,4)+bit(n,k)
        n-=1<<k
    raise AssertionError(symbol)


def np(w,h,flags,frames=1):
    tokens=mp(flags)+bytes(1)
    return b'NP'+half(frames)+pack(w,h,16,28+w*h*3,len(tokens))+tokens


def abc(data,reference_at=None):
    wire=''
    if reference_at is not None:
        assert data[reference_at:reference_at+2]==b'BM'
    for i,b in enumerate(data):
        if i==reference_at:
            m=len(set(zip(data[:i-1],data[1:i])))
            wire+='1'+bit(0,max(1,m.bit_length()))
        elif reference_at is None or i!=reference_at+1:
            wire+='0'+bit(b,8)
    return pack(len(data))+mp(wire)


def bmp(w,h,pixels):
    stride=(w*3+3)&-4
    raw=b''.join(b''.join(bgr(c) for c in pixels[y*w:(y+1)*w])+bytes(stride-w*3)
                 for y in range(h-1,-1,-1))
    header=b'BM'+pack(54+len(raw),0,54,40,w,h)+half(1,24)+pack(0,len(raw),0,0,0,0)
    return header+raw


def dds(w,h,pixels):
    header=reserve(128,{0:b'DDS '+pack(124,0x100f,h,w,w*4),76:pack(32,0x41,0,32,0xff0000,0xff00,0xff,0xff000000),
                        108:pack(0x1000)})
    return header+b''.join(bgr(p)+bytes((p[3],)) for p in pixels)


def build(root):
    cases,invalid=[],[]

    def write(path,source):
        target=root/path
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(source)

    def emit(tag,ext,source,width,height,colors,variant,offset=None):
        key=f'mink_hyperworks_paprika_sarang_{len(cases):02d}'
        directory=Path('文件夹')/key
        path=directory/('frame'+ext)
        expected=Path('预期像素')/(key+'.png')
        png=BytesIO()
        image=Image.new('RGBA',(width,height))
        image.putdata(colors)
        image.save(png,format='PNG')
        write(path,source)
        write(expected,png.getvalue())
        row=dict(id=key,tag=tag,owner=OWNERS[tag],source=path.as_posix(),selected=directory.as_posix(),
                 canonical=expected.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',
                 expectedPixels=sha256(image.tobytes()).hexdigest(),width=width,height=height,
                 sourceSha256=sha256(source).hexdigest(),entries=1,sample='构造文件',origin=None,variant=variant)
        if offset is not None: row['expectedOffset']=list(offset)
        cases.append(row)

    def reject(name,source):
        path=Path('反例')/name
        write(path,source)
        invalid.append(path)

    a=(71,119,83,255)
    b=(73,116,84,255)
    c=(102,53,210,255)
    d=(104,50,211,255)
    wire=fd_literal(a)+fd_delta(2,-3,1)+fd_copy(2,2,1)+fd_literal(c)+fd_copy(3,2,2,predicted=True)
    pred=fd(3,2,24,wire)
    emit('BMP/FD','.fd',pred,3,2,[c,d,d,a,b,b],'Mink FD 原样像素、加法差分、回引和邻域差补')
    d,e=opaque(rgba(38)),opaque(rgba(72))
    wire=fd_literal(d)+fd_literal(e)+fd_copy(3,2,2)
    wire+=bit(7,8)+fd_num(2)+bit(180,8)+fd_num(3)+bit(90,8)+fd_num(2)
    alp=fd(2,2,32,wire,low=True)
    emit('BMP/FD','.fd',alp,2,2,[(*d[:3],180),(*e[:3],90),(*d[:3],7),(*e[:3],180)],
         'Mink Fd 分离 Alpha 和倒序输出')
    reject('mink_fd_short_alpha.fd',alp[:-5])
    reject('mink_fd_early_reference.fd',fd(1,1,24,fd_delta(0,0,0)))

    palette=[(17*i,17*(i^3),17*(15-i),255) for i in range(16)]
    hg=hyper_g(8,2,-3,7,palette,'111000'+'0'+'011'+'101')
    emit('G','.g',hg,8,2,[palette[i] for i in ([1,0]*4+[0]*8)],
         'HyperWorks G 2×2 索引组、调色板重排与左侧回引',(-3,7))
    extended=hyper_g(128,2,3,-1,palette,'0'+'00110011100100'+'00110011100101'+'11',False)
    emit('G','.g',extended,128,2,[palette[0]]*256,
         'HyperWorks G 依扩展名发现以及长前缀游程',(3,-1))
    reject('hyper_g_short_palette.g',hg[:36])
    reject('hyper_g_short_prefix.g',extended[:-6])

    # Color symbols are 216=0, 0=10, 43=11.
    # Neighborhood symbols are left=0, rank-one=10, rank-two=11.
    # Residual symbols restore 3=10, 4=11 and 5=0.
    first=i24(3,1,b' ','10'+'10'+'10'+'11'+'0'+'0'+'10')
    p=(253,252,251,255)
    emit('I24','.i24',first,3,1,[p]*3,'HyperWorks I24 三棵树、三个扩展色差与复制')
    row0='11'+'10'+'10'+'10'+'10'+'11'+'0'+'11'+'0'
    row1='11'+'11'+'0'+'10'
    second=i24(3,2,b'A',row0+row1)
    a,b,c=(2,2,2,255),(255,254,253,255),(1,0,255,255)
    emit('I24','.i24',second,3,2,[a,b,c,c,c,c],'HyperWorks I24A 邻域移首和跨行预测')
    reject('i24_missing_codebook.i24',second[:28])
    reject('i24_bad_bpp.i24',first[:16]+half(32)+first[18:])

    colors=[opaque(rgba(i+12)) for i in range(6)]
    block=bytes(28)+b''.join(bgr(p) for p in colors)
    raw=np(3,2,''.join(np_bits(v) for v in block)+np_bits(273))
    emit('PIC/NP','.np',raw,3,2,colors,'Paprika NP 初始码表、首帧和 RGB 载荷')
    flags=np_bits(0)*28+np_bits(57)+np_bits(256)+bit(0,3)+bit(1,9)
    flags+=''.join(np_bits(v) for v in (89,142,211))+np_bits(273)
    matched=np(4,1,flags,frames=2)
    p=[(57,57,57,255),(0,57,57,255),(0,0,0,255),(211,142,89,255)]
    emit('PIC/NP','.np',matched,4,1,p,'Paprika NP 回引长度、间隔与首帧处理')
    words=[0,*range(273,0,-1)]
    widths=[4]*14+[5,5]
    colors=[opaque(rgba(38)),opaque(rgba(71))]
    prefix=np_bits(0)*28+np_bits(272)+'00001'+'1'*13+'011'
    second=np(2,1,prefix+''.join(np_bits(b,words,widths) for b in b''.join(bgr(p) for p in colors))
              +np_bits(273,words,widths))
    emit('PIC/NP','.np',second,2,1,colors,'Paprika NP 动态符号重排和新码宽')
    reject('paprika_np_missing_literals.np',raw[:-7])
    reject('paprika_np_bad_frame.np',raw[:12]+pack(len(raw))+raw[16:])

    colors=[opaque(rgba(i+5)) for i in range(6)]
    colors[3]=(135,77,66,255)
    bitmap=bmp(3,2,colors)
    encoded=abc(bitmap,54)
    emit('ABC','.abc',encoded,3,2,colors,'Sarang ABC 动态词典短语与内嵌 BMP')
    colors=[rgba(i+12) for i in range(4)]
    texture=dds(2,2,colors)
    wrapped=abc(texture)
    emit('ABC','.abc',wrapped,2,2,colors,'Sarang ABC 词典展开后的 DDS BGRA 像素')
    reject('sarang_abc_missing_payload.abc',encoded[:-10])
    reject('sarang_abc_bad_canvas.abc',wrapped[:4]+b'\x00'+wrapped[5:])

    for folder,name in [('混合封包','pictures.zip'),('反例封包','invalid.zip')]:
        (root/folder).mkdir(exist_ok=True)
        with zipfile.ZipFile(root/folder/name,'w',zipfile.ZIP_DEFLATED) as archive:
            if folder=='混合封包':
                for row in cases:
                    source=root/row['source']
                    archive.write(source,row['id']+'/'+source.name)
            else:
                for source in invalid:
                    archive.write(root/source,source.name)
    assert set(OWNERS)=={case['tag'] for case in cases}
    dump(root/'图片样本.json',cases)


def verify(root,out,cmd):
    result=verify_pictures(root,out,cmd)
    for stage in ('反例','反例封包'):
        project=out/stage
        run(*cmd,'--extract',root/stage,'--output',project,'--rules-only','--no-compose')
        assets=lines(project/'assets.jsonl')
        assert not any(a.get('payloadReader') in OWNERS.values() and not a['error'] for a in assets),assets
    report=out/'图片验收明细.json'
    records=read(report)
    files={'BMP/FD':'MinkFdPictures.cs','G':'HyperWorksPictures.cs','I24':'HyperWorksPictures.cs',
           'PIC/NP':'PaprikaAndSarangPictures.cs','ABC':'PaprikaAndSarangPictures.cs'}
    for row in records:
        row['implementation']=files[row['tag']]
        row['scope']=row['variant']
    dump(report,records)
    return result


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
