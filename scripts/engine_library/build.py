"""Rebuild BlueBox's engine catalog from the local distribution and recorded audits."""
import argparse
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile

from binary_info import import_aux
from catalog import build_index
from common import Library, digest, dump, read_json, require
from history import import_history
from observations import import_families, import_workspace
from reference import import_distribution, import_readers, import_dictionaries


HERE=Path(__file__).resolve().parent
PRODUCT=HERE.parents[1]
WORKSPACE=PRODUCT.parents[1]
ANALYSIS=WORKSPACE/'02_分析记录/GARbro全量移植基线_20261118'
STATIC=PRODUCT/'artifacts/引擎库_资料复核'
NATIVE=PRODUCT/'docs/旧工具格式接入清单.json'


def refresh(source):
    STATIC.mkdir(parents=True,exist_ok=True)
    tools=ANALYSIS/'复核工具'
    subprocess.run([WORKSPACE/'04_工具/dotnet-10/dotnet.exe',tools/'bin/Release/net10.0/Graph.dll',source,STATIC],check=True)
    subprocess.run([sys.executable,tools/'records.py',source,STATIC],check=True)
    subprocess.run([sys.executable,tools/'analyze.py',source,STATIC,NATIVE,WORKSPACE/'04_工具/GARbro'],check=True)


def validate(db, qc):
    require(db.execute('PRAGMA integrity_check').fetchone()==('ok',),'SQLite integrity_check')
    require(not list(db.execute('PRAGMA foreign_key_check')),'SQLite foreign_key_check')
    def count(table):
        return db.execute('SELECT COUNT(*) FROM '+table).fetchone()[0]
    expected={'distribution_file':qc['originalFiles'],'assembly':qc['binaryFiles'],'type_definition':qc['tracedTypes'],
              'method_definition':qc['tracedMethods'],'reader':sum(qc['handlerCounts'].values()),
              'scheme_group':qc['groupTags'],'exe_alias':qc['gameAliases'],'config_type':qc['configMemberTypeNames'],
              'reference_alias':qc['formatAliasRules'],'nc_lookup':qc['nonColorEntries'],'nc_name':qc['nonColorNames'],
              'shared_primary_signature':qc['sharedMainSignatures'], 'auxiliary_binary':6}
    for table,target in expected.items():
        require(count(table)==target,f'{table}: {count(table)} != {target}')
    require(dict(db.execute('SELECT status,COUNT(*) FROM reader GROUP BY status'))==qc['support'],'蓝匣支持状态不一致')
    for tag,n in qc['sharedSignatureExamples']:
        require(db.execute('SELECT readers FROM shared_primary_signature WHERE signature_hex=?',(tag,)).fetchone()==(n,),tag)
    require(db.execute("SELECT COUNT(*) FROM scheme_case WHERE tag='XP3' AND field='NoCryptTitles'").fetchone()==(451,), 'XP3 集合遗漏')
    require(db.execute("SELECT COUNT(*) FROM observation WHERE kind='待验证' AND title='planetarian' AND json_extract(detail,'$.pendingBank2')=102").fetchone()==(1,), '待验证实测遗漏')
    require(db.execute("SELECT COUNT(*) FROM experiment WHERE title='planetarian' AND round='第五轮 RealLive'").fetchone()==(1,), '留出身份遗漏')
    expected_areas=['引擎','读取器','配置组','配置条目','程序别名','作品记录','蓝匣能力','评测划分','底层索引','构造样本','目录筛查','试读判断','资料分组','扩展名别名']
    require(set(x[0] for x in db.execute('SELECT DISTINCT kind FROM catalog_entry'))==set(expected_areas),'展示范围遗漏')
    return {table:count(table) for table in [*expected,'xml_member','list_line','graph_schema','graph_node','scheme_case','reader_hint',
        'family','family_reader','capability','observation','experiment','source_document','screened_folder','work_alias','diagnostic_rule','catalog_entry']}


