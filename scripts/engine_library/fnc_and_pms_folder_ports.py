"""Original-reader and independent pixel references for MCG, PMS, and Softpal PIC."""
from pathlib import Path
import hashlib
import struct
import sys
import zipfile

from PIL import Image

from fairytale_and_aqua_folder_ports import make_voice
from fnc_mrg_folder_ports import fc_lzss, enc, rotate_mask
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, lines, read, run


def rgb16(word, use565):
    r = (word >> (11 if use565 else 10)) & 31
    g = (word >> 5) & (63 if use565 else 31)
    b = word & 31
    return (r << 3 | r >> 2, (g << 2 | g >> 4) if use565 else (g << 3 | g >> 2), b << 3 | b >> 2)


def pack16(words):
    return struct.pack('<' + 'H' * len(words), *words)


def image(size, pixels):
    result = Image.new('RGBA', size)
    result.putdata(pixels)
    return result


def rgb_palette():
    return [(i, (7*i+5)%256, (3*i+9)%256) for i in range(256)]


def mcg_header(version, start, x, y, w, h, bits, channels, end):
    header = bytearray(start)
    header[:8] = b'MCG ' + version.encode('ascii')
    struct.pack_into('<6i', header, 16, start, x, y, w, h, bits)
    struct.pack_into('<2i', header, 52, channels, end)
    return header


def mcg_classic(bits, version, offset, key=0, use565=False):
    w, h = (23, 9) if not key else (53, 29)
    rows, pixels = bytearray(), []
    palette = rgb_palette()
    for y in range(h):
        start = len(rows)
        for x in range(w):
            if bits == 8:
                i = (17*x+31*y)%256
                rows.append(i)
                color = palette[i]
            elif bits == 16:
                word = ((x+4*y)*651 + x*512) % 65536
                rows.extend(pack16([word]))
                color = rgb16(word, use565)
            else:
                color = ((x*11+y*9)%256, (x*29+y*13)%256, (x*37+y*7)%256)
                rows.extend(bytes(reversed(color)))
            pixels.append((*color, 255))
        rows.extend(b'\0' * (-(len(rows)-start)%4))
    packed = fc_lzss(bytes(rows))
    if key:
        packed = rotate_mask(packed[:-1],key) + packed[-1:]
    elif bits == 8:
        packed += b'\x00'
    ancillary = bytes(v for r,g,b in palette for v in (b,g,r,0)) if bits==8 else (
        struct.pack('<3I',0xf800,0x7e0,0x1f) if use565 else b'')
    start = 72 if use565 else 64
    end = 0 if bits==8 else start + len(ancillary) + len(packed)
    result = mcg_header(version,start,*offset,w,h,bits,int(use565)*3,end) + ancillary + packed
    return result, image((w,h),pixels)


