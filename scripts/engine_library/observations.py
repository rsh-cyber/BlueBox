"""Join local runs by recorded engine. Every outcome keeps its scope and source locator."""
from common import read_json, dump

# Namespaces describe upstream organization. These links only suggest related readers.
FAMILIES = [
 ('kinetic','Kinetic Novel','Kinetic Novel / PAK|Kinetic|kineticdata.pak',''),
 ('reallive','RealLive','RealLive / SEEN|RealLive / OVK|VisualArts RealLive|NWK|OVK','RealLive'),
 ('avg32','AVG32','AVG32|TPC32|PACL',''),
 ('kirikiri','吉里吉里','Kirikiri|KiriKiri2|KAG|XP3|吉里吉里','KiriKiri'),
 ('softpal','Softpal / AMUSE','Softpal|AMUSE','Softpal'),
 ('bruns','Bruns','Bruns|EENC|UM3','Bruns'),
 ('bgi','BGI / Ethornell','BGI|Ethornell|BURIKO','BGI'),
 ('systemnnn','System-NNN','System-NNN|System NNN',''),
 ('catsystem2','CatSystem2','CatSystem2|CatSystem','CatSystem'),
 ('yuris','YU-RIS','YU-RIS|YURIS|YPF','YuRis'),
 ('livemaker','LiveMaker','LiveMaker|VFF','LiveMaker'),
 ('valkyria','Valkyria','Valkyria|ODN','Valkyria'),
 ('nscripter','NScripter / ONScripter','NScripter|ONScripter','NScripter'),
 ('rgss','RPG Maker / RGSS','RPG Maker|RGSS','RPGMaker'),
 ('renpy',"Ren'Py","Ren'Py|Ren’Py|RenPy",'RenPy'),
 ('unity','Unity','Unity','Unity'),
 ('advdx','AdvDX','AdvDX|PKD','AdvDx'),
 ('unknown','未知引擎','未知引擎',''),
]


def family_of(label):
    lowered = label.casefold()
    for key,_,aliases,_ in FAMILIES:
        if any(word.casefold() in lowered for word in aliases.split('|')):
            return key
    return 'unknown'


def keep(data, keys):
    return {k:data[k] for k in keys.split() if k in data}


def import_families(lib, product):
    db = lib.db
    for key,label,aliases,ns in FAMILIES:
        db.execute('INSERT INTO family VALUES(?,?,?)',(key,label,aliases))
        if ns:
            db.execute("INSERT INTO family_reader SELECT ?,owner,'上游命名空间' FROM reader WHERE family=? OR family LIKE ?",
                       (key,'GameRes.Formats.'+ns,'GameRes.Formats.'+ns+'.%'))
    for fam,namespace,tags in [('avg32','RealLive',['PDT','SEEN','KOE']),('kinetic','RealLive',['G00','G00/v2','PDT','OVK','NWA']),('bruns','','UM3'.split())]:
        for tag in tags:
            owner, = db.execute('SELECT owner FROM reader WHERE tag=? AND family=?',(tag,'GameRes.Formats'+('.'+namespace if namespace else ''))).fetchone()
            db.execute('INSERT INTO family_reader VALUES(?,?,?)',(fam,owner,'相关资源格式'))
    native = [
      ('kinetic','Kinetic v10 主包','基础目录、压缩条目、已验证的图像、音频和场景。覆盖范围见 planetarian 验收。','KineticArchive.cs'),
      ('reallive','NWK 语音库','按包和槽号导出 NWA 音轨。解出的音频与逐句绑定分别验收。','IndexedAudioAndPack.cs'),
      ('reallive','RealLive SEEN 场景','脚本入口、静态跳转及明确的语音指令。','RealLiveScenario.cs'),
      ('kinetic','汉化台词与语音号','按本机汉化场景中的命令核对语音库和槽号。','KineticOverlayVoices.cs'),
      ('avg32','AVG32 分类与剧情','结合脚本图像调用、图鉴和素材信息判断用途。','AvgImageRoles.cs'),
      ('kirikiri','KAG 文案','保留脚本来源和语音引用，按资源实际可用性标记。','KagScript.cs'),
      ('kirikiri','PSB/SCN','已验证的明文 v2/v3 场景树及静态台词、发言人和语音引用。','PsbScenario.cs'),
      ('systemnnn','System-NNN 资源','封包与场景分别核对，实机覆盖范围见《狂之血》报告。','SystemNnn.cs'),
      ('bruns','Bruns 文案与配音候选','保留直接引用和推定关联的区别。','BrunsVoiceCandidates.cs'),
      ('softpal','PGD 差分','使用可验证基底恢复受支持的 PGD3 差分。','PgdDecoder.cs')]
    for fam,name,scope,file in native:
        source = lib.source(product/'src/BlueBox.Core'/file,'蓝匣独立实现入口',embed=False)
        db.execute('INSERT INTO capability VALUES(?,?,?,?)',(fam,name,scope,source))


