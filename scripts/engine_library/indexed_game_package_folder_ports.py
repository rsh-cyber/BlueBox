"""Exercise package-specific tables and compression from normal folder selection."""
from pathlib import Path
import base64
import struct
import sys

from PIL import Image

from compressed_archive_folder_ports import PNG, sha
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import pack, reserve, lzss, verify
from legacy_audio_folder_ports import half
from additional_archive_payload_folder_ports import make_wav
from supplemental_archive_folder_ports import fixed_bytes
from verify_audio_folder_ports import dump, read


def neko_init(source,seed):
    key=bytearray(source)
    for _ in range(3+seed%7):
        step=seed&65535
        for pos in range(0,len(key),4):
            step=(step+0xc3)&511
            x=struct.unpack_from('<I',key,pos)[0]
            wire=x^struct.unpack_from('<I',key,step)[0]
            struct.pack_into('<I',key,pos,wire)
            step+=x&65535
    return key


def neko_wire(source,key,seed):
    output=bytearray(source)
    for pos,(part,) in enumerate(struct.iter_unpack('<I',source[:len(source)&~3])):
        seed=(seed+0xc3)&511
        mask=struct.unpack_from('<I',key,seed)[0]
        struct.pack_into('<I',output,4*pos,part^mask)
        seed+=part&65535
    return output


def axr_mix(x):
    x^=(x&4095)<<17
    return (~(x^((x<<18)|(x>>15))))&0xffffffff


def axr_wire(source,key):
    packed=bytearray()
    for (v,) in struct.iter_unpack('<I',source):
        key=axr_mix(key)
        packed+=pack(v^key)
        key=(key+v)&0xffffffff
    return packed


def bit_lz_gml(data):
    out=bytearray()
    pos=0
    cmd=[]
    while pos<len(data):
        if data[pos:pos+4]==bytes(4):
            cmd.append((0,bytes((0,0x8e))))
            pos+=4
        else:
            cmd.append((1,bytes([data[pos]])))
            pos+=1
    for i in range(0,len(cmd),8):
        block=cmd[i:i+8]
        out.append(sum(op<<j for j,(op,_) in enumerate(block)))
        out+=b''.join(raw for _,raw in block)
    return out


def game_lz(data):
    out=bytearray()
    read=0
    while read<len(data):
        if read and data[read-1:read+2]==b'ZZZ':
            out+=b'\x80\0'
            read+=2
        else:
            stop=min(len(data),read+128)
            i=data.find(b'ZZZ',read,stop)
            end=max(read+1,i+1) if i>=0 else stop
            out.append(end-read-1)
            out+=data[read:end]
            read=end
    return out


def desert_exe(names):
    sections=0x178
    pe=bytearray(0xA00)
    pe[:2]=b'MZ'
    pe[0x3c:0x40]=pack(0x80)
    pe[0x80:0x84]=b'PE\0\0'
    pe[0x84:0x98]=struct.pack('<HHIIIHH',0x14c,1,0,0,0,0xe0,0x102)
    opt=0x98
    pe[opt:opt+2]=half(0x10b)
    pe[opt+28:opt+40]=pack(0x400000,0x1000,0x200)
    pe[opt+56:opt+64]=pack(0xa0000,0x200)
    pe[opt+92:opt+96]=pack(16)
    pe[sections:sections+8]=b'.rdata\0\0'
    pe[sections+8:sections+40]=struct.pack('<IIIIIIHHI',0x800,0x9e000,0x800,0x200,0,0,0,0,0x40000040)
    for i,name in enumerate(names):
        where=0x200+0x348+260*i
        pe[where:where+260]=fixed_bytes(name,260)
    return pe


