const fs=require('fs'),path=require('path'),crypto=require('crypto');
const product='D:/gal解包/05_独立产品/蓝匣';
const soft='D:/gal解包/06_测试软件输出/集成测试_Softpal_独立提取';
const bruns='D:/gal解包/06_测试软件输出/集成测试_Bruns_独立提取';
const read=p=>JSON.parse(fs.readFileSync(p,'utf8').replace(/^\uFEFF/,''));
const rows=p=>fs.readFileSync(p,'utf8').trim().split(/\r?\n/).filter(Boolean).map(JSON.parse);
const norm=p=>p.replaceAll('\\','/').toLowerCase();
const results=[];
async function hash(file){const h=crypto.createHash('sha256');for await(const block of fs.createReadStream(file,{highWaterMark:1024*1024}))h.update(block);return h.digest('hex').toUpperCase();}
async function auditSoftpal(){
 const document=read(path.join(soft,'bluebox.project.json')),assets=rows(path.join(soft,'assets.jsonl'));
 const reference=new Map(rows('D:/gal解包/02_分析记录/05_ディメンション凸ラバース/资源索引_含分类.jsonl').map(r=>[norm(r.package+'/'+r.name),r.rawSha256]));
 let equal=0,outputVerified=0,sourceVerified=0;
 for(const a of assets){if(reference.get(norm(a.id))===a.sha256)equal++;if(await hash(a.rawPath)===a.sha256)outputVerified++;}
 for(const [file,sha] of Object.entries(document.sourceFingerprints))if(await hash(file)===sha)sourceVerified++;
 const lines=rows(path.join(soft,'文本/台词与原语音.jsonl'));
 const legacy=rows('D:/gal解包/03_解包结果/05_ディメンション凸ラバース/文本/日文/台词与语音关联.jsonl');
 const byId=new Map(legacy.map(r=>[r.id,r]));let textEqual=0;
 for(const l of lines){const old=byId.get(l.id);if(old&&old.original===l.original&&(old.speaker||'')===l.speaker&&(old.voiceName||'')===l.voiceName)textEqual++;}
 const passed=assets.length===30555&&equal===30555&&outputVerified===30555&&sourceVerified===17&&textEqual===39831&&document.voiceLinks===22127&&document.unresolvedCalls===22;
 results.push({name:'Softpal 完整独立提取',passed,assets:assets.length,referenceHashMatches:equal,outputHashesVerified:outputVerified,sourceFilesUnchanged:sourceVerified,textRecords:lines.length,textMatches:textEqual,voiceReferences:document.voiceLinks,unresolvedCalls:document.unresolvedCalls,pswjDecoded:false,pgdPixelDecoderImplemented:false});
 process.stdout.write('SOFTPAL_AUDIT '+JSON.stringify(results.at(-1))+'\n');
}
async function auditBruns(){
 const document=read(path.join(bruns,'bluebox.project.json')),assets=rows(path.join(bruns,'assets.jsonl'));
 const manifest='D:/gal解包/03_解包结果/03_ダストマニア/resources/manifest.jsonl';
 const reference=new Map(rows(manifest).filter(r=>r.relative&&r.target&&!r.error).map(r=>[norm(r.relative),r.target]));
 let equal=0,outputVerified=0,sourceVerified=0;
 for(const a of assets){const old=reference.get(norm(a.id));if(old&&await hash(old)===a.sha256)equal++;if(await hash(a.rawPath)===a.sha256)outputVerified++;}
 for(const [file,sha] of Object.entries(document.sourceFingerprints))if(await hash(file)===sha)sourceVerified++;
 const passed=assets.length===1665&&equal===1665&&outputVerified===1665&&sourceVerified===1665;
 results.push({name:'Bruns 完整独立提取',passed,assets:assets.length,referenceHashMatches:equal,outputHashesVerified:outputVerified,sourceFilesUnchanged:sourceVerified,detectedRoot:document.sourceRoot,bsoSemanticsImplemented:false});
 process.stdout.write('BRUNS_AUDIT '+JSON.stringify(results.at(-1))+'\n');
}
(async()=>{await auditSoftpal();await auditBruns();const summary={version:'0.1.0',oldBackendsExecuted:false,source:'Standalone app execution, exported file hashes, original input hashes, static reference result comparison',passed:results.every(r=>r.passed),results};fs.writeFileSync(path.join(product,'artifacts/真实样本集成验证.json'),JSON.stringify(summary,null,2));if(!summary.passed)process.exitCode=1;})().catch(e=>{process.stderr.write(e.stack);process.exitCode=1});
