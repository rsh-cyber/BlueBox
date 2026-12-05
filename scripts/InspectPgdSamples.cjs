const fs=require('fs'),path=require('path');
const root='D:/gal解包/05_独立产品/蓝匣', project='D:/gal解包/06_测试软件输出/集成测试_Softpal_独立提取';
const assets=fs.readFileSync(path.join(project,'assets.jsonl'),'utf8').trim().split(/\r?\n/).map(s=>JSON.parse(s)).filter(a=>/\.pgd$/i.test(a.name));
const infos=assets.map(a=>{const fd=fs.openSync(a.rawPath,'r'),b=Buffer.alloc(64);fs.readSync(fd,b,0,64,0);fs.closeSync(fd);let h;
if(b.subarray(0,4).equals(Buffer.from([71,69,32,0])))h={type:'GE',x:b.readInt32LE(4),y:b.readInt32LE(8),w:b.readUInt32LE(12),h:b.readUInt32LE(16),u:b.readUInt32LE(20),v:b.readUInt32LE(24),mode:b.readUInt16LE(28),unpacked:b.readUInt32LE(32),packed:b.readUInt32LE(36)};
else if(b.subarray(0,4).toString()==='PGD3')h={type:'PGD3',x:b.readUInt16LE(4),y:b.readUInt16LE(6),w:b.readUInt16LE(8),h:b.readUInt16LE(10),bpp:b.readUInt16LE(12),base:b.subarray(14,48).toString('ascii').split('\0')[0],unpacked:b.readUInt32LE(48),packed:b.readUInt32LE(52)};
else h={type:b.subarray(0,4).toString('hex')};return {...a,...h};});
const byName=new Map();for(const a of infos){const key=a.name.toLowerCase();if(!byName.has(key))byName.set(key,[]);byName.get(key).push(a);}
let stats={total:infos.length,types:{},modes:{},bpps:{},crossPackage:0,ambiguous:0,basesWithOffsets:0,regionOutsideDirect:0,regionOutsideSubtract:0,packedLengthMismatch:0,samples:[]};
for(const a of infos){stats.types[a.type]=(stats.types[a.type]||0)+1;if(a.type==='GE'){stats.modes[a.mode]=(stats.modes[a.mode]||0)+1;}
if(a.type==='PGD3'){stats.bpps[a.bpp]=(stats.bpps[a.bpp]||0)+1;let bases=byName.get(a.base.toLowerCase())||[],same=bases.filter(b=>b.package===a.package);if(same.length)bases=same;else stats.crossPackage++;if(bases.length!==1){stats.ambiguous++;continue;}const b=bases[0];if(b.x||b.y)stats.basesWithOffsets++;if(a.x+a.w>b.w||a.y+a.h>b.h)stats.regionOutsideDirect++;if(a.x-b.x<0||a.y-b.y<0||a.x-b.x+a.w>b.w||a.y-b.y+a.h>b.h)stats.regionOutsideSubtract++;if(stats.samples.length<4)stats.samples.push({package:a.package,name:a.name,...a,baseInfo:{name:b.name,x:b.x,y:b.y,w:b.w,h:b.h}});}
const header=a.type==='GE'?40:56;if(a.packed!==fs.statSync(a.rawPath).size-header)stats.packedLengthMismatch++;}
const target=path.join(root,'artifacts/0.2.0_PGD研究');fs.mkdirSync(target,{recursive:true});fs.writeFileSync(path.join(target,'样本分布.json'),JSON.stringify(stats,null,2));fs.writeFileSync(path.join(target,'PGD元数据.jsonl'),infos.map(a=>JSON.stringify(a)).join('\n'));delete stats.samples;process.stdout.write(JSON.stringify(stats));
