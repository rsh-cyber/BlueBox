using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal sealed class ScanInventory
{
    private static readonly HashSet<string> SkipDirectories = new(StringComparer.OrdinalIgnoreCase)
    { ".git", ".svn", "node_modules", "__pycache__", "DirectX", "_CommonRedist", "redist", "vcredist",
      "shadercache", "全cg存档", "06_测试软件输出", "分析辅助" };
    private static readonly Regex BackupDistributionDirectory = new(
        @"(?:备份|備份|バックアップ|(?:^|[ _().\[\]（）-])backups?)[)）\]]?(?:\s*(?:\([^()]*\)|（[^（）]*）|\[[^\[\]]*\]))*\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> CommonMedia = new(StringComparer.OrdinalIgnoreCase)
    { ".wav", ".ogg", ".mp3", ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".mp4", ".avi", ".wmv" };
    private readonly Dictionary<string,int> _samples = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationToken _token;
    private readonly Lazy<Xp3CxCatalog.Snapshot> _xp3Profiles;
    private readonly HashSet<string>? _excludedSourceFiles;
    private long _fullTextProbeBytes;
    private readonly Dictionary<string,string> _companionRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,string> _contentRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,List<ScanFile>> _directories = new(StringComparer.OrdinalIgnoreCase);
    public Func<string,byte[],string?>? ChooseReader { get; init; }
    public ScanResult Report { get; }
    public List<ScanFile> Files { get; } = [];
    public List<ExecutableHint> Executables { get; } = [];
    public List<FormatFinding> Findings { get; } = [];
    public CancellationToken Token => _token;
    internal Xp3CxCatalog.Snapshot Xp3Profiles => _xp3Profiles.Value;
    public string Selected => Report.SelectedFolder;
    public ScanInventory(string folder, CancellationToken token, IReadOnlyList<string>? excludedSourceFiles = null)
    {
        _token=token; Report=new() { SelectedFolder=System.IO.Path.GetFullPath(folder) };
        _xp3Profiles=new(() => Xp3CxCatalog.Load(token));
        if(!Directory.Exists(Selected)) throw new DirectoryNotFoundException("选择的文件夹不存在。");
        if (excludedSourceFiles is { Count: > 0 })
        {
            _excludedSourceFiles = new(StringComparer.OrdinalIgnoreCase);
            foreach (string file in excludedSourceFiles)
            {
                if (string.IsNullOrWhiteSpace(file)) throw new ArgumentException("排除路径不能为空。");
                string path = Path.GetFullPath(file, Selected);
                if (!SafeFiles.Within(path, Selected)) throw new ArgumentException("排除路径须在所选目录下。");
                _excludedSourceFiles.Add(path);
            }
        }
    }
    public void Collect(IProgress<WorkProgress>? progress, int maximumFiles = 200_000, int maximumDepth = 10,
        int? maximumEntries = null)
    {
        var queue=new Queue<(string Path,int Depth)>(); queue.Enqueue((Selected,0));
        int excluded=0, entries=0;
        while(queue.Count>0)
        {
            _token.ThrowIfCancellationRequested();var item=queue.Dequeue();
            try
            {
                foreach(var entry in new DirectoryInfo(item.Path).EnumerateFileSystemInfos())
                {
                    _token.ThrowIfCancellationRequested();
                    if (maximumEntries is int limit && ++entries > limit)
                    { Report.Truncated = true; queue.Clear(); break; }
                    if (_excludedSourceFiles?.Contains(entry.FullName) == true) { excluded++; continue; }
                    try
                    {
                        if((entry.Attributes&FileAttributes.ReparsePoint)!=0){Report.SkippedDirectories++;continue;}
                        if((entry.Attributes&FileAttributes.Directory)!=0)
                        {
                            if(SkipDirectories.Contains(entry.Name)||entry.Name.StartsWith("save",StringComparison.OrdinalIgnoreCase))
                            {Report.SkippedDirectories++;continue;}
                            if(item.Depth>=maximumDepth){Report.DepthLimited=true;continue;}
                            queue.Enqueue((entry.FullName,item.Depth+1));
                        }
                        else
                        {
                            var info=(FileInfo)entry;
                            if (IsBackupDistribution(Selected, info.FullName)) continue;
                            if(Files.Count>=maximumFiles){Report.Truncated=true;queue.Clear();break;}
                            var file=new ScanFile {Path=info.FullName,Length=info.Length};Files.Add(file);
                            if(!_directories.TryGetValue(file.Directory,out var list))_directories[file.Directory]=list=[];
                            list.Add(file);
                        }
                    }
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){Note("无法访问："+entry.FullName);}
                }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){Note("跳过无法访问的目录："+item.Path);}
            if(Files.Count%200==0)progress?.Report(new(){Stage="目录清点",Message="已发现 "+Files.Count.ToString("N0")+" 个文件"});
        }
        var updateCopies = YurisUpdateDistributions.FindCopies(this);
        if (updateCopies.Count > 0)
        {
            Files.RemoveAll(updateCopies.Contains);
            foreach (string directory in updateCopies.Select(file => file.Directory).Distinct(StringComparer.OrdinalIgnoreCase))
                DirectFiles(directory).RemoveAll(updateCopies.Contains);
            Note($"已核对并排除 {updateCopies.Count} 个与安装内容相同的 YU-RIS 更新分发副本。");
        }
        Report.FilesVisited=Files.Count;
        if (excluded > 0) Note($"已按显式路径跳过 {excluded} 个源目录条目。");
    }

    internal static bool IsBackupDistribution(string root, string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".exe" or ".zip" or ".rar" or ".7z")) return false;
        // Only ancestor folders below the selected root qualify, so a backup selected directly can be scanned.
        string directory = Path.GetRelativePath(root, Path.GetDirectoryName(path)!);
        return directory.Split(Path.DirectorySeparatorChar).Any(part => BackupDistributionDirectory.IsMatch(part));
    }

    public void Inspect(IProgress<WorkProgress>? progress)
    {
        foreach(var file in Files.Where(f=>f.Extension==".exe"))
        {
            _token.ThrowIfCancellationRequested();
            var exe=InspectExecutable(file);Executables.Add(exe);
            int knownOverlay=Findings.Count;
            if(exe.ValidPe&&exe.OverlayBytes>0)
            {
                var head=Read(file,exe.OverlayOffset,(int)Math.Min(4096,exe.OverlayBytes));
                FormatProbes.InspectOverlay(this,file,head,exe.OverlayOffset);
            }
            if(Findings.Count==knownOverlay && file.Length>=64)
            {
                var head=Read(file,0,(int)Math.Min(4096,file.Length));
                CatalogArchives.Inspect(this,file,head,executableArchivesOnly:true);
            }
        }
        var owned = SiglusGame.Register(this);
        owned.UnionWith(UnityGame.Register(this));
        var ordered=Files.Where(f=>f.Extension!=".exe" && !owned.Contains(f.Path)).OrderBy(f=>CommonMedia.Contains(f.Extension)?2:f.Length>=65536?0:1);
        foreach(var file in ordered)
        {
            _token.ThrowIfCancellationRequested();
            if(CommonMedia.Contains(file.Extension))
            {
                var key=file.Directory+"|"+file.Extension;_samples.TryGetValue(key,out var sampled);
                if(sampled>=4)continue;_samples[key]=sampled+1;
            }
            var head=Read(file,0,(int)Math.Min(WrappedPictures.ProbeLength(file.Extension),file.Length));
            if(head.Length==0)
            {
                if(file.Length==0 && (file.Extension==".webp" || file.Extension==".dat" && File.Exists(Path.ChangeExtension(file.Path,".ext"))))
                    CatalogArchives.Inspect(this,file,head);
                continue;
            }
            FormatProbes.Inspect(this,file,head);
            if(Report.HeadersChecked%200==0)progress?.Report(new(){Stage="识别引擎与入口",Message="已检查 "+Report.HeadersChecked.ToString("N0")+" 个文件头"});
        }
    }
    public byte[] Read(ScanFile file,long offset,int count,bool wholeFile=false)
    {
        _token.ThrowIfCancellationRequested();
        if(offset<0||count<=0||offset>file.Length||count>file.Length-offset)return [];
        if(wholeFile ? _fullTextProbeBytes+count>16L*1024*1024 :
            Report.HeadersChecked>=40000||Report.HeaderBytesRead+count>32L*1024*1024)
        {Report.ProbeLimited=true;return [];}
        try
        {
            using var stream=new FileStream(file.Path,FileMode.Open,FileAccess.Read,wholeFile?FileShare.Read:FileShare.ReadWrite);
            if(wholeFile && (offset!=0 || stream.Length!=count))return [];
            stream.Position=offset;var data=new byte[count];stream.ReadExactly(data);
            if(wholeFile)_fullTextProbeBytes+=count;
            else {Report.HeadersChecked++;Report.HeaderBytesRead+=count;}
            return data;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){Note("无法检查文件头："+file.Path);return [];}
    }
    public void AddCompanionRoot(string directory,string root) => _companionRoots[directory]=root;
    internal void AddContentRoot(string directory,string root) => _contentRoots.TryAdd(directory,root);
    public List<ScanFile> DirectFiles(string folder)=>_directories.TryGetValue(folder,out var list)?list:[];
    internal void RegisterRenpyRoots()
    {
        foreach (var finding in Findings.Where(finding => finding.EngineId == "renpy" && finding.NativeReadable))
        {
            string root = RootFor(finding.File.Directory);
            if (new DirectoryInfo(root) is not { Name: var name, Parent: { } install } ||
                !name.Equals("game", StringComparison.OrdinalIgnoreCase) || !Inside(install.FullName) ||
                DirectFiles(root).Any(file => file.Extension == ".exe"))
                continue;
            AddContentRoot(root, install.FullName);
        }
    }
    public string RootFor(FormatFinding finding)
    {
        if (finding.RecognitionRoot is { } verified && Inside(verified)) return verified;
        string root = RootFor(finding.File.Directory);
        if(finding.ReaderKey=="BIN/HED" && LegacyArchives.ElfHedMap(finding.File.Path,Selected) is {} map &&
            !SafeFiles.Within(map,root))return Path.GetDirectoryName(map)!;
        if(finding.EngineId=="systemnnn" && finding.Format=="SPT"){
            var folder=new DirectoryInfo(finding.File.Directory);
            if(folder.Name.Equals("sc",StringComparison.OrdinalIgnoreCase) && folder.Parent is {Parent: { } owner} patch &&
                patch.Name.Equals("mai",StringComparison.OrdinalIgnoreCase) && Inside(owner.FullName) &&
                File.Exists(Path.Combine(patch.FullName,"word.mai")) &&
                DirectFiles(Path.Combine(owner.FullName,"spt")).Any(f=>f.Name.Equals(finding.File.Name,StringComparison.OrdinalIgnoreCase)))
                return owner.FullName;
        }
        if (finding.EngineId != "bgi") return root;
        // A backup can carry the same filenames and signatures as an installed package.
        string current = root;
        foreach (string part in Path.GetRelativePath(root,finding.File.Directory).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current,part);
            if (part.Contains("备份") || part.Contains("備份") || part.Contains("バックアップ") ||
                System.Text.RegularExpressions.Regex.IsMatch(part, @"(?:^|[ _().-])backups?(?:$|[ _().-])",System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return current;
        }
        return root;
    }
    public string RootFor(string folder)
    {
        var cursor=new DirectoryInfo(folder);
        while(cursor!=null&&Inside(cursor.FullName))
        {
            if(Executables.Any(e=>e.Role!="helper"&&string.Equals(System.IO.Path.GetDirectoryName(e.Path),cursor.FullName,StringComparison.OrdinalIgnoreCase)))
                return ResourceOwner(cursor);
            if(Same(cursor.FullName,Selected))break;cursor=cursor.Parent;
        }
        // Known resource groups belong to their containing install folder, including
        // nested voice groups. Never search above the user-selected tree.
        cursor=new DirectoryInfo(folder);
        while(cursor!=null&&Inside(cursor.FullName))
        {
            if(_companionRoots.TryGetValue(cursor.FullName,out var paletteRoot))
                return ResourceOwner(new DirectoryInfo(paletteRoot));
            if (_contentRoots.TryGetValue(cursor.FullName, out var contentRoot)) return contentRoot;
            if(cursor.Name.Equals("tex",StringComparison.OrdinalIgnoreCase) && cursor.Parent is {} tileOwner &&
                Inside(tileOwner.FullName) && Findings.Any(f=>f.ReaderKey=="DZI" && Same(f.File.Directory,tileOwner.FullName)))
                return ResourceOwner(tileOwner);
            if(IsResourceDirectory(cursor.Name))return ResourceOwner(cursor);
            if(Same(cursor.FullName,Selected))break;cursor=cursor.Parent;
        }
        return folder;
    }
    private static bool IsResourceDirectory(string name) => name.ToLowerInvariant() is
        "koe" or "voice" or "image" or "music" or "parts" or "scene" or "font" or "effect" or "snd" or "dwq" or "cdvaw" or "wgq" or "spt" or "vaw"
        or "patch" or "patches" or "dlc" or "expansion" or "archive" or "archives" or "packs" or "resource" or "resources" or "bgimage" or "fgimage" or "evimage" or "stimage" or "bgm"
        or "data" or "gamedata" or "scenario" or "scenarios" or "video" or "audio" or "sound" or "disc1" or "disc2";
    private string ResourceOwner(DirectoryInfo folder)
    {
        while(IsResourceDirectory(folder.Name) && folder.Parent!=null && Inside(folder.Parent.FullName))folder=folder.Parent;
        return _contentRoots.GetValueOrDefault(folder.FullName, folder.FullName);
    }
    public bool Inside(string path)=>Same(path,Selected)||SafeFiles.Within(path,Selected);
    public static bool Same(string a,string b)=>System.IO.Path.TrimEndingDirectorySeparator(a).Equals(System.IO.Path.TrimEndingDirectorySeparator(b),StringComparison.OrdinalIgnoreCase);
    public void Note(string text){if(Report.Notes.Count<40&&!Report.Notes.Contains(text))Report.Notes.Add(text);}
    private ExecutableHint InspectExecutable(ScanFile file)
    {
        var result=new ExecutableHint {Path=file.Path};
        var name=System.IO.Path.GetFileNameWithoutExtension(file.Name).ToLowerInvariant();
        var helperWords=new[]{"config","cs2conf","setup","install","unins","update","patch","crash","dxsetup","vcredist","vc_redist","dotnet","python","ffmpeg","7z"};
        result.Role=name=="kineticdelete" || helperWords.Any(name.Contains)?"helper":name.Contains("launcher")||name.Contains("bootmenu")?"launcher":"candidate";
        result.Rank=result.Role=="helper"?-1000:result.Role=="launcher"?5:30;
        if(name.Contains("game"))result.Rank+=10;
        var header=Read(file,0,(int)Math.Min(64,file.Length));
        if(header.Length>=64&&header[0]=='M'&&header[1]=='Z')
        {
            var pe=BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(60));
            var coff=Read(file,pe,24);
            if(coff.Length==24&&coff.AsSpan(0,4).SequenceEqual("PE\0\0"u8))
            {
                result.ValidPe=true;result.Rank+=10;
                var sections=BinaryPrimitives.ReadUInt16LittleEndian(coff.AsSpan(6));
                var optional=BinaryPrimitives.ReadUInt16LittleEndian(coff.AsSpan(20));
                if(sections>0&&sections<=96&&optional<=4096)
                {
                    var table=Read(file,(long)pe+24+optional,sections*40);
                    if(table.Length==sections*40)
                    {
                        long end=(long)pe+24+optional+sections*40;
                        for(var i=0;i<sections;i++)
                        {
                            long length=BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(i*40+16));
                            if(length==0)continue;
                            long start=BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(i*40+20));
                            if(start+length>file.Length){end=file.Length;break;}
                            end=Math.Max(end,start+length);
                        }
                        result.OverlayOffset=end;result.OverlayBytes=Math.Max(0,file.Length-end);
                    }
                }
            }
        }
        if(result.ValidPe)
        {
            try
            {
                var version=FileVersionInfo.GetVersionInfo(file.Path);
                result.Product=version.ProductName??"";result.Description=version.FileDescription??"";
                result.OriginalName=version.OriginalFilename??"";result.Version=version.FileVersion??"";
                var identity=(result.Product+" "+result.Description+" "+result.OriginalName).Normalize(NormalizationForm.FormKC).ToLowerInvariant();
                result.EngineHint=identity.Contains("ethornell") || identity.Contains("buriko general interpreter") ? "bgi" :
                    identity.Contains("avg32")?"avg32":
                    identity.Contains("catsystem")||result.OriginalName.Equals("cs2.exe",StringComparison.OrdinalIgnoreCase)||result.Description.Trim()=="cs2"?"catsystem2":
                    identity.Contains("kirikiri")||result.OriginalName.Equals("krkr.exe",StringComparison.OrdinalIgnoreCase)?"kirikiri":
                    identity.Contains("livemaker")?"livemaker":
                    identity.Contains("ren'py")||identity.Contains("renpy")?"renpy":
                    identity.Contains("unity player")?"unity":
                    identity.Contains("onscripter")?"nscripter":
                    identity.Contains("nscripter")?"nscripter":"";
                if(result.EngineHint.Length>0&&result.Role!="helper")result.Rank+=100;
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
            {Note("程序元信息不可读："+file.Name);}
        }
        return result;
    }
}
