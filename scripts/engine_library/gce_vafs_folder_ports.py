"""GCE spans, Softpal PCM streams, and a Digital Works executable index."""
import hashlib
from pathlib import Path
import struct
import sys

from fairytale_and_aqua_folder_ports import lzss, make_voice
from fixed_bank_archive_folder_ports import foma_pe
from fnc_and_pms_folder_ports import softpal
from legacy_archive_folder_ports import verify
from unity_companion_folder_ports import img
from verify_audio_folder_ports import dump, lines, read, run


def u32(*values):
    return struct.pack('<' + 'I'*len(values), *values)


def digest(data):
    return hashlib.sha256(data).hexdigest().upper()


def block_code(n):
    if n==0:
        return '1'
    bits=f'{n:b}'
    return '0'+'0'*(len(bits)-1)+bits


def gce1(literal,copy=0):
    commands=block_code(len(literal))
    if copy:
        commands+=block_code(copy-1)
    commands+='0'*(-len(commands)%8)
    code=bytes(int(commands[i:i+8],2) for i in range(0,len(commands),8))
    return b'GCE1'+u32(len(literal)+copy,0,len(literal),0,len(code))+literal+code


def gce0(raw):
    return b'GCE0'+u32(len(raw))+raw


def gce_pack(entries,packed_index):
    table=bytearray(32*len(entries))
    offsets=bytearray()
    payload=bytearray()
    for i,(name,raw,packed) in enumerate(entries):
        label=name.encode('cp932')
        offsets+=struct.pack('<H',len(label))+label
        struct.pack_into('<I',table,32*i+16,len(raw))
        struct.pack_into('<I',table,32*i+24,len(packed))
        payload+=packed
    table+=offsets
    if packed_index:
        body=gce1(table)
        layout=u32(len(table),0)
    else:
        body=table
        layout=b''
    header=b'GCE3'+u32(17 if packed_index else 0,32+len(layout)+len(body),0,0,0,len(entries),0)
    return b'GCEX'+u32(0)+struct.pack('<q',16+len(payload))+payload+header+layout+body


def pcm_wave(samples,channels):
    data=struct.pack('<'+'h'*len(samples),*samples)
    return b'RIFF'+u32(len(data)+36)+b'WAVEfmt '+u32(16)+struct.pack('<HHIIHH',1,channels,22050,44100*channels,2*channels,16)+b'data'+u32(len(data))+data


def vafs_channel(samples,step,seed,start):
    data=bytes((19*(start+i)+31*seed+7*i*i)%256 for i in range(samples-1))
    return struct.pack('<Bh',step,start)+data


