"""Check a real project against its script lines and audio bytes, then exercise counterexamples through XP3."""
import argparse
import collections
import hashlib
from html.parser import HTMLParser
import json
from pathlib import Path
import struct
import subprocess
import tempfile
from urllib.parse import unquote
import zlib

def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))

class Links(HTMLParser):
    def __init__(self):
        super().__init__();self.targets=[]
    def handle_starttag(self, tag, attrs):
        if tag=="a":self.targets.append(unquote(dict(attrs)["href"]))

def chunk(tag,data):
    return tag+struct.pack("<Q",len(data))+data

def pack(path, files):
    payload=bytearray();records=bytearray()
    for name,b in files.items():
        n=len(b)
        info=struct.pack("<IQQH",0,n,n,len(name))+name.encode("utf-16le")
        seg=struct.pack("<IQQQ",0,19+len(payload),n,n)
        records+=chunk(b"File",chunk(b"info",info)+chunk(b"segm",seg)+chunk(b"adlr",struct.pack("<I",zlib.adler32(b))))
        payload+=b
    path.write_bytes(bytes.fromhex("5850330d0a200a1a8b6701")+struct.pack("<Q",19+len(payload))+payload+b"\0"+struct.pack("<Q",len(records))+records)

def verify(exe, project, result):
    assets={a["id"]:a for a in map(json.loads,(project/"assets.jsonl").open(encoding="utf-8-sig"))}
    report=read(project/"诊断/场景音频索引.json")
    events=[cue for page in report["pages"] for cue in page["events"]]
    assert report["sayDisabled"] and report["sayCalls"]==0
    assert len(events)==report["events"]
    by_script=collections.defaultdict(list)
    for cue in events:by_script[cue["script"]].append(cue)
    for script,cues in by_script.items():
        body=Path(assets[script]["rawPath"]).read_bytes()
        if body.startswith((b"\xff\xfe",b"\xfe\xff")):source=body.decode("utf16")
        else:
            try:source=body.decode("utf-8-sig")
            except UnicodeError:source=body.decode("cp932")
        lines=source.splitlines()
        for cue in cues:
            line=lines[cue["line"]-1]
            assert cue["storage"] in line and ("@"+cue["command"] in line or "["+cue["command"] in line),(script,line,cue)
    targets=[c["audioFile"] for c in events if c["status"]=="已定位"]
    parser=Links();parser.feed((project/"诊断/场景音频索引.html").read_text(encoding="utf8"))
    assert collections.Counter(parser.targets)==collections.Counter(targets)
    for asset,relative in {(c["asset"],c["audioFile"]) for c in events if c["status"]=="已定位"}:
        p=(project/"诊断"/relative).resolve()
        assert p==Path(assets[asset]["rawPath"]).resolve() and p.is_relative_to(project)
        assert hashlib.sha256(p.read_bytes()).hexdigest()==assets[asset]["sha256"].lower()
    report_stats={k:v for k,v in report.items() if k!="pages"}
    report_stats["pagesWithCues"]=len(report["pages"])
    report_stats["scriptsWithCues"]=len(by_script)
    report_stats["allResolvedAudioHashesVerified"]=True
    base=Path(__file__).resolve().parents[1]
    with tempfile.TemporaryDirectory(dir=base/"artifacts",prefix=".scene-audio-") as tmp:
        root=Path(tmp)
        handlers={key:Path(assets["data.xp3/"+key]["rawPath"]).read_bytes() for key in
              ("override/tagex.tjs","override/kagwindow.override.tjs","scenario/keyframeactionhandler.tjs")}
        audio=Path(assets["sound.xp3/se01001.wav"]["rawPath"]).read_bytes()
        sample=("*intro\n@se storage=hit cond=flag\n测试正文。\n@se storage=&runtime\n@se storage=amb\n"
               "@se storage=missing\n@seact keys=(5,play,hit,100)(10,stop,100)\n"
               "@iscript\n@se storage=ignored\n@endscript\n@macro name=play\n@endmacro\n@play storage=hit\n")
        def run(name,body,files):
            src=root/(name+"-source");src.mkdir()
            pack(src/"data.xp3",{**files,"scenario/test.ks":body.encode("utf-8"),"hit.wav":audio,"a/amb.wav":audio,"b/amb.wav":audio})
            out=root/(name+"-output")
            subprocess.run([str(exe),"--extract",str(src),"--output",str(out),"--rules-only","--no-compose"],check=True)
            assert read(out/"bluebox.project.json")["voiceLinks"]==0
            return out/"诊断/场景音频索引.json"
        trial=read(run("references",sample,handlers))
        cues=[c for pg in trial["pages"] for c in pg["events"]]
        assert trial["sayDisabled"] and trial["events"]==6 and trial["matched"]==2
        assert [(c["status"],c["keyTime"]) for c in cues]==[("已定位",""),("动态参数待验证",""),("同名待验证",""),("未找到",""),("已定位","5"),("同名宏待验证","")]
        assert cues[0]["condition"]=="flag"
        assert not read(run("say-call",sample+"@say storage=hit\n",handlers))["sayDisabled"]
        changed={**handlers,"override/tagex.tjs":b"// unknown handler"}
        assert not run("unknown",sample,changed).exists()
    report_stats["counterexamplesPassed"]=["conditional","dynamic","ambiguous","missing","keyframe-stop","code-body","macro-shadow","say-call","unknown-handler"]
    result.parent.mkdir(exist_ok=True,parents=True)
    result.write_text(json.dumps(report_stats,ensure_ascii=False,indent=2),encoding="utf8")
    print(json.dumps(report_stats,ensure_ascii=False))

if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    for opt in ("exe","project","report"):parser.add_argument("--"+opt,required=True,type=Path)
    args=parser.parse_args()
    verify(args.exe.resolve(),args.project.resolve(),args.report)
