"""Check GARbro media output and both standalone and nested BlueBox routes."""
import hashlib
import json
from pathlib import Path
import wave

from PIL import Image


def read(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def verify(root, label=''):
    cases=read(root/'期望.json')
    original={row['source']:row for row in read(root/'原版媒体对照.json')}
    trials=read(root/'构造扫描.json')['readerTrials']
    bad=read(root/'反例扫描.json')
    assert len(original)==len(cases) and not any(c['canExtract'] for c in bad['candidates'])
    records=[]
    for project in ('直读项目','包内项目'):
        p=root/(label+project)
        summary=read(p/'运行结果.json')
        assert summary['assets']==len(cases) and not summary['unexportedEntries'] and not summary['unreadablePackages']
        assets={Path(a['name']).name:a for a in map(json.loads,(p/'assets.jsonl').read_text('utf-8-sig').splitlines())}
        organized={a['id']:p/'整理结果'/a['output'] for a in map(json.loads,(p/'整理结果/资源清单.jsonl').read_text('utf-8-sig').splitlines())}
        for case in cases:
            source=case['source'];ref=original[source];asset=assets[source]
            assert not ref.get('error'), ref
            assert any(t['reader']==ref['owner'] and t['source']==source and t['result']=='header-read' for t in trials)
            actual=organized[asset['id']]
            assert actual.is_file() and Path(asset['previewPath']).read_bytes()==actual.read_bytes()
            assert (root/'输入'/source).read_bytes()==Path(asset['rawPath']).read_bytes()
            if case['tag']=='TGA':
                with Image.open(actual) as im:
                    assert im.size==(case['width'],case['height'])==(ref['width'],ref['height'])
                    payload=im.convert('RGBA').tobytes('raw','BGRA')
            else:
                with wave.open(str(actual)) as wav:
                    assert wav.getframerate()==case['rate']==ref['rate']
                    assert wav.getsampwidth()*8==case['bits']==ref['bits']
                    assert wav.getnchannels()==case['channels']==ref['channels']
                    payload=wav.readframes(wav.getnframes())
            assert hashlib.sha256(payload).hexdigest().upper()==case['decoded']==ref['decoded'],source
            if project=='直读项目':
                records.append(dict(source=source,tag=case['tag'],owner=ref['owner'],entries=1,sample='构造文件',
                                    routes=['散装资源','封包内资源']))
    return records
