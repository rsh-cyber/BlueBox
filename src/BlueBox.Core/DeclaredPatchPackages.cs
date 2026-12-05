using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

public sealed record PatchDistributionProof(string Package,string ScriptSet,string Document,int Line,string DocumentHash,
    string? Inventory=null,int? InventoryLine=null,string? InventoryHash=null,string? Launcher=null,string? VirtualMember=null);

internal static class DeclaredPatchPackages
{
    private static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;
    private const int MaxDoc=256*1024;
    private const RegexOptions Options=RegexOptions.IgnoreCase|RegexOptions.CultureInvariant;
    private const string Translation=@"(?:汉化|漢化|中文化|中国[語语]化|(?:简体|繁體|中文|Chinese)\s*(?:版补丁|補丁|补丁|translation(?:\s+patch)?|patch))";
    private static readonly Regex TranslationName=new(Translation,Options);
    private static readonly Regex Removal=new(@"(?:卸[载載]|移除|uninstall|remove|アンインストール)",Options);
    private static readonly Regex FileList=new(@"^\s*(?:(?:[-#*]\s*)|【|\[)*(?:"+Translation+@")(?:版)?\s*(?:补丁|補丁|patch)?\s*(?:(?:文件|檔案|档案|files?)\s*(?:清[单單]|列表|list)?|清[单單]|包名|封包)\s*(?:】|\])?\s*[:：]?\s*(?<item>.*?)\s*$",Options);
    private static readonly Regex LaunchLine=new(@"(?:汉化|漢化|中文|Chinese|中国語).{0,24}(?:运行|運行|启[动動]|啟動|程序|程式|执行|執行|launcher|executable)|(?:运行|運行|启[动動]|啟動|launch|run).{0,20}(?:汉化|漢化|中文|Chinese)",Options);
    private static readonly Regex DeleteLine=new(@"^@?(?:del|erase)\s+(?:(?:/[qf])\s+)*(?:""(?<file>[^""]+)""|(?<file>\S+))\s*$",Options);
    private static readonly Regex PassiveLine=new(@"^@?(?:echo(?:\.|\s.*)?|pause(?:\s*>\s*nul)?|rem(?:\s.*)?|::.*|setlocal|endlocal|exit(?:\s+/b)?(?:\s+\d+)?)$",Options);
    private static readonly Regex MountedPatchName=new(@"\Apatch(?:[0-9]+)?\.xp3\z",Options);
    private sealed record Document(string Name,byte[] Bytes,string[] Lines,string Hash);
    private static string? Literal(string operand){
        string p=operand.Trim().Replace('\\','/');
        if(p.StartsWith("./",StringComparison.Ordinal))p=p[2..];
        if(p.Length==0 || p.Length>240 || Path.IsPathRooted(p) || p.IndexOfAny(['*','?','%','!','&','|','<','>',':','"','^'])>=0 ||
            p.Split('/').Any(c=>c.Length==0 || c is ".." or "."))return null;
        return p;
    }
    private static Document? Read(string path,string root){
        ProjectOrganizer.CheckPath(root,path);
        using var f=File.OpenRead(path);
        if(f.Length is <1 or >MaxDoc)return null;
        var bytes=new byte[(int)f.Length];f.ReadExactly(bytes);
        string body;
        if(bytes.AsSpan().StartsWith(new byte[]{0xff,0xfe}) || bytes.AsSpan().StartsWith(new byte[]{0xfe,0xff}))
            body=KagScript.Decode(bytes,out _);
        else{
            try{body=new UTF8Encoding(false,true).GetString(bytes);}
            catch(DecoderFallbackException){body=Encoding.GetEncoding(936,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback).GetString(bytes);}
        }
        if(body.Any(c=>char.IsControl(c) && c is not ('\r' or '\n' or '\t')))return null;
        return new(Path.GetRelativePath(root,path).Replace('\\','/'),bytes,body.TrimStart('\uFEFF').ReplaceLineEndings("\n").Split('\n'),Convert.ToHexString(SHA256.HashData(bytes)));
    }
    internal static bool InDocumentScope(string package,PatchDistributionProof proof){
        string? folder=Path.GetDirectoryName(proof.Document)?.Replace('\\','/');
        string? relative=Literal(package);
        return relative!=null && (string.IsNullOrEmpty(folder) || relative.StartsWith(folder+"/",StringComparison.OrdinalIgnoreCase));
    }
    internal static string? MountedPatchMember(AssetRecord asset)=>asset.ArchiveLayout==Xp3Archive.VirtualBoxExternalLayout &&
        asset.ArchiveMember is {} member && MountedPatchName.IsMatch(member)?member:null;
    private static string Cached(string root,string hash)=>SafeFiles.Child(root,Path.Combine("诊断","补丁发行资料",hash+".bin"));
    private static bool CacheOK(string root,string hash){
        if(hash.Length!=64 || !hash.All(char.IsAsciiHexDigit))return false;
        string p=Cached(root,hash);ProjectOrganizer.CheckPath(root,p);
        return File.Exists(p) && new FileInfo(p).Length<=MaxDoc && Names.Equals(SafeFiles.HashFile(p),hash);
    }
    private static void Capture(string root,Document doc){
        string path=Cached(root,doc.Hash);ProjectOrganizer.CheckPath(root,path);
        SafeFiles.WriteNew(path,doc.Bytes);
    }
    private static Dictionary<string,int>? RemovalList(Document doc){
        bool translate=TranslationName.IsMatch(Path.GetFileName(doc.Name)),remove=Removal.IsMatch(Path.GetFileName(doc.Name));
        var files=new Dictionary<string,int>(Names);
        for(int i=0;i<doc.Lines.Length;i++){
            string line=doc.Lines[i].Trim();if(line.Length==0)continue;
            if(PassiveLine.IsMatch(line)){
                if(line.TrimStart('@').StartsWith("echo ",StringComparison.OrdinalIgnoreCase) && !line.Contains('&') && !line.Contains('|')){
                    translate|=TranslationName.IsMatch(line);remove|=Removal.IsMatch(line);
                }
                // A second shell command or a change of context invalidates directory assumptions.
                if(line.IndexOfAny(['&','|','^'])>=0)return null;
                continue;
            }
            var match=DeleteLine.Match(line);
            if(!match.Success || Literal(match.Groups["file"].Value) is not {} name)return null;
            files.TryAdd(name,i+1);
        }
        return translate && remove ? files : null;
    }
    private static int LauncherLine(Document doc,string launcher){
        for(int i=0;i<doc.Lines.Length;i++){
            string line=doc.Lines[i];
            if(line.Length>2048 || !LaunchLine.IsMatch(line) || Regex.IsMatch(line,@"不要|不得|勿|禁止|do not|never",Options))continue;
            if(Regex.IsMatch(line,@"(?<![\w./\\-])"+Regex.Escape(launcher)+@"(?![\w./\\-])",Options))return i+1;
        }
        return 0;
    }
    private static IEnumerable<(string Name,int Line)> Listed(Document doc){
        bool list=false;
        for(int i=0;i<doc.Lines.Length;i++){
            string line=doc.Lines[i].Trim();
            if(line.Length>1024){list=false;continue;}
            var header=FileList.Match(line);
            if(header.Success){list=true;line=header.Groups["item"].Value;if(line.Length==0)continue;}
            else if(!list)continue;
            string item=line.TrimStart('-','•',' ','\t').Trim('"','\u201c','\u201d','\u3010','\u3011','\u300c','\u300d','\u0060');
            string? name=Literal(item);
            if(name==null || Path.GetExtension(name).Length<2){list=false;continue;}
            yield return(name,i+1);
        }
    }

