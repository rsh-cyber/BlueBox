"""Compare PT1, ELG, DRG and ADPack raster codecs through folder and ZIP workflows."""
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
    'PT1': 'ArcFormats|GameRes.Formats.Ffa.Pt1Format',
    'ELG': 'ArcFormats|GameRes.Formats.Lucifen.ElgFormat',
    'DRG': 'ArcFormats|GameRes.Formats.Ikura.DrgFormat',
    'ED8': 'ArcFormats|GameRes.Formats.AdPack.Ed8Format',
    'EDT': 'ArcFormats|GameRes.Formats.AdPack.EdtFormat',
}


def rgba(width, height, pixels):
    image = Image.new('RGBA', (width, height))
    image.putdata(pixels)
    return image


def bgr(color):
    return bytes(color[:3][::-1])


def opaque(color):
    return (*color[:3],255)


def from565(word):
    r,g,b = (word>>11)&31,(word>>5)&63,word&31
    return ((r<<3)|(r>>2),(g<<2)|(g>>4),(b<<3)|(b>>2),255)


class BitWriter:
    """Most-significant bits first per field, least-significant first in each wire byte."""
    def __init__(self):
        self.bits = []

    def put(self, value, count):
        self.bits.extend((value>>bit)&1 for bit in range(count-1,-1,-1))
        return self

    def single(self, *bits):
        self.bits.extend(bits)
        return self

    def gamma(self, value):
        bits = value.bit_length()-1
        return self.single(*([1]*bits),0).put(value-(1<<bits),bits)

    def finish(self):
        return bytes(sum(bit<<i for i,bit in enumerate(self.bits[at:at+8]))
                     for at in range(0,len(self.bits),8))


def pt1(width,height,version,offset,tokens):
    """Use positive literal bytes and explicit dictionary (slot,length) pairs."""
    body = bytearray()
    for at in range(0,len(tokens),8):
        group = tokens[at:at+8]
        body.append(sum(int(isinstance(token,int))<<i for i,token in enumerate(group)))
        for token in group:
            if isinstance(token,int):
                body.append(token)
            else:
                slot,length = token
                body += bytes((slot&255,((slot>>8)<<4) | (length-3)))
    return struct.pack('<8i',version,-1,*offset,width,height,len(body),width*height*3) + body


def elg(width,height,bpp,mode,offset,body):
    dim = half(width,height)
    position = struct.pack('<hh',*offset)
    if mode == 1:
        raw = b'ELG\x01' + bytes((bpp,)) + position + dim
    elif mode == 2:
        raw = b'ELG\x02' + bytes((bpp,)) + dim + position
    else:
        raw = b'ELG' + bytes((bpp,)) + dim
    return raw + body