def build(root):
    root.mkdir(exist_ok=False)
    tags=read(root.parent/'封包第三十四批类型.json')
    cases=[]
    voice=make_wav(1,22050)
    rgb=Image.new('RGB',(8,4))
    rgb.putdata([((i*17+82)&255,(i*29+19)&255,(i*37+12)&255) for i in range(32)])
    png=blob(rgb)
    v=('vo_0001.wav',voice,'语音')
    p=('figure.png',png,'其他图像')
    text='立ち絵の位置を記録する\r\n'.encode('cp932')
    s=('dialog.txt',text,'脚本与配置')

    def emit(tag,leaf,data,items,variant,sides=()):
        name=f'indexedarc_{len(cases):02d}'
        folder=root/'构造输入'/name
        target=folder/leaf
        target.parent.mkdir(parents=True)
        target.write_bytes(data)
        records=[]
        for n,body,category,*details in items:
            row=dict(name=n,category=category)
            if body is not None:
                row['sha256']=sha(body).upper()
            if details:
                row.update(details[0])
            records.append(row)
        row=dict(id=name,tag=tag,owner=tags[tag],source=f'{name}/{leaf}',sourceSha256=sha(data),
                 sample='构造文件',variant=variant,rows=records)
        if '/' in leaf:
            row['selected']='构造输入/'+name
        if sides:
            row['companionFiles']=[dict(name=n,sha256=sha(b)) for n,b in sides]
            for n,b in sides:
                (folder/n).write_bytes(b)
        cases.append(row)

    for phase in (0x157a43,0x772023):
        base_key=bytes((i*73+(i>>3)*19+5)&255 for i in range(1024))
        key=neko_init(base_key,phase)
        index=bytearray(pack(2))
        payload=bytearray()
        chosen=[('voice',v),('青空',p)]
        result=[]
        start_seed=953
        for i,(directory,(name,raw,category)) in enumerate(chosen):
            dirname=directory.encode('cp932')+b'\0'
            entry=name.encode('cp932')+b'\0'
            index+=bytes([len(dirname)])+dirname+pack(1)+bytes([0,len(entry)])+entry+pack(len(payload))
            seed=(i*973+365)&65535
            payload+=half(seed,0)+neko_wire(pack(len(raw),0),key,seed)+neko_wire(raw,key,seed)
            result.append((directory+'/'+name,raw,category))
        header=b'NEKOPACK3\0\0\0'+pack(phase)+base_key+half(start_seed,0)+neko_wire(pack(len(index),0),key,start_seed)
        emit('NEKOPACK/3','bundle.dat',header+neko_wire(index,key,start_seed)+payload,result,
             '多个 CP932 目录、由包内参数产生的表和独立条目种子')

    names=b''
    index_size=sum(8+((len(n.encode('cp932'))+4)&~3) for n,_,_ in (v,p,s))
    salt=0xc4a57b09
    marker=0x65525841
    t=axr_mix(axr_mix(salt^marker))
    key=t^index_size
    lead=pack(marker,key,salt)
    checksum=0
    for i,b in enumerate(lead[4:12]):
        checksum^=((b>>i)|(b<<(8-i)))&255
    lead+=pack(checksum^axr_mix(t))
    lookup=bytearray()
    word=key
    for _ in range(256):
        word=axr_mix(word)
        lookup+=pack(word)
        word=(2*word)&0xffffffff
    data=bytearray()
    for n,raw,_ in (v,p,s):
        label=n.encode('cp932')
        lab=label.ljust((len(label)+4)&~3,b'\0')
        names+=pack(16+index_size+len(data),len(raw))+lab
        data+=bytes(x^lookup[i&1023] for i,x in enumerate(raw))
    emit('AXR','bundle.axr',lead+axr_wire(names,index_size)+data,[v,p,s],
         '头校验、变长名称、反馈目录和内容字表')

    for modern in (False,True):
        labels=[v,('配置.txt',b'Z'*20,'脚本与配置')]
        payloads=[voice,b'\x80Z\0\x1f\0\x10']
        names=bytearray()
        index=bytearray(256)
        index[:4]=b'ARC1'
        def sparse(ind,value,step):
            for i,b in enumerate(pack(value)):
                index[ind+i*step]=b
        start=64
        name_at=128
        offset=256
        sparse(13,len(labels),12)
        sparse(4,start,12)
        for i,((name,decoded,category),wire) in enumerate(zip(labels,payloads)):
            cp=name.encode('cp932')+b'\0'
            row=start+i*32
            for field,number in ((2,name_at+len(names)),(3,len(cp)),(4,offset),(5,len(wire)),(6,len(decoded))):
                sparse(row+field,number,7)
            names+=cp;offset+=len(wire)
        sparse(8 if modern else 7,name_at,12)
        sparse(9 if modern else 6,len(names),12)
        index[name_at:name_at+len(names)]=names
        emit('ARC/MICROVISION','bundle.arc',index+b''.join(payloads),labels,
             '两套名称表头之一、交错字节字段和 MSB 滑动字典')

    lut=bytes(i^0xaf for i in range(256))
    pos=0
    directory=bytearray(lut+pack(2))
    payload=bytearray()
    for n,b,_ in (v,p):
        label=n.encode('cp932')+b'\0'
        directory+=pack(len(label))+label+pack(pos,len(b))+b[:4]
        payload+=bytes(4)+bytes(v^0xaf for v in b[4:])
        pos+=len(b)
    compressed=bytes(v^255 for v in bit_lz_gml(directory))
    head=b'GML_ARC\0'+pack(20+len(compressed),len(directory),len(compressed))
    emit('G/GML','bundle.g',head+compressed+payload,[v,p],'取反的目录、反向长度字典、替代表及四字节原头')

    for version in range(1,10):
        k=0 if version in (1,5) else 0xffffffff if version in (2,6) else 0x703152ea
        head=reserve(40,{0:b'MD002',28:pack(k),32:f'{version}00V'.encode(),36:pack(2)})
        def mask_pos(x,n):
            return ((x<<(16+n) if version==9 else x<<n)&0xffffffff)^k if version not in (1,5) else x
        payload=bytearray()
        rows=bytearray()
        for i,(name,raw,_) in enumerate((v,s)):
            pos=136+len(payload)
            encoded=lzss(raw) if i else raw
            label=bytearray(fixed_bytes(name,32))
            if version in (4,8,9):
                for idx in range(28):label[idx]^=(k>>(8*(idx%4)))&255
            rows+=label+pack(i,mask_pos(pos,1),mask_pos(len(raw),2),mask_pos(len(encoded),3))
            payload+=bytes(x^255 for x in encoded) if 5<=version<=8 else encoded
        emit('PAK/MD002','bundle.pak',head+rows+payload,[v,s],f'MD002 版本 {version} 的目录和混合条目')

    cipher=(root.parent/'PKZ索引参数.bin').read_bytes()
    def mask_pkz(data):
        return bytes(v^128^cipher[i%len(cipher)] for i,v in enumerate(data))
    member=b'\x01K\xe8\xe5'
    script=reserve(32,{0:b'SVS18',12:pack(40,1,32,0,len(member))})
    desired=script[:16]+bytes(4)+script[20:]+b'K'*8
    pks=[v,('dialog.svs',desired,'脚本与配置')]
    source=bytes(12)+fixed_bytes(v[0],32)+pack(len(voice),0,0)
    source+=fixed_bytes('dialog.svs',32)+pack(len(script+member),len(voice),0)
    emit('PKZ','bundle.pkz',b'PKZ0'+pack(2)+mask_pkz(source)+mask_pkz(voice)+mask_pkz(script+member),pks,
         'SVIU 公共参考参数、各条独立字节变换与 SVS18 压缩')

    dims=(5,3)
    colors=[((i*17+19)&255,(i*22+5)&255,(i*11+7)&255) for i in range(256)]
    palette=bytes(v for r,g,b in colors for v in (r,g,b,0))
    pictures=[]
    references=[]
    names=['sky.gra','night.gra']
    for i,name in enumerate(names):
        values=bytes((i*9+v*17)&255 for v in range(15))
        body=pack(*dims)+palette+b''.join(values[y*5:y*5+5]+bytes(3) for y in range(3))
        im=Image.new('RGB',dims)
        im.putdata([colors[p] for p in values])
        im=im.convert('RGBA')
        references.append((name,None,'CG',dict(referenceSha256=sha(body).upper(),expectedPixels=sha(im.tobytes()),
                          expectedRefPixels=sha(im.tobytes('raw','BGRA')),previewOwner=PNG,geometry=[0,0,*dims])))
        pictures.append(body)
    emit('CG/DESERT','data/CG',pack(2,16,16+len(pictures[0]))+bytes(4)+b''.join(pictures),references,
         '固定 CG 名称、静态 PE 名表、索引色和四字节行距',[('DTime.exe',desert_exe(names))])

    keys=[None]+[base64.b64decode(x) for x in read(root.parent/'CMP索引参数.json')]
    z=b'Z'*78
    scene=('設定.txt',z,'脚本与配置')
    media=voice+pack(len(z))+game_lz(z)
    directory=bytearray(pack(0))
    for row,end,compressed in ((v,len(voice),0),(scene,len(media),1)):
        name=row[0].encode('utf-16-le')
        directory+=bytes([len(name)//2,compressed])+bytes(4)+name+pack(end)
    directory+=bytes(2)
    encoded=game_lz(directory)
    for i,key in enumerate(keys):
        seal=b'PACK'
        payload=encoded
        if key:
            seal=bytes(v^k for v,k in zip(seal,key))
            payload=bytes(v^key[j%len(key)] for j,v in enumerate(encoded))
        emit('CMP','bundle.cmp',media+pack(len(directory))+payload+seal+pack(len(media)),[v,scene],
             'UTF-16 尾部目录、逐条载荷压缩'+(f'、本机关联参数 {i}' if key else '、明文索引'))
    assert set(tags)=={r['tag'] for r in cases}
    dump(root/'构造样本期望.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=='recheck'))
