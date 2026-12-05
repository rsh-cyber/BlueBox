"""Exercise AliceSoft, Circus, Artemis, ISM and Eushully picture layouts."""
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import struct
import sys
import zipfile
import zlib

from PIL import Image

from legacy_archive_folder_ports import lzss, pack, reserve
from legacy_audio_folder_ports import half
from picture_folder_ports import verify as verify_pictures
from verify_audio_folder_ports import dump, lines, read, run


OWNERS={
    'DCF':'ArcFormats|GameRes.Formats.AliceSoft.DcfFormat',
    'CRXD':'ArcFormats|GameRes.Formats.Circus.CrxdFormat',
    'IPT':'ArcExtra|GameRes.Formats.Artemis.IptFormat',
    'ISG':'ArcFormats|GameRes.Formats.ISM.IsgFormat',
    'AGF':'ArcFormats|GameRes.Formats.Eushully.AgfFormat',
}


def colors(width,height,seed=0):
    return [((x*19+y*32+71+seed)&255,(x*73+y*14+111+seed)&255,
             (x*33+y*37+12+seed)&255,(x*10+y*41+34+seed)&255)
            for y in range(height) for x in range(width)]


def rgba(w,h,pixels):
    image=Image.new('RGBA',(w,h))
    image.putdata(pixels)
    return image


def png(image):
    out=BytesIO()
    image.save(out,format='PNG')
    return out.getvalue()


def bgr(c):
    return bytes(c[:3][::-1])


def bgra(c):
    return bgr(c)+bytes((c[3],))


def solid(c):
    return (*c[:3],255)