def build(source,out):
    qc=read_json(STATIC/'交叉校验结果.json')
    require(digest(NATIVE)==read_json(STATIC/'发布包文件清单.json')['catalogSHA256'].lower(),
            '当前蓝匣兼容清单已变更，请先用 --refresh-static 重新生成静态索引')
    out.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory(dir=out,prefix='.build-') as temp:
        tmp=Path(temp)
        db=sqlite3.connect(tmp/'引擎库.sqlite3')
        try:
            db.executescript((HERE/'schema.sql').read_text('utf8'))
            db.execute('PRAGMA user_version=1')
            lib=Library(db,WORKSPACE)
            for f in sorted(STATIC.glob('*.json*')):
                lib.source(f,'本机 GARbro 静态解析')
            lib.source(NATIVE,'蓝匣当前格式接入清单')
            import_distribution(lib,source,STATIC)
            import_aux(lib,source)
            import_readers(lib,STATIC,NATIVE)
            import_dictionaries(lib,source,STATIC)
            import_families(lib,PRODUCT)
            import_workspace(lib,PRODUCT)
            import_history(lib,PRODUCT)
            build_index(lib)
            db.commit()
            counts=validate(db,qc)
            stats=dict(db.execute('SELECT status,COUNT(*) FROM reader GROUP BY status'))
            archive_hints=[dict(owner=owner, category='ArchiveFormat', tag=tag, signatureHex=sig)
                           for owner,tag,sig in db.execute("SELECT owner,tag,signature_hex FROM reader WHERE category='ArchiveFormat' AND signature_hex IS NOT NULL AND tag IS NOT NULL ORDER BY owner")]
            require(len(archive_hints) == sum(x['category']=='ArchiveFormat' and bool(x.get('signatureHex')) and bool(x.get('tag')) for x in read_json(NATIVE)['formats']), '封包签名索引不一致')
            (tmp/'封包主签名.json').write_text(dump({'schemaVersion':1,'formats':archive_hints}),'utf8')
            rows=list(db.execute('SELECT kind,title,family,state,summary,keywords,source FROM catalog_entry ORDER BY id'))
        finally:
            db.close()
        overview=(f"本机 GARbro 的 {counts['reader']:,} 个读取器中，蓝匣已有 {stats['partial']} 项部分独立实现，"
                  f"{stats['unverified']:,} 项待验证。配置和文件头可用来选择试读候选。")
        data=dump({'overview':overview,'rows':rows}).replace('<','\\u003c').replace('>','\\u003e').replace('&','\\u0026')
        page=(HERE/'catalog.html').read_text('utf8').replace('@@DATA@@',data)
        (tmp/'引擎库.html').write_text(page,'utf8')
        report={'schema':1,'distribution':{'files':qc['originalFiles'],'bytes':qc['originalBytes']},
                'counts':counts,'support':stats,'categories':qc['handlerCounts'],'scope':'本机发布版本的静态资料、独立实现范围与分版本实测',
                'integrity':'ok','foreignKeyViolations':0,'sha256':{name:digest(tmp/name) for name in ('引擎库.sqlite3','引擎库.html','封包主签名.json')}}
        (tmp/'建库核验.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),'utf8')
        for name in ('引擎库.sqlite3','引擎库.html','封包主签名.json','建库核验.json'):
            os.replace(tmp/name,out/name)
    print(json.dumps(report,ensure_ascii=False,indent=2))


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--source',type=Path,default=Path(read_json(ANALYSIS/'发布包文件清单.json')['source']))
    parser.add_argument('--out',type=Path,default=PRODUCT/'docs/引擎库')
    parser.add_argument('--refresh-static',action='store_true',help='从原包重新解析程序集、序列化对象与格式矩阵')
    args=parser.parse_args()
    if args.refresh_static:
        refresh(args.source)
    build(args.source,args.out)
