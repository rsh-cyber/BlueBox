"""Pixel-checked DGC, GSA, KTool, and BPA records."""
from pathlib import Path
import hashlib
import struct
import sys
import zipfile

from PIL import Image

from fairytale_and_aqua_folder_ports import make_voice
from picture_folder_ports import verify
from pinky_mnp_mask_folder_ports import dac_archive
from verify_audio_folder_ports import dump, lines, read, run


def u16(value):
    return struct.pack('<H',value&65535)


def rgb_matrix(width,height,seed=0):
    return [(23+(x*17+y*5+seed)%233,35+(x*9+y*21+seed)%217,(y*19+x*17+seed)%256,255)
            for y in range(height) for x in range(width)]


def image(w,h,colors):
    result=Image.new('RGBA',(w,h))
    result.putdata(colors)
    return result


def flat(pixels):
    return bytes(v for r,g,b,a in pixels for v in (b,g,r))


def write_row(data):
    return u16(len(data))+data


def dgc(mode, alpha):
    w,h=12,4
    c1,c2,c3=rgb_matrix(3,1,33)
    palette=rgb_matrix(17,18,47)
    a=rgb_matrix(w,1)
    b=[c1]*3+[c1]*4+rgb_matrix(5,1,12)
    c=b.copy()
    d=c[:4]+[c3]*8
    if mode=='none':
        data=u16(0)+flat(a)
        data+=write_row(u16(0x4003)+flat([c1])+u16((-3<<6)|3)+u16(5)+flat(b[-5:]))
        data+=u16(-1)
        data+=write_row(u16((-12<<6)|3)+u16(0x4008)+flat([c3]))
        matrix=[a,b,c,d]
        maximum=0
    elif mode=='small':
        small=palette[:8]
        data=bytes((len(small)-1,))+flat(small)
        a0=[0,1,2,3,4,5,6,7,6,5,4,3]
        literals=[1,4,2,6,5,0]
        b0=[4]*2+literals+literals[1:5]
        data+=u16(0)+bytes(a0)
        data+=write_row(bytes((2,4,0,4,*literals,0,((-5<<6)>>8)&255,(-5<<6)&255)))
        data+=u16(-1)
        data+=u16(0)+bytes([7,6]*6)
        matrix=[[small[n] for n in row] for row in (a0,b0,b0,[7,6]*6)]
        maximum=8
    else:
        big=palette[:300]
        small=palette[:6]
        literal=[1,2,3]
        a1=list(range(281,281+w))
        b1=[270]*3+literal+[270]*3+literal
        data=u16(len(big)-1)+flat(big)+u16(2)
        data+=u16(0)+b''.join(u16(n) for n in a1)
        data+=write_row(u16(0x4003)+u16(270)+u16(0x2003)+bytes(literal)+u16((-6<<6)|4))
        data+=u16(len(small)-1)+flat(small)+u16(4)
        data+=u16(0)+bytes([2,5]*6)+u16(-1)
        matrix=[[big[n] for n in a1],[big[n] for n in b1],
                [small[n] for n in [2,5]*6],[small[n] for n in [2,5]*6]]
        maximum=305
    if alpha:
        aa=[31+i*11 for i in range(w)]
        changes=[71,224,122,30,96]
        bb=[129]*3+changes+changes[:4]
        dd=[222,0,0,255]*3
        data+=u16(0)+bytes(aa)
        data+=write_row(bytes((3,129,0,3,*changes,0,((-5<<6)>>8)&255,(-5<<6)&255)))
        data+=u16(-1)
        data+=u16(0)+bytes(dd)
        matrices=zip(matrix,(aa,bb,bb,dd))
        result=[(*p[:3],aval) for colors,alphas in matrices for p,aval in zip(colors,alphas)]
    else:
        result=[p for line in matrix for p in line]
    flags=(0x4000000 if alpha else 0)|(0x2000000|maximum if maximum else 0)
    return b'DGC\0'+struct.pack('<IHH',flags,w,h)+data,image(w,h,result)


def lsb_wire(fields):
    bits=[(n>>shift)&1 for n,count in fields for shift in range(count)]
    bits.extend([0]*(-len(bits)%8))
    return bytes(sum(bits[i+j]<<j for j in range(8)) for i in range(0,len(bits),8))


