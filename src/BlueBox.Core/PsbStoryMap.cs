namespace BlueBox.Core;

internal static class PsbStoryMap
{
    internal sealed record Edge(string File,string Label,string Text);
    internal sealed record Scene(string Label,string Title,List<Edge> Next,List<Edge> Choices);
    private static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;

    internal static string[] Sections(string source,List<Scene> scenes,CancellationToken token=default)
    {
        string file=Path.GetFileNameWithoutExtension(source);
        var labels=scenes.Select((scene,i)=>(scene,i)).Where(p=>p.scene.Label.Length>0)
            .GroupBy(p=>p.scene.Label,StringComparer.Ordinal).Where(g=>g.Count()==1)
            .ToDictionary(g=>g.Key,g=>g.Single().i,StringComparer.Ordinal);
        int Target(Edge e)=> (e.File=="" || Names.Equals(e.File,file)) && labels.TryGetValue(e.Label,out var i)?i:-1;
        var parents=Enumerable.Range(0,scenes.Count).Select(_=>new HashSet<int>()).ToArray();
        for(int i=0;i<scenes.Count;i++)
            foreach(var link in scenes[i].Next.Concat(scenes[i].Choices)){
                int at=Target(link);if(at>=0)parents[at].Add(i);
            }
        var choices=new Dictionary<int,HashSet<string>>();
        int visits=0;
        foreach(var selector in scenes){
            token.ThrowIfCancellationRequested();
            foreach(var choice in selector.Choices.Where(e=>e.Text.Length>0)){
                int at=Target(choice);
                var seen=new HashSet<int>();
                while(at>=0 && parents[at].Count==1 && seen.Add(at)){
                    if(++visits>1_000_000)return scenes.Select(s=>s.Title+" "+s.Label).ToArray();
                    if(!choices.TryGetValue(at,out var names))choices[at]=names=new(StringComparer.Ordinal);
                    names.Add(choice.Text);
                    var scene=scenes[at];
                    if(scene.Choices.Count>0)break;
                    var next=scene.Next.Select(Target).Distinct().Take(2).ToArray();
                    at=next.Length==1?next[0]:-1;
                }
            }
        }
        return scenes.Select((s,i)=>string.Join(" · ",new[]{s.Title.Trim(),
            choices.TryGetValue(i,out var opts) && opts.Count==1?"选项「"+opts.Single()+"」":s.Label}.Where(t=>t.Length>0))).ToArray();
    }

    internal static void ReadRoutes(ProjectSession project,List<DialogueLine> lines)
    {
        project.Document.ScenarioRoutes=new(Names);
        var real=lines.Where(l=>l.SourceScope.StartsWith("scenes[",StringComparison.Ordinal)).Select(l=>l.SourceScript).ToHashSet(Names);
        if(real.Count==0)return;
        foreach(var package in project.Assets.Where(a=>real.Contains(a.Id)).GroupBy(a=>a.Package,Names)){
            var manifests=project.Assets.Where(a=>Names.Equals(a.Package,package.Key) && Names.Equals(Path.GetFileName(a.Name),"!scnlist.txt")).Take(2).ToArray();
            if(manifests.Length!=1)continue;
            var a=manifests[0];
            try{
                if(!SafeFiles.Within(a.RawPath,project.Root) || new FileInfo(a.RawPath).Length>512*1024 || SafeFiles.HashFile(a.RawPath)!=a.Sha256)continue;
                string text=KagScript.Decode(File.ReadAllBytes(a.RawPath),out _);
                var files=package.ToLookup(a=>Path.GetFileNameWithoutExtension(a.Name),Names);
                var map=new Dictionary<string,string>(Names);
                string route="";bool valid=true;
                foreach(string line in text.ReplaceLineEndings("\n").Split('\n')){
                    if(line.StartsWith('#') || string.IsNullOrWhiteSpace(line))continue;
                    if(!line.StartsWith('\t') && line.TrimEnd().EndsWith(':')){route=line.Trim().TrimEnd(':').Trim();continue;}
                    var entry=line.Trim().Split('\t')[0];
                    if(!line.StartsWith('\t') || !entry.EndsWith(".ks",StringComparison.OrdinalIgnoreCase) || route.Length is 0 or >120){valid=false;break;}
                    var hit=files[entry].Take(2).ToArray();
                    if(hit.Length!=1 || !map.TryAdd(hit[0].Id,route)){valid=false;break;}
                }
                if(valid && map.Count==package.Count())foreach(var item in map)project.Document.ScenarioRoutes[item.Key]=item.Value;
            }catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException){}
        }
    }
}
