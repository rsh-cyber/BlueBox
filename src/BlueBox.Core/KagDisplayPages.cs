namespace BlueBox.Core;

internal static partial class KagScript
{
    // A graphical inline macro cannot start, interrupt, or defer audio. Record all
    // possible definitions, including patch entrances, before extending a voice cue.
    private static void IndexDisplayPages(ProjectSession project,List<Script> scripts,List<DialogueLine> rows,CancellationToken token)
    {
        var names=StringComparer.OrdinalIgnoreCase;
        var definitions=new Dictionary<string,List<DisplayMacroSource?>>(names);
        var availableImages=project.Assets.Where(a=>a.Kind=="image")
            .SelectMany(a=>new[]{Path.ChangeExtension(Key(a.Name),null),Path.GetFileNameWithoutExtension(Key(a.Name))}).OfType<string>().ToHashSet(names);
        var owners=scripts.ToDictionary(s=>s.Asset.Id,names);
        foreach(var script in scripts){
            using var reader=new StringReader(script.Body);
            int number=0,start=0,depth=0;string name="",block="";
            var body=new List<Token>();bool literal=false;
            void Finish(bool ended){
                if(name.Length==0)return;
                if(!definitions.TryGetValue(name,out var defs))definitions[name]=defs=[];
                DisplayMacroSource? def=null;
                if(ended && literal && body.Count is 1 or 2 && body[0].Name=="graph" && ExactArgs(body[0],"storage") &&
                   (body.Count==1 || body[1].Name=="hlocate" && ExactArgs(body[1],"ipos") && int.TryParse(Value(body[1],"ipos"),out _))){
                    string graphic=Value(body[0],"storage");
                    if(SafeLiteral(graphic) && availableImages.Contains(Path.ChangeExtension(Key(graphic),null)??""))
                        def=new(name,script.Asset.Id,start,number,graphic);
                }
                defs.Add(def);name="";body.Clear();
            }
            while(reader.ReadLine() is {} raw){
                token.ThrowIfCancellationRequested();number++;string line=raw.Trim();
                if(line.Length==0 || line.StartsWith(';'))continue;
                foreach(var t in Tokens(line)){
                    if(block.Length>0){if(t.Name==block)block="";continue;}
                    if(t.Name is "iscript" or "ignore"){if(name.Length>0)literal=false;block=t.Name=="ignore"?"endignore":"endscript";continue;}
                    if(t.Name=="macro"){
                        Finish(false);name=Value(t,"name");start=number;literal=depth==0 && ExactArgs(t,"name");continue;
                    }
                    if(t.Name=="endmacro"){Finish(true);continue;}
                    if(name.Length>0){if(body.Count<3)body.Add(t);continue;}
                    if(t.Name=="if")depth++;
                    if(t.Name=="endif" && depth>0)depth--;
                    if(t.Name=="erasemacro" && Value(t,"name") is {Length:>0} erased){
                        if(!definitions.TryGetValue(erased,out var defs))definitions[erased]=defs=[];defs.Add(null);
                    }
                }
            }
            Finish(false);
        }

        foreach(var page in rows.Where(l=>l.IsStoryText).GroupBy(l=>(l.SourceScript,l.SourceLine))){
            token.ThrowIfCancellationRequested();var parts=page.ToArray();
            if(parts.Length<2 || !owners.TryGetValue(page.Key.SourceScript,out var caller))continue;
            var first=parts[0];var cue=first.VoiceCall;
            if(cue?.Line!=first.SourceLine-1 || first.VoicePaths.Count!=1 || first.VoiceName.Length==0 ||
               parts.Skip(1).Any(p=>p.VoiceCall!=null || p.VoicePaths.Count>0 || p.RawText!=first.RawText ||
                    p.Speaker.Length>0 && p.Speaker!=first.Speaker))continue;
            var tokens=Tokens(first.RawText.Trim()).ToArray();
            if(tokens.Length<3 || tokens[^1].Name is not ("p" or "pl") || !ExactArgs(tokens[^1]))continue;
            var marks=tokens[..^1].Where(t=>t.Name.Length>0).ToArray();
            if(marks.Length==0 || marks.Any(t=>t.Name!=marks[0].Name || !ExactArgs(t)))continue;
            if(!definitions.TryGetValue(marks[0].Name,out var found) || found.Any(v=>v==null))continue;
            var defs=found.OfType<DisplayMacroSource>().ToArray();
            if(defs.Length==0 || defs.Any(d=>!names.Equals(owners[d.Script].Asset.EntranceEngine,caller.Asset.EntranceEngine)) ||
               !defs.Any(d=>names.Equals(owners[d.Script].Asset.Package,caller.Asset.Package)) ||
               defs.GroupBy(d=>d.Script,names).Any(g=>g.Count()!=1))continue;
            var literals=tokens.Where(t=>t.Name.Length==0).Select(t=>t.Data.Trim()).Where(v=>v.Length>0);
            if(!literals.SequenceEqual(parts.Select(p=>p.Original),StringComparer.Ordinal))continue;
            for(int i=0;i<parts.Length;i++){
                var row=parts[i];row.DisplayPage=new(first.Id,i+1,parts.Length,defs);
                if(i==0)continue;
                row.VoiceCall=cue;row.VoiceName=first.VoiceName;row.Speaker=first.Speaker;
                row.VoiceStatus="page-voice-pending";
                row.VoiceEvidence=$"同一显示页的第 {i+1}/{parts.Length} 个片段，共用第 {cue.Line} 行的播放命令。行内 {marks[0].Name} 仅绘制图像";
            }
        }
    }

}
