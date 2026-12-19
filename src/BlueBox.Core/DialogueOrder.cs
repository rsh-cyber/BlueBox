using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

public static class DialogueOrder
{
    private static readonly Regex Seen = new(@"(?:^|[/\\])SEEN(\d+)\.TXT(?:\.pack)?$", RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);

    public static void Apply(ProjectSession project) => Apply(project, CancellationToken.None);

    public static void Apply(ProjectSession project, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool avg=project.Document.Engine.StartsWith("AVG32",StringComparison.OrdinalIgnoreCase);
        bool unity=project.Document.Engine==UnityGame.Engine;
        bool renpy=project.Document.Engine==StaticScenarioFiles.Renpy;
        if(avg && project.Document.AvgNameDefaults.Count==0)ReadNameDefaults(project);
        var scenes=project.Lines.GroupBy(l=>l.SourceScript,StringComparer.OrdinalIgnoreCase).ToArray();
        if(avg)scenes=scenes.OrderBy(s=>int.TryParse(Seen.Match(s.Key).Groups[1].Value,out int n)?n:int.MaxValue).ToArray();
        if(project.Document.KagLayout is {NextScene.Count:>0} layout)scenes=OrderKagScenes(scenes,layout.NextScene);
        var routes=project.Document.ScenarioRoutes;
        if(routes.Count>0){
            var positions=routes.Keys.Select((key,i)=>(key,i)).ToDictionary(p=>p.key,p=>p.i,StringComparer.OrdinalIgnoreCase);
            scenes=scenes.OrderBy(s=>positions.GetValueOrDefault(s.Key,int.MaxValue)).ToArray();
        }
        int original=0,auxiliary=0,patch=0,external=0;
        var ordered=new List<DialogueLine>(project.Lines.Count);
        foreach(var scene in scenes){
            token.ThrowIfCancellationRequested();
            IEnumerable<DialogueLine> rows=scene;
            // PSB's text line restarts in each nested scene; the parser records the native traversal in TextId.
            if(scene.All(l=>l.SourceScope.StartsWith("scenes[",StringComparison.Ordinal)))rows=scene.OrderBy(l=>l.TextId);
            else if(project.Document.Engine.StartsWith("CatSystem2",StringComparison.OrdinalIgnoreCase) && scene.All(l=>int.TryParse(l.Id[(l.Id.LastIndexOf('#')+1)..],out _)))
                rows=scene.OrderBy(l=>int.Parse(l.Id[(l.Id.LastIndexOf('#')+1)..]));
            else if(project.Document.Engine is RealLiveGame.Engine or KineticArchive.Engine)rows=scene.OrderBy(l=>l.ScriptOffset);
            else if(scene.All(l=>l.SourceScope=="LiveMaker LSB / TextIns"))rows=scene.OrderBy(l=>l.ScriptOffset);
            else if(scene.All(l=>l.SourceLine>0))rows=scene.OrderBy(l=>l.SourceLine);
            else if(scene.All(l=>l.ScriptOffset>=0) && scene.Any(l=>l.ScriptOffset>0))rows=scene.OrderBy(l=>l.ScriptOffset);
            string section="";
            string route=routes.GetValueOrDefault(scene.Key,"");
            foreach(var line in rows){
                token.ThrowIfCancellationRequested();
                if(line.NativeSection!=null)section=line.NativeSection;
                line.StorySection=section;
                bool nativeRoute=unity || renpy && line.IsStoryText && !line.PatchOnly;
                line.StoryRoute=nativeRoute && line.NativeSection!=null?line.NativeSection:route;
                line.ScriptSequence=line.IsSeparateStoryLayer
                    ? (line.SourceLayer=="patch"?++patch:++external)
                    : line.PatchOnly?++patch:line.IsStoryText?++original:++auxiliary;
                line.DefaultSpeaker="";
                if(avg && line.Speaker.Length is 2){
                    string key=line.Speaker.Normalize(NormalizationForm.FormKC);
                    if(key.Length==2 && key[0]=='*' && project.Document.AvgNameDefaults.TryGetValue(key[1..],out var name))
                        line.DefaultSpeaker=name;
                }
                ordered.Add(line);
            }
        }
        project.Lines=ordered;
    }

