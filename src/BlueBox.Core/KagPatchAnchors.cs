using System.Security.Cryptography;

namespace BlueBox.Core;

// Only named static labels and unique, identically resolved audio can establish a pair for a declared overlay.
internal sealed class KagPatchAnchors(ProjectSession project,CancellationToken token)
{
    private readonly ILookup<string,AssetRecord> audio=project.Assets.Where(a=>a.IsAudio).ToLookup(a=>a.RawPath,StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,bool> verified=new(StringComparer.OrdinalIgnoreCase);
    private readonly ScriptAudioProof playback=new(project.Root,token);

    private bool Readable(string path,bool mounted){
        if(mounted){
            var declared=audio[path].Take(2).ToArray();
            return declared.Length==1 && playback.IsVerified(declared[0]);
        }
        if(verified.TryGetValue(path,out bool known))return known;
        bool good=false;
        try{
            var records=audio[path].Take(2).ToArray();
            if(records.Length==1){
                ProjectOrganizer.CheckPath(project.Root,path);
                using var file=File.OpenRead(path);
                if(AudioProof.HasSupportedHeader(file)){
                    file.Position=0;
                    good=records[0].Sha256.Equals(Convert.ToHexString(SHA256.HashData(file)),StringComparison.OrdinalIgnoreCase);
                }
            }
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException){ }
        return verified[path]=good;
    }
    private static ILookup<(string Label,string Voice),DialogueLine> ByCue(List<DialogueLine> rows)=>
        rows.Where(l=>l.KagLabel!=null && l.VoiceName.Length>0)
            .ToLookup(l=>(l.KagLabel!,l.VoiceName.ToUpperInvariant()));
    internal static bool CompletePage(DialogueLine row){
        string raw=row.RawText.Trim();
        if(row.Original.Length==0 || !raw.StartsWith(row.Original,StringComparison.Ordinal))return false;
        string end=raw[row.Original.Length..].Trim();
        return end.Length==0 || end is "[p]" or "[pl]" or "[l]";
    }
    private static bool Static(DialogueLine line)=>line.VoicePaths.Count==1 &&
        line.VoiceStatus is "script-filename" or "script-path" or "script-equivalent-audio";
    internal bool HasDecodedAudio(DialogueLine line)=>Static(line) && Readable(line.VoicePaths[0],mounted:true);
    internal List<(DialogueLine,DialogueLine,string)> Align(List<DialogueLine> source,List<DialogueLine> patch,PatchDistributionProof declaration,CancellationToken token){
        bool mounted=declaration.VirtualMember!=null;
        string provenance=mounted?$"封包目录确认 {declaration.Package} 挂载 {declaration.VirtualMember}":"发行资料确认补丁包";
        return Align(source,patch,provenance,mounted,token);
    }
    internal List<(DialogueLine,DialogueLine,string)> AlignFlat(List<DialogueLine> source,List<DialogueLine> patch,CancellationToken token) =>
        Align(source,patch,"XP3 根层条目与底本唯一同名",true,token);

    private List<(DialogueLine,DialogueLine,string)> Align(List<DialogueLine> source,List<DialogueLine> patch,
        string provenance,bool mounted,CancellationToken token){
        var pairs=new List<(DialogueLine,DialogueLine,string)>();
        var translated=ByCue(patch);
        foreach(var group in ByCue(source)){
            token.ThrowIfCancellationRequested();
            var other=translated[group.Key];
            if(group.Count()!=1 || other.Count()!=1)continue;
            var left=group.Single();var right=other.Single();
            if(left.Kind!=right.Kind || (left.Speaker.Length==0)!=(right.Speaker.Length==0) ||
                !CompletePage(left) || !CompletePage(right) || !Static(left) || !Static(right) || !StringComparer.OrdinalIgnoreCase.Equals(left.VoicePaths[0],right.VoicePaths[0]) ||
                !Readable(left.VoicePaths[0],mounted))continue;
            pairs.Add((left,right,provenance+"，同一 KAG 标签内各有唯一的语音引用，实际音轨与导出指纹一致 · "+left.KagLabel+" · "+left.VoiceName));
        }
        return pairs;
    }
}
