"""Small named-entry, generated-name and split-table archives with independent expected outputs."""
from pathlib import Path
import struct,hashlib,json,subprocess,sys,concurrent.futures
from audio_folder_fixtures import wav,wavefmt,dump
from verify_audio_folder_ports import read,lines,digest,run
P=lambda n:struct.pack('<I',n)
def create(root):
    good=root/'构造输入';good.mkdir(parents=True,exist_ok=True)
    negative=root/'反例输入';negative.mkdir(exist_ok=True)
    expectations=[]
    raw=[wav(wavefmt(22050),struct.pack('<80h',*[i*107-4962 for i in range(80)])),wav(wavefmt(44100),bytes(range(80)))]
    names=['VO_1.wav','BGM2.wav']
    def build(tag,suffix,layout,head=None,variant=''):
        fname=f'case{len(expectations):02}'+suffix
        table,seq=layout()
        b=(head or b'')+table+b''.join(raw)
        (good/fname).write_bytes(b)
        src=root/'按格式选择'/Path(fname).stem/fname;src.parent.mkdir(parents=True,exist_ok=True);src.write_bytes(b)
        (negative/fname).write_bytes(b[:13])
        expectations.append(dict(tag=tag,source=fname,variant=variant,rows=[dict(name=n,sha256=hashlib.sha256(p).hexdigest().upper(),
            category='其他音频' if tag=='GSD' else '语音' if i==0 else '音乐') for i,(n,p) in enumerate(zip(seq,raw))]))
    def series(tag,ext,magic,start,width,countAt,field,nlen,off,size,base=0,short=False,mask=0,skip=False,whole=False,baseField=None,generated=False,extra=None,variant=''):
        def form():
            count=2+int(skip);head=bytearray(start+count*width);head[:len(magic)]=magic
            struct.pack_into('<H' if short else '<I',head,countAt,count)
            if whole:head[4:8]=P(len(head)+sum(map(len,raw)))
            if baseField is not None:head[baseField:baseField+4]=P(len(head))
            if extra:extra(head)
            pos=len(head)
            for i,body in enumerate(raw):
                at=start+width*(i+int(skip and i==1))
                if field is not None:
                    name=names[i].encode().ljust(nlen,b'\0');head[at+field:at+field+nlen]=bytes(x^mask for x in name)
                if off is not None:head[at+off:at+off+4]=P(pos-(len(head) if base else 0))
                if size is not None:head[at+size:at+size+4]=P(len(body))
                pos+=len(body)
            if skip and tag=='FPK/2.00':head[start+width+field]=47
            return head,([f'{i:05}.wav' for i in range(2)] if generated else names)
        build(tag,ext,form,variant=variant)
    series('DLB','.dlb',b'<< dlb file Ver1.00>>\0',24,21,22,0,13,13,17,short=True)
    series('DLB/V0','.dlb',b'',2,21,0,0,13,13,17,short=True)
    series('K3','.k3',b'K3',6,64,2,32,32,0,4,base=1)
    series('PACK/CDPA','.pak',b'PACK',8,40,4,0,32,36,32)
    series('PAK/FilePack','.pak',b'FilePack',12,40,8,0,32,36,32,mask=255)
    series('FPK/2.00','.fpk',b'FPK 2.00',32,32,28,8,24,0,4,skip=True)
    series('PAK/P8','.pak',b'',4,28,0,0,16,24,16,skip=True)
    series('PAC/TIGERMAN','.pac',bytes(4),20,24,4,0,16,16,20,base=1)
    for s in ('.pk','.cpc'):series('PK/B-ROOM',s,b'',4,24,0,8,16,None,4,variant=s)
    series('DPK/SYSD','.dpk',b'PA',8,20,2,0,16,None,16,whole=True,short=True)
    series('GSD','.gsd',b'GSD\0',52,32,28,None,0,0,4,base=1,baseField=8,generated=True)
    for nameLength,width,v in [(12,32,0),(48,64,1)]:
        series('ISA','.isa',b'ISM ARCHIVED',16,width,12,0,nameLength,nameLength+4,nameLength+8,short=True,
               extra=lambda h:h.__setitem__(slice(14,16),struct.pack('<H',v)),variant='v'+str(v))
    for wide in (False,True):
        def luna():
            width=272 if wide else 268;base=16+width*2
            h=bytes.fromhex('82cf82ad')+P(2)+P(base)+P(0)
            table=b''
            for i,(name,body) in enumerate(zip(names,raw)):
                pos=0 if i==0 else len(raw[0]);field=name.encode()
                table+=field.ljust(256,b'\0')+struct.pack('<Q' if wide else '<I',pos)+P(len(body))+P(len(field))
            return h+table,names
        build('PAC/LUNA','.pac',luna,variant='64 位偏移' if wide else '32 位偏移')
    def sceplay():
        hdr=b'pak\0'+P(3);table=b''.join(x.encode().ljust(24,b'\0') for x in [names[0],'unused',names[1]])
        sizes=P(len(raw[0]))+P(0)+P(len(raw[1]));start=8+32*3
        return hdr+table+sizes+P(start)+P(0xffffffff)+P(start+len(raw[0])),names
    build('PAK/SCEPLAY','.pak',sceplay)
    dump(root/'构造样本期望.json',expectations)
