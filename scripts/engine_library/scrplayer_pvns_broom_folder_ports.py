"""Verify the ScrPlayer, PVNS PSBP and Studio B-Room ERP image readers."""
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import sys
import zipfile

from PIL import Image

from legacy_archive_folder_ports import pack, reserve
from legacy_audio_folder_ports import half
from picture_folder_ports import verify as verify_pictures
from verify_audio_folder_ports import dump, lines, read, run


OWNERS = {
    'IMG': 'ArcFormats|GameRes.Formats.ScrPlayer.ImgFormat',
    'IMG2': 'ArcFormats|GameRes.Formats.ScrPlayer.Img2Format',
    'PSB': 'ArcFormats|GameRes.Formats.Pvns.PsbFormat',
    'ERP': 'ArcLegacy|GameRes.Formats.BRoom.ErpFormat',
}


def color(n):
    return ((17*n+43)&255, (31*n+21)&255, (19*n+63)&255, (43*n+87)&255)


def opaque(p):
    return (*p[:3],255)


def bgr(p):
    return bytes(p[2::-1])


def img(second,width,height,depth,flags):
    start=32 if second else 24
    body=bytes(sum(int(v)<<(j if second else 7-j) for j,v in enumerate(flags[i:i+8]))
               for i in range(0,len(flags),8))
    magic=b'IMG2' if second else b'IMG '
    return reserve(start,{0:magic,12:half(width,height,depth)})+body+bytes(2)


def psb_list(chunks):
    return pack(*(len(chunk) for chunk in chunks))+b''.join(chunks)


def psb(width,height,depth,version,control,data):
    prefix=b'PSBP'
    fields=pack(20,20+len(control))+half(version,width,height,depth)
    footer=bytes((71+29*i)&255 for i in range(19))
    header=bytes(((v+footer[i])&255)^footer[16+(i&1)] for i,v in enumerate(fields))
    return prefix+header+control+data+footer


