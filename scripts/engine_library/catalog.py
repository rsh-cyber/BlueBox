import collections
import json


def build_index(lib):
    db=lib.db
    def add(kind,title,group,state,summary,keywords,source):
        db.execute('INSERT INTO catalog_entry(kind,title,family,state,summary,keywords,source) VALUES(?,?,?,?,?,?,?)',
                   (kind,title,group,state,summary,keywords,source))
    labels={key:(label,aliases) for key,label,aliases in db.execute('SELECT * FROM family')}
    for key,(label,aliases) in labels.items():
        counts=[db.execute('SELECT COUNT(*) FROM '+table+' WHERE family_id=?',(key,)).fetchone()[0]
                for table in ['family_reader','observation','capability']]
        add('引擎',label,label,'蓝匣档案',f'相关 GARbro 读取器 {counts[0]} 项 · 本地记录 {counts[1]} 条 · 单列能力 {counts[2]} 项',
            aliases,'EngineProfiles.cs / 本库 family_reader、observation、capability')
    for fam,count in db.execute('SELECT family, COUNT(*) FROM reader GROUP BY family'):
        add('资料分组',fam.rsplit('.',1)[-1],fam,'GARbro 命名空间',f'{count} 个格式处理类',fam,'逐格式移植矩阵')
    for owner,fam,tag,cat,sig,status,scope in db.execute('SELECT owner,family,tag,category,signature_hex,status,scope FROM reader ORDER BY owner'):
        hints=collections.defaultdict(list)
        for kind,value in db.execute('SELECT DISTINCT kind,value FROM reader_hint WHERE owner=? ORDER BY kind,value',(owner,)):
            hints[kind].append(value)
        families=[labels[k] for k, in db.execute('SELECT family_id FROM family_reader WHERE owner=?',(owner,))]
        magic=hints['signature']
        ascii_hints=[''.join(chr(b) if 32<=b<127 else '.' for b in bytes.fromhex(v)) for v in magic]
        summary=scope or '该处理类尚待蓝匣独立验证。'
        if sig:
            n=db.execute('SELECT COUNT(*) FROM reader WHERE signature_hex=?',(sig,)).fetchone()[0]
            summary+=f' 主签名 {sig}'+(f'（{n} 个处理类共用）。' if n>1 else '。')
        if hints['extension']:
            summary+=' 扩展名线索 '+', '.join(hints['extension'])+'。'
        add('读取器',tag or owner.split('.')[-1],', '.join([t[0] for t in families]) or fam,
            '部分独立实现' if status=='partial' else '待验证',summary,
            ' '.join([owner,cat,fam,*magic,*ascii_hints,*('.'+ext for ext in hints['extension']),*(t[1] for t in families)]),owner)
    for key,name,scope,source in db.execute('SELECT * FROM capability'):
        add('蓝匣能力',name,labels[key][0],'有独立实现',scope,labels[key][1],source)
    for tag,typ,ref in db.execute('SELECT tag,type,graph_id FROM scheme_group ORDER BY tag'):
        n=db.execute('SELECT COUNT(*) FROM scheme_case WHERE tag=?',(tag,)).fetchone()[0]
        handlers=[v for v, in db.execute('SELECT owner FROM group_reader WHERE tag=?',(tag,))]
        add('配置组',tag,typ,'参考配置',f'已索引 {n} 条具名或编号项。根对象 #{ref}。',' '.join(handlers),'GameData/Formats.dat#'+str(ref))
    for i,tag,field,title,details in db.execute('SELECT id,tag,field,title,details FROM scheme_case ORDER BY id'):
        add('配置条目',title,tag,'参考配置',field+' · '+details,tag+' '+field,f'scheme_case #{i}')
    for exe,title in db.execute('SELECT * FROM exe_alias ORDER BY executable'):
        tags=[t for t, in db.execute('SELECT DISTINCT tag FROM scheme_case WHERE title=? COLLATE NOCASE',(title,))]
        add('程序别名',exe,', '.join(tags),'名称线索',title,
            title+' '+' '.join(tags),'GameData/Formats.dat · 程序名映射')
    for owner,ext,target,_ in db.execute('SELECT * FROM reference_alias ORDER BY owner'):
        dest=[s for s, in db.execute('SELECT owner FROM alias_reader WHERE alias=?',(owner,))]
        add('扩展名别名','.'+ext.lower(),target,'参考规则','候选目标 '+(', '.join(dest) or '待核对'),ext+' '+target,owner)
    aliases={}
    for work,names in db.execute("SELECT work,group_concat(alias,' | ') FROM work_alias GROUP BY work"):
        for alias, in db.execute('SELECT alias FROM work_alias WHERE work=?',(work,)):
            aliases[alias]=names
    for i,key,title,kind,scope,details,source,locator in db.execute('SELECT * FROM observation ORDER BY id'):
        fields=json.loads(details)
        if isinstance(fields,dict):
            fields={k:v for k,v in fields.items() if k not in ('sourceRoot','notes','packageCoverage','sourceFingerprints')}
        # The full item and report are retained in SQLite. Keep the offline summary compact.
        preview=json.dumps(fields,ensure_ascii=False,indent=1)
        if len(preview)>5000:
            preview=preview[:5000]+'…（完整字段见 observation #'+str(i)+'）'
        add('构造样本' if kind=='构造对照' else '作品记录',title,labels[key][0],kind,
            scope+('\n'+preview if fields else ''),labels[key][1]+' '+aliases.get(title,''),source+('#'+locator if locator else ''))
    for rnd,title,role,source in db.execute('SELECT * FROM experiment ORDER BY round,title'):
        add('评测划分',title,rnd,role,'身份限定于列出的批次。',rnd+' '+role,source)
    for table in ('distribution_file','list_line','nc_lookup','nc_name','graph_node','method_definition'):
        n=db.execute('SELECT COUNT(*) FROM '+table).fetchone()[0]
        add('底层索引',table,'SQLite','可查询',f'{n:,} 条记录。详见同目录引擎库.sqlite3。',table,'引擎库.sqlite3')

    for title,signal,check,source in db.execute('SELECT * FROM diagnostic_rule ORDER BY title'):
        add('试读判断',title,'蓝匣','核验方法',signal+' '+check,title,source)

    for title,scope,record,source in db.execute('SELECT * FROM screened_folder ORDER BY title'):
        fields=json.loads(record)
        summary={k:fields[k] for k in ['actualRealLive','kineticVariant','knownTraining','holdoutCandidate','markers'] if k in fields}
        add('目录筛查',title,'RealLive', '历史筛查',scope+'\n'+json.dumps(summary,ensure_ascii=False),aliases.get(title,''),source)
