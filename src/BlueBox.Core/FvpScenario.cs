using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace BlueBox.Core;

internal static class FvpScenario
{
    private sealed record Layer(string Source,Dictionary<int,string> Map);
    private static byte[] Source(AssetRecord asset,string root){
        if(!SafeFiles.Within(asset.RawPath,root) || new FileInfo(asset.RawPath).Length>64*1024*1024 ||
           SafeFiles.HashFile(asset.RawPath)!=asset.Sha256)throw new IOException("脚本来源或哈希无法确认");
        return File.ReadAllBytes(asset.RawPath);
    }
    private static Layer Patch(byte[] b,string source){
        int Int(byte[] data,int off)=>BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(off));
        FvpCode.Need(b.Length>16 && Int(b,0)==0 && Int(b,12)==b.Length-16 && Int(b,8) is >=4 and <=67108864);
        using var z=new ZLibStream(new MemoryStream(b,16,b.Length-16),CompressionMode.Decompress);
        var raw=new byte[Int(b,8)];z.ReadExactly(raw);FvpCode.Need(z.ReadByte()==-1);
        int count=Int(raw,0),at=4;FvpCode.Need(count>0 && count<=(raw.Length-4)/6);
        var gbk=Encoding.GetEncoding(936,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
        var map=new Dictionary<int,string>();
        for(int i=0;i<count;i++){
            FvpCode.Need(at<=raw.Length-6);int offset=Int(raw,at),len=BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(at+4));at+=6;
            FvpCode.Need(len<=raw.Length-at && (len==0||raw[at+len-1]==0 && Array.IndexOf(raw,(byte)0,at,len)==at+len-1));
            FvpCode.Need(map.TryAdd(offset,len<=1?"":gbk.GetString(raw,at,len-1)));at+=len;
        }
        FvpCode.Need(at==raw.Length);return new(source,map);
    }

    private static HashSet<int> TestScenes(FvpCode vm){
        var total=new Dictionary<int,int>();var tests=new Dictionary<int,int>();
        foreach(var f in vm.Functions.Keys){
            var a=vm.Code;List<string> labels=[];int builder=-1,last=-100;
            foreach(int i in vm.Body(f)){
                if(vm.Match(i,14,8,8,2)){
                    if(i!=last+4 || a[i+3].V!=builder)labels.Clear();
                    labels.Add(a[i].Text!);last=i;builder=a[i+3].V;
                }
                if(a[i].Op!=2)continue;
                int target=a[i].V;total[target]=total.GetValueOrDefault(target)+1;
                if(i-last>96||labels.Count<2||!vm.Match(i-4,15,12,34,7,2))continue;
                int n=a[i-3].V;
                if(n>=1 && n<=labels.Count && labels[n-1] is "制作テスト" or "テスト" or "Debug" or "Test")
                    tests[target]=tests.GetValueOrDefault(target)+1;
            }
        }
        return tests.Where(p=>total[p.Key]==p.Value).Select(p=>p.Key).ToHashSet();
    }

    internal static void Run(ProjectSession project,TextParsingReport report,CancellationToken token){
        report.Mode="FVP HCB 显示、回看语音、地址补丁";var lines=new List<DialogueLine>();var audit=new List<object>();
        var pendingVariants=new List<object>();var resolvedVariants=new List<object>();var traceCases=new List<object>();var alternateIds=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var voices=project.Assets.Where(a=>a.Category=="语音" && a.ArchiveIndex.HasValue).ToLookup(a=>Path.GetFileNameWithoutExtension(a.Name),StringComparer.OrdinalIgnoreCase);
        var scripts=project.Assets.Where(a=>a.Category=="剧情脚本"&&a.Name.EndsWith(".hcb",StringComparison.OrdinalIgnoreCase)).ToArray();
        var patches=new List<Layer>();
        foreach(var a in project.Assets.Where(a=>a.Category=="补丁脚本")){
            try{patches.Add(Patch(Source(a,project.Root),a.Package));}
            catch(Exception e) when(e is IOException or InvalidDataException or ArgumentException){report.Pending.Add(a.Package+"：补丁记录待核 · "+e.Message);}
        }
        var parsed=new List<(AssetRecord Asset,FvpCode Vm)>();
        foreach(var a in scripts){
            report.ScriptFiles++;try{parsed.Add((a,new FvpCode(Source(a,project.Root),token)));}
            catch(Exception e) when(e is IOException or InvalidDataException or ArgumentException){report.FailedScripts++;report.Pending.Add(a.Package+"：待核 · "+e.Message);}
        }
        var assigned=new Dictionary<FvpCode,List<Layer>>();
        foreach(var patch in patches){
            var matches=parsed.Where(p=>patch.Map.Keys.All(p.Vm.Literals.Contains)).ToArray();
            if(matches.Length==1 && patch.Map.Count>=2 && parsed.Count==scripts.Length){
                var vm=matches[0].Vm;if(!assigned.ContainsKey(vm))assigned[vm]=[];assigned[vm].Add(patch);
            }else report.Pending.Add(patch.Source+"：补丁偏移无法唯一对应完整脚本");
        }
        foreach(var (asset,vm) in parsed){
            var code=vm.Code;var profiles=vm.Displays();var roles=TestScenes(vm);var layers=assigned.GetValueOrDefault(vm)??[];
            var widths=profiles.ToDictionary(x=>x.Key,x=>vm.VoiceDigits(x.Value));var trace=new FvpCueTrace(vm,profiles.Keys.ToHashSet());
            var binary=profiles.ToDictionary(p=>p.Key,p=>vm.BinaryPlaybackOffset(p.Value));var altTracks=new List<object>();var setters=vm.NameSetters();
            var layerAssets=project.Assets.Where(a=>a.Category=="补丁脚本" && layers.Any(l=>l.Source==a.Package)).ToList();
            var context=FvpPatchContext.Resolve(project.Document.SourceRoot,asset,layerAssets);
            var scenes=new HashSet<int>();int local=0,numbered=0;var sameOffset=new HashSet<int>();
            foreach(var fn in vm.Functions.Keys){
                foreach(int i in vm.Body(fn)){
                    if((i&8191)==0)token.ThrowIfCancellationRequested();
                    if(code[i].Op!=2 || !profiles.TryGetValue(code[i].V,out var profile) || i<6 || code[i-5].Op!=14 ||
                        !Enumerable.Range(i-4,4).All(j=>code[j].Op is 8 or 9 or 10 or 11 or 12) ||
                        Enumerable.Range(i-4,5).Any(j=>vm.BranchTargets.Contains(code[j].Offset)))continue;
                    int start=i-5,offset=code[start].Offset+2;var text=code[start].Text!;
                    if(string.IsNullOrWhiteSpace(text))continue;
                    var row=new DialogueLine{Id=asset.Id+"#"+offset.ToString("X8"),TextId=++local,SourceLine=local,ScriptOffset=offset,Original=text,
                        SourceScript=asset.Id,SourceScope="HCB/"+fn.ToString("X8"),NativeSection="场景 0x"+fn.ToString("X"),Kind=roles.Contains(fn)?"test-text":"script-text",VoiceStatus="no-direct-reference"};
                    foreach(var set in layers.Where(l=>l.Map.TryGetValue(offset,out var t)&&!string.IsNullOrWhiteSpace(t)).GroupBy(l=>l.Map[offset],StringComparer.Ordinal)){
                        row.PatchReadings??=[];row.PatchReadings.Add(new(set.Key,"",string.Join(" + ",set.Select(l=>l.Source)),"HCB 0x"+offset.ToString("X"),local,"补丁记录精确命中此显示指令的原文字节地址"));
                    }
                    if(context!=null){
                        var active=layers.Single(l=>l.Source==context.Source);
                        if(row.PatchReadings?.Count>1)resolvedVariants.Add(new{script=asset.Package,offset,context,variants=row.PatchReadings});
                        row.PatchReadings=active.Map.TryGetValue(offset,out var current)&&!string.IsNullOrWhiteSpace(current)
                            ?[new(current,"",active.Source,"HCB 0x"+offset.ToString("X"),local,context.Context+"，"+context.Loader+" 按此地址读取 "+active.Source)]:null;
                    }else if(row.PatchReadings?.Count>1){pendingVariants.Add(new{script=asset.Package,offset,reason="同址多个版本译文不同，生效版本待核",variants=row.PatchReadings});row.PatchReadings=null;}
                    int prev=start-1;
                    if(code[prev].Op==2 && !vm.BranchTargets.Contains(code[start].Offset))row.Speaker=vm.Speaker(prev,setters);
                    if(widths[code[i].V] is >0 and <=9 && trace.Before(start,fn,profile.VoiceGlobal) is {} cue){
                        int number=cue.Number;prev=cue.Call;
                        if(cue.Intervening>0){
                            string name=number.ToString("D"+widths[code[i].V]);
                            var hits=voices[name].ToArray();
                            traceCases.Add(new{script=asset.Package,offset,setup=code[prev].Offset,voice=name,cue.Intervening,cue.Confirmed,cue.Reason,matches=hits.Length});
                            if(!cue.Confirmed && hits.Length==1){
                                row.ScriptVoiceCandidateId=hits[0].Id;row.VoiceCandidatePath=hits[0].RawPath;
                                row.VoiceStatus="effect-candidate";row.VoiceName=name;row.VoiceEvidence=cue.Reason;
                            }
                        }
                        if(cue.Confirmed){
                            numbered++;int width=widths[code[i].V];string basename=number.ToString("D"+width);
                            if(binary[code[i].V] && number<int.MaxValue){
                                string alternate=(number+1).ToString("D"+width);
                                if(voices[alternate].Any()){
                                    var ids=voices[alternate].Select(a=>a.Id).ToArray();altTracks.Add(new{offset,basename,alternate,sources=ids});
                                    if(ids.Length==1)alternateIds.Add(ids[0]);
                                }
                            }
                            row.VoiceName=basename;var candidates=voices[basename].ToArray();
                            if(candidates.Length==1){
                                row.VoiceStatus="history-reference";row.VoicePaths=[candidates[0].RawPath];
                                row.VoiceEvidence=$"HCB 0x{code[prev].Offset:X} 写入回看语音编号，经 {cue.Intervening} 个中间调用到达显示指令；voice/{basename} 唯一。实播另受角色设置影响。";
                            }else row.VoiceStatus=candidates.Length>1?"ambiguous-reference":"missing-reference";
                        }
                    }
                    scenes.Add(fn);lines.Add(row);sameOffset.Add(offset);
                }
            }
            var edges=new List<object>();var sections=new List<object>();
            foreach(var fn in vm.Functions.Keys){
                foreach(int j in vm.Body(fn).Where(j=>code[j].Op==2 && scenes.Contains(code[j].V)))edges.Add(new{caller=fn,at=code[j].Offset,scene=code[j].V});
                if(scenes.Contains(fn))sections.Add(new{function=fn,testOnly=roles.Contains(fn),jumps=vm.Body(fn).Where(j=>code[j].Op is 6 or 7).Select(j=>new{at=code[j].Offset,target=code[j].V,conditional=code[j].Op==7}).ToArray()});
            }
            audit.Add(new{asset.Package,patchLaunchContext=context,vm.Entry,instructions=code.Count,functions=vm.Functions.Count,literals=vm.Literals.Count,displayWrappers=profiles.Keys,local,numbered,
                layers=layers.Select(l=>new{l.Source,records=l.Map.Count,nonempty=l.Map.Values.Count(v=>v.Length>0),displayOffsets=l.Map.Keys.Count(sameOffset.Contains)}),sections,edges,conditionalVoiceAlternates=altTracks});
            report.LiteralStrings+=vm.Literals.Count;if(profiles.Count>0)report.ParsedScripts++;else report.Pending.Add(asset.Package+"：未能证明显示调用链");
        }
        ScenarioText.Save(project,lines);report.DisplayFragments=lines.Count;report.VoiceBindings=lines.Count(l=>l.VoicePaths.Count>0);
        report.UnresolvedReferences=lines.Count(l=>l.VoiceStatus is "missing-reference" or "ambiguous-reference");
        report.State=lines.Count>0?"partial":"unavailable";project.Document.TextSupport=report.State;project.Document.VoiceSupport=report.VoiceBindings>0?"partial":"unavailable";
        project.Document.TextStatus=$"{lines.Count(l=>l.IsStoryText):N0} 段场景文案，{report.VoiceBindings:N0} 条回看配音";
        report.Pending.Add("按各场景的显示指令顺序展示。条件分支、未给出编号的行和玩家设置决定的替代语音保留待核。");
        var historyPaths=lines.SelectMany(l=>l.VoicePaths).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pendingTracks=voices.SelectMany(g=>g).Where(a=>!historyPaths.Contains(a.RawPath) && !alternateIds.Contains(a.Id)).ToArray();
        var silentTracks=new List<object>();
        foreach(var track in pendingTracks){
            token.ThrowIfCancellationRequested();
            if(FvpSilentVoice.Samples(project.Root,track,token) is long samples)silentTracks.Add(new{track.Id,track.OriginalName,samples,reason="完整音轨所有声道均为数字零，用途待核"});
        }
        DataJson.Save(Path.Combine(project.Root,"诊断","FVP剧情与补丁.json"),new{scripts=audit,conflictingTranslations=pendingVariants,resolvedTranslations=resolvedVariants,
            interveningCues=traceCases,silentTracks,pendingTracks=pendingTracks.Select(a=>new{a.Id,a.Package,a.OriginalName,a.ArchiveIndex,a.Sha256}),report.Pending});
    }
}
