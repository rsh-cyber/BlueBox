"""Compare resource archives to the local reference, starting from folder selection."""
from pathlib import Path
import struct
import sys
import zlib

from PIL import Image

from colormap_folder_ports import put_triangle
from compressed_archive_folder_ports import PNG, sha
from graphics_container_folder_ports import blob, iaf
from legacy_archive_folder_ports import lzss, pack, reserve, verify
from legacy_audio_folder_ports import half
from additional_archive_payload_folder_ports import make_wav
from supplemental_archive_folder_ports import fixed_bytes
from verify_audio_folder_ports import dump, read


def deflate(data):
    return zlib.compress(data,wbits=-15)


def slz(data):
    flags=bytearray()
    body=bytearray()
    pos=data.index(bytes(3))
    pieces=[(1,bytes([value])) for value in data[:pos]]
    pieces.append((0,half(0x1700)))
    pieces.extend((1,bytes([value])) for value in data[pos+3:])
    for at in range(0,len(pieces),8):
        group=pieces[at:at+8]
        flags.append(sum(kind<<i for i,(kind,_) in enumerate(group)))
        body+=b''.join(payload for _,payload in group)
    return b'LZS\0'+pack(len(data),len(body),len(flags))+flags+body


def build(root):
    root.mkdir(exist_ok=False)
    owners=read(root.parent/'封包第三十二批类型.json')
    cases=[]
    voice=make_wav(1,22050)
    label='立ち位置を変更する\n'.encode('cp932')
    sprite=Image.new('RGB',(8,4))
    sprite.putdata([((31*i+25)&255,(47*i+18)&255,(13*i+39)&255) for i in range(32)])
    jpeg_free=blob(sprite)
    bitmap=blob(sprite,'BMP')
    v=('vo_0001.wav',voice,'语音')
    p=('figure.png',jpeg_free,'其他图像')
    s=('dialog.txt',label,'脚本与配置')

    def emit(tag,leaf,data,items,variant,sides=(),scheme=None):
        code=f'bundles_{len(cases):02d}'
        folder=root/'构造输入'/code
        folder.mkdir(parents=True)
        (folder/leaf).write_bytes(data)
        rows=[]
        for name,body,cat,*optional in items:
            row=dict(name=name,category=cat)
            if body is not None:
                row['sha256']=sha(body).upper()
            if optional:
                row.update(optional[0])
            rows.append(row)
        case=dict(id=code,tag=tag,owner=owners[tag],sample='构造文件',variant=variant,
                  source=f'{code}/{leaf}',sourceSha256=sha(data),rows=rows)
        if scheme:
            case['referenceScheme']=scheme
        if sides:
            case['companionFiles']=[dict(name=name,sha256=sha(body)) for name,body in sides]
            for n,d in sides:
                (folder/n).write_bytes(d)
        cases.append(case)

    def nekowire(data):
        encoded=bytearray(zlib.compress(data)+pack(len(data)))
        mask=len(encoded)//8+34
        for i in range(4):
            encoded[i]^=(mask<<(i*3))&255
        return encoded

    for version in (b'A',b'S'):
        items=[v,('青空.png',p[1],p[2])] if version==b'A' else [v]
        layout=[]
        for name,data,_ in items:
            cp=name.encode('cp932')+b'\0'
            mask=sum(ch if ch<128 else ch-256 for ch in cp)&0xffffffff
            layout.append((cp,nekowire(data),mask))
        length=sum(12+len(cp) for cp,_,_ in layout)
        at=(14 if version==b'A' else 10)+length
        directory=bytearray()
        body=bytearray()
        for name,encoded,mask in layout:
            directory+=pack(len(name))+name+pack(at^mask,len(encoded)^mask)
            at+=len(encoded);body+=encoded
        data=b'NEKOPACK4'+version+(pack(length) if version==b'A' else b'')+directory+body
        emit('NEKOPACK/4','bundle.pak',data,items,
             'A 型多条及 CP932 有符号名称掩码' if version==b'A' else 'S 型单记录共享长度字段')

    wrapped=b'fACE'+put_triangle(bitmap)[4:]
    table=pack(2,16,16+len(wrapped),16+len(wrapped)+len(voice))
    emit('BMX/TRIANGLE','voice.bmx',table+wrapped+voice,
         [('voice#0000',bitmap,'其他图像'),('voice#0001.wav',voice,'语音')],
         '完整偏移边界、原样语音及滚动字节的 fACE 图像')

    native,cgi=iaf(12,2,'')
    preview=cgi.convert('RGBA')
    iaf_owner='ArcFormats|GameRes.Formats.Triangle.IafFormat'
    for width in (20,32):
        items=[]
        frame=b'\0'*8+native[8:]
        one=pack(len(frame)-12)+frame[8:]
        two=native[:8]+bytes(8)+pack(len(native)-12)+native[8:]
        rows=[('base.bmp',1,bitmap,bitmap),('near.bin',0,one,frame),('far.bin',2,two,native)]
        pos=4+width*len(rows)
        directory=bytearray()
        payload=bytearray()
        for name,mode,wire,raw in rows:
            directory+=fixed_bytes(name,width-4)+pack((mode<<30)|pos)
            payload+=wire;pos+=len(wire)
            pix=dict(expectedPixels=sha(preview.tobytes()),previewOwner=iaf_owner) if mode!=1 else {}
            items.append((name,raw,'其他图像',pix))
        emit('CGF','gallery.cgf',pack(len(rows))+directory+payload,items,
             f'{width} 字节记录、原样及两种重建的 IAF 头')

    members=[v,('素材/青空.png',p[1],p[2]),s]
    at=0
    table=bytearray()
    payload=bytearray()
    for name,data,cat in members:
        table+=name.encode('cp932')+b'\0'+pack(at,len(data))
        payload+=data;at+=len(data)
    amkey=0x9d
    emit('AM/Leaf','bundle.am',b'am00'+pack(len(table))+bytes([amkey])+bytes(b^amkey for b in table)+payload,
         members,'CP932 层级目录单字节变换和相对偏移，明文载荷')

    def leaf_a_row(name,wire,unpacked,category,mode):
        return name,wire,(name,unpacked,category),mode

    keys=bytes((3,7,11,17,19,23,29,8))
    a_head=pack(2,1,0,0)+half(1,32)+bytes(12)
    expected=bytearray()
    prev=[0,0,0]
    for start in (0,4):
        bias=keys[start+3]-3
        prev=[(p+d+bias)&255 for p,d in zip(prev,keys[start:start+3])]
        expected+=bytes([*prev,0])
    members=[leaf_a_row(v[0],v[1],v[1],v[2],0),
             leaf_a_row(p[0],pack(len(p[1]))+lzss(p[1]),p[1],p[2],1),
             leaf_a_row('color.raw',pack(len(a_head+keys))+lzss(a_head+keys),a_head+expected,'其他资源',0x83)]
    pos=0
    indexes=bytearray()
    payload=bytearray()
    for name,wire,_,mode in members:
        indexes+=fixed_bytes(name,23)+bytes([mode])+pack(len(wire),pos)
        payload+=wire;pos+=len(wire)
    emit('A/Leaf','bundle.a',half(0xaf1e,len(members))+indexes+payload,
         [row for _,_,row,_ in members],'原样、LZSS 和 32 位颜色累加布局')

    code=bytes.fromhex('71486a559f1358f7d17c3e')
    def addkey(data):
        return bytes((value+code[i%len(code)])&255 for i,value in enumerate(data))
    pos=12
    tail=bytearray()
    payload=bytearray()
    rows=[('voice.wav',voice,'语音'),('figure.png',jpeg_free,'其他图像')]
    for filename,data,_ in rows:
        stem,ext=filename.split('.')
        tail+=fixed_bytes(stem,8)+ext.encode('ascii')+b'\0'+pack(pos,len(data),0)
        payload+=addkey(data);pos+=len(data)
    emit('PAK/LEAF','voice.pak',b'LEAFPACK'+half(len(rows),0)+payload+addkey(tail),rows,
         '默认公开方案的尾目录与每条载荷分别循环',scheme='leaf-default')

    for depth,height in ((3,4),(4,-4)):
        img=sprite
        if depth==4:
            img=img.convert('RGBA')
            img.putalpha(Image.frombytes('L',img.size,bytes((7*i+11)&255 for i in range(32))))
        raw=img.tobytes('raw','BGRA' if depth==4 else 'BGR')
        if height>0:
            pitch=depth*img.width
            raw=b''.join(raw[i:i+pitch] for i in range(len(raw)-pitch,-1,-pitch))
        data=zlib.compress(raw)
        dib=reserve(54,{0:b'BM',2:pack(54+len(data)),10:pack(54,40,8,height&0xffffffff),
                        26:half(1,8*depth),34:pack(len(raw))})+data
        name='scene.bmp'
        table=fixed_bytes(name,24)+pack(0,len(dib))+fixed_bytes(v[0],24)+pack(len(dib),len(voice))
        packed=zlib.compress(table,level=0)
        rendered=img.convert('RGBA')
        row=(name,None,'其他图像',dict(referenceSha256=sha(dib).upper(),previewOwner=PNG,
                          expectedPixels=sha(rendered.tobytes()),expectedRefPixels=sha(rendered.tobytes('raw','BGRA'))))
        emit('DAT/CSWARE','bundle.dat',pack(2,len(packed))+packed+dib+voice,[row,v],
             f'{8*depth} 位 zlib 位图与普通语音')

    alpha=sprite.convert('RGBA')
    alpha.putalpha(Image.frombytes('L',alpha.size,bytes((9*i+13)&255 for i in range(32))))
    bits=bytearray(alpha.tobytes('raw','BGRA'))
    for i in range(0,len(bits),4):
        bits[i],bits[i+2]=bits[i+2],bits[i]
        bits[i+3]^=255
    fmt=reserve(66,{0:b'BM',2:pack(66+len(bits)),10:pack(66,40,8,0xfffffffc),
                    26:half(1,32),30:pack(3,len(bits)),54:pack(255,65280,16711680)})
    corrected=bytearray(fmt+alpha.tobytes('raw','BGRA'))
    struct.pack_into('<III',corrected,54,16711680,65280,255)
    for data,ext,expected in ((slz(jpeg_free),'png',jpeg_free),(slz(fmt+bits),'bmp',corrected)):
        name='figure.'+ext
        rows=[v,(name,expected,'其他图像')]
        head=bytes([1,0xff,0x94,0x12])+pack(2)
        index=fixed_bytes('vo_0001 ',20)+b'wav\0'+pack(72,len(voice))
        index+=fixed_bytes('figure ',20)+ext.encode()+b'\0'+pack(72+len(voice),len(data))
        emit('VCT','bundle.vct',head+index+voice+data,rows,
             '目录别名、分离控制流与 '+ext)

    for version in ('so4','so5'):
        enc=lzss(voice)
        sound=pack(len(enc),len(voice))+enc
        name='vo_0001.'+version
        index=fixed_bytes(name,14)+pack(0,len(sound))+fixed_bytes(p[0],14)+pack(len(sound),len(p[1]))
        emit('FFA/DAT','bundle.dat',sound+p[1],[(name,voice,'语音'),p],
             '同作 LST 完整范围与 '+version+' 的长度保护',[( 'bundle.lst',index)])

    def node(name,offset,plain,stored,flags):
        return struct.pack('<QQQIQQQ',offset,plain,stored,flags,0,0,0)+name.encode('cp932')+b'\0'
    vp=deflate(voice)
    pp=deflate(jpeg_free)
    index=node('素材',0,2,0,16)
    index+=node('vo_0001.wav',0,len(voice),len(vp),0)+node('figure.png',len(vp),len(jpeg_free),len(pp),0)
    encoded=deflate(index)
    emit('PAK/Debonosu','bundle.pak',b'PAK\0'+half(12,0,0,0)+pack(20,0,1,len(index),len(encoded))+encoded+vp+pp,
         [('素材/vo_0001.wav',voice,'其他音频'),('素材/figure.png',jpeg_free,'其他图像')],
         'Deflate 层级目录、CP932 名称及各条独立 Deflate')
    assert set(owners)=={c['tag'] for c in cases}
    dump(root/'构造样本期望.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=='recheck'))
