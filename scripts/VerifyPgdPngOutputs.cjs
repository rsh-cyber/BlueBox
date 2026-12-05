const fs=require('fs'),path=require('path'),zlib=require('zlib'),crypto=require('crypto');
const root='D:/gal解包/05_独立产品/蓝匣',project='D:/gal解包/06_测试软件输出/集成测试_Softpal_独立提取',base=path.join(root,'artifacts/0.2.0_PGD研究');
const lines=file=>fs.readFileSync(file,'utf8').trim().split(/\r?\n/).filter(Boolean).flatMap((s,i,all)=>{try{return[JSON.parse(s)];}catch(e){if(i===all.length-1)return[];throw e;}});
const expected=new Map(lines(path.join(base,'全量像素对照/逐像素验证.jsonl')).map(a=>[a.id??a.Id,a]));
const assets=lines(path.join(project,'assets.jsonl')).filter(a=>/\.pgd$/i.test(a.name));
const checkpoints=new Map(lines(path.join(project,'诊断/PGD转换记录.jsonl')).map(a=>[a.id,a]));
const out=path.join(base,'PNG输出验证');fs.mkdirSync(out,{recursive:true});const logPath=path.join(out,'逐项验证.jsonl');
const previous=new Map(fs.existsSync(logPath)?lines(logPath).filter(a=>a.passed).map(a=>[a.id,a]):[]);
const log=fs.openSync(logPath,'w'),sha=b=>crypto.createHash('sha256').update(b).digest('hex').toUpperCase();
let passed=0,failed=0,pending=0,reusedVerified=0,bytes=0,rawChecked=0;
for(let index=0;index<assets.length;index++){const a=assets[index],checkpoint=checkpoints.get(a.id);
 if(!checkpoint?.success){pending++;fs.writeSync(log,JSON.stringify({id:a.id,pending:true})+'\n');continue;}
 try{
 const original=fs.readFileSync(a.rawPath),rawSha=sha(original);if(rawSha!==a.sha256)throw Error('Raw PGD changed');rawChecked++;
 const pngPath=a.previewPath||path.join(project,'PNG',a.package,a.name.replace(/\.pgd$/i,'.png'));
 const png=fs.readFileSync(pngPath),pngSha=sha(png);bytes+=png.length;
 if(pngSha!==checkpoint.pngSha256)throw Error('PNG SHA mismatch');
 const reference=expected.get(a.id),old=previous.get(a.id);if(!reference?.passed)throw Error('Missing independent pixel reference');
 if(old&&old.pngSha256===pngSha&&old.rawSha256===rawSha&&old.pixelSha256===reference.pixelSha256){passed++;reusedVerified++;fs.writeSync(log,JSON.stringify(old)+'\n');continue;}
 if(!png.subarray(0,8).equals(Buffer.from([137,80,78,71,13,10,26,10])))throw Error('PNG signature');
 let at=8,w=0,h=0,idats=[],ended=false;
 while(at<png.length){const len=png.readUInt32BE(at),type=png.toString('ascii',at+4,at+8);if(len>png.length-at-12)throw Error('Chunk bounds');
 if(type==='IHDR'){w=png.readUInt32BE(at+8);h=png.readUInt32BE(at+12);if(png[at+16]!==8||png[at+17]!==6||png[at+20]!==0)throw Error('Unsupported PNG layout');}
 if(type==='IDAT')idats.push(png.subarray(at+8,at+8+len));if(type==='IEND')ended=true;at+=12+len;}
 if(!ended||w!==checkpoint.width||h!==checkpoint.height)throw Error('PNG dimensions');
 const filtered=zlib.inflateSync(Buffer.concat(idats)),stride=w*4;if(filtered.length!==(stride+1)*h)throw Error('Scanline length');
 const pixels=Buffer.allocUnsafe(w*h*4);
 for(let y=0;y<h;y++){const line=y*(stride+1),dest=y*stride;if(filtered[line]!==1)throw Error('Unexpected PNG filter');for(let i=0;i<stride;i++)pixels[dest+i]=(filtered[line+1+i]+(i>=4?pixels[dest+i-4]:0))&255;}
 for(let i=0;i<pixels.length;i+=4){const red=pixels[i];pixels[i]=pixels[i+2];pixels[i+2]=red;}
 const pixelSha=sha(pixels);if(pixelSha!==reference.pixelSha256)throw Error('PNG pixels differ from independently verified reference');
 passed++;fs.writeSync(log,JSON.stringify({id:a.id,passed:true,pngSha256:pngSha,rawSha256:rawSha,pixelSha256:pixelSha})+'\n');
 }catch(e){failed++;fs.writeSync(log,JSON.stringify({id:a.id,passed:false,error:e.message})+'\n');if(failed<=10)process.stdout.write('FAIL '+a.id+' '+e.message+'\n');}
 if((index+1)%100===0)process.stdout.write('PNG verify '+(index+1)+'/'+assets.length+' failed='+failed+'\n');
}
fs.closeSync(log);const result={total:assets.length,passed,failed,pending,reusedVerified,rawChecked,pngBytes:bytes};
fs.writeFileSync(path.join(out,'验证摘要.json'),JSON.stringify(result,null,2));process.stdout.write(JSON.stringify(result));
process.exitCode=failed||pending&&!process.argv.includes('--allow-pending')?1:0;
