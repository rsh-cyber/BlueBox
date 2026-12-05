"""Build a versioned searchable engine catalog after payload verification."""
import argparse
from collections import defaultdict
import hashlib
import json
from pathlib import Path
import re
import shutil
import sqlite3

PARTIAL = '部分实现，有范围内证据'
DETAILS = {
    'ARD': ('AdvRunArchives.cs', 'ADVRUN ARD0 目录、同目录 Game.Inf 密钥、SNF XOR+zlib 载荷与普通条目原样输出。'),
    'PIZ': ('LegacyPictures.cs', 'ADVRUN PIZ 前缀长度校验、zlib BMP 还原与图像整理。'),
    'TLG': ('LegacyPictures.cs / TlgImage.cs', 'KiriKiri TLG5 raw RGB 与 TLG0.0 sds 包装中的 TLG5 解码转 PNG，TLG6 保留原件。'),
    'TGA': ('TargaImage.cs', '8 位灰度及 24/32 位真彩色，原始像素及 RLE。已核对散装和封包内 PNG 的像素。调色板、横向翻转等变体待核。'),
    'AIFF': ('AiffAudio.cs', 'AIFF 无压缩 16/24/32 位 PCM。散装及封包内转 WAV，经原版逐采样核对。AIFC 待核。'),
    'ODN': ('ValkyriaArchive.cs、ValkyriaImage.cs', '9 个目录包的条目级输出，415 张图像的像素，脚本载荷与音频。剧情语义及逐句配音待核。'),
    'MPEG/BROCCOLI': ('MpegProgramStream.cs', '5 个改扩展名的 MPEG 程序流，导出原流并生成 MP4。有结束码的实测布局。'),
    'HZC/MULTI': ('HzcImage.cs', '多帧 NVSG 的目录、解压帧及 PNG。构造 BGRA 双帧与《樱花，萌放》实物 11 帧。'),
    'YKC': ('IndexedCatalogArchive.cs', 'YKC001、YKC002 的目录、载荷和 YKS001 脚本变换。'),
    'PFS': ('IndexedCatalogArchive.cs', 'pf2、pf6、pf8 目录，pf8 按索引摘要解码。'),
    'MPK': ('IndexedCatalogArchive.cs', '掩码目录和 MSC 脚本载荷。'),
    'AFS': ('IndexedCatalogArchive.cs', '带名称表的 AFS 目录及原始载荷。'),
    'ZIP': ('CatalogArchives.cs', 'ZIP 的存储和 Deflate 条目、名称与 CRC。加密内容待核。'),
    'WBP': ('OtherCatalogIndexes.cs', 'WBUG 版本 2、3。版本 4 待核。'),
    'GLNK/MIRIS': ('OtherCatalogIndexes.cs', '目录版本 100、110。')
}
for name in ('GSP','PFD','BMX','PAC/CLIO','PAK/ALPHA','PAK/REDZONE'):
    DETAILS[name]=('FixedDirectoryFormats.cs','无专用签名，按扩展名选择候选，已验证紧密连续的载荷及完整目录。其他填充布局待核。')
for name in ('CAB/PackDat3','MPK/MAGES'):
    DETAILS[name]=('FixedDirectoryFormats.cs','已验证未压缩条目及目录。压缩尺寸与原长不同的变体待核。')
for name in ('GPK2','PAC/SHA','PAK/ACE','PAK/HERB','PACK/Irrlicht','000/DESIRE'):
    DETAILS[name]=('PlainCatalogIndexes.cs','按格式布局核验条目名称、偏移、长度及导出内容。')
DETAILS['DAT/GScripter']=('CompanionArchives.cs','数据文件与同名 .info 伴随索引联合读取，逐项检查边界和载荷。')
DETAILS['SNN']=('CompanionArchives.cs','同目录 .snn 数据与 .inx 索引联合读取，核对索引记录数及载荷。')
VARIABLE = set('ALK MJA MGX DAT/FPK MRG/mrg0 DAT/CHERRY BSC VBD/SOUND'.split())


