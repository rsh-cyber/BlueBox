"""Verify the sealed source, media checksums, installed entrances and each historical reference."""
import collections, hashlib, json, os, re, struct, zipfile, zlib
from pathlib import Path

PRODUCT=Path(__file__).resolve().parents[2]
QA=PRODUCT/'artifacts/0.5.14_核验'
def read(p): return json.loads(p.read_text(encoding='utf-8-sig'))
def digest(p):
    with p.open('rb') as f: return hashlib.file_digest(f,'sha256').hexdigest()

MAGIC=bytes.fromhex('5850330d0a200a1a8b6701')
def xpindex(p):
    def chunks(data):
        at=0
        while at<len(data):
            tag,size=struct.unpack_from('<4sQ',data,at);at+=12
            if size>len(data)-at:raise ValueError('invalid chunk')
            yield tag,data[at:at+size];at+=size
    entries=[];visited=set();budget=64<<20
    with p.open('rb') as stream:
        if stream.read(11)!=MAGIC:raise ValueError('header')
        while True:
            pos,=struct.unpack('<Q',stream.read(8))
            if pos in visited or len(visited)>128:raise ValueError('cyclic index')
            visited.add(pos);stream.seek(pos);flag=stream.read(1)[0]
            if flag&~129:raise ValueError('unknown index mode')
            n,=struct.unpack('<Q',stream.read(8));plain=struct.unpack('<Q',stream.read(8))[0] if flag&1 else n
            if n>64<<20 or plain>budget:raise ValueError('index exceeds bounds')
            b=stream.read(n)
            if flag&1:
                z=zlib.decompressobj();b=z.decompress(b,plain+1)
                if not z.eof or z.unused_data:raise ValueError('invalid index stream')
            if len(b)!=plain:raise ValueError('index length')
            budget-=plain
            for tag,rec in chunks(b):
                if tag!=b'File':continue
                fields=dict(chunks(rec));info=fields[b'info'];prot,size,stored,chars=struct.unpack_from('<IQQH',info)
                name=info[22:22+chars*2].decode('utf-16le',errors='surrogatepass')
                entries.append(dict(name=name,protected=prot,size=size,stored=stored,adler=struct.unpack('<I',fields[b'adlr'])[0],segments=list(struct.iter_unpack('<IQQQ',fields[b'segm']))))
            if not flag&128:break
    return entries

def crc_table():
    table=[]
    for i in range(256):
        v=i<<24
        for _ in range(8): v=((v<<1)^(0x04c11db7 if v&0x80000000 else 0))&0xffffffff
        table.append(v)
    return table

def media_evidence(e,p):
    (packed,pos,plain,size),=e['segments']
    with p.open('rb') as f:f.seek(pos);v=f.read(size)
    result=dict(name=e['name'],package=p.name,offset=pos,storedBytes=size,clearBytes=plain,protected=e['protected'],expectedAdler=e['adler'],storedSHA256=hashlib.sha256(v).hexdigest())
    if packed:
        result['zlibHeader']=v[:2].hex();result['zlibTrailer']=int.from_bytes(v[-4:],'big')
        assert result['zlibTrailer']==e['adler'] and (int.from_bytes(v[:2],'big')%31)==0
        try: zlib.decompress(v)
        except zlib.error as ex:result['zlibError']=str(ex)
        else:raise ValueError('source changed and whole stream now decodes')
        try:
            raw=zlib.decompress(v[2:-4],-15);result.update(rawDeflateLength=len(raw),rawDeflateAdler=zlib.adler32(raw))
        except zlib.error as ex:result['rawDeflateError']=str(ex)
    else:
        result['actualAdler']=zlib.adler32(v);assert result['actualAdler']!=e['adler']
        if v.startswith(b'\x89PNG\r\n\x1a\n'):
            at=8;errors=[]
            while at<len(v):
                n,=struct.unpack_from('>I',v,at);end=at+8+n
                if end+4>len(v):raise ValueError('PNG bounds')
                ref=struct.unpack_from('>I',v,end)[0];actual=zlib.crc32(v[at+4:end])
                if ref!=actual:errors.append(dict(offset=at,chunk=v[at+4:at+8].decode(),expected=ref,actual=actual))
                at=end+4
            result['badPngChunks']=errors;assert errors
        elif v.startswith(b'OggS'):
            table=crc_table();at=0;errors=[]
            while at<len(v):
                n=v[at+26];end=at+27+n+sum(v[at+27:at+27+n]);page=bytearray(v[at:end])
                if len(page)!=end-at:raise ValueError('Ogg page bounds')
                ref=struct.unpack_from('<I',page,22)[0];page[22:26]=bytes(4);crc=0
                for x in page:crc=((crc<<8)&0xffffffff)^table[(crc>>24)^x]
                if ref!=crc:errors.append(dict(offset=at,magic=page[:4].hex(),expected=ref,actual=crc))
                at=end
            result['badOggPages']=errors;assert errors
    return result

