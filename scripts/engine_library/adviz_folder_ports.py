"""Independent ADVIZ palette, column-run and Huffman images."""
from pathlib import Path
import hashlib
import struct
import sys
import zipfile

from aypio_maki_folder_ports import indexed, word_flags
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read, run


def colors(n,seed):
    modulus=16 if n==16 else 256
    return [((i*13+seed*9+4)%modulus,(i*5+seed*3+9)%modulus,(i*3+seed*7+11)%modulus) for i in range(n)]


def table_colors(n,seed):
    palette=colors(n,seed)
    if n==256:return bytes(c for pixel in palette for c in pixel)
    return bytes(c for r,g,b in palette for c in (b,r,g))


def table_files(root,name,id,records,palettes,n):
    table=bytearray(b' '*(12*records))
    stem,ext=name.split('.')
    entry=stem.encode('ascii').ljust(8,b' ')+ext.encode('ascii').ljust(4,b'\0')
    assert len(entry)==12
    table[id*12:id*12+12]=entry
    (root/'GRP_TBL.SYS').write_bytes(table)
    colorsets=b''.join(table_colors(n,i) for i in range(palettes))
    (root/'PLT_TBL.SYS').write_bytes(colorsets)


def biz(w,h,palette):
    indices=[(x*23+y*13+x*y)%256 for y in range(h) for x in range(w)]
    clear=bytearray()
    for y in range(h-1,-1,-1):clear.extend(indices[y*w:y*w+w])
    key=57
    for i,n in enumerate(clear):
        clear[i]=n^key
        key=(key+n)&255
    return struct.pack('<HH',w,h)+clear,indexed(w,h,indices,palette)


def octet(planes,x):
    return sum(((p>>(7-x))&1)<<n for n,p in enumerate(planes))


