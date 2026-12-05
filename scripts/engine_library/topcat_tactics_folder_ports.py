"""TopCat packages and Tactics archive versions with independent byte references."""
from pathlib import Path
import hashlib
import struct
import sys

from fairytale_and_aqua_folder_ports import lzss, make_voice
from legacy_archive_folder_ports import verify
from topcat_spd_folder_ports import color_run, spd_literal
from unity_companion_folder_ports import img
from verify_audio_folder_ports import dump, lines, read, run


def u32(*values):
    return struct.pack('<'+'I'*len(values),*values)


def sha(value):
    return hashlib.sha256(value).hexdigest().upper()


def char(value):
    return value.encode('cp932')


def tcd_script(clear):
    rotated=bytes(((v<<1)|(v>>7))&255 for v in clear)
    return u32(len(clear))+spd_literal(rotated)


def tcd_ogg_crc(clear):
    out=bytearray(clear)
    pos=0
    while pos<len(out):
        assert out[pos:pos+4]==b'OggS'
        out[pos+22:pos+26]=b'\x29\xf4\xdd\x76'
        length=out[pos+26]
        pos+=27+length+sum(out[pos+27:pos+27+length])
    assert pos==len(out)
    return out


def tcd_image(data,slot,key):
    coded=bytearray(data)
    if key is None:
        q=(data[16]+data[18])&255
        assert q
        for i in range(4):coded[i]=(coded[i]+q)&255
    else:
        for i in range(5):
            v=struct.unpack_from('<I',data,4*i)[0]
            struct.pack_into('<I',coded,4*i,(v-key*(slot+3+i))&0xffffffff)
    return coded


def tcd_archive(version,blocks):
    fixed=version==3
    index=bytearray()
    columns=5 if fixed else 4
    header=bytearray(b'TCD'+bytes((48+version,))+u32(sum(len(items) for groups in blocks.values() for _,items in groups))+bytes(32*columns))
    payload=bytearray()
    pending=[]
    for section in range(columns):
        if section not in blocks:continue
        groups=blocks[section]
        offset=len(header)+len(index)
        dir_width=17 if fixed else 0
        file_width=29 if fixed else 0
        dir_names=bytearray()
        descriptors=bytearray()
        names=bytearray()
        pointers=[]
        start=len(payload)
        for name,items in groups:
            title=char(name)+b'\0'
            dir_names.extend(title.ljust(dir_width,b'\0') if fixed else title)
            descriptors.extend(u32(len(items),len(names),len(pointers),0))
            for tag,raw in items:
                target=char(tag)+b'\0'
                names.extend(target.ljust(file_width,b'\0') if fixed else target)
                pointers.append(len(payload))
                payload.extend(raw)
        pointers.append(len(payload))
        if not fixed:
            dir_width=len(dir_names)
            file_width=len(names)
        key=(178+13*section)&255
        for text in (dir_names,names):
            for n in range(len(text)):text[n]=(text[n]+key)&255
        index.extend(dir_names+descriptors+names)
        pending.append((len(index),pointers))
        index.extend(bytes(4*len(pointers)))
        size=len(payload)-start
        count=len(pointers)-1
        record=(size,offset,len(groups),dir_width,count,file_width) if fixed else (
            size,count,len(groups),offset,dir_width,file_width)
        struct.pack_into('<6I',header,8+32*section,*record)
    for at,pointers in pending:
        struct.pack_into('<'+'I'*len(pointers),index,at,*(v+len(header)+len(index) for v in pointers))
    return header+index+payload


def xor(data,key):
    return bytes(byte^key[i%len(key)] for i,byte in enumerate(data))


def tactics_legacy(width,rows,key):
    wire=bytearray()
    if width==0:
        index=bytearray(b'separate\0')
        for name,data,packed in rows:index.extend(char(name)+b'\0')
        encoded=lzss(bytes(~(b+5)&255 for b in index))
        offset=32+len(encoded)+16*len(rows)
        locations=bytearray()
        for name,data,packed in rows:
            layer=lzss(data) if packed else data
            locations.extend(u32(offset+len(wire),len(layer),len(data) if packed else 0,0))
            wire.extend(layer)
    else:
        index=bytearray(key+b'\0')
        locations=b''
        for name,data,packed in rows:
            layer=lzss(data) if packed else data
            text=char(name)
            index.extend(u32(len(wire),len(layer),len(data) if packed else 0,len(text)))
            if width==24:index.extend(bytes((0xaa,0xbc,0x80,0xff,0x92,0xfa,0xdd,0x9a)))
            index.extend(text)
            wire.extend(xor(layer,key))
        encoded=bytes(b^255 for b in lzss(index))
    return b'TACTICS_ARC_FILE'+u32(len(encoded),len(index),len(rows),0)+encoded+locations+wire


def varint(n):
    result=bytearray()
    while n>=128:
        result.append(128|(n&127))
        n>>=7
    result.append(n)
    return result


