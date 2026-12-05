"""Replay only exported scripts in an isolated project and compare with its original index."""
import collections
import hashlib
import json
import re
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

def rows(path):
    with path.open(encoding="utf-8-sig") as stream:
        for line in stream:
            yield json.loads(line)

def read(path):
    return json.loads(path.read_text("utf-8-sig"))

def write(path,obj):
    path.write_text(json.dumps(obj,ensure_ascii=False,indent=2),"utf-8")

def replay(app,source,destination):
    def original(line):
        return (line["original"],line["speaker"],line["voiceName"],
                [(p["text"],p["script"]) for p in (line.get("patchReadings") or [])])
    with tempfile.TemporaryDirectory(dir=destination) as tmp:
        root=Path(tmp)
        files=[];audio=[]
        for a in rows(source/"assets.jsonl"):
            if a["kind"]=="audio":
                audio.append(a["id"])
            if Path(a["name"]).suffix.lower() not in {".ks",".scn"} and Path(a["name"]).name!="!scnlist.txt":
                continue
            src=Path(a["rawPath"]);dest=root/(str(len(files))+src.suffix)
            shutil.copyfile(src,dest)
            assert hashlib.sha256(dest.read_bytes()).hexdigest()==a["sha256"].lower()
            a.update(rawPath=str(dest),previewPath="")
            files.append(a)
        write(root/"bluebox.project.json",dict(schemaVersion=1,engine="Kirikiri / XP3",title=source.name,indexedVoiceNames=audio))
        (root/"assets.jsonl").write_text("".join(json.dumps(a,ensure_ascii=False)+"\n" for a in files),"utf-8")
        subprocess.run([str(app),"--parse-text",str(root),"--organize-results","--no-semantic"],check=True)
        document=read(root/"bluebox.project.json")
        report=read(root/"诊断/文案解析报告.json")
        data=root/"文本/台词与原语音.jsonl"
        old={l["id"]:l for l in rows(source/data.relative_to(root))}
        new={l["id"]:l for l in rows(data)}
        story=list(rows(root/"整理结果/文案/文案与配音.jsonl"))
        assert [l["sequence"] for l in story]==list(range(1,len(story)+1))
        assert all(not l["patchOnly"] for l in story)
        assert all(original(old[l["id"]])==original(l) for l in story if l["id"] in old)
        assert all(l["id"] in old for l in story)
        excluded=collections.Counter(l["sourceScript"] for l in new.values() if l["kind"] in {"system-text","test-text","credits-text","technical-text"})
        changed=collections.Counter((l["sourceScript"],l["kind"]) for l in new.values() if l["id"] in old and old[l["id"]]["kind"]!=l["kind"])
        scopes=collections.Counter(l["storyRoute"] for l in story)
        full=(root/"整理结果/文案/按脚本顺序/全文.txt").read_text("utf-8-sig")
        exported_ids=re.findall(r"^\[\d+\] .*?　\[(.+)\]$",full,re.MULTILINE)
        assert exported_ids==[l["id"] for l in story]
        section=next((s for s in story if "选项「" in s["storySection"]),{})
        result=dict(source=source.name,scriptAssets=len(files),priorRows=len(old),currentRows=len(new),story=len(story),status=document["textStatus"],priorIdsAbsent=len(old.keys()-new.keys()),newIds=len(new.keys()-old.keys()),changedExistingOriginalsSpeakersVoicesOrPatchReadings=sum(original(old[k])!=original(new[k]) for k in old.keys() & new.keys()),oldIndexCheckedStory=len(story),numberingContinuous=True,excludedAbsentFromFullText=True,roles=dict(collections.Counter(l["kind"] for l in new.values())),reclassified=[dict(source=k[0],kind=k[1],count=n) for k,n in sorted(changed.items())],storyWithPatch=sum(bool(l.get("patchReadings")) for l in story),storyWithVoiceReference=sum(bool(l["voiceName"]) for l in story),routeScripts=dict(collections.Counter(document.get("scenarioRoutes",{}).values())),routeLines=scopes,readingOrder=list(dict.fromkeys(l["sourceScript"] for l in story)),firstId=story[0]["id"],firstSection=story[0]["storySection"],firstChoice=section.get("storySection"))
        story_scripts=set(result["readingOrder"])
        result["sceneLinePermutations"]=sum(s.get("verifiedTextScenes",0) for s in report["scripts"] if s["id"] in story_scripts)
        result["previousChapterOrderMatches"]=list(dict.fromkeys(l["sourceScript"] for l in old.values() if l["sourceScript"] in story_scripts and not l.get("patchOnly")))==result["readingOrder"]
        result["originalIntroLinesStillInStory"]=sum("紹介" in l["original"] for l in story)
        result["oldSemanticCandidates"]=sum(bool(l.get("patchSuggestion")) for l in old.values())
        result["choiceEdges"]=sum(s.get("choiceCount",0) for s in report["scripts"] if s["id"] in story_scripts)
        if result["routeScripts"]:
            assert result["readingOrder"]==list(document["scenarioRoutes"])
            assert section and "选项「" in full
            first=story[0]["sourceScript"]
            def scene(l):
                return int(re.search(r"scenes\[(\d+)\]",l["id"])[1])
            example=[l for l in story if l["sourceScript"]==first]
            result["openingScenes"]=[dict(scene=n,heading=group[0]["storySection"],lines=len(group)) for n,group in [(i,[l for l in example if scene(l)==i]) for i in sorted(set(map(scene,example))) ]]
            if source.name.startswith("kirikiroid"):
                assert result["sceneLinePermutations"]==283 and result["choiceEdges"]==97
                assert [s["scene"] for s in result["openingScenes"]]==[2,6,8,10]
                assert "正直に言う" in result["openingScenes"][1]["heading"] and "誤魔化す" in result["openingScenes"][2]["heading"] and "选项" not in result["openingScenes"][3]["heading"]
                assert story[0]["original"]=="『お客さん』" and len(story)==55724
        write(destination/(source.name+".json"),result)
        print(source.name,len(story),result["routeScripts"],result["reclassified"],flush=True)

if __name__=="__main__":
    app,destination,*sources=map(lambda x:Path(x).resolve(),sys.argv[1:])
    destination.mkdir(parents=True,exist_ok=True)
    for s in sources:
        replay(app,s,destination)