def giz2(stride,h,seed,masked):
    key=48;data=bytearray();matrix=[]
    for x in range(stride):
        layers=[]
        for plane in range(4):
            if masked&(1<<plane):
                layers.append([0]*h)
                continue
            method=(x*4+plane)%8
            single=(x*56+plane*29+3)%255
            if method<2:
                data.extend((key+method,h))
                stream=[255*method]*h
            elif method==2:
                data.extend((key+2,key,key+3,single,h-1))
                stream=[key]+[single]*(h-1)
            elif method==3:
                data.extend((key+3,single,h))
                stream=[single]*h
            elif method in (4,5):
                rotation=1 if method==4 else 6
                next_value=((single<<rotation)|(single>>(8-rotation)))&255
                data.extend((key+method,single,h+(128 if method==5 else 0)))
                stream=[single,next_value]*(h//2)
            elif method==6:
                data.extend((key+6,single,255-single,h//2))
                stream=[single,255-single]*(h//2)
            else:
                stream=[90+n for n in range(h)]
                data.extend(stream)
            layers.append(stream)
        matrix.append(layers)
    palette=[tuple(v*17 for v in c) for c in colors(16,seed)]
    rows=[]
    for y in range(h):
        for x in range(stride):
            rows.extend(octet([p[y] for p in matrix[x]],i) for i in range(8))
    head=b'GIZ2'+struct.pack('<HHH',4*80+5,stride,h)+bytes((0,0,key,0,masked,0))
    return head+data,indexed(stride*8,h,rows,palette)


def huff_table():
    leaves=[0x800+i for i in range(32)]
    result=bytearray()
    while len(leaves)>1:
        parent=[]
        for n in range(0,len(leaves),2):
            parent.append((len(result)//3)*4+2)
            result+=(leaves[n]|(leaves[n+1]<<12)).to_bytes(3,'little')
        leaves=parent
    return struct.pack('<H',2+len(result))+result


def giz3(stride,h,custom,masked):
    stream=[];nibbles=[]
    for nib in range(stride*2):
        panel=[]
        for c in range(4):
            if masked&(1<<c):values=[0]*h
            elif c>0 and not masked&1 and nib%3==0:
                stream.extend((19+c,h-2))
                values=panel[0].copy()
            elif nib==0 and c==0:
                stream.extend((5,10,19,h-4))
                values=[5,10]*(h//2)
            elif nib==1 and c==0:
                stream.extend((4,18,h-3))
                values=[4]*h
            elif nib and nib%4==1:
                stream.extend((23,h-2))
                values=nibbles[nib-1][c].copy()
            elif nib>=2 and nib%4==2:
                stream.extend((24,h-2))
                values=nibbles[nib-2][c].copy()
            elif nib%2==0:
                stream.extend((17,h-2))
                values=[15]*h
            else:
                stream.extend((16,h-2))
                values=[0]*h
            panel.append(values)
        nibbles.append(panel)
    palette=[tuple(v*17 for v in c) for c in colors(16,9)] if custom else [(i*17,)*3 for i in range(16)]
    indices=[]
    for y in range(h):
        for x in range(stride):
            roles=[nibbles[2*x][p][y]*16+nibbles[2*x+1][p][y] for p in range(4)]
            indices.extend(octet(roles,i) for i in range(8))
    calc=word_flags(''.join(f'{n:05b}' for n in stream),16)
    header=b'GIZ3'+struct.pack('<HHH',3*80+2,stride,h)+bytes((0,0,int(custom),0,masked,0))
    table=table_colors(16,9) if custom else b''
    return header+table+huff_table()+calc,indexed(stride*8,h,indices,palette)


def create(root):
    root.mkdir(exist_ok=True,parents=True)
    owners=read(root.parent/'图像第三十九批类型.json')
    cases=[]
    def emit(tag,name,data,im,variant,offset=None,companion=None):
        id=f'case{len(cases)+1:03d}'
        selected=Path('文件夹')/id
        source=selected/('pictures' if companion else '')/name
        proof=Path('凭据')/(id+'.png')
        (root/source.parent).mkdir(exist_ok=True,parents=True)
        (root/proof.parent).mkdir(exist_ok=True,parents=True)
        (root/source).write_bytes(data)
        if companion:table_files(root/selected,*companion)
        im=im.convert('RGBA');im.save(root/proof)
        case=dict(id=id,tag=tag,owner=owners[tag],source=source.as_posix(),selected=selected.as_posix(),
                  canonical=proof.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',sample='构造文件',
                  entries=1,variant=variant,sourceSha256=hashlib.sha256(data).hexdigest(),
                  expectedPixels=hashlib.sha256(im.tobytes()).hexdigest(),width=im.width,height=im.height,
                  nested=companion is None)
        if offset is not None:case['expectedOffset']=offset
        cases.append(case)

    for title,slot,total,count,expected,label in (
        ('BG01.BIZ',1,3,3,1,'序号直接匹配'),
        ('BG01.BIZ',7,132,181,59,'目录尺寸确认整体偏移'),
        ('BG01.BIZ',4,180,16,14,'目录尺寸确认名称对照'),
        ('BG02.BIZ',2,3,2,1,'调色表较短时末表序号')):
        emit('BIZ',title,*biz(19,9,colors(256,expected)),f'底起 8 位色与滚动掩码，{label}',
             companion=(title,slot,total,count,256))

    for name,alias,slot,masked in (('BG01.GIZ','BG01.GIZ',1,0),('TCAT_2.GIZ','TCAT_1.GIZ',2,4)):
        emit('GIZ/2',name,*giz2(3,16,slot,masked),'附表关联、掩蔽平面、旋转和七个游程命令',
             [40,4],(alias,slot,3,3,16))
    for custom,masked in ((False,0),(True,4)):
        emit('GIZ','test.giz',*giz3(4,8,custom,masked),'预置灰度或嵌入调色板，树码、环列、邻平面引用',[16,3])

    mixed=root/'混合封包';mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/'pictures.zip','w',zipfile.ZIP_DEFLATED) as z:
        for c in cases:
            src=root/c['source']
            if c['nested']:z.write(src,c['id']+'/'+src.name)
    broken=root/'反例';broken.mkdir(exist_ok=True)
    (broken/'missing.biz').write_bytes(biz(13,9,colors(256,0))[0])
    (broken/'invalid.giz').write_bytes(b'GIZ3'+bytes(36))
    dump(root/'图片样本.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root)
    else:
        out=Path(sys.argv[3])
        cmd=sys.argv[4:]
        verify(root,out,cmd)
        run(*cmd,'--scan',root/'文件夹/case002/pictures','--report',out/'未选择父目录.json','--rules-only')
        result=read(out/'未选择父目录.json')
        assert not any(row['result']=='header-read' for row in result['readerTrials'])
