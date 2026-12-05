"""Verify Elf, ExHibit, Anime Game System, Leaf and Liar raster layouts."""
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import struct
import sys
import zipfile

from PIL import Image

from legacy_archive_folder_ports import lzss, pack, reserve
from legacy_audio_folder_ports import half
from picture_folder_ports import verify as verify_pictures
from verify_audio_folder_ports import dump, lines, read, run


OWNERS={
    'GCC':'ArcFormats|GameRes.Formats.Elf.GccFormat',
    'GYU':'ArcFormats|GameRes.Formats.ExHibit.GyuFormat',
    'CG':'ArcFormats|GameRes.Formats.Ags.CgFormat',
    'PX':'ArcFormats|GameRes.Formats.Leaf.PxFormat',
    'LIM':'ArcFormats|GameRes.Formats.Liar.LimFormat',
}


def image(w,h,pixels):
    im=Image.new('RGBA',(w,h))
    im.putdata(pixels)
    return im


def rgb(x):
    return ((x*17+43)&255,(x*31+21)&255,(x*19+63)&255,(x*43+87)&255)


def opaque(c):
    return (*c[:3],255)


def bgr(c):
    return bytes(c[:3][::-1])


def bgra(c):
    return bgr(c)+bytes((c[3],))


def flag_bytes(flags,little):
    return bytes(sum(b<<(i if little else 7-i) for i,b in enumerate(flags[at:at+8]))
                 for at in range(0,len(flags),8))


def field(n,size):
    return [(n>>i)&1 for i in range(size-1,-1,-1)]


def gamma(n):
    size=n.bit_length()
    return [0]*(size-1)+field(n,size)


def footer_swapped(body,seed):
    state=[]
    value=seed
    for _ in range(624):
        hi=value&0xffff0000
        value=(value*69069+1)&0xffffffff
        state.append(hi|(value>>16))
        value=(value*69069+1)&0xffffffff
    for i in range(624):
        y=(state[i]&0x80000000)|(state[(i+1)%624]&0x7fffffff)
        state[i]=state[(i+397)%624]^(y>>1)^(0x9908b0df if y&1 else 0)
    offsets=[]
    for value in state[:20]:
        value^=value>>11
        value^=(value<<7)&0x9d2c5680
        value^=(value<<15)&0xefc60000
        value^=value>>18
        offsets.append(value%len(body))
    out=bytearray(body)
    for i in range(18,-1,-2):
        a,b=offsets[i:i+2]
        out[a],out[b]=out[b],out[a]
    return bytes(out)