def decode_channel(data,tables,clamp):
    diffs,steps=tables
    step,initial=struct.unpack_from('<Bh',data)
    series=[initial]
    sample=initial
    for value in data[3:]:
        sample+=diffs[step*256+value]
        if clamp:
            sample=max(-32767,min(32767,sample))
        series.append((sample+32768)%65536-32768)
        step=max(0,min(63,step+steps[value]//256))
    return series


def vafs_container(payloads):
    header=b'VAFSH'+bytes(11)
    offset=16+4*(len(payloads)+1)
    index=u32(offset)
    for block in payloads:
        offset+=len(block)
        index+=u32(offset)
    return header+index+b''.join(payloads)


def voices_archive(layers,tables):
    mono_a=vafs_channel(1024,23,4,20117)
    mono_b=vafs_channel(1024,47,11,-19741)
    mono_c=vafs_channel(1024,62,10,17983)
    slots=[b'',mono_a+mono_b,b'',mono_c]
    frames=[0,2,0,1]
    if layers:
        slots=[b'',b'\xc5'+mono_a+mono_c+b'\x00',b'',b'\x02'+mono_b]
        left=decode_channel(mono_a,tables,False)
        right=decode_channel(mono_c,tables,False)
        bound=lambda value:max(-32767,min(32767,value))
        expected=[pcm_wave([bound(a+b) for a,b in zip(left,right)]+[0]*1024,1),
                  pcm_wave([bound(x) for x in decode_channel(mono_b,tables,False)],1)]
    else:
        expected=[pcm_wave(decode_channel(mono_a,tables,True)+decode_channel(mono_b,tables,True),1),
                  pcm_wave(decode_channel(mono_c,tables,True),1)]
    out=bytearray(b'VAFSH'+bytes(27))
    offset=32+16*len(slots)
    for stream,count in zip(slots,frames):
        out.extend(u32(offset if stream else 0,count,0,0))
        offset+=len(stream)
    return out+b''.join(slots),expected


def digital_program(entries,at):
    exe=foma_pe('index',[])
    exe=exe.replace(b'.rdata\0\0',b'.data\0\0\0',1)
    section=bytearray(512)
    offset=0
    for i,(id,packed,flag) in enumerate(entries):
        struct.pack_into('<IIHH',section,at+i*12,offset,len(packed),int(flag),id)
        offset+=len(packed)
    struct.pack_into('<III',section,at+len(entries)*12,offset,offset,0)
    return exe[:512]+section


def digital_pack(data):
    return b'LZS\0'+u32(len(data))+lzss(data)


def digital_layers(data):
    inner=digital_pack(data)
    # The first group is literal, which carries the nested stream marker.
    chunk=bytearray()
    for offset in range(0,len(inner),8):
        group=inner[offset:offset+8]
        chunk.append((1<<len(group))-1)
        chunk.extend(group)
    return b'LZS\0'+u32(len(inner))+chunk


def create(root,ogg_path,table_path):
    root.mkdir(exist_ok=True,parents=True)
    owners=read(root.parent/'封包第五十六批类型.json')
    raw_tables=table_path.read_bytes()
    tables=(struct.unpack('<16384h',raw_tables[:32768]),struct.unpack('<256h',raw_tables[32768:]))
    cases=[]
    def add(tag,name,data,rows,variant,program=None):
        c=f'case{len(cases)+1:03d}'
        rel=Path('构造输入')/c
        chosen=root/rel
        dest=chosen/name
        dest.parent.mkdir(parents=True,exist_ok=True)
        dest.write_bytes(data)
        if program:
            (chosen/'game.exe').write_bytes(program)
        cases.append(dict(id=c,source=(Path(c)/name).as_posix(),selected=rel.as_posix(),tag=tag,
                          owner=owners[tag],rows=rows,sample='构造文件',variant=variant))

    def row(name,raw,category):
        return dict(name=name,sha256=digest(raw),category=category)

    color=img('PNG',(194,41,99))
    voice=make_voice()
    starting=b'[Quality]\nVar=ABa123etc|AB'
    repeat=(b'a123etc|AB'*60)[:540]
    final=b'\nEnd=1\n'
    correct=starting+repeat+final
    encoded=gce1(starting,len(repeat))+gce0(final)
    for packed_index in (False,True):
        items=[('voice.wav',voice,voice),('assets/背景.png',color,color),
               ('setting.ini',correct,encoded),('unused.bin',b'',b'')]
        rows=[row(n,s,c) for (n,s,p),c in zip(items,('语音','其他图像','脚本与配置'))]
        add('PAK/G2','bundle.pak',gce_pack(items,packed_index),rows,
            '压缩目录' if packed_index else '原样目录，混合 GCE0 与 GCE1 及重叠回引')

    s1=vafs_channel(256,18,5,-520)
    s2=vafs_channel(256,32,2,360)
    left=decode_channel(s1,tables,True);right=decode_channel(s2,tables,True)
    wave=pcm_wave([v for pair in zip(left,right) for v in pair],2)
    add('VAFS','BGM.052',vafs_container([u32(512)+s1+s2,voice]),
        [row('BGM#00000.wav',wave,'音乐'),row('BGM#00001.wav',voice,'音乐')],
        '压缩双声道与 WAV 原件')
    pic,im=softpal(3)
    add('VAFS','PIC.055',vafs_container([pic]),
        [dict(name='PIC#00000',category='其他图像',referenceSha256=digest(pic),
              expectedRefPixels=digest(im.tobytes('raw','BGRA')).lower(),
              expectedPixels=digest(im.tobytes()).lower(),
              previewOwner='ArcFormats|GameRes.Formats.Softpal.PicFormat')],
        '无后缀 Softpal PIC 面板')
    for layered in (False,True):
        payload,audio=voices_archive(layered,tables)
        rows=[row(f'TP#{n:0{6 if layered else 5}d}.wav',body,'语音') for n,body in zip((2,4),audio)]
        add('VAFS','TP.055' if layered else 'TP.052',payload,rows,
            '带空声块的多层混音语音' if layered else '单声道精确采样与稀疏语音槽')

    ogg=ogg_path.read_bytes()
    for name,payload,at in (('VCE',digital_pack(ogg),16),('STR',digital_layers(ogg),92)):
        stem='VCE.BIN' if name=='VCE' else 'STR.PAC'
        plan=[(8,ogg,False),(53,payload,True)]
        label='语音' if name=='VCE' else '音乐'
        add('BIN/PAC','data/'+stem,ogg+payload,[row(f'{name}{n:05d}.OGG',ogg,label) for n in (53,8)],
            '在同作 PE 的数据段核对文件长度、偏移及编号，二段 LZS' if name=='STR' else
            '直接发现同作 PE 数据段、编号表与单段 LZS',digital_program(plan,at))

    neg=root/'反例'
    (neg/'冲突/data').mkdir(parents=True,exist_ok=True)
    (neg/'冲突/data/VCE.BIN').write_bytes(ogg+ogg)
    (neg/'冲突/game_a.exe').write_bytes(digital_program([(1,ogg,False),(3,ogg,False)],16))
    (neg/'冲突/game_b.exe').write_bytes(digital_program([(2,ogg,False),(4,ogg,False)],16))
    broken=root/'反例/坏GCE'
    broken.mkdir(exist_ok=True)
    (broken/'bundle.pak').write_bytes(gce_pack([
        ('voice.wav',voice,voice),('dub.raw',b'0'*43,gce1(b'A',3))],False))
    dump(root/'构造样本期望.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(root,Path(sys.argv[3]),Path(sys.argv[4]))
    else:
        out=Path(sys.argv[3]); cli=sys.argv[4:]
        status=verify(root,out,cli,sys.argv[1]=='recheck')
        if not status:
            bad=out/'坏GCE'
            run(*cli,'--extract',root/'反例/坏GCE','--output',bad,'--rules-only','--no-compose')
            audio,=lines(bad/'assets.jsonl')
            assert audio['category']=='语音' and read(bad/'运行结果.json')['unexportedEntries']==1
            conflict=out/'索引冲突.json'
            run(*cli,'--scan',root/'反例/冲突','--report',conflict,'--rules-only')
            reports=[r for r in read(conflict)['readerTrials'] if r['reader'].endswith('DigitalWorks.BinOpener')]
            assert reports and all(r['reason']!='accepted' for r in reports)
        raise SystemExit(status)
