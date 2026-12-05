"""Cross-check four transforms from folder selection through organized exports."""
from pathlib import Path
import hashlib
import struct
import subprocess
import sys
import zlib

from companion_graphic_archive_folder_ports import uint
from fairytale_and_aqua_folder_ports import make_voice
from legacy_archive_folder_ports import verify
from unity_companion_folder_ports import img
from verify_audio_folder_ports import dump, lines, read, run


def sha(raw):
    return hashlib.sha256(raw).hexdigest().upper()


def dai_archive(entries):
    labels=[name.encode('cp932') for name,_ in entries]
    length=sum(len(n)+6 for n in labels)
    pos=22+length
    directory=bytearray()
    bodies=[]
    for name,(_,raw) in zip(labels,entries):
        directory+=name+b','+struct.pack('>I',pos)+b'\n'
        pos+=len(raw)
        bodies.append(raw)
    encoded=bytes((value+i+40)&255 for i,value in enumerate(directory))
    return b'DAI_SYSTEM_01000'+struct.pack('>HI',len(entries),len(encoded))+encoded+b''.join(bodies)


def ha0(content,method,packet,metadata=b''):
    return b'HA0'+bytes((len(metadata),))+struct.pack('>I',len(content))+uint(method,0)+metadata+packet


def dai_lz(raw):
    flags=bytearray()
    body=bytearray()
    tokens=[]
    i=0
    while i<len(raw):
        run=0
        if i and raw[i-1]==raw[i]:
            while run<255 and i+run<len(raw) and raw[i+run]==raw[i-1]:run+=1
        if run>=3:
            tokens.append((1,bytes((1,run))))
            i+=run
        else:
            tokens.append((0,bytes((raw[i],))))
            i+=1
    for at in range(0,len(tokens),8):
        group=tokens[at:at+8]
        flags.append(sum(flag<<n for n,(flag,_) in enumerate(group)))
        body+=b''.join(value for _,value in group)
    return struct.pack('>3I',len(raw),len(tokens),len(flags))+flags+body


def oz_entry(data,compressed):
    if not compressed:return b'DATA'+uint(len(data))+data
    wire=zlib.compress(data)
    return b'DFLT'+uint(len(wire),len(data))+wire


def oz_pack(entries):
    positions=bytearray()
    payload=bytearray()
    for raw in entries:
        positions+=uint(12+4*len(entries)+len(payload))
        payload+=raw
    return b'OZ\0\x01OFST'+uint(len(positions))+positions+payload


def pcm_wave(data,channels,rate,bits=16):
    align=channels*bits//8
    return (b'RIFF'+uint(len(data)+36)+b'WAVEfmt '+uint(16)+
            struct.pack('<HHIIHH',1,channels,rate,rate*align,align,bits)+b'data'+uint(len(data))+data)


STEPS=[7,8,9,10,11,12,13,14,16,17,19,21,23,25,28,31,34,37,41,45,50,55,60,66,73,80,88,97,107,118,130,143,
       157,173,190,209,230,253,279,307,337,371,408,449,494,544,598,658,724,796,876,963,1060,1166,1282,1411,
       1552,1707,1878,2066,2272,2499,2749,3024,3327,3660,4026,4428,4871,5358,5894,6484,7132,7845,8630,
       9493,10442,11487,12635,13899,15289,16818,18500,20350,22385,24623,27086,29794,32767]


def masys_result(sample,index,nibbles):
    samples=[sample]
    for code in nibbles:
        step=(STEPS[index]*(1+2*(code&7)))//8
        sample=max(-32768,min(32767,sample-step if code&8 else sample+step))
        index=max(0,min(88,index+(-1,-1,-1,-1,2,4,6,8)[code&7]))
        samples.append(sample)
    return samples


def mgs_pack(entries,masked):
    head=bytearray(34)
    head[:3]=b'MGS'
    struct.pack_into('<H',head,3,100 if masked else 0)
    struct.pack_into('<H',head,32,len(entries))
    table=bytearray()
    contents=bytearray()
    fields=[n.encode('cp932') for n,*_ in entries]
    at=len(head)+sum(18+len(n) for n in fields)
    key=b'Powerd by Masys'
    for field,(_,fmt,channels,rate,bits,body) in zip(fields,entries):
        field=bytes(v^key[i%len(key)] for i,v in enumerate(field)) if masked else field
        table+=struct.pack('<BHIHB',fmt,channels,rate,bits,len(field))+field+uint(len(body),at+len(contents))
        contents+=body
    return head+table+contents