def gyu(w,h,depth,mode,flags,raw,palette=b'',alpha=b'',seed=0xffffffff):
    wire=raw if seed==0xffffffff else footer_swapped(raw,seed)
    return b'GYU\x1a'+half(flags,mode)+pack(seed,depth,w,h,len(wire),len(alpha),len(palette)//4)+palette+wire+alpha


def lim_plane(table,indexes,unit):
    controls=[]
    i=0
    while i<len(indexes):
        n=indexes[i]
        run=1
        while i+run<len(indexes) and indexes[i+run]==n and run<17:
            run+=1
        if run>1:
            controls+=field(0,3)+field(run-2,4)
        if n<2:
            controls+=field(1,3)+[n]
        else:
            size=n.bit_length()-1
            controls+=field(size+1,3)+field(n-(1<<size),size)
        i+=run
    bits=flag_bytes(controls,False)
    entries=half(*table) if unit==2 else bytes(table)
    return pack(len(indexes)*unit,len(bits))+half(len(table),0)+entries+bits


def build(root):
    cases=[]
    invalid=[]

    def write(path,data):
        target=root/path
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(data)

    def emit(tag,ext,data,im,variant,offset=None):
        key=f'elf_leaf_engine_{len(cases):02d}'
        directory=Path('文件夹')/key
        source=directory/('frame'+ext)
        expected=Path('预期像素')/(key+'.png')
        png=BytesIO()
        im.save(png,format='PNG')
        write(source,data)
        write(expected,png.getvalue())
        row=dict(id=key,tag=tag,owner=OWNERS[tag],source=source.as_posix(),selected=directory.as_posix(),
                 canonical=expected.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',
                 expectedPixels=sha256(im.tobytes()).hexdigest(),width=im.width,height=im.height,
                 sourceSha256=sha256(data).hexdigest(),entries=1,sample='构造文件',origin=None,variant=variant)
        if offset is not None:
            row['expectedOffset']=list(offset)
        cases.append(row)

    def reject(path,data):
        path=Path('反例')/path
        write(path,data)
        invalid.append(path)

    w,h=3,2
    colors=[opaque(rgb(i+7)) for i in range(w*h)]
    bottom=b''.join(bgr(c) for y in range(h-1,-1,-1) for c in colors[y*w:(y+1)*w])
    packed=lzss(bottom)
    gcc=b'G24n'+struct.pack('<hh2H',-3,8,w,h)+pack(len(packed),0)+packed
    emit('GCC','.gcc',gcc,image(w,h,colors),'G24n 原样 LZSS、倒序色行和图像偏移',(-3,8))
    aw,ah=7,5
    alpha=[(31*y+37*x+19)&255 for y in range(ah) for x in range(aw)]
    stored=[alpha[y*aw+x] for y in range(ah-1,-1,-1) for x in range(aw)]
    stored[1:3]=stored[:1]*2
    ctrl=flag_bytes([1,*gamma(3),*([0]*(len(stored)-3))],True)
    alpha_body=bytes([stored[0],*stored[3:]])
    gcc_mask=reserve(32,{0:b'G24m'+struct.pack('<hh2H',2,1,w,h),12:pack(len(packed)),
                          24:half(aw,ah)+pack(len(ctrl))})+packed+ctrl+alpha_body
    emit('GCC','.gcc',gcc_mask,image(w,h,[(*p[:3],alpha[(i//w+1)*aw+(i%w+2)])
         for i,p in enumerate(colors)]),'G24m 外画布 Alpha 的 Gamma 游程及偏移裁切',(2,1))
    r0,r1=opaque(rgb(31)),opaque(rgb(11))
    ctrl=flag_bytes([0,0,1,*gamma(9)],True)
    gcc_r=b'R24n'+struct.pack('<hh2H',3,-4,5,2)+pack(0,len(ctrl))+ctrl+bgr(r0)+bgr(r1)
    emit('GCC','.gcc',gcc_r,image(5,2,[r1]*5+[r0]+[r1]*4),'R24n 未变换分块、整像素重复与倒序行',(3,-4))
    reject('gcc_short_alpha.gcc',gcc_mask[:-1])
    reject('gcc_bad_literal_stream.gcc',gcc_r[:-2])

    padded=b''.join(bottom[y*9:y*9+9]+b'\x71\x9a\x28' for y in range(2))
    gy=gyu(3,2,24,0x100,0,padded,seed=123456789)
    emit('GYU','.gyu',gy,image(3,2,colors),'GYU 原样 BGR 行、显式种子及十轮解扰')
    palette=[opaque(rgb(i)) for i in range(64)]
    indexes=(3,19,35,22,40,63,9,17,24,31)
    indexed=bytes(indexes[5:])+b'\x1c\x79\x3e'+bytes(indexes[:5])+b'\x1a\x60\xdb'
    alp=(0,2,7,15,16,19,6,9,12,14)
    alpha_storage=bytes(alp[5:])+bytes(3)+bytes(alp[:5])+bytes(3)
    pal=b''.join(bgra(c) for c in palette)
    gyalpha=gyu(5,2,8,0x200,1,lzss(indexed),pal,lzss(alpha_storage))
    emit('GYU','.lvg',gyalpha,image(5,2,[(*palette[index][:3],255 if a>=16 else a*16) for index,a in zip(indexes,alp)]),
         'GYU 8 位色表、LZSS 和 4 位 Alpha 伸展')
    a=(45,160,211,255)
    gysplit=pack(24)+bytes((a[2],0xd0,a[1],a[0],0xff,0xe8,20))
    emit('GYU','.gyu',gyu(4,2,24,0x800,3,gysplit),image(4,2,[a]*8),'GYU 0x0800 长距离回引与位流交错')
    reject('gyu_truncated_color.gyu',gy[:-1])
    reject('gyu_truncated_alpha.gyu',gyalpha[:-1])

    w,h=5,3
    greens=(0,255,0,255)
    a=(83,74,132,255)
    b=(85,76,132,255)
    row=[greens,a,b,b,b]
    cg_true=b'\x11'+half(w,h,1,1,5,3)+bytes((0xa1,0x4a,0x53,0xda,0x12,0x54))
    emit('CG','.cg',cg_true,image(w,h,[greens]*w+row+row),'AGS 真彩子框、偶位字面与彩色差分预测',(1,1))
    palette=[opaque(rgb(i)) for i in range(128)]
    cg_idx=b'\x00'+half(4,3)+b''.join(bgr(p) for p in palette)+bytes((0x81,0x85,0x12,0x54,0x04))
    first=[palette[1],palette[5],palette[5],palette[5]]
    emit('CG','.cg',cg_idx,image(4,3,first+first+[greens]*4),'AGS 128 色表、近邻/上一行复制及绿底保留',(0,0))
    reject('ags_cg_row_overrun.cg',cg_true[:17]+b'\x15'+cg_true[18:])
    reject('ags_cg_short_palette.cg',cg_idx[:25])

    w,h=3,2
    px_colors=[rgb(i+20) for i in range(w*h)]
    px90=reserve(64,{4:pack(1),16:half(0x90),20:b'Leaf',32:pack(w,h),48:half(0x0a,32)})
    px90+=b''.join(bgra(c) for c in px_colors)
    emit('PX','.px',px90,image(w,h,px_colors),'Leaf 0x90 扩展头和首个 BGRA 帧')
    def pxtile(w,h,pixels):
        data=bytes((w+2,h+2))
        for y in range(h):
            data+=b''.join(bgra(c) for c in pixels[y*w:(y+1)*w])+b'\xcd'*8
        return data.ljust(66,b'\0')
    block0=[rgb(i+55) for i in range(4)]
    block1=[rgb(21),rgb(73)]
    block2=[rgb(51),rgb(36)]
    pxtiles=reserve(32,{0:pack(1,2),16:half(0xc,32,3,3),28:half(2,2)})+half(1,2,3,0)
    pxtiles+=pxtile(2,2,block0)+pxtile(1,2,block1)+pxtile(2,1,block2)
    out=[block0[0],block0[1],block1[0],block0[2],block0[3],block1[1],*block2,(0,0,0,0)]
    emit('PX','.px',pxtiles,image(3,3,out),'Leaf 0x0C 图块编号、边缘裁切和缺省透明单元')
    gray=(7,31,59,107,168,204)
    px_gray=reserve(32,{0:pack(w,h),16:half(1,8),20:pack(w,h)})+bytes(gray)
    emit('PX','.px',px_gray,image(w,h,[(p,p,p,255) for p in gray]),'Leaf 1 型独立灰度块')
    px_raw=reserve(32,{0:pack(w,h),16:half(1,32),20:pack(w,h)})+b''.join(bgra(c) for c in px_colors)
    norm=[(*p[:3],((p[3]<<1)|(p[0]>>7))+255&255 if p[3] else 255) for p in px_colors]
    emit('PX','.px',px_raw,image(w,h,norm),'Leaf 1 型 32 位块及 Alpha 展开')
    reject('leaf_px_bad_tile_number.px',pxtiles[:32]+half(5)+pxtiles[34:])
    reject('leaf_px_short_raw.px',px90[:-1])

    def lim(flags,depth,body):
        return b'LM'+half(flags,depth,0)+pack(3,2)+body
    words=[0x39b5,0x1c30,0xc36a,0x38d1]
    indices=[0,1,3,2,3,3]
    w16=[words[i] for i in indices]
    def color565(word,alpha=None):
        r,g,b=word>>11,(word>>5)&63,word&31
        if alpha is not None:
            return (r*255//31,g*255//63,b*255//31,255-alpha)
        return ((r<<3)|(r>>2),(g<<2)|(g>>4),(b<<3)|(b>>2),255)
    raw=lim(0x12,16,half(*w16))
    emit('LIM','.lim',raw,image(3,2,[color565(w) for w in w16]),'Liar 原样 BGR565')
    alpha=[10,40,167,20,232,232]
    data=lim(0x132,16,lim_plane(words,indices,2)+bytes(alpha))
    emit('LIM','.lim',data,image(3,2,[color565(w,a) for w,a in zip(w16,alpha)]),'Liar 16 位字典、连续计数及独立反相 Alpha')
    body=b''
    expected=[]
    selection=[0,1,2,0,1,1]
    tables=((16,57,133),(91,36,13),(12,27,193),(97,183,22))
    for palette in tables:
        body+=lim_plane(palette,selection,1)
    channels=lim(0x2,32,body)
    expected=[(tables[1][i],tables[2][i],tables[3][i],255-tables[0][i]) for i in selection]
    emit('LIM','.lim',channels,image(3,2,expected),'Liar 32 位四个字典通道、跨输出边界的最后游程')
    reject('liar_lim_short_dict.lim',channels[:-2])
    reject('liar_lim_bad_size.lim',data[:16]+pack(2048)+data[20:])

    mixed=root/'混合封包'
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/'pictures.zip','w',zipfile.ZIP_DEFLATED) as archive:
        for c in cases:
            src=root/c['source']
            archive.write(src,c['id']+'/'+src.name)
    bad=root/'反例封包'
    bad.mkdir(exist_ok=True)
    with zipfile.ZipFile(bad/'invalid.zip','w',zipfile.ZIP_DEFLATED) as archive:
        for path in invalid:
            archive.write(root/path,path.name)
    assert set(OWNERS)=={c['tag'] for c in cases}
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
    for row in records:
        row['implementation']='ElfAndExhibitImages.cs' if row['tag'] in ('GCC','GYU') else 'AgsLeafAndLiarImages.cs'
        row['scope']=row['variant']
    dump(report,records)
    return result


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
