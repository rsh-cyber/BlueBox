"""Replay script assets in a temporary project. Keep only aggregate results and hashes."""
import argparse
import collections
import ctypes
from ctypes import wintypes
import hashlib
import json
import os
from pathlib import Path
import random
import shutil
import subprocess
import tempfile
import time

def rows(path):
    with path.open(encoding="utf-8-sig") as f:
        for line in f:
            yield json.loads(line)

def write(path,data):
    path.write_text(json.dumps(data,ensure_ascii=False,indent=2),"utf-8")

def read(path):
    return json.loads(path.read_text("utf-8-sig"))

def sha(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f,"sha256").hexdigest()

class ProcessMemory(ctypes.Structure):
    _fields_=[("cb",wintypes.DWORD),("faults",wintypes.DWORD)]+[(name,ctypes.c_size_t) for name in
        ("peak","working","pool_peak","pool","nonpaged_peak","nonpaged","page","page_peak")]

def run(app,project,*args):
    start=time.perf_counter()
    env=dict(os.environ,HF_HUB_OFFLINE="1",TRANSFORMERS_OFFLINE="1",CUDA_VISIBLE_DEVICES="-1",
             HTTPS_PROXY="http://127.0.0.1:9",HTTP_PROXY="http://127.0.0.1:9",ALL_PROXY="http://127.0.0.1:9")
    p=subprocess.Popen([str(app),"--parse-text",str(project),*args],env=env)
    with p:
        status=p.wait()
        memory=ProcessMemory()
        memory.cb=ctypes.sizeof(memory)
        ok=ctypes.windll.psapi.GetProcessMemoryInfo(wintypes.HANDLE(int(p._handle)),ctypes.byref(memory),memory.cb)
    if status:raise RuntimeError((project,status))
    return dict(seconds=round(time.perf_counter()-start,2),peakMiB=round(memory.peak/1048576,1) if ok else None)

def index(project,assets):
    write(project/"bluebox.project.json",dict(schemaVersion=1,engine="Kirikiri / XP3",title="E5 offline validation"))
    with (project/"assets.jsonl").open("w",encoding="utf-8") as f:
        for a in assets:f.write(json.dumps(a,ensure_ascii=False)+"\n")

def stage(source,project):
    assets=[]
    for a in rows(source/"assets.jsonl"):
        if Path(a["name"]).suffix.lower() not in {".ks",".scn"}:continue
        src=Path(a["rawPath"])
        dest=project/(str(len(assets))+src.suffix)
        shutil.copyfile(src,dest)
        assert sha(dest)==a["sha256"].lower()
        a.update(rawPath=str(dest),previewPath="")
        assets.append(a)
    index(project,assets)

def fingerprint(project):
    h=hashlib.sha256()
    for l in rows(project/"文本/台词与原语音.jsonl"):
        l.pop("patchSuggestion",None)
        h.update((json.dumps(l,sort_keys=True,ensure_ascii=False)+"\n").encode())
    return h.hexdigest()

