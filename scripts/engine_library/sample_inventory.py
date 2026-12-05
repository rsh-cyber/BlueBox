"""Index local four-byte signatures and exact extensions separately; schedule bounded reference checks."""
from pathlib import Path
import collections,json,os,struct
PRODUCT=Path(__file__).resolve().parents[2]
QA=PRODUCT/'artifacts/0.5.14_核验'
REGRESSION=PRODUCT/'artifacts/0.5.14_回归'
def build():
    runtime=json.loads((QA/'GARbro运行时注册.json').read_text(encoding='utf-8-sig'))
    by_sig=collections.defaultdict(set);by_ext=collections.defaultdict(set);records={}
    for row in runtime:
        owner=row['owner'];records[owner]={'signatureFiles':0,'extensionFiles':0,'realExamples':[],'jobs':[]}
        for n in row['signatures'] or []:
            if n:by_sig[n].add(owner)
        for e in row['extensions'] or []:
            if e:by_ext[e.lower().lstrip('.')].add(owner)
    tags={v['owner']:v['tag'] for v in runtime}
    tag_ext={'PGD/GE':{'pgd'},'BURIKO ARC':{'arc'},'PDT':{'pdt'},'OVK':{'ovk'},'NWA':{'nwa'},'G00':{'g00'},'OGG':{'ogg'},'JPEG':{'jpg','jpeg'}}
    ext_input={k:{e.lower() for e in v['extensions'] or []} for k,v in ((v['owner'],v) for v in runtime)}
    counts=collections.Counter();errors=[]
    # Only the original game folders and the generated fixtures are counted as separate input classes.
    for src,root in [('fixture',REGRESSION),('installation',Path('D:/gal'))]:
        for base,dirs,files in os.walk(root,followlinks=False):
            dirs[:]=sorted(d for d in dirs if not getattr(Path(base,d),'is_junction',lambda:False)())
            for name in sorted(files):
                p=Path(base,name);ext=p.suffix.lower().lstrip('.')
                try:
                    if p.stat().st_size<4:continue
                    with p.open('rb') as f:header=f.read(4)
                    if len(header)!=4:continue
                except OSError as ex:errors.append([str(p),str(ex)]);continue
                counts[src]+=1;sig=int.from_bytes(header,'little')
                sh=by_sig[sig];eh=by_ext[ext]
                for owner in sh:
                    rec=records[owner];rec['signatureFiles']+=1
                    if src=='installation' and len(rec['realExamples'])<2:rec['realExamples'].append(str(p))
                for owner in eh:records[owner]['extensionFiles']+=1
                if ext in {'exe','dll','tpm','sys','ocx','msi','scr','com'}:continue
                size=p.stat().st_size
                if size>256<<20:continue
                for owner in sh | (eh if src=='fixture' else set()):
                    tag=tags[owner];exact=owner in sh
                    if src=='installation' and (not exact or sum(b>=32 for b in header)<2):continue
                    if not exact and ext not in ext_input[owner]:continue
                    if src=='fixture' and ext in {'json','jsonl','html','md'} and not exact:continue
                    score=(0 if exact else 7)+(0 if ext in (ext_input[owner]|tag_ext.get(tag,set())) else 2)+(1 if src=='fixture' else 0)
                    if any(w in str(p) for w in ('损坏','错误','失败','边界','异常','无效','corrupt','broken','truncat','unsafe')):score+=20
                    jobs=records[owner]['jobs']
                    if any(j['file']==str(p) for j in jobs):continue
                    jobs.append(dict(file=str(p),sample=src,basis='signature' if exact else 'extension',score=score,size=size))
                    jobs.sort(key=lambda j:(j['score'],0 if 128<=j['size']<=4<<20 else 1,j['size'],j['file']))
                    del jobs[4:]
    # Some genuine readers have no fixed magic. Keep narrow extension matches in a separate trial set.
    denied={'exe','dll','tpm','sys','ocx','msi','scr','com','txt','ini','cfg','json','html','md','log','xml','sig'}
    def supplement(p,source,header=None):
        ext=p.suffix.lower().lstrip('.')
        if not ext or ext in denied:return
        hints=by_ext.get(ext,set())
        if len(hints)>10:hints=set()
        exact=by_sig.get(int.from_bytes(header,'little'),set()) if header and sum(b>=32 for b in header)>=2 else set()
        if not hints and not exact:return
        size=p.stat().st_size
        if size<16 or size>256<<20:return
        for owner in hints|exact:
            record=records[owner]
            if any(j['file']==str(p) for j in record['jobs']):continue
            jobs=record.setdefault('supplementalJobs',[])
            if any(j['file']==str(p) for j in jobs):continue
            jobs.append(dict(file=str(p),sample=source,basis='signature' if owner in exact else 'extension',size=size))
            jobs.sort(key=lambda j:(j['basis']!='signature',j['sample']!='verified-export',not 128<=j['size']<=4<<20,j['size'],j['file']))
            del jobs[3:]
    for base,dirs,names in os.walk('D:/gal',followlinks=False):
        dirs[:]=sorted(d for d in dirs if not getattr(Path(base,d),'is_junction',lambda:False)())
        for name in names:supplement(Path(base,name),'installation')
    import hashlib
    exports=PRODUCT.parents[1]/'06_测试软件输出'
    verified_files=0
    for manifest in sorted(exports.glob('*/assets.jsonl')):
        choices=collections.defaultdict(list)
        with manifest.open(encoding='utf-8-sig') as stream:
            for line in stream:
                record=json.loads(line);p=Path(record['rawPath']);sha=record.get('sha256')
                if not sha or not p.suffix or not 16<=record['decodedSize']<=16<<20:continue
                items=choices[p.suffix.lower()]
                items.append((not 128<=record['decodedSize']<=4<<20,record['decodedSize'],str(p),sha))
                items.sort();del items[3:]
        for group in choices.values():
            for _,_,name,sha in group:
                p=Path(name)
                if not p.is_file():continue
                data=p.read_bytes()
                if hashlib.sha256(data).hexdigest()!=sha.lower():continue
                verified_files+=1;supplement(p,'verified-export',data[:4])
    result={'counts':counts,'verifiedExportSamples':verified_files,'readErrors':errors,'records':records}
    (QA/'样本入口索引.json').write_text(json.dumps(result,ensure_ascii=False),encoding='utf-8')
    print('headers',counts,'read errors',len(errors),'eligible readers',sum(bool(r['jobs']) for r in records.values()))
if __name__=='__main__':build()
