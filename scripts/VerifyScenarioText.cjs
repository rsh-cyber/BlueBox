// Verify an existing 0.4.2 result directly against its source scripts and organized audio.
const fs = require("node:fs");
const path = require("node:path");
const zlib = require("node:zlib");
const read = file => fs.readFileSync(file,"utf8").replace(/^\uFEFF/,"");
const records = file => read(file).trim().split(/\r?\n/).filter(Boolean).map(JSON.parse);
function requireThat(test, message) { if (!test) throw new Error(message); }

function tpc(bytes) {
    if (!bytes.subarray(0,4).equals(Buffer.from("PACK"))) return bytes;
    const out=Buffer.alloc(bytes.readUInt32LE(8));
    let input=16,output=0;
    while(output<out.length){
        requireThat(input<bytes.length,"truncated flags");
        const bits=bytes[input++];
        for(let mask=128;mask && output<out.length;mask>>=1){
            if(bits&mask){requireThat(input<bytes.length,"literal");out[output++]=bytes[input++];}
            else {
                const pair=bytes.readUInt16LE(input);input+=2;
                const distance=1+(pair>>>4),length=2+(pair&15);
                requireThat(distance<=output && length<=out.length-output,"backreference");
                for(let n=0;n<length;n++,output++)out[output]=out[output-distance];
            }
        }
    }
    return out;
}
function verify(root) {
    const project=JSON.parse(read(path.join(root,"bluebox.project.json")));
    const report=JSON.parse(read(path.join(root,"诊断","文案解析报告.json")));
    const folder=path.join(root,"整理结果");
    const assets=new Map(records(path.join(root,"assets.jsonl")).map(a=>[a.id,a]));
    const catalog=new Map(records(path.join(folder,"资源清单.jsonl")).map(a=>[a.id,a]));
    const lines=records(path.join(root,"文本","台词与原语音.jsonl"));
    const organized=new Map(records(path.join(folder,"文案","文案与配音.jsonl")).map(l=>[l.id,l]));
    const rawIds=new Map([...assets.values()].map(a=>[a.rawPath.toLowerCase(),a.id]));
    const byScene=Map.groupBy(lines,l=>l.sourceScript);
    const isAvg=project.engine==="AVG32", isBruns=project.engine.startsWith("Bruns");
    requireThat(isAvg || isBruns || project.engine==="CatSystem2","unsupported audit format");
    const candidates=isBruns?new Map(JSON.parse(read(path.join(root,"诊断","Bruns_语音候选.json"))).map(m=>[m.lineId,m])):new Map();
    let direct=0,inferred=0,sourceCalls=0;
    for(const [script,rows] of byScene){
        const file=fs.readFileSync(assets.get(script).rawPath);
        const scenario=isAvg?tpc(file):isBruns?file:zlib.inflateSync(file.subarray(16));
        const scriptLines=isBruns?new TextDecoder("shift_jis").decode(scenario).split(/\r?\n/):[];
        const references=new Map();
        if(isAvg){
            const layout=rows[0].sourceScope.includes("书签")?5:1;
            for(const m of scenario.toString("latin1").matchAll(/\x0e\x30([\da-f]{1,2})[\\/]([\da-f]{4})\x00/ig)){
                let pos=m.index+m[0].length;
                requireThat(scenario[pos]===255,"unexpected voice/display boundary");
                const end=scenario.indexOf(0,pos+layout);
                const codePage=report.scripts.find(s=>s.id===script)?.codePage;
                const codecs=({936:"gbk",950:"big5",932:"shift_jis"})[codePage];
                if(!new TextDecoder(codecs).decode(scenario.subarray(pos+layout,end)).trim() && scenario[end+1]===255)pos=end+1;
                references.set(pos,(m[1]+"/"+m[2]).toLowerCase());sourceCalls++;
            }
        }
        for(const line of rows){
            const item=organized.get(line.id);requireThat(item && line.original===item.original && line.speaker===item.speaker,"text/role differs "+line.id);
            if(isAvg)requireThat(scenario[line.scriptOffset]===255,"display opcode "+line.id);
            if(isBruns)requireThat(scriptLines[line.sourceLine-1].includes(line.rawText),"source literal "+line.id);
            if(!isAvg&&!isBruns)requireThat(scenario.readUInt16LE(line.scriptOffset)===0x2001,"CatScene message");
            if(line.voicePaths.length){
                requireThat(item.voice.length===1,"organized link missing");
                let assetId=rawIds.get(line.voicePaths[0].toLowerCase());
                requireThat(assetId && catalog.get(assetId).output===item.voice[0] && fs.existsSync(path.join(folder,item.voice[0])),"audio target "+line.id);
                if(isAvg){
                    const expected=references.get(line.scriptOffset);
                    requireThat(expected && expected===line.voiceName.toLowerCase() && assets.get(assetId).package.replaceAll("\\","/").toLowerCase().includes("/"+expected+"."),"wrong channel or clip "+line.id);
                    references.delete(line.scriptOffset);
                }
                if(!isAvg&&!isBruns){
                    const at=Number(line.voiceEvidence.split("@").pop());
                    requireThat(scenario[at+1]===0x30 && scenario.subarray(at+2,scenario.indexOf(0,at+2)).toString("ascii").toLowerCase().split(/\s+/)[1]===line.voiceName.toLowerCase(),"wrong pcm command");
                }
                direct++;
            }
            if(line.candidateAssetId){
                const m=candidates.get(line.id),audio=catalog.get(line.candidateAssetId);
                requireThat(m && m.assetId===line.candidateAssetId && item.candidate===audio.output && fs.existsSync(path.join(folder,audio.output)),"candidate target");
                const seed=scriptLines[m.resetLine-1].match(/3023 (\d+) (\d+)\)/);
                const channel=Number(seed[1]), call="(a3:call-user-func 3024 "+channel+")";
                requireThat(scriptLines[m.scriptLine-1].trim()===call,"numbered play command");
                const earlier=scriptLines.slice(m.resetLine,m.scriptLine-1).filter(s=>s.trim()===call).length;
                const key="K"+String(channel).padStart(2,"0")+String(Number(seed[2])+earlier).padStart(5,"0");
                requireThat(path.parse(assets.get(m.assetId).name).name.toUpperCase()===key,"candidate counter");
                inferred++;
            }
        }
        if(isAvg)requireThat(references.size===0,"unmapped literal voice commands in "+script);
    }
    requireThat(lines.length===organized.size,"row count");
    return {engine:project.engine,scriptsWithText:byScene.size,lines:lines.length,named:lines.filter(l=>l.speaker).length,direct,numberedCandidates:inferred,avgSourceCalls:sourceCalls};
}
console.log(JSON.stringify(process.argv.slice(2).map(verify),null,2));