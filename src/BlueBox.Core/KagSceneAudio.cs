using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class KagScript
{
    // Fingerprints of the decoded-and-inspected TagEx release in its two shipped encodings.
    // These handlers give se/play their meaning; other titles can override either name.
    private static readonly string[] SceneAudioHandlers = [
        "DEC964D6ADA1D7204AFCA2A359779772DC41509BDE526B0580D5809583F1941E",
        "F72C2334229C21EDE85F1B642B91B1928694FDA649A00474EFF0CD66FADB7AD3"];
    private static readonly string[] DisabledSayConfigs = [
        "46E99A7C92DA73429CD8823EB3B6C5518CC642AF5AE2CB8DBDC7036ED46B4072",
        "040BD337A13939BC3C96C0491CDB9439FD759FCDE42F5016F208EAF1939F22F1"];

    private sealed record SceneCue(string Script, int Line, string Label, string Command, string Role,
        string Storage, string Condition, string Status, string Asset, string AudioFile, string KeyTime);
    private sealed record PageText(int Line,string Original);

    private static bool Verified(ProjectSession project,AssetRecord file)
    {
        try{
            ProjectOrganizer.CheckPath(project.Root,file.RawPath);
            return File.Exists(file.RawPath) && SafeFiles.HashFile(file.RawPath).Equals(file.Sha256,StringComparison.OrdinalIgnoreCase);
        }catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException){return false;}
    }

    private static HashSet<string> VerifiedPackages(ProjectSession project,string name,string[] fingerprints)
    {
        var packages=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files=project.Assets.Where(a=>Path.GetFileName(Key(a.Name)).Equals(name,StringComparison.OrdinalIgnoreCase)).ToList();
        foreach(var file in files){
            // A different override makes the effective handler uncertain, even in another patch package.
            if(!fingerprints.Contains(file.Sha256,StringComparer.OrdinalIgnoreCase))return [];
            if(!Verified(project,file))return [];
            packages.Add(file.Package);
        }
        return packages;
    }

    private static void IndexSceneAudio(ProjectSession project,List<Script> scripts,List<DialogueLine> dialogue,
        TextParsingReport report,CancellationToken token)
    {
        string dir=Path.Combine(project.Root,"诊断"),json=Path.Combine(dir,"场景音频索引.json"),html=Path.Combine(dir,"场景音频索引.html");
        project.Document.KagSayDisabled=false;
        project.Document.SceneAudioEvents=0;
        var handlers=VerifiedPackages(project,"tagex.tjs",SceneAudioHandlers);
        if(handlers.Count==0 && !File.Exists(json) && !File.Exists(html))return;
        var disabled=VerifiedPackages(project,"kagwindow.override.tjs",DisabledSayConfigs);
        var music=VerifiedPackages(project,"mainwindow.tjs",[
            "C7BE0FFE45B48979EBBFD479F9F49EDA065E4B36200855FA5646F7E4A6F6CE46","6CB1D35AF07D5475ED88B46A306C4DB399F8E8DF1F057CD481FB79CA56360AC9",
            "941B008D340617104B5B07DAFBF0496986B38F038581ED539CB6BEB4719C64D9"]);
        var keyframes=VerifiedPackages(project,"keyframeactionhandler.tjs",[
            "28ABD848E216053195498DB9EF9A0A4ED0B40CE55B852DD8D29039F1C72CB16E","6063A68C129AF756F0FB246C5E804245260493611046BBCFEB229CA223FFC3C5"]);
        var supported=scripts.Where(s=>handlers.Contains(s.Asset.Package)).ToList();
        var text=dialogue.Where(l=>l.IsStoryText).ToLookup(l=>(l.SourceScript,l.SourceLine));
        var index=new StorageIndex(project.Assets.Where(a=>a.Kind=="audio"));
        var cues=new List<SceneCue>();var pages=new Dictionary<(string Script,string Label),List<PageText>>();
        var verified=new Dictionary<string,bool>(StringComparer.OrdinalIgnoreCase);
        var shadowed=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var s in scripts){
            foreach(Match m in Regex.Matches(s.Body,"""(?im)(?:^\s*@|\[)macro\s+(?:[^\r\n\]]*?\s)?name\s*=\s*["']?([\w]+)"""))
                shadowed.Add(m.Groups[1].Value);
        }
        int sayCalls=0,unexpandedTimelines=0,ployCalls=0;
        foreach(var script in supported){
            string id=script.Asset.Id,label="",block="";int line=0,depth=0;
            using var reader=new StringReader(script.Body);
            while(reader.ReadLine() is string raw){
                token.ThrowIfCancellationRequested();line++;string value=raw.Trim();
                if(value.Length==0 || value.StartsWith(';'))continue;
                if(block.Length==0 && value.StartsWith('*')){label=value[1..].Split('|',2)[0];continue;}
                if(block.Length==0){
                    foreach(var row in text[(id,line)]){
                        if(!pages.TryGetValue((id,label),out var page))pages[(id,label)]=page=[];
                        page.Add(new(line,row.Original));
                    }
                }
                foreach(var tag in Tokens(value)){
                    if(block.Length>0){if(tag.Name==block)block="";continue;}
                    if(tag.Name is "macro" or "iscript" or "ignore"){block=tag.Name=="macro"?"endmacro":tag.Name=="iscript"?"endscript":"endignore";continue;}
                    if(tag.Name=="if"){depth++;continue;}
                    if(tag.Name=="endif"){depth=Math.Max(0,depth-1);continue;}
                    if(tag.Name=="say"){sayCalls++;continue;}
                    if(tag.Name=="ploysay"){ployCalls++;continue;}
                    if(tag.Name=="playtimeline"){unexpandedTimelines++;continue;}
                    if(tag.Name is not ("se" or "seloop" or "play" or "xchgbgm" or "seact" or "bgmact"))continue;
                    string condition=Value(tag,"cond");
                    if(depth>0)condition=condition.Length>0?"条件分支 · "+condition:"条件分支";
                    void Record(string storage,string time){
                        AssetRecord? found=null;
                        bool literal=storage.Length>0 && !storage.Any(c=>c is '&' or '%' or '*' or '|' or ':' or '?' or '#');
                        bool match=literal && index.Find(storage,out found);
                        bool known=tag.Name switch {"xchgbgm"=>music.Contains(script.Asset.Package),"seact" or "bgmact"=>keyframes.Contains(script.Asset.Package),_=>true};
                        string status=!known?"处理器待验证":shadowed.Contains(tag.Name)?"同名宏待验证":!literal?"动态参数待验证":!match?"未找到":
                            found==null?"同名待验证":"已定位";
                        string file="";
                        if(status=="已定位" && found!=null){
                            if(!verified.TryGetValue(found.RawPath,out bool ok)){
                                ok=Verified(project,found);
                                verified[found.RawPath]=ok;
                            }
                            if(ok)file=Path.GetRelativePath(dir,found.RawPath).Replace('\\','/');
                            else status="音轨校验失败";
                        }
                        string role=tag.Name is "play" or "xchgbgm" or "bgmact"?"背景音乐":"音效";
                        cues.Add(new(id,line,label,tag.Name,role,storage,condition,status,found?.Id??"",file,time));
                    }
                    if(tag.Name is "seact" or "bgmact"){
                        string keys=Value(tag,"keys");
                        if(keys.StartsWith('&') || keys.StartsWith('%'))Record(keys,"");
                        else foreach(Match m in Regex.Matches(keys,@"\(([^()]*)\)")){
                            var fields=m.Groups[1].Value.Split(',');
                            if(fields.Length>=3 && fields[1]=="play")Record(fields[2],fields[0]);
                        }
                    }else Record(Value(tag,"storage"),"");
                }
            }
        }
        project.Document.KagSayDisabled=supported.Count>0 && supported.Count==scripts.Count && report.FailedScripts==0 &&
            supported.All(s=>disabled.Contains(s.Asset.Package)) && sayCalls==0 && !shadowed.Contains("say") &&
            !project.Assets.Any(a=>a.Name.EndsWith(".scn",StringComparison.OrdinalIgnoreCase)) &&
            !dialogue.Any(l=>l.VoicePaths.Count>0 || !string.IsNullOrEmpty(l.VoiceName));
        var groups=cues.GroupBy(c=>(c.Script,c.Label)).Select(g=>new{g.Key.Script,g.Key.Label,
            text=pages.GetValueOrDefault(g.Key)??[],events=g.ToList()}).ToList();
        int matched=cues.Count(c=>c.Status=="已定位");
        ProjectOrganizer.CheckPath(project.Root,json);ProjectOrganizer.CheckPath(project.Root,html);
        project.Document.SceneAudioEvents=cues.Count;
        DataJson.Save(json,new{generatorVersion="0.5.15",scriptsChecked=supported.Count,sayCalls,ployCalls,unexpandedTimelines,
            sayDisabled=project.Document.KagSayDisabled,events=cues.Count,matched,
            tracks=cues.Where(c=>c.Status=="已定位").Select(c=>c.Asset).Distinct().Count(),pages=groups});
        string E(string s)=>WebUtility.HtmlEncode(s);
        var body=new StringBuilder("<!doctype html><html lang=\"zh-CN\"><meta charset=\"utf-8\"><title>场景音频索引</title><style>body{max-width:58em;margin:2em auto;padding:0 1em;font:16px/1.6 system-ui;color:#173256}section{border-top:1px solid #b6c4d6}a{color:#164a92}small{color:#50637c}</style><h1>场景音频索引</h1>");
        body.Append($"<p>{supported.Count} 份脚本，{cues.Count} 处播放引用，{matched} 处定位到已校验音轨。列出调用所在剧情页的正文。条件调用的执行取决于游戏分支。外部时间轴未展开。</p>");
        if(project.Document.KagSayDisabled)body.Append("<p>本版脚本关闭了 say 配音指令，未发现逐句调用。</p>");
        foreach(var group in groups){
            body.Append("<section><h2>").Append(E(group.Script+" · "+group.Label)).Append("</h2><ul>");
            foreach(var cue in group.events){
                body.Append("<li>第 ").Append(cue.Line).Append(" 行 · ").Append(cue.Role).Append(" · ").Append(E(cue.Command)).Append(" ");
                if(cue.AudioFile.Length>0){
                    string url=string.Join("/",cue.AudioFile.Split('/').Select(Uri.EscapeDataString));
                    body.Append("<a href=\"").Append(E(url)).Append("\">").Append(E(cue.Storage)).Append("</a>");
                }else body.Append(E(cue.Storage+" · "+cue.Status));
                if(cue.KeyTime.Length>0)body.Append(" · 关键帧 ").Append(E(cue.KeyTime));
                if(cue.Condition.Length>0)body.Append(" · ").Append(E(cue.Condition));
                body.Append("</li>");
            }
            body.Append("</ul>");
            foreach(var row in group.text)body.Append("<div><small>").Append(row.Line).Append("</small> ").Append(E(row.Original)).Append("</div>");
            body.Append("</section>");
        }
        string temp=html+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{File.WriteAllText(temp,body.Append("</html>").ToString(),new UTF8Encoding(false));File.Move(temp,html,true);}
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
}
