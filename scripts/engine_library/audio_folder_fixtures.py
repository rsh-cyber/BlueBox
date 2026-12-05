"""Build small audio input folders, preserving original bytes and their provenance separately."""
from pathlib import Path
from hashlib import sha256
import struct, sys, gzip, json, zipfile
P=lambda *v: struct.pack('<'+'I'*len(v),*v)
H=lambda *v: struct.pack('<'+'H'*len(v),*v)
def header(size, fields):
    b=bytearray(size)
    for offset,value in fields.items(): b[offset:offset+len(value)]=value
    return bytes(b)
def wavefmt(rate):return struct.pack('<HHIIHH',1,1,rate,rate*2,2,16)
def chunk(kind,v):return kind+P(len(v))+v+(b'\0' if len(v)%2 else b'')
def wav(fmt,pcm):
    v=b'WAVE'+chunk(b'fmt ',fmt)+chunk(b'data',pcm)
    return b'RIFF'+P(len(v))+v
def payload(w):
    at=12
    while at+8<=len(w):
        n=int.from_bytes(w[at+4:at+8],'little')
        if w[at:at+4]==b'data':
            assert at+8+n<=len(w)
            return at+8,w[at+8:at+8+n]
        at+=8+n+(n&1)
    raise ValueError('no data chunk')