def mcg_planar():
    w,h = 29,17
    rgb = [(65+(11*x+3*y)%128,60+(5*x+13*y)%132,62+(9*x+7*y)%128)
           for y in range(h) for x in range(w)]
    pre = []
    for r,g,b in rgb:
        db,dr=b-g,r-g
        assert -128<=db<=127 and -128<=dr<=127
        pre.extend(((db+128)%256,(g+((db+dr)//4))%256,(dr+128)%256))
    predicted=pre.copy()
    for y in range(h-1):
        for at in range(y*w*3,(y+1)*w*3-3):
            a,right,below=pre[at],pre[at+3],pre[at+w*3]
            measures=(abs(right-a),abs(below-a),abs(right+below-2*a))
            # Select the predictor for the diagonally adjacent component.
            closest=min((measures[0],0,below),(measures[1],1,right),(measures[2],2,a))[2]
            predicted[at+w*3+3]=(pre[at+w*3+3]-closest-128)%256
    packed=bytearray()
    for i,channel in enumerate((1,0,2)):
        freq=[1+((v*11+i)%9) for v in range(256)]
        packed.extend(bytes(freq))
        packed.extend(enc(predicted[channel::3],freq))
    offset=(-9,7)
    return mcg_header('2.00',64,*offset,w,h,24,0,64+len(packed))+packed, image((w,h),[(*p,255) for p in rgb]),offset


def pms8(w):
    row=[25,249,250,251,252]+[191]*4+[82,222]*3+[82+i for i in range(w-15)]
    assert len(row)==w
    body=bytes((25,248,249,249,250,250,251,251,252,253,0,191,252,0,82,222))
    body+=bytes(row[15:])+bytes((255,w-3,254,w-3,253,w-4,111))
    return body,row*3+[111]*w


def pms16(w):
    written=[0xf800,0x07ff,0x7bef,0x1234]
    samples=[0,0x31,0x23,0xd3]
    upper=0x6f
    code=(upper&224)<<8 | (upper&24)<<6 | (upper&7)<<2
    codes=[code | (x&192)<<5 | (x&60)<<3 | x&3 for x in samples]
    row=written[:2]+codes+[0x1f,0xf800]*2+[0x7e0]*3+written[2:]
    row.extend([0x7bef]*(w-len(row)))
    padded=bytes((0,248,248))+pack16(written[1:2])+bytes((249,3,upper,*samples,252,0))
    padded+=pack16([0x1f,0xf800])+bytes((253,0))+pack16([0x7e0])
    for word in row[13:]:
        low=word&255
        padded+=(b'\xf8'+pack16([word])) if low>=248 else pack16([word])
    padded+=bytes((250,251,255,w-4,254,w-2,253,w-3))+pack16([0x9ef3])
    return padded,row+[row[1],row[0]]+row[2:]+row+[0x9ef3]*w


def pms(bits, has_alpha, reverse):
    w,h=32,4
    header=bytearray(48)
    second,mask=pms8(w)
    if bits==8:
        pal=rgb_palette()
        stream=second
        secondary=bytes(x for p in pal for x in p)
        pixels=[(*pal[i],255) for i in mask]
    else:
        stream,words=pms16(w)
        secondary=second if has_alpha else b''
        pixels=[(*rgb16(word,True),mask[i] if has_alpha else 255) for i,word in enumerate(words)]
    layout=(secondary,stream) if reverse else (stream,secondary)
    data_at=48+(len(secondary) if reverse else 0)
    secondary_at=(48 if reverse else 48+len(stream)) if secondary else 0
    x,y=(-12,28) if reverse else (12,-8)
    struct.pack_into('<I',header,0,0x24d50 if reverse else 0x14d50)
    header[6]=bits
    struct.pack_into('<6i',header,16,x,y,w,h,data_at,secondary_at)
    return bytes(header)+b''.join(layout),image((w,h),pixels),(x,y)


def softpal_channel(base, mode, seed):
    span=(1<<mode)%7+1 if mode else 1
    desired=[]
    delta=[]
    for y in range(8):
        for x in range(8):
            cx=(3 if x<4 else 4)
            cy=(3 if y<4 else 4)
            ax,ay=abs(x-cx),abs(y-cy)
            def color(a,b):
                return base+((seed*(int(x>=4)-int(y>=4)))%3-1)+span*(a-b)
            value=color(ax,ay)
            if ax==ay:
                prev=base if ax==0 else color(1,1) if ax==3 else color(ax-1,ay-1)
            elif ax>ay:
                prev=color(ax-1,ay)
            else:
                prev=color(ax,ay-1)
            desired.append(value%256)
            delta.append(value-prev)
    bits=2*(mode+1)
    assert all(-(1<<(bits-1))<=v<(1<<(bits-1)) for v in delta)
    nums=[v% (1<<bits) for v in delta]
    if bits==8:
        wire=bytes(nums)
    elif bits==6:
        wire=bytearray()
        for i in range(0,64,4):
            a,b,c,d=nums[i:i+4]
            wire.extend((a+(d>>4)*64,b+((d>>2)&3)*64,c+(d&3)*64))
    else:
        step=8//bits
        wire=bytes(sum(nums[i+j]<<(8-(j+1)*bits) for j in range(step)) for i in range(0,64,step))
    return wire,desired


def softpal(depth):
    w,h,cols,rows=13,9,2,2
    flags={1:[128,129,1,0],3:[0x80,0b00011100,0b00100111,0b00011010],
           4:[0x80,0b11100100,0b10110001,0b00110110]}[depth]
    body=bytearray()
    bgr=[None]*(w*h)
    for by in range(rows):
        for bx in range(cols):
            ctl=flags[(rows-1-by)*cols+bx]
            if depth!=4 and ctl==128:
                channels=[[0]*64 for _ in range(depth)]
            elif depth==1 and ctl==129:
                channels=[[255]*64]
            else:
                centers=[75+10*c+6*bx+11*by for c in range(depth)]
                body.extend(centers)
                channels=[]
                for c,base in enumerate(centers):
                    data,pixels=softpal_channel(base,(ctl>>(2*c))&3,c+1)
                    body.extend(data)
                    channels.append(pixels)
            for dy in range(8):
                y=(rows-by)*8-1-dy
                if y>=h:continue
                for x in range(bx*8,min(w,(bx+1)*8)):
                    rgb=[val[dy*8+x%8] for val in channels]
                    if depth==1:
                        pixel=(rgb[0],rgb[0],rgb[0],255)
                    elif depth==3:
                        pixel=(*reversed(rgb),255)
                    else:
                        pixel=(rgb[3],rgb[2],rgb[1],rgb[0])
                    bgr[y*w+x]=pixel
    return struct.pack('<HHHBB',depth,w,h,cols,rows)+bytes(flags)+body,image((w,h),bgr)


def create(root):
    root.mkdir(exist_ok=True,parents=True)
    owners=read(root.parent/'图像第四十批类型.json')
    cases=[]
    def add(tag,name,data,im,variant,offset=None,key=None):
        case_id=f'case{len(cases)+1:03d}'
        folder=Path('文件夹')/case_id
        path=folder/name
        canonical=Path('凭据')/(case_id+'.png')
        (root/folder).mkdir(exist_ok=True,parents=True)
        (root/canonical.parent).mkdir(exist_ok=True,parents=True)
        (root/path).write_bytes(data)
        im.save(root/canonical)
        case=dict(id=case_id,tag=tag,owner=owners[tag],source=path.as_posix(),selected=folder.as_posix(),
                  canonical=canonical.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',sample='构造文件',
                  entries=1,variant=variant,sourceSha256=hashlib.sha256(data).hexdigest(),
                  expectedPixels=hashlib.sha256(im.tobytes()).hexdigest(),width=im.width,height=im.height,
                  expectedCategory='其他图像')
        if offset is not None:case['expectedOffset']=offset
        if key is not None:case['referenceByte']=key
        cases.append(case)

    for bits,version,offset,key,use565 in (
        (8,'1.00',(3,-19),0,False),(16,'1.01',(7,13),0,False),
        (16,'1.01',(-3,9),0,True),(24,'1.01',(-10,21),137,False)):
        add('MCG','image.mcg',*mcg_classic(bits,version,offset,key,use565),
            f'{version} 版，{bits} 位色，{("掩码" if key else "无掩码")}，565={use565}',offset,key)
    body,im,offset=mcg_planar()
    add('MCG','image.mcg',body,im,'2.00 版，三通道编解码、二维预测和色差变换',offset,0)

    for bits,has_alpha,reverse in ((8,False,True),(16,False,False),(16,True,True)):
        body,im,offset=pms(bits,has_alpha,reverse)
        add('PMS','image.pms',body,im,f'{bits} 位色、透明度 {has_alpha}、附加区前置 {reverse}',offset)

    for depth in (1,3,4):
        add('PIC/SOFTPAL','tile' if depth==1 else 'tile.pic',*softpal(depth),
            f'{depth*8} 位，2、4、6、8 位四种块差分，填充、裁切和行序')

    mixed=root/'混合封包'
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/'pictures.zip','w',zipfile.ZIP_DEFLATED) as pack:
        for c in cases:
            src=root/c['source']
            pack.write(src,c['id']+'/'+src.name)
    bad=root/'反例'
    bad.mkdir(exist_ok=True)
    (bad/'bad.mcg').write_bytes(mcg_header('2.00',64,0,0,20,20,24,0,0)+b'\x00'*790)
    (bad/'broken.pms').write_bytes(pms(8,False,True)[0][:-9])
    (bad/'tile.pic').write_bytes(softpal(4)[0][:-1])
    extra=root/'混合坏文件'
    extra.mkdir(exist_ok=True)
    (extra/'voice.wav').write_bytes(make_voice())
    (extra/'broken.pms').write_bytes(pms(16,True,True)[0][:90])
    dump(root/'图片样本.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(root)
    else:
        out=Path(sys.argv[3]); cli=sys.argv[4:]
        verify(root,out,cli)
        raw=out/'混合坏文件'
        run(*cli,'--extract',root/'混合坏文件','--output',raw,'--rules-only','--no-compose')
        assets=lines(raw/'assets.jsonl')
        assert any(x['kind']=='audio' and not x['error'] for x in assets)
        assert not any(x['kind']=='image' and not x['error'] for x in assets)
