"""Run one offline reference reader per worker, keeping resource limits and recording inconclusive results."""
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import json,os,subprocess,time
from sample_inventory import PRODUCT,QA
from bounded_worker import execute

def main(supplement=False):
    runtime=json.loads((QA/'GARbro运行时注册.json').read_text(encoding='utf-8-sig'))
    inventory=json.loads((QA/'样本入口索引.json').read_text(encoding='utf-8'))
    original=json.loads((QA/'对照输入.json').read_text(encoding='utf-8-sig'))['original']
    folder=QA/('补充读取器抽验' if supplement else '读取器抽验');folder.mkdir(exist_ok=True)
    baseline_path=QA/'原版首轮试读.json'
    if supplement and not baseline_path.exists():
        baseline_path.write_bytes((QA/'原版样本试读.json').read_bytes())
    baseline={p['owner']:p for p in json.loads(baseline_path.read_text(encoding='utf-8-sig'))} if supplement else {}
    def eligible(owner):
        return not any(r['state']!='拒绝样本' for r in baseline.get(owner,{}).get('checks',[])) and samples_for(owner)
    def samples_for(owner):
        return inventory['records'][owner].get('supplementalJobs' if supplement else 'jobs',[])
    powershell=Path(os.environ['SystemRoot'])/'System32/WindowsPowerShell/v1.0/powershell.exe'
    jobs=[(i,row) for i,row in enumerate(sorted(runtime,key=lambda r:r['owner'])) if eligible(row['owner'])]
    def check(job):
        index,reader=job;owner=reader['owner'];plan=folder/f'{index:04d}.input.json';out=folder/f'{index:04d}.json'
        samples=samples_for(owner)
        if out.exists() and plan.exists():
            prev=json.loads(out.read_text(encoding='utf-8-sig'))
            if prev['owner']==owner and (any(r['state']!='拒绝样本' for r in prev['checks']) or json.loads(plan.read_text(encoding='utf-8-sig'))['samples']==samples and prev['checks']):return prev
        plan.write_text(json.dumps(dict(owner=owner,category=reader['category'],original=original,samples=samples),ensure_ascii=False),encoding='utf-8-sig')
        cmd=[str(powershell),'-NoLogo','-NoProfile','-NonInteractive','-ExecutionPolicy','RemoteSigned','-File',str(PRODUCT/'scripts/engine_library/ProbeSample.ps1'),'-Plan',str(plan),'-Result',str(out)]
        try:
            code,err=execute(cmd)
            if code:raise ValueError(err.decode('utf-8',errors='replace')[-500:])
            record=json.loads(out.read_text(encoding='utf-8-sig'));assert record['owner']==owner
        except (ValueError,subprocess.TimeoutExpired,OSError) as exc:
            record={'owner':owner,'checks':[],'workerIssue':str(exc)[:600]};out.write_text(json.dumps(record,ensure_ascii=False),encoding='utf8')
        return record
    with ThreadPoolExecutor(max_workers=2) as pool:records=list(pool.map(check,jobs))
    if supplement:
        for record in records:
            previous=baseline.get(record['owner'])
            if previous:
                previous['checks']+=record['checks']
                if record.get('workerIssue'):previous['supplementalWorkerIssue']=record['workerIssue']
            else:baseline[record['owner']]=record
        records=list(baseline.values())
    (QA/'原版样本试读.json').write_text(json.dumps(records,ensure_ascii=False,indent=2),encoding='utf-8')
    print('readers',len(records),'positive',sum(any(x['state']!='拒绝样本' for x in r['checks']) for r in records))
if __name__=='__main__':
    import argparse
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--supplement',action='store_true')
    main(parser.parse_args().supplement)