def verify_exports(index, assets, output, failures):
    remaining={(package,entry['name']):entry for package,entries in index.items() for entry in entries}
    checked_paths=set()
    for asset in assets:
        entry=remaining.pop((asset['package'],asset['name']))
        path=Path(asset['rawPath'])
        sha=hashlib.sha256();adler=1;length=0
        with path.open('rb') as stream:
            while block:=stream.read(1<<20):
                sha.update(block);adler=zlib.adler32(block,adler);length+=len(block)
        assert (length,adler,sha.hexdigest())==(entry['size'],entry['adler'],asset['sha256'].lower()),asset['id']
        checked_paths.add(path)
    assert set(remaining)==failures
    rows=linked=missing=0;missing_names=set()
    with (output/'文本/台词与原语音.jsonl').open(encoding='utf-8-sig') as stream:
        for line in stream:
            row=json.loads(line);rows+=1
            if row['voicePaths']:
                assert all(Path(v) in checked_paths for v in row['voicePaths']),row['id']
                linked+=1
            elif row['voiceName']:
                missing+=1;missing_names.add(row['voiceName'])
    return dict(exportsChecked=len(assets),archiveSizeAndAdlerMatch=len(assets),projectSha256Match=len(assets),
                dialogueRows=rows,rowsLinkedToVerifiedFiles=linked,rowsWithUnresolvedVoiceName=missing,
                unresolvedVoiceNames=sorted(missing_names))

