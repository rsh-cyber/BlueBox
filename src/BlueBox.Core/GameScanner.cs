namespace BlueBox.Core;

public sealed class GameScanner(Func<string,byte[],string?>? chooseReader, IReadOnlyList<string>? excludedSourceFiles)
{
    public GameScanner(Func<string,byte[],string?>? chooseReader) : this(chooseReader,null) { }
    public GameScanner() : this(null) { }
    public ScanResult Scan(string folder,IProgress<WorkProgress>? progress=null,CancellationToken token=default) =>
        ScanDetails(folder, progress, token).Report;

    public static GameCandidate? SelectDefaultExtractionCandidate(IReadOnlyList<GameCandidate> candidates, bool scoped)
    {
        var native = candidates.FirstOrDefault(candidate => candidate.CanExtract && (!scoped || candidate.EngineId == "yuris"));
        if (scoped || native != null) return native;

        return candidates.FirstOrDefault(candidate => candidate.EngineId == "kirikiri" && candidate.PackageCoverage.Any(row =>
                row is { Temporary: false, DirectoryReadable: true, DeferredContentSamples: > 0 }))
            ?? candidates.FirstOrDefault(candidate => candidate.CanTrial)
            ?? candidates.FirstOrDefault(candidate => candidate.LooseVideos.Count > 0)
            ?? candidates.FirstOrDefault(candidate => candidate.CanStart);
    }

    internal ScanInventory ScanDetails(string folder, IProgress<WorkProgress>? progress, CancellationToken token,
        int maximumFiles = 200_000, int maximumDepth = 10, int? maximumEntries = null)
    {
        _ = DataJson.Japanese;
        var scan=new ScanInventory(folder,token,excludedSourceFiles){ChooseReader=chooseReader};
        scan.Collect(progress, maximumFiles, maximumDepth, maximumEntries);
        scan.Inspect(progress);
        token.ThrowIfCancellationRequested();
        LegacyArchives.RegisterVolumeParts(scan);
        scan.RegisterRenpyRoots();
        RpgMakerFiles.Register(scan);
        ArcPlainText.InspectUnclaimed(scan);
        StaticScenarioFiles.RegisterLooseMediaRoots(scan);
        var report=scan.Report;report.Candidates=EngineProfiles.Recognize(scan);
        RealLiveGame.Promote(scan,report.Candidates);
        IndependentResources.Attach(scan,report.Candidates);
        GameEntrances.Group(report.Candidates);
        DynamicPortraitModels.AttachLooseSources(scan);
        report.ExtensionCounts=scan.Files.GroupBy(f=>f.Extension.Length==0?"(无扩展名)":f.Extension)
            .ToDictionary(g=>g.Key,g=>g.Count(),StringComparer.OrdinalIgnoreCase);
        if(report.Candidates.Count==0)
        {
            if(EngineProfiles.IsInstaller(scan,scan.Selected))
            {
                report.FolderKind="installer";
                report.Guidance="检测到 install.exe、pack.dat 和 setup.dat，当前选择的是安装分发目录；此版不解安装包。请选已安装的游戏目录，或扫描上一级文件夹查找资源。";
                var parent=Directory.GetParent(scan.Selected);if(parent?.Parent!=null)report.SuggestedFolder=parent.FullName;
            }
            else report.Guidance="尚无足够线索确认游戏入口。已保留文件类型统计；可保存识别报告继续分析。此结果不能用于判断游戏是否加密。";
            if(report.FolderKind!="installer" && scan.Files.Any(f=>f.AuxiliaryText==null && f.Length>=12 && f.Extension is not (".exe" or ".dll" or ".txt" or ".md" or ".pdf" or ".cab"))){
                report.TrialFolder=new GameCandidate{Root=scan.Selected,Title=Path.GetFileName(scan.Selected),Engine="未知引擎",EngineId="unknown",
                    LooseVideos=scan.Files.Where(f=>AssetKinds.IsVideo(f.Name)).Select(f=>f.Path).ToList(),
                    TotalFiles=report.FilesVisited,Capability="可在所选目录内试查内嵌 PNG/WAV、ZIP 和 zlib 数据。"};
                report.Guidance="尚未定位游戏入口，可对当前文件夹直接试提取。";
            }
            scan.Note(report.Guidance);
        }
        else
        {
            report.FolderKind=report.Candidates.All(c=>c.Confidence=="unknown")?"candidate":"game";
            if(report.Candidates.Any(c=>c.Confidence=="unknown"))scan.Note("未知引擎候选依据程序或资源布局列出，不代表已确认游戏或支持解密。");
        }
        MetaAssets.AttachLooseSources(scan);
        if(report.Truncated||report.DepthLimited||report.ProbeLimited)
            scan.Note("检索达到文件数、深度或文件头读取预算；建议选择更具体的游戏文件夹。");
        return scan;
    }
}