def import_workspace(lib, product):
    w = lib.workspace
    out = w/'06_测试软件输出'
    analysis = w/'02_分析记录'
    art = product/'artifacts'
    obs = lib.observation
    old = w/'00_说明/解包汇总.json'
    for i,item in enumerate(read_json(old)['games']):
        obs(family_of(item['engine']),item['title'],'参考工具实测',item['notes'],item,old,'games/'+str(i))
    f = analysis/'ODN辅助分析/结论.json'
    for key in ('data05','data07'):
        item = read_json(f)[key]
        obs('valkyria','女体狂乱','候选' if key=='data05' else '结构核验',key+'.odn · '+item['classification'],item,f,key)
    f = analysis/'05_ディメンション凸ラバース/最终汇总.json'
    obs('softpal','PC_ディメンション凸ラバース','参考分析','封包、媒体和静态文本核验',read_json(f),f)
    f = analysis/'清理前_13个项目解包经验_20261118.json'
    snapshot = read_json(f)
    for i,run in enumerate(snapshot['runs']):
        import_run(lib,run,f,'runs/'+str(i))
    for text in snapshot['findings']:
        obs('unknown','跨作品整理经验','历史分析',text,{},f,'findings')
    for project in sorted(out.glob('*/诊断/整作清理记录/bluebox.project.json.gz')):
        import_run(lib,read_json(project),project,'')
    for f in sorted((art/'0.5.2_引擎验证').glob('*旧版扫描.json')):
        for i,g in enumerate(read_json(f)['candidates']):
            obs(family_of(g['engine']),g['title'],'历史扫描',g['engine']+' · '+g['confidence'],
                keep(g,'engine engineId confidence evidence readerTrials warnings capability'),f,'candidates/'+str(i))
    f = art/'真实样本集成验证.json'
    for i,(fam,title) in enumerate([('softpal','PC_ディメンション凸ラバース'),('bruns','解体挿入新書')]):
        item=read_json(f)['results'][i]
        obs(fam,title,'蓝匣对照验收',item['name'],item,f,'results/'+str(i))
    focused = [
      ('bruns','解体挿入新書','文案片段与脚本偏移','0.3.0_Bruns文案审计/文案审计结果.json'),
      ('kirikiri','染成红色的真爱百合','PSB/SCN 台词与引用','0.5.1_PSB只读核验/验证.json'),
      ('kirikiri','染成红色的真爱百合','立绘载荷成功与保留原件','0.5.1_PSB只读核验/立绘载荷复核.json'),
      ('catsystem2','妹調教日記 · nanacan','HG-3 像素回读及损坏帧','0.5.3_HG3实测.json')]
    for fam,title,scope,rel in focused:
        f=art/rel
        obs(fam,title,'专项核验',scope,read_json(f),f)
    folder=art/'0.5.4_五样本核验'
    for file,title_key,kind in [('发行版端到端核验.json','game','抽取样本端到端'),('正式解码器全包复核.json','title','逐包载荷核验'),('全量场景结构核验.json','title','静态剧情结构核验')]:
        f=folder/file
        for i,row in enumerate(read_json(f)):
            obs('kirikiri',row[title_key],kind,file.removesuffix('.json'),row,f,str(i))
    for f in sorted(folder.glob('*.json')):
        data=read_json(f)
        if isinstance(data,dict) and 'PackageCoverage' in data:
            obs('kirikiri',f.stem,'扫描与试读',data['Capability'],data,f)
    for f in sorted((out/'RealLive双作整作验收').glob('*.验收.json')):
        item=read_json(f)
        obs('reallive',f.name.split('.验收')[0],'整作验收','G00、图鉴、场景顺序和逐句配音',item,f)
    for f in sorted(out.glob('蓝匣0.5.5*/整作核验报告/*.json')):
        if '回归' not in f.name:
            obs('bgi','美好的每一天 全语音HD版','专项核验',f.stem,read_json(f),f)
    for rel,kind in [('实机验收.json','逐轨 PCM 核验'),('Kinetic主包与逐句语音验收.json','剧情与语音核验'),('Kinetic图像核验/主包全项与汉化语音验收.json','主包及汉化覆盖验收')]:
        f=out/'planetarian_NWK验收'/rel
        obs('reallive' if rel=='实机验收.json' else 'kinetic','planetarian',kind,f.stem,read_json(f),f)
    f=out/'planetarian_NWK验收/Kinetic图像核验/主包全项与汉化语音验收.json'
    v=read_json(f)['localizedVoice']
    obs('kinetic','planetarian','待验证',f"汉化脚本已绑定 {v['existingConfirmedTracks']} 条不同音轨，余下 {v['pendingBank1']+v['pendingBank2']} 条缺逐句依据",v,f,'localizedVoice')
    f=out/'首批读取器与学生对照/独立对照结果.json'
    for i,row in enumerate(read_json(f)['primary']):
        fam={'Little Busters! EX':'reallive','双子洛丽塔后宫':'kirikiri','素晴日.zip':'bgi'}[row['game']]
        obs(fam,row['game'],'留出对照','首批读取器 · 固定输入子集',row,f,'primary/'+str(i))
    exp=out/'首批读取器与学生对照'
    f=exp/'留出协议.json'
    protocol=read_json(f)
    for field,label in [('games','本轮留出'),('localTrainingExcluded','因既往训练或记录排除')]:
        for title in protocol[field]:
            lib.db.execute('INSERT INTO experiment VALUES(?,?,?,?)',('首批读取器',title,label,lib.source(f,'留出协议')))
    f=exp/'开发标注.json'
    obs('reallive','CLANNAD FULL VOICE','开发样本','一份真实 OVK 对照，其余按报告标为构造用例',read_json(f),f)
    f=out/'第五轮RealLive对照/planetarian/实盘对照.json'
    obs('kinetic','planetarian','留出对照','第五轮 · 当时版本的实盘对照',read_json(f),f)
    f=out/'第五轮RealLive对照/planetarian/留出身份核对.json'
    lib.db.execute('INSERT INTO experiment VALUES(?,?,?,?)',('第五轮 RealLive','planetarian','本轮留出',lib.source(f,'身份与历史指纹核对')))


def import_run(lib, run, path, locator):
    metrics=keep(run,'title engine status appVersion projectId sourceRoot assetCount dialogueCount voiceLinks indexedVoiceLinks voiceCandidateCount textStatus textSupport voiceSupport completionStages compositionStatus pgdConverted pgdFailed notes')
    lib.observation(family_of(run['engine']),run['title'],'蓝匣历史运行',
        str(run.get('appVersion',''))+' · '+run['status'],metrics,path,locator)