def snappy_literal(data):
    size=len(data)-1
    if size<60:
        return bytes((size<<2,))+data
    width=max(1,(size.bit_length()+7)//8)
    return bytes(((59+width)<<2,))+size.to_bytes(width,'little')+data


def snappy_repeated():
    source=b'ABCD'
    lengths=(8,12,16)
    wire=varint(len(source)+sum(lengths))+snappy_literal(source)
    wire+=bytes(((lengths[0]-4)<<2|1,4))
    wire+=bytes(((lengths[1]-1)<<2|2,))+struct.pack('<H',4)
    wire+=bytes(((lengths[2]-1)<<2|3,))+u32(4)
    return bytes(wire),source*((len(source)+sum(lengths))//4)


def tactics_ordered(rows,password,custom):
    wire=bytearray(b'TACTICS_ARC_FILE')
    key=char(password)
    for name,raw,mode in rows:
        if mode==0:
            compressed=raw
        elif mode==1:
            compressed=varint(len(raw))+snappy_literal(raw) if custom else lzss(raw)
        else:
            compressed,same=snappy_repeated()
            assert custom and same==raw
        label=char(name)
        wire.extend(u32(len(compressed),len(raw) if mode else 0,len(label),0,0)+label+xor(compressed,key))
    wire.extend(bytes(20))
    return wire


def create(root,ogg_file,schemes,keys):
    root.mkdir(exist_ok=True,parents=True)
    owners=read(root.parent/'封包第五十九批类型.json')
    profiles=read(schemes)
    topkeys=read(keys)
    sound=make_voice()
    ogg=ogg_file.read_bytes()
    png=img('PNG',(167,27,40))
    ini=b'[Render]\nColor=1\nGamma=1.25\n'
    scene=b'[Demo]\nOrder=0\nDirectory=scene\n'
    pic,expected=color_run(b'SPDC',1,False)
    cases=[]
    def row(name,raw,category):
        return dict(name=name,sha256=sha(raw),category=category)
    def add(tag,name,wire,rows,variant,**extra):
        c=f'case{len(cases)+1:03d}'
        dest=root/'构造输入'/c/name
        dest.parent.mkdir(parents=True,exist_ok=True)
        dest.write_bytes(wire)
        cases.append(dict(id=c,source=c+'/'+name,tag=tag,owner=owners[tag],rows=rows,sample='构造文件',variant=variant,**extra))
    def tcd_graphic(name):
        return dict(name=name,category='其他图像',referenceSha256=sha(pic),
            expectedRefPixels=sha(expected.tobytes('raw','BGRA')).lower(),expectedPixels=sha(expected.tobytes()).lower(),
            previewOwner='ArcFormats|GameRes.Formats.TopCat.SpdFormat')

    for version,k in ((2,None),*[(3,x) for x in topkeys]):
        blocks={0:[('script',[('start',tcd_script(ini))])],
                1:[('script',[('scene_01',tcd_script(scene))])],
                2:[('graphic',[('image',tcd_image(pic,0,k)),('tile',tcd_image(pic,1,k))])],
                3:[('voice',[('VO01',tcd_ogg_crc(ogg))]),('BGM',[('mix',tcd_ogg_crc(ogg))])]}
        rows=[row('script/start.TCT',ini,'脚本与配置'),row('script/scene_01.TSF',scene,'脚本与配置'),
              tcd_graphic('graphic/image.SPD'),tcd_graphic('graphic/tile.SPD'),row('voice/VO01.OGG',ogg,'语音'),
              row('BGM/mix.OGG',ogg,'音乐')]
        if version==3:
            blocks[4]=[('voice',[('v02',sound)])]
            rows.append(row('voice/v02.WAV',sound,'语音'))
        add('TCD','resources.tcd',tcd_archive(version,blocks),rows,
            f'TCD{version} 的名称与分组、脚本、语音 CRC 和 '+('按字节图像头' if k is None else '按条目位置的图像头恢复'))

    for width in (0,16,24):
        rows=[('voice.wav',sound,False),('表.png',png,True),('render.ini',ini,True)]
        add('ARC/Tactics','bundle.adf' if width==24 else 'bundle.arc',tactics_legacy(width,rows,b'MarkerX'),
            [row(name,raw,cat) for (name,raw,p),cat in zip(rows,('语音','其他图像','脚本与配置'))],
            f'索引行宽 {width}，内置索引参数或分离式目录')
    for i,profile in enumerate(profiles):
        pwd,custom=profile['Password'],profile['Custom']
        packed,same=snappy_repeated()
        rows=[('voice.wav',sound,0),('tile.png',png,1),('render.ini',same if custom else ini,2 if custom else 1)]
        add('ARC/Tactics/2','bundle.arc',tactics_ordered(rows,pwd,custom),
            [row(name,raw,cat) for (name,raw,p),cat in zip(rows,('语音','其他图像','脚本与配置'))],
            f'常见方案第 {i+1} 组，'+('字面与三类回引块' if custom else 'LZSS'),
            referencePassword=pwd,referenceCustom=custom)

    negative=root/'反例'
    (negative/'TCD').mkdir(parents=True,exist_ok=True)
    (negative/'TCD/bad.tcd').write_bytes(tcd_archive(3,{3:[('voice',[('broken',ogg[:-1])])],4:[('voice',[('v02',sound)])]}))
    (negative/'Tactics').mkdir(parents=True,exist_ok=True)
    (negative/'Tactics/bad.arc').write_bytes(tactics_ordered([('sound.wav',sound,0),('frame.png',png,1)],'unlisted-221',False))
    (negative/'Tactics/voice.wav').write_bytes(sound)
    dump(root/'构造样本期望.json',cases)


if __name__=='__main__':
    folder=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(folder,*map(Path,sys.argv[3:]))
    else:
        out=Path(sys.argv[3]); cli=sys.argv[4:]
        status=verify(folder,out,cli,sys.argv[1]=='recheck')
        if not status:
            for engine,n in (('TCD',1),('Tactics',2)):
                base=out/('反例'+engine)
                run(*cli,'--extract',folder/'反例'/engine,'--output',base,'--rules-only','--no-compose')
                assert read(base/'运行结果.json')['unexportedEntries']==n
                clip,=lines(base/'assets.jsonl')
                assert clip['kind']=='audio' and not clip['error']
        raise SystemExit(status)
