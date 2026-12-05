"""Archive proof fixtures for Koei, Lambda, U-Me Soft, Weapon and Studio FOMA."""
import hashlib
from pathlib import Path
import struct
import sys

from PIL import Image

from fairytale_and_aqua_folder_ports import lzss, make_voice
from legacy_archive_folder_ports import verify
from legacy_audio_folder_ports import ike_literals
from companion_graphic_archive_folder_ports import uint, fixed
from unity_companion_folder_ports import img
from verify_audio_folder_ports import dump, lines, read, run


def sha(data):
    return hashlib.sha256(data).hexdigest().upper()


def bank_indices(size,width,height,slot):
    palette=bytes(v for c in range(256) for v in ((37*c)%256,(13*c)%256,(31*c)%256,0))
    top_down=b''.join(bytes(((y+slot)%256,))*(width//2)+bytes(((y+slot+9)%256,))*(width-width//2)
                      for y in range(height))
    bitmap=Image.frombytes('P',(width,height),top_down)
    bitmap.putpalette([v for c in range(256) for v in ((31*c)%256,(13*c)%256,(37*c)%256)])
    raw=palette+b''.join(top_down[i:i+width] for i in range(len(top_down)-width,-1,-width))
    assert len(raw)<=size
    return raw.ljust(size,b'\0'),bitmap.convert('RGBA')


def small_koei_wave(stored_size,source):
    pcm_bytes=stored_size-28
    assert pcm_bytes%2==0 and pcm_bytes>0
    pcm=(source*((pcm_bytes+len(source)-1)//len(source)))[:pcm_bytes]
    wave=b'RIFF'+uint(stored_size+8)+b'WAVEfmt '+uint(16)+struct.pack('<HHIIHH',1,1,22050,44100,2,16)+b'data'+uint(pcm_bytes)+pcm
    return wave[16:],wave


def lambda_block(method,plain):
    if method==b'1':wire=lzss(plain)
    elif method==b'2':
        symbols=sorted(set(plain))
        assert len(symbols)==2
        a,b=symbols
        path='1'+f'0{a:08b}0{b:08b}'+''.join('0' if n==a else '1' for n in plain)
        limit=len(path)
        wire=(int(path,2)<<(-limit%8)).to_bytes((limit+7)//8,'big')
    else:wire=plain
    return b'_AF'+method+struct.pack('<3H',10+len(wire),0,len(plain))+wire


def lambda_pack(index_mode,entries):
    layout=bytearray()
    body=bytearray()
    for name,plain,wire in entries:
        row=b'$LapF__\0'+bytes(8)+uint(len(plain),len(wire),len(body))+bytes(8)
        layout+=row+fixed(name,260)
        body+=wire
    table=lambda_block(index_mode,layout)
    footer=b'$LapI__\0'+uint(len(entries),8+len(body),len(layout),len(table))+bytes(16)
    return b'$LapH__\0'+body+table+footer


def ume_bin(entries):
    sectors=bytearray(2048)
    struct.pack_into('<I',sectors,0,(len(entries)+1)<<16)
    table=bytearray()
    for id,body in entries:
        table+=uint(id,len(sectors)//2048,len(body))
        sectors+=body+bytes(-len(body)%2048)
    sectors[12:12+len(table)]=table
    return sectors


def foma_pe(archive,entries,table_offset=16,relocate=False):
    base=0x480000 if relocate else 0x400000
    rva=0x2000 if relocate else 0x1000
    storage=bytearray(512)
    archive_bytes=archive.encode('cp932')+b'\0'
    storage[104:104+len(archive_bytes)]=archive_bytes
    ptr=128
    start=0
    for i,(name,body) in enumerate(entries):
        raw=name.encode('cp932')+b'\0'
        storage[ptr:ptr+len(raw)]=raw
        struct.pack_into('<III',storage,table_offset+i*12,base+rva+ptr,start,len(body))
        ptr+=len(raw)
        start+=len(body)
    exe=bytearray(512)
    exe[:2]=b'MZ'
    struct.pack_into('<I',exe,0x3c,128)
    exe[128:132]=b'PE\0\0'
    struct.pack_into('<HHIIIHH',exe,132,0x14c,1,0,0,0,224,0x0102)
    h=152
    struct.pack_into('<H',exe,h,0x10b)
    struct.pack_into('<IIIIII',exe,h+16,0,0,rva,base,0x1000,0x200)
    struct.pack_into('<HHHHHH',exe,h+40,4,0,1,0,4,0)
    struct.pack_into('<IIIHHIIIIII',exe,h+56,rva+0x1000,0x200,0,2,0,0x100000,0x1000,0x100000,0x1000,0,16)
    struct.pack_into('<8sIIIIIIHHI',exe,h+224,b'.rdata',512,rva,512,512,0,0,0,0,0x40000040)
    return exe+storage


def weapon_tile(width,height,n):
    colors=[(n*11%32,31,0),(31,n*7%32,31),(0,0,(11+2*n)%32)]
    pair=[]
    for red,green,blue in colors:
        sample=(red<<10)|(green<<5)|blue
        lo,hi=sample&255,sample>>8
        pair.append(bytes((((hi>>2)|(lo&192)),((lo&63)<<2)|(hi&3))))
    expanded=[tuple((v<<3)|(v>>2) for v in color)+(255,) for color in colors]
    result=Image.new('RGBA',(width,height))
    raw=bytearray()
    for y in range(height):
        c=(3*y)//height
        raw+=pair[c]*width
        result.paste(expanded[c],(0,y,width,y+1))
    return raw,result


def create(root,tables):
    root.mkdir(parents=True,exist_ok=True)
    types=read(root.parent/'封包第四十八批类型.json')
    tables=read(tables)
    result=[]
    png=img('PNG',(28,101,143))
    wav=make_voice()
    note='試験用メニューと資料'.encode('cp932')
    standard_png='GameRes|GameRes.PngFormat'

    def row(name,content,category):
        return dict(name=name,sha256=sha(content),category=category)

    def pixel(name,raw,im,category='其他图像'):
        return dict(name=name,category=category,referenceSha256=sha(raw),previewOwner=standard_png,
                    expectedRefPixels=sha(im.tobytes('raw','BGRA')).lower(),expectedPixels=sha(im.tobytes()).lower())

    def emit(tag,leaf,parts,rows,variant,companions=None,**evidence):
        case=f'case{len(result)+1:03d}'
        source=case+'/'+leaf
        p=root/'构造输入'/source
        p.parent.mkdir(exist_ok=True,parents=True)
        with p.open('wb') as target:
            for item in parts:target.write(item)
        for name,data in (companions or {}).items():
            (p.parent/name).write_bytes(data)
        result.append(dict(id=case,tag=tag,owner=types[tag],source=source,rows=rows,
                           sample='构造文件',variant=variant,**evidence))

    values=[bank_indices(0x4b400,640,480,i*19) for i in range(2)]
    emit('YK','DATA01.YK',(data for data,_ in values),
         [pixel(f'{i:05d}.BMP',data,im) for i,(data,im) in enumerate(values)],'两张 640×480 调色板位图')

    for bank in ('DATA02','DATA03','DATA04','DATA05'):
        start=0
        parts=[]
        rows=[]
        for i,end in enumerate(tables['koeiEnds'][bank]):
            size=end-start
            name=f'{bank}#{i:04d}'
            if bank=='DATA02':
                key=str(i)
                shape=[128,192] if i>=189 else tables['koeiFrames'].get(key)
                if i>=11 or key in tables['koeiFrames']:name+='.BMP'
                if shape:
                    data,im=bank_indices(size,*shape,i)
                    expected=pixel(name,data,im)
                else:
                    if name.endswith('.BMP'):
                        # Raw entries with no geometry remain independent, valid BMP files.
                        p=Image.new('RGB',(6,4),(120,50,200))
                        from io import BytesIO
                        tmp=BytesIO()
                        p.save(tmp,'BMP')
                        data=tmp.getvalue()
                        assert len(data)<=size
                        data=data.ljust(size,b'\0')
                        data=data[:2]+uint(size)+data[6:]
                        expected=row(name,data,'其他图像')
                    else:
                        data=(b'list-info/'+uint(i)).ljust(size,b'\0')
                        expected=row(name,data,'其他资源')
            elif bank in ('DATA03','DATA04'):
                data=(b'EVENT_ITEM='+uint(i)+note).ljust(size,b'\0')
                expected=row(name,data,'其他资源')
                if bank=='DATA03':
                    body=bytearray(data)
                    for at in range(0,len(data)-3,4):
                        value=struct.unpack_from('<I',body,at)[0]
                        struct.pack_into('<I',body,at,value^0x012c4d65)
                    data=body
            else:
                name+='.WAV'
                data,whole=small_koei_wave(size,wav[44:])
                expected=row(name,whole,'其他音频')
            parts.append(data)
            rows.append(expected)
            start=end
        emit('YK',bank+'.YK',parts,rows,bank+' 固定目录及载荷核对')

    for name in ('heyacg.dat','eventcg.dat'):
        frames=tables['weaponFrames'][name]
        role='CG' if name=='eventcg.dat' else '其他图像'
        rows=[]
        parts=[]
        for i,shape in enumerate(frames):
            raw,im=weapon_tile(*shape,i)
            rows.append(pixel(f'{Path(name).stem}#{i:04d}',raw,im,role))
            parts.append(raw)
        emit('DAT/WEAPON',name,parts,rows,'按已知尺寸表定位图像、恢复 555 色彩和行方向',
             referenceMode='original-reflection')

    for compressed in (False,True):
        payload=bytearray(13)
        payload[2:5]=b'ike'
        payload[10:13]=bytes(((len(png)>>16)<<2,len(png)&255,(len(png)>>8)&255))
        wire=bytes(payload)+ike_literals(png) if compressed else png
        main=ume_bin([(6,wav),(12,wire)])
        emit('BIN/UME','graphic.bin',[main],
             [row('00006.wav',wav,'其他音频'),row('00012.png',png,'其他图像')],
             '2 KiB 扇区、原样 WAV 和 '+('IKE PNG' if compressed else '普通 PNG'))

    for method in (b'0',b'1'):
        raw=b'ACACCCACAACCAACCAC'
        notes=lambda_block(b'2',raw[:8])+lambda_block(b'0',raw[8:])
        entries=[('voice.wav',wav,lambda_block(b'1',wav)),('image.png',png,lambda_block(b'0',png)),
                 ('data/info.txt',raw,notes)]
        emit('LAX','game.lax',[lambda_pack(method,entries)],
             [row(n,x,('语音','其他图像','脚本与配置')[i]) for i,(n,x,_) in enumerate(entries)],
             '尾目录及原样、LZSS、Huffman、拼接段')

    foma=[('graphic.png',png),('voice_001.wav',wav),('event/config.txt',note)]
    for relocate in (False,True):
        leaf='media.arc' if relocate else 'GDATA.ARC'
        program='scene.exe' if relocate else 'classic.exe'
        at=32 if relocate else 16
        exe=foma_pe(leaf,foma,at,relocate)
        expect=[row(n,raw,category) for (n,raw),category in zip(foma,('其他图像','语音','脚本与配置'))]
        emit('ARC/FOMA',leaf,(raw for _,raw in foma),expect,
             '同目录 PE32 的文件名和表指针，覆盖两个基址和偏移',
             {program:exe},referenceProgram=program,referenceTable=512+at)
    reject=root/'参照歧义'
    reject.mkdir(exist_ok=True)
    leaf='media.arc'
    (reject/leaf).write_bytes(b''.join(raw for _,raw in foma))
    (reject/'normal.exe').write_bytes(foma_pe(leaf,foma))
    alternate=[(n.replace('graphic','cg'),data) for n,data in foma]
    (reject/'other.exe').write_bytes(foma_pe(leaf,alternate,relocate=True))
    dump(root/'构造样本期望.json',result)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(root,Path(sys.argv[3]))
    else:
        output=Path(sys.argv[3])
        cmd=sys.argv[4:]
        rc=verify(root,output,cmd,sys.argv[1]=='recheck')
        if not rc:
            report=output/'参照歧义.json'
            run(*cmd,'--scan',root/'参照歧义','--report',report,'--rules-only')
            trials=read(report)['readerTrials']
            assert not any(t['reader'].endswith('Foma.ArcOpener') and t['reason']=='accepted' for t in trials)
            assert any('多个满足条件的 FOMA 目录' in t['detail'] for t in trials)
        raise SystemExit(rc)