    // Only join unambiguous terminal transfers between scenes with text. Keep other routes and cycles in source order.
    private static IGrouping<string,DialogueLine>[] OrderKagScenes(IGrouping<string,DialogueLine>[] scenes,Dictionary<string,string> links)
    {
        var byId=scenes.ToDictionary(s=>s.Key,StringComparer.OrdinalIgnoreCase);
        var edges=links.Where(e=>byId.ContainsKey(e.Key)&&byId.ContainsKey(e.Value))
            .GroupBy(e=>e.Value,StringComparer.OrdinalIgnoreCase).Where(g=>g.Count()==1).Select(g=>g.Single()).ToArray();
        var next=edges.ToDictionary(e=>e.Key,e=>e.Value,StringComparer.OrdinalIgnoreCase);
        var targets=edges.Select(e=>e.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var chains=new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach(var scene in scenes.Where(s=>!targets.Contains(s.Key) && next.ContainsKey(s.Key))){
            var chain=new List<string>();string current=scene.Key;
            do{chain.Add(current);chains[current]=chain;}while(next.TryGetValue(current,out current!));
        }
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered=new List<IGrouping<string,DialogueLine>>(scenes.Length);
        foreach(var scene in scenes){
            if(!seen.Add(scene.Key))continue;
            if(!chains.TryGetValue(scene.Key,out var chain)){ordered.Add(scene);continue;}
            foreach(var id in chain){seen.Add(id);ordered.Add(byId[id]);}
        }
        return ordered.ToArray();
    }

    private static void ReadNameDefaults(ProjectSession project)
    {
        try {
            string report=Path.Combine(project.Root,"诊断","文案解析报告.json"),source=project.Document.SourceRoot;
            if(!Directory.Exists(source)||!File.Exists(report)||new FileInfo(report).Length>8*1024*1024)return;
            using var reportFile=File.OpenRead(report);
            using var json=JsonDocument.Parse(reportFile);
            if(!json.RootElement.TryGetProperty("scripts",out var scripts)||scripts.ValueKind!=JsonValueKind.Array)return;
            var pages=scripts.EnumerateArray().Select(s=>s.TryGetProperty("codePage",out var page)&&page.TryGetInt32(out int n)?n:0)
                .Where(n=>n is 936 or 950 or 932).Distinct().ToArray();
            if(pages.Length!=1)return;
            var encoding=Encoding.GetEncoding(pages[0],EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
            var names=new Dictionary<string,string>();
            foreach(var file in Directory.EnumerateFiles(source,"*.ini",SearchOption.TopDirectoryOnly)){
                var info=new FileInfo(file);
                if(info.Length>512*1024 || (info.Attributes & FileAttributes.ReparsePoint)!=0)continue;
                var lines=File.ReadAllLines(file,Encoding.Latin1);
                if(!lines.Any(s=>s.StartsWith("#SEEN_START=",StringComparison.OrdinalIgnoreCase)))continue;
                foreach(string row in lines){
                    var match=Regex.Match(row,"^#NAME\\.([A-Z])\\s*=\\s*\"([^\"]{1,64})\"");
                    if(!match.Success)continue;
                    string key=match.Groups[1].Value;
                    string value=encoding.GetString(Encoding.Latin1.GetBytes(match.Groups[2].Value)).Trim();
                    if(value.Length==0||value.Any(char.IsControl))continue;
                    if(names.TryGetValue(key,out string? prior)&&value!=prior)return;
                    names[key]=value;
                }
            }
            project.Document.AvgNameDefaults=names;
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException){ }
    }
}
