"""Directory evidence and payload references for DAC, Marble, Pinky and MNP."""
from pathlib import Path, PurePosixPath
import hashlib
import struct
import sys
import zlib

from PIL import Image

from fairytale_and_aqua_folder_ports import make_voice
from legacy_archive_folder_ports import verify
from unity_companion_folder_ports import img
from verify_audio_folder_ports import dump, lines, read, run


def u32(*words):
    return struct.pack('<'+'I'*len(words),*words)


def sha(data):
    return hashlib.sha256(data).hexdigest().upper()


def dac_wire(value, file_name, a, b):
    label=PurePosixPath(file_name).name.encode('cp932')
    n=len(value)
    fudge=(len(label)*a+b*(sum(label)+len(label)*n))&255
    return bytes(((v+fudge)&255)^(((a+i*b)&0xffffffff)+(((a+i*b)&0xffffffff)>>8)&255)
                 for i,v in enumerate(value))


def dac_archive(entries, a, b, seed):
    body=bytearray()
    names=bytearray()
    relative=[]
    for filename,contents in entries:
        unpacked=filename[:-1] if filename.endswith('z') else filename
        relative.append(len(names))
        names+=u32(len(body),len(contents),0)+filename.encode('cp932')+b'\0'
        body+=dac_wire(contents,unpacked,a,b)
    index=u32(len(entries),*relative)+names
    header=bytes(c^(248+i) for i,c in enumerate(u32(16+len(index),seed<<24)))
    encoded=bytearray()
    predecessor=header[-1]
    for i,b in enumerate(index):
        predecessor=b^((16+i+predecessor)&255)
        encoded.append(predecessor)
    return b'DPK\0'+u32(0)+header+encoded+body


def marble_wire(data, password):
    if not password:
        return bytes((-b)&255 for b in data)
    pwd=password.encode('cp932')
    return bytes(v^pwd[i%len(pwd)] for i,v in enumerate(data))


def marble_archive(entries, name_size, explicit):
    header=u32(len(entries),name_size) if explicit else u32(len(entries))
    index=bytearray()
    body=bytearray()
    start=len(header)+(name_size+8)*len(entries)
    for name,data,suffix in entries:
        encoded=name.encode('cp932')
        if suffix:
            encoded+=b'\0'+suffix.encode('ascii')
        assert len(encoded)<name_size
        index+=encoded.ljust(name_size,b'\0')
        index+=u32(start+len(body),len(data))
        body+=data
    return header+index+body


def pinky_archive(magic, segments):
    header=bytearray(56)
    header[:4]=magic
    struct.pack_into('<I',header,4,~int.from_bytes(magic,'little')&0xffffffff)
    struct.pack_into('<II',header,48,len(segments),56)
    start=56+10*len(segments)+4
    table=bytearray()
    chunks=bytearray()
    for item,kind,compressed in segments:
        table+=u32(start+len(chunks),len(item))+bytes((kind,3 if compressed else 0))
        chunks+=zlib.compress(item) if compressed else item
    return header+table+u32(start+len(chunks))+chunks


mnp_key='w,ozqO%tl(z´1ーw｀y)iEkyzh-if)9'.encode('cp932')


def mnp_bulk(raw):
    return bytes(((v<<3)|(v>>5))&255 ^ mnp_key[i%len(mnp_key)] for i,v in enumerate(raw))


def mnp_literals(raw, keyed):
    wire=bytearray(b'\xc0')
    for pos in range(0,len(raw),8):
        wire.append(0)
        wire.extend(((v>>5)|(v<<3))&255 for v in raw[pos:pos+8])
    if keyed:
        return bytes(v^mnp_key[i%len(mnp_key)] for i,v in enumerate(wire))
    return wire


def mnp_backref(first, n, keyed):
    values=bytes((v>>5)|(v<<3)&255 for v in first)
    assert 1<=len(first)<8 and 3<=n<=34
    data=bytes((192,128>>len(first)))+values+struct.pack('>H',(len(first)-1)*32+n-3)
    return bytes(v^mnp_key[i%len(mnp_key)] for i,v in enumerate(data)) if keyed else data


