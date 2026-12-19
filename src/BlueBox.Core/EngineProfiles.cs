namespace BlueBox.Core;

internal static class EngineProfiles
{
    private static readonly Dictionary<string,string> Names=new(StringComparer.OrdinalIgnoreCase) {
        ["fvp"]=FvpArchive.Engine,["kinetic"]=KineticArchive.Engine,["advdx"]="AdvDX",["reallive-voice"]="RealLive / OVK",["bgi"]=BurikoArchive.Engine,["systemnnn"]="System-NNN",["softpal"]="Softpal / AMUSE",["bruns"]="Bruns / EENC · UM3",["catsystem2"]="CatSystem2",["avg32"]="AVG32",
        ["yuris"]="YU-RIS / YPF",["kirikiri"]="Kirikiri / XP3",["livemaker"]="LiveMaker",
        ["valkyria"]="Valkyria / ODN",["catalog-archives"]="独立格式读取器",["renpy"]="Ren'Py",["unity"]="Unity（程序线索）",
        ["nscripter"]="NScripter / ONScripter",["rgss"]=StaticScenarioFiles.RpgMaker,[SiglusGame.Id]=SiglusGame.Engine };
    internal static IEnumerable<KeyValuePair<string,string>> RegisteredNames => Names
        .Where(pair => pair.Key != UnityGame.Id).Append(KeyValuePair.Create(UnityGame.Id, UnityGame.Engine))
        .Append(KeyValuePair.Create("reallive", RealLiveGame.Engine));
    private static readonly HashSet<string> MediaExtensions=new(StringComparer.OrdinalIgnoreCase)
        {".wav",".ogg",".mp3",".flac",".png",".jpg",".jpeg",".bmp",".gif",".webp",".mp4",".avi",".wmv"};
    private static readonly HashSet<string> ArchiveExtensions=new(StringComparer.OrdinalIgnoreCase)
        {".dat",".bin",".pak",".arc",".data",".int",".nsa",".sar",".ns2",".pck",".rpa",".xp3",".ypf",".iso",".img"};
    public static List<GameCandidate> Recognize(ScanInventory scan)
    {
        var candidates=new Dictionary<string,GameCandidate>(StringComparer.OrdinalIgnoreCase);
        GameCandidate Get(string root,string engine)
        {
            var key=root+"|"+engine;
            if(!candidates.TryGetValue(key,out var value))
                candidates[key]=value=new(){Root=root,Title=System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(root)),
                    EngineId=engine,Engine=Names.GetValueOrDefault(engine,"未知引擎"),Confidence="probable"};
            return value;
        }
        foreach(var group in scan.Findings.Where(f=>f.EngineId.Length>0).GroupBy(f=>scan.RootFor(f)+"|"+f.EngineId,StringComparer.OrdinalIgnoreCase))
        {
            if(group.All(f=>f.Coverage is {Temporary:true}))continue;
            var sample=group.First();var root=scan.RootFor(sample);var c=Get(root,sample.EngineId);var found=group.ToList();
            var paths=found.Select(f=>Path.GetRelativePath(scan.Selected,f.File.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            c.ReaderTrials=scan.Report.ReaderTrials.Where(t=>paths.Contains(t.Source)).ToList();
            c.Formats=found.GroupBy(f=>f.Format).Select(g=>new ScanFormat{Name=g.Key,Files=g.Count(),Entries=g.Sum(f=>f.Entries)}).ToList();
            c.Packages=found.Where(f=>f.Role=="archive"||f.NativeReadable||f.EngineId=="valkyria").Select(f=>f.File.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            c.EstimatedEntries=found.Sum(f=>f.Entries);
            // A readable sibling must not inherit a protected XP3's description (or vice versa).
            foreach(var format in found.GroupBy(f=>(f.Format, f.Coverage?.NeedsXp3CoExtraction == true)))
            {
                var f=format.First();c.Evidence.Add(new(){Kind=f.EmbeddedOffset>0?"embedded-header":"file-header",
                    Path=System.IO.Path.GetRelativePath(scan.Selected,f.File.Path),
                    Description=f.Description+" · "+format.Count()+" 个文件"+(f.EmbeddedOffset>0?" · 偏移 "+f.EmbeddedOffset:"")});
            }
            c.Warnings=found.Where(f=>f.Warning.Length>0).Select(f=>f.File.Name+"："+f.Warning).Distinct().ToList();
            var strong=found.Any(f=>f.Strong && (f.Role=="archive" || c.EngineId=="rgss" && f.Role=="script"));
            c.Confidence=c.EngineId=="unknown"?"unknown":strong?"confirmed":"probable";
            if(c.EngineId=="catsystem2"&&found.Any(f=>f.Format=="KIF")&&found.Any(f=>f.Format.StartsWith("HG-")))c.Confidence="confirmed";
        }
        foreach(var exe in scan.Executables.Where(e=>e.EngineHint.Length>0&&e.Role!="helper"))
        {
            var c=Get(System.IO.Path.GetDirectoryName(exe.Path)!,exe.EngineHint);
            c.Evidence.Add(new(){Kind="program-metadata",Path=System.IO.Path.GetRelativePath(scan.Selected,exe.Path),
                Description="程序元信息："+exe.Product.Trim()+" · "+exe.OriginalName+" · "+exe.Version});
            if(c.Formats.Count>0 && (c.EngineId!="bgi" || c.Confidence=="confirmed"))c.Confidence="confirmed";
        }
        // Each plausible executable gets a candidate, including engines we do not
        // recognize yet. Installation helpers and launch menus alone are excluded.
        foreach(var group in scan.Executables.Where(e=>e.Role!="helper"&&e.ValidPe).GroupBy(e=>System.IO.Path.GetDirectoryName(e.Path)!,StringComparer.OrdinalIgnoreCase))
        {
            var root=group.Key;
            if(candidates.Values.Any(c=>ScanInventory.Same(c.Root,root)||SafeFiles.Within(root,c.Root)))continue;
            if(IsInstaller(scan,root))continue;
            var c=Get(root,"unknown");c.Confidence="unknown";
            foreach(var exe in group.OrderByDescending(e=>e.Rank).Take(3))
            {
                c.Evidence.Add(new(){Kind="executable",Path=System.IO.Path.GetRelativePath(scan.Selected,exe.Path),
                    Description="可执行程序候选（未确认游戏引擎）"+(exe.OverlayBytes>=65536?"；附带数据 "+(exe.OverlayBytes/1024).ToString("N0")+" KiB":"")});
            }
        }
        // Large opaque resources must not disappear merely because their extension
        // is new. Isolated tiny documents do not create an alleged game.
        var opaque=scan.Files.Where(f=>f.AuxiliaryText==null && f.Length>=65536&&f.Extension is not (".exe" or ".dll" or ".txt" or ".md" or ".doc" or ".pdf" or ".cab")&&!MediaExtensions.Contains(f.Extension));
        foreach(var group in opaque.GroupBy(f=>scan.RootFor(f.Directory),StringComparer.OrdinalIgnoreCase))
        {
            var root=group.Key;
            if(IsInstaller(scan,root)||candidates.Values.Any(c=>ScanInventory.Same(root,c.Root)||SafeFiles.Within(root,c.Root)||SafeFiles.Within(c.Root,root)))continue;
            var examples=group.Take(4).ToList();
            var hinted=examples.Any(f=>ArchiveExtensions.Contains(f.Extension)||new[]{"data","pack","resource","script"}.Any(k=>f.Name.Contains(k,StringComparison.OrdinalIgnoreCase)));
            if(!hinted&&examples.Count<2&&!ScanInventory.Same(root,scan.Selected))continue;
            var c=Get(root,"unknown");c.Confidence="unknown";
            foreach(var f in examples)c.Evidence.Add(new(){Kind="opaque-resource",Path=System.IO.Path.GetRelativePath(scan.Selected,f.Path),
                Description="未识别的大型资源文件 · "+f.Length.ToString("N0")+" 字节；保留为分析候选"});
        }
        foreach(var key in candidates.Where(p=>p.Value.EngineId=="unknown" && candidates.Values.Any(c=>c.EngineId!="unknown" && ScanInventory.Same(c.Root,p.Value.Root))).Select(p=>p.Key).ToArray()) candidates.Remove(key);
        var audioSources=scan.Findings.Where(f=>GameAudioAssets.Owner(f.ReaderKey??f.Format)!=null).Select(f=>f.File.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var scenarioProfiles=scan.Findings.Where(f=>f.NativeReadable && f.Coverage is not {Temporary:true} &&
                StaticScenarioFiles.CatalogArchiveProfile(f.Format)!=null)
            .GroupBy(scan.RootFor,StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group=>group.Key,group=>StaticScenarioFiles.CatalogProfile(group.Select(f=>f.Format)),StringComparer.OrdinalIgnoreCase);
        foreach(var c in candidates.Values)
        {
            var files=scan.Files.Where(f=>ScanInventory.Same(f.Directory,c.Root)||SafeFiles.Within(f.Path,c.Root)).ToList();
            var exes=scan.Executables.Where(e=>ScanInventory.Same(System.IO.Path.GetDirectoryName(e.Path)!,c.Root)).OrderByDescending(e=>e.Rank).ThenBy(e=>e.Path,StringComparer.OrdinalIgnoreCase).ToList();
            c.ProgramCandidates=exes;c.RecommendedExe=exes.FirstOrDefault(e=>e.Role=="candidate")?.Path??
                exes.FirstOrDefault(e=>e.Role=="launcher")?.Path??"";
            c.OtherExecutables=exes.Where(e=>e.Path!=c.RecommendedExe).Select(e=>e.Path).ToList();
            c.EntryKind=c.RecommendedExe.Length>0?"game":"resources";
            c.LooseVideos=files.Where(f=>AssetKinds.IsVideo(f.Name) && !audioSources.Contains(f.Path) && (ScanInventory.Same(scan.RootFor(f.Directory),c.Root) ||
                !candidates.Values.Any(other=>!ScanInventory.Same(other.Root,c.Root)&&SafeFiles.Within(other.Root,c.Root)&&SafeFiles.Within(f.Path,other.Root))))
                .Select(f=>f.Path).ToList();
            if(c.EngineId=="kirikiri"){
                c.DetachedVideoSignatures=files.Where(f=>f.Extension is ".sig" or ".sign" && AssetKinds.IsVideo(Path.GetFileNameWithoutExtension(f.Name)) &&
                    !File.Exists(Path.ChangeExtension(f.Path,null)) && !candidates.Values.Any(other=>
                    !ScanInventory.Same(other.Root,c.Root) && SafeFiles.Within(other.Root,c.Root) && SafeFiles.Within(f.Path,other.Root)))
                    .Select(f=>Path.GetRelativePath(c.Root,f.Path)).ToList();
                var psbFiles=scan.Findings.Where(f=>f.Format=="PSB/SCN").Select(f=>f.File.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                c.LooseScenarios=files.Where(f=>(psbFiles.Contains(f.Path) || f.Extension is ".ks" or ".tjs") && !candidates.Values.Any(other=>
                    !ScanInventory.Same(other.Root,c.Root)&&SafeFiles.Within(other.Root,c.Root)&&SafeFiles.Within(f.Path,other.Root))).Select(f=>f.Path).ToList();
            }
            string? scenarioProfile = StaticScenarioFiles.Supports(c.Engine) ? c.Engine :
                c.EngineId == "catalog-archives" ? scenarioProfiles.GetValueOrDefault(c.Root) : null;
            if (scenarioProfile != null)
                c.LooseScenarios = files.Where(file =>
                    StaticScenarioFiles.IsLooseScript(scenarioProfile, c.Root, Path.GetRelativePath(c.Root, file.Path)) &&
                    !candidates.Values.Any(other => !ScanInventory.Same(other.Root, c.Root) &&
                        SafeFiles.Within(other.Root, c.Root) && SafeFiles.Within(file.Path, other.Root)))
                    .Select(file => file.Path).Order(StringComparer.OrdinalIgnoreCase).ToList();
            c.TotalFiles=files.Count;c.LooseMediaFiles=files.Count(f=>MediaExtensions.Contains(f.Extension));
            c.ResourceFileExamples=files.Where(f=>f.Extension!=".exe"&&f.Extension!=".dll").OrderByDescending(f=>f.Length)
                .Take(6).Select(f=>System.IO.Path.GetRelativePath(c.Root,f.Path)).ToList();
            c.ProtectedFiles=files.Where(f=>f.Extension==".pswj").Select(f=>f.Path).ToList();
            if(c.EngineId=="unknown")
            {
                if(c.LooseMediaFiles>0)c.Evidence.Add(new(){Kind="layout",Path=".",Description="同目录树有 "+c.LooseMediaFiles.ToString("N0")+" 个常见媒体文件（扩展名统计）"});
                if(c.TotalFiles>0)c.Evidence.Add(new(){Kind="layout",Path=".",Description="此候选目录包含 "+c.TotalFiles.ToString("N0")+" 个文件"});
            }
            NativeCapabilityCatalog.Apply(c,scan);
            c.Score=(c.Confidence=="confirmed"?3000:c.Confidence=="probable"?2000:1000)+(c.RecommendedExe.Length>0?100:0)+(c.CanExtract?50:0);
        }
        return candidates.Values.OrderByDescending(c=>c.Score).ThenBy(c=>c.Root,StringComparer.OrdinalIgnoreCase).ThenBy(c=>c.EngineId).ToList();
    }
    public static bool IsInstaller(ScanInventory scan,string root)
    {
        var names=scan.DirectFiles(root).Select(f=>f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.Contains("install.exe")&&names.Contains("pack.dat")&&names.Contains("setup.dat")&&
            !scan.Executables.Any(e=>e.Role=="candidate"&&ScanInventory.Same(System.IO.Path.GetDirectoryName(e.Path)!,root));
    }
}

internal static class NativeCapabilityCatalog
{
    public static void Apply(GameCandidate c,ScanInventory scan)
    {
        var findings=scan.Findings.Where(f=>f.EngineId==c.EngineId &&
            ScanInventory.Same(scan.RootFor(f),c.Root)).ToList();
        var native=findings.Where(f=>f.NativeReadable).ToList();
        foreach(var f in native.Where(f=>f.EngineId is "catalog-archives" or "livemaker" or SiglusGame.Id or UnityGame.Id || f.Format is "NWK" or "OVK" or "PKD/AdvDX"))c.PackageReaders[f.File.Path]=f.ReaderKey??f.Format;
        foreach (var f in native)
        {
            if (f.DiscCompanions is { } companions) c.DiscCompanions[f.File.Path] = companions;
            if (f.OpticalDisc is { } disc) c.OpticalDiscs.Add(disc);
        }
        if(c.EngineId is "catalog-archives" or "livemaker" or "valkyria" or "fvp" or "kinetic" or "advdx" or "reallive-voice" or "bgi" or "systemnnn" or "kirikiri" or "softpal" or "catsystem2" or "avg32" or "renpy" or "nscripter" or "rgss" or "yuris" or SiglusGame.Id or UnityGame.Id)
            c.PackageCoverage=PackageCoverage.ForScan(c.Root,findings);
        if(c.EngineId=="kirikiri" && findings.Any(f=>f.Role=="archive" && f.Coverage is {Temporary:false})){
            var known=findings.Select(f=>f.File.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach(var file in scan.Files.Where(f=>f.Extension==".xp3" && ScanInventory.Same(scan.RootFor(f.Directory),c.Root) && !known.Contains(f.Path))){
                var relative=Path.GetRelativePath(c.Root,file.Path);
                c.PackageCoverage.Add(new PackageCoverage{Source=relative,Format="XP3?",Temporary=PackageCoverage.IsTemporaryWorker(file.Name),
                    Warning="同目录 .xp3 的文件头未得到确认"});
            }
        }
        if (c.EngineId == "nscripter")
        {
            foreach (var file in scan.Files.Where(file => file.NscripterDirectoryIssue != null &&
                ScanInventory.Same(scan.RootFor(file.Directory), c.Root)))
            {
                string relative = Path.GetRelativePath(c.Root, file.Path);
                string warning = "标准明文目录未通过校验，封包变体或外部密钥待核。" + file.NscripterDirectoryIssue;
                c.PackageCoverage.Add(new()
                {
                    Source = relative,
                    Format = file.Extension[1..].ToUpperInvariant() + "?",
                    Warning = warning
                });
                c.Warnings.Add(relative + "：" + warning);
            }
        }
        c.CanExtract=c.EngineId is "valkyria" or "catalog-archives" or "livemaker" or "fvp" or "kinetic" or "advdx" or "reallive-voice" or "bgi" or "systemnnn" or "softpal" or "bruns" or "avg32" or "catsystem2" or "kirikiri" or "yuris" or "renpy" or "nscripter" or "rgss" or SiglusGame.Id && native.Count>0;
        if (c.EngineId == UnityGame.Id && native.Any(finding => finding.Entries > 0))
        {
            c.Engine = UnityGame.Engine;
            c.CanExtract = true;
        }
        if (StaticScenarioFiles.Supports(c.Engine) && c.LooseScenarios.Count > 0) c.CanExtract = true;
        if (c.CanExtract && c.EngineId == "yuris")
        {
            foreach (var movie in findings.Where(f => f.Format == "MPEG-PS"))
            {
                native.Add(movie);
                c.PackageCoverage.Add(new()
                {
                    Source = Path.GetRelativePath(c.Root, movie.File.Path),
                    Format = movie.Format,
                    DirectoryReadable = true,
                    DirectoryEntries = 1,
                    ContentEntries = 1
                });
            }
        }
        // An accepted directory can still contain recoverable entries after a failed sample.
        // Full extraction reports each eligible archive, even when only its directory can be used.
        if(c.EngineId=="kirikiri")native=findings.Where(f=>f.Coverage is {Temporary:false,DirectoryEntries:>0}).ToList();
        c.PackageOrigins=native.Where(f=>f.EmbeddedOffset>0).ToDictionary(f=>f.File.Path,f=>f.EmbeddedOffset,StringComparer.OrdinalIgnoreCase);
        if(c.CanExtract || c.EngineId=="kirikiri")c.Packages=native.Select(f=>f.File.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if(c.EngineId=="fvp" && c.CanExtract){
            c.Packages.AddRange(scan.Files.Where(f=>SafeFiles.Within(f.Path,c.Root) && ScanInventory.Same(scan.RootFor(f.Directory),c.Root) && FvpArchive.Auxiliary(f.Path)).Select(f=>f.Path));
        }
        if(c.EngineId=="systemnnn" && c.CanExtract){
            c.Packages.AddRange(scan.Files.Where(f=>SystemNnn.IsAuxiliary(f.Path,c.Root) && ScanInventory.Same(scan.RootFor(f.Directory),c.Root))
                .Select(f=>f.Path).Except(c.Packages,StringComparer.OrdinalIgnoreCase));
            c.EstimatedEntries=native.Sum(f=>f.Entries)+c.Packages.Count-native.Count;
        }
        if(c.EngineId is "catsystem2" or "avg32" && !c.CanExtract)c.Packages.Clear();
        if(c.EngineId=="bruns"&&c.CanExtract)
        {
            var groups=new[]{"effect","font","image","music","parts","scene","voice"};
            var count=scan.Files.Count(f=>groups.Any(g=>SafeFiles.Within(f.Path,System.IO.Path.Combine(c.Root,g))));
            if(count>0)c.EstimatedEntries=count;
        }
        c.Capability=c.CanExtract?(c.EngineId=="softpal"?
            "独立提取 PAC、PGD 转 PNG、原文与静态语音引用；部分动态调用与 PSWJ 未支持":
            "独立还原 EENC/EENZ、UM3；导出 a3 静态显示文案，可试听脚本推定的配音候选"):
            c.EngineId=="unknown"?"已定位疑似入口；引擎与资源结构待分析，不能据此判断加密方式":
            "已识别引擎/格式；此版本尚未接入该引擎的独立提取、图片及剧本模块";
        if(c.CanExtract && c.EngineId=="avg32")c.EstimatedEntries+=scan.Files.Count(f=>SafeFiles.Within(f.Path,c.Root)&& f.Extension is ".pdt" or ".wav" or ".ogg" or ".mp3");
        if(c.CanTrial)c.Capability="可尝试从未知文件中检查 ZIP、zlib 载荷和内嵌 PNG/WAV，报告来源及偏移。";
        if(c.CanExtract && c.EngineId=="catsystem2")c.Capability=native.Any(f=>f.ReaderKey==FormatProbes.EncryptedKifReader)?
            "提取已核验密钥的加密 KIF 及明文 KIF，读取 CatScene 静态文案；HG-3 无损图像和 JPEG 图层可按帧转 PNG。" :
            "提取已验证的明文 KIF 目录及 CatScene 静态文案；HG-3 无损图像和 JPEG 图层可按帧转 PNG。";
        if(c.CanExtract && c.EngineId=="valkyria")c.Capability="按 ODN 目录和条目边界导出资源，转换已验证的图像、PCM 和脚本。";
        if(c.CanExtract && c.EngineId=="catalog-archives")c.Capability="按文件内容选择独立读取器，核对目录及各项输出。";
        if(c.CanExtract && c.EngineId=="livemaker")c.Capability="读取已核验的 PE 附带 VFF、DAT 与 EXT 分卷，保留原始资源并转换支持的 GAL、GAL/X 和媒体。";
        if(c.CanExtract && c.EngineId=="fvp")c.Capability="按目录独立提取 BIN，HZC 全帧转 PNG，核对 HCB 原译文与配音引用。";
        if(c.CanExtract && c.EngineId=="kinetic")c.Capability="读取 Kinetic v10 基础目录，导出 G00/PDT 图像、Vorbis 和动画配置，并按场景与播放指令整理文案、配音及图像用途。";
        if(c.CanExtract && c.EngineId=="advdx")c.Capability="读取 AdvDX PKD 的目录和条目载荷。";
        if(c.CanExtract && c.EngineId=="reallive-voice")c.Capability="按包和轨道编号导出通过 Ogg 页校验的配音。";
        if(c.CanExtract && c.EngineId=="bgi")c.Capability="BGI 目录已核验。逐项导出，CompressedBG 转 PNG，BW 转 Ogg，MPEG 转 MP4，DSC 展开后按已支持的静态指令查找文案与配音。";
        if(c.CanExtract && c.EngineId=="avg32")c.Capability="提取 PACL 场景条目和散装图像、音频，检查 TPC32 显示记录、编码和语音路径，并支持 PDT10 转 PNG。";
        if(c.CanExtract && c.EngineId=="kirikiri")c.Capability="XP3 按索引与分段还原资源，校验条目；可读 KAG 脚本提取静态正文及配音引用。";
        string? staticProfile = StaticScenarioFiles.Profile(c);
        if(c.CanExtract && c.EngineId=="rgss")c.Capability="读取 RGSSAD 版本 1、3 与散装 Data，核对静态事件和系统资源引用。";
        if(c.CanExtract && staticProfile!=null && StaticScenarioFiles.IsCatalogProfile(staticProfile)){
            c.Capability=staticProfile switch {
                StaticScenarioFiles.Artemis=>"读取 PFS 目录，核对可读 AST 的静态文案与媒体调用。",
                StaticScenarioFiles.Nitroplus=>"读取已识别的 Nitroplus 封包，核对 NSS 静态文案与媒体调用。",
                StaticScenarioFiles.Qlie=>"读取 PACK/QLIE，核对受支持的 S 剧本指令与媒体。",
                _=>"读取 Entis NOA，核对已支持的静态文案和 Entis 媒体。",
            };
            c.EstimatedEntries+=c.LooseScenarios.Count;
        }
        if(c.CanExtract && c.EngineId=="renpy")c.Capability="读取 RPA 2.0 / 3.0 / 3.2 与散装媒体，整理可核验的 RPY 文案和资源调用。";
        if(c.CanExtract && c.EngineId=="nscripter")c.Capability="提取标准 SAR、NSA 和 NS2，支持已核验的零前缀及 SPB、LZSS、NBZ 压缩，按入口优先级核对静态文案及资源调用。";
        if(c.CanExtract && c.EngineId=="systemnnn")c.Capability="按 GTB/VTB 分别提取图像和语音，解开 DWQ、VAW、WGQ，并从 SPT 指令定位正文及配音。";
        if(c.CanExtract && c.EngineId=="yuris")c.Capability="检查 YPF 目录与 YSTB 指令表，整理有明确指令证据的文案和资源。";
        if (c.CanExtract && c.EngineId == SiglusGame.Id)
        {
            c.LooseVideos.RemoveAll(c.PackageReaders.ContainsKey);
            c.Capability = "核验 Scene 与 Gameexe、同根汉化场景及逐句 KOE，提取 G00/G01、OVK、NWA 和视频。未知密钥的来源保留待核。";
        }
        if (c.CanExtract && c.EngineId == UnityGame.Id)
            c.Capability = "按块读取 UnityFS 和 SerializedFile，核验纹理、音轨、虚拟路径和有结构证据的多语言台词表。";
        if(c.LooseVideos.Count>0)c.Capability+="。另有 "+c.LooseVideos.Count+" 个散装视频可尝试导出为 MP4";
        if(c.CanExtract && c.EngineId is "kirikiri" or "renpy" or "nscripter" or "yuris" or "rgss" or "livemaker")c.EstimatedEntries=native.Sum(f=>f.Entries)+c.LooseVideos.Count+c.LooseScenarios.Count;
        if(c.EngineId=="kirikiri" && c.PackageCoverage.Count>0){
            if(c.PackageCoverage.All(row => row.Temporary)) c.Capability="仅发现临时工作包";
            else if(c.PackageCoverage.Any(row => row.NeedsXp3CoExtraction))
                c.Capability=c.CanExtract ? "普通提取仅处理可读内容，受保护封包需走 AI 共解。" : PackageCoverage.ProtectedXp3Hint;
            if(c.LooseScenarios.Count>0)c.Capability+=$"；发现 {c.LooseScenarios.Count} 份外置脚本或场景";
            if(!c.CanExtract && c.CanStart)c.Capability+="；可复查目录、尝试逐项提取并整理可读来源";
            c.EstimatedEntries=native.Sum(f=>f.Entries)+c.LooseScenarios.Count+c.LooseVideos.Count;
        }
        if(c.ProtectedFiles.Count>0)c.Capability+="；PSWJ 汉化层仅保留与报告";
        c.Stages=[
            new(){Name="入口定位",State="available",Description=c.RecommendedExe.Length>0?"定位到程序候选；不运行游戏":"定位到资源目录；尚无可确认主程序"},
            new(){Name="引擎识别",State=c.Confidence=="confirmed"?"available":c.Confidence=="probable"?"partial":"unknown",Description=c.Engine},
            new(){Name="资源提取",State=c.CanExtract?"available":c.CanTrial?"partial":"unavailable",Description=c.CanExtract?"已有独立格式模块":c.CanTrial?"按内容试提取 PNG/WAV":"独立提取模块尚未接入"},
            new(){Name="图片解码",State=c.CanExtract?"partial":"unavailable",Description=c.EngineId=="bgi"?"CompressedBG v1/v2 按图头校验并转为 PNG":c.EngineId=="avg32"?"支持 PDT10 图像转 PNG":c.EngineId=="catsystem2"?"HG-3 无损与 JPEG（含透明层）按帧转 PNG，HG-2 保留原件":c.EngineId=="livemaker"?"支持的 GAL 与 GAL/X 转首帧 PNG，保留原始图像":c.EngineId=="softpal"&&c.CanExtract?"已验证 PGD→PNG；其他图像按实际格式处理":"按格式分别报告"},
            new(){Name="文案与语音",State=c.CanExtract && (staticProfile!=null || c.EngineId is not ("catalog-archives" or "valkyria" or "advdx" or "reallive-voice"))?"partial":"unavailable",
                Description=c.EngineId==UnityGame.Id?"按节名和原始键对齐可验证的静态多语言台词，逐句配音待核":c.EngineId=="bgi"?"静态显示指令、说话人及相邻的明确配音引用":c.EngineId=="systemnnn"?"SPT 显示、选项及静态配音引用":c.EngineId=="kirikiri"?"KAG 可读脚本与静态语音引用":c.EngineId=="livemaker"?"提取 LSB 116 的 TpWord102 静态显示文案，动态段落与逐句语音待核":staticProfile!=null?"核对已支持的静态文案和明确音轨调用":c.EngineId=="catsystem2"?"逐脚本核对 CatScene 显示、姓名和 pcm 调用":c.EngineId=="avg32"?"按 TPC32 结构核对台词、编码与直接语音路径":c.EngineId=="softpal"?"静态文案与引用；动态调用需核对":c.EngineId=="bruns"?"a3 台词、角色标记与配音调用逐项核对":"不以原始脚本文件数量代替文案与语音关联完成"}
        ];
        if(c.EngineId=="kirikiri" && c.PackageCoverage.Count>0){
            var stage=c.Stages.Single(s=>s.Name=="资源提取");
            stage.State=c.CanStart?"partial":"unavailable";
            stage.Description=c.Capability;
            var story=c.Stages.Single(s=>s.Name=="文案与语音");
            story.State=c.CanExtract || c.LooseScenarios.Count>0?"partial":"unavailable";
            story.Description="KAG 与 PSB 剧情、脚本语音引用和已导出配音分别检查";
        }
    }
}
