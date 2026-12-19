using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal sealed class CrossEntranceVoiceIndex
{
    internal const int Revision=2;
    private const int DefaultProbeBudget=2;
    private static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;
    private readonly ProjectSession project;
    private readonly ILookup<string,AssetRecord> scripts,audioByLeaf,assetsByPath;
    private readonly ILookup<string,string> unextractedAudio;
    private readonly Dictionary<AssetRecord,bool> scriptChecks=[];
    private readonly Dictionary<AssetRecord,string?> mediaChecks=[];
    private readonly CancellationToken token;
    private readonly int budget;

    private sealed record Query(DialogueLine Row,AssetRecord? Script,AssetRecord? Provider,AssetRecord[] Pool,AssetRecord[] Exact,string? Block);
    private sealed record Attempt(string Asset,string? Digest,bool Cached);
    private sealed record Decision(string Status,string Reason,List<Attempt> Attempts,string[] Sources,string? VoicePath=null);
    private static string Key(string path)=>path.Replace('\\','/');
    private static readonly string[] AudioExtensions=[".ogg",".opus",".wav",".flac",".mp3",".m4a"];
    private static string Stem(string value){
        value=Key(value);
        foreach(string ext in AudioExtensions)if(value.EndsWith(ext,StringComparison.OrdinalIgnoreCase))return value[..^ext.Length];
        return value;
    }
    private static bool Literal(string value)=>value.Length is >0 and <=512 && !Path.IsPathRooted(value) &&
        value.IndexOfAny(['*','?','&','%','|',':','\0','、'])<0 && !value.Any(char.IsControl) &&
        !Key(value).Split('/').Any(p=>p is "" or "." or "..");
    private static IEnumerable<string> Aliases(AssetRecord a)=>new[]{Key(a.Id),Key(a.Name),Key(a.Package)+"/"+Key(a.Name)}
        .Concat(string.IsNullOrEmpty(a.OriginalName)?[]:[Key(a.OriginalName)]).Distinct(Names);
    private static string InnerName(string id){
        int i=id.IndexOf(".xp3/",StringComparison.OrdinalIgnoreCase);
        return i>=0?id[(i+5)..]:id;
    }
    private static bool ListedAs(string name,string reference)=>Names.Equals(Key(name),Key(reference)) ||
        (Path.GetExtension(reference).Length==0 && Names.Equals(Stem(name),Key(reference)));

    private CrossEntranceVoiceIndex(ProjectSession project,CancellationToken token){
        this.project=project;this.token=token;
        budget=AppContext.GetData("BlueBox.VoiceBudget") is int configuredBudget?configuredBudget:DefaultProbeBudget;
        scripts=project.Assets.Where(a=>a.Kind is not ("audio" or "image" or "video"))
            .SelectMany(a=>new[]{a.Id,a.Name,a.Package}.Select(Key).Distinct(Names).Select(k=>(k,a))).ToLookup(v=>v.k,v=>v.a,Names);
        var audio=project.Assets.Where(a=>a.Kind=="audio" && !DiscImages.IsAudioTrack(a)).ToList();
        assetsByPath=audio.ToLookup(a=>a.RawPath,Names);
        audioByLeaf=audio.SelectMany(a=>Aliases(a).Select(v=>Path.GetFileName(Stem(v))).Distinct(Names).Select(k=>(k,a))).ToLookup(v=>v.k,v=>v.a,Names);
        var exported=audio.Select(a=>Key(a.Id)).ToHashSet(Names);
        unextractedAudio=project.Document.IndexedVoiceNames.Select(Key).Where(k=>!exported.Contains(k)).Distinct(Names)
            .ToLookup(k=>Path.GetFileName(Stem(k)),Names);
    }
    private AssetRecord? Script(string key){
        var group=scripts[Key(key)];
        var exact=group.Where(a=>Names.Equals(Key(a.Id),Key(key))).Take(2).ToArray();
        var hits=exact.Length>0?exact:group.Take(2).ToArray();
        return hits.Length==1?hits[0]:null;
    }
    private string Engine(AssetRecord? a)=>a?.EntranceEngine??project.Document.Engine;
    private static bool ExplicitSource(AssetRecord a,string reference)=>ListedAs(a.Id,reference) || ListedAs(Key(a.Package)+"/"+Key(a.Name),reference);
    private bool Complete(string operation,AssetRecord[] exact){
        var coverage=project.Document.PackageCoverage.Where(c=>!c.Temporary && c.Incomplete);
        return !coverage.Any(c=>operation switch{
            "SPT VOICE"=>c.Source.EndsWith(".vpk",StringComparison.OrdinalIgnoreCase),
            "KAG voice" or "KAG call/playse" or "PSB voice"=>c.Source.EndsWith(".xp3",StringComparison.OrdinalIgnoreCase),
            _=>exact.Any(a=>Names.Equals(Key(a.Package),Key(c.Source))) || c.Source.EndsWith(".ovk",StringComparison.OrdinalIgnoreCase) ||
                c.Source.EndsWith(".nwk",StringComparison.OrdinalIgnoreCase) || c.Source.EndsWith(".arc",StringComparison.OrdinalIgnoreCase)
        });
    }
    private Query Prepare(DialogueLine row){
        var call=row.VoiceCall!;
        var provider=Script(call.Script);
        var source=Script(row.SourceScript) ?? (row.ScriptCall==null?provider:null);
        var reference=Key(call.Reference);
        if(source==null || provider==null || !Literal(reference) || !Names.Equals(reference,Key(row.VoiceName)))
            return new(row,source,provider,[],[],"脚本来源或静态引用不能唯一定位");
        string leaf=Path.GetFileName(Stem(reference));
        var pool=audioByLeaf[leaf].Where(a=>Names.Equals(Engine(a),Engine(provider)) || ExplicitSource(a,reference))
            .Where(a=>call.Operation!="SPT VOICE" || a.Category=="语音" || ExplicitSource(a,reference))
            .Distinct().ToArray();
        bool qualified=reference.Contains('/');
        bool Hit(AssetRecord a)=>qualified?Aliases(a).Any(k=>ListedAs(k,reference)):
            Aliases(a).Any(k=>ListedAs(Path.GetFileName(k),reference));
        var exact=pool.Where(Hit).OrderBy(a=>a.Id,StringComparer.Ordinal).ToArray();
        var sorted=pool.OrderByDescending(Hit).ThenBy(a=>a.Id,StringComparer.Ordinal).ToArray();
        // A filename in another directory is searchable diagnostic evidence for a qualified call.
        // It can never be accepted as the source named by that call.
        bool unread=unextractedAudio[leaf].Any(id=>qualified?ListedAs(InnerName(id),reference)||ListedAs(id,reference):ListedAs(Path.GetFileName(id),reference));
        string? blocker=!Complete(call.Operation,exact) || unread?"相关封包或同名目录条目尚未完整核验":null;
        return new(row,source,provider,sorted,exact,blocker);
    }
    private bool VerifiedScript(AssetRecord a){
        if(scriptChecks.TryGetValue(a,out bool value))return value;
        try{
            ProjectOrganizer.CheckPath(project.Root,a.RawPath);
            value=a.Sha256.Length==64 && File.Exists(a.RawPath) && Names.Equals(a.Sha256,SafeFiles.HashFile(a.RawPath));
        }catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException){value=false;}
        return scriptChecks[a]=value;
    }
    private Attempt Probe(AssetRecord a){
        if(mediaChecks.TryGetValue(a,out var hash))return new(a.Id,hash,true);
        try{
            token.ThrowIfCancellationRequested();ProjectOrganizer.CheckPath(project.Root,a.RawPath);
            using var stream=File.OpenRead(a.RawPath);
            if(a.Sha256.Length==64 && (a.DecodedSize<=0 || a.DecodedSize==stream.Length) && AudioProof.HasSupportedHeader(stream)){
                stream.Position=0;var digest=AudioProof.MediaDigest(stream,token);
                if(Names.Equals(a.Sha256,digest))hash=digest;
            }
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException){hash=null;}
        mediaChecks[a]=hash;return new(a.Id,hash,false);
    }
    private Decision Check(Query q){
        var attempts=new List<Attempt>();
        Decision Pending(string why)=>new("pending",why,attempts,[]);
        if(q.Block!=null)return Pending(q.Block);
        if(q.Script==null || q.Provider==null || !VerifiedScript(q.Script) || !VerifiedScript(q.Provider))return Pending("脚本或跨入口提供方的文件指纹不符");
        if(q.Row.DisplayPage is { } page && page.Macros.Any(d=>Script(d.Script) is not { } owner || !VerifiedScript(owner)))
            return Pending("页内宏的来源尚未通过指纹复核");
        if(q.Pool.Length==0)return Pending("已索引来源中未找到该静态标识");
        foreach(var asset in q.Pool.Take(budget)){token.ThrowIfCancellationRequested();attempts.Add(Probe(asset));}
        if(q.Exact.Length==0)return Pending("同名文件未满足脚本给出的完整路径");
        var byId=attempts.ToLookup(a=>a.Asset,Names);
        if(q.Exact.Any(a=>byId[a.Id].Count()!=1))return Pending("试读预算内尚未覆盖全部符合静态引用的来源");
        if(q.Exact.Any(a=>byId[a.Id].Single().Digest==null))return Pending("候选音频未通过内容结构或指纹检查");
        if(q.Exact.Select(a=>byId[a.Id].Single().Digest).Distinct(Names).Skip(1).Any())return Pending("相同标识对应不同声音，缺少生效来源证据");
        var sources=q.Exact.Select(a=>a.Id).ToArray();
        string reason=sources.Length>1?"同一静态引用的全部来源已独立核验，音频内容相同，物理播放来源待核":"静态引用唯一命中已核验音频";
        return new("verified",reason,attempts,sources,q.Exact[0].RawPath);
    }
    private static bool Eligible(DialogueLine l)=>l.IsStoryText && l.VoiceCall!=null && l.VoicePaths.Count==0 &&
        !ScriptAudioProof.IsNativeVoice(l) &&
        l.VoiceStatus is "ambiguous-reference" or "missing-reference" or "indexed-reference" or "cross-script-pending" or "page-voice-pending";

    internal static Action? Run(ProjectSession project,TextParsingReport report,CancellationToken token){
        if(project.Document.Imported || project.Lines.Count==0 && project.Document.VoiceTraceIndexHash==null)return null;
        var index=new CrossEntranceVoiceIndex(project,token);
        return index.Build(report);
    }
    private Action Build(TextParsingReport report){
        var queries=project.Lines.Where(Eligible).Select(Prepare).ToList();
        var units=queries.GroupBy(q=>q.Row.DisplayPage?.FirstId??q.Row.Id,StringComparer.Ordinal).ToArray();
        var decisions=new Dictionary<DialogueLine,(Query Query,Decision Result)>();
        var verifiedRows=new Dictionary<DialogueLine,DialogueLine>();
        DialogueLine Bind(DialogueLine row,Decision result,bool first){
            if(result.VoicePath==null)return row;
            var verified=row.CopyForVoiceBinding();
            verified.VoiceStatus=row.DisplayPage!=null?"script-page-audio":result.Sources.Length>1?"script-equivalent-audio":"script-path";
            verified.VoicePaths=[result.VoicePath];
            verified.IndexedVoiceEntries=[..result.Sources];
            verified.VoiceEvidence+=" · "+result.Reason+" · "+string.Join("、",result.Sources);
            if(first)verified.VoiceEvidence=verified.VoiceEvidence.TrimStart(' ','·');
            verifiedRows.Add(row,verified);
            return verified;
        }
        foreach(var unit in units){
            token.ThrowIfCancellationRequested();var q=unit.First();var result=Check(q);
            decisions[Bind(q.Row,result,true)]=(q,result);
            foreach(var sibling in unit.Skip(1)){
                // Page siblings have the identical call and candidate universe. Share the one trial budget.
                if(sibling.Row.VoiceCall!=q.Row.VoiceCall || !sibling.Pool.SequenceEqual(q.Pool) || sibling.Block!=q.Block){
                    decisions[sibling.Row]=(sibling,new("pending","同页语音来源不一致",[],[]));continue;
                }
                decisions[Bind(sibling.Row,result,false)]=(sibling,result with{Attempts=[],Reason=result.Reason+"（复用同页核验 "+q.Row.Id+"）"});
            }
        }
        int added=verifiedRows.Count;
        if(added>0)ScenarioText.Save(project,project.Lines.Select(row=>verifiedRows.GetValueOrDefault(row,row)).ToList());
        string hash=WriteSnapshot(decisions);
        int probes=decisions.Values.Sum(v=>v.Result.Attempts.Count);
        var summary=new{revision=Revision,project.Document.ProjectId,dialogue=project.Document.DialogueHash,index=hash,
            policy="rules",appliedPolicy="rules",budget,
            messages=project.Lines.Count,unknownWithoutStaticCue=project.Lines.Count(l=>l.IsStoryText && l.VoiceCall==null && l.VoicePaths.Count==0),
            nativeOrPreviousLinks=project.Lines.Count(l=>l.VoicePaths.Count>0)-added,
            investigated=queries.Count,added,pending=queries.Count-added,probes,physicalReads=mediaChecks.Count};
        string summaryPath=SafeFiles.CheckProjectPath(project.Root,Path.Combine(project.Root,"诊断","逐句语音复核.json"));
        project.Document.VoiceTraceIndexHash=hash;project.Document.VoiceTraceRevision=Revision;
        report.VoiceBindings=project.Lines.Count(l=>l.VoicePaths.Count>0);
        report.UnresolvedReferences=project.Lines.Count(l=>l.VoiceStatus is "missing-reference" or "ambiguous-reference" or "dynamic-reference" or "effect-candidate" or "cross-script-pending");
        if(added>0)project.Document.VoiceSupport="partial";
        if(added>0)project.Document.TextStatus+=$"，跨入口核验新增 {added:N0} 条配音";
        return () => DataJson.Save(summaryPath,summary);
    }

    private string WriteSnapshot(Dictionary<DialogueLine,(Query Query,Decision Result)> decisions){
        string dir=SafeFiles.CheckProjectPath(project.Root,Path.Combine(project.Root,"诊断","逐句语音索引"));
        Directory.CreateDirectory(dir);
        string temporary=Path.Combine(dir,Guid.NewGuid().ToString("N")+".tmp");
        try{
            using(var file=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using(var output=new StreamWriter(file,new UTF8Encoding(false))){
                void Write(object value)=>output.WriteLine(JsonSerializer.Serialize(value,DataJson.LineOptions));
                Write(new{record="index",revision=Revision,project.Document.ProjectId,dialogue=project.Document.DialogueHash});
                foreach(var group in project.Lines.GroupBy(l=>l.SourceScript,Names)){
                    token.ThrowIfCancellationRequested();var owner=Script(group.Key);
                    var edges=group.SelectMany(l=>l.PatchReadings??[]).Where(p=>!Names.Equals(p.Script,group.Key)).Select(p=>p.Script).Distinct(Names).ToArray();
                    Write(new{record="script",key=group.Key,asset=owner?.Id,package=owner?.Package,engine=Engine(owner),sha256=owner?.Sha256,
                        messages=group.Count(),translationSources=edges,calledScripts=group.Select(l=>l.ScriptCall?.Target).OfType<string>().Distinct(Names)});
                    foreach(var row in group){
                        token.ThrowIfCancellationRequested();decisions.TryGetValue(row,out var e);
                        Write(new{record="message",row.Id,script=group.Key,row.SourceScope,row.SourceLine,row.ScriptOffset,row.TextId,row.KagLabel,
                            row.Speaker,row.VoiceName,call=row.VoiceCall,edge=row.ScriptCall,page=row.DisplayPage,nativeStatus=row.VoiceStatus,
                            status=e.Result?.Status??(row.VoicePaths.Count>0?"native-linked":"pending"),
                            reason=e.Result?.Reason??row.VoiceEvidence??(row.ScriptCall!=null?"调用目标缺少唯一可核验的语音命令":"缺少可验证的逐句引用"),
                            candidates=e.Query?.Pool.Select(a=>a.Id),probes=e.Result?.Attempts,
                            indexedOnly=row.VoicePaths.Count==0 && row.IndexedVoiceEntries.Count>0?row.IndexedVoiceEntries:null,
                            sources=e.Result?.Sources??row.VoicePaths.SelectMany(p=>assetsByPath[p]).Select(a=>a.Id)
                                .Concat(row.VoicePaths.Count>0?row.IndexedVoiceEntries:[]).Distinct(Names).ToArray(),
                            translations=row.PatchOnly?null:row.PatchReadings?.Select(t=>new{t.Script,t.Location,t.Line,t.Evidence})});
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            string hash=SafeFiles.HashFile(temporary);string path=Path.Combine(dir,hash+".jsonl");ProjectOrganizer.CheckPath(project.Root,path);
            if(File.Exists(path)){if(!Names.Equals(SafeFiles.HashFile(path),hash))throw new IOException("已有逐句索引与内容指纹不符");}
            else File.Move(temporary,path);
            return hash;
        }finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
}