def mnp_pack(entries):
    table=bytearray()
    content=bytearray()
    start=32+20*len(entries)
    for payload,expanded,head,flags in entries:
        table+=u32(start+len(content),expanded,len(payload),head,flags)
        content+=payload
    return b'ARC!'+u32(32,0,1,len(entries))+bytes(12)+table+content


def canonical_mnp(width,height,channels,mask_seed):
    result=Image.new('RGBA',(width,height))
    stride=(width*channels+3)&~3 if channels!=1 else width
    encoded=bytearray()
    pixels=[]
    for y in range(height):
        for x in range(width):
            if channels==1:
                gray=(x*17+y*11+mask_seed*13)%256
                encoded.append(gray)
                pixels.append((gray,gray,gray,255))
            else:
                r,g,b=(x*31+20)%256,(y*13+x*8)%256,(y*67+x*13)%256
                encoded.extend((b,g,r) if channels==3 else (b,g,r,47))
                pixels.append((r,g,b,255))
        encoded.extend(bytes(stride-width*channels))
    result.putdata(pixels)
    header=u32(width,height)
    if channels>1:
        header+=u32(channels*8,stride)
    return header,bytes(encoded),result


def create(root, profiles, keys):
    root.mkdir(exist_ok=True,parents=True)
    owners=read(root.parent/'封包第五十七批类型.json')
    profiles=read(profiles)
    passwords=read(keys)
    audio=make_voice()
    color=img('PNG',(148,31,209))
    bmp=img('BMP',(51,161,202))
    cases=[]

    def add(tag,name,data,rows,variant,**evidence):
        c=f'case{len(cases)+1:03d}'
        dest=root/'构造输入'/c/name
        dest.parent.mkdir(parents=True,exist_ok=True)
        dest.write_bytes(data)
        cases.append(dict(id=c,source=c+'/'+name,tag=tag,owner=owners[tag],rows=rows,
                          sample='构造文件',variant=variant,**evidence))

    def row(name,data,category):
        return dict(name=name,sha256=sha(data),category=category)

    note=b'[Render]\nGamma=1.25\n'
    for i,scheme in enumerate(profiles):
        wav='SOUND/Voice.wav' if i%2 else 'BGM/voice.wav'
        png='素材/表.png'
        keys=scheme['KeyA'],scheme['KeyB']
        data=[(wav+'z',audio),(png,color),('render.ini',note)]
        add('DPK','bundle.dpk',dac_archive(data,*keys,12+i),
            [row(wav,audio,'其他音频' if i%2 else '音乐'),row(png,color,'其他图像'),row('render.ini',note,'脚本与配置')],
            '同封包两种媒体头确认原版第 '+str(i+1)+' 套方案',
            referenceKeyA=keys[0],referenceKeyB=keys[1])

    scenea='*start\n@bg room.png\n「おはよう。よく眠れましたか」\n@voice v_001\n話はまだ続きます。\n'.encode('cp932')
    sceneb='*room\n@music morning.ogg\n「窓の向こうでは鳥が鳴いていた」\n@wait 200\nそれでは行きましょう。\n'.encode('cp932')
    for width,explicit,pwd in ((16,False,''),(56,False,passwords[len(passwords)//2]),(27,True,'')):
        entries=[('Intro',marble_wire(scenea,pwd),'s'),('Room.s',marble_wire(sceneb,pwd),''),
                 ('Voice.wav',audio,'')]
        add('MBL','story.mbl',marble_archive(entries,width,explicit),
            [row('intro.s',scenea,'脚本与配置'),row('room.s',sceneb,'脚本与配置'),
             row('voice.wav',audio,'语音')],
            f'文件名字段 {width} 字节，{"已知键" if pwd else "字节取反"}，脚本和媒体分开检测',
            referencePassword=pwd)

    add('A5R','voice.a5r',pinky_archive(b'PCRS',[(audio[:63],60,True),(audio[63:173],60,False),
        (audio[173:],60,True),(bmp,62,True)]),
        [row('voice#00000.wav',audio,'语音'),row('voice#00003.bmp',bmp,'其他图像')],
        'PCRS，RIFF 的三个分块原样与 zlib 混合')
    add('A5R','voice.a5e',pinky_archive(b'PLIB',[(audio,60,False),(bmp,62,False)]),
        [row('voice#00000.wav',audio,'语音'),row('voice#00001.bmp',bmp,'其他图像')],
        'PLIB，原样声音与图片')

    for keyed in (False,True):
        width,height=13,7
        head,pixels,base=canonical_mnp(width,height,3,0)
        image=head+mnp_literals(pixels,keyed)
        mask_hdr,masks,mask=canonical_mnp(width,height,1,4)
        mask_piece=mask_hdr+mnp_bulk(masks)
        names=b'manifest.txt\nassets/scene.png\nsupport/mask.png\nvoice.wav\nrender.ini\ntesting.ini\n'
        marker=bytes((0,))+names if not keyed else mnp_literals(names,True)
        shifted=b'HEADER!'+mnp_bulk(note)
        tiny=b'abc'*6
        repeated=mnp_backref(b'abc',len(tiny)-3,keyed)
        payload=[(marker,len(names),0,47),(image,len(pixels),len(head),14),
                 (mask_piece,len(masks),len(mask_hdr),20),(audio,len(audio),0,0),
                 (shifted,len(note),7,4),(repeated,len(tiny),0,6)]
        def frame(name,ref,picture,category):
            return dict(name=name,referenceSha256=sha(ref),expectedRefPixels=sha(picture.tobytes('raw','BGRA')).lower(),
                        expectedPixels=sha(picture.tobytes()).lower(),previewOwner='GameRes|GameRes.PngFormat',
                        geometry=[0,0,width,height],category=category)
        add('MMA','bundle.mma',mnp_pack(payload),[row('manifest.txt',names,'脚本与配置'),
            frame('scene.png',image,base,'其他图像'),frame('mask.png',masks,mask,'蒙版'),
            row('voice.wav',audio,'语音'),row('render.ini',note,'脚本与配置'),
            row('testing.ini',tiny,'脚本与配置')],
            '版本一，MNP 命名表、' + ('循环掩码' if keyed else '原样标记') + '、跨距回引、BGR 与蒙版')

    negative=root/'反例/MBL'
    negative.mkdir(parents=True,exist_ok=True)
    (negative/'story.mbl').write_bytes(marble_archive([('VOICE.WAV',audio,''),('bad.s',bytes(124),'')],16,False))
    bad=root/'反例/MMA'
    bad.mkdir(parents=True,exist_ok=True)
    (bad/'voice.mma').write_bytes(mnp_pack([(audio,len(audio),0,0),(u32(40,40,24,120)+b'\x01',4800,16,14)]))
    bad_dac=root/'反例/DPK'
    bad_dac.mkdir(parents=True,exist_ok=True)
    (bad_dac/'bad.dpk').write_bytes(dac_archive([('voice.wav',audio),('preview.png',color)],500,1001,9))
    (bad_dac/'voice.wav').write_bytes(audio)
    dump(root/'构造样本期望.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(root,Path(sys.argv[3]),Path(sys.argv[4]))
    else:
        out=Path(sys.argv[3]); cli=sys.argv[4:]
        status=verify(root,out,cli,sys.argv[1]=='recheck')
        if not status:
            for name,missing in (('MBL',1),('MMA',1),('DPK',2)):
                dest=out/('反例'+name)
                run(*cli,'--extract',root/('反例/'+name),'--output',dest,'--rules-only','--no-compose')
                assert read(dest/'运行结果.json')['unexportedEntries']==missing
                clip,=lines(dest/'assets.jsonl')
                assert clip['kind']=='audio' and not clip['error']
        raise SystemExit(status)
