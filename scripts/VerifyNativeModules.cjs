const fs=require("node:fs"),p=require("node:path"),crypto=require("node:crypto");
const [root,out]=process.argv.slice(2);
const rows=folder=>fs.readFileSync(p.join(folder,"assets.jsonl"),"utf8").trim().split(/\r?\n/).map(JSON.parse);
const json=file=>JSON.parse(fs.readFileSync(file,"utf8"));
const digest=b=>crypto.createHash("sha256").update(b).digest("hex").toUpperCase();
const cat=p.join(root,"0.4.0_CatSystem2"),avg=p.join(root,"0.4.0_AVG32");
const source=json(p.join(cat,"bluebox.project.json")).sourceRoot;
const fds=new Map();let raw=0;const cats=rows(cat);
try{
 for(const a of cats){
  if(!fds.has(a.package))fds.set(a.package,fs.openSync(p.join(source,a.package),"r"));
  const b=Buffer.alloc(a.storedSize),fd=fds.get(a.package);
  if(fs.readSync(fd,b,0,b.length,a.offset)!==b.length || digest(b)!==a.sha256 || digest(fs.readFileSync(a.rawPath))!==a.sha256)throw Error(a.id);
  raw++;
 }
}finally{for(const fd of fds.values())fs.closeSync(fd)}
const avgs=rows(avg);let scenes=0;
const pkt=fs.readFileSync(p.join(json(p.join(avg,"bluebox.project.json")).sourceRoot,"DAT","SEEN.TXT"));
for(const a of avgs.filter(a=>p.basename(a.package).toUpperCase()==="SEEN.TXT")){
 const b=fs.readFileSync(a.rawPath);if(b.toString("ascii",0,5)!=="TPC32")throw Error(a.name);
 let j=a.offset+16;
 for(let i=0;i<b.length;i+=8){
  let n=Math.min(8,b.length-i);
  if(pkt[j++]!==255||!b.subarray(i,i+n).equals(pkt.subarray(j,j+n)))throw Error(a.name);
  j+=n;
 }
 scenes++;
}
const pdt=avgs.filter(a=>a.name.toLowerCase().endsWith(".pdt"));
for(const a of pdt.filter(a=>a.previewPath)){
 const b=fs.readFileSync(a.previewPath);
 if(b.toString("hex",0,8)!=="89504e470d0a1a0a"||b.readUInt32BE(16)!==a.width||b.readUInt32BE(20)!==a.height||digest(b)!==a.previewSha256)throw Error(a.name);
}
const result={catArchives:fds.size,catRawEntriesVerified:raw,catScripts:json(p.join(cat,"诊断","文案解析报告.json")).parsedScripts,
 catDisplayFragments:json(p.join(cat,"bluebox.project.json")).dialogueCount,avgResources:avgs.length,
 avgSceneBytecodeVerified:scenes,avgPdt:pdt.length,avgPngHeaderAndHashVerified:pdt.filter(a=>a.previewPath).length,
 avgPdtRawOnly:pdt.filter(a=>!a.previewPath).map(a=>a.name)};
fs.mkdirSync(p.dirname(out),{recursive:true});fs.writeFileSync(out,JSON.stringify(result,null,2));console.log(result);