def erp(width,height,depth,method,body):
    header_key=bytes.fromhex('7D4559268D459826696857527685121862477F84')
    decoded=bytes(4)+pack(depth^0x36,(width//4)^0x28,(height//4)^0xd0,method)
    return bytes(a^b for a,b in zip(decoded,header_key))+body


def roll(value,step,index):
    for _ in range(index):
        value+=step
        if value>255:
            value-=255
    return value


def encrypted_count(n,i):
    return n^0xe9^roll(0x68,0xfe,i)


def encrypted_color(value,channel,i):
    return value^roll((0xc4,0x17,0x87)[channel],(0xae,0x59,0xc2)[channel],i)


def build(root):
    cases,invalid=[],[]

    def write(path,source):
        target=root/path
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(source)

    def emit(tag,ext,source,width,height,colors,variant):
        key=f'scrplayer_pvns_broom_{len(cases):02d}'
        directory=Path('文件夹')/key
        path=directory/('frame'+ext)
        expected=Path('预期像素')/(key+'.png')
        png=BytesIO()
        image=Image.new('RGBA',(width,height))
        image.putdata(colors)
        image.save(png,format='PNG')
        write(path,source)
        write(expected,png.getvalue())
        cases.append(dict(id=key,tag=tag,owner=OWNERS[tag],source=path.as_posix(),selected=directory.as_posix(),
                          canonical=expected.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',
                          expectedPixels=sha256(image.tobytes()).hexdigest(),width=width,height=height,
                          sourceSha256=sha256(source).hexdigest(),entries=1,sample='构造文件',origin=None,variant=variant))

    def reject(name,source):
        path=Path('反例')/name
        write(path,source)
        invalid.append(path)

    a,b,c=(2,2,2,255),(255,5,254,255),(4,2,4,255)
    old=img(False,4,2,24,
        '010110010'+'1'+'111'+'1'+'100'+'101'+'0001'+'1100'+'1'+'0101010010'+'001'+'010010'+'001')
    emit('IMG','.img',old,4,2,[a,b,b,b,*([c]*4)],'ScrPlayer IMG 24 位，固定及可变颜色差、邻域调整和回引')
    old_alpha=img(False,3,1,32,
        '000011000'+'001100'+'100'+'010110010'+'0011011100'+'111'+'1'+'0101'+'00000'+'101'+'100')
    emit('IMG','.img',old_alpha,3,1,[(2,1,1,252),(4,3,3,253),(28,6,0,253)],
         'ScrPlayer IMG 32 位，扩展色差及显式 Alpha 差分')
    new=img(True,4,2,24,
        '1010100'+'101'+'11'+'101'+'110'+'111'+'0011'+'010'+'01'+'0'+'00000001111'+'101'+'010'+'110'+'101')
    emit('IMG2','.i',new,4,2,[a,b,b,b,*([c]*4)],'ScrPlayer IMG2 低位先读的两级码表、行差和回引')
    new_alpha=img(True,2,1,32,'1010100'+'000010'+'01001'+'10010'+'00010100'+'000010'+'111')
    emit('IMG2','.i',new_alpha,2,1,[(2,2,2,32),(4,3,3,33)],
         'ScrPlayer IMG2 的透明基线、扩展 Alpha 码和邻域重排')
    reject('img_truncated_control.img',old_alpha[:26])
    reject('img_bad_row_width.img',old[:12]+half(801)+old[14:])
    reject('img2_truncated_delta.i',new_alpha[:34])
    reject('img2_row_overflow.i',img(True,1,1,24,'010'+'01'+'101'))

    plane_parameters=[(19,13,21),(51,7,6),(26,24,17),(37,11,79)]
    planes=[]
    compressed=[]
    for base,delta,last in plane_parameters:
        compressed.append(bytes((base,delta))+half(0xfef0)+bytes((last,)))
        planes.append([base+delta*i for i in range(5)]+[base+4*delta+last])
    planar=psb(3,2,32,2,psb_list([b'\x20']*4),psb_list(compressed))
    expect=[(r,g,b,a) for b,g,r,a in zip(*planes)]
    emit('PSB','.psb',planar,3,2,expect,'PVNS PSBP V2 文件尾解扰、分离 LZSS 及逐通道累加')
    w=h=9
    solid0=[17,58,93,209]
    solid3=[241,71,24,108]
    right=[[17+20*i+k for i in range(8)] for k in (3,7,25,51)]
    bottom=[[189-20*i+k for i in range(8)] for k in (1,21,29,13)]
    control=[]
    payload=[]
    for channel in range(4):
        temp=bytes(right[channel]+bottom[channel])
        control.append(pack(1,2,len(temp))+bytes((0x90,solid0[channel],solid3[channel]))+bytes(2))
        payload.append(temp)
    tiled=psb(w,h,32,3,psb_list(control),psb_list(payload))
    expect=[]
    for y in range(h):
        for x in range(w):
            p=[right[k][y] if x==8 and y<8 else bottom[k][x] if x<8 and y==8 else
               solid3[k] if x==8 and y==8 else solid0[k] for k in (2,1,0,3)]
            expect.append(tuple(p))
    emit('PSB','.psb',tiled,w,h,expect,'PVNS PSBP V3 常量块、压缩色面和八像素边缘裁切')
    reject('psbp_bad_footer.psb',planar[:-1])
    reject('psbp_truncated_tile.psb',tiled[:-64]+tiled[-19:])

    palette=[opaque(color(i)) for i in range(256)]
    indexed_runs=[(11,3),(122,4),(7,9)]
    indexed=erp(4,4,8,0,b''.join(bgr(p)+b'\xa8' for p in palette)+
                bytes(v for index,n in indexed_runs for v in (index^13,n^9)))
    emit('ERP','.erp',indexed,4,4,[palette[i] for i,n in indexed_runs for _ in range(n)],
         'Studio B-Room ERP 索引 RLE 和版本键图头')
    runs=[(opaque(color(31)),4),(opaque(color(22)),7),(opaque(color(63)),5)]
    pixels=[p for p,n in runs for _ in range(n)]
    body=bytes(v for i,(p,n) in enumerate(runs) for v in
               (encrypted_color(p[2],2,i),encrypted_color(p[1],1,i),encrypted_color(p[0],0,i),encrypted_count(n,i)))
    interleaved=erp(4,4,24,0,body)
    emit('ERP','.erp',interleaved,4,4,pixels,'Studio B-Room ERP V0 数据交错和滚动键')
    body=bytes(encrypted_count(n,i) for i,n in enumerate([4,7,5,0]))
    for channel in (1,0,2):
        body+=bytes(encrypted_color(p[channel],channel,i) for i,(p,_) in enumerate(runs))
    counts=erp(4,4,24,3,body)
    emit('ERP','.erp',counts,4,4,pixels,'Studio B-Room ERP 共用长度表和 GBR 通道顺序')
    by_channel=[[(12,3),(121,5),(206,8)],[(31,8),(137,8)],[(254,5),(161,11)]]
    order=[]
    values=[]
    for group in by_channel:
        values.append([v for v,n in group for _ in range(n)])
    for channel in (2,0,1):
        group=by_channel[channel]
        order+=list(v for i,(p,n) in enumerate(group) for v in (encrypted_color(p,channel,i),encrypted_count(n,i)))
        order.extend((0x52,encrypted_count(0,len(group))))
    planes=erp(4,4,24,11,bytes(order))
    emit('ERP','.erp',planes,4,4,[(*p,255) for p in zip(*values)],
         'Studio B-Room ERP 各色面独立长度、B- R- G 顺序和终止标记')
    reject('erp_truncated_palette.erp',indexed[:200])
    reject('erp_missing_lengths.erp',counts[:22])
    reject('erp_truncated_third_channel.erp',planes[:-7])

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
        row['implementation']='ScrPlayerPictures.cs' if row['tag'] in ('IMG','IMG2') else 'PvnsAndBroomPictures.cs'
        row['scope']=row['variant']
    dump(report,records)
    return result


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
