"""Verify E-mote DREF and rUGP RIP in folders and nested ZIP files."""
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import struct
import sys
import zipfile

from PIL import Image

from legacy_archive_folder_ports import pack
from legacy_audio_folder_ports import half
from psb_resource_folder_ports import Chunk, psb
from verify_audio_folder_ports import dump, lines, read, run


OWNERS = {
    'DREF': 'ArcFormats|GameRes.Formats.Emote.DrefFormat',
    'RIP': 'ArcFormats|GameRes.Formats.Rugp.RipFormat',
}


def rgba(n):
    return ((17*n+43)&255, (31*n+21)&255, (19*n+63)&255, (43*n+87)&255)


def png(w,h,colors):
    result=BytesIO()
    image=Image.new('RGBA',(w,h))
    image.putdata(colors)
    image.save(result,format='PNG')
    return result.getvalue()


def tlg5(w,h,pixels):
    planes=[bytearray() for _ in range(4)]
    for y in range(h):
        previous=[0]*4
        for x in range(w):
            p=pixels[y*w+x]
            above=pixels[(y-1)*w+x] if y else (0,0,0,0)
            steps=[]
            for channel in range(4):
                diff=p[channel]-above[channel]
                steps.append((diff-previous[channel])&255)
                previous[channel]=diff
            r,g,b,a=steps
            for plane,value in zip(planes,((b-g)&255,g,(r-g)&255,a)):
                plane.append(value)
    block=b''.join(b'\x01'+pack(len(plane))+plane for plane in planes)
    return b'TLG5.0\0raw\x1a\x04'+pack(w,h,h,len(block))+block


def dref(items,utf8=False):
    text=''.join(f'psb://{folder}/{name}\r\n' for folder,name in items)
    return b'\xef\xbb\xbf'+text.encode('utf-8') if utf8 else b'\xff\xfe'+text.encode('utf-16-le')


def bits(value,count):
    return f'{value:0{count}b}'


def msb(value):
    return bytes(int(value[i:i+8].ljust(8,'0'),2) for i in range(0,len(value),8))


def rip_int(value):
    return ''.join('1'+c for c in f'{value:b}'[1:])+'0'


def rip_signed(value):
    assert value
    return ('1' if value<0 else '0')+rip_int(abs(value))


def rip_header(name,versioned=False):
    out=pack(0x29f6cba4)
    if versioned: out+=half(0x11,0)
    return out+half(0xffff,1,len(name))+name


def cr_ip(w,h,x,y,flags,payload,second=None):
    sw,sh=second if second is not None else (0,0)
    return rip_header(b'CRip')+pack(1)+half(x,y,w,h,sw,sh)+pack(flags,len(payload),0)+payload


def cr_ip007(w,h,flags,wire,clip=None,quant=1):
    x,y,cw,ch=clip if clip is not None else (0,0,w,h)
    data=msb(wire)
    return (rip_header(b'CRip007',True)+pack(1)+half(w,h,x,y,cw,ch)+pack(flags)
            +bytes((quant,0,0,0,6,7,6))+pack(len(data),0)+data)


