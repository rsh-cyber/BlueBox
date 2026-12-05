namespace BlueBox.Core;

public sealed class KagImageUsage
{
    public string Background { get; set; } = "";
    public string Foreground { get; set; } = "";
    public string Gallery { get; set; } = "";
    public string Thumbnail { get; set; } = "";
}

public sealed class KagLayout
{
    public Dictionary<string,KagImageUsage> Images { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string,string> NextScene { get; set; } = new(StringComparer.Ordinal);
    public int AmbiguousImages { get; set; }
}

internal static partial class KagScript
{
    // Only literal storage arguments are eligible. A basename shared by packages is ambiguous.
    private sealed class StorageIndex
    {
        private readonly Dictionary<string,AssetRecord?> entries=new(StringComparer.OrdinalIgnoreCase);
        internal StorageIndex(IEnumerable<AssetRecord> assets)
        {
            foreach(var asset in assets){
                string path=Key(asset.Name),leaf=Path.GetFileName(path);
                foreach(string key in new[]{path,Path.ChangeExtension(path,null)!,leaf,Path.GetFileNameWithoutExtension(leaf)}){
                    if(entries.TryGetValue(key,out var prior) && prior!=asset)entries[key]=null;
                    else entries.TryAdd(key,asset);
                }
            }
        }
        internal bool Find(string name,out AssetRecord? asset)
        {
            asset=null;
            if(name.Length is 0 or >512 || name.IndexOfAny(['&','%','*','|',':','?','#'])>=0)return false;
            var key=Key(name);
            return !key.Split('/').Any(s=>s is "" or "." or "..") && entries.TryGetValue(key,out asset);
        }
    }

    private sealed class LayoutCollector(ProjectSession project)
    {
        private readonly StorageIndex images=new(project.Assets.Where(a=>a.Kind=="image"));
        private readonly StorageIndex scenes=new(project.Assets.Where(a=>a.Name.EndsWith(".ks",StringComparison.OrdinalIgnoreCase)));
        internal KagLayout Result { get; }=new();

        internal void InspectAlbums(IEnumerable<Script> scripts,CancellationToken token)=>Album.Inspect(scripts,images,Result,token);

        internal void Inspect(AssetRecord script,string body,CancellationToken token)
        {
            if(KirikiriAssets.TextRole(script.Name)!="script-text")return;
            using var lines=new StringReader(body);
            string block="",tail="";bool branch=false;int number=0;
            while(lines.ReadLine() is string raw){
                number++;token.ThrowIfCancellationRequested();
                string line=raw.Trim();
                if(line.Length==0 || line.StartsWith(';'))continue;
                if(line.StartsWith('*')){if(tail.Length>0)branch=true;tail="";continue;}
                foreach(var tag in Tokens(line)){
                    if(block.Length>0){if(tag.Name==block)block="";continue;}
                    if(tag.Name is "macro" or "ignore" or "iscript"){
                        block=tag.Name=="macro"?"endmacro":tag.Name=="ignore"?"endignore":"endscript";
                        tail="";if(tag.Name=="iscript")branch=true;continue;
                    }
                    if(tag.Name.Length==0 && string.IsNullOrWhiteSpace(tag.Data))continue;
                    if(tail.Length>0)branch=true; // A nonterminal jump may bypass the rest of the file.
                    tail="";
                    if(tag.Name is "call" or "return" or "link" or "select" or "if" or "elsif" or "else" or "s" or "eval")branch=true;
                    if(tag.Name=="jump"){
                        if(Value(tag,"target").Length==0 && Value(tag,"cond").Length==0 &&
                           scenes.Find(Value(tag,"storage"),out var scene) && scene!=null && scene.Id!=script.Id)tail=scene.Id;
                        else branch=true;
                        continue;
                    }
                    if(Value(tag,"cond").Length!=0)continue;
                    bool background;
                    string command;
                    if(tag.Name=="image"){
                        string layer=Value(tag,"layer");
                        background=layer.Equals("base",StringComparison.OrdinalIgnoreCase);
                        if(!background && (!int.TryParse(layer,out int slot)||slot<0))continue;
                        command="image layer="+layer;
                    }else if(tag.Name=="fg" && int.TryParse(Value(tag,"index"),out _) &&
                             int.TryParse(Value(tag,"vcenter"),out _)){background=false;command="fg storage / index / vcenter";}
                    else if(tag.Name=="bg" && Value(tag,"rule").Length>0 && int.TryParse(Value(tag,"time"),out _)){
                        background=true;command="bg storage / rule / time";
                    }else continue;
                    if(!images.Find(Value(tag,"storage"),out var asset))continue;
                    if(asset==null){Result.AmbiguousImages++;continue;}
                    if(tag.Name is "fg" or "bg" && !Path.GetFileNameWithoutExtension(asset.Package).Equals(tag.Name,StringComparison.OrdinalIgnoreCase))continue;
                    if(!Result.Images.TryGetValue(asset.Id,out var use))Result.Images[asset.Id]=use=new();
                    string location=$"{script.Id} · 第 {number} 行 {command}";
                    if(background && use.Background.Length==0)use.Background=location;
                    if(!background && use.Foreground.Length==0)use.Foreground=location;
                }
            }
            if(!branch && block.Length==0 && tail.Length>0)Result.NextScene[script.Id]=tail;
        }
    }

    internal static KagLayout ExistingLayout(ProjectSession project,CancellationToken token)
    {
        var collector=new LayoutCollector(project);
        long remaining=48*1024*1024;
        var scripts=new List<Script>();
        foreach(var asset in project.Assets.Where(a=>a.Name.EndsWith(".ks",StringComparison.OrdinalIgnoreCase))){
            token.ThrowIfCancellationRequested();
            try{
                ProjectOrganizer.CheckPath(project.Root,asset.RawPath);
                long length=new FileInfo(asset.RawPath).Length;
                if(length>MaxScript || length>remaining || SafeFiles.HashFile(asset.RawPath)!=asset.Sha256)continue;
                string body=Decode(File.ReadAllBytes(asset.RawPath),out _);
                if(body.Length>remaining)continue;
                remaining-=Math.Max(length,body.Length);
                scripts.Add(new(asset,body,""));
                collector.Inspect(asset,body,token);
            }catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException){ }
        }
        collector.InspectAlbums(scripts,token);
        return collector.Result;
    }
}
