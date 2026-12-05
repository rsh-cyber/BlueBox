from pathlib import Path
import sys,json,hashlib,collections
from PIL import Image
o=Path(sys.argv[1]);p=o/(sys.argv[2] if len(sys.argv)>2 else '发布实机验收')
load=lambda f:json.loads(f.read_text('utf-8-sig'))
refs=load(o/'原版逐项输出.json');assets=[json.loads(l) for l in (p/'assets.jsonl').read_text('utf8').splitlines()]
by={(a['package'].replace('/','\\'),a.get('archiveIndex')):a for a in assets};bad=[];counts=collections.Counter()
for r in refs:
 a=by.get((r['source'],r['idx']))
 if not a:bad.append((r['source'],r['idx'],'missing'));continue
 raw=Path(a['rawPath'])
 if a['sha256'].upper()!=r['sha'] or hashlib.file_digest(raw.open('rb'),'sha256').hexdigest().upper()!=r['sha']:bad.append((r['source'],r['idx'],'raw'));continue
 counts['matched']+=1
 if 'bgra' in r:
  img=Path(a['previewPath']) if a.get('previewPath') else None
  if not img or not img.is_file():bad.append((r['source'],r['idx'],'no PNG',a.get('error')));continue
  with Image.open(img) as im:
   if im.size!=(r['width'],r['height']) or hashlib.sha256(im.convert('RGBA').tobytes('raw','BGRA')).hexdigest().upper()!=r['bgra']:bad.append((r['source'],r['idx'],'pixels'));continue
   counts['pixels']+=1
assert len(assets)==len(refs) and not bad, (len(assets),len(refs),bad[:6])
print(len(assets),len(refs),counts,len(bad),bad[:6]); print(load(p/'运行结果.json'))
print(str(load(o/'实机扫描.json')['readerTrials'][:1])[:450])
(o/'ODN与视频对照.json').write_text(json.dumps(dict(original=len(refs),counts=counts,mismatches=bad,summary=load(p/'运行结果.json')),ensure_ascii=False,indent=2),encoding='utf8')