def verify(root,output,cmd):
    plans=read(root/'构造样本期望.json');refs={r['source']:r for r in read(root/'原版构造样本.json')}
    owners=read(root.parent/'封包类型.json')
    output.mkdir(parents=True,exist_ok=True)
    def check(c):
        tag=c['tag'];src=c['source'];key=Path(src).stem
        project=output/key;folder=root/'按格式选择'/key;scan=output/(key+'.json')
        run(*cmd,'--scan',folder,'--report',scan,'--rules-only')
        run(*cmd,'--extract',folder,'--output',project,'--rules-only','--no-compose')
        r=read(scan);assert Path(r['selectedFolder']).resolve()==folder.resolve()
        assert any(t['reader']==owners[tag] and t['source']==src and t['result']=='directory-read' and t['reason']=='accepted' for t in r['readerTrials']),(tag,src,r['readerTrials'])
        orig=refs[src];assert orig.get('owner')==owners[tag],(tag,orig)
        assets=lines(project/'assets.jsonl');reg={x['id']:x for x in lines(project/'整理结果/资源清单.jsonl')}
        assert len(assets)==len(orig['rows'])==len(c['rows'])==len(reg)
        assert not read(project/'整理结果/整理报告.json').get('issues')
        counts=read(project/'运行结果.json');assert counts['unreadablePackages']==counts['unexportedEntries']==0
        for expected,asset,reference in zip(c['rows'],assets,orig['rows']):
            assert expected['name']==asset['originalName']==reference['name']
            assert expected['sha256']==asset['sha256']==reference['sha256']==digest(Path(asset['rawPath'])).upper()
            row=reg[asset['id']];assert row['category']==expected['category'],(tag,row)
            dest=project/'整理结果'/row['output'];assert digest(dest).upper()==expected['sha256']
        return dict(owner=owners[tag],tag=tag,source='封包/'+src,sample='构造文件',entries=len(assets),variant=c['variant'],sourceSha256=digest(folder/src),expected=c['rows'],
            implementation='SplitArchiveTables.cs' if tag in ('ISA','PAC/LUNA','PAK/SCEPLAY') else 'FixedDirectoryFormats.cs',scope='已核对所列目录布局、记录名称、偏移、大小、整理后的分类及载荷。',reference='GARbro 目录及逐项载荷一致')
    with concurrent.futures.ThreadPoolExecutor(max_workers=3) as pool:rows=list(pool.map(check,plans))
    run(*cmd,'--scan',root/'反例输入','--rules-only','--report',output/'反例.json')
    assert not any(t['result']=='directory-read' for t in read(output/'反例.json')['readerTrials'])
    assert {r['tag'] for r in rows}==set(owners)
    dump(output/'封包验收明细.json',rows);print(len(rows),'folders;',len(owners),'types;',sum(r['entries'] for r in rows),'entries')
if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root)
    else:verify(root,Path(sys.argv[3]),sys.argv[4:])
