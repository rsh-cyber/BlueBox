"""Verify standalone rUGP RIO archives and legacy Musica byte-negated PAK archives."""
from pathlib import Path
import sys

from pc_archive_folder_ports import IMAGE, digest, dump, make_png, pack, row, verify


OWNER_RIO='ArcFormats|GameRes.Formats.Rugp.RioOpener'
OWNER_PAK='ArcFormats|GameRes.Formats.Musica.PakOpener'


def rio_name(text,extended=False):
    raw=text.encode('cp932')
    if extended or len(raw)>=255:
        return pack('BH',255,len(raw))+raw
    return bytes((len(raw),))+raw


def rio_archive(nodes,version=0,extended_class=False):
    header=bytearray(pack('I',0x596e32cd))
    if version:
        header+=pack('H',version)
        if version>=0x11:
            header+=pack('H',0)
    classes={}
    used=2
    placements=[]
    body=bytearray()

    def runtime_class(name):
        nonlocal used
        if name in classes:
            i=classes[name]
            return pack('HI',0x7fff,0x80000000|i) if extended_class else pack('H',0x8000|i)
        classes[name]=used
        used+=1
        raw=name.encode('ascii')
        return pack('3H',0xffff,1,len(raw))+raw

    def node_group(nodes):
        nonlocal used
        header.extend(pack('H',len(nodes)))
        for text,cls,data,children,subtype in nodes:
            used+=1
            header.extend(rio_name(text,extended=(text=='設定')))
            header.extend(pack('H',subtype|(8 if data is not None else 0)))
            if subtype==1:
                header.extend(pack('IH',0,0x1e57))
            elif subtype&0x8000:
                header.append(0)
            else:
                header.extend(pack('H',0))
            header.extend(runtime_class(cls))
            if data is not None:
                placements.append((len(header),len(body),len(data)))
                header.extend(bytes(8))
                body.extend(data)
            node_group(children)

    header.extend(runtime_class('CrelicUnitedGameProject'))
    used+=1
    node_group(nodes)
    header.extend(pack('I5H',0x20,*([0]*5)))
    for marker,begin,size in placements:
        offset=len(header)+begin
        header[marker:marker+8]=pack('II',offset,size)
    return bytes(header+body)


def negate(data):
    return bytes((-x)&255 for x in data)


def rip_sia(a,b,c):
    data=bytes((0,a,2,0,b,1,c,1))
    return (pack('I3H',0x29f6cba4,0xffff,1,4)+b'CRip'
            +pack('I6H3I',1,0,0,2,2,0,0,1,len(data),0)+data)


def musica_archive(entries):
    directory=bytearray(pack('I',len(entries)))
    body=bytearray()
    for name,data,padding,gap in entries:
        body+=bytes([0x9f])*gap
        name=name.encode('cp932')+b'\0'
        fields=name+pack('II',len(data),len(body))+padding
        directory+=pack('I',len(fields))+fields
        body+=data
    return negate(directory+body)


def create(root):
    root.mkdir(parents=True,exist_ok=True)
    cases,invalid=[],[]

    def write(folder,relative,body):
        target=root/folder/relative
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(body)

    def emit(tag,owner,name,body,rows,variant):
        key=f'archive_wave_{len(cases):02d}'
        relative=Path(key)/name
        write('构造输入',relative,body)
        cases.append(dict(tag=tag,id=key,owner=owner,source=relative.as_posix(),sample='构造文件',
                          sourceSha256=digest(body),rows=rows,variant=variant))

    def reject(tag,owner,name,body):
        relative=Path(f'invalid_{len(invalid):02d}')/name
        write('反例',relative,body)
        invalid.append(dict(tag=tag,owner=owner,source=relative.as_posix()))

    a=make_png(2,1,bytes.fromhex('4d271487 0a1f678d'))
    b=make_png(2,1,bytes.fromhex('b1d626b7 c19b34fb'))
    text=b"Preferences for the visible menu.\r\n"
    rip1,rip2=rip_sia(53,94,71),rip_sia(61,128,219)
    rio=rio_archive([
        ('objects','CObjectOcean',None,[('one.rip','CRip',rip1,[],0),('two.rip','CRip',rip2,[],1)],0),
        ('unused.png','CRioPng',a,[],0),
    ])
    emit('RIO',OWNER_RIO,'univ.rio',rio,[row('objects/one.rip',rip1,IMAGE),row('objects/two.rip',rip2,IMAGE)],
         'rUGP RIO 明文类表、递归目录、复用短类标记及本机原版类筛选')
    newer=rio_archive([
        ('設定','CBoxOcean',None,[('a.rip','CRip',rip1,[],0x8000),('b.rip','CRip',rip2,[],0)],0),
    ],version=0x11,extended_class=True)
    emit('RIO',OWNER_RIO,'title.rio',newer,[row('設定/a.rip',rip1,IMAGE),row('設定/b.rip',rip2,IMAGE)],
         'rUGP RIO 明文 0x11 版本、CP932、扩展类标记和直接地址')
    bad_root=bytearray(newer)
    bad_root[bad_root.index(b'CrelicUnitedGameProject')]=ord('X')
    reject('RIO',OWNER_RIO,'bad_root.rio',bad_root)
    reject('RIO',OWNER_RIO,'short_tree.rio',rio[:59])
    reject('RIO',OWNER_RIO,'bad_locators.rio',newer[:-16])

    entry=[('頁面/one.png',a,b'\xf0\x09',3),('config.txt',text,b'',7)]
    q=musica_archive(entry)
    emit('PAK',OWNER_PAK,'assets.pak',q,[row('頁面/one.png',a,IMAGE),row('config.txt',text)],
         'Musica PAK 变长 CP932 项、目录填充、区段空隙及资料逐字节取负')
    entries=[('image.png',b,b'\x07\x91\x4e',0)]
    pic=musica_archive(entries)
    emit('PAK',OWNER_PAK,'graphics.pak',pic,[row('image.png',b,IMAGE)],
         'Musica PAK 单项目录及原版 PNG 字节')
    reject('PAK',OWNER_PAK,'bad_index.pak',q[:4]+negate(pack('I',3))+q[8:])
    reject('PAK',OWNER_PAK,'short_tail.pak',q[:-1])
    reject('PAK',OWNER_PAK,'bad_name.pak',musica_archive([('../outside.txt',text,b'',0)]))
    dump(root/'构造样本期望.json',cases)
    dump(root/'反例期望.json',invalid)


if __name__=='__main__':
    action,root=sys.argv[1],Path(sys.argv[2])
    if action=='create':
        create(root)
    else:
        verify(root,Path(sys.argv[3]),sys.argv[4:],action=='baseline','RioAndMusicaArchives.cs')
