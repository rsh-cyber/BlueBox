"""Build a searchable, evidence-scoped acceptance ledger alongside the original static catalogue."""
from pathlib import Path
from collections import Counter
import base64,gzip,hashlib,json,os,sqlite3,struct,tempfile
from contextlib import ExitStack, closing
from sample_inventory import PRODUCT,QA
from verify import check as verify_baseline

CAT=PRODUCT/'docs/引擎库'
def read(p):return json.loads(p.read_text(encoding='utf-8-sig'))
def dump(x):return json.dumps(x,ensure_ascii=False,separators=(',',':'))
def digest(p):
    with p.open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()
def refs(value):
    if isinstance(value,dict):
        if isinstance(value.get('ref'),int):yield value['ref']
        for item in value.values():yield from refs(item)
    elif isinstance(value,list):
        for item in value:yield from refs(item)

# Each association is scoped to the behavior exercised, including APIs that only partially overlap the reference.
PROOFS={
 'RGSSAD':('RgssArchive','RGSSAD 1/3 自动载入'), 'PKD':('IndexedAudioAndPack','@advdx-valid.pkd'),
 'BURIKO ARC':('BurikoArchive','@bgi20-valid.arc'),'BGI':('BurikoArchive','@bgi1-valid.arc'),
 'BW':('BurikoArchive','#65'),'CompressedBG':('BurikoImage','BGI 8×8 CompressedBG'),
 'EENC':('ExtractionService','EENC 与 EENZ'),'HG3':('Hg3Image','HG-3 提取自动转 PNG'),
 'INT':('NativeArchives','CatSystem2 依赖 KIF'),'TLG':('TlgImage','TLG5 RGB 和 BGRA'),
 'XP3':('Xp3Archive','@xp3-valid.xp3'),'NS2':('NscripterArchive','NScripter 三种明文目录'),
 'NSA':('NscripterArchive','NScripter 三种明文目录'),'SAR':('NscripterArchive','NScripter 三种明文目录'),
 'G00':('RealLiveRaster','RealLive 整作入口'),'G00/v2':('RealLiveRaster','RealLive 整作入口'),
 'NWA':('RealLiveNwa','NWK 内容独立试读'),'OVK':('IndexedAudioAndPack','@reference.ovk'),
 'PDT':('Pdt10','AVG32 按实际图层'),'SEEN':('NativeArchives','AVG32 PACL 脚本包'),
 'RPA':('RpaArchive',"Ren'Py RPA 2/3"),'PAC/AMUSE':('SoftpalPac','PAC 索引与尾部校验'),
 'PGD3':('PgdDecoder','PGD3 区域还原'),'PGD/GE':('PgdDecoder','GE3 三种行预测'),
 'UM3':('ExtractionService','UM3 只变换头部范围'),'YPF':('YpfArchive','YPF 从内容发现')
}

