"""Verify ShiinaRio, WildBug, YellowPig, HuneX and Candy Soft images."""
from collections import Counter
from hashlib import sha256
import heapq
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
    'MI4': 'ArcFormats|GameRes.Formats.ShiinaRio.Mi4Format',
    'WBM': 'ArcFormats|GameRes.Formats.WildBug.WbmFormat',
    'GEC': 'ArcFormats|GameRes.Formats.YellowPig.GecFormat',
    'CompressedBG_MT': 'ArcFormats|GameRes.Formats.HuneX.CompressedBGFormat',
    'EPF': 'ArcFormats|GameRes.Formats.Interheart.CandyFormat',
}


def color(n):
    return ((17*n+43)&255, (31*n+21)&255, (19*n+63)&255, (43*n+87)&255)


def bgr(c):
    return bytes(c[2::-1])


def gray(n):
    return (n,n,n,255)


def opaque(c):
    return (*c[:3],255)


def bits(value, count):
    return [int(v) for v in f'{value:0{count}b}']


def bit_bytes(flags, lsb=False):
    return bytes(sum(b << (j if lsb else 7-j) for j,b in enumerate(flags[i:i+8]))
                 for i in range(0, len(flags), 8))


def gamma(n):
    size = n.bit_length()
    return [0]*(size-1)+bits(n,size)