def build(root):
    cases,invalid=[],[]

    def write(path,source):
        full=root/path
        full.parent.mkdir(parents=True,exist_ok=True)
        full.write_bytes(source)

    def emit(tag,ext,source,w,h,colors,variant,offset=(0,0),companions=None):
        key=f'dref_rip_{len(cases):02d}'
        directory=Path('文件夹')/key
        path=directory/('frame'+ext)
        expected=Path('预期像素')/(key+'.png')
        converted=png(w,h,colors)
        write(path,source)
        write(expected,converted)
        companion_list=[]
        for name,body in (companions or {}).items():
            write(directory/name,body)
            companion_list.append(dict(path=name,sha256=sha256(body).hexdigest()))
        image=Image.open(BytesIO(converted))
        cases.append(dict(id=key,tag=tag,owner=OWNERS[tag],source=path.as_posix(),selected=directory.as_posix(),
                          canonical=expected.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',
                          expectedPixels=sha256(image.tobytes()).hexdigest(),width=w,height=h,
                          sourceSha256=sha256(source).hexdigest(),entries=1,sample='构造文件',origin=None,
                          variant=variant,expectedOffset=list(offset),companions=companion_list))

    def reject(name,source):
        path=Path('反例')/name
        write(path,source)
        invalid.append(path)

    colors=[rgba(i+11) for i in range(6)]
    data=dref([('layer.dpak','menu.png')])
    bundle=psb(3,{'menu.png':Chunk(png(3,2,colors))})
    emit('DREF','.dref',data,3,2,colors,'E-mote DREF 的 UTF-16LE 单项引用与 PSB 原始 PNG',
         companions={'layer.dpak':bundle})

    base=[rgba(i+7) for i in range(12)]
    overlay=[rgba(i+56) for i in range(6)]
    overlay[1]=(*overlay[1][:3],128)
    overlay[2]=(*overlay[2][:3],0)
    overlay[4]=(*overlay[4][:3],255)
    overlay[5]=(*overlay[5][:3],192)
    picture={'layers':[{'layer_id':1,'left':-3,'top':4,'width':4,'height':3},
                       {'layer_id':2,'left':-1,'top':1,'width':3,'height':2}],
             '1.tlg':Chunk(tlg5(4,3,base)),'2.tlg':Chunk(tlg5(3,2,overlay))}
    bundle=psb(3,picture)
    want=base.copy()
    for y in range(2):
        for x in (1,2):
            src=overlay[y*3+x]
            pos=4*(y+1)+x-1
            dst=want[pos]
            a=src[3]
            if a==255:
                want[pos]=src
            elif a:
                want[pos]=tuple((a*s+(255-a)*d)//255 for s,d in zip(src[:3],dst[:3]))+(max(a,dst[3]),)
    data=dref([('layer.dpak','1.tlg'),('layer.dpak','2.tlg')],utf8=True)
    emit('DREF','.dref',data,4,3,want,'E-mote DREF 的 UTF-8 BOM、PSB TLG5 图层、负坐标裁切和 Alpha 合成',
         (-3,4),companions={'layer.dpak':bundle})
    reject('dref_missing_package.dref',dref([('missing.dpak','1.tlg')]))
    reject('dref_invalid_relative_name.dref',dref([('..\\layer.dpak','1.tlg')],utf8=True))
    reject('dref_invalid_package_entry.dref',dref([('layer.dpak','absent.png')],utf8=True))
    write(Path('反例')/'layer.dpak',bundle)

    wire=bytes((2,64,3,0,111,2,18,3))
    sia=cr_ip(5,2,7,3,1,wire)
    emit('RIP','.sia',sia,5,2,[(v,v,v,255) for v in (0,0,64,64,64,111,111,18,18,18)],
         'rUGP CRip/SIA 分行灰度游程',(7,3))

    rgb0=(160,16,68,255)
    rgb1=(176,12,72,255)
    rgb2=(132,12,32,255)
    flags=('1'+'10'+bits(17,6)+'10'+bits(4,6)+'10'+bits(40,6)+'0'+'1'+'100'+'101'+'11100'
           +'0'+'1'+'01'+bits(8,6)+'00'+'01'+bits(33,6)+'0')
    rgb=cr_ip(3,2,5,1,0x10002,msb(flags))
    emit('RIP','.rip',rgb,3,2,[rgb1,rgb2,rgb2,rgb0,rgb0,rgb1],
         'rUGP CRip RGB1 差分与逆序行',(5,1))
    flags='1'+'10'+bits(5,6)+'01'+bits(16,6)+'10'+bits(41,6)+'0'
    rgb3=cr_ip(2,1,1,4,0x30002,msb(flags))
    emit('RIP','.rip',rgb3,2,1,[(167,65,23,255)]*2,'rUGP CRip RGB3 6-7-6 基值扩展',(1,4))

    p=(71,87,47,107)
    q=(19,107,115,255)
    control=('1'+bits(53,7)+'1'+'01'+bits(11,6)+'01'+bits(21,6)+'01'+bits(17,6)+'0'+'00'
             +'01'+'1'+'01'+bits(28,6)+'01'+bits(26,6)+'01'+bits(4,6)+'0')
    coded=msb(control)
    alpha_rip=cr_ip(7,8,4,2,0x20003,pack(4+len(coded))+coded+bytes((0,2,1,1,2)),second=(3,2))
    zero=(0,0,0,0)
    emit('RIP','.rip',alpha_rip,3,2,[p,p,zero,zero,q,q],
         'rUGP CRip RGBA2 分离控制数据、分行 Alpha 和透明游程',(4,2))

    # Quantizer one maps the chroma indices 3 and 2 to 4 and 2.
    literal='0'+'1'+rip_signed(4)+'10'+rip_int(3)+'10'+rip_int(2)
    flags=rip_int(1)+literal+rip_int(2)+rip_int(3)+'111'
    rev=cr_ip007(3,2,2,flags)
    emit('RIP','.rip',rev,3,2,[(19,9,27,255)]*6,
         'rUGP CRip007 RGB 量化色度、行间参考及复用')

    flags=('1'+rip_signed(12)+rip_int(2)+'0'+'1'+rip_signed(1)+'0'+'0'+'0'+'1')
    rev_a=cr_ip007(4,3,3,flags,clip=(1,1,2,1))
    pixels=[zero]*12
    pixels[5]=(7,3,7,96)
    pixels[6]=(3,1,3,96)
    emit('RIP','.rip',rev_a,4,3,pixels,'rUGP CRip007 RGBA 写入子框、非端点 Alpha 和行缓冲')
    reject('rip_truncated_sia.sia',sia[:-2])
    reject('rip_truncated_007.rip',rev_a[:-1])
    reject('rip_unsupported_runtime_class.rip',sia[:10]+b'CRix'+sia[14:])

    (root/'混合封包').mkdir(exist_ok=True)
    with zipfile.ZipFile(root/'混合封包'/'pictures.zip','w',zipfile.ZIP_DEFLATED) as archive:
        for row in cases:
            for file in sorted((root/row['selected']).iterdir()):
                archive.write(file,f"{row['id']}/{file.name}")
        archive.writestr('unrelated/layer.dpak',psb(3,{'wrong.png':Chunk(png(1,1,[(9,6,1,255)]))}))
    (root/'反例封包').mkdir(exist_ok=True)
    with zipfile.ZipFile(root/'反例封包'/'invalid.zip','w',zipfile.ZIP_DEFLATED) as archive:
        for path in invalid+[Path('反例')/'layer.dpak']:
            archive.write(root/path,path.name)
    dump(root/'图片样本.json',cases)


def collect_assets(project):
    assets=lines(project/'assets.jsonl')
    index={row['id']:row for row in lines(project/'整理结果'/'资源清单.jsonl')}
    return assets,index


def check_complete(project):
    assert read(project/'运行结果.json')['unexportedEntries']==0,project
    assert not read(project/'整理结果'/'整理报告.json').get('issues'),project


def verify_asset(case,project,asset,index):
    assert asset['kind']=='image' and not asset['error'] and asset.get('payloadReader')==case['owner'],asset
    assert [asset['offsetX'],asset['offsetY']]==case['expectedOffset'],asset
    raw=Path(asset['rawPath'])
    assert sha256(raw.read_bytes()).hexdigest()==case['sourceSha256'],raw
    exported=project/'整理结果'/index[asset['id']]['output']
    with Image.open(exported) as decoded:
        assert decoded.size==(case['width'],case['height']),exported
        assert sha256(decoded.convert('RGBA').tobytes()).hexdigest()==case['expectedPixels'],exported


def verify(root,out,cmd):
    cases=read(root/'图片样本.json')
    references={r['id']:r for r in read(root/'原版像素对照.json')}
    out.mkdir(parents=True,exist_ok=True)
    mixed=out/'mixed'
    run(*cmd,'--extract',root/'混合封包','--output',mixed,'--rules-only','--no-compose')
    check_complete(mixed)
    mixed_assets,mixed_index=collect_assets(mixed)
    report=[]
    for case in cases:
        key=case['id']
        reference=references[key]
        assert reference.get('owner')==case['owner'] and reference['decoded']==reference['expected'],reference
        source=root/case['source']
        folder=root/case['selected']
        scan=out/(key+'.json')
        run(*cmd,'--scan',folder,'--report',scan,'--rules-only')
        assert any(row['reader']==case['owner'] and row['source']==source.name and row['result']=='header-read'
                   for row in read(scan)['readerTrials']),read(scan)['readerTrials']
        project=out/key
        run(*cmd,'--extract',folder,'--output',project,'--rules-only','--no-compose')
        check_complete(project)
        assets,index=collect_assets(project)
        asset,=(a for a in assets if a.get('payloadReader')==case['owner'])
        verify_asset(case,project,asset,index)
        asset,=(a for a in mixed_assets if a.get('payloadReader')==case['owner'] and
                 Path(a['originalName']).parts==(key,source.name))
        verify_asset(case,mixed,asset,mixed_index)
        report.append(dict(**case,referenceMode=reference['referenceMode'],referencePixels=reference['decoded'],
                           reference='GARbro 读取并逐像素核对，独立复读整理图像',
                           implementation='EmoteDrefPictures.cs' if case['tag']=='DREF' else 'RugpRipPictures.cs',
                           scope=case['variant'],category=mixed_index[asset['id']]['category'],packaged=True))
    negative_scan=out/'反例.json'
    run(*cmd,'--scan',root/'反例','--report',negative_scan,'--rules-only')
    assert not any(row['reader'] in OWNERS.values() and row['result']=='header-read'
                   for row in read(negative_scan)['readerTrials'])
    for folder in ('反例','反例封包'):
        project=out/folder
        run(*cmd,'--extract',root/folder,'--output',project,'--rules-only','--no-compose')
        values,_=collect_assets(project)
        assert not any(a.get('payloadReader') in OWNERS.values() and not a['error'] for a in values),values
    dump(out/'图片验收明细.json',report)
    print(f'{len(OWNERS)} types; {len(report)} folders; {len(report)} nested')


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root)
    else:
        verify(root,Path(sys.argv[3]),sys.argv[4:])
