using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed record PsbTextReference(string Search, string Speech, string Reader)
{
    [JsonIgnore] public string Caption => string.Join("\n", new[]{
        Search.Length>0 ? "日文检索稿　"+Search : "",
        Speech.Length>0 && Speech!=Search ? "日文朗读稿　"+Speech : ""
    }.Where(s=>s.Length>0));
}

// This signature covers the verified converter declarations up to the end of convertSceneText.
// Other parts of the engine may change. No game code is executed.
internal static class PsbTextContract
{
    private const string ConverterHash = "F0D2EC0F861A1A91331A92806F7D9AA675F797814A0585FA3A499F218A649F74";

    internal static string Scope(AssetRecord asset) =>
        (asset.EntranceEngine??"")+"/"+Path.GetDirectoryName(asset.Package.Replace('/','\\'));

    internal static Dictionary<string,string> Readers(ProjectSession project,CancellationToken token)
    {
        var found=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var providers=project.Assets.Where(a=>Path.GetFileName(a.Name.Replace('\\','/'))
            .Equals("KAGEnvPlayer.tjs",StringComparison.OrdinalIgnoreCase));
        foreach(var group in providers.GroupBy(Scope,StringComparer.OrdinalIgnoreCase)){
            string? id=null;
            foreach(var asset in group){
                token.ThrowIfCancellationRequested();
                if(!Verified(project.Root,asset)){id=null;break;}
                id??=asset.Id;
            }
            if(id!=null)found.Add(group.Key,id);
        }
        return found;
    }

    private static bool Verified(string root,AssetRecord asset)
    {
        try{
            if(!SafeFiles.Within(asset.RawPath,root))return false;
            using var input=File.OpenRead(asset.RawPath);
            if(input.Length is <1 or >2*1024*1024)return false;
            var bytes=new byte[(int)input.Length];input.ReadExactly(bytes);
            if(!Convert.ToHexString(SHA256.HashData(bytes)).Equals(asset.Sha256,StringComparison.OrdinalIgnoreCase))return false;
            var lines=KagScript.Decode(bytes,out _).ReplaceLineEndings("\n").Split('\n');
            const string header="function convertSceneText(array)";
            int start=Array.FindIndex(lines,l=>l.Trim()==header);
            if(start<0 || Array.FindIndex(lines,start+1,l=>l.Trim()==header)>=0)return false;
            int end=Array.IndexOf(lines,"}",start+1);
            if(end<0 || end>128)return false;
            string prefix=string.Join('\n',lines.Take(end+1).Select(s=>s.Trim()).Where(s=>s.Length>0));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix)))==ConverterHash;
        }
        catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException){return false;}
    }

    internal static PsbTextReference? Read(string display,string? search,string? speech,string reader)
    {
        static string JapaneseField(string? value,string display) =>
            !string.IsNullOrWhiteSpace(value) && value!=display && value.Any(c=>c is >= 'ぁ' and <= 'ゖ' or >= 'ァ' and <= 'ヺ') ? value : "";
        string indexed=JapaneseField(search,display),spoken=JapaneseField(speech,display);
        return indexed.Length+spoken.Length>0 ? new(indexed,spoken,reader) : null;
    }
}