def mi4(w,h,flags,raw_groups):
    wire = b''
    for i in range(0,len(flags),32):
        word = flags[i:i+32].ljust(32,'0')
        wire += pack(int(word,2))+raw_groups[i//32]
    return b'MAI4'+pack(0,w,h)+wire


def wbm(w,h,depth,data,raw_size,mode=0x80,palette=b'',alpha=b''):
    parts=[(0x10,0x80,reserve(16,{4:half(w,h),12:bytes((depth,))}),16,0),
           (0x11,mode,data,raw_size,0 if mode&0x80 else len(data))]
    if palette:
        parts.append((0x12,0x80,palette,len(palette),0))
    if alpha:
        parts.append((0x13,0x80,alpha,len(alpha),0))
    directory=b''
    body=b''
    begin=16+16*len(parts)
    for entry, flags, payload, expanded, packed in parts:
        directory+=bytes((entry, flags, 0, 0))+pack(begin+len(body),expanded,packed)
        body+=payload
    return reserve(16,{0:b'WPX\x1aBMP',12:bytes((1,0,len(parts),16))})+directory+body


def gec(w,h,x,y,flags,data=b'',alphaflags=None,alphadata=b'',alpha_dims=None):
    control=bit_bytes(flags+[0]*((-len(flags))%32),lsb=True)
    kind=alphaflags is not None
    header = bytes((kind,))+struct.pack('<4H',x,y,w,h)+pack(len(control)+len(data) if kind else 0,len(control))
    if kind:
        alpha_control=bit_bytes(alphaflags+[0]*((-len(alphaflags))%32),lsb=True)
        header += bytes(4)+half(*alpha_dims)+pack(len(alpha_control))
        data += alpha_control+alphadata
    return header+control+data


def gec_transform(raw):
    rotations=sorted((raw[i:]+raw[:i],i) for i in range(len(raw)))
    primary=next(i for i,(_, start) in enumerate(rotations) if start==0)
    last=bytes(row[-1] for row,_ in rotations)
    table=list(range(256))
    prior=1
    indices=[]
    for value in half(primary)+last:
        index=table.index(value)
        indices.append(index)
        if index==1 and prior:
            table[0],table[1]=table[1],table[0]
        elif index>1:
            table.insert(1,table.pop(index))
        prior=index
    out=[1]
    cursor=0
    while cursor<len(indices):
        value=indices[cursor]
        if value:
            out += [1]+gamma(value)
            cursor+=1
        else:
            end=cursor+1
            while end<len(indices) and indices[end]==0:
                end+=1
            out += [0]+gamma(end-cursor)
            cursor=end
    return out


def uleb(n):
    result=[]
    while n>=128:
        result.append((n&127)|128)
        n>>=7
    return bytes([*result,n])


def cbg_stripe(tokens):
    weights=Counter(tokens)
    queue=[(w,k,k) for k,w in weights.items()]
    heapq.heapify(queue)
    for index in range(256,256+len(queue)-1):
        a,b=heapq.heappop(queue),heapq.heappop(queue)
        heapq.heappush(queue,(a[0]+b[0],index,(a[2],b[2])))
    codes={}
    def assign(node, code):
        if isinstance(node,int):
            codes[node]=code
        else:
            assign(node[0],code+[0])
            assign(node[1],code+[1])
    assign(queue[0][2],[] if len(weights)>1 else [0])
    wire=bit_bytes([b for symbol in tokens for b in codes[symbol]],lsb=True)
    return pack(len(tokens))+b''.join(uleb(weights[i]) for i in range(256))+wire


def cbg(w,h,stripe,depth,parts):
    body=b''
    directory=[]
    for part in parts:
        directory.append(48+4*len(parts)+len(body))
        body+=cbg_stripe(part)
    header=reserve(48,{0:b'CompressedBG_MT',16:pack(w,h,stripe,depth)})
    return header+pack(*directory)+body


def epf_lz(tokens):
    wire=b''
    for i in range(0,len(tokens),8):
        group=tokens[i:i+8]
        wires=[half(offset*16+length-3) if isinstance(item,tuple) else bytes((item,))
               for item in group for offset,length in [item if isinstance(item,tuple) else (0,0)]]
        wire+=bytes((sum(1<<i for i,v in enumerate(group) if isinstance(v,int)),))+b''.join(wires)
    return wire


def epf(w,h,depth,version,tokens,palette=(),offset=None):
    if offset is None:
        header=struct.pack('>3H2BH',10,w,h,depth,version,len(palette))
    else:
        header=struct.pack('>H2h2H2BH',14,*offset,w,h,depth,version,len(palette))
    return header+b''.join(bytes((0x91,*p[:3])) for p in palette)+epf_lz(tokens)


def build(root):
    cases, invalid = [], []

    def write(path,data):
        target=root/path
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(data)

    def emit(tag,ext,data,w,h,pixels,variant,offset=None):
        key=f'legacy_compressed_{len(cases):02d}'
        directory=Path('文件夹')/key
        source=directory/('frame'+ext)
        expected=Path('预期像素')/(key+'.png')
        image=Image.new('RGBA',(w,h))
        image.putdata(pixels)
        png=BytesIO()
        image.save(png,format='PNG')
        write(source,data)
        write(expected,png.getvalue())
        row=dict(id=key,tag=tag,owner=OWNERS[tag],source=source.as_posix(),selected=directory.as_posix(),
                 canonical=expected.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',
                 expectedPixels=sha256(image.tobytes()).hexdigest(),width=w,height=h,
                 sourceSha256=sha256(data).hexdigest(),entries=1,sample='构造文件',origin=None,variant=variant)
        if offset is not None:
            row['expectedOffset']=list(offset)
        cases.append(row)

    def reject(name,data):
        path=Path('反例')/name
        write(path,data)
        invalid.append(path)

    a=(173,87,48,255)
    flags='01'+'1'+'001'+'10'+'00'+'10'+'00111'+'001'+'00'+'11'+'0'+'0001'+'111'+'101'+'000'+'110'
    v2=mi4(3,2,flags,[bgr(a),b''])
    c=(174,86,49,255)
    emit('MI4','.mi4',v2,3,2,[a,a,c,a,c,(177,83,51,255)],
         'ShiinaRio MI4 第二版，跨控制字的上行差分及对角参考')
    d=opaque(color(12))
    flags='01'+'0001'+'111'+'01'+'00001'+'1111'
    v1=mi4(2,2,flags,[bgr(a)+bgr(d)])
    emit('MI4','.mi4',v1,2,2,[a,a,d,a],'ShiinaRio MI4 第一版回退和两种对角参考')
    reject('mi4_short_literal.mi4',v1[:-1])
    reject('mi4_bad_reference.mi4',mi4(2,1,'00111',[b'']))

    colors=[color(i+1) for i in range(6)]
    wire=b''.join(b''.join(bgr(p) for p in colors[y:y+3])+b'\xa5\x81\x12' for y in (0,3))
    alpha=bytes([*(p[3] for p in colors[:3]),13,*(p[3] for p in colors[3:]),171])
    raw=wbm(3,2,24,wire,24,alpha=alpha)
    emit('WBM','.wbm',raw,3,2,colors,'WildBug WPX 24 位对齐行及独立 Alpha 区段')
    palette=[opaque(color(i+7)) for i in range(5)]
    pal=wbm(3,2,8,b'\x04\x01\x02\xee\x00\x03\x04\x91',8,palette=b''.join(bytes(p[:3]) for p in palette))
    emit('WBM','.wbm',pal,3,2,[palette[i] for i in (4,1,2,0,3,4)],
         'WildBug WPX 8 位索引、RGB 色表与对齐行')
    rgb555=wbm(3,1,16,half(0x7c00,0x03e0,0x21,0xf9f9),8)
    emit('WBM','.wbm',rgb555,3,1,[(255,0,0,255),(0,255,0,255),(0,8,8,255)],
         'WildBug WPX 原样 BGR555')
    a,b=opaque(color(6)),opaque(color(9))
    wpx0=wbm(4,1,24,bgr(a)+b'\xa5\xe0'+bgr(b)+b'\x60',12,0)
    emit('WBM','.wbm',wpx0,4,1,[a,b,b,b],'WildBug WPX 压缩方式 0，字面流和相对距离回引')
    wpx1=wbm(4,1,8,b'\x27\x00\x00\x00\xb8\x9b\x00',4,1)
    emit('WBM','.wbm',wpx1,4,1,[gray(i) for i in (0x27,0x9b,0x9b,0x9b)],
         'WildBug WPX 压缩方式 1，单字节显式距离')
    huffman=reserve(128,{0x79//2:b'\x10'})
    wpx2=wbm(4,1,8,b'\x27\x00\x00\x00'+huffman+b'\x41',4,2)
    emit('WBM','.wbm',wpx2,4,1,[gray(i) for i in (0x27,0x79,0x79,0x79)],
         'WildBug WPX 压缩方式 2，明示 Huffman 码和短回引')
    mode_flags={
        3: (huffman+b'\x4e\x00', 0x79),
        4: (reserve(128,{1:b'\x01'})+b'\x41', 0xd6),
        5: (reserve(128,{1:b'\x01'})+b'\x4e\x00', 0xd6),
        9: (b'\xb0\x9b\x00', 0x9b),
        11: (huffman+b'\x4c\x00', 0x79),
        15: (reserve(128,{1:b'\x01'})+b'\x4c\x00', 0xd6),
    }
    for mode,(packed,value) in mode_flags.items():
        sample=wbm(4,1,8,b'\x27\x00\x00\x00'+packed,4,mode)
        emit('WBM','.wbm',sample,4,1,[gray(0x27),*[gray(value)]*3],
             f'WildBug WPX 压缩标志 0x{mode:X} 与对应字面、距离分支')
    reject('wbm_short_sections.wbm',raw[:-1])
    reject('wbm_short_compressed.wbm',wpx0[:-1])
    reject('wbm_invalid_directory.wbm',raw[:0xf]+b'\x01'+raw[0x10:])

    a,b,c=map(opaque,(color(5),color(12),color(17)))
    alpha_values=(3,8,22,91,42,42,42,98,51,94,172,238,21,28,191,241)
    alpha_flags=[0]*5+[1]+gamma(3)+[0]*8
    # Five standalone bytes precede the run of three value-42 bytes.
    alpha_wire=bytes(alpha_values[:5])+bytes((42,))+bytes(alpha_values[8:])
    gce=gec(2,2,1,1,[0,1,*gamma(2),0,0],bgr(c)+bgr(a)+bgr(b),alpha_flags,alpha_wire,(4,4))
    emit('GEC','.gec',gce,2,2,[(*p[:3],value) for p,value in zip([a,b,c,c],(94,172,42,42))],
         'YellowPig GEC 彩色 RLE、倒序行和裁切 Alpha',(1,1))
    transform=gec(2,1,4,2,gec_transform(bytes((1,4,7,17,2,9))))
    emit('GEC','.gec',transform,2,1,[(7,4,1,255),(9,2,17,255)],
         'YellowPig GEC 移到前端变换和逆 BWT',(4,2))
    reject('gec_bad_control_offset.gec',gce[:13]+pack(0x1000)+gce[17:])
    reject('gec_short_bwt.gec',transform[:-2])

    stripes=cbg(3,3,2,8,[bytes((2,20,7,2,1,5,1)),bytes((1,91,1,1,9))])
    emit('CompressedBG_MT','.cbg',stripes,3,3,[gray(i) for i in (20,27,27,20,28,27,91,91,100)],
         'HuneX 两条独立条带的频率树、交替零游程与邻域平均')
    a,b=color(23),color(71)
    a_data,b_data=bgr(a)+bytes((a[3],)),bgr(b)+bytes((b[3],))
    components=a_data+bytes((v-u)&255 for u,v in zip(a_data,b_data))
    cbg_alpha=cbg(2,1,3,32,[bytes((8,))+components])
    emit('CompressedBG_MT','.cbg',cbg_alpha,2,1,[a,b],'HuneX BGRA 条带的逐通道预测及边界条带')
    reject('cbg_bad_stripe.cbg',stripes[:52]+pack(7)+stripes[56:])
    reject('cbg_bad_zero_count.cbg',cbg(3,1,1,8,[bytes((1,1,20))]))

    a,b,c,d,e=map(opaque,(color(13),color(15),color(38),color(67),color(88)))
    candy=epf(3,2,24,1,[*a[:3],(0,3),*b[:3],*c[:3],*d[:3],*e[:3]],offset=(-3,5))
    emit('EPF','.epf',candy,3,2,[a,b,d,a,c,e],'Candy EPF 14 字节头、列序块、RGB 和 LZ 回引',(-3,5))
    colors=[color(i+12) for i in range(6)]
    argb=bytes(v for i in (0,3,1,4,2,5) for v in (colors[i][3],*colors[i][:3]))
    epf_alpha=epf(3,2,32,2,argb)
    emit('EPF','.epf',epf_alpha,3,2,colors,'Candy EPF 10 字节头、V2 的 ARGB 列序块')
    palette=[opaque(color(i+71)) for i in range(4)]
    epf_index=epf(2,2,8,1,[0,2,3,1],palette)
    emit('EPF','.epf',epf_index,2,2,[palette[i] for i in (0,3,2,1)],
         'Candy EPF 8 位索引与 RGBX 色表')
    indexes=(1,0,1,1,0,0,1,0,1,1,0,1,0,0,1,0,1,1,0,0)
    planar=epf(10,2,1,2,[0xb2,0xc0,0x4b,0x00],palette[:2])
    emit('EPF','.epf',planar,10,2,[palette[i] for i in indexes],'Candy EPF 1 位打包索引')
    reject('epf_short_colored.epf',epf_alpha[:-2])
    reject('epf_palette_truncated.epf',epf_index[:16])
    reject('epf_index_outside_palette.epf',epf(2,2,8,1,[0,4,3,1],palette))

    prior_revision=wbm(4,1,8,b'\x27\x00\x00\x00\x92\x9b\x00',4,1)
    emit('WBM','.wbm',prior_revision,4,1,[gray(i) for i in (0x27,0x9b,0x9b,0x9b)],
         'WildBug WPX 早期修订版的显式距离回退')
    oldest_revision=wbm(8,1,8,b'\x27\x00\x00\x00\x28\x9b\x81\x80',8,0)
    emit('WBM','.wbm',oldest_revision,8,1,[gray(i) for i in (0x27,0x9b,0x81,0x9b,0x81,0x9b,0x81,0x9b)],
         'WildBug WPX 最早修订版的反极性控制和邻域重排')
    bad_table=reserve(128,{0:b'\x11'})
    reject('wbm_duplicate_huffman_code.wbm',wbm(4,1,8,b'\x27\0\0\0'+bad_table+b'\0',4,2))

    unary=cbg(1,1,1,8,[b'\x01\x01'])
    emit('CompressedBG_MT','.cbg',unary,1,1,[gray(1)],'HuneX 仅一个符号的频率树')
    multibyte=cbg(160,1,1,8,[uleb(160)+b'\x47'*160])
    emit('CompressedBG_MT','.cbg',multibyte,160,1,[gray((71*(i+1))&255) for i in range(160)],
         'HuneX 多字节权重和多字节字面长度')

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
        assert not any(a.get('payloadReader') in OWNERS.values() and not a['error'] for a in assets), assets
    report=out/'图片验收明细.json'
    records=read(report)
    for row in records:
        if row['tag'] in ('MI4','WBM'):
            row['implementation']='ShiinaAndWildBugPictures.cs'
        else:
            row['implementation']='GecHunexCandyPictures.cs'
        row['scope']=row['variant']
    dump(report,records)
    return result


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
