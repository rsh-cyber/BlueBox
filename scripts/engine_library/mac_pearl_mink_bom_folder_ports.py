"""Verify QuickDraw PICT, Mink FC, Pearl PL4 and BOM GRP/RG images."""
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
    'PICT/MAC': 'ArcFormats|GameRes.Formats.Apple.PictFormat',
    'BMP/FC': 'ArcLegacy|GameRes.Formats.Mink.FcFormat',
    'PL4': 'ArcLegacy|GameRes.Formats.Pearl.Pl4Format',
    'GRP/RG': 'ArcLegacy|GameRes.Formats.Bom.GrpFormat',
}


def color(n):
    return ((17*n+43)&255, (31*n+21)&255, (19*n+63)&255, (43*n+87)&255)


def opaque(p):
    return (*p[:3],255)


def bits(n,width):
    return f'{n:0{width}b}'


def mb(s):
    return bytes(int(s[i:i+8].ljust(8,'0'),2) for i in range(0,len(s),8))


def be16(*values):
    return struct.pack('>'+'H'*len(values),*values)


def rect(left,top,width,height):
    return struct.pack('>4h',top,left,top+height,left+width)


def pict(ext_header,code,width,height,left,top,depth,components,rows,palette=None,stride=None):
    prefix=bytes(512) if ext_header else b'PICT'
    frame=rect(0,0,width+2,height+1)
    header=be16(0)+frame+be16(0x11,0x2ff)
    # Header, Clip, and DefHilite bitmap-level commands.
    header+=be16(0x0c00)+bytes(24)+be16(1,2)+be16(0x1e)
    area=rect(left,top,width,height)
    pixmap=struct.pack('>2H3I4H3I',0,0,0,72<<16,72<<16,0 if depth==8 else 16,depth,components,
                       depth if depth==8 else 5 if depth==16 else 8,0,0,0)
    direct=code in (0x9a,0x9b)
    body=(bytes(6) if direct else be16(0x8000|stride))+area+pixmap
    if not direct:
        body+=struct.pack('>IHH',17,0x8000,len(palette)-1)
        for i,p in enumerate(palette):
            body+=be16(255-i,*(v*257 for v in p[:3]))
    body+=frame+area+be16(0)
    if code in (0x91,0x99,0x9b):
        body+=be16(10)+area
    if stride is None:
        stride=width*(2 if depth==16 else components)
    for row in rows:
        if stride>=8:
            body+=(be16(len(row)) if stride>200 else bytes((len(row),)))
        body+=row
    result=prefix+header+be16(code)+body
    return result+bytes(len(result)&1)+be16(0xff)


def fc_var(value):
    raw=f'{value+2:b}'
    width=len(raw)-1
    return '1'*(width-1)+'0'+raw[1:]


def fc_delta(*channels):
    return ''.join(fc_var(2*v if v>=0 else -2*v-1) for v in channels)


def fc_pixel(p):
    return '1100'+''.join(bits(v,8) for v in p[:3])


