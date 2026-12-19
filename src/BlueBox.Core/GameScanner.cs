namespace BlueBox.Core;

public sealed class GameScanner(Func<string,byte[],string?>? chooseReader, IReadOnlyList<string>? excludedSourceFiles, string portableRoot)
{
    private const long MinimumUnreadArchiveBytes = 1024 * 1024;
    private const long MinimumUnreadArchiveTotalBytes = 10 * MinimumUnreadArchiveBytes;

    public GameScanner(Func<string,byte[],string?>? chooseReader, IReadOnlyList<string>? excludedSourceFiles)
        : this(chooseReader, excludedSourceFiles, BlindRoundPaths.DefaultState) { }
    public GameScanner(Func<string,byte[],string?>? chooseReader) : this(chooseReader,null) { }
    public GameScanner() : this(null) { }
    public ScanResult Scan(string folder,IProgress<WorkProgress>? progress=null,CancellationToken token=default) =>
        ScanDetails(folder, progress, token).Report;

    public static bool IsDiscImage(string path) => DiscImages.IsImagePath(path);

    internal ScanResult ScanDiscContents(string folder, CancellationToken token) =>
        ScanDetails(folder, null, token, includeOpticalDiscs: false).Report;

    public static GameCandidate? SelectDefaultExtractionCandidate(IReadOnlyList<GameCandidate> candidates, bool scoped)
    {
        if (candidates.Any(candidate => candidate.DuplicateOf.HasValue))
            candidates = candidates.Where(candidate => !candidate.DuplicateOf.HasValue).ToArray();
        var native = candidates.FirstOrDefault(candidate => candidate.CanExtract &&
            candidate.ResolutionTier != LocalEngineResolution.Mechanical && (!scoped || candidate.EngineId == "yuris"));
        if (scoped || native != null) return native;

        return candidates.FirstOrDefault(candidate => candidate.EngineId == "kirikiri" && candidate.PackageCoverage.Any(row =>
                row is { Temporary: false, DirectoryReadable: true, DeferredContentSamples: > 0 }))
            ?? candidates.FirstOrDefault(candidate => candidate.CanExtract && candidate.ResolutionTier == LocalEngineResolution.Mechanical)
            ?? candidates.FirstOrDefault(candidate => candidate.CanTrial)
            ?? candidates.FirstOrDefault(candidate => candidate.LooseVideos.Count > 0)
            ?? candidates.FirstOrDefault(candidate => candidate.CanStart);
    }