def held_out_sample(app,baseline,tmp):
    # Use positively established, unique script voice IDs as independent ground truth.
    # Keep only text on the interior lines; the model receives no original IDs.
    groups=collections.defaultdict(list)
    for l in rows(baseline/"文本/台词与原语音.jsonl"):
        readings=l.get("patchReadings",[])
        if l.get("patchOnly") or len(readings)!=1 or not l["voiceName"] or "唯一的配音" not in readings[0]["evidence"]:continue
        a,b=l["original"],readings[0]["text"]
        if min(len(a),len(b))<7 or max(len(a),len(b))>90 or any(c in a+b for c in "\n[]@*;"):continue
        groups[l["sourceScript"]].append((a,b))
    rng=random.Random(50218)
    keys=sorted(k for k,v in groups.items() if len(v)>=8)
    chosen=rng.sample(keys,min(32,len(keys)))
    assert len(chosen)>=20
    stage_dir=tmp/"withheld"
    stage_dir.mkdir()
    assets=[];gold={};negative=set()
    for i,key in enumerate(chosen):
        start=rng.randrange(len(groups[key])-5)
        chunk=groups[key][start:start+6]
        if len(set(x for x,_ in chunk))!=6 or len(set(x for _,x in chunk))!=6:continue
        other=rng.choice([k for k in keys if k!=key])
        distractor=rng.choice(groups[other])[1]
        if distractor in [b for _,b in chunk]:continue
        scene=f"{i:03}.ks"
        for pkg,column in [("data.xp3",0),("patch.xp3",1)]:
            first=("「ここから始めましょう。」","「我们从这里开始。」")[column]
            last=("「それでは、また明日。」","「我们明天再说。」")[column]
            tail=("「これで終わりました。」","「现在已经结束了。」")[column]
            text=[f"[花 vo=start{i}]"+first,*[p[column] for p in chunk[1:-1]],f"[花 vo=end{i}]"+last,f"[花 vo=tail{i}]"+tail]
            if column:text.insert(3,distractor)
            dest=stage_dir/(pkg+scene);dest.write_text("\n".join(text),"utf-8-sig")
            assets.append(dict(id=pkg+"/"+scene,package=pkg,name=scene,kind="script",rawPath=str(dest),sha256=sha(dest).upper()))
        for a,b in chunk[1:-1]:gold["patch.xp3/"+scene,b]=a
        negative.add(("patch.xp3/"+scene,distractor))
    index(stage_dir,assets)
    perf=run(app,stage_dir,"--organize-results")
    observed=set();right=wrong=decoys=0
    for l in rows(stage_dir/"文本/台词与原语音.jsonl"):
        key=(l["sourceScript"],l["original"])
        if key not in gold and key not in negative:continue
        observed.add(key)
        assert not l["voicePaths"]
        hint=l.get("patchSuggestion")
        if hint:assert l.get("patchOnly")
        if hint:
            if key in negative:decoys+=1
            elif hint["text"]==gold[key]:right+=1
            else:wrong+=1
    assert observed==set(gold)|negative,(len(observed),len(gold),len(negative),[(k,len(t)) for k,t in ((set(gold)|negative)-observed)][:4])
    assert "E5 候选原句" in (stage_dir/"整理结果/汉化版文本/逐句对照.txt").read_text("utf-8-sig")
    return dict(origin="真实已由唯一语音标识对齐的句对；随机抽场景，隐去内部语音和角色，并插入另一场的真实译句",seed=50218,scenes=len(negative),knownPairs=len(gold),correctSuggestions=right,wrongSuggestions=wrong,unrelatedChinese=len(negative),unrelatedSuggested=decoys,eligibleNotSuggested=len(gold)-right-wrong,performance=perf)

def main():
    parser=argparse.ArgumentParser()
    parser.add_argument("app",type=Path);parser.add_argument("source",type=Path);parser.add_argument("result",type=Path)
    parser.add_argument("--mask-voices",action="store_true");args=parser.parse_args()
    app,source,result=args.app.resolve(),args.source.resolve(),args.result.resolve()
    result.parent.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory(dir=result.parent) as folder:
        tmp=Path(folder);project=tmp/"project";project.mkdir()
        stage(source,project);before=run(app,project,"--no-semantic")
        reference=fingerprint(project)
        masked=held_out_sample(app,project,tmp) if args.mask_voices else None
        after=run(app,project)
        assert fingerprint(project)==reference
        diag=read(project/"诊断/文案解析报告.json")["semantic"]
        original={};hints=[]
        for l in rows(project/"文本/台词与原语音.jsonl"):
            if not l.get("patchOnly"):original[l["id"]]=(l["sourceScript"],l["original"])
            if l.get("patchSuggestion"):
                assert l["patchOnly"] and not l["voicePaths"]
                hints.append(l["patchSuggestion"])
        assert all(original[h["id"]]==(h["script"],h["text"]) for h in hints)
        assert len(hints)==diag["suggestions"]
        assert "未完成" not in diag["state"]
        audit_file=project/"诊断/汉化文本来源.json"
        audit=read(audit_file) if audit_file.exists() else {}
        write(result,dict(project=source.name,control=before,e5=after,semantic=diag,confirmed=audit.get("paired",0),pending=audit.get("unpaired",0),originalRowsVoicesAndVerifiedAlignmentsIdentical=True,
                          rulesFingerprint=reference,suggestionsResolveToOriginalCount=len(hints),masked=masked))
    print(result,flush=True)

if __name__=="__main__":main()
