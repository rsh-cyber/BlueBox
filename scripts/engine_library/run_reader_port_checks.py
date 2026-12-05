"""Repeat the released reader checks against reference DLLs, synthetic files, and read-only game data."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory

import reader_port_fixtures
import media_port_fixtures


def load(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def run(args):
    subprocess.run(list(map(str,args)),check=True)


def main():
    parser=argparse.ArgumentParser()
    for name in ('release','reference','baseline','reports'):
        parser.add_argument(name,type=Path)
    args=parser.parse_args()
    release,reference,baseline,reports=(getattr(args,k).resolve() for k in ('release','reference','baseline','reports'))
    if reports.exists() and any(reports.iterdir()):
        raise ValueError('验收报告需要新的空目录')
    reports.mkdir(parents=True,exist_ok=True)
    scripts=Path(__file__).resolve().parent
    exe=release/'BlueBox.exe'
    def native(*args):
        run([exe,*args,'--rules-only','--no-compose'])
    def reference_read(script,root):
        run(['powershell.exe','-NoProfile','-NonInteractive','-STA','-ExecutionPolicy','RemoteSigned',
             '-File',scripts/script,'-Original',reference,'-Root',root])
    def scan(root,folder,report):
        native('--scan',root/folder,'--report',root/report)
    def extract(root,folder,project):
        native('--extract',root/folder,'--output',root/project)
    with TemporaryDirectory(dir=reports,prefix='本轮临时文件_') as scratch:
        root=Path(scratch).resolve()
        if root.parent!=reports:
            raise ValueError('临时目录超出指定范围')
        reader_port_fixtures.create(root)
        reference_read('ProbeReaderPorts.ps1',root)
        scan(root,'构造输入','构造扫描.json')
        scan(root,'反例输入','反例扫描.json')
        extract(root,'构造输入','小样本项目')
        media=root/'媒体验收'
        media_port_fixtures.build(media)
        reference_read('ProbeMediaPorts.ps1',media)
        scan(media,'输入','构造扫描.json')
        scan(media,'反例','反例扫描.json')
        extract(media,'输入','直读项目')
        extract(media,'包内输入','包内项目')
        for name in ('HZC实物','ZIP实物'):
            folder=root/name
            data=folder/'构造输入'
            data.mkdir(parents=True)
            for filename in ('构造样本期望.json','来源.json'):
                shutil.copyfile(baseline/name/filename,folder/filename)
            manifest=load(folder/'构造样本期望.json')
            sources=load(folder/'来源.json')
            if name=='HZC实物':
                with Path(sources['source']).open('rb') as stream:
                    stream.seek(sources['offset'])
                    contents=stream.read(sources['length'])
                assert hashlib.sha256(contents).hexdigest().upper()==sources['sha256']
                (data/manifest[0]['source']).write_bytes(contents)
            else:
                for src in map(Path,sources):
                    shutil.copyfile(src,data/src.name)
            reference_read('ProbeReaderPorts.ps1',folder)
            scan(folder,'构造输入','构造扫描.json')
            extract(folder,'构造输入','发布验收项目')
        game=Path(load(baseline/'实机扫描.json')['selectedFolder'])
        # Reference output here is the previously recorded complete GARbro run for this game.
        shutil.copyfile(baseline/'原版逐项输出.json',root/'原版逐项输出.json')
        native('--scan',game,'--report',root/'实机扫描.json')
        native('--extract',game,'--output',root/'发布实机验收')
        run([sys.executable,'-B',scripts/'verify_valkyria_ports.py',root])
        run([sys.executable,'-B',scripts/'verify_reader_ports.py',root,'小样本项目'])
        for file in ('读取器验收明细.json','ODN与视频对照.json','反例扫描.json','构造扫描.json'):
            shutil.copyfile(root/file,reports/file)
        original=load(root/'读取器验收明细.json')
        current=load(release/'引擎库/读取器验收明细.json')
        canonical=lambda cases: sorted(json.dumps(e,ensure_ascii=False,sort_keys=True) for e in cases)
        owners={row['owner'] for row in original}
        if canonical(original)!=canonical([r for r in current if r['owner'] in owners]):
            raise ValueError('本次通路证据与发布版登记不一致')
        print(len({e['owner'] for e in original}),'reader types verified')


if __name__=='__main__':
    main()