def read(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def dump(path, obj):
    path.write_text(json.dumps(obj, ensure_ascii=False, indent=2), encoding='utf-8')


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def html(path, summaries, overview):
    text = path.read_text(encoding='utf-8')
    match = re.search(r'(<script id="data" type="application/json">)(.*?)(</script>)', text, re.S)
    data = json.loads(match[2])
    data['overview'] = overview
    seen = set()
    for row in data['rows']:
        if row[0] != '读取器':
            continue
        # The older audit index put an implementation path in the source column.
        owner = row[6] if '|' in row[6] else row[5].partition(' ')[0]
        if owner in summaries:
            row[3], row[4] = summaries[owner]
            row[6] = owner
            seen.add(owner)
    assert seen == set(summaries)
    body = json.dumps(data, ensure_ascii=False, separators=(',', ':')).replace('<', r'\u003c')
    path.write_text(text[:match.start(2)] + body + text[match.end(2):], encoding='utf-8')


def build(source, target, report, version, old_compat, declarations=None):
    assert source.resolve() != target.resolve()
    samples = defaultdict(list)
    for row in read(report):
        samples[row['owner']].append(row)
    prior = source / '读取器验收明细.json'
    previous_cases = read(prior) if prior.is_file() else []
    target.mkdir(parents=True, exist_ok=True)
    for file in source.iterdir():
        if file.is_file():
            shutil.copyfile(file, target / file.name)
    base_file, audit_file = target/'引擎库.sqlite3', target/'核验账本.sqlite3'
    audit = sqlite3.connect(audit_file)
    base = sqlite3.connect(base_file)
    audit_html, base_html, partial = {}, {}, {}
    try:
        for owner, cases in samples.items():
            old = audit.execute('select live_tag, registered, observed_samples, static_tag from reader_audit where owner=?', (owner,)).fetchone()
            tag = cases[0]['tag']
            assert old and (old[0] if old[1] else old[3]) == tag, (owner, old)
            reference_modes = {case.get('referenceMode') for case in cases}
            if not old[1]:
                assert reference_modes in ({'source-layout'}, {'original-reflection'}), (owner, reference_modes)
            impl, desc = DETAILS.get(tag, ('OtherCatalogIndexes.cs' if tag in VARIABLE else 'FixedDirectoryFormats.cs',
                                            '所列目录布局、文件名、偏移、长度与原始条目载荷。'))
            impl=cases[0].get('implementation',impl)
            desc=cases[0].get('scope',desc)
            coverage = cases
            if any(case.get('scopeExpansion') for case in cases):
                existing = {(c['source'], c['sample'], c.get('variant', '')): c
                            for c in previous_cases if c['owner'] == owner}
                existing.update({(c['source'], c['sample'], c.get('variant', '')): c for c in cases})
                coverage = existing.values()
            real = sum(case['sample'] != '构造文件' for case in coverage)
            generated = len(coverage) - real
            note = f'{tag}。{desc} 验收了 {real} 个实物和 {generated} 个构造文件，共 {sum(c["entries"] for c in coverage)} 个条目。'
            added = [dict(file=c['source'], sample=c['sample'], basis='按类型调用原版对照，再由蓝匣从文件夹自动选择读取器',
                          state='逐项导出通过', reason=f'{c["entries"]} 项逐条核对') for c in cases]
            for item,case in zip(added,cases):
                if 'reference' in case:item['basis']=case['reference']+'。蓝匣文件夹自动检索、提取及整理复核'
            obs = json.loads(old[2])
            seen = {(row['file'], row['sample']) for row in obs}
            obs.extend(item for item in added if (item['file'], item['sample']) not in seen)
            evidence = f'{version} 读取器验收明细.json。按目录、名称、导出内容核验。'
            ref = '原版实物逐项对照通过' if real else '原版构造文件逐项对照通过'
            if real and generated:
                ref = '原版实物及构造文件逐项对照通过'
            if not old[1]:
                ref = ('原版未公开注册，直接调用原实现对照通过' if reference_modes == {'original-reflection'}
                       else '原版未公开注册，按静态布局独立复核通过')
            elif reference_modes == {'original-payload'}:
                ref = '原版条目载荷及独立目录布局复核通过'
            elif reference_modes == {'original-explicit-profile'}:
                ref = '原版载入显式配置后逐项对照通过'
            elif reference_modes == {'original', 'container-structure'}:
                ref = '原版像素及容器结构独立对照通过'
            if any('原版拒绝' in c.get('reference','') for c in cases):
                ref+='；AIR 索引帧变体另以原始载荷和 FFmpeg 解码验证'
            audit.execute('update reader_audit set native_state=?,native_scope=?,implementation=?,evidence=?,reference_state=?, observed_samples=? where owner=?',
                          (PARTIAL, note, 'src/BlueBox.Core/'+impl, evidence, ref, json.dumps(obs, ensure_ascii=False), owner))
        if declarations:
            for record in read(declarations):
                owner, reason = record['owner'], record['referenceNote']
                old = audit.execute('select native_state, category from reader_audit where owner=?', (owner,)).fetchone()
                reference_state = record.get('referenceState', '原版仅登记类型')
                internal_wrapper = (owner == 'ArcFormats|GameRes.Formats.WrapSingleFileArchive+SingleFileArchiveFormat'
                                    and old and old[1] == 'ArchiveFormat' and reference_state == '原版内部适配类型')
                script_stub = old and old[1] == 'ScriptFormat' and reference_state == '原版仅登记类型'
                assert old and old[0] != PARTIAL and (internal_wrapper or script_stub), owner
                audit.execute('update reader_audit set reference_state=?, evidence=? where owner=?',
                              (reference_state, reason, owner))
                audit_html[owner] = (old[0], reason)
        states = dict(audit.execute('select native_state,count(*) from reader_audit group by native_state'))
        audit.execute("update audit_summary set value=? where key='nativeStates'", (json.dumps(states, ensure_ascii=False),))
        for owner, scope, ref, evidence in audit.execute('select owner,native_scope,reference_state,evidence from reader_audit where native_state=?',(PARTIAL,)):
            partial[owner] = scope
            status, old_scope, meta = base.execute('select status,scope,metadata from reader where owner=?', (owner,)).fetchone()
            row = json.loads(meta)
            row.update(support='partial', scope=scope)
            base.execute('update reader set status=?,scope=?,metadata=? where owner=?',('partial',scope,json.dumps(row,ensure_ascii=False,separators=(',',':')),owner))
            previous = base.execute("select summary from catalog_entry where kind='读取器' and source=?", (owner,)).fetchone()[0]
            signature = previous.partition(' 主签名')[2]
            summary = scope + (' 主签名'+signature if signature else '')
            base.execute("update catalog_entry set state=?,summary=? where kind='读取器' and source=?",('部分独立实现',summary,owner))
            base_html[owner] = ('部分独立实现',summary)
            if owner in samples:
                audit_html[owner] = (PARTIAL, ref+'。'+scope+' '+evidence)
        support = dict(base.execute('select status,count(*) from reader group by status'))
        assert support['partial']==len(partial)==states[PARTIAL] and sum(support.values())==sum(states.values())==1200
        for db in (base, audit):
            db.commit()
            assert db.execute('pragma quick_check').fetchone()[0]=='ok'
            assert not db.execute('pragma foreign_key_check').fetchall()
    finally:
        base.close()
        audit.close()
    overview = f'本机 GARbro 清单共有 1,200 个读取器类型。{len(partial)} 项有范围内的蓝匣独立实现。'
    if states.get('另有媒体转换路径'):
        overview += '另见核验账本中的媒体转换路径。'
    html(target/'引擎库.html',base_html,overview)
    html(target/'核验索引.html',audit_html,overview+' 原版注册 1,190 项，配置 2,652 项。')
    old = read(target/'建库核验.json')
    old['support'] = support
    old['sha256'] = {f:digest(target/f) for f in old['sha256']}
    dump(target/'建库核验.json', old)
    ledger = read(target/'核验清单.json')
    ledger.update(blueBoxVersion=version, baseDatabaseSha256=old['sha256'][base_file.name])
    ledger['sha256'] = {f:digest(target/f) for f in ledger['sha256']}
    dump(target/'核验清单.json',ledger)
    compact = read(old_compat)
    formats = compact if isinstance(compact, list) else compact['formats']
    for item in formats:
        owner = Path(item['assembly']).stem+'|'+item['fullName']
        if owner in partial and (owner in samples or item['support'] != 'partial'):
            item.update(support='partial', scope=partial[owner])
    assert sum(item['support']=='partial' for item in formats) == len(partial)
    dump(target/'格式兼容清单.json',compact)
    case_key=lambda c:(c['owner'],c['source'],c['sample'],c.get('variant',''))
    combined={case_key(c):c for c in previous_cases}
    for rows in samples.values():
        for c in rows:combined[case_key(c)]=c
    dump(target/'读取器验收明细.json',list(combined.values()))
    heading = f'# 蓝匣 {version} 引擎库'
    detail = '读取器类型、可读变体与验证样本分别记录在核验索引和读取器验收明细中。'
    guide = (source/'使用说明.md').read_text(encoding='utf-8-sig')
    introduction, separator, remainder = guide.partition(detail+'\n\n')
    if separator and introduction.startswith(heading+'\n\n') and introduction.count('\n')==4:
        guide = remainder
    (target/'使用说明.md').write_text(f'{heading}\n\n{overview}\n\n{detail}\n\n'+guide,encoding='utf-8')
    print(states)


if __name__ == '__main__':
    p = argparse.ArgumentParser()
    for name in ('source','target','report','compact'):
        p.add_argument(name,type=Path)
    p.add_argument('--version',required=True)
    p.add_argument('--declarations',type=Path)
    a = p.parse_args()
    build(a.source,a.target,a.report,a.version,a.compact,a.declarations)