def qnt(w,h,pixels,alpha):
    pw=(w+1)&~1
    ph=(h+1)&~1
    planes=bytearray(pw*ph*3)
    a=bytearray(pw*h)
    bgra_pixels=[bgra(p) for p in pixels]
    for y in range(h):
        for x in range(w):
            index=y*w+x
            for ch in range(4 if alpha else 3):
                value=bgra_pixels[index][ch]
                if x or y:
                    left=bgra_pixels[index-1][ch] if x else 0
                    top=bgra_pixels[index-w][ch] if y else 0
                    value=((left+top)//2 if x and y else left+top)-value
                if ch<3:
                    planes[ch*pw*ph+(y//2)*2*pw+x*2+y%2]=value&255
                else:
                    a[y*pw+x]=value&255
    rgb=zlib.compress(planes)
    alp=zlib.compress(a) if alpha else b''
    return reserve(48,{0:b'QNT\0',16:pack(w,h,24),32:pack(len(rgb),len(alp))})+rgb+alp


def dcf(name,w,h,canvas,sections):
    stem=name.encode('cp932')
    shift=(len(stem)%7)+1
    obfuscated=bytes(((b>>shift)|(b<<(8-shift)))&255 for b in stem)
    outer=b'pcf ' if canvas else b'dcf '
    head=outer+pack(20+len(stem),1,w,h,32,len(stem))+obfuscated
    return head+b''.join(tag+pack(len(body))+body for tag,body in sections)


def crx(w,h,x,y,depth,pixels):
    unit=depth//8
    flat=[bgra(c) if unit==4 else bgr(c) for c in pixels]
    raw=bytearray()
    for start in range(0,len(flat),w):
        raw.append(0)
        prev=bytes(unit)
        for color in flat[start:start+w]:
            raw.extend((n-p)&255 for n,p in zip(color,prev))
            prev=color
    return b'CRXG'+struct.pack('<hh6H',x,y,w,h,2,0,int(unit==4),1)+zlib.compress(raw)


def make_agf(width,height,depth,kind,palette,raster,*,signature=b'ACGF',compress_header=False,
             compress_pixels=False,alpha=None,compress_alpha=False):
    header=reserve(56,{0:b'BM',20:pack(width,height),30:half(depth)})
    if palette:
        header+=b''.join(bgra(c) for c in palette)
    meta=lzss(header) if compress_header else header
    bitmap=lzss(raster) if compress_pixels else raster
    outer=signature+pack(kind,0,len(header),0,len(meta))
    data=outer+meta+b'ACBF'+pack(len(raster),len(bitmap))+bitmap
    if alpha:
        alpha_wire=lzss(alpha) if compress_alpha else alpha
        data+=reserve(36,{0:b'ACIF',28:pack(len(alpha),len(alpha_wire))})+alpha_wire
    return data


def build(root):
    cases,negative=[],[]

    def write(path,data):
        target=root/path
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(data)

    def emit(tag,suffix,data,image,variant,*,companions=(),offset=None,nested=True,name='frame'):
        key=f'descriptor_{len(cases):02d}'
        directory=Path('文件夹')/key
        source=directory/(name+suffix)
        canonical=Path('预期像素')/(key+'.png')
        write(source,data)
        write(canonical,png(image))
        deps=[]
        for fname,body in companions:
            write(directory/fname,body)
            deps.append(dict(path=fname,sha256=sha256(body).hexdigest().upper()))
        case=dict(id=key,tag=tag,owner=OWNERS[tag],selected=directory.as_posix(),source=source.as_posix(),
                  canonical=canonical.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',
                  expectedPixels=sha256(image.tobytes()).hexdigest(),width=image.width,height=image.height,
                  variant=variant,sourceSha256=sha256(data).hexdigest(),sample='构造文件',origin=None,
                  entries=1+len(deps),nested=nested)
        if deps:
            case['expectedCompanions']=deps
        if offset is not None:
            case['expectedOffset']=list(offset)
        cases.append(case)

    def reject(name,data):
        path=Path('反例')/name
        negative.append(path)
        write(path,data)

    pixel=colors(5,3)
    leaf=qnt(5,3,pixel,True)
    embedded=dcf('unused',5,3,False,((b'dcgd',leaf),))
    emit('DCF','.dcf',embedded,rgba(5,3,pixel),'嵌入 QNT、独立 Alpha 和旋转名称字段')
    patch=colors(3,2,5)
    overlay=qnt(3,2,patch,True)
    placed=dcf('missing',6,4,True,((b'ptdl',pack(2,1)),(b'pcgd',overlay)))
    pixels=[(0,0,0,0)]*24
    for y in range(2):
        pixels[(y+1)*6+2:(y+1)*6+5]=patch[y*3:y*3+3]
    emit('DCF','.pcf',placed,rgba(6,4,pixels),'PCF 局部 QNT 与空画布偏移')
    base=colors(32,16,62)
    patches=colors(32,16,11)
    base_wire=qnt(32,16,base,False)
    mask=pack(2)+b'\x00\x01'
    indexed=dcf('background',32,16,False,((b'dfdl',pack(len(mask))+zlib.compress(mask)),
            (b'dcgd',qnt(32,16,patches,True))))
    combined=[p if i%32<16 else solid(base[i]) for i,p in enumerate(patches)]
    emit('DCF','.dcf',indexed,rgba(32,16,combined),'DCF 底图 QNT 及 16 像素块遮罩',
         companions=(('background.qnt',base_wire),),nested=False)
    reject('dcf_short_chunk.dcf',embedded[:-3])
    reject('pcf_canvas_overrun.pcf',placed[:43]+pack(99)+placed[47:])

    for depth in (24,32):
        image=colors(5,4,83)
        diff=colors(4,3,179)
        base_wire=crx(5,4,8,-3,depth,image)
        delta=crx(4,3,6,-2,depth,diff)
        body=b'CRXD'+bytes(8)+b'base.crx'.ljust(20,b'\0')+delta
        expect=[solid(p) if depth==24 else p for p in image]
        for y in range(3):
            for x in range(2,4):
                d=diff[y*4+x]
                i=(y+1)*5+x-2
                old=expect[i]
                expect[i]=(*((a+b)&255 for a,b in zip(old[:3],d[:3])),
                           255 if depth==24 else (old[3]-d[3])&255)
        emit('CRXD','.crx',body,rgba(5,4,expect),'同目录 CRXG 底图、异位交集裁切'+('和 Alpha 减法' if depth==32 else ''),
             companions=(('base.crx',base_wire),),offset=(8,-3),nested=False)
    reject('crxd_missing_base.crx',body)
    reject('crxd_wrong_payload.crx',body[:32]+b'NOPE'+body[36:])

    tile_a=[(140,50,212,255),(181,61,20,59),(255,30,78,0),(1,100,135,91)]
    tile_b=[(29,121,81,80),(123,17,140,200),(14,85,255,254),(57,36,77,45)]
    tile_sources=(('left.png',png(rgba(2,2,tile_a))),('right.png',png(rgba(2,2,tile_b))))
    ipt_cut=b'ipt={mode="cut",base={"unused",w=4,h=3,x=5,y=2},{id=1,file="left",x=0,y=0},{id=2,file="right",x=1,y=0},}'
    cut=[(0,0,0,0)]*12
    for tile,tx in ((tile_a,0),(tile_b,1)):
        for y in range(2):
            for x in range(2):
                src=tile[y*2+x]
                d=y*4+x+tx
                dst=cut[d]
                a=src[3]
                if a:
                    cut[d]=src if a==255 or not dst[3] else (*((s*a+b*(255-a))//255
                                for s,b in zip(src[:3],dst[:3])),a)
    emit('IPT','.ipt',ipt_cut,rgba(4,3,cut),'Artemis cut 拼图、透明重叠及画布偏移',
         companions=tile_sources,offset=(5,2),nested=False)
    background=[solid(c) for c in colors(5,4,17)]
    mix=background[:]
    for y in range(2):
        for x in range(2):
            i=(y+1)*5+x+2
            src=tile_b[y*2+x]
            alpha=src[3]
            mix[i]=(*( (s*alpha+b*(255-alpha))//255 for s,b in zip(src[:3],mix[i][:3])),255)
    ipt_diff=b'ipt={base={"bg",w=5,h=4,x=4,y=8},mode="diff",{id=3,file="right",x=2,y=1}}'
    emit('IPT','.ipt',ipt_diff,rgba(5,4,mix),'Artemis diff 底图 PNG 和局部有色透明片',
         companions=(('bg.png',png(rgba(5,4,background))),tile_sources[1]),offset=(4,8),nested=False)
    reject('ipt_missing_tiles.ipt',ipt_cut)
    reject('ipt_parent_escape.ipt',ipt_cut.replace(b'"left"',b'"../left"'))

    palette=[((i*19+6)&255,(i*23+71)&255,(i*97+37)&255,255) for i in range(256)]
    pal=b''.join(bgra(c) for c in palette)

    def isg(kind,w,h,wire):
        return reserve(48,{0:b'ISM IMAGEFILE\0',16:bytes((kind,))+pack(len(wire),w*h),29:half(w,h)})+pal+wire

    rle=isg(0x10,5,2,bytes((0x24,5,7,13,1,9,22,31,1)))
    indices=[9,22,31,31,31,5,7,13,13,13]
    emit('ISG','.isg',rle,rgba(5,2,[palette[i] for i in indices]),'ISM 0x10 控制位、重复索引及倒序行')
    dictionary=isg(0x21,4,2,bytes((0x10,33,142,87,0x07,0xf7,65,73)))
    indices=[142,87,65,73,33,142,87,33]
    emit('ISG','.isg',dictionary,rgba(4,2,[palette[i] for i in indices]),'ISM 0x21 11 位字典及反向控制位')
    reject('isg_short_ref.isg',dictionary[:-1])
    reject('isg_invalid_flag.isg',rle[:16]+b'\x49'+rle[17:])

    w,h=3,2
    source=[solid(c) for c in colors(w,h)]
    stored=b''.join(b''.join(bgr(c) for c in source[y*w:y*w+w])+b'\x13\x68\xaa' for y in range(h-1,-1,-1))
    agf=make_agf(w,h,24,1,None,stored,compress_pixels=True)
    emit('AGF','.agf',agf,rgba(w,h,source),'ACGF 类型 1、LZSS BGR 与行填充')
    w,h=5,3
    indices=[i*13%256 for i in range(w*h)]
    stored=b''.join(bytes(indices[y*w:y*w+w])+b'\0\x24\x19' for y in range(h-1,-1,-1))
    alpha=bytes(i*12%256 for i in range(w*h))
    indexed_agf=make_agf(w,h,8,2,palette,stored,signature=bytes(4),compress_header=True,
                          alpha=alpha,compress_alpha=True)
    emit('AGF','.agf',indexed_agf,rgba(w,h,[(*palette[index][:3],a) for index,a in zip(indices,alpha)]),
         'Eushully 无签名变体、压缩 8 位色表和 ACIF Alpha')
    w,h=6,2
    flat=[3,1,8,9,2,5,6,7,1,3,11,14]
    stored=b''.join(bytes(flat[y*w+x]<<4|flat[y*w+x+1] for x in range(0,w,2))+b'\xaa'
                    for y in range(h-1,-1,-1))
    no_alpha=make_agf(w,h,4,2,palette,stored)
    emit('AGF','.agf',no_alpha,rgba(w,h,[palette[i] for i in flat]),'Eushully 4 位索引与类型 2 无 Alpha 回落')
    reject('agf_short_bitmap.agf',agf[:-1])
    reject('agf_short_alpha.agf',indexed_agf[:-1])

    mixed=root/'混合封包'
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/'pictures.zip','w',zipfile.ZIP_DEFLATED) as archive:
        for c in cases:
            if c['nested']:
                src=root/c['source']
                archive.write(src,c['id']+'/'+src.name)
    badzip=root/'反例封包'
    badzip.mkdir(exist_ok=True)
    with zipfile.ZipFile(badzip/'invalid.zip','w',zipfile.ZIP_DEFLATED) as archive:
        for path in negative:
            archive.write(root/path,path.name)
    assert set(OWNERS)=={c['tag'] for c in cases}
    dump(root/'图片样本.json',cases)


def verify(root,out,cmd):
    result=verify_pictures(root,out,cmd)
    for folder in ('反例','反例封包'):
        project=out/folder
        run(*cmd,'--extract',root/folder,'--output',project,'--rules-only','--no-compose')
        assets=lines(project/'assets.jsonl')
        assert not any(a.get('payloadReader') in OWNERS.values() and not a['error'] for a in assets),assets
    detail=out/'图片验收明细.json'
    report=read(detail)
    for row in report:
        row['implementation']='ArtemisDescriptorImages.cs' if row['tag']=='IPT' else 'DescriptorRasterImages.cs'
        row['scope']=row['variant']
        row['packaged']=row['nested']
    dump(detail,report)
    return result


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