def gsa(type_code,w,h):
    pitch=(w+1)//2*2
    rows=(h+1)//2*2
    channels=3 if type_code%128==3 else 4
    planes=[]
    fields=[]
    for plane in ([3,0,1,2] if channels==4 else [0,1,2]):
        values=[0]*(pitch*rows)
        for y in range(0,h,2):
            for x in range(0,w,2):
                if x==0:
                    command=5+(plane+y//2)%3 if y==0 else 4
                else:
                    command=(x//2+plane+2*y)%8
                    if command==4 and y==0:command=7
                fields.append((command,3))
                bits=command+1 if command>4 else command
                for yy,xx in ((y,x),(y,x+1),(y+1,x),(y+1,x+1)):
                    pos=yy*pitch+xx
                    code=((33*yy+19*xx+9*plane+5)&((1<<bits)-1))
                    fields.append((code,bits))
                    prediction=values[pos-2*pitch] if command==4 else values[pos-2] if command<4 else 0
                    delta={2:-1,3:-3,4:-7}.get(command,0)
                    values[pos]=(prediction+delta+code)&255
        planes.append(values)
    if channels==4:
        a,b,g,r=planes
    else:
        b,g,r=planes
        a=[255]*(pitch*rows)
    if type_code&128:
        b,g,r=[(v<<3)&255 for v in b],[(v<<2)&255 for v in g],[(v<<2)&255 for v in r]
    rgba=[(r[i],g[i],b[i],a[i]) for y in range(h-1,-1,-1) for i in range(y*pitch,y*pitch+w)]
    header=bytearray(216)
    offset=(-7,21)
    struct.pack_into('<I',header,0,0x4d428e8c)
    struct.pack_into('<5i',header,192,type_code,w,h,*offset)
    return header+lsb_wire(fields),image(w,h,rgba),offset


def rle_planes(data,mode):
    wire=bytearray()
    for n in range(mode):
        seq=data[n::mode]
        while seq:
            if len(seq)>=3 and len(set(seq[:3]))==1:
                count=3
                while count<min(127,len(seq)) and seq[count]==seq[0]:
                    count+=1
                wire.extend((count,seq[0]))
            else:
                count=min(125,len(seq))
                wire.append((-count)&255)
                wire.extend(seq[:count])
            seq=seq[count:]
        wire.append(0)
    return bytes(wire)


def msb_wire(fields):
    wire=''.join(fields)
    wire+='0'*(-len(wire)%8)
    return bytes(int(wire[i:i+8],2) for i in range(0,len(wire),8))


def ktool(depth,mode):
    w,h=13,6
    layout=rgb_matrix(w,h)
    bpp=depth//8
    if mode==16:
        data=bytes((3,0,9,9,3,3,0,9))*(w*h*bpp//8)+bytes((3,0,9,9,3,3,0,9))[:w*h*bpp%8]
        weights=bytearray(256)
        weights[3]=8; weights[9]=10
        wire=rle_planes(weights,1)+msb_wire([{0:'00',3:'01',9:'1'}[b] for b in data])
    else:
        if mode==3 and depth==24:
            layout=[(49,65,78,255)]*6+layout[6:]
        if depth==32:
            layout=[(*p[:3],23+(i*17)%232) for i,p in enumerate(layout)]
        data=flat(layout) if depth==32 else bytes(v for p in layout for v in p[:3])
        if depth==32:
            data=bytes(v for r,g,b,a in layout for v in (b,g,r,a))
        wire=rle_planes(data,mode) if mode else data
    if depth==24:
        result=[(*data[i:i+3],255) for i in range(0,len(data),3)]
    else:
        result=[(r,g,b,a) for b,g,r,a in zip(data[0::4],data[1::4],data[2::4],data[3::4])]
    at=24
    first=bytearray(24)
    first[:8]=b'ktool210'
    struct.pack_into('<I',first,8,1)
    struct.pack_into('<I',first,16,at|(0x80000000 if depth==32 else 0))
    second=bytearray(32)
    struct.pack_into('<IIHHIHHH',second,0,len(data),len(wire),mode,16,0xb29ea4 if depth==32 else 0x973768,w,h,depth)
    return first+second+wire,image(w,h,result)


def liddell(depth):
    w,h=(36,4) if depth==4 else (35,4)
    pitch=(w+3)//4*4
    data=bytearray()
    images=[]
    for c in range(depth):
        channel=[]
        for y in range(h):
            v=1+5*c+7*y
            if y%2==0:
                first=[(v+7*n)%72 for n in range(16)]
                second=[(v+3*n)%82 for n in range(16)]
                mask=0x46b1
                replacement=v+2
                data.append(0x2c)
                data.extend(first)
                data.extend(u16(mask))
                data.append(replacement)
                data.extend(x for n,x in enumerate(second) if not mask&(0x8000>>n))
                second=[replacement if mask&(0x8000>>n) else x for n,x in enumerate(second)]
                data.extend(msb_wire([f'111{v+3:08b}','10','0',f'111{v+4:08b}']))
                data.append(0)
                channel+=first+second+[v+3,replacement,replacement,v+4]
            else:
                data.extend((0x54,v,16,v+1,16,v+2,4))
                channel+=[v]*16+[v+1]*16+[v+2]*4
        if depth>1:data.append(0)
        images.append(channel)
    palette=[((i*3)%256,(i*7)%256,(i*11)%256,255) for i in range(96)]
    ancillary=bytes(v for p in palette for v in p[:3]) if depth==1 else b''
    header=bytearray(17)
    header[:5]=b'-BPA-'
    struct.pack_into('<5H',header,6,w,h,len(palette) if depth==1 else 0,17 if depth==1 else 0,17+len(ancillary))
    header[16]=depth
    if depth==1:
        result=[palette[images[0][y*pitch+x]] for y in range(h) for x in range(w)]
    else:
        result=[]
        for y in range(h):
            for x in range(w):
                values=[plane[y*pitch+x] for plane in images]
                b,g,r=values[:3]
                a=values[3] if depth==4 else 255
                result.append((r,g,b,a))
    return header+ancillary+data,image(w,h,result)


def create(root,profile):
    root.mkdir(exist_ok=True,parents=True)
    manifest=[]
    readers=read(root.parent/'图像第四十一批类型.json')
    def add(tag,name,wire,im,variant,offset=None):
        c=f'case{len(manifest)+1:03d}'
        folder=Path('文件夹')/c
        source=folder/name
        expected=Path('凭据')/(c+'.png')
        (root/folder).mkdir(exist_ok=True,parents=True)
        (root/expected.parent).mkdir(exist_ok=True,parents=True)
        (root/source).write_bytes(wire)
        im.save(root/expected)
        row=dict(id=c,tag=tag,owner=readers[tag],source=source.as_posix(),selected=folder.as_posix(),
            canonical=expected.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',sample='构造文件',
            variant=variant,sourceSha256=hashlib.sha256(wire).hexdigest(),entries=1,
            expectedPixels=hashlib.sha256(im.tobytes()).hexdigest(),width=im.width,height=im.height,
            expectedCategory='其他图像')
        if offset is not None:row['expectedOffset']=offset
        manifest.append(row)

    for mode,alpha in (('none',False),('none',True),('small',True),('large',False)):
        add('DGC','tile.dgc',*dgc(mode,alpha),f'{mode} 型调色索引，透明通道 {alpha}，原样、重复和复制行')
    for mode,w,h in ((3,19,5),(4,18,7),(131,18,6),(132,18,6)):
        encoded,im,offset=gsa(mode,w,h)
        add('GSA','tile.gsa',encoded,im,f'模式 {mode}，两行两列预测和底起行序',offset)
    for depth,mode in ((24,0),(32,0),(24,1),(32,2),(24,3),(32,4),(24,16)):
        add('CGD/KTOOL','tile.cgd',*ktool(depth,mode),f'{depth} 位色与压缩模式 {mode}')
    for depth in (1,3,4):
        add('BPA','tile.bpa',*liddell(depth),f'{depth*8} 位色，字面、游程、位图掩码和像素表')

    mixed=root/'混合封包'
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/'pictures.zip','w',zipfile.ZIP_DEFLATED) as f:
        for row in manifest:
            src=root/row['source']
            f.write(src,row['id']+'/'+src.name)
    bad=root/'反例'
    bad.mkdir(exist_ok=True)
    (bad/'dgc.dgc').write_bytes(dgc('large',False)[0][:-7])
    (bad/'gsa.gsa').write_bytes(gsa(4,18,7)[0][:267])
    (bad/'cgd.cgd').write_bytes(ktool(24,1)[0][:-9])
    (bad/'bpa.bpa').write_bytes(liddell(4)[0][:-7])
    cross=root/'DAC组合'
    cross.mkdir(exist_ok=True)
    scheme=read(profile)[3]
    graphic,preview=dgc('small',True)
    entries=[('voice.wav',make_voice()),('tile.dgc',graphic)]
    (cross/'example.dpk').write_bytes(dac_archive(entries,scheme['KeyA'],scheme['KeyB'],18))
    dump(root/'图像组合期望.json',dict(dgc=hashlib.sha256(preview.tobytes()).hexdigest()))
    dump(root/'图片样本.json',manifest)


if __name__=='__main__':
    src=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(src,Path(sys.argv[3]))
    else:
        out=Path(sys.argv[3]); exe=sys.argv[4:]
        verify(src,out,exe)
        result=out/'DAC组合'
        run(*exe,'--extract',src/'DAC组合','--output',result,'--rules-only','--no-compose')
        items=lines(result/'assets.jsonl')
        a,=[item for item in items if item['originalName']=='tile.dgc']
        assert a['payloadReader']=='ArcFormats|GameRes.Formats.Dac.DgcFormat'
        with Image.open(a['previewPath']) as p:
            assert hashlib.sha256(p.convert('RGBA').tobytes()).hexdigest()==read(src/'图像组合期望.json')['dgc']