def dump(p,x):p.write_text(json.dumps(x,ensure_ascii=False,indent=2),encoding='utf8')
def build(root,inventory,owners):
    rows=json.load(gzip.open(inventory,'rt',encoding='utf8'))
    def real(predicate):
        items=[Path(p) for p,n,h in sorted(rows,key=lambda r:abs(r[1]-22000)) if predicate(p.lower(),bytes.fromhex(h))]
        return items[0]
    oggpath=real(lambda p,b:b.startswith(b'OggS') and b'vorbis' in b[:38])
    ogg=oggpath.read_bytes()
    pcm=struct.pack('<256h',*[(n*499 % 31013)-15500 for n in range(256)])
    fmt=wavefmt(22050);wave=wav(fmt,pcm)
    e=root/'期望载荷'; e.mkdir(parents=True,exist_ok=True)
    cases=[];nested=root/'混合封包';nested.mkdir(exist_ok=True)
    z=zipfile.ZipFile(nested/'audio.zip','w',zipfile.ZIP_DEFLATED)
    def add(tag,suffix,raw,ext,out,variant='',origin=None):
        id=tag.replace('/','_')+'_'+str(len(cases)+1)
        selected=Path('文件夹验收输入')/id
        name='voice_001'+suffix
        if origin:
            source=Path(origin['path'])
            name=Path(*source.relative_to(source.anchor).parts[2:]).with_suffix(suffix)
        src=selected/name
        dest=root/src;dest.parent.mkdir(parents=True,exist_ok=True);dest.write_bytes(raw)
        canonical=e/(id+ext);canonical.write_bytes(out)
        kind='实物原件' if origin and 'offset' not in origin else '实物原始载荷' if origin else '构造文件'
        cases.append(dict(tag=tag,owner=owners[tag],id=id,source=src.as_posix(),variant=variant,
            selected=selected.as_posix(),sample=kind,origin=origin,expected=canonical.relative_to(root).as_posix(),entries=1,
            sourceSha256=sha256(raw).hexdigest(),outputSha256=sha256(out).hexdigest()))
        z.writestr('voice/'+id+suffix,raw)
    wrap=lambda tag,suffix,prefix:add(tag,suffix,prefix+ogg,'.ogg',ogg)
    add('OGG','.ogg',ogg,'.ogg',ogg,'Vorbis 原流',dict(path=str(oggpath)))
    for title in ['little busters','clannad']:
        sample=real(lambda p,b:title in p and b.startswith(b'RIFF') and b[20:22]==b'\1\0' and b'WAVE' in b[:16])
        b=sample.read_bytes();add('WAV','.wav',b,'.wav',b,'PCM',dict(path=str(sample)))
    for title in ['kanon','\\air\\']:
        sample=real(lambda p,b:title in p and b.startswith(b'RIFF') and b[20:22]==b'U\0')
        b=sample.read_bytes();at,m=payload(b)
        add('WAV','.wav',b,'.mp3',m,'WAVE_FORMAT_MPEGLAYER3',dict(path=str(sample)))
        add('MP3','.mp3',m,'.mp3',m,'原声 MPEG 音频帧',dict(path=str(sample),offset=at,length=len(m)))
    wrap('AOG','.aog',header(44,{0:b'AoiOgg'}))
    wrap('AOG','.aog',header(56,{0:b'AoiOgg',12:b'Decode'}))
    wrap('AOG/SYS3','.aog',b'AOGG'+bytes(16))
    wrap('EOG','.eog',b'CRM\0'+bytes(4))
    wrap('IKM','.ikm',header(72,{0:b'IKM\0',36:P(len(ogg))}))
    wrap('OGGPAK','.ogg',header(15,{0:b'OGGPAK',11:P(len(ogg))}))
    wrap('KOG','.kog',P(0,12,0))
    wrap('OGV','.ogv',header(12,{0:b'OGV\0'})+chunk(b'fmt ',fmt)+b'data'+P(len(ogg)))
    add('OWP','.owp',bytes(v^57 for v in ogg),'.ogg',ogg)
    wrap('BGM/SOFTPAL','.ogg',b'BGM '+P(0,0))
    wrap('PCM','.pcm',b'XPCM'+P(len(pcm),5,len(ogg)))
    def raw(tag,ext,h):add(tag,ext,h+pcm,'.wav',wave)
    raw('PCM','.pcm',b'XPCM'+P(len(pcm),0)+fmt)
    raw('BGM/HARVEST','.bgm',b'BGM0'+fmt+b'dar\0'+P(len(pcm)))
    raw('SED/HARVEST','.sed',b'SE'+fmt+b'da'+P(len(pcm)))
    raw('ESD','.esd',header(32,{0:b'ESD ',8:P(22050),12:H(16),16:H(1)}))
    raw('STR','.str',header(32,{0:b'WSTR',4:H(1,16),8:P(22050)}))
    raw('KWF','.kwf',header(64,{0:b'KWF0'+P(3),40:fmt}))
    raw('WPN','.wpn',header(36,{0:b'WBD\x1aWAV',8:P(2),16:P(36,16),28:P(52,len(pcm))})+fmt)
    raw('WHC','.whc',fmt+H(0))
    raw('NSF','.nsf',fmt)
    raw('PCM/ICE','.pcm',fmt+H(0)+P(len(pcm)))
    raw('CMB/PCM','.cmb',P(len(pcm),16)+fmt)
    add('P16','.p16',pcm,'.wav',wav(wavefmt(44100),pcm))
    for tag,ext,data in [('WRG','.wrg',bytes(v^255 for v in wave)),('VZY','.vzy',bytes(4)+wave[4:8]+bytes(8)+wave[16:]),
        ('WAV/BROWNIE','.wav',b'g#tX'+bytes(v^92 for v in wave[4:16])+wave[16:]),
        ('MUW','.muw',wave[:8]+b'PCMWFMT '+wave[16:])]:
        add(tag,ext,data,'.wav',wave)
    z.close()
    assert {r['tag'] for r in cases}==set(owners)
    dump(root/'本轮样本.json',cases)
    bad=root/'反例';bad.mkdir(exist_ok=True)
    (bad/'odd.p16').write_bytes(pcm[:9])
    (bad/'false.wav').write_bytes(wave[:32])
    (bad/'truncated.mp3').write_bytes(m[:9])
    (bad/'mode.kwf').write_bytes(header(64,{0:b'KWF0'+P(1),40:fmt})+pcm)
    corrupted=bytearray(ogg);corrupted[-1]^=1
    (bad/'crc.aog').write_bytes(b'AoiOgg'+bytes(38)+corrupted)
    print(len(cases),len(owners))
if __name__=='__main__':
    root=Path(sys.argv[1]);build(root,root/'素材区文件头.json.gz',json.loads((root/'本轮类型.json').read_text(encoding='utf8')))
