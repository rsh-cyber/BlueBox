const fs=require("node:fs"),path=require("node:path");
const [project,out]=process.argv.slice(2);
const read=name=>JSON.parse(fs.readFileSync(path.join(project,name),"utf8"));
const lines=name=>fs.readFileSync(path.join(project,name),"utf8").trim().split(/\r?\n/).map(JSON.parse);
const text=new Map(lines("文本/台词与原语音.jsonl").map(row=>[row.id,row.original]));
const assets=new Map(lines("assets.jsonl").filter(a=>a.package==="voice").map(a=>[a.id,a]));
const candidates=read("诊断/Bruns_语音候选.json");
function duration(file){
  const data=fs.readFileSync(file);let p=0,rate=0,last=-1;
  while(p+27<=data.length && data.toString("ascii",p,p+4)==="OggS"){
    const count=data[p+26], start=p+27+count;if(start>data.length)return null;
    let end=start;for(let k=p+27;k<start;k++)end+=data[k];if(end>data.length)return null;
    if(!rate&&end-start>=16&&data.toString("ascii",start+1,start+7)==="vorbis")rate=data.readUInt32LE(start+12);
    const granule=Number(data.readBigInt64LE(p+6));if(granule>=0)last=granule;
    p=end;
  }
  return rate>0&&last>0&&p===data.length?last/rate:null;
}
const durations=new Map([...assets.values()].map(a=>[path.basename(a.name,".ogg"),duration(a.rawPath)]));
function corr(xs,ys){
  const n=xs.length, mean=a=>a.reduce((x,y)=>x+y,0)/n, x=mean(xs),y=mean(ys);
  let xy=0,xx=0,yy=0;for(let i=0;i<n;i++){const a=xs[i]-x,b=ys[i]-y;xy+=a*b;xx+=a*a;yy+=b*b;}
  return +(xy/Math.sqrt(xx*yy)).toFixed(4);
}
const comparisons=[];
for(let shift=-2;shift<=2;shift++){
  const xs=[],ys=[];
  for(const c of candidates){const a=assets.get(c.assetId);if(!a)continue;
    const m=/^K(\d{2})(\d{5})\.ogg$/i.exec(a.name);if(!m)continue;
    const shifted=Number(m[2])+shift;if(shifted<0)continue;
    const seconds=durations.get("K"+m[1]+String(shifted).padStart(5,"0"));
    if(seconds>0){xs.push([...text.get(c.lineId)].filter(ch=>/[\p{L}\p{N}]/u.test(ch)).length);ys.push(seconds);}
  }
  comparisons.push({voiceIdShift:shift,valid:xs.length,characterDurationCorrelation:corr(xs,ys)});
}
const result={voiceFiles:assets.size,candidates:candidates.length,uniqueFiles:new Set(candidates.map(c=>c.assetId)).size,
  methods:[...new Set(candidates.map(c=>c.method))],comparisons,scope:"对照片段字数与 Ogg 时长。群体相关性不能逐条确认台词。"};
fs.mkdirSync(path.dirname(out),{recursive:true});fs.writeFileSync(out,JSON.stringify(result,null,2));console.log(result);
