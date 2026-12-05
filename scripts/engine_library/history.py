from common import dump, read_json
from observations import family_of


def import_history(lib, product):
    w=lib.workspace
    art=product/'artifacts'
    out=w/'06_测试软件输出'
    f=art/'0.4.0_实测/配音交叉验证.json'
    r=read_json(f)
    lib.observation('bruns','解体挿入新書','候选',f"{r['candidates']} 条推定配音；时长相关性仅作总体交叉检查",r,f)
    f=art/'0.4.0_实测/模块验证.json'
    results=read_json(f)
    for prefix,fam,title in [('cat','catsystem2','妹調教日記 · nanacan'),('avg','avg32','KANON全年龄对象版')]:
        lib.observation(fam,title,'独立模块核验','原始载荷、图像及场景',
            {k:v for k,v in results.items() if k.startswith(prefix)},f,prefix)
    f=art/'0.3.0_发行识别验证/验证摘要.json'
    for n,x in enumerate(read_json(f)):
        title={'CatSystem2':'妹調教日記 · nanacan','AVG32':'KANON全年龄对象版','LiveMaker':'異穴陵辱3 CorruptGarden'}.get(x['sample'],x['sample'])
        lib.observation(family_of(x['engine']),title,'历史扫描','入口 '+x['mainExe'],x,f,str(n))
    f=out/'首批读取器与学生对照/开发标注.json'
    for name,reader in read_json(f)['files'].items():
        if name=='reference.ovk':
            continue
        # Negative and positive controls remain separate from games and retention splits.
        lib.observation({'advdx':'advdx','bgi1':'bgi','bgi20':'bgi','xp3':'kirikiri','ovk':'reallive'}.get(reader,'unknown'),
            name,'构造对照','测试输入标注 · '+reader,{'readerLabel':reader},f,'files/'+name)
    f=w/'07_本地模型/蓝匣策略蒸馏_第一轮/inventory.json'
    for item in read_json(f):
        lib.db.execute('INSERT INTO experiment VALUES(?,?,?,?)',('第一轮',item['game'],item['split'],lib.source(f,'原始训练划分')))
    f=w/'07_本地模型/蓝匣策略蒸馏_第三轮/陌生游戏对照报告.json'
    for title,summary in read_json(f)['byGame'].items():
        lib.db.execute('INSERT INTO experiment VALUES(?,?,?,?)',('第三轮',title,'陌生游戏策略评测',lib.source(f,'策略评价')))
    # Preserve the dated handoff evidence. Model answers carry no extractor capability.
    for rel in ['待训教材_RealLive双作/批次说明.json','待训教材_RealLive双作/策略与证据.jsonl',
                '蓝匣策略蒸馏_第五轮/读取器适用范围.json','蓝匣策略蒸馏_第三轮/原文件核验证据.json',
                '蓝匣策略蒸馏_第四轮/冻结参数.json','蓝匣策略蒸馏_第五轮/冻结记录.json']:
        lib.source(w/'07_本地模型'/rel,'历史教材或评测来源')
    for rel in ['第五轮RealLive对照/留出筛查.json','第五轮RealLive对照/预注册.json',
                '素晴日HD_第三轮学生实测_20261118_165711/独立核验结果.json']:
        lib.source(out/rel,'历史筛查、预注册或独立核验')

    f=product/'scripts/engine_library/observed_ui.json'
    note=read_json(f)
    lib.observation('kirikiri',note['title'],'用户实跑截图',note['status'],note,f)
    f=w/'07_本地模型/蓝匣策略蒸馏_第三轮/原文件核验证据.json'
    mapping={'k':'avg32','lb':'reallive','s':'systemnnn','tw':'kirikiri','dead':'kirikiri'}
    for key,item in read_json(f).items():
        lib.observation(mapping[key.split('-')[0]],item['game'],'原文件抽核',key,item,f,key)
    f=art/'0.4.2_发布回归/脚本与语音独立核对.json'
    titles=['KANON全年龄对象版','Air','解体挿入新書','妹調教日記 · nanacan']
    for i,(title,item) in enumerate(zip(titles,read_json(f),strict=True)):
        lib.observation(family_of(item['engine']),title,'脚本与语音核验','直接引用与编号候选分列',item,f,str(i))
    rules=product/'scripts/engine_library/rules.json'
    lib.source(rules,'试读与核验规则')
    for item in read_json(rules):
        source=lib.source(w/item['source'],'核验依据')
        lib.db.execute('INSERT INTO diagnostic_rule VALUES(?,?,?,?)',(item['title'],item['signal'],item['check'],source))

    refs=product/'scripts/engine_library/work_aliases.json'
    lib.source(refs,'本地作品检索别名；保留原版本及证据级别')
    for work,aliases in read_json(refs).items():
        for alias in [work,*aliases]:
            lib.db.execute('INSERT INTO work_alias VALUES(?,?)',(alias,work))
    f=out/'第五轮RealLive对照/留出筛查.json'
    for folder in read_json(f)['folders']:
        lib.db.execute('INSERT INTO screened_folder VALUES(?,?,?,?)',(folder['title'],'第五轮 · 仅筛查 RealLive 家族与留出资格',
                dump(folder),lib.source(f,'历史目录筛查')))
