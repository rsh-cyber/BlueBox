using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class KagScript
{
    private static class Dependencies
    {
        private sealed record Binding(string Arg,string Kind,string Proof);
        private sealed record Definition(string Package,string Name,string Site,List<Token> Body);
        private sealed class Gap(string kind,string name,string state)
        {
            public string Kind {get;}=kind;
            public string Name {get;}=name;
            public string State {get;}=state;
            public string[] MatchedSources {get;set;}=[];
            public int References {get;set;}
            public List<string> Examples {get;}=[];
        }
        private static readonly Dictionary<string,Binding[]> Native=new(StringComparer.OrdinalIgnoreCase){
            ["image"]=[new("storage","image","image.storage")], ["pimage"]=[new("storage","image","pimage.storage")],
            ["button"]=[new("graphic","image","button.graphic")], ["openvideo"]=[new("storage","video","openvideo.storage")],
            ["playbgm"]=[new("storage","audio","playbgm.storage")], ["playse"]=[new("storage","audio","playse.storage")]
        };

        private static IEnumerable<(int Line,Token Tag,bool Example)> Commands(Script s,CancellationToken token)
        {
            using var reader=new StringReader(s.Body);
            int number=0,conditional=0;string block="";bool returned=false,example=false;
            while(reader.ReadLine() is string raw){
                token.ThrowIfCancellationRequested();number++;
                string line=raw.Trim();
                if(line.Length==0 || line.Length>32768)continue;
                if(block.Length==0 && line[0]=='*'){returned=false;example=false;conditional=0;continue;}
                if(line[0]==';'){
                    if(returned && (line.Contains("サンプル") && line.Contains("実行はされない") ||
                        line.Contains("non-executed example",StringComparison.OrdinalIgnoreCase) || line.Contains("不执行的示例")))example=true;
                    continue;
                }
                foreach(var tag in Tokens(line)){
                    if(block.Length>0){if(tag.Name==block)block="";continue;}
                    if(tag.Name is "iscript" or "ignore"){block=tag.Name=="iscript"?"endscript":"endignore";continue;}
                    if(tag.Name is "if" or "macro")conditional++;
                    if(tag.Name is "endif" or "endmacro")conditional=Math.Max(0,conditional-1);
                    if(tag.Name.Length>0)yield return (number,tag,example);
                    if(!example && tag.Name.Length>0)returned=tag.Name=="return" && conditional==0 && string.IsNullOrWhiteSpace(tag.Data);
                }
            }
        }

        internal static void Audit(ProjectSession project,List<Script> scripts,List<DialogueLine> lines,CancellationToken token)
        {
            var definitions=new List<Definition>();
            foreach(var script in scripts){
                Definition? def=null;
                foreach(var (line,t,example) in Commands(script,token)){
                    if(example)continue;
                    if(t.Name=="macro")def=new(script.Asset.Package,Value(t,"name").ToLowerInvariant(),script.Asset.Id+"#"+line,[]);
                    else if(t.Name=="endmacro"){
                        if(def is {Name.Length:>0} && def.Body.Count<=512)definitions.Add(def);
                        def=null;
                    }else if(def!=null && def.Body.Count<=512 && t.Data.Length>0)def.Body.Add(t);
                }
            }
            var byName=definitions.ToLookup(d=>d.Name);
            var index=project.Assets.GroupBy(a=>a.Kind).ToDictionary(g=>g.Key,g=>new StorageIndex(g));
            var gaps=new Dictionary<string,Gap>(StringComparer.OrdinalIgnoreCase);
            var skippedExamples=new Dictionary<string,Gap>(StringComparer.OrdinalIgnoreCase);
            string[] Keys(string name){
                var path=name.Replace('\\','/');
                return new[]{path,Path.ChangeExtension(path,null)!,Path.GetFileName(path),Path.GetFileNameWithoutExtension(path)}.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }
            var rejected=new Dictionary<string,HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var failedPackages=project.Document.PackageCoverage.Where(p=>p.Attempted && p.Unexported>0).Select(p=>p.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var diagnostics=Path.Combine(project.Root,"诊断","提取模块报告.json");
            if(failedPackages.Count>0 && File.Exists(diagnostics) && new FileInfo(diagnostics).Length<32*1024*1024){
                try{
                    ProjectOrganizer.CheckPath(project.Root,diagnostics);
                    using var input=File.OpenRead(diagnostics);
                    using var json=System.Text.Json.JsonDocument.Parse(input);
                    if(json.RootElement.TryGetProperty("rejectedEntries",out var failed) && failed.ValueKind==System.Text.Json.JsonValueKind.Array)
                        foreach(var row in failed.EnumerateArray()){
                            token.ThrowIfCancellationRequested();
                            if(!row.TryGetProperty("package",out var p) || !row.TryGetProperty("name",out var n) ||
                                p.GetString() is not string package || !failedPackages.Contains(package) || n.GetString() is not string name)continue;
                            var kind=AssetKinds.Classify(name,package).Kind;
                            foreach(string key in Keys(name)){
                                if(!rejected.TryGetValue(kind+"/"+key,out var matches))rejected.Add(kind+"/"+key,matches=new(StringComparer.OrdinalIgnoreCase));
                                matches.Add(package+"/"+name);
                            }
                        }
                }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException){ }
            }
            var signatures=project.Document.DetachedVideoSignatures.SelectMany(s=>Keys(Path.ChangeExtension(s,null)!).Select(k=>(k,s))).ToLookup(x=>x.k,x=>x.s,StringComparer.OrdinalIgnoreCase);
            void Inspect(string kind,string value,string source,string proof,bool example=false){
                if(value.Length is 0 or >240 || value.IndexOfAny(['&','%','*','|',':','?','#','<','>','"'])>=0 ||
                   Path.IsPathRooted(value) || value.Replace('\\','/').Split('/').Any(x=>x is "" or "." or ".."))return;
                AssetRecord? found=null;
                bool exists=index.TryGetValue(kind,out var table) && table.Find(value,out found);
                if(exists && found!=null)return;
                string key=kind+"/"+value.Replace('\\','/');
                var group=example?skippedExamples:gaps;
                if(!group.TryGetValue(key,out var gap)){
                    var paths=rejected.GetValueOrDefault(key)?.Order(StringComparer.OrdinalIgnoreCase).ToArray()??[];
                    string state=example?"返回后的未执行示例":exists?"同名待确认":paths.Length>0?"包内条目校验失败":"已提取资源中未找到";
                    if(!example && !exists && paths.Length==0 && kind=="video"){
                        paths=signatures[value.Replace('\\','/')].Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                        if(paths.Length>0)state="仅找到签名旁件";
                    }
                    group.Add(key,gap=new(kind,value,state){MatchedSources=paths});
                }
                gap.References++;
                if(gap.Examples.Count<3)gap.Examples.Add(source+" · "+proof);
            }
            foreach(var package in scripts.GroupBy(s=>s.Asset.Package,StringComparer.OrdinalIgnoreCase)){
                var resolved=new Dictionary<string,List<Binding>>();
                // Only forward literal caller parameters through unambiguous macro definitions.
                foreach(var name in byName.Select(g=>g.Key))resolved[name]=[];
                for(int pass=0;pass<8;pass++){
                    bool changed=false;
                    foreach(var (name,bindings) in resolved){
                        var defs=byName[name].ToArray();
                        var local=defs.Where(d=>d.Package.Equals(package.Key,StringComparison.OrdinalIgnoreCase)).ToArray();
                        if(local.Length>0)defs=local;
                        if(defs.Length!=1)continue;
                        var def=defs[0];
                        foreach(var call in def.Body){
                            IEnumerable<Binding> target=Native.TryGetValue(call.Name,out var native)?native:
                                resolved.TryGetValue(call.Name,out var next) && call.Name!=name?next:[];
                            foreach(var b in target){
                                var arg=Value(call,b.Arg);
                                var match=Regex.Match(arg,@"^(?:&mp\.|%)([A-Za-z_]\w*)$");
                                if(!match.Success || bindings.Count>=32)continue;
                                string param=match.Groups[1].Value;
                                if(bindings.Any(old=>old.Arg==param && old.Kind==b.Kind))continue;
                                bindings.Add(new(param,b.Kind,def.Site+" → "+b.Proof));changed=true;
                            }
                        }
                    }
                    if(!changed)break;
                }
                foreach(var script in package){
                    bool macro=false;
                    foreach(var (line,t,example) in Commands(script,token)){
                        if(t.Name=="macro"){macro=true;continue;}
                        if(t.Name=="endmacro"){macro=false;continue;}
                        if(macro)continue;
                        IEnumerable<Binding> bindings=Native.TryGetValue(t.Name,out var native)?native:resolved.GetValueOrDefault(t.Name)??[];
                        foreach(var b in bindings)Inspect(b.Kind,Value(t,b.Arg),script.Asset.Id+"#"+line,b.Proof,example);
                    }
                }
            }
            foreach(var row in lines.Where(l=>l.VoiceStatus=="missing-reference"))
                Inspect("audio",row.VoiceName,row.SourceScript+"#"+row.SourceLine,row.VoiceEvidence??"脚本语音引用");
            var missing=gaps.Values.Where(g=>g.State!="同名待确认").ToArray();
            project.Document.MissingDependencies=missing.Length;
            DataJson.Save(Path.Combine(project.Root,"诊断","脚本资源依赖.json"),new{
                scripts=scripts.Count,missing=missing.Length,ambiguous=gaps.Count-missing.Length,
                byState=gaps.Values.GroupBy(g=>g.State).ToDictionary(g=>g.Key,g=>g.Count()),
                excludedExamples=skippedExamples.Values.OrderBy(g=>g.Name,StringComparer.OrdinalIgnoreCase),
                missingByKind=missing.GroupBy(g=>g.Kind).ToDictionary(g=>g.Key,g=>g.Count()),
                references=gaps.Values.OrderBy(g=>g.Kind).ThenBy(g=>g.Name,StringComparer.OrdinalIgnoreCase)});
        }
    }
}
