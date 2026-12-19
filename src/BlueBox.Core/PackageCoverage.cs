using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed record Xp3ProtectionCoverage(int ProtectedEntries, IReadOnlyDictionary<string, int> DirectoryByExtension,
    string Status, string? VerifiedProfile, int VoteSamples, int MatchingSamples, int RunnerUpSamples,
    IReadOnlyDictionary<string, int>? UnverifiedByExtension, string[] ConfigurationDiagnostics)
{
    public string ConfigurationHint => "可在便携 Data/profiles 中放入合法取得且与版本对应的 Xp3Cx.user.json 或 Formats.dat，重新扫描后按多样本 Adler32 校验。";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? UnverifiedSample { get; init; }
}

public sealed record PackageEntrySample(string[] Names, IReadOnlyDictionary<string, int> ByExtension);

internal readonly record struct PackageEntryRejection(string Name, bool MissingMember = false, string Stage = "entry-payload",
    string Reason = "reader-rejected", string? Parent = null);

public sealed record PriorReaderEvidence(string Format, bool DirectoryReadable, long Exported, ArchiveDiagnostic[] Diagnostics);

/// <summary>Directory evidence and independently measured extraction results for one source archive.</summary>
public sealed class PackageCoverage
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PriorReaderEvidence? PriorOfficial { get; set; }

    internal PriorReaderEvidence? RememberOfficial() =>
        SourceRole == "primary" && Format != LocalEngineFallback.Format && Incomplete
            ? new(Format, DirectoryReadable, Exported, ArchiveDiagnostic.ForRow(this)) : PriorOfficial;
    internal const int NameSampleLimit = 20;
    private const int ExtensionBucketLimit = 64;
    private const int ExtensionLengthLimit = 32;

    public string Source { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReaderKey { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Xp3MediaReview? MediaReview { get; set; }
    public string Format { get; set; } = "";
    public bool Temporary { get; set; }
    public bool DirectoryReadable { get; set; }
    public long DirectoryEntries { get; set; }
    public long ContentEntries { get; set; }
    public int RejectedEntries { get; set; }
    [JsonIgnore] public int ObservedRejectedEntries { get; internal set; }
    [JsonIgnore] public IReadOnlyDictionary<string, int>? RejectedByExtension { get; internal set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArchiveDiagnostic[]? Diagnostics { get; set; }
    public int PlaceholderEntries { get; set; }
    public int MappedEntries { get; set; }
    public bool HasNameMap { get; set; }
    public int Sampled { get; set; }
    public int Verified { get; set; }
    public int VerifiedContent { get; set; }
    internal int DeferredContentSamples { get; set; }
    public bool DirectoryIsPartial { get; set; }
    public string Warning { get; set; } = "";
    public bool Attempted { get; set; }
    public long Exported { get; set; }
    public long ExistingNotVerified { get; set; }
    public long ExportedContent { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int ExpandedDiscMembers { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int OmittedDiscMembers { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Xp3ProtectionCoverage? Xp3Protection { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PackageEntrySample? UnexportedSample { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PackageEntrySample? RejectedSample { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? FileSize { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HeaderHex { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsPe { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LooksLikeText { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PeripheralKind { get; set; }
    internal bool IsProgramSource => Path.GetExtension(Source).Equals(".exe", StringComparison.OrdinalIgnoreCase);

    public string SourceRole => Temporary ? "temporary" : PeripheralKind != null ? "peripheral" : Format is "" or "待识别封包" && !DirectoryReadable ? "unknown" : "primary";
    // The outer directory may describe only a bootstrap or rejected records. Keep its original counters intact.
    [JsonIgnore] public bool NeedsXp3CoExtraction => !Temporary && PeripheralKind == null &&
        (Format == "XP3" || Format.StartsWith("XP3 (", StringComparison.Ordinal)) &&
        ContentEntries == 0 && VerifiedContent == 0 && (PlaceholderEntries > 0 || RejectedEntries > 0);
    internal const string ProtectedXp3Hint = "受保护封包（仅含占位或拒收项，无直接可读内容，需走 AI 共解）";

    public string? DiagnosticCode => Attempted && !Temporary && DirectoryReadable && Exported == 0 &&
        DirectoryEntries > OmittedDiscMembers && ExistingNotVerified == 0 ? "zero-export" :
        Xp3Protection?.Status == "profile-unverified" ? "protected-members-unverified" : null;
    public long Unexported => Math.Max(0,DirectoryEntries-Exported-OmittedDiscMembers);
    [JsonIgnore] public bool Incomplete => !DirectoryReadable || DirectoryIsPartial || RejectedEntries>0 || Unexported>0;

    public static bool IsBootstrap(string name) => name.Equals("startup.tjs",StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith("__xp3_mapped__/",StringComparison.Ordinal) &&
            name.Split('/') is ["__xp3_mapped__", {Length:32} digest, "startup.tjs"] && digest.All(char.IsAsciiHexDigit));

    internal static bool IsTemporaryWorker(string name)
    {
        const string prefix="KrkrzTempWorker_";
        if(!name.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".xp3",StringComparison.OrdinalIgnoreCase))return false;
        var id=name[prefix.Length..^4];
        return id.Length==16 && id.All(char.IsAsciiHexDigit);
    }

    internal PackageCoverage WithSource(string source)
    {
        var copy = (PackageCoverage)MemberwiseClone();
        copy.Source = source;
        return copy;
    }

    internal static List<PackageCoverage> ForScan(string root,IEnumerable<FormatFinding> findings)
    {
        var result=new List<PackageCoverage>();
        foreach(var file in findings.Where(f=>f.Role=="archive").DistinctBy(f=>f.File.Path,StringComparer.OrdinalIgnoreCase)){
            var row=file.Coverage ?? new PackageCoverage{
                DirectoryReadable=file.NativeReadable,
                DirectoryEntries=file.NativeReadable?file.Entries:0,
                ContentEntries=file.NativeReadable?file.Entries:0,
                DirectoryIsPartial=file.Warning.Length>0 && file.EngineId is "nscripter" or "rgss" or "renpy" or "yuris"
            };
            row.PeripheralKind = file.File.PeripheralKind;
            row.Source=Path.GetRelativePath(root,file.File.Path);
            row.ReaderKey = file.ReaderKey;
            row.Format=file.Format;row.Warning=file.Warning;result.Add(row);
        }
        return result;
    }

    public static void Complete(GameCandidate game,ProjectSession project,IReadOnlySet<string>? verifiedThisRun=null,
        List<PackageCoverage>? supplementary=null,IReadOnlyDictionary<string, HashSet<string>>? archiveRejections=null,
        IReadOnlyDictionary<string, Xp3ProtectionCoverage>? xp3Protection=null, Func<string,int>? expandedDiscMembers=null,
        Func<string,int>? omittedDiscMembers=null)
        => Complete(game,project,verifiedThisRun,supplementary,
            source=>archiveRejections?.GetValueOrDefault(source)?.Select(name=>new PackageEntryRejection(name)).ToArray(),
            xp3Protection,expandedDiscMembers,omittedDiscMembers,null,null);

    internal static void Complete(GameCandidate game,ProjectSession project,IReadOnlySet<string>? verifiedThisRun,
        List<PackageCoverage>? supplementary,Func<string,IReadOnlyList<PackageEntryRejection>?> getRejections,
        IReadOnlyDictionary<string, Xp3ProtectionCoverage>? xp3Protection, Func<string,int>? expandedDiscMembers,
        Func<string,int>? omittedDiscMembers,IReadOnlyDictionary<string,string>? rejectionReasons,
        IReadOnlyDictionary<string,string>? archiveErrors, Xp3Archive.MediaAudit? mediaAudit = null)
    {
        project.Document.AuxiliarySources = new(game.AuxiliarySources, StringComparer.OrdinalIgnoreCase);
        foreach (var child in game.AdditionalEntrances)
            foreach (var item in child.AuxiliarySources)
                project.Document.AuxiliarySources.TryAdd(item.Key, item.Value);
        if(game.PackageCoverage.Count==0 && supplementary is not {Count:>0})return;
        var packages=game.Packages.Select(p=>Path.GetRelativePath(game.Root,p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        packages.UnionWith(game.IndependentSources.Keys.Select(p=>Path.GetRelativePath(game.Root,p)));
        var assets=project.Assets.ToLookup(a=>a.Package.Replace('/','\\'),StringComparer.OrdinalIgnoreCase);
        var rows=new List<PackageCoverage>();
        foreach(var entry in game.PackageCoverage){
            var row=(PackageCoverage)entry.MemberwiseClone();
            row.Attempted=!row.Temporary && packages.Contains(row.Source);
            if (row.Attempted)
            {
                var path = Path.Combine(game.Root, row.Source);
                row.ReaderKey = game.PackageReaders.GetValueOrDefault(path) ?? game.IndependentSources.GetValueOrDefault(path) ?? row.ReaderKey;
            }
            var matching=assets[row.Source.Replace('/','\\')].Where(a=>a.ParentResource==null);
            if(game.EngineId==SiglusGame.Id)matching=matching.Where(a=>a.ArchiveLayout!=SiglusGame.Retained);
            if(row.Format=="Kinetic PAK v10")matching=matching.Where(a=>a.State is "Kinetic-容器" or "Kinetic-原载荷" or "Kinetic-Vorbis");
            if(game.EngineId=="reallive" && row.Format=="SEEN 场景表")matching=matching.Where(a=>a.Name.EndsWith(".rlbc",StringComparison.OrdinalIgnoreCase));
            if(game.EngineId=="softpal" && !matching.Any() && !game.IndependentSources.ContainsKey(Path.Combine(game.Root,row.Source)) &&
                game.Packages.Count(p=>Path.GetFileName(p).Equals(Path.GetFileName(row.Source),StringComparison.OrdinalIgnoreCase))==1)
                matching=assets[Path.GetFileName(row.Source)];
            IEnumerable<AssetRecord>? unverified=null;
            if(verifiedThisRun!=null){
                unverified=matching.Where(a=>!verifiedThisRun.Contains(a.Id));
                row.ExistingNotVerified=unverified.LongCount();
                matching=matching.Where(a=>verifiedThisRun.Contains(a.Id));
            }
            row.ExpandedDiscMembers = row.Attempted && expandedDiscMembers != null ? expandedDiscMembers(Path.Combine(game.Root,row.Source)) : 0;
            row.OmittedDiscMembers = row.Attempted && omittedDiscMembers != null ? omittedDiscMembers(Path.Combine(game.Root,row.Source)) : 0;
            row.Exported=row.Temporary?0:matching.LongCount()+row.ExpandedDiscMembers;
            row.ExportedContent=row.Temporary?0:row.ExpandedDiscMembers+matching.LongCount(a=>(game.EngineId!="kirikiri" || !IsBootstrap(a.Name)) &&
                (game.EngineId!="avg32" || !a.State.StartsWith(AvgPack.RetainedPackState,StringComparison.Ordinal)));
            var failures=getRejections(row.Source);
            if(failures is {Count:>0})RecordRejections(row,failures,rejectionReasons?.GetValueOrDefault(row.Source));
            if(row.Unexported>0)
                row.UnexportedSample=Sample(UnexportedNames(failures,matching,row.ExistingNotVerified>0?unverified:null)
                    .Take((int)Math.Min(row.Unexported,int.MaxValue)));
            if(row.RejectedEntries>0 && string.IsNullOrWhiteSpace(row.Warning))
                row.Warning=$"已拒绝 {row.RejectedEntries} 项。";
            if(archiveErrors?.TryGetValue(row.Source,out var error)==true)
            {
                row.DirectoryIsPartial=true;
                if(string.IsNullOrWhiteSpace(row.Warning))row.Warning=error;
            }
            if(xp3Protection?.TryGetValue(row.Source,out var protection)==true)row.Xp3Protection=protection;
            row.Diagnostics = ArchiveDiagnostic.Measure(failures, matching, assets[row.Source.Replace('/', '\\')],
                verifiedThisRun, archiveErrors?.ContainsKey(row.Source) == true);
            rows.Add(row);
        }
        if(supplementary!=null){
            var otherNames=supplementary.Select(p=>p.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var peripheral = rows.Where(p => p.PeripheralKind != null)
                .ToLookup(p => p.Source, StringComparer.OrdinalIgnoreCase);
            foreach (var row in supplementary)
                row.PeripheralKind ??= peripheral[row.Source].FirstOrDefault()?.PeripheralKind;
            rows.RemoveAll(p=>otherNames.Contains(p.Source));rows.AddRange(supplementary);
        }
        foreach (var row in rows)
        {
            project.Document.AuxiliarySources.Remove(row.Source);
            mediaAudit?.Attach(project,row);
            if (row.DiagnosticCode == "zero-export" && string.IsNullOrWhiteSpace(row.Warning))
                row.Warning = "目录可读，本次导出 0 项。读取器未报告具体原因。";
        }
        project.Document.PackageCoverage=rows;
        var coverageSummary = CoverageSummary.From(project.Document);
        var main=rows.Where(p=>!p.Temporary).ToList();
        long exported=main.Sum(p=>p.Exported),content=main.Sum(p=>p.ExportedContent);
        if(main.Count>0){
            if(content==0 && game.CanTrial && project.Assets.Count==0)
                project.Document.Status="探测结束，未提取到资源";
            else if(content==0 && game.EngineId=="avg32" && main.Any(row=>row.RejectedEntries>0 && row.Exported>0))
                project.Document.Status="已保留未通过校验的 PACK 原件，场景内容待核";
            else if(content==0)
                project.Document.Status=project.Assets.Count>0 && exported==0?"部分提取，已保留其他可读来源":exported>0?"仅导出启动脚本，主体封包资源未导出":"主体封包资源未导出";
            else if(coverageSummary.Primary == 0 && coverageSummary.Peripheral > 0)
                project.Document.Status = coverageSummary.Unknown > 0 ? "已提取外围来源，主体封包待核" : "已提取外围来源";
            else if(coverageSummary.Unknown > 0 && coverageSummary.PrimaryGaps == 0)
                project.Document.Status="已导出，另有来源待核";
            else if(main.Any(p=>p.Incomplete))project.Document.Status="部分提取，主体封包仍有资源未导出";
            else if(game.EngineId=="bgi")project.Document.Status="主体包条目已导出，解码情况见分项结果";
            else if(game.EngineId is "catalog-archives" or "livemaker" or "valkyria" or "fvp" or "kirikiri" or "systemnnn" or SiglusGame.Id or UnityGame.Id ||
                main.Any(p=>p.Format==LocalEngineFallback.Format))project.Document.Status="主体封包已全部导出";
        }
        long? retainedPack=game.EngineId=="avg32"?exported-content:null;
        DataJson.Save(Path.Combine(project.Root,"诊断","封包覆盖报告.json"),new{
            coverageSummary, project.Document.AuxiliarySources, mainPackages=coverageSummary.Primary,temporaryFiles=rows.Count-main.Count,directoryEntries=main.Sum(p=>p.DirectoryEntries),
            exportedContent=content,exportedBootstrap=exported-content-(retainedPack??0),retainedPack,unexported=main.Sum(p=>p.Unexported),
            rejected=main.Sum(p=>p.RejectedEntries),placeholders=main.Sum(p=>p.PlaceholderEntries),
            otherExported=(verifiedThisRun?.Count??project.Assets.Count)-exported+main.Sum(p=>(long)p.ExpandedDiscMembers),
            existingNotVerified=rows.Sum(p=>p.ExistingNotVerified),packages=rows
        });
    }

    private static void RecordRejections(PackageCoverage row,IReadOnlyList<PackageEntryRejection> failures,string? firstReason)
    {
        row.ObservedRejectedEntries=failures.Count;
        // Detection and extraction evidence can overlap. Keep the known count without adding it twice.
        row.RejectedEntries=Math.Max(row.RejectedEntries,failures.Count);
        row.RejectedSample=Sample(failures.Select(failure=>failure.Name));
        row.RejectedByExtension=row.RejectedSample?.ByExtension
            .Where(pair=>pair.Key.StartsWith('.')).ToDictionary(StringComparer.OrdinalIgnoreCase);
        if(row.RejectedEntries>0 && string.IsNullOrWhiteSpace(row.Warning))
            row.Warning=$"已拒绝 {row.RejectedEntries} 项" +
                (string.IsNullOrWhiteSpace(firstReason) ? "。" : "："+firstReason);
    }

    private static IEnumerable<string> UnexportedNames(IReadOnlyList<PackageEntryRejection>? failures,
        IEnumerable<AssetRecord> exported,IEnumerable<AssetRecord>? unverified)
    {
        if(failures is not {Count:>0})return unverified?.Select(AssetName)??[];

        var exportedNames=failures.Any(failure=>!failure.MissingMember)
            ? exported.Select(AssetName).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        // Catalog readers report skipped directory rows in order, including distinct rows with the same name.
        var missing=failures.Where(failure=>failure.MissingMember || exportedNames?.Contains(failure.Name.Replace('\\','/'))!=true)
            .Select(failure=>failure.Name);
        if(unverified==null)return missing;

        var previouslyReported=failures.Select(failure=>failure.Name.Replace('\\','/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return missing.Concat(unverified.Select(AssetName).Where(name=>!previouslyReported.Contains(name)));

        static string AssetName(AssetRecord asset) => (asset.OriginalName??asset.Name).Replace('\\','/');
    }

    private static PackageEntrySample? Sample(IEnumerable<string> names)
    {
        var sample=new List<string>(NameSampleLimit);
        var extensions=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        const string other="（其他扩展名）";
        int trackedExtensions=0;
        foreach(string name in names)
        {
            if(sample.Count<NameSampleLimit)sample.Add(name);
            var suffix=Path.GetExtension(name.AsSpan());
            string extension=suffix.Length switch
            {
                0=>"（无扩展名）",
                <=ExtensionLengthLimit=>suffix.ToString().ToLowerInvariant(),
                _=>other
            };
            if(extension!=other && !extensions.ContainsKey(extension))
            {
                if(trackedExtensions>=ExtensionBucketLimit)extension=other;
                else trackedExtensions++;
            }
            extensions[extension]=extensions.GetValueOrDefault(extension)+1;
        }
        return sample.Count==0?null:new(sample.ToArray(),extensions);
    }

    internal static ScanStage ResourceStage(ProjectSession project)
    {
        var main=project.Document.PackageCoverage.Where(p=>!p.Temporary).ToList();
        if(main.Count==0){
            bool bootstrapOnly=!project.Document.Imported && project.Document.Engine=="Kirikiri / XP3" &&
                project.Assets.Count>0 && project.Assets.All(a=>IsBootstrap(a.Name));
            if(project.Document.Status=="仅找到程序内嵌资源，游戏主体待验证")return new(){Name="原始资源",State="partial",Description=project.Document.Status};
            if(bootstrapOnly)return new(){Name="原始资源",State="unavailable",Description="旧项目仅包含启动脚本，主体资源待复查"};
            return new(){Name="原始资源",State=project.Assets.Count>0?"available":"unavailable",Description=$"{project.Assets.Count:N0} 个索引条目"};
        }
        long content=main.Sum(p=>p.ExportedContent);
        var primary = main.Where(row => row.SourceRole == "primary").ToArray();
        string summary = $"{CoverageSummary.From(project.Document).Description}，已导出 " +
            $"{primary.Sum(row => row.ExportedContent):N0} / {primary.Sum(row => row.ContentEntries - row.OmittedDiscMembers):N0} 项主体封包资源";
        long peripheralContent = main.Where(row => row.SourceRole == "peripheral").Sum(row => row.ExportedContent);
        if (peripheralContent > 0) summary += $"，外围来源已导出 {peripheralContent:N0} 项";
        int unavailable=main.Count(p=>p.SourceRole=="primary" && !p.DirectoryReadable);
        if(unavailable>0)summary+=$"，另有 {unavailable} 个包的目录未能读取";
        long other=project.Assets.Count-main.Sum(p=>p.Exported+p.ExistingNotVerified-p.ExpandedDiscMembers);
        long stale=main.Sum(p=>p.ExistingNotVerified);
        if(stale>0)summary+=$"，旧索引中有 {stale:N0} 项本次未复核";
        if(other>0)summary+=$"，另有 {other:N0} 项散装或其他来源";
        return new(){Name="原始资源",Description=summary,State=content==0?"unavailable":main.Any(p=>p.Incomplete)?"partial":"available"};
    }

    public static string ProtectionSummary(IEnumerable<PackageCoverage> rows)
    {
        var reports = rows.Where(row => !row.Temporary).Select(row => row.Xp3Protection).OfType<Xp3ProtectionCoverage>().ToArray();
        if (reports.Length == 0) return "";
        long total = reports.Sum(row => (long)row.ProtectedEntries);
        long failed = reports.SelectMany(row => row.UnverifiedByExtension?.Values ?? []).Sum(count => (long)count);
        int pending = reports.Count(row => row.Status == "profile-unverified");
        string message = $"XP3 受保护目录条目 {total:N0} 项。";
        if (failed > 0) message += $"本次有 {failed:N0} 项未通过载荷校验，扩展名统计见封包覆盖报告。";
        if (pending > 0) message += $"{pending:N0} 个包尚缺通过多样本校验的配置。" + reports[0].ConfigurationHint;
        foreach(string issue in reports.SelectMany(row=>row.ConfigurationDiagnostics).Distinct(StringComparer.Ordinal).Take(4))
            message += "\n" + issue;
        return message;
    }
}