def build(summary_output=None):
    base=sqlite3.connect((CAT/'引擎库.sqlite3').as_uri()+'?mode=ro&immutable=1',uri=True)
    verify_baseline(CAT,Path(read(QA/'对照输入.json')['original']), acceptance=False)
    reader_data={r['owner']:r for r in read(QA/'GARbro运行时注册.json')}
    probes={r['owner']:r for r in read(QA/'原版样本试读.json')}
    nnn=read(QA/'SystemNNN四项对照.json')
    assert len(nnn)==4 and all(v['exported']>0 and v['exported']==v['byteRangeMatches'] for v in nnn.values())
    sample_index=read(QA/'样本入口索引.json')
    native_tests=read(PRODUCT/'artifacts/0.5.14_交付回归/测试报告.json')
    assert native_tests['failed']==0
    tests=[v['name'] for v in native_tests['results'] if v['passed']]
    first={v[0]:v for v in read(QA/'首批原有读取器复验.json')}
    stock=read(QA/'GARbro原读取器对照.json');neg=[r for pack in stock for r in pack['results'] if not r['control']]
    assert len(neg)==11 and all(v['actual']!=v['expected'] and v['forcedNekoAdler']!=v['expected'] for v in neg)
    assert len(stock)==6 and all(any(v['control'] and v['actual']==v['expected'] for v in pack['results']) for pack in stock)
    incident=read(QA/'恋爱借用_逐项核验.json')
    schemes={r['title']:r for r in read(QA/'XP3原版配置逐项向量.json')}
    assert len(schemes)==base.execute("select count(*) from scheme_case where tag='XP3' and field='KnownSchemes'").fetchone()[0]
    profiles=read(PRODUCT/'src/BlueBox.Core/Profiles/Xp3Cx.json')+read(PRODUCT/'src/BlueBox.Core/Profiles/Xp3Neko.json')
    vec_project=QA/'88组联合验证';coverage=read(vec_project/'诊断/封包覆盖报告.json')['packages']
    groups={i:g for i,g in enumerate(profiles)};counts=Counter()
    for line in (vec_project/'assets.jsonl').read_text(encoding='utf-8-sig').splitlines():
        a=json.loads(line);n=int(Path(a['package']).stem);assert n in groups
        p=Path(a['rawPath']);assert p.read_bytes()==(QA/'Cx向量'/a['name']).read_bytes() and digest(p)==a['sha256'].lower()
        counts[n]+=1
    assert len(coverage)==len(groups)==len(counts) and all(counts[n]==3 for n in groups)
    by_title={title:(i,'Cx' if 'table' in g else 'NekoWorks') for i,g in groups.items() for title in g['titles']}
    mah=read(PRODUCT/'artifacts/0.5.13_实测/魔法使之夜_验收.json')
    assert mah['payloadChecks']['sourceAdler32']==8908 and any('Mahoutsukai no Yoru' in s for s in mah['cxSelection'])
    counts_base={name:base.execute('select count(*) from "'+name+'"').fetchone()[0] for name, in base.execute("select name from sqlite_master where type='table'")}
    used=set();all_graph_refs=0
    for file, in base.execute('select distinct file from graph_node'):
        ids={v for v, in base.execute('select id from graph_node where file=?',(file,))}
        sc={v for v, in base.execute('select id from graph_schema where file=?',(file,))}
        for rid,js in base.execute('select id,metadata from graph_node where file=?',(file,)):
            obj=json.loads(js);cross=list(refs(obj));assert all(k in ids for k in cross)
            if 'schema' in obj:assert obj['schema'] in sc
            all_graph_refs+=len(cross)
        if file=='GameData/Formats.dat':used=ids
    weak=lambda h:sum(b>=32 for b in bytes.fromhex(h))<2
    old={(v['owner'],v['signatureHex']) for v in read(CAT/'封包主签名.json')['formats']}
    sigrows=sorted((owner,r['tag'],struct.pack('<I',n).hex().upper()) for owner,r in reader_data.items() if r['category']=='ArcFormats' for n in set(r['signatures']) if n)
    rt={(owner,h) for owner,t,h in sigrows};extras=rt-old
    rows=[];reader_states=Counter();case_states=Counter()
    def display(k,t,g,state,note,keywords,source):rows.append([k,t,g,state,note,keywords,source])
    def addissue(name,note):display('问题与边界',name,'核验','需留意',note,'异常 缺口 风险','本次逐项核验')
    with tempfile.TemporaryDirectory(dir=CAT,prefix='.accept-') as temp, ExitStack() as stack:
        tmp=Path(temp);conn=stack.enter_context(closing(sqlite3.connect(tmp/'核验账本.sqlite3')))
        conn.executescript("""
        CREATE TABLE reader_audit(owner TEXT PRIMARY KEY, category TEXT, family TEXT, static_tag TEXT, live_tag TEXT, registered INT, native_state TEXT, native_scope TEXT, implementation TEXT, evidence TEXT, reference_state TEXT, observed_samples TEXT, static_entrypoints TEXT, corpus_hits TEXT);
        CREATE TABLE scheme_audit(id INTEGER PRIMARY KEY, tag TEXT, field TEXT, title TEXT, graph_class TEXT, graph_refs TEXT, group_readers TEXT, original_state TEXT, original_evidence TEXT, native_state TEXT, native_evidence TEXT);
        CREATE TABLE scheme_group_audit(tag TEXT PRIMARY KEY,type TEXT, graph_id INT, case_count INT, readers TEXT);
        CREATE TABLE runtime_signature(owner TEXT,tag TEXT,hex TEXT,lookup_enabled INT, present_in_static INT,PRIMARY KEY(owner,hex));
        CREATE TABLE archive_evidence(package TEXT PRIMARY KEY,entries INT,original_checks TEXT);
        CREATE TABLE payload_failure(package TEXT,name TEXT,detail TEXT,PRIMARY KEY(package,name));
        CREATE TABLE dependency_audit(kind TEXT,name TEXT,state TEXT,detail TEXT,PRIMARY KEY(kind,name));
        CREATE TABLE baseline_inventory(table_name TEXT PRIMARY KEY,records INT);
        CREATE TABLE source_check(path TEXT PRIMARY KEY,sha256 TEXT);
        CREATE TABLE scan_audit(folder TEXT PRIMARY KEY, files INT, header_checks INT, candidates TEXT, limits TEXT);
        CREATE TABLE audit_summary(key TEXT PRIMARY KEY, value TEXT);
        """)
        owners=set()
        for owner,family,tag,category,legacy,scope,metadata in base.execute('select owner,family,tag,category,status,scope,metadata from reader order by owner'):
            owners.add(owner);live=reader_data.get(owner);real_tag=live['tag'] if live else ''
            probe=probes.get(owner,{});checks=probe.get('checks',[])
            yes=[x for x in checks if x['state']!='拒绝样本']
            state='无正样本核验';eligible=sample_index['records'].get(owner,{})
            if not live:state='当前发布包未注册'
            elif probe:state='本批试读未得到正例'
            if yes:state='原版样本返回数据'
            reference_detail=checks[:]
            for key in ('workerIssue','supplementalWorkerIssue'):
                if probe.get(key):reference_detail.append({'workerIssue':probe[key]})
            if owner.endswith('.KiriKiri.Xp3Opener'):
                state='原版目录与独立载荷校验';reference_detail.append({'artifact':'GARbro原读取器对照.json','controls':6,'damaged':11})
            if owner.endswith('.BellDa.PwAudio') and yes:state='通用 WAV 命中，作品专用变体待证'
            if owner.endswith('.MAGES.FARCOpener') and yes:state='接受其他格式的构造包，身份待证'
            if owner.endswith('.LiveMaker.VffOpener') and yes:state='存档目录抽验，主体封包待证'
            if owner.endswith('.Microsoft.CabOpener') and yes:state='原版读取 DirectX 安装用 CAB'
            if owner.endswith('.PkWare.ZipOpener') and yes:state='原版读取存档 ZIP'
            local='未登记与该类型对应的蓝匣独立实现';source='';proof=''
            if legacy=='partial':
                module,match=PROOFS[tag]
                if tag=='HG3' and category=='ArchiveFormat':match='HG-3 无损' if any(t.startswith('HG-3 无损') for t in tests) else 'HG-3 重复帧编号'
                assert (PRODUCT/'src/BlueBox.Core'/(module+'.cs')).is_file()
                source='src/BlueBox.Core/'+module+'.cs'
                if match.startswith('@'):
                    fixture=first[match[1:]];assert fixture[1]>0 and fixture[2]==0
                    proof='首批原有读取器复验.json · '+dump(fixture)
                elif match=='#65':
                    source_report=base.execute('select source from observation where id=65').fetchone()[0]
                    d=read(PRODUCT.parents[1]/source_report);assert d['decoders']['BW-Vorbis']>0
                    proof=source_report+' · BW-Vorbis '+str(d['decoders']['BW-Vorbis'])
                else:
                    matched=[t for t in tests if t.startswith(match)];assert matched,(tag,match)
                    proof='0.5.14_交付回归/测试报告.json · '+matched[0]
                local='部分实现，有范围内证据'
                if tag=='XP3':
                    scope+=' 已复核 86 组 Cx 与 2 组 NekoWorks 的自动试读及完整载荷校验。'
                    proof+='；88组联合验证、两作原包对照'
            elif owner in nnn:
                sample=nnn[owner];source='src/BlueBox.Core/SystemNnn.cs';local='部分实现，有范围内证据'
                proof=f"0.5.14 原版与蓝匣交叉对照，{sample['exported']} 个输出逐字节对回原包偏移；"+sample['input']
                scope={'GPK':'GTB 索引与 GPK 配套，DWQ 图像载荷','VPK':'VTB 索引与 VPK 配套，逐项提取音轨','VAW':'已测封装的音效载荷','DWQ':'已测封装的图像载荷'}[tag]+'；实际输出 '+', '.join(sample['media'])
            elif owner=='ArcExtra|GameRes.Formats.Google.WebPFormat':
                local='另有媒体转换路径';scope='吉里吉里目录中的可识别静态 WebP 经蓝匣转换流程生成 PNG';source='src/BlueBox.Core/KirikiriMedia.cs';proof='魔法使之夜 4,658 张 WebP 转 PNG 验收'
            stubs={k:v['stub'] for k,v in json.loads(metadata).get('entrypoints',{}).items() if v and v.get('stub')}
            hits={k:eligible.get(k,0) for k in ('extensionFiles','signatureFiles')}
            conn.execute('insert into reader_audit values(?,?,?,?,?,?,?,?,?,?,?,?,?,?)',(owner,category,family,tag,real_tag,int(bool(live)),local,scope,source,proof,state,dump(reference_detail),dump(stubs),dump(hits)))
            reader_states[local]+=1
            hint='运行时已注册' if live else '静态类型；当前未注册'
            if yes:
                v=yes[0];reference_note='原版返回数据的样本 '+str(v.get('file',''))+' · '+v['state']
            else:reference_note=''
            display('读取器',real_tag or tag or owner.rsplit('.',1)[-1],family,local,' · '.join(filter(None,[hint,state,scope,proof,reference_note,'入口直接返回/抛错线索 '+dump(stubs) if stubs else ''])),owner+' '+str(tag or ''),source or owner)
        assert set(reader_data)<=owners
        for owner,t,h in sigrows:
            conn.execute('insert into runtime_signature values(?,?,?,?,?)',(owner,t,h,int(not weak(h)),int((owner,h) in old)))
            state='弱签名，单独命中不触发' if weak(h) else '可触发候选检索'
            source='静态主签名已有记录' if (owner,h) in old else '来自原版运行时注册'
            display('封包签名',h,t,state,source+'；需要目录和载荷试读。',owner+' '+t,owner)
        groups_by_tag={}
        for tag,typ,graph in base.execute('select tag,type,graph_id from scheme_group'):
            assert graph in used;linked=[o for o, in base.execute('select owner from group_reader where tag=?',(tag,))];assert set(linked)<=owners
            groups_by_tag[tag]=linked;count=base.execute('select count(*) from scheme_case where tag=?',(tag,)).fetchone()[0]
            conn.execute('insert into scheme_group_audit values(?,?,?,?,?)',(tag,typ,graph,count,dump(linked)))
        for id,tag,field,title,details in base.execute('select id,tag,field,title,details from scheme_case order by id'):
            d=json.loads(details);linked=list(refs(d));assert all(ref in used for ref in linked)
            v=d.get('value',{}) if isinstance(d,dict) else {};cl=v.get('class','') if isinstance(v,dict) else '';registered=groups_by_tag[tag]
            orig='配置结构已核对，缺载荷验证';evidence={};native='缺少此配置的独立载荷证据';proof=''
            if field=='NoCryptTitles':
                orig='免加密标题映射';native='需凭本版载荷确认';proof='标题匹配仅触发试读'
            elif field=='VorbisHeaders':
                orig='音频头字典记录';proof='需要匹配的音轨及解码校验'
            if tag=='XP3' and field=='KnownSchemes':
                evidence=schemes[title];orig=evidence['state'];assert cl==evidence['class']
                if title in by_title:
                    n,family=by_title[title];native='蓝匣独立向量验证';proof=f'{family} 参数组 {n:03}，3 个独立原版密文；经扫描及导出逐字节一致'
                    if id==1847:native='本版实作和独立向量验证';proof+='；魔法使之夜，8 包 8,908 项目录校验全部通过'
                    if id==1953:proof+='；本机恋爱借用版明文控制通过；套本配置不能修复损坏内容'
            case_states[native]+=1
            conn.execute('insert into scheme_audit values(?,?,?,?,?,?,?,?,?,?,?)',(id,tag,field,title,cl,dump(linked),dump(registered),orig,dump(evidence),native,proof))
            display('配置条目',title,tag,native,' · '.join(filter(None,[field,orig,proof,evidence.get('reason','')])),f'{id} {cl} {tag}',f'原始 scheme_case #{id}')
        for pack in stock:conn.execute('insert into archive_evidence values(?,?,?)',(pack['package'],pack['entries'],dump(pack['results'])))
        for item in incident['failures']:
            conn.execute('insert into payload_failure values(?,?,?)',(item['package'],item['name'],dump(item)))
            if item.get('badOggPages'):issue=f"Ogg 有 {len(item['badOggPages'])} 页 CRC 不符"
            elif item.get('badPngChunks'):issue=f"PNG 有 {len(item['badPngChunks'])} 个块 CRC 不符"
            else:issue='zlib '+item['zlibError']
            display('作品载荷',item['name'],'恋爱，我就借走了','包内校验失败',issue+'；原版读取器对照未得到合格载荷。',item['package'],item['package']+' @ '+str(item['offset']))
        for item in incident['references']:
            conn.execute('insert into dependency_audit values(?,?,?,?)',(item['kind'],item['name'],item['state'],dump(item)))
            note=' · '.join(filter(None,[item.get('scope',''),'；'.join(item.get('matchedSources',[]))]))
            display('作品脚本引用',item['name'],'恋爱，我就借走了',item['state'],note or item['state'],item['kind'],'；'.join(item.get('examples',[])))
        for tag in sorted(groups_by_tag):
            group_size=base.execute('select count(*) from scheme_case where tag=?',(tag,)).fetchone()[0]
            display('配置组',tag,tag,'已核对组与读取器关联',f"{group_size} 条配置记录；关联 {len(groups_by_tag[tag])} 个读取器类型",tag,'；'.join(groups_by_tag[tag]))
        conn.executemany('insert into baseline_inventory values(?,?)',counts_base.items())
        limits=[]
        for report in sorted((QA/'逐目录试读').glob('*.json')):
            data=read(report);lim=[k for k in ('truncated','probeLimited','depthLimited') if data[k]]
            if lim:limits.append(report.stem)
            scanned=[dict(root=x['root'],engine=x['engineId'],packages=len(x['packages']),extractable=x['canExtract'],trials=Counter(t['result'] for t in x['readerTrials'])) for x in data['candidates']]
            conn.execute('insert into scan_audit values(?,?,?,?,?)',(report.stem,data['filesVisited'],data['headersChecked'],dump(scanned),dump(lim)))
        stale=[];referr=[]
        for rel,sha in base.execute('select path,sha256 from source_document'):
            path=PRODUCT.parents[1]/rel
            if not path.exists():stale.append(rel)
            elif digest(path)!=sha:referr.append(rel)
        for path in [QA/k for k in ('对照输入.json','GARbro运行时注册.json','GARbro原读取器对照.json','XP3原版配置逐项向量.json','首批原有读取器复验.json','原版样本试读.json','样本入口索引.json','原版首轮试读.json','SystemNNN四项对照.json','恋爱借用_逐项核验.json')]+[vec_project/'诊断/封包覆盖报告.json',PRODUCT/'artifacts/0.5.14_交付回归/测试报告.json',CAT/'引擎库.sqlite3']:
            conn.execute('insert into source_check values(?,?)',(str(path.relative_to(PRODUCT)),digest(path)))
        summary={'staticReaders':len(owners),'registered':len(reader_data),'notRegistered':sorted(owners-set(reader_data)),
             'nativeStates':reader_states,'originalReaderProbes':len(probes),'originalReaderNonempty':sum(any(x['state']!='拒绝样本' for x in p.get('checks',[])) for p in probes.values()),
             'sampleInventory':sample_index['counts'],'verifiedExportSamplesConsulted':sample_index['verifiedExportSamples'],'referenceWorkerIssues':sum(bool(p.get('workerIssue') or p.get('supplementalWorkerIssue')) for p in probes.values()),'sampleReadErrors':len(sample_index['readErrors']),'schemes':sum(case_states.values()),'caseStates':case_states,
             'originalXp3':Counter(v['state'] for v in schemes.values()),'verifiedProfileGroups':len(groups),'blueBoxVectors':sum(counts.values()),
             'signatureAdditions':len(extras),'signatureAdditionsEffective':sum(not weak(h) for _,h in extras),'runtimeArchiveSignatures':len(rt),'excludedWeakSignatures':sum(weak(h) for _,h in rt),'staticOnlySignatures':sorted(old-rt),
             'validatedGraphLinks':all_graph_refs,'groups':len(groups_by_tag),'sourceSnapshotsMissingOnDisk':stale,'sourceSnapshotsChangedOnDisk':referr,'scanLimitFolders':limits,'regressionTests':native_tests['passed'],'referenceStatesKoikari':incident['referenceStates'],'exportVerificationKoikari':incident['exportVerification']}
        addissue('静态类型和真实注册差异',f"{len(owners)-len(reader_data)} 个静态类型未出现在当前发布实例的四类注册集合；逐项见 reader_audit.registered。Musica.PakOpener 的运行时标签为 PAK。")
        addissue('同签名、同扩展名和误接受',f"旧主签名投影遗漏 {len(extras)} 组运行时关联，新增后仍需载荷校验。BellDa 读取器对普通 WAV 也返回采样；存档、运行库 CAB 和主体资源须区分。")
        addissue('往返失败的范围','原版加密入口有未实现、缺运行上下文及本向量未还原的情形；这些结果不足以断言原版解密功能失效。')
        addissue('资料快照和当前实现',f"磁盘缺少 {len(stale)} 份历史来源。{len(referr)} 个当前源码指纹与历史登记有差异："+'、'.join(referr)+'。旧快照单列，当前行为以本版测试为准。')
        addissue('实际样本覆盖',f"本次原版实际试读 {len(probes)} 个读取器，其中 {summary['originalReaderNonempty']} 个返回目录、像素或音轨等数据。其余已注册类型中，{len(reader_data)-len(probes)} 个未实际试读。")
        addissue('蓝匣的配置验证范围',f"{len(by_title)} 条 XP3 作品配置通过独立向量；451 条是免加密标题映射；其余 {case_states['缺少此配置的独立载荷证据']} 条缺少蓝匣独立载荷验证。")
        addissue('无样本或只返回空结果','扩展名相同不能确认读取器。原版返回首项或像素、蓝匣独立实现、整作覆盖三类证据分别登记。')
        addissue('恋爱，我就借走了',f"11 项损坏；脚本引用逐项分类 {dump(incident['referenceStates'])}。详细清单见 dependency_audit 与 payload_failure。")
        conn.executemany('insert into audit_summary values(?,?)',[(k,dump(v)) for k,v in summary.items()]);conn.commit()
        assert conn.execute('pragma integrity_check').fetchone()==('ok',)
        assert conn.execute('select count(*) from reader_audit').fetchone()[0]==counts_base['reader']
        assert conn.execute('select count(*) from scheme_audit').fetchone()[0]==counts_base['scheme_case']
        conn.close()
        page=(Path(__file__).parent/'catalog.html').read_text(encoding='utf8')
        page=page.replace('引擎与格式</h1>','读取器与配置核验</h1>').replace('href="核验索引.html">读取器与配置的逐项核验结果','href="引擎库.html">返回历史资料与原始格式索引').replace('「引擎库.sqlite3」','「核验账本.sqlite3」')
        overview=f"静态读取器 {len(owners):,} 项，原版实际注册 {len(reader_data):,} 项。配置 {sum(case_states.values()):,} 项。搜索格式、作品或类型名可查看原版试读、蓝匣证据及验证范围。"
        data=dump(dict(overview=overview,rows=rows)).replace('<','\\u003c').replace('>','\\u003e').replace('&','\\u0026')
        (tmp/'核验索引.html').write_text(page.replace('@@DATA@@',data),encoding='utf-8')
        signatures=[dict(owner=o,category='ArchiveFormat',tag=t,signatureHex=h) for o,t,h in sigrows]
        (tmp/'封包运行时签名.json').write_text(dump(dict(schemaVersion=1,formats=signatures)),encoding='utf-8')
        files=('核验索引.html','核验账本.sqlite3','封包运行时签名.json')
        manifest=dict(blueBoxVersion='0.5.14',reference=read(QA/'对照输入.json')['original'],baseDatabaseSha256=digest(CAT/'引擎库.sqlite3'),sha256={name:digest(tmp/name) for name in files})
        (tmp/'核验清单.json').write_text(json.dumps(manifest,ensure_ascii=False,indent=2),encoding='utf-8')
        for name in (*files,'核验清单.json'):os.replace(tmp/name,CAT/name)
    (summary_output or QA/'全库核验摘要.json').write_text(json.dumps(summary,ensure_ascii=False,indent=2),encoding='utf-8')
    print(dump({k:summary[k] for k in ('staticReaders','registered','schemes','blueBoxVectors','signatureAdditionsEffective','validatedGraphLinks','sourceSnapshotsMissingOnDisk','sourceSnapshotsChangedOnDisk')}))
    base.close()

if __name__=='__main__':
    import argparse
    parser=argparse.ArgumentParser()
    parser.add_argument('--out',type=Path,default=CAT)
    parser.add_argument('--summary',type=Path)
    args=parser.parse_args()
    CAT=args.out.resolve()
    build(args.summary)
