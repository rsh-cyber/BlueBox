using System.Text.RegularExpressions;

namespace BlueBox.Core;

public sealed record VoiceCandidate(string LineId,string AssetId,string Method,int ScriptLine,int? ResetLine);

internal static class BrunsVoiceCandidates
{
    private static readonly Regex Reset=new(@"^\(a3:call-user-func 3023 (\d{1,2}) (\d{1,5})\)$");
    private static readonly Regex Advance=new(@"^\(a3:call-user-func 3024 (\d{1,2})\)$");
    private static readonly Regex Direct=new("^\\(a3:call-user-func 3024 \"(?:[^\"\\\\]*/)?([A-Za-z0-9_-]{1,96})(?:\\.(?:ogg|um3))?\"\\)$",RegexOptions.IgnoreCase);
    internal const string ReportName="Bruns_语音候选.json";

    public static List<VoiceCandidate> Match(byte[] bytes,BrunsScriptResult script,Dictionary<string,AssetRecord> voices)
    {
        var result=new List<VoiceCandidate>();
        if(voices.Count==0)return result;
        var fragments=script.Fragments.ToLookup(l=>l.SourceLine);
        var counters=new Dictionary<int,(int Next,int ResetLine)>();
        using var reader=new StreamReader(new MemoryStream(bytes),DataJson.Japanese,true);
        string? raw;int line=0;
        VoiceCandidate? pending=null;
        while((raw=reader.ReadLine())!=null){
            line++;string command=raw.Trim();
            if(command.Length==0||command.StartsWith(';'))continue;
            if(command.StartsWith("(a3:define-",StringComparison.Ordinal)){counters.Clear();pending=null;}
            if(fragments.Contains(line)){
                if(pending!=null && fragments[line].Count()==1 && command.StartsWith("(a3:send-string \"",StringComparison.Ordinal))
                    result.Add(pending with {LineId=fragments[line].First().Id});
                pending=null;continue;
            }
            if(command.StartsWith("(a3:send-string clear ",StringComparison.Ordinal))continue;
            pending=null;
            var reset=Reset.Match(command);
            if(reset.Success){
                int group=int.Parse(reset.Groups[1].Value);
                counters[group]=(int.Parse(reset.Groups[2].Value),line);continue;
            }
            if(command.StartsWith("(a3:call-user-func 3023 ")){counters.Clear();continue;}
            var direct=Direct.Match(command);
            if(direct.Success && voices.TryGetValue(direct.Groups[1].Value,out var exact)){
                pending=new("",exact.Id,"脚本直接文件名",line,null);continue;
            }
            var next=Advance.Match(command);
            if(!next.Success){if(!direct.Success && command.StartsWith("(a3:call-user-func 3024 "))counters.Clear();continue;}
            int channel=int.Parse(next.Groups[1].Value);
            if(!counters.TryGetValue(channel,out var state))continue;
            counters[channel]=(state.Next+1,state.ResetLine);
            string key=$"K{channel:D2}{state.Next:D5}";
            if(voices.TryGetValue(key,out var voice))
                pending=new("",voice.Id,"3023 起始编号 + 3024 声道调用 + 同段显示命令",line,state.ResetLine);
        }
        return result;
    }
    public static void Apply(ProjectSession project,IEnumerable<VoiceCandidate> matches,List<DialogueLine>? target=null,
        Func<string,bool>? available=null)
    {
        var assets=project.Assets.Where(a=>a.Kind=="audio").ToDictionary(a=>a.Id,StringComparer.OrdinalIgnoreCase);
        var rows=target??project.Lines;
        var lines=rows.ToLookup(l=>l.Id);
        foreach(var line in rows)line.VoiceCandidatePath="";
        foreach(var match in matches){
            if(!assets.TryGetValue(match.AssetId,out var asset)||!SafeFiles.Within(asset.RawPath,project.Root)||
                !(available?.Invoke(asset.RawPath)??File.Exists(asset.RawPath)))continue;
            foreach(var line in lines[match.LineId]){
                if(line.ExternalVoiceAssetId!=null)continue;
                line.VoiceName=Path.GetFileName(asset.RawPath);
                line.VoiceEvidence=match.Method+" · 调用行 "+match.ScriptLine+(match.ResetLine is int reset?" · 起始行 "+reset:"");
                if(match.ResetLine==null){line.VoicePaths=[asset.RawPath];line.VoiceStatus="script-filename";}
                else{line.CandidateAssetId=asset.Id;line.VoiceCandidatePath=asset.RawPath;line.VoiceStatus="candidate-numbered-call";}
            }
        }
    }
}
