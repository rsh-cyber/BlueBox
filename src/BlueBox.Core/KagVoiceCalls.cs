namespace BlueBox.Core;

internal static partial class KagScript
{
    private sealed record VoiceHelper(string Asset,int Line,string Storage);
    private sealed record LiteralCall(string Script,int Line,string Storage,string Label);

    // Only a complete statement is admissible. Reject extra attributes, conditions,
    // interpolation and control flow. Never evaluate TJS or infer a missing call.
    private static bool ExactArgs(Token command,params string[] expected){
        var fields=Attribute.Matches(command.Data);
        if(fields.Count!=expected.Length || Attribute.Replace(command.Data,"").Trim().Length!=0)return false;
        return expected.All(k=>fields.Count(f=>f.Groups[1].Value.Equals(k,StringComparison.OrdinalIgnoreCase))==1);
    }
    private static bool SafeLiteral(string text)=>text.Length is >0 and <=240 &&
        !Path.IsPathRooted(text) && text.IndexOfAny(['&','%','*','|',':','?','[',']','\0'])<0 &&
        !text.Any(char.IsControl) && !text.Replace('\\','/').Split('/').Any(s=>s is "" or "." or "..");

    private static void IndexVoiceCalls(List<Script> scripts,List<DialogueLine> rows,CancellationToken token){
        var physical=scripts.ToLookup(s=>s.Asset.Id,StringComparer.OrdinalIgnoreCase);
        var storages=scripts.SelectMany(s=>new[]{Key(s.Asset.Name),Path.GetFileName(Key(s.Asset.Name)),Key(s.Asset.Id)}
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(k=>(k,s))).ToLookup(v=>v.k,v=>v.s,StringComparer.OrdinalIgnoreCase);
        var helpers=new Dictionary<(string Script,string Label),VoiceHelper?>();
        var calls=new List<LiteralCall>();
        foreach(var script in scripts){
            token.ThrowIfCancellationRequested();
            var seen=new HashSet<string>(StringComparer.Ordinal);
            var unsafeLabels=new HashSet<string>(StringComparer.Ordinal);
            var commands=new List<(int Line,Token Command)>(3);
            string? label=null;int lineNo=0,depth=0;string opaque="";
            void End(){
                if(label==null || !seen.Add(label)){if(label!=null)helpers[(script.Asset.Id,label)]=null;return;}
                if(commands.Count!=2)return;
                var (number,play)=commands[0];var ret=commands[1].Command;
                if(play.Name!="playse" || !ExactArgs(play,"storage") || ret.Name!="return" || !ExactArgs(ret))return;
                var storage=Value(play,"storage").Replace('\\','/');
                if(!SafeLiteral(storage) || !storage.Split('/').SkipLast(1).Contains("voice",StringComparer.OrdinalIgnoreCase))return;
                helpers[(script.Asset.Id,label)]=new(script.Asset.Id,number,storage);
            }
            using var sr=new StringReader(script.Body);
            while(sr.ReadLine() is {} raw){
                token.ThrowIfCancellationRequested();lineNo++;
                string line=raw.Trim();if(line.Length==0 || line[0]==';')continue;
                if(opaque.Length==0 && line.StartsWith('*')){
                    End();commands.Clear();var found=line[1..].Split('|',2)[0].Trim();
                    if(depth>0)unsafeLabels.Add(found);
                    label=depth==0?found:null;continue;
                }
                var tokens=Tokens(line).ToList();bool safe=depth==0 && opaque.Length==0;
                foreach(var t in tokens){
                    if(opaque.Length>0){if(t.Name==opaque)opaque="";continue;}
                    if(t.Name is "macro" or "iscript" or "ignore"){opaque=t.Name=="macro"?"endmacro":t.Name=="iscript"?"endscript":"endignore";continue;}
                    if(t.Name=="if")depth++;
                    if(t.Name=="endif" && depth>0)depth--;
                }
                if(label!=null && commands.Count<3)commands.Add((lineNo,safe && tokens.Count==1?tokens[0]:new("complex","")));
                if(!safe || tokens.Count!=1 || tokens[0].Name!="call")continue;
                var call=tokens[0];if(!ExactArgs(call,"storage","target"))continue;
                string file=Value(call,"storage").Replace('\\','/'),target=Value(call,"target");
                if(!SafeLiteral(file) || !file.EndsWith(".ks",StringComparison.OrdinalIgnoreCase) || !target.StartsWith('*') ||
                    !SafeLiteral(target[1..]) || target[1..].IndexOfAny(['/','\\'])>=0)continue;
                calls.Add(new(script.Asset.Id,lineNo,file,target[1..]));
            }
            End();
            foreach(var name in unsafeLabels)helpers[(script.Asset.Id,name)]=null;
        }
        var display=rows.Where(l=>l.IsStoryText).ToLookup(l=>(l.SourceScript,l.SourceLine));
        foreach(var call in calls){
            var next=display[(call.Script,call.Line+1)].Take(2).ToArray();
            if(next.Length!=1 || next[0].VoiceCall!=null || next[0].VoicePaths.Count>0 || !KagPatchAnchors.CompletePage(next[0]))continue;
            var row=next[0];row.ScriptCall=new(call.Storage,call.Label,call.Line);
            var caller=physical[call.Script].Single();
            var targets=storages[call.Storage].Where(s=>string.Equals(s.Asset.EntranceEngine,caller.Asset.EntranceEngine,StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if(targets.Length!=1 || !helpers.TryGetValue((targets[0].Asset.Id,call.Label),out var proof) || proof==null)continue;
            row.ScriptCall=row.ScriptCall with{Target=proof.Asset,TargetLine=proof.Line};
            row.VoiceCall=new(proof.Asset,"KAG call/playse",proof.Storage,Line:proof.Line);
            row.VoiceName=proof.Storage;row.VoiceStatus="cross-script-pending";
            row.VoiceEvidence=$"第 {call.Line} 行调用 {call.Storage} 的 *{call.Label}，{proof.Asset} 第 {proof.Line} 行播放 {proof.Storage}";
        }
    }
}