def gpc7(rows):
    table=bytearray()
    content=bytearray()
    at=8+4*len(rows)
    for expected,commands in rows:
        table+=uint(at+len(content))
        raw=expected if commands is None else commands
        content+=uint(0 if commands is None else len(raw),len(expected))+raw
    return b'Gpc7'+uint(len(rows))+table+content


def gpc_command_literal(raw,kind):
    length=len(raw)
    if kind==29:prefix=bytes((length-30,))
    elif kind==30:prefix=struct.pack('>H',length-286)
    else:prefix=struct.pack('>I',length)
    return bytes((kind,))+prefix+raw


def create(root,ffmpeg):
    root.mkdir(exist_ok=True,parents=True)
    types=read(root.parent/'封包第四十九批类型.json')
    cases=[]
    wav=make_voice()
    png=img('PNG',(51,196,7))
    notes=b'notes=entry_config\n'+b'X'*600+b'\n'

    def row(name,body,category):
        return dict(name=name,sha256=sha(body),category=category)

    def emit(tag,filename,raw,items,variant,sidecar=None):
        case=f'case{len(cases)+1:03d}'
        src=case+'/'+filename
        path=root/'构造输入'/src
        path.parent.mkdir(exist_ok=True,parents=True)
        path.write_bytes(raw)
        for name,data in (sidecar or {}).items():(path.parent/name).write_bytes(data)
        cases.append(dict(id=case,source=src,tag=tag,owner=types[tag],rows=items,variant=variant,sample='构造文件'))

    # An offset directory with unwrapped and multiple wrapped forms.
    diff=lambda data:data[:1]+bytes((b-a)&255 for a,b in zip(data,data[1:]))
    planar=lambda data:b''.join(data[c::3] for c in range(3))
    for tests in (
        [('voice.wav',wav,wav,'语音'),('graphics.png',png,ha0(png,0,png,b'origin'),'其他图像'),
         ('first.txt',notes,ha0(notes,0x02000000,planar(notes)),'脚本与配置')],
        [('color.png',png,ha0(png,0x02030000,planar(diff(png))),'其他图像'),
         ('info.txt',notes,ha0(notes,0x04000000,dai_lz(notes)),'脚本与配置')],
    ):
        emit('PAC/DAI','demo.pac',dai_archive([(n,wire) for n,_,wire,_ in tests]),
             [row(n,x,c) for n,x,_,c in tests],'DAI 逗号目录、偏移和 HA0 原样/平面/差分/回引，包括串联')

    emit('BIN/OZ','graphic.bin',oz_pack([oz_entry(png,False),oz_entry(notes,True),oz_entry(wav,False)]),
         [row('tile.png',png,'其他图像'),row('table.txt',notes,'脚本与配置'),row('voice.wav',wav,'语音')],
         '私有名表、空缺条目和 DATA/DFLT',{'graphic.lst':b'tile.raw\r\ntable.txt\r\nvoice.wav\r\n'})

    flac=subprocess.run([ffmpeg,'-hide_banner','-loglevel','error','-i','pipe:0','-c:a','flac','-f','flac','pipe:1'],
                        input=wav,capture_output=True,check=True).stdout
    emit('BIN/OZ','voiceflac.bin',oz_pack([oz_entry(flac,False)]),
         [row('voice#00000.flac',flac,'语音')],'卷名后缀为 FLAC，保留编号、正确分栏')
    namebank=oz_pack([oz_entry(b'unrelated.txt\n',False),oz_entry(b'    picture.png   \n menu.txt\n',True)])
    emit('BIN/OZ','stage.bin',oz_pack([oz_entry(png,True),oz_entry(notes,False)]),
         [row('picture.png',png,'其他图像'),row('menu.txt',notes,'脚本与配置')],
         '公共名表、压缩名表卷和跳过伴随目录',{'lists.lst':b'other\nstage\n','lists.bin':namebank})

    for wire_method in (29,30,31):
        # Exercise every literal size representation with content that has no standard suffix.
        raw=(bytes((13,36,48))+b'Z'*470) if wire_method in (30,31) else (b' seq-notes!\n'*4)
        wire=gpc_command_literal(raw,wire_method)
        emit('GPC7','phase.gpc',gpc7([(png,None),(raw,wire)]),
             [row('phase#0000.png',png,'其他图像'),row('phase#0001',raw,'其他资源')],
             f'未压缩项目和命令 {wire_method} 的字面量长度')

    start=b'Macros_TEST!'
    commands=bytearray((len(start)-1,))+start
    output=bytearray(start)
    for mode,distance,count in ((0x20,1,5),(0x80,3,3),(0x40,2,13),(0x60,6,16)):
        if mode==0x20:
            commands.append(mode|((distance-1)<<2)|(count-3))
        else:
            commands+=bytes((mode,distance-1))
            if mode==0x40:commands.append(count-7)
            elif mode==0x60:commands+=struct.pack('>I',count-3)
        for _ in range(count):output.append(output[-distance])
    nested=b'\x40A\x03\x00'
    expected_nested=b'A'*7
    nested=struct.pack('<HH',len(expected_nested),len(nested))+nested
    emit('GPC7','phase.gpc',gpc7([(output,commands),(nested,None)]),
         [row('phase#0000',output,'其他资源'),row('phase#0001',expected_nested,'其他资源')],
         '四种复制命令、二次短字典和跨样本边界')

    midi=b'MThd'+struct.pack('>IHHH',6,0,1,96)+b'MTrk'+struct.pack('>I',12)+b'\0\x90\x3C\x40\x60\x80\x3C\x40\0\xFF\x2F\0'
    pcm=bytes(range(192))
    entries=[('voice_001.raw',0,2,11025,8,pcm),('music.dat',1,0,0,0,midi)]
    emit('MGS','sound.mgs',mgs_pack(entries,False),
         [row('voice_001.wav',pcm_wave(pcm,2,11025,8),'语音'),row('music.mid',midi,'音乐')],
         '明文目录、PCM 与 MIDI')

    mono=b'\x19\x8C\xF7'
    seed,index=3027,19
    mono_adp=struct.pack('<hH',seed,index)+mono
    m_result=masys_result(seed,index,[n for a in mono for n in (a&15,a>>4)])
    left,right=(3000,7),(-31500,84)
    a,b=bytes.fromhex('18AB5A76'),bytes.fromhex('4FC30873')
    stereo_adp=struct.pack('<hHhH',*left,*right)+a+b
    left_out=masys_result(*left,[n for c in a for n in (c&15,c>>4)])
    right_out=masys_result(*right,[n for c in b for n in (c&15,c>>4)])
    interleaved=[v for pair in zip(left_out,right_out) for v in pair]
    entries=[('voice_002.bin',0,0x8001,22050,len(mono_adp),mono_adp*2),('voice_003.bin',0,0x8002,32000,len(stereo_adp),stereo_adp*2)]
    expected=[]
    for i,(out,ch,rate) in enumerate(((m_result,1,22050),(interleaved,2,32000)),2):
        samples=struct.pack('<'+'h'*len(out),*out)*2
        expected.append(row(f'voice_00{i}.wav',pcm_wave(samples,ch,rate),'语音'))
    emit('MGS','sound.mgs',mgs_pack(entries,True),expected,'掩码名表、逐块预测值、单声道及成对平面 ADPCM')

    invalid=root/'未知HA0编号'
    invalid.mkdir(exist_ok=True)
    (invalid/'demo.pac').write_bytes(dai_archive([('unknown.bin',ha0(notes,0xaa000000,notes)),('voice.wav',wav)]))
    dump(root/'构造样本期望.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root,sys.argv[3])
    else:
        output=Path(sys.argv[3])
        cmd=sys.argv[4:]
        rc=verify(root,output,cmd,sys.argv[1]=='recheck')
        if not rc:
            dest=output/'未知HA0编号'
            run(*cmd,'--extract',root/'未知HA0编号','--output',dest,'--rules-only','--no-compose')
            assert read(dest/'运行结果.json')['unexportedEntries']==1
            assert len(lines(dest/'assets.jsonl'))==1
        raise SystemExit(rc)
