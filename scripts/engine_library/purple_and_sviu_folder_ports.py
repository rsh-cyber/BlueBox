"""Verify Purple and SVIU photos, their image planes and merged alpha."""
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


OWNERS={
    'JBP':'ArcFormats|GameRes.Formats.Sviu.JbpFormat',
    'GBP':'ArcFormats|GameRes.Formats.Sviu.GbpFormat',
    'PB2':'ArcFormats|GameRes.Formats.Purple.Pb2Format',
    'PB3':'ArcFormats|GameRes.Formats.Purple.Pb3Format',
}


def rgba(w,h,pixels):
    image=Image.new('RGBA',(w,h))
    image.putdata(pixels)
    return image


def huffman(frequencies):
    queue=[(frequency,i,{i:()}) for i,frequency in enumerate(frequencies)]
    heapq.heapify(queue)
    node=len(queue)
    while len(queue)>1:
        left,left_id,left_codes=heapq.heappop(queue)
        right,right_id,right_codes=heapq.heappop(queue)
        codes={symbol:(0,*code) for symbol,code in left_codes.items()}
        codes.update({symbol:(1,*code) for symbol,code in right_codes.items()})
        heapq.heappush(queue,(left+right,node,codes))
        node+=1
    return queue[0][2]


def bit_bytes(bits):
    return bytes(sum(bit<<i for i,bit in enumerate(bits[at:at+8])) for at in range(0,len(bits),8))


def bits_msb(value,count):
    return tuple((value>>bit)&1 for bit in range(count-1,-1,-1))


def amplitude(number):
    n=abs(number).bit_length()
    value=number if number>=0 else (1<<n)-1+number
    return n,bits_msb(value,n)


