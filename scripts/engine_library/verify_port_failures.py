from pathlib import Path
import sys,json,struct,subprocess
from zipfile import ZipFile,ZIP_STORED
from io import BytesIO
o=Path(sys.argv[1]);exe=str((Path.cwd()/'release/BlueBox-0.5.25-win-x64/BlueBox.exe').resolve());root=o/'碰撞与单项错误';inp=root/'输入';inp.mkdir(parents=True,exist_ok=True)
def make(name,payload):
 buf=BytesIO()
 with ZipFile(buf,'w',ZIP_STORED) as z:
  for n,b in payload:z.writestr(n,b)
 (inp/name).write_bytes(buf.getvalue())
make('带坏条目.zip',[('bad.bin',b'BAD_MEMBER_PAYLOAD'),('good.bin',b'KNOWN_GOOD_MEMBER')])
p=inp/'带坏条目.zip';b=p.read_bytes().replace(b'BAD_MEMBER_PAYLOAD',b'DAMAGED_MEMBER____',1);p.write_bytes(b)
make('不安全路径.zip',[('../should-not-exist.bin',b'none')])
valid=(o/'构造输入/case000.pak').read_bytes();(inp/'改名.bin').write_bytes(valid)
b=bytearray(valid);struct.pack_into('<I',b,16+28,len(b)+128);(inp/'签名相同但越界.pak').write_bytes(b)
(inp/'错误ODN.odn').write_bytes(b'back000000000020back000100002000'+bytes(32))
scan=root/'扫描.json';project=root/'项目';run=lambda a:subprocess.run([exe,*map(str,a),'--rules-only','--no-compose'],check=True)
run(['--scan',inp,'--report',scan]);run(['--extract',inp,'--output',project])
load=lambda p:json.loads(p.read_text('utf-8-sig'))
trials=load(scan)['readerTrials'];accepted={r['source'] for r in trials if r['result'] in ('directory-read','payload-sampled')}
assert accepted=={'带坏条目.zip','改名.bin'},accepted
assets=[json.loads(l) for l in (project/'assets.jsonl').read_text('utf-8-sig').splitlines()]
assert len(assets)==3 and [Path(a['rawPath']).read_bytes() for a in assets if a['package']=='带坏条目.zip']==[b'KNOWN_GOOD_MEMBER']
assert not list(root.rglob('should-not-exist.bin'))
summary=load(project/'运行结果.json');assert summary['unexportedEntries']>=1
(root/'核验.json').write_text(json.dumps(dict(accepted=sorted(accepted),exported=len(assets),badCrcRejected=True,unreadableNamesRejected=True,otherEntriesPreserved=True,summary=summary),ensure_ascii=False,indent=2),encoding='utf-8');print(summary)