    internal static Dictionary<string,PatchDistributionProof> Find(ProjectSession project,IEnumerable<AssetRecord> assets,CancellationToken token){
        var groups=assets.GroupBy(a=>a.Package,Names).Where(g=>Literal(g.Key)!=null && Path.HasExtension(g.Key)).ToArray();
        var result=new Dictionary<string,PatchDistributionProof>(Names);
        if(groups.Length==0)return result;
        var identities=groups.ToDictionary(g=>g.Key,g=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n',g.OrderBy(a=>a.Id,StringComparer.Ordinal).Select(a=>a.Id+"\t"+a.Sha256))))),Names);
        var virtualGroups=groups.Where(g=>g.Any(a=>a.ArchiveLayout==Xp3Archive.VirtualBoxExternalLayout)).ToArray();
        var virtualPackages=virtualGroups.Select(g=>g.Key).ToHashSet(Names);
        var mounts=new Dictionary<string,string>(Names);
        if(project.Document.Engine=="Kirikiri / XP3"){
            foreach(var group in virtualGroups){
                var members=group.Select(MountedPatchMember).Distinct(Names).Take(2).ToArray();
                if(members.Length==1 && members[0] is {} member)mounts.Add(group.Key,member);
            }
        }
        string source=project.Document.SourceRoot;
        if(string.IsNullOrWhiteSpace(source) || !Path.IsPathFullyQualified(source) || !Directory.Exists(source)){
            foreach(var proof in project.Document.PatchDistributions??[]){
                if(identities.GetValueOrDefault(proof.Package)!=proof.ScriptSet)continue;
                bool stored=proof.VirtualMember is {} member
                    ? Names.Equals(member,mounts.GetValueOrDefault(proof.Package)) && Names.Equals(proof.Document,proof.Package) &&
                      proof.DocumentHash.Length==64 && proof.DocumentHash.All(char.IsAsciiHexDigit)
                    : !virtualPackages.Contains(proof.Package) && CacheOK(project.Root,proof.DocumentHash) &&
                      (proof.InventoryHash==null || CacheOK(project.Root,proof.InventoryHash));
                if(stored)result.TryAdd(proof.Package,proof);
            }
            return result;
        }
        var locations=new Dictionary<string,Dictionary<string,string>>(Names);
        foreach(string key in identities.Keys.Where(key=>!virtualPackages.Contains(key))){
            string package=Path.GetFullPath(Path.Combine(source,key));
            if(!SafeFiles.Within(package,source) || !File.Exists(package))continue;
            string parent=Path.GetDirectoryName(package)!;
            foreach(string dir in new[]{source,parent}.Distinct(Names)){
                if(!locations.TryGetValue(dir,out var names))locations[dir]=names=new(Names);
                names[Path.GetRelativePath(dir,package).Replace('\\','/')]=key;
            }
        }
        var verifiedPackages=new Dictionary<string,bool>(Names);
        bool SameExtractedPackage(string key){
            if(verifiedPackages.TryGetValue(key,out bool prior))return prior;
            string path=Path.GetFullPath(Path.Combine(source,key));
            ProjectOrganizer.CheckPath(source,path);
            bool ok=project.Document.SourceFingerprints.TryGetValue(path,out var expected) && expected?.Length==64 &&
                Names.Equals(SafeFiles.HashFile(path),expected);
            return verifiedPackages[key]=ok;
        }
        foreach(var (key,member) in mounts){
            token.ThrowIfCancellationRequested();
            try{
                string path=SafeFiles.Child(source,key);
                if(File.Exists(path) && SameExtractedPackage(key) && Xp3Archive.TryGetVirtualMember(path,out string? verified,token) &&
                    Names.Equals(member,verified))
                    result.Add(key,new(key,identities[key],key,0,project.Document.SourceFingerprints[path],VirtualMember:member));
            }catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException){ }
        }
        foreach(var (dir,names) in locations){
            token.ThrowIfCancellationRequested();
            try{
                if(Names.Equals(dir,source)){
                    if((File.GetAttributes(dir)&FileAttributes.ReparsePoint)!=0)continue;
                }else ProjectOrganizer.CheckPath(source,dir);
                var paths=Directory.EnumerateFiles(dir,"*",new EnumerationOptions{AttributesToSkip=FileAttributes.ReparsePoint})
                    .Where(p=>Path.GetExtension(p).ToLowerInvariant() is ".txt" or ".md" or ".bat" or ".cmd").Take(129).ToArray();
                if(paths.Length>128)continue;
                var docs=new List<Document>();var inventories=new List<Document>();int bytes=0;
                foreach(var path in paths.Order(StringComparer.Ordinal)){
                    token.ThrowIfCancellationRequested();
                    Document? doc;
                    try{doc=Read(path,source);}
                    catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException){continue;}
                    if(doc==null)continue;
                    if((bytes+=doc.Bytes.Length)>4*1024*1024)break;
                    if(Path.GetExtension(path).ToLowerInvariant() is ".bat" or ".cmd")inventories.Add(doc);else docs.Add(doc);
                }
                if(bytes>4*1024*1024)continue;
                foreach(var doc in docs)
                    foreach(var (name,line) in Listed(doc))
                        if(names.TryGetValue(name,out var key) && !result.ContainsKey(key) && SameExtractedPackage(key)){
                            Capture(project.Root,doc);
                            result[key]=new(key,identities[key],doc.Name,line,doc.Hash);
                        }
                foreach(var inv in inventories){
                    var removed=RemovalList(inv);
                    if(removed==null)continue;
                    foreach(string launcher in removed.Keys.Where(k=>k.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))){
                        string path=Path.Combine(dir,launcher);
                        if(!SafeFiles.Within(path,source) || !File.Exists(path))continue;
                        ProjectOrganizer.CheckPath(source,path);
                        var witness=docs.Select(d=>(d,line:LauncherLine(d,launcher))).FirstOrDefault(v=>v.line>0);
                        if(witness.d==null)continue;
                        foreach(var (name,line) in removed)
                            if(names.TryGetValue(name,out var key) && !result.ContainsKey(key) && SameExtractedPackage(key)){
                                Capture(project.Root,witness.d);Capture(project.Root,inv);
                                result[key]=new(key,identities[key],witness.d.Name,witness.line,witness.d.Hash,inv.Name,line,inv.Hash,launcher);
                            }
                    }
                }
            }catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException){continue;}
        }
        return result;
    }
}
