"""Fixtures for AyPio's three PDT layouts and Otemoto's MAKI02."""
from pathlib import Path
from io import BytesIO
import hashlib
import struct
import sys
import zipfile

from PIL import Image

from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


def pc_palette():
    return [((3*i)%16,15-i,(7*i)%16) for i in range(16)]


def pc_header(colors):
    return b''.join(struct.pack('<H',(g<<8)|(r<<4)|b) for r,g,b in colors)


def indexed(width,height,indices,palette):
    im=Image.new('RGB',(width,height))
    im.putdata([palette[value] for value in indices])
    return im


def pdt4(w,h,dx,dy):
    color_table=pc_palette()
    marker_a,marker_b=241,242
    pitch=w//8
    columns=[]
    data=bytearray()
    for channel in range(4):
        layer=[]
        for x in range(pitch):
            val=(channel*47+x*42+17)%210
            pattern=(channel+x)%3
            if pattern==0:
                data.extend((marker_a,h//2,val,val^255))
                layer.append([val,val^255]*(h//2))
            elif pattern==1:
                data.extend((marker_b,h//2,val))
                layer.append([val]*h)
            else:
                layer.append([(val+j*9)%233 for j in range(h)])
                data.extend(layer[-1])
        columns.append(layer)
    pixels=[sum(((columns[c][x//8][y]>>(7-x%8))&1)<<c for c in range(4))
            for y in range(h) for x in range(w)]
    im=indexed(w,h,pixels,[tuple(v*17 for v in a) for a in color_table])
    return b'4'+pc_header(color_table)+bytes((marker_a,marker_b))+struct.pack('<4H',dx,dy,dx+pitch-1,dy+h-2)+data,im


def run5(n):
    if n==0:return '1'
    width=(n+1).bit_length()-1
    return '0'*width+'1'+f'{n-(1<<width)+1:0{width+1}b}'


def pdt5(width,height,dx,dy,use_copies):
    colors=pc_palette()
    block=bytearray(1932)
    ranks=[list(range(16)) for _ in range(17)]
    indices=[]; bits=[]; previous=0
    for y in range(height):
        x=0
        while x<width:
            target=x+1290
            guess=block[x+647]
            if guess!=block[x+4] and guess!=block[x+2]:
                near=block[x+645]
                guess=block[x+2] if near not in (block[x],block[x+2]) else near
            if use_copies and x==3 and x+6<=width:
                pairs=3
                bits.extend(('110',run5(pairs-1)))
                previous=block[target-1]
                block[target:target+2*pairs]=block[target-2:target]*pairs
                x+=2*pairs
            elif use_copies and x==10 and x+5<=width:
                count=5
                bits.extend(('111',run5(count-2)))
                block[target:target+count]=bytes((previous,))*count
                x+=count
            elif (x+3*y)%11==1:
                bits.append('10')
                block[target]=previous=guess
                x+=1
            else:
                pool=ranks[guess]
                position=(x*2+y*4)%16
                bits.append('0'+'0'*position+'1')
                previous=pool.pop(position)
                pool.insert(0,previous)
                block[target]=previous
                x+=1
        indices.extend(block[1290:1290+width])
        block[:1288]=block[644:1932]
    packed=''.join(bits)
    packed=packed.ljust((len(packed)+7)//8*8,'0')
    wire=bytes(int(packed[i:i+8][::-1],2) for i in range(0,len(packed),8))
    im=indexed(width,height,indices,[tuple(v*17 for v in a) for a in colors])
    return b'5'+pc_header(colors)+struct.pack('<4H',dx,dy,dx+width//8-1,dy+height-1)+wire,im


def gvalue(v):
    s=f'{v:b}'
    return '1'*(len(s)-1)+'0'+s[1:]


def word_flags(bits,n=32):
    bits=bits.ljust((len(bits)+n-1)//n*n,'0')
    return b''.join(int(bits[i:i+n],2).to_bytes(n//8,'little') for i in range(0,len(bits),n))


def wrap_bitmap(im):
    b=BytesIO();im.save(b,'BMP')
    source=b.getvalue()
    pos=0; previous=None; bit_notes=[]; data=bytearray()
    while pos<len(source):
        if pos>=2 and source[pos-2:pos+8]==bytes(10):
            bit_notes.extend(('110',gvalue(2),gvalue(4)))
            pos+=8
        elif pos>=3 and source[pos-3:pos]==source[pos:pos+3] and len(source)-pos>=3:
            bit_notes.extend(('10',gvalue(3),gvalue(3)))
            pos+=3
        elif source[pos]==previous:
            bit_notes.append('1110')
            pos+=1
        else:
            previous=source[pos]
            bit_notes.append('0')
            data.append(previous)
            pos+=1
    flags=word_flags(''.join(bit_notes))
    at=0x118
    wire=b'PDT\0'+struct.pack('<5I',at,len(source),at+len(flags)+len(data),at+len(flags),at)+b'fixture.bmp\0'
    return wire.ljust(at,b'\0')+flags+data


def maki(mode,width,height):
    block=4 if mode==8 else 8
    pitch=2*(width//block)
    colors=[((3*i+6)%256,(7*i+5)%256,(11*i+129)%256) for i in range(1<<mode)]
    offsets=[(0,0),(1,0),(2,0),(4,0),(0,1),(1,1),(0,2),(1,2),(2,2),
             (0,4),(1,4),(2,4),(0,8),(1,8),(2,8),(0,16)]
    reduced=[];indices=[]
    flags=[];changed=bytearray();body=bytearray();controls=[0]*(pitch//2)
    for y in range(height):
        for c in range(len(controls)):
            codes=[]
            for part in range(2):
                number=y*pitch+c*2+part
                candidate=(y*11+c*3+part*5)%16
                dx,dy=offsets[candidate]
                if candidate!=0 and number>=dx+dy*pitch:
                    codes.append(candidate)
                    raw=reduced[number-dx-dy*pitch]
                else:
                    codes.append(0)
                    raw=bytes(((y*47+c*23+part*35)%256,(y*7+c*27+part*17)%256))
                    body.extend(raw)
                reduced.append(raw)
                indices.extend([n for value in raw for n in (value>>4,value&15)] if mode==4 else raw)
            new=(codes[0]<<4)|codes[1]
            delta=controls[c]^new
            flags.append(str(int(delta!=0)))
            if delta:
                changed.append(delta)
                controls[c]=new
    fields=''.join(flags)
    fields=fields.ljust((len(fields)+7)//8*8,'0')
    mask=bytes(int(fields[i:i+8],2) for i in range(0,len(fields),8))
    params=(0,0,0,128 if mode==8 else 0)
    x,y=12,25
    pal=bytes(v for r,g,b in colors for v in (g,r,b))
    flags_at=32+len(pal)
    changes_at=flags_at+len(mask)
    body_at=changes_at+len(changed)
    header=bytes(params)+struct.pack('<4H5I',x,y,x+width-1,y+height-1,flags_at,changes_at,len(changed),body_at,len(body))
    return b'MAKI02  sample\x1a'+header+pal+mask+changed+body,indexed(width,height,indices,colors)


def create(root):
    root.mkdir(exist_ok=True,parents=True)
    owners=read(root.parent/'图像第三十八批类型.json')
    rows=[]
    def emit(tag,ext,payload,pic,label,offset=None):
        key=f'case{len(rows)+1:03d}'
        selected=Path('文件夹')/key
        source=selected/('frame'+ext)
        canonical=Path('凭据')/(key+'.png')
        (root/selected).mkdir(exist_ok=True,parents=True)
        (root/canonical.parent).mkdir(exist_ok=True)
        (root/source).write_bytes(payload)
        pic=pic.convert('RGBA')
        pic.save(root/canonical)
        row=dict(id=key,tag=tag,owner=owners[tag],source=source.as_posix(),selected=selected.as_posix(),
                 canonical=canonical.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',sample='构造文件',
                 entries=1,variant=label,sourceSha256=hashlib.sha256(payload).hexdigest(),
                 expectedPixels=hashlib.sha256(pic.tobytes()).hexdigest(),width=pic.width,height=pic.height)
        if offset is not None:row['expectedOffset']=offset
        rows.append(row)

    for w,h,ext in ((16,6,'.pdt'),(32,8,'.anm')):
        emit('PDT/UK2',ext,*pdt4(w,h,3,5),'四平面、两种列游程标记和下边界对齐',[24,5])
    for w,h,copy in ((16,6,True),(640,5,True),(8,3,False)):
        emit('PDT/5','.pdt',*pdt5(w,h,4,9,copy),'行预测、调色表、两种横向复制和移动到首位',[32,9])
    main=Image.new('RGB',(15,7))
    main.putdata([((x*17)%256,(y*41)%255,(x*29+y*11)%254) for y in range(7) for x in range(15)])
    emit('PDT/BMP','.pdt',wrap_bitmap(main),main,'字面量、回引、跨步复制及单字节重复')
    for w,h in ((15,7),(13,5)):
        mask=Image.new('RGB',(w,h))
        mask.putdata([(n,n,n) for n in ((13*x+27*y)%256 for y in range(h) for x in range(w))])
        alpha=Image.new('L',main.size,0); alpha.paste(mask.convert('L'),(0,0))
        expected=main.copy();expected.putalpha(alpha)
        emit('PDT/BMP','.pdt',wrap_bitmap(main)+wrap_bitmap(mask),expected,'附带灰度透明度位图与交集范围')
    for depth,width in ((4,32),(8,48)):
        emit('MAG/MAKI02','.mag',*maki(depth,width,21),f'{depth} 位调色、跨行回引和标志异或',[12,25])

    mixed=root/'混合封包';mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/'pictures.zip','w',zipfile.ZIP_DEFLATED) as z:
        for item in rows:
            file=root/item['source']
            z.write(file,item['id']+'/'+file.name)
    broken=root/'反例';broken.mkdir(exist_ok=True)
    (broken/'bad.pdt').write_bytes(b'5'+bytes(45))
    (broken/'bad.mag').write_bytes(b'MAKI02  '+bytes(80))
    dump(root/'图片样本.json',rows)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root)
    else:verify(root,Path(sys.argv[3]),sys.argv[4:])