def jbp(odd=False):
    w,h=(21,13) if odd else (13,11)
    dc_coefficients=[72,40,-56,24,32,-32]
    if odd:
        dc_coefficients+=[-16,56,40,-24,-16,24]
    table_dc=[4+(i*29)%13 for i in range(16)]
    table_ac=[3+(i*17)%9 for i in range(16)]
    dc_dictionary=huffman(table_dc)
    ac_dictionary=huffman(table_ac)
    dc_bits=[]
    previous=0
    for value in dc_coefficients:
        category,bits=amplitude(value-previous)
        dc_bits+=(*dc_dictionary[category],*bits)
        previous=value
    ac_bits=[]
    for i in range(len(dc_coefficients)):
        if odd and i%6==0:
            ac_bits+=(*ac_dictionary[4],1,0,0,0)
        elif i%6 in (0,2):
            jump=(0,) if i%6==0 else (1,0)
            ac_bits+=(*ac_dictionary[0],*jump,*ac_dictionary[4],1,0,0,0)
        ac_bits+=ac_dictionary[15]
    dc_wire=bit_bytes(dc_bits)
    ac_wire=bit_bytes(ac_bits)
    quant_y=bytearray([1]*64)
    quant_y[0]=quant_y[1]=quant_y[4]=quant_y[32]=8
    quant_chroma=bytes((8,))+bytes([1]*63)
    base_table=bytes((12,8))+bytes(14)
    header=reserve(36,{0:b'JBP1'+pack(36,0x18000000),16:half(w,h),
                       28:pack(len(dc_wire),len(ac_wire))})
    body=header+pack(*table_dc,*table_ac)+base_table+quant_y+quant_chroma+dc_wire+ac_wire

    high_frequency=[8,-8,-8,8,8,-8,-8,8]
    low_frequency=[11,9,6,2,-3,-7,-10,-11]
    pixels=[]
    for y in range(h):
        for x in range(w):
            mcu=(x//16)*6
            local_x=x%16
            block=2*(y//8)+local_x//8
            yval=dc_coefficients[mcu+block]+128
            if block==0:
                yval+=(low_frequency if odd else high_frequency)[local_x]
            if block==2:
                yval+=high_frequency[y-8]
            cb,cr=dc_coefficients[mcu+4:mcu+6]
            r_shift=(cr*0x166f0)>>16
            g_shift=((cb*0x5810)>>16)+((cr*0xb6c0)>>16)
            b_shift=(cb*0x1c590)>>16
            rgb=[min(255,max(0,v)) for v in (yval+r_shift,yval-g_shift,yval+b_shift)]
            pixels.append((*rgb,255))
    return body,w,h,pixels


def pb2(w,h,kind,depth,body,offset1,offset2):
    key=bytes((23*i+75)&255 for i in range(27))
    plain=bytearray(reserve(32,{0:b'PB2A'+pack(32+len(body)+len(key),1),
                               16:half(kind,w,h,depth),24:pack(offset1,offset2)}))
    for i in range(8,32):
        plain[i]=((plain[i]+key[i-8])&255)^key[24+(i&1)]
    return bytes(plain)+body+key


def pb3(w,h,depth,body,alpha_pos):
    return reserve(0x34,{0:b'PB3B'+pack(0x34+len(body)),28:half(3,w,h,depth),44:pack(alpha_pos)})+body


def gbp(w,h,method,channels,alpha=None,badref=False):
    controls=[]
    data=[]
    count=w*h
    for start,increment in channels:
        distance=0 if method==1 else 0xFEF
        count_code=count-2-3
        token=(distance<<4)|count_code
        controls.append(b'\x20' if not badref else b'\x80')
        data.append(bytes((start,increment))+half(token))
    if alpha is not None:
        controls.append(b'')
        data.append(alpha)
    head_size=20
    control=pack(*(len(part) for part in controls))+b''.join(controls)
    data_off=head_size+len(control)
    raw=pack(*(len(part) for part in data))+b''.join(data)
    key=bytes((19*i+59)&255 for i in range(19))
    head=bytearray(b'GYBP'+pack(head_size,data_off)+half(method,w,h,8*len(controls)))
    for i in range(4,20):
        head[i]=((head[i]+key[i-4])&255)^key[16+(i&1)]
    return bytes(head)+control+raw+key


def build(root):
    cases,invalid=[],[]

    def write(path,data):
        target=root/path
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(data)

    def emit(tag,suffix,data,image,variant):
        key=f'purple_sviu_{len(cases):02d}'
        folder=Path('文件夹')/key
        source=folder/('frame'+suffix)
        canonical=Path('预期像素')/(key+'.png')
        png=BytesIO()
        image.save(png,format='PNG')
        write(source,data)
        write(canonical,png.getvalue())
        cases.append(dict(id=key,tag=tag,owner=OWNERS[tag],source=source.as_posix(),selected=folder.as_posix(),
                          canonical=canonical.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',
                          expectedPixels=sha256(image.tobytes()).hexdigest(),width=image.width,height=image.height,
                          variant=variant,sample='构造文件',origin=None,entries=1,sourceSha256=sha256(data).hexdigest()))

    def reject(name,data):
        path=Path('反例')/name
        write(path,data)
        invalid.append(path)

    photo,w,h,photo_pixels=jbp()
    emit('JBP','.jbp',photo,rgba(w,h,photo_pixels),'JBP1 非对称 DC、水平及垂直 AC、4:2:0 色度与裁切')
    odd,wide,tall,odd_pixels=jbp(odd=True)
    emit('JBP','.jbp',odd,rgba(wide,tall,odd_pixels),'JBP1 奇次 AC、整数舍入及跨宏块 DC 累加')
    reject('jbp_missing_ac.jbp',photo[:-1])
    reject('jbp_bad_frequency.jbp',photo[:36]+pack(0xFFFFFFFF)+photo[40:])
    values=[255]*11+[0]*9+[1+(i*21)%254 for i in range(w*h-20)]
    alpha=bytes((255,11,0,9,*values[20:]))
    wants=rgba(w,h,[(*c[:3],a) for c,a in zip(photo_pixels,values)])
    jbp2=pb2(w,h,4,32,photo+alpha,32+len(photo),0)
    emit('PB2','.pb2',jbp2,wants,'PB2A V4 加密头部、嵌入 JBP 及分离 Alpha 游程')
    reject('pb2_alpha_overrun.pb2',pb2(w,h,4,32,photo+bytes((0,255)),32+len(photo),0))

    w2,h2=10,9
    direct=[((x*17+y*29+15)&255,(x*9+y*21+33)&255,
             (x*39+y*33+13)&255,(x*57+y*11+53)&255) for y in range(h2) for x in range(w2)]
    src=bytes(direct[y*w2+x][channel] for channel in (2,1,0,3)
              for top in range(0,h2,8) for left in range(0,w2,8)
              for y in range(top,min(top+8,h2)) for x in range(left,min(left+8,w2)))
    ctl=bytes((len(src)+7)//8)
    planted=pb2(w2,h2,1,32,ctl+src,32,32+len(ctl))
    emit('PB2','.pb2',planted,rgba(w2,h2,direct),'PB2A V1 平面拆包与 8×8 边缘小块')
    reject('pb2_truncated_key.pb2',planted[:-1])

    masked=pb3(w,h,32,photo+alpha,0x34+len(photo))
    emit('PB3','.pb3',masked,wants,'PB3B V3 嵌入 JBP、对齐行裁切及分离 Alpha')
    plain=pb3(w,h,24,photo,0)
    emit('PB3','.pb3',plain,rgba(w,h,photo_pixels),'PB3B V3 的无 Alpha 图像')
    reject('pb3_malformed_alpha_pos.pb3',masked[:44]+pack(0x38)+masked[48:])
    reject('pb3_bad_inner_key.pb3',plain[:0x34]+b'FAKE'+plain[0x38:])

    planes=((25,13),(199,17),(48,11))
    rgb=[tuple((start+i*inc)&255 for start,inc in planes[::-1]) for i in range(12)]
    gb=gbp(4,3,1,planes)
    emit('GBP','.gbp',gb,rgba(4,3,[(*c,255) for c in rgb]),'GYBP 方法 1 的分离控制位、相对窗口和累加色面')
    gb_alpha=(0,0,129,155,255,255,188,90,17,73,152,244)
    alpha_wire=bytes((0,1,129,155,255,1,188,90,17,73,152,244))
    absolute=gbp(4,3,2,planes,alpha_wire)
    emit('GBP','.gbp',absolute,rgba(4,3,[(*c,a) for c,a in zip(rgb,gb_alpha)]),
         'GYBP 方法 2 绝对字典、尾键及 Alpha 计数')
    reject('gbp_outside_reference.gbp',gbp(4,3,1,planes,badref=True))
    reject('gbp_short_trailer.gbp',absolute[:-2])

    mixed=root/'混合封包'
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
    for stage in ('反例','反例封包'):
        project=out/stage
        run(*cmd,'--extract',root/stage,'--output',project,'--rules-only','--no-compose')
        assets=lines(project/'assets.jsonl')
        assert not any(a.get('payloadReader') in OWNERS.values() and not a['error'] for a in assets),assets
    report=out/'图片验收明细.json'
    records=read(report)
    for row in records:
        row['implementation']='JbpRaster.cs' if row['tag']=='JBP' else 'PurpleAndSviuImages.cs'
        row['scope']=row['variant']
    dump(report,records)
    return result


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