def fc(w,h,depth,flag,flags,checked=False):
    payload=mb(flags.ljust((len(flags)+31)//32*32,'0'))
    data=(b'Fc' if checked else b'FC')+bytes((depth,flag))+half(w,h)+payload
    if checked:
        total=(0x8801+sum(struct.unpack('<'+'I'*(len(data)//4),data)))&0xffffffff
        data+=bytes(((total^(total>>8)^(total>>16)^(total>>24))&255,))
    return data


def pl4(w,h,method,palette,data):
    header=reserve(16,{0:b'PL4 '+half(1,method),12:half(w//8,h)})
    return header+bytes(v//17 for c in palette for v in c[:3])+data


def pl4_v0_word(indices):
    word=sum(((index>>plane)&1)<<((3-plane)*4+3-x)
             for x,index in enumerate(indices) for plane in range(4))
    return b'\x98\0'+half(word) if word&255==0x98 else half(word)


def pl4_v1_literal(planes,prior,table):
    wire='0'
    for k,plane in enumerate(planes):
        current=prior[k]
        for v in (plane>>4,plane&15):
            ranks=table[current]
            n=ranks.index(v)
            table[current]=[v]+ranks[:n]+ranks[n+1:]
            if n<2: wire+='1'+bits(n,1)
            elif n<4: wire+='01'+bits(n-2,1)
            elif n<8: wire+='001'+bits(n-4,2)
            else: wire+='000'+bits(n-8,3)
            current=v
        prior[k]=current
    return wire


def planar_indices(planes):
    return [sum(((v>>(7-x))&1)<<i for i,v in enumerate(planes)) for x in range(8)]


def grp(w,h,kind,stride,data,raw):
    header=reserve(36,{0:b'RG\0\x01'+bytes((kind,0,0x80)),8:half(w,h),24:pack(stride),34:half(36)})
    return header+pack(len(data)|(0x80000000 if raw else 0))+data


def grp_tokens(tokens):
    nodes=635
    root=634
    frequency=[1]*318+[0]*317+[65535]
    child=[nodes+i for i in range(318)]+[0]*317
    parent=[0]*953
    for i in range(318): parent[nodes+i]=i
    for i in range(318,nodes):
        pair=(i-318)*2
        frequency[i]=frequency[pair]+frequency[pair+1]
        child[i]=pair
        parent[pair]=parent[pair+1]=i
    out=''
    for token,suffix in tokens:
        n=parent[token+nodes]
        code=''
        while n!=root:
            code+=str(n&1)
            n=parent[n]
        out+=code[::-1]+suffix
        n=parent[token+nodes]
        while n:
            f=frequency[n]+1
            frequency[n]=f
            if f>frequency[n+1]:
                k=n+1
                while f>frequency[k+1]: k+=1
                frequency[n],frequency[k]=frequency[k],f
                old,new=child[n],child[k]
                child[n],child[k]=new,old
                parent[old]=k
                parent[new]=n
                if old<nodes: parent[old+1]=k
                if new<nodes: parent[new+1]=n
                n=k
            n=parent[n]
    return mb(out)+b'\x00'


def build(root):
    cases,invalid=[],[]

    def write(path,source):
        target=root/path
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(source)

    def emit(tag,ext,source,width,height,colors,variant,offset=None):
        key=f'mac_pearl_mink_bom_{len(cases):02d}'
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

    palette=[opaque(color(i+7)) for i in range(4)]
    raw_index=(3,1,2,0,2,1)
    indexed=pict(False,0x90,3,2,-3,4,8,1,[bytes(raw_index[:3]),bytes(raw_index[3:])],palette,3)
    emit('PICT/MAC','.pict',indexed,3,2,[palette[i] for i in raw_index],
         'QuickDraw v2 PICT 前缀、8 位色表和窄原样行',(-3,4))
    r0=[2]*5+[0,1,3,2,1]
    r1=[0,1,2,3,2]+[1]*5
    row0=b'\xfc\x02\x04'+bytes(r0[5:])
    row1=b'\x04'+bytes(r1[:5])+b'\xfc\x01'
    mac=pict(True,0x98,10,2,2,-5,8,1,[row0,row1],palette,10)
    emit('PICT/MAC','.pic',mac,10,2,[palette[i] for i in r0+r1],
         'Macintosh 512 字节文件头、8 位 PackBits 字面与游程',(2,-5))

    colors=[color(i+17) for i in range(6)]
    for i,a in enumerate((67,67,67,199,199,199)):
        colors[i]=(*colors[i][:3],a)
    rgba_rows=[]
    for y in (0,3):
        rgba_rows.append(bytes((0xfe,colors[y][3],8))+bytes(colors[y+x][c] for c in range(3) for x in range(3)))
    alpha=pict(False,0x9b,3,2,9,1,32,4,rgba_rows)
    emit('PICT/MAC','.pict',alpha,3,2,colors,'QuickDraw DirectBitsRgn 的四个平面和 Alpha',(9,1))
    words=pict(False,0x9a,4,1,0,0,16,3,[b'\x01'+be16(0x7c00,0x03e0)+b'\xff'+be16(0x001f)])
    emit('PICT/MAC','.pct',words,4,1,[(255,0,0,255),(0,255,0,255),(0,0,255,255),(0,0,255,255)],
         'QuickDraw DirectBitsRect 的 16 位字宽 PackBits',(0,0))
    reject('pict_partial_line.pict',alpha[:-9])
    reject('pict_bad_extended_version.pic',mac[:524]+b'\x03\xff'+mac[526:])

    a=(151,63,128,255)
    b=(154,61,129,255)
    d=(151,67,127,255)
    flags=fc_pixel(a)+'00'+fc_delta(1,-2,3)+'1101'+fc_var(1)+'11110'+'100'+fc_delta(-1,4,0)+'101'+fc_delta(3,1,5)
    bmp=fc(3,2,24,0,flags)
    emit('BMP/FC','.fc',bmp,3,2,[a,d,(5,1,3,255),a,b,b],
         'Mink FC BGR 字面、差分预测、上一行参考和纵向翻转')
    p=(137,110,129,55)
    q=(75,135,199,55)
    raw0=(p[:3],q[:3])
    flags=''.join(fc_pixel(v) for v in raw0)+'101'+fc_delta(5,2,7)+'101'+fc_delta(-3,1,4)
    flags+=bits(55,8)+fc_var(1)+bits(99,8)+fc_var(0)+bits(222,8)+fc_var(0)
    masked=fc(2,2,32,1,flags,checked=True)
    emit('BMP/FC','.fc',masked,2,2,[(144,112,134,99),(79,136,196,222),p,q],
         'Mink Fc 的竖向差分、独立 Alpha 游程与校验尾字节')
    reject('mink_fc_bad_predictor.fc',fc(2,1,24,0,'00'))
    reject('mink_fc_partial_alpha.fc',masked[:-6])

    palette=[(17*i,17*(i^5),17*(15-i),255) for i in range(16)]
    x0=[1,3,8,6]
    x1=[sum(((0x1298>>((3-plane)*4+3-x))&1)<<plane for plane in range(4)) for x in range(4)]
    classic=pl4(8,2,0,palette,pl4_v0_word(x0)+pl4_v0_word(x1)+b'\x98\x40\x00')
    emit('PL4','.pl4',classic,8,2,[palette[i] for i in x0*2+x1*2],
         'Pearl PL4 方式 0 平面字、0x98 转义与列序回引')
    p0=(0xa5,0x5a,0xf0,0xc3)
    p1=(0x18,0x73,0xf7,0x35)
    prior=[0]*4
    table=[[(i+j)&15 for j in range(16)] for i in range(16)]
    wire=pl4_v1_literal(p0,prior,table)+'1011'+pl4_v1_literal(p1,prior,table)+'1111'
    modern=pl4(16,2,1,palette,mb(wire))
    i0,i1=planar_indices(p0),planar_indices(p1)
    emit('PL4','.pl4',modern,16,2,[palette[i] for i in (i0+i1+i0+i0)],
         'Pearl PL4 方式 1 邻域半字节字典、两列与参考')
    reject('pearl_pl4_short_literals.pl4',modern[:-3])
    reject('pearl_pl4_short_mode0.pl4',classic[:-1])

    colors=[color(i+37) for i in range(6)]
    raw=b''.join(b''.join(bytes((v[2],v[1],v[0],v[3])) for v in colors[y:y+3])+b'\x13\xac\xbf\x57'
                 for y in (0,3))
    rg=grp(3,2,1,16,raw,True)
    emit('GRP/RG','.grp',rg,3,2,colors,'BOM GRP/RG 原样 BGRA 行、Alpha 和对齐填充')
    literal=grp(2,1,2,6,grp_tokens([(17,''),(61,''),(61,''),(5,'')]),False)
    emit('GRP/RG','.grp',literal,2,1,[(61,61,17,255),(61,61,61,255)],
         'BOM GRP/RG 自适应频率树与末级重复字节游程')
    token=grp(32,1,4,32,grp_tokens([(256,'000000010')]),False)
    emit('GRP/RG','.grp',token,32,1,[(32,32,32,255)]*32,
         'BOM GRP/RG 空格种子回引、位置码与灰度像素')
    reject('bom_grp_bad_stride.grp',rg[:24]+pack(3)+rg[28:])
    reject('bom_grp_truncated_tree.grp',literal[:-3])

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
    for row in records:
        row['implementation']={'PICT/MAC':'QuickDrawPictures.cs','BMP/FC':'MinkAndPearlPictures.cs',
                               'PL4':'MinkAndPearlPictures.cs','GRP/RG':'BomGrpPictures.cs'}[row['tag']]
        row['scope']=row['variant']
    dump(report,records)
    return result


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