def build(root):
    cases, invalid = [], []

    def write(path,data):
        target = root / path
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(data)

    def emit(tag,suffix,data,image,variant,offset=None):
        key = f'legacy_codec_{len(cases):02d}'
        directory = Path('文件夹') / key
        source = directory / ('frame'+suffix)
        canonical = Path('预期像素') / (key+'.png')
        png = BytesIO()
        image.save(png,format='PNG')
        write(source,data)
        write(canonical,png.getvalue())
        case = dict(id=key,tag=tag,owner=OWNERS[tag],selected=directory.as_posix(),
                    source=source.as_posix(),canonical=canonical.as_posix(),
                    canonicalOwner='GameRes|GameRes.PngFormat',expectedPixels=sha256(image.tobytes()).hexdigest(),
                    width=image.width,height=image.height,variant=variant,sourceSha256=sha256(data).hexdigest(),
                    entries=1,sample='构造文件',origin=None)
        if offset is not None:
            case['expectedOffset'] = list(offset)
        cases.append(case)

    def reject(name,data):
        path = Path('反例') / name
        invalid.append(path)
        write(path,data)

    rgb = [(18+17*i,(83+13*i)%255,(153-11*i)%255,255) for i in range(9)]
    pt_colors = [(0x22,0x22,0x22,255),*rgb[:7]]
    pt0 = pt1(4,2,0,(-3,11),[(0x22*13,3),*b''.join(bgr(p) for p in rgb[:7])])
    emit('PT1','.pt1',pt0,rgba(4,2,pt_colors),'FFA V0 字面 BGR、预置字典回引及原偏移',(-3,11))
    grey = [0x53,0x53,0x53,16,71,128,219,250]
    pt_gray = pt1(4,2,1,(12,-4),[(0x53*13,3),*grey[3:]])
    emit('PT1','.pt1',pt_gray,rgba(4,2,[(v,v,v,255) for v in grey]),'FFA V1 灰阶字面量及预置字典回引',(12,-4))
    reject('pt1_bad_expanded_size.pt1',pt0[:28]+pack(3)+pt0[32:])
    reject('pt1_truncated_dictionary_code.pt1',pt_gray[:-1])

    palette = [((i*23+5)&255,(i*7+61)&255,(i*19+13)&255,255) for i in range(256)]
    palette_stream = b'\x23\xdf' + b''.join(bgr(p)+b'\x53' for p in palette) + b'\xff'
    ix = b'\x03\x00\x11\x31\x43\x40\x51\xe3\xc0\xff'
    elg8 = elg(5,2,8,1,(-7,19),palette_stream+ix)
    emit('ELG','.elg',elg8,rgba(5,2,[palette[i] for i in (0,17,49,67,81,81,81,49,67,67)]),
         'Lucifen 8 位索引、扩展字面色盘、重复和后向引用',(-7,19))
    a,b,c,d = rgb[:4]
    color_stream = b'\x02' + bgr(a)+bgr(b)+bgr(c) + b'\x41'+bgr(d) + b'\x81\x04\xd0\xe0\xf0\xb1\xff'
    pixels = [a,b,c,d,d,d,a,b,d,d,b,d]
    elg24 = elg(4,3,24,0,(0,0),color_stream)
    emit('ELG','.elg',elg24,rgba(4,3,pixels),'Lucifen BGR、逐像素及跨行引用',(0,0))
    alpha = bytes([5,50,100,125,192,192,192,192,192,50,192,192])
    alpha_stream = b'\x03'+alpha[:4]+b'\x40\xc0\x80\x00\xc7\xe3\xff'
    extra = b'\x01' + pack(7) + b'xyz' + b'\0'
    elg32 = elg(4,3,32,2,(13,-22),extra+color_stream+alpha_stream)
    emit('ELG','.elg',elg32,rgba(4,3,[(*p[:3],a) for p,a in zip(pixels,alpha)]),
         'Lucifen 独立 Alpha 游程、类型 2 扩展块和偏移',(13,-22))
    reject('elg_type2_block.elg',elg32[:14]+pack(3)+elg32[18:])
    reject('elg_short_palette.elg',elg8[:35])
    reject('elg_missing_alpha_end.elg',elg32[:-1])

    ax,bx,cx,dx,ex,fx,gx,hx = [bgr(c) for c in rgb[:8]]
    drg_stream = (b'\x09'+ax+bx+cx+dx+ex+b'\x00\x02\x01\x02\x03\x02\x02'+half(7)+
                  b'\x03\x05\x04'+half(11)+b'\x07'+fx+gx+hx)
    drg_raw = b''.join([ax,bx,cx,dx,ex,ex,ex,ex,ex,cx,dx,ex,bx,fx,gx,hx])
    drg_rgb = [(*drg_raw[y*16+x*3:y*16+x*3+3][::-1],255) for y in range(3) for x in range(5)]
    drg_head = half(5,3)
    for sign,desc,suffix in ((b'FULL','FULL','.drg'),(b'TRUE','TRUE','.dgd')):
        drg24 = bytes(b^255 for b in sign)+drg_head+drg_stream
        emit('DRG',suffix,drg24,rgba(5,3,drg_rgb),desc+' BGR 与带填充的行布局、五种回引')
    words = [0xFFFF,0x1B75,0x8ED9,0xF800,0x07E0,0x001F]
    raw_high = half(*words[:3],0x0033,*words[3:],0x5dc3)
    drg16 = bytes(b^255 for b in b'HIGH')+half(3,2)+b'\x0a'+raw_high
    emit('DRG','.dgd',drg16,rgba(3,2,[from565(v) for v in words]),'HIGH BGR565、行对齐和尾字节截取')
    reject('drg_illegal_initial_reference.drg',drg24[:8]+b'\x03\x01'+drg24[8:])
    reject('drg_truncated_final_literal.drg',drg24[:-1])

    bits = BitWriter().put(2,8).single(1).put(6,8).single(0,0,0).gamma(2).single(0,1).gamma(2)
    bits.single(0,1).put(31,8).single(1).put(8,8)
    ed8_stream = bits.finish()
    ed8_head = reserve(26,{0:b'.8Bit\x8d\x5d\x8c\xcb\0',14:half(4,2),18:pack(64,len(ed8_stream))})
    ed8 = ed8_head + b''.join(bgr(p) for p in palette[:64]) + ed8_stream
    emit('ED8','.ed8',ed8,rgba(4,2,[palette[i] for i in (2,6,6,6,2,6,31,8)]),
         '活动软体索引字面量、左右和跨行引用、重复引用结束')
    reject('ed8_short_bits.ed8',ed8[:-1])
    reject('ed8_bad_palette.ed8',ed8[:18]+pack(257)+ed8[22:])

    a,b,c = ((14,25,36,255),(18,111,62,255),(172,51,27,255))
    u = (17,111,64,255)
    bits = BitWriter().single(0,1,1,0,1,1,1,0,1,0,0)
    bits.single(1,0).put(31,5).gamma(2)
    bits.single(1,0).put(24,5).gamma(2)
    bits.single(1,1,1).put(0,2).single(0,0,0,0,1,1,0,0,0,0)
    edt_stream = bits.finish()
    extra = bgr(a)+bgr(b)+bgr(c)
    edt_head = reserve(34,{0:b'.TRUE\x8d\x5d\x8c\xcb\0',14:half(5,2),26:pack(len(edt_stream),len(extra))})
    edt = edt_head+edt_stream+extra
    emit('EDT','.edt',edt,rgba(5,2,[a,b,u,u,u,a,b,u,c,c]),
         '活动软体 BGR 分离字面量、差分、表索引和跨行游程')
    reject('edt_bad_stream_length.edt',edt[:26]+pack(len(edt_stream)+1)+edt[30:])
    reject('edt_short_extra.edt',edt[:-1])

    mixed = root / '混合封包'
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/'pictures.zip','w',zipfile.ZIP_DEFLATED) as archive:
        for c in cases:
            src=root/c['source']
            archive.write(src,c['id']+'/'+src.name)
    badzip=root/'反例封包'
    badzip.mkdir(exist_ok=True)
    with zipfile.ZipFile(badzip/'invalid.zip','w',zipfile.ZIP_DEFLATED) as archive:
        for path in invalid:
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
        row['implementation']='LegacyRasterCodecs.cs'
        row['scope']=row['variant']
    dump(detail,report)
    return result


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
