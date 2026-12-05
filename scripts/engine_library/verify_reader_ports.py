"""Gate a reader on automatic dispatch, independent reference output, payloads and organization."""
import argparse
import hashlib
import json
from collections import defaultdict
from pathlib import Path

from PIL import Image
from verify_media_ports import verify as verify_media


def read(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def lines(path):
    with path.open(encoding='utf-8-sig') as stream:
        return [json.loads(line) for line in stream if line.strip()]


def hash_file(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest().upper()


def verify(root, project_name, sample_type="构造文件"):
    project = root / project_name
    plans = read(root / '构造样本期望.json')
    reference = {item['source']: item for item in read(root / '原版构造样本.json')}
    trials = read(root / '构造扫描.json')['readerTrials']
    assets = defaultdict(list)
    for asset in lines(project / 'assets.jsonl'):
        assets[asset['package']].append(asset)
    org = project / '整理结果'
    catalog = {row['id']: row for row in lines(org / '资源清单.jsonl')}
    assert not read(org / '整理报告.json').get('issues')
    assert set(assets) == set(reference) == {p['source'] for p in plans}
    summary = read(project / '运行结果.json')
    assert summary['unreadablePackages'] == summary['unexportedEntries'] == 0
    if sample_type=="构造文件":
        bad = read(root / '反例扫描.json')
        assert bad['filesVisited'] == len(plans) and not any(
            row['result'] in ('directory-read', 'payload-sampled') for row in bad['readerTrials'])
        assert all(not candidate['canExtract'] for candidate in bad['candidates'])
    results = []
    for plan in plans:
        source, tag = plan['source'], plan['tag']
        ref = reference[source]
        assert 'error' not in ref, (source, ref)
        owner = ref['owner']
        assert any(row['source'] == source and row['reader'] == owner and row['result'] == 'directory-read'
                   for row in trials), (source, 'dispatch')
        if tag in ('SNN', 'DAT/GScripter'):
            data = root / '构造输入' / source
            side = data.with_suffix('.inx') if tag == 'SNN' else data.with_name(data.name + '.info')
            fingerprints = read(project/'bluebox.project.json')['sourceFingerprints']
            assert {key.lower(): value for key, value in fingerprints.items()}[str(side.resolve()).lower()] == hash_file(side)
        exported = sorted(assets[source], key=lambda x: x['archiveIndex'])
        assert len(exported) == len(plan['rows']) == len(ref['rows'])
        for index, (asset, expected, original) in enumerate(zip(exported, plan['rows'], ref['rows'])):
            name = expected['name'].replace('\\', '/')
            assert name == original['name'].replace('\\', '/') == asset['originalName'].replace('\\', '/'), (source, index, name)
            assert expected['sha256'] == original['sha256'] == asset['sha256'] == hash_file(Path(asset['rawPath'])), (source, index, 'sha256')
            organized = org / catalog[asset['id']]['output']
            assert organized.is_file() and hash_file(organized) == (asset.get('previewSha256') or asset['sha256']), (source, organized)
            if tag == 'HZC/MULTI':
                with Image.open(asset['previewPath']) as image:
                    assert image.size == (asset['width'], asset['height'])
                    if sample_type!="构造文件":
                        prev = read(root / '来源.json')['priorFrameRgba'][index]
                        assert image.size == (prev['width'], prev['height'])
                        assert hashlib.sha256(image.convert('RGBA').tobytes()).hexdigest() == prev['sha256']
                    else:
                        assert hashlib.sha256(image.convert('RGBA').tobytes('raw', 'BGRA')).hexdigest().upper() == original['sha256']
        results.append(dict(source=source, tag=tag, owner=owner, entries=len(exported),
                            sample=sample_type))
    return results


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('root', type=Path)
    parser.add_argument('project')
    parser.add_argument('--media-prefix', default='')
    args = parser.parse_args()
    records = verify(args.root, args.project)
    records += verify(args.root / 'HZC实物', '发布验收项目', '真实作品《樱花，萌放》')
    records += verify_media(args.root / '媒体验收',args.media_prefix)
    records += verify(args.root / 'ZIP实物', '发布验收项目', '真实作品附带的补丁或存档包')
    real = read(args.root / 'ODN与视频对照.json')
    assert not real['mismatches'] and real['original'] == real['counts']['matched'] == 2844
    assert real['counts']['pixels'] == 415 and real['summary']['videoMp4'] == 5 and not real['summary']['videoFailed']
    refs = read(args.root / '原版逐项输出.json')
    by_source = defaultdict(list)
    for row in refs:
        by_source[row['source']].append(row)
    trials = read(args.root / '实机扫描.json')['readerTrials']
    for source, rows in by_source.items():
        tag = rows[0]['tag']
        match = [trial for trial in trials if trial['source'] == source and trial['result'] in ('directory-read','payload-sampled')]
        assert len(match) == 1 and all(r['tag'] == tag for r in rows)
        records.append(dict(source=source,tag=tag,owner=match[0]['reader'],entries=len(rows),sample='真实作品《女体狂乱》'))
    (args.root / '读取器验收明细.json').write_text(json.dumps(records, ensure_ascii=False, indent=2), encoding='utf-8')
    print(len(records), 'cases;', len({r['owner'] for r in records}), 'unique readers')


if __name__ == '__main__':
    main()
