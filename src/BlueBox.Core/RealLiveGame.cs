using System.Text.RegularExpressions;
using static BlueBox.Core.RealLiveBinary;
namespace BlueBox.Core;

internal static class RealLiveGame
{
    internal const string Engine="RealLive / SEEN";
    static bool Equal(string a,string b)=>a.Equals(b,StringComparison.OrdinalIgnoreCase);
    static bool SceneTable(string path){
        using var file=File.OpenRead(path);
        if(file.Length<80464)return false;
        byte[] table=new byte[80000];file.ReadExactly(table);int previous=80000,found=0;
        for(int i=0;i<10000;i++){
            int off=I(table,i*8),len=I(table,i*8+4);if(off==0 && len==0)continue;
            if(off<previous || len<464 || (long)off+len>file.Length)return false;
            previous=checked(off+len);found++;
        }
        return found>0;
    }
    internal static void Promote(ScanInventory scan,List<GameCandidate> result)
    {
        var siglusRoots = result.Where(candidate => candidate.EngineId == SiglusGame.Id).Select(candidate => candidate.Root).ToArray();
        var siglusFiles = scan.Findings.Where(finding => finding.EngineId == SiglusGame.Id)
            .Select(finding => finding.File.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach(var item in scan.Files.Where(f=>Equal(f.Name,"SEEN.TXT")).OrderBy(f=>f.Path.Length)){
            var root=Path.GetDirectoryName(item.Path)!;
            if(result.Any(c=>c.EngineId=="reallive" && SafeFiles.Within(root,c.Root)))continue;
            if(!File.Exists(Path.Combine(root,"GAMEEXE.INI")) || !Directory.Exists(Path.Combine(root,"G00")) || !SceneTable(item.Path))continue;
            var candidates=result.Where(c=>c.EngineId!=SiglusGame.Id && (Equal(c.Root,root)||SafeFiles.Within(c.Root,root))).ToList();
            var candidate=candidates.FirstOrDefault(c=>Equal(c.Root,root))??new GameCandidate{Root=root};
            foreach(var old in candidates)result.Remove(old);
            candidate.Engine=Engine;candidate.EngineId="reallive";candidate.Title=Path.GetFileName(root);
            candidate.CanExtract=true;candidate.Score=100;candidate.Confidence="confirmed";
            candidate.Capability="按 SEEN 场景、G00 区域和 OVK 轨道提取，核对鉴赏表与剧情语音。";
            candidate.Packages=SafeFiles.EnumerateFiles(root).Where(p=>Include(root,p) && !siglusFiles.Contains(p) &&
                !siglusRoots.Any(siglus=>!Equal(siglus,root) && SafeFiles.Within(siglus,root) && SafeFiles.Within(p,siglus)))
                .OrderBy(p=>p,StringComparer.OrdinalIgnoreCase).ToList();
            candidate.LooseVideos=[];candidate.PackageCoverage=Coverage(root,candidate.Packages);
            candidate.EstimatedEntries=candidate.PackageCoverage.Sum(c=>c.DirectoryEntries)+candidate.Packages.Count-candidate.PackageCoverage.Count;
            result.Insert(0,candidate);
        }
    }
    static List<PackageCoverage> Coverage(string root,IEnumerable<string> paths){
        var result=new List<PackageCoverage>();
        foreach(string path in paths){
            bool seen=Equal(Path.GetFileName(path),"SEEN.TXT");
            if(!seen && !Equal(Path.GetExtension(path),".ovk"))continue;
            using var input=File.OpenRead(path);int count=0;bool readable=false;
            if(seen && SceneTable(path)){
                var b=new byte[80000];input.ReadExactly(b);
                for(int i=0;i<10000;i++)if(I(b,i*8)!=0)count++;
                readable=true;
            }else if(!seen && input.Length>=4){
                var header=new byte[4];input.ReadExactly(header);count=I(header,0);
                if(count is >0 and <=200000 && 4L+16L*count<=input.Length){
                    byte[] entries=new byte[16*count];input.ReadExactly(entries);readable=true;
                    for(int i=0;i<count;i++){
                        long length=BitConverter.ToUInt32(entries,16*i),off=BitConverter.ToUInt32(entries,16*i+4);
                        if(off<4+entries.Length || off>input.Length-length){readable=false;break;}
                    }
                }
            }
            result.Add(new(){Source=Path.GetRelativePath(root,path),Format=seen?"SEEN 场景表":"OVK",DirectoryReadable=readable,
                DirectoryEntries=readable?count:0,ContentEntries=readable?count:0});
        }
        return result;
    }
    static bool Include(string root,string path){
        string relative=Path.GetRelativePath(root,path).Replace('\\','/').ToLowerInvariant();
        var first=relative.Split('/')[0];
        if(first=="clfvbak")return relative.EndsWith(".g00")||relative.EndsWith("seen.txt")||relative.EndsWith("gameexe.ini");
        return first is "g00" or "g00_sc" or "koe" or "bgm" or "wav" or "mov" or "gan" or "dat" or "sys" ||
            relative is "seen.txt" or "gameexe.ini" or "seen_sc.bin" or "lbex_sc.ini" || Regex.IsMatch(relative,@"^seen\d+\.txt$");
    }
    internal static string Registry(string root){
        string ini=Path.Combine(root,"GAMEEXE.INI");
        Require(new FileInfo(ini).Length<=2*1024*1024,"配置文件过大");
        return Regex.Match(File.ReadAllText(ini,DataJson.Japanese),@"(?im)^\s*#REGNAME\s*=\s*""([^""]+)""").Groups[1].Value;
    }
    internal static IEnumerable<ResourceSlice> Read(GameCandidate game,CancellationToken token,Action<string,string,string>? rejected)
    {
        var album=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(string p in game.Packages.Where(x=>Equal(Path.GetExtension(x),".cgm"))){
            try{album.UnionWith(Album(p));}catch(InvalidDataException ex){rejected?.Invoke(p,Path.GetFileName(p),ex.Message);}
        }
        string registry=Registry(game.Root);
        var roles=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        string main=Path.Combine(game.Root,"SEEN.TXT");
        if(new FileInfo(main).Length<=256*1024*1024){
            var table=File.ReadAllBytes(main);
            for(int i=0;i<10000;i++){
                int off=I(table,i*8),len=I(table,i*8+4);if(len==0)continue;
                try{RealLiveScenario.Graphics(Scene(table,off,len,registry),roles);}catch(InvalidDataException){ }
            }
        }
        foreach(string path in game.Packages){
            bool yieldFailed=false;
            token.ThrowIfCancellationRequested();Require(SafeFiles.Within(path,game.Root),"来源路径越界");
            string name=Path.GetFileName(path),ext=Path.GetExtension(path).ToLowerInvariant();
            long length=new FileInfo(path).Length;
            var entries=One();
            using var it=entries.GetEnumerator();
            while(true){
                ResourceSlice row;
                try{if(!it.MoveNext())break;row=it.Current;}
                catch(Exception ex) when(ex is InvalidDataException or OverflowException or ArgumentOutOfRangeException or EndOfStreamException){
                    rejected?.Invoke(path,name,ex.Message);yieldFailed=true;break;
                }
                yield return row;
            }
            if(yieldFailed){yield return new(path,name,0,length,Decoder:"保留未解码原件");}
            IEnumerable<ResourceSlice> One(){
                if(ext==".ovk"){
                    foreach(var row in IndexedAudioAndPack.Read(path,true,token,rejected))yield return row;
                    yield break;
                }
                if(ext==".g00"){
                    Require(length<=256*1024*1024,"G00 超过限额");var b=File.ReadAllBytes(path);
                    int count=b.Length>=9 && b[0]==2?I(b,5):1;int emitted=0;
                    foreach(var f in RealLiveRaster.Frames(b)){
                        token.ThrowIfCancellationRequested();
                        string stem=Path.GetFileNameWithoutExtension(name);
                        string file=(count==1?stem:$"{stem}.r{f.Index:D3}")+".png";
                        yield return new(path,file,0,length,PgdPng.Encode(f.Raster,token),"G00-"+b[0]){
                            OriginalName=name,ArchiveIndex=f.Index,Role=album.Contains(stem)?"CG":roles.GetValueOrDefault(stem)==2 && b[0]==2 && Regex.IsMatch(stem,@"^CG[A-Z]{2}\d",RegexOptions.IgnoreCase)?"立绘":
                                roles.GetValueOrDefault(stem)==1 && stem.StartsWith("BG",StringComparison.OrdinalIgnoreCase)?"背景":
                                Regex.IsMatch(stem,@"^CG[A-Z]{2}\d",RegexOptions.IgnoreCase)?"立绘候选":"其他图像",
                            FrameInfo=$"G00/{b[0]} 区域 {f.Index+1}/{count} 画布 {U(b,1)}×{U(b,3)} 原点 {f.OriginX},{f.OriginY}",
                            X=f.X,Y=f.Y,W=f.Raster.Width,H=f.Raster.Height};
                        emitted++;
                    }
                    Require(emitted>0,"G00 未找到非空区域");yield break;
                }
                if(ext==".nwa"){
                    Require(length<256*1024*1024,"NWA 超过限额");
                    yield return new(path,Path.ChangeExtension(name,".wav"),0,length,RealLiveNwa.Wave(File.ReadAllBytes(path),token),"NWA-PCM"){OriginalName=name};yield break;
                }
                if(Equal(name,"SEEN.TXT")||Regex.IsMatch(name,@"^seen\d+\.txt$",RegexOptions.IgnoreCase)){
                    Require(length<=256*1024*1024,"SEEN 超过限额");var b=File.ReadAllBytes(path);
                    bool table=Equal(name,"SEEN.TXT");
                    if(table)Require(SceneTable(path),"SEEN 目录范围不符");
                    for(int i=0;i<(table?10000:1);i++){
                        int off=table?I(b,8*i):0,len=table?I(b,8*i+4):b.Length;if(len==0)continue;
                        string label=table?$"SEEN{i:D4}":Path.GetFileNameWithoutExtension(name).ToUpperInvariant();
                        byte[] data;
                        try{data=Scene(b,off,len,registry);}
                        catch(InvalidDataException ex){rejected?.Invoke(path,label,ex.Message);continue;}
                        int tableAt=I(b,off+8),markers=I(b,off+12);
                        Require(tableAt>=0 && markers>=0 && 4L*markers<=len-tableAt,"已读标记表范围不符");
                        if(markers>0)yield return new(path,label+".kidoku",off+tableAt,4L*markers,Decoder:"SEEN-已读表"){ArchiveIndex=i};
                        yield return new(path,label+".rlbc",off,len,data,"RealLive-SEEN"){ArchiveIndex=i};
                    }
                    yield break;
                }
                yield return new(path,name,0,length,Decoder:"原格式");
            }
        }
    }
    internal static void Classify(AssetRecord a,ResourceSlice s){
        string top=a.Package.Split('\\','/')[0].ToLowerInvariant();
        if(s.Role.Length>0){
            a.Kind="image";a.Category=s.Role;a.OffsetX=s.X;a.OffsetY=s.Y;a.Width=s.W;a.Height=s.H;a.ImageVariant=s.FrameInfo;
        }else if(s.Decoder=="OVK-Vorbis"){a.Kind="audio";a.Category="语音";}
        else if(a.Kind=="audio" || s.Decoder=="NWA-PCM"){a.Kind="audio";a.Category=top=="bgm"?"音乐":"音效";}
        else if(s.Decoder=="RealLive-SEEN"){a.Kind="script";a.Category=top=="seen.txt"?"剧情脚本":"其他版本脚本";}
        if(s.Decoder=="保留未解码原件"){a.Kind="other";a.Category="待解码资源";}
        if(top=="clfvbak" && a.Kind=="image")a.Category="备份版图像";
    }
}