def audit():
    baseline=read(QA/'对照输入.json');game=Path(baseline['game']);out=next((PRODUCT.parents[1]/'06_测试软件输出').glob('恋爱，我就借走了_*'))
    original=read(QA/'原85个引用.json');failed={(i['package'],i['name']) for i in baseline['failures']}
    index={p.name:xpindex(p) for p in game.glob('*.xp3')}
    cases=[media_evidence(e,game/p) for p,entries in index.items() for e in entries if (p,e['name']) in failed]
    assert len(cases)==len(failed)==11
    files=[];origins=[]
    for p in game.rglob('*'):
        if not p.is_file():continue
        sha=hashlib.sha256();positions=[];tail=b'';at=0
        with p.open('rb') as f:
            while block:=f.read(4<<20):
                sha.update(block);data=tail+block;cursor=0
                while (found:=data.find(MAGIC,cursor))>=0:
                    positions.append(at-len(tail)+found);cursor=found+len(MAGIC)
                at+=len(block);tail=data[-10:]
        row=dict(path=str(p.relative_to(game)),size=at,sha256=sha.hexdigest(),xp3Offsets=positions)
        files.append(row)
        if positions:origins.append(row['path'])
    meta=read(out/'bluebox.project.json')
    assert set(origins)==set(index) and all(i['xp3Offsets']==[0] for i in files if i['xp3Offsets'])
    for p,h in meta['sourceFingerprints'].items():assert next(i['sha256'] for i in files if (game/i['path'])==Path(p))==h.lower()
    signatures={};duplicates=[];scanned=0;other_gaps=[]
    for e in cases:signatures.setdefault((e['clearBytes'],e['expectedAdler']),[]).append(e)
    for base,dirs,leafs in os.walk(game.parent):
        dirs[:]=[d for d in dirs if not (Path(base)/d).is_junction()] if hasattr(Path,'is_junction') else dirs
        for leaf in leafs:
            if not leaf.lower().endswith('.xp3'):continue
            p=Path(base)/leaf
            try:other=index[leaf] if p.parent==game else xpindex(p)
            except (ValueError,IndexError,KeyError,struct.error,OSError,zlib.error,OverflowError) as ex:
                other_gaps.append(dict(path=str(p.relative_to(game.parent)),error=str(ex)));continue
            scanned+=1
            for e in other:
                for wanted in signatures.get((e['size'],e['adler']),[]):
                    if p.parent!=game or (p.name,e['name'])!=(wanted['package'],wanted['name']):
                        duplicates.append(dict(source=str(p.relative_to(game.parent)),entry=e['name'],matches=wanted['name']))
    assets=[json.loads(line) for line in (out/'assets.jsonl').open(encoding='utf-8-sig')]
    embedded=[]
    for a in assets:
        with Path(a['rawPath']).open('rb') as f:h=f.read(72)
        if h.startswith((MAGIC,b'PK\x03\x04',b'7z\xbc\xaf\x27\x1c',b'Rar!\x1a\x07',b'UnityFS\0',b'RPA-3.0 ',b'RPA-2.0 ')):
            embedded.append(a['id'])
    relevant={'clear':'清层子程序中按名加载，调用可达性待核对','ED_Start':'片尾脚本中的图像引用，未找到同名条目','bgblack':'背景资源名，未验证由运行时生成','bgwhite':'背景资源名，未验证由运行时生成'}
    for n in range(1,5):relevant['CI_'+str(n)]='过场宏引用，bgimage/cutin 是搜索路径线索'
    audit=read(out/'诊断/脚本资源依赖.json')
    current={(e['kind'],e['name']):e for e in audit['references']+audit.get('excludedExamples',[])}
    assert set(current)=={(e['kind'],e['name']) for e in original['references']}
    for e in original['references']:
        hit=current[e['kind'],e['name']];e.update(state=hit['state'],matchedSources=hit.get('matchedSources',[]))
        if e['name'] in relevant:e['scope']=relevant[e['name']]
        if re.fullmatch(r'bg\d+_\d+',e['name'],re.I):e['scope']='bg_image 宏的 storage 参数；初始化脚本列出 bgimage 搜索位置，当前无此散装目录或同名包'
    record=dict(exportVerification=verify_exports(index,assets,out,failed),install=str(game),files=files,sourceEntrances=origins,entryCount=sum(map(len,index.values())),nestedArchiveHeaderHits=embedded,exportedFilesCheckedForNestedHeaders=len(assets),failures=cases,references=original['references'],referenceStates=collections.Counter(i['state'] for i in original['references']),otherXp3Checked=scanned,otherXp3NotReadable=other_gaps,alternateIndexMatches=duplicates,sourcePathEvidence=['system/initialize.tjs#55-82','#110-135','storages.tjs#9-12'],limits='嵌套检查覆盖已导出文件的常见封包头；其他作品仅按可读 XP3 目录核对长度与 Adler，未把重名文件当替代品。')
    (QA/'恋爱借用_逐项核验.json').write_text(json.dumps(record,ensure_ascii=False,indent=2),encoding='utf-8')
    print('files',len(files),'xp3',len(origins),'rejected',len(cases),'states',record['referenceStates'],'nested',embedded,'other',scanned,'alternate',len(duplicates))
if __name__=='__main__':audit()
