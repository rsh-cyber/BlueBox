"""Check archive names, encoded content, and organized animation frames."""
from pathlib import Path
import struct
import sys

from PIL import Image

from compressed_archive_folder_ports import PNG, sha
from graphics_container_folder_ports import blob
from legacy_archive_folder_ports import pack, reserve, verify
from legacy_audio_folder_ports import half
from additional_archive_payload_folder_ports import make_wav
from supplemental_archive_folder_ports import fixed_bytes
from verify_audio_folder_ports import dump, read


def big_bits(fields):
    bits=''.join(f'{value:0{width}b}' for value,width in fields)
    return int(bits+'0'*((-len(bits))%8),2).to_bytes((len(bits)+7)//8,'big')


def gale_pack(data):
    start=data.index(bytes(4))+1
    result=[(0,1),(start,8),*((v,8) for v in data[:start]),(0x83,8),(1,10)]
    assert start>0 and data[start-1]==0
    for i in range(start+3,len(data),127):
        block=data[i:i+127]
        result.append((len(block),8))
        result.extend((v,8) for v in block)
    return big_bits(result)


TABLE=(0x3a68cdbf,0xd3c3a711,0x8414876e,0x657befdb,0xcdd7c125,0x09328580,0x288ffedd,0x99ebf13a,
       0x5a471f95,0x1ea3f4f1,0xf4ff524e,0xd358e8a9,0xc5b71015,0xa913046f,0x2d6fd2bd,0x68c8be19)


def encrypt_cpz2(data,key):
    shift=5
    for n in range(0,32,4):shift^=(key>>n)&15
    shift+=8
    mask=0xffffffff
    words,tail=divmod(len(data),4)
    result=bytearray()
    for i,(u,) in enumerate(struct.iter_unpack('<I',data[:4*words])):
        rotated=((u<<shift)|(u>>(32-shift)))&mask
        mixed=(rotated+0x15c3e7)&mask
        result+=pack(mixed^((TABLE[i&15]+key)&mask))
    for i,k in enumerate(data[-tail:] if tail else b''):
        mixed=((TABLE[(words+i)&15]+key)&mask)>>(4*i)
        result.append(((k-0x37)^mixed)&255)
    return result


def build(root):
    root.mkdir(exist_ok=False)
    owners=read(root.parent/'封包第三十三批类型.json')
    rows=[]

    def emit(tag,leaf,data,choices,variant):
        key=f'animarc_{len(rows):02d}'
        path=root/'构造输入'/key/leaf
        path.parent.mkdir(parents=True)
        path.write_bytes(data)
        items=[]
        for name,raw,category,*extra in choices:
            row=dict(name=name,category=category)
            if raw is not None:
                row['sha256']=sha(raw).upper()
            if extra:
                row.update(extra[0])
            items.append(row)
        rows.append(dict(id=key,tag=tag,owner=owners[tag],source=f'{key}/{leaf}',
                         sourceSha256=sha(data),sample='构造文件',variant=variant,rows=items))

    w,h=8,4
    base=Image.new('RGB',(w,h))
    base.putdata([(i*19%256,(i*37+11)%256,(i*17+21)%256) for i in range(w*h)])
    swapped=base.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
    png=blob(base)
    wav=make_wav(1,22050)
    v=('vo_0001.wav',wav,'语音')
    p=('figure.png',png,'其他图像')
    fl=[blob(Image.new('RGB',(w,h),color),'JPEG') for color in ((120,120,120),(250,250,250))]
    fmt=struct.pack('<HHIIHH',1,1,22050,44100,2,16)
    way=reserve(48,{0:b'WADY',5:b'\x02',12:pack(256),32:fmt})+bytes(range(256))
    start=24+28
    audio_at=start+sum(len(x) for x in fl)
    wire=pack(2,33,w,h,len(way),audio_at)+bytes(12)+pack(start,start+len(fl[0]),len(fl[0]),len(fl[1]))
    choices=[(f'movie#{i:05d}.jpg',body,'其他图像',dict(geometry=[0,0,w,h])) for i,body in enumerate(fl)]
    emit('ANIM/MARBLE','movie',wire+b''.join(fl)+way,[*choices,('movie#audio.way',way,'其他音频')],
         '无扩展名电影容器，双 JPEG 帧和 WADY 声轨')
    emit('ANIM/MARBLE','movie',pack(2,33,w,h,0,0)+bytes(12)+pack(start,start+len(fl[0]),len(fl[0]),len(fl[1]))+
         b''.join(fl),choices,'无伴音的双 JPEG 帧')

    bmps=[blob(im,'BMP') for im in (base,swapped)]
    packed=[]
    for bmp in bmps:
        block=gale_pack(bmp[14:])
        packed.append(pack(len(block))+block)
    header=reserve(50,{0:b'ampV',4:half(1),22:pack(len(bmps[0])-54,w,h),42:pack(2)})
    emit('AMPV','clip.amv',header+b''.join(packed),
         [(f'clip#{i:04d}.bmp',b,'其他图像',dict(geometry=[0,0,w,h])) for i,b in enumerate(bmps)],
         'BlueGale 两幅帧、十位回引及独立 BMP 头')

    gray=Image.new('L',(4,2))
    gray.putdata([0,7,15,91,133,147,172,221])
    rgba=base.convert('RGBA')
    rgba.putalpha(Image.frombytes('L',base.size,bytes((13*i+11)&255 for i in range(w*h))))
    rgb565=(0xf800,0x7e0,0x1f,0xffff,0,0xffff,0x7e0,0xf800)
    rgb=Image.new('RGB',(4,2))
    rgb.putdata([((q>>11)*255//31,((q>>5)&63)*255//63,(q&31)*255//31) for q in rgb565])
    data=bytearray(half(0x100,4)+pack(0))
    args=[]
    for i,(name,bits,image,raw) in enumerate((('影',8,gray,gray.tobytes()),('16',16,rgb,half(*rgb565)),
                                             ('等倍',24,base,base.tobytes('raw','BGR')),('透過',32,rgba,rgba.tobytes('raw','BGRA')))):
        x,y=-i,2*i
        body=half(*image.size,bits,x&65535,y)+raw
        data+=name.encode('cp932')+b'\0'+body
        pixels=image.convert('RGBA')
        args.append(('tiles#'+name,None,'其他图像',dict(expectedPixels=sha(pixels.tobytes()),
                    expectedRefPixels=sha(pixels.tobytes('raw','BGRA')),previewOwner=PNG,referenceSha256=sha(body).upper(),
                    geometry=[x,y,*image.size])))
    emit('ANI/PAZ','tiles.ani',data,args,'Musica 8/16/24/32 位帧、CP932 名称及画布偏移')

    mono=make_wav(1,16000)
    stereo=make_wav(2,22050)
    at=20+4*2+16*2+4*2+8*(1+2)
    aux=pack(1,16000,1,0)+pack(1,22050,2,0)
    length=at+len(mono)+len(stereo)
    mix=(((length&0xd5555555)<<1)|(length&0xaaaaaaaa))&0xffffffff
    directory=b'Pla.'+pack(length,mix)+half(0,2)+pack(2,35,1024)+aux+pack(at,at+len(mono))+bytes(24)
    emit('PLA','voice.pla',directory+mono+stereo,[('00035',mono,'语音'),('01024',stereo,'语音')],
         '分列目录、单/双声道附加字段、已识别的 WAV 载荷')

    end=144
    dx=b'PACK'+pack(end,1)+fixed_bytes('素材',32)+pack(96,end+len(wav))
    dx+=pack(1)+fixed_bytes('vo_0001.wav',32)+pack(0,len(wav))
    dx+=pack(0,1)+fixed_bytes('sheet.hse',32)+pack(0,len(png))
    assert len(dx)==end
    emit('PACK/DX','bundle.pak',dx+wav+bytes((-b)&255 for b in png),
         [v,('素材/sheet.hse',png,'其他图像')][::-1],
         '层级目录、绝对位置与 HSE 的逐字节还原')

    k=0x18324fa7
    script=reserve(48,{0:b'PSS0',40:pack(10)})
    cpz_items=[(v,wav,0xc148963b),(('遊び.pss',script+b'Z'*10,'脚本与配置'),script+b'\x01Z\xdf\xe7',0xae34327e)]
    names=bytearray()
    payload=bytearray()
    for (name,_,_),data,key in cpz_items:
        cp=name.encode('cp932')+b'\0'
        names+=pack(24+len(cp),len(data),len(payload),0,0,key^0x796c3afd)+cp
        payload+=encrypt_cpz2(data,key)
    header=b'CPZ2'+pack(len(cpz_items)^0xe47c59f3,len(names)^0x3f71de2a,0,k^0x40de832c)
    emit('CPZ2','bundle.cpz',header+encrypt_cpz2(names,k)+payload,[x[0] for x in cpz_items],
         '目录与每条不同轮转参数、尾字节和 PSS0 字典')

    key=(root.parent/'Morning索引参数.bin').read_bytes()
    needs=[(v,wav),(p,png[8:])]
    start=8+len(needs)*512
    index=bytearray()
    blob_data=bytearray()
    for (name,_,_),data in needs:
        sector=reserve(512,{0:pack(1,16,start+len(blob_data),len(data)),16:name.encode('cp932')+b'\0'})
        index+=bytes(a^b for a,b in zip(sector,key))
        blob_data+=data
    emit('PAK/MORNING','bundle.pak',pack(0x58668f8b,len(needs))+index+blob_data,[x[0] for x in needs],
         '两块实际方案的目录、普通音频与补齐 PNG 标记')

    assert set(owners)=={c['tag'] for c in rows}
    dump(root/'构造样本期望.json',rows)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=='recheck'))