    internal ScanInventory ScanDetails(string folder, IProgress<WorkProgress>? progress, CancellationToken token,
        int maximumFiles = 200_000, int maximumDepth = 10, int? maximumEntries = null, bool includeOpticalDiscs = true)
    {
        _ = DataJson.Japanese;
        string source = Path.GetFullPath(folder);
        string? discImage = includeOpticalDiscs && IsDiscImage(source) && File.Exists(source) ? source : null;
        string directory = discImage == null ? source : Path.GetDirectoryName(discImage)!;
        var scan = new ScanInventory(directory, token, excludedSourceFiles, discImage, includeOpticalDiscs)
        {
            ChooseReader = chooseReader
        };
        scan.Collect(progress, maximumFiles, maximumDepth, maximumEntries);
        scan.Inspect(progress);
        token.ThrowIfCancellationRequested();
        if (discImage != null)
        {
            RecognizeDiscImage(scan, discImage);
            return scan;
        }
        LegacyArchives.RegisterVolumeParts(scan);
        scan.RegisterRenpyRoots();
        RpgMakerFiles.Register(scan);
        ArcPlainText.InspectUnclaimed(scan);
        StaticScenarioFiles.RegisterLooseMediaRoots(scan);
        var report=scan.Report;report.Candidates=EngineProfiles.Recognize(scan);
        RealLiveGame.Promote(scan,report.Candidates);
        IndependentResources.Attach(scan,report.Candidates);
        GameEntrances.Group(report.Candidates);
        LocalEngineFallback.AddToScan(scan, portableRoot,
            includeOpticalDiscs && chooseReader == null && excludedSourceFiles is not { Count: > 0 });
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
            if(includeOpticalDiscs && report.FolderKind!="installer" && scan.Files.Any(f=>f.AuxiliaryText==null &&
                (f.Extension==".fpk" || f.Length>=12 && f.Extension is not (".exe" or ".dll" or ".txt" or ".md" or ".pdf" or ".cab")))){
                report.TrialFolder=new GameCandidate{Root=scan.Selected,Title=Path.GetFileName(scan.Selected),Engine="未知引擎",EngineId="unknown",
                    LooseVideos=scan.Files.Where(f=>AssetKinds.IsVideo(f.Name)).Select(f=>f.Path).ToList(),
                    TotalFiles=report.FilesVisited,Capability="可在所选目录内试查内嵌 PNG/WAV、ZIP 和 zlib 数据。"};
                report.Guidance="尚未定位游戏入口，可对当前文件夹直接试提取。";
                report.TrialFolder.LocalEnginePortableRoot = portableRoot;
                report.TrialFolder.LocalEngineFallbackAllowed = chooseReader == null && excludedSourceFiles is not { Count: > 0 };
                report.TrialFolder.ResolutionTier = LocalEngineResolution.Independent;
                IndependentResources.AttachTrialCoverage(scan,report.TrialFolder);
            }
            scan.Note(report.Guidance);
        }
        else
        {
            report.FolderKind=report.Candidates.All(c=>c.Confidence=="unknown")?"candidate":"game";
            if(report.Candidates.Any(c=>c.Confidence=="unknown"))scan.Note("未知引擎候选依据程序或资源布局列出，不代表已确认游戏或支持解密。");
        }
        MetaAssets.AttachLooseSources(scan);
        LocalEngineFallback.Describe(report);
        GameEntrances.MarkDuplicates(report);
        if(report.Truncated||report.DepthLimited||report.ProbeLimited)
            scan.Note("检索达到文件数、深度或文件头读取预算；建议选择更具体的游戏文件夹。");
        if (!includeOpticalDiscs) return scan;
        var unreadArchives = UnexplainedLargeArchives(scan);
        report.HasUnexplainedLargeArchives = unreadArchives.Count > 0;
        if (report.CanReportUnknownEngine)
            report.TelemetryArchiveEvidence = ArchiveEvidencePaths(scan, unreadArchives);
        report.TelemetryScannedFiles = report.CanReportUnknownEngine && scan.Files.Count <= ScanResult.TelemetryFileLimit
            ? scan.Files.Select(file => file.Path).ToArray() : report.TelemetryArchiveEvidence;
        return scan;
    }

    private void RecognizeDiscImage(ScanInventory scan, string discImage)
    {
        var report = scan.Report;
        if (scan.Files.Count > 0) report.ExtensionCounts[scan.Files[0].Extension] = scan.Files.Count;
        if (scan.Findings.Count > 0) report.Candidates = EngineProfiles.Recognize(scan);
        if (report.Candidates.Count == 0)
        {
            report.Guidance = "无法读取所选光盘镜像，请查看识别记录并核对镜像与伴随文件。";
            return;
        }
        foreach (var candidate in report.Candidates)
        {
            candidate.SelectedDiscImage = discImage;
            candidate.Title = Path.GetFileNameWithoutExtension(discImage);
        }
        report.FolderKind = "game";
        LocalEngineFallback.AddToScan(scan, portableRoot, allowed: false);
        LocalEngineFallback.Describe(report);
    }

    private static string[] ArchiveEvidencePaths(ScanInventory scan, List<ScanFile> unreadArchives)
    {
        const int cap = TelemetrySanitizer.MaxSampleReads;
        var matched = scan.Report.LocalEngineMatches.Where(match => match.ResolutionTier == LocalEngineResolution.Mechanical)
            .Select(match => match.Source).ToHashSet(StringComparer.Ordinal);
        var mechanical = OrderTelemetryEvidence(scan.Files.Where(file => matched.Contains(file.Path)));
        var unread = OrderTelemetryEvidence(unreadArchives).Take(cap).ToArray();
        // Reserve part of the read budget for each kind of evidence when both occur in the same scan.
        return unread.Take(cap / 2).Concat(mechanical).Concat(unread.Skip(cap / 2))
            .Distinct(StringComparer.Ordinal).Take(cap).ToArray();
    }

    private static IEnumerable<string> OrderTelemetryEvidence(IEnumerable<ScanFile> files) => files
        .Where(file => TelemetrySanitizer.IsSampleExtension(file.Extension))
        .OrderByDescending(file => file.Length).ThenBy(file => file.Extension, StringComparer.Ordinal)
        .ThenBy(file => file.Path, StringComparer.Ordinal).Select(file => file.Path);

    private static List<ScanFile> UnexplainedLargeArchives(ScanInventory scan)
    {
        // The catalog also represents individual media, scripts and executable resources as archive rows.
        if (scan.Findings.Any(finding => finding.Role == "archive" && finding.Coverage is not { Temporary: true } &&
                (finding.NativeReadable || finding.Coverage is { DirectoryReadable: true }) &&
                finding.EngineId != LocalEngineFallback.EngineId &&
                TelemetrySanitizer.IsKnownArchiveFormat(finding.ReaderKey ?? finding.Format)) ||
            scan.Report.Candidates.SelectMany(candidate => candidate.AdditionalEntrances.Prepend(candidate)).Any(candidate =>
                candidate.ResolutionTier != LocalEngineResolution.Mechanical && candidate.EngineId != LocalEngineFallback.EngineId &&
                candidate.PackageCoverage.Any(row => !row.Temporary && row.DirectoryReadable &&
                    TelemetrySanitizer.IsKnownArchiveFormat(row.Format))))
            return [];

        var native = scan.Findings.Where(finding => finding.NativeReadable).Select(finding => finding.File.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var archives = new List<ScanFile>();
        long unread = 0;
        foreach (var file in scan.Files)
        {
            scan.Token.ThrowIfCancellationRequested();
            if (file.Length < MinimumUnreadArchiveBytes || file.AuxiliaryText != null || native.Contains(file.Path)) continue;
            string extension = file.Extension;
            if (extension is ".exe" or ".cab" or ".tjs" or ".bso" or ".spt" ||
                TelemetrySanitizer.IsNonPackageExtension(extension) || AssetKinds.IsVideo(file.Name)) continue;
            archives.Add(file);
            unread += Math.Min(file.Length, MinimumUnreadArchiveTotalBytes - unread);
        }
        return unread >= MinimumUnreadArchiveTotalBytes ? archives : [];
    }
}
