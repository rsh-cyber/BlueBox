"""Verify four BlueBox format paths on compact source samples also tried by the reference reader."""
import hashlib, json, shutil, subprocess
from pathlib import Path
from sample_inventory import PRODUCT, QA

def load(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))

def build():
    prefix='ArcFormats|GameRes.Formats.BlackCyc.'
    types={'GpkOpener':'GPK','VpkOpener':'VPK','VawAudio':'VAW','DwqFormat':'DWQ'}
    receipts={}
    exe=PRODUCT/'release/BlueBox-0.5.14-win-x64/BlueBox.exe'
    projects={}
    for record in load(QA/'原版样本试读.json'):
        suffix=record['owner'].removeprefix(prefix)
        if suffix not in types:continue
        sample=next(row for row in record['checks'] if row['state']!='拒绝样本')
        path=Path(sample['file'])
        relative=path.relative_to('D:/gal')
        label=relative.parts[0]
        # Keep the two installations apart even when the release folder contains another directory.
        relative=Path(*relative.parts[1:])
        source=QA/'SystemNNN对照输入'/label/relative
        source.parent.mkdir(parents=True,exist_ok=True)
        for item in [path]+([path.with_suffix({'.gpk':'.gtb','.vpk':'.vtb'}[path.suffix])] if path.suffix in {'.gpk','.vpk'} else []):
            dst=source.with_name(item.name)
            if not dst.exists():shutil.copyfile(item,dst)
            assert item.read_bytes()==dst.read_bytes()
        projects.setdefault(label,{})[source.name]=(record['owner'],sample,path)
    assert sum(map(len,projects.values()))==len(types)
    for label,expected in projects.items():
        src=QA/'SystemNNN对照输入'/label
        dest=QA/'SystemNNN对照输出'/label
        subprocess.run([str(exe),'--extract',str(src),'--output',str(dest),'--no-compose','--rules-only'],check=True)
        assets=[json.loads(line) for line in (dest/'assets.jsonl').read_text(encoding='utf-8-sig').splitlines()]
        for filename,(owner,sample,path) in expected.items():
            content=path.read_bytes()
            group=[a for a in assets if Path(a['package']).name==filename]
            assert len(group)==sample.get('entries',1),(filename,len(group),sample)
            for a in group:
                payload=Path(a['rawPath']).read_bytes()
                assert len(payload)==a['decodedSize'] and hashlib.sha256(payload).hexdigest()==a['sha256'].lower()
                assert content[a['offset']:a['offset']+len(payload)]==payload,(filename,a['name'])
            receipts[owner]=dict(input=str(path),sourceSha256=hashlib.sha256(content).hexdigest(),archiveEntries=sample.get('entries'),exported=len(group),byteRangeMatches=len(group),media=sorted({Path(a['name']).suffix for a in group}),referenceState=sample['state'])
    (QA/'SystemNNN四项对照.json').write_text(json.dumps(receipts,indent=2,ensure_ascii=False),encoding='utf-8')
    print({k:v['exported'] for k,v in receipts.items()})

if __name__=='__main__':build()
