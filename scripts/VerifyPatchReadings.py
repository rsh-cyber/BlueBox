"""Compare the rebuilt Senren Banka project against pre-migration, per-script checksums."""
from pathlib import Path
import argparse
import collections
import hashlib
import json

def load(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))

def fingerprint(rows):
    digest=hashlib.sha256(json.dumps(rows,ensure_ascii=False,separators=(',',':')).encode()).hexdigest()
    return [len(rows),digest]

def verify(project,evidence):
    baseline=load(evidence/'更新前逐脚本指纹.json')
    groups=collections.defaultdict(list)
    native_rows={}
    translated=paired=voice=0
    for line in (project/'文本/台词与原语音.jsonl').open(encoding='utf-8-sig'):
        row=json.loads(line);source=row['sourceScript']
        assert source.startswith('data.xp3/') and not row.get('patchOnly')
        groups[source].append([row['id'],row['original'],row['speaker'],row['voiceName'],row['voiceStatus'],row['voicePaths'],row['indexedVoiceEntries'],row.get('scriptVariants'),row.get('translation')])
        native_rows.setdefault(source,[]).append([row['sourceScope'],row['sourceLine'],row['original'],row['speaker'],row['voiceName']])
        paired+=bool(row.get('patchReadings'))
        voice+=bool(row['voicePaths'])
        for p in row.get('patchReadings',[]):
            assert p['location']==row['sourceScope'] and p['line']==row['sourceLine']
            groups[p['script']].append([p['location'],p['line'],p['text'],p['speaker'],row['voiceName']])
            translated+=1
    report=load(project/'诊断/汉化文本来源.json')
    for duplicate in report['equivalentScripts']:
        name=duplicate['source'];other=duplicate['canonical']
        assert name not in groups
        groups[name]=native_rows[other] if other in native_rows else groups[other]
    assert set(groups)==set(baseline)
    for name,data in groups.items():
        assert fingerprint(data)==baseline[name],name
    assert paired==translated==report['paired'] and report['unpaired']==0
    export=project/'整理结果/汉化版文本/逐句对照.txt'
    with export.open(encoding='utf-8-sig') as f:
        assert sum(l.startswith('汉化　') for l in f)==translated
    old=set(report['collapsed'])
    for path in (project/'整理结果/文案').glob('*.txt'):
        with path.open(encoding='utf-8-sig') as f:
            source=f.readline().partition('　[')[2].partition('#')[0]
            assert source not in old,path
    assert not load(project/'整理结果/整理报告.json')['issues']
    result=dict(rawRows=sum(n for n,_ in baseline.values()),preservedSourceRows=sum(len(v) for v in native_rows.values()),
                bilingualRows=paired,matchedAudioRows=voice,verifiedOriginalScripts=len(native_rows),
                verifiedAllSourceScripts=len(baseline),equivalentCopies=len(report['equivalentScripts']),
                unpaired=report['unpaired'],originalAndPatchContentsAndVoiceIdentitiesMatch=True)
    (evidence/'整作验收.json').write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding='utf8')
    print(result)

if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('project',type=Path);parser.add_argument('evidence',type=Path);args=parser.parse_args()
    verify(args.project,args.evidence)
