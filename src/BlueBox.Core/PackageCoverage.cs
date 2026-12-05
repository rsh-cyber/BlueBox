using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed record Xp3ProtectionCoverage(int ProtectedEntries, IReadOnlyDictionary<string, int> DirectoryByExtension,
    string Status, string? VerifiedProfile, int VoteSamples, int MatchingSamples, int RunnerUpSamples,
    IReadOnlyDictionary<string, int>? UnverifiedByExtension, string[] ConfigurationDiagnostics)
{
    public string ConfigurationHint => "可在便携 Data/profiles 中放入合法取得且与版本对应的 Xp3Cx.user.json 或 Formats.dat，重新扫描后按多样本 Adler32 校验。";
}

/// <summary>Directory evidence and independently measured extraction results for one source archive.</summary>
public sealed class PackageCoverage
{
    public string Source { get; set; } = "";
    public string Format { get; set; } = "";
    public bool Temporary { get; set; }
    public bool DirectoryReadable { get; set; }
    public long DirectoryEntries { get; set; }
    public long ContentEntries { get; set; }
    public int RejectedEntries { get; set; }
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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Xp3ProtectionCoverage? Xp3Protection { get; set; }
    public long Unexported => Math.Max(0,DirectoryEntries-Exported);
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
            row.Source=Path.GetRelativePath(root,file.File.Path);
            row.Format=file.Format;row.Warning=file.Warning;result.Add(row);
        }
        return result;
    }

    public static void Complete(GameCandidate game,ProjectSession project,IReadOnlySet<string>? verifiedThisRun=null,
        List<PackageCoverage>? supplementary=null,IReadOnlyDictionary<string, HashSet<string>>? archiveRejections=null,
        IReadOnlyDictionary<string, Xp3ProtectionCoverage>? xp3Protection=null)
    {
        if(game.PackageCoverage.Count==0 && supplementary is not {Count:>0})return;
        var packages=game.Packages.Select(p=>Path.GetRelativePath(game.Root,p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        packages.UnionWith(game.IndependentSources.Keys.Select(p=>Path.GetRelativePath(game.Root,p)));
        var assets=project.Assets.ToLookup(a=>a.Package.Replace('/','\\'),StringComparer.OrdinalIgnoreCase);
        var rows=new List<PackageCoverage>();
        foreach(var entry in game.PackageCoverage){
            var row=(PackageCoverage)entry.MemberwiseClone();
            row.Attempted=!row.Temporary && packages.Contains(row.Source);
            var matching=assets[row.Source.Replace('/','\\')].Where(a=>a.ParentResource==null);
            if(game.EngineId==SiglusGame.Id)matching=matching.Where(a=>a.ArchiveLayout!=SiglusGame.Retained);
            if(row.Format=="Kinetic PAK v10")matching=matching.Where(a=>a.State is "Kinetic-容器" or "Kinetic-原载荷" or "Kinetic-Vorbis");
            if(game.EngineId=="reallive" && row.Format=="SEEN 场景表")matching=matching.Where(a=>a.Name.EndsWith(".rlbc",StringComparison.OrdinalIgnoreCase));
            if(game.EngineId=="softpal" && !matching.Any() && !game.IndependentSources.ContainsKey(Path.Combine(game.Root,row.Source)) &&
                game.Packages.Count(p=>Path.GetFileName(p).Equals(Path.GetFileName(row.Source),StringComparison.OrdinalIgnoreCase))==1)
                matching=assets[Path.GetFileName(row.Source)];
            if(verifiedThisRun!=null){
                row.ExistingNotVerified=matching.LongCount(a=>!verifiedThisRun.Contains(a.Id));
                matching=matching.Where(a=>verifiedThisRun.Contains(a.Id));
            }
            row.Exported=row.Temporary?0:matching.LongCount();
            row.ExportedContent=row.Temporary?0:matching.LongCount(a=>(game.EngineId!="kirikiri" || !IsBootstrap(a.Name)) &&
                (game.EngineId!="avg32" || !a.State.StartsWith(AvgPack.RetainedPackState,StringComparison.Ordinal)));
            if(archiveRejections!=null && archiveRejections.TryGetValue(row.Source,out var failures))
                row.RejectedEntries=Math.Max(row.RejectedEntries,failures.Count);
            if(xp3Protection?.TryGetValue(row.Source,out var protection)==true)row.Xp3Protection=protection;
            rows.Add(row);
        }
        if(supplementary!=null){
            var otherNames=supplementary.Select(p=>p.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
            rows.RemoveAll(p=>otherNames.Contains(p.Source));rows.AddRange(supplementary);
        }
        project.Document.PackageCoverage=rows;
        var main=rows.Where(p=>!p.Temporary).ToList();
        long exported=main.Sum(p=>p.Exported),content=main.Sum(p=>p.ExportedContent);
        if(main.Count>0){
            if(content==0 && game.CanTrial && project.Assets.Count==0)
                project.Document.Status="探测结束，未提取到资源";
            else if(content==0 && game.EngineId=="avg32" && main.Any(row=>row.RejectedEntries>0 && row.Exported>0))
                project.Document.Status="已保留未通过校验的 PACK 原件，场景内容待核";
            else if(content==0)
                project.Document.Status=project.Assets.Count>0 && exported==0?"部分提取，已保留其他可读来源":exported>0?"仅导出启动脚本，主体封包资源未导出":"主体封包资源未导出";
            else if(main.Any(p=>p.Incomplete))project.Document.Status="部分提取，主体封包仍有资源未导出";
            else if(game.EngineId=="bgi")project.Document.Status="主体包条目已导出，解码情况见分项结果";
            else if(game.EngineId is "catalog-archives" or "livemaker" or "valkyria" or "fvp" or "kirikiri" or "systemnnn" or SiglusGame.Id or UnityGame.Id)project.Document.Status="主体封包已全部导出";
        }
        long? retainedPack=game.EngineId=="avg32"?exported-content:null;
        DataJson.Save(Path.Combine(project.Root,"诊断","封包覆盖报告.json"),new{
            mainPackages=main.Count,temporaryFiles=rows.Count-main.Count,directoryEntries=main.Sum(p=>p.DirectoryEntries),
            exportedContent=content,exportedBootstrap=exported-content-(retainedPack??0),retainedPack,unexported=main.Sum(p=>p.Unexported),
            rejected=main.Sum(p=>p.RejectedEntries),placeholders=main.Sum(p=>p.PlaceholderEntries),
            otherExported=(verifiedThisRun?.Count??project.Assets.Count)-exported,
            existingNotVerified=rows.Sum(p=>p.ExistingNotVerified),packages=rows
        });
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
        long expected=main.Sum(p=>p.ContentEntries),content=main.Sum(p=>p.ExportedContent);
        string summary=$"{main.Count} 个主体封包，已导出 {content:N0} / {expected:N0} 项已识别主体资源";
        int unavailable=main.Count(p=>!p.DirectoryReadable);
        if(unavailable>0)summary+=$"，另有 {unavailable} 个包的目录未能读取";
        long other=project.Assets.Count-main.Sum(p=>p.Exported+p.ExistingNotVerified);
        long stale=main.Sum(p=>p.ExistingNotVerified);
        if(stale>0)summary+=$"，旧索引中有 {stale:N0} 项本次未复核";
        if(other>0)summary+=$"，另有 {other:N0} 项散装或其他来源";
        return new(){Name="原始资源",Description=summary,State=content==0?"unavailable":main.Any(p=>p.Incomplete)?"partial":"available"};
    }

    internal static string ScanSummary(IReadOnlyList<PackageCoverage> rows)
    {
        var main=rows.Where(r=>!r.Temporary).ToList();
        if(main.Count==0)return "";
        string text=$"{main.Count} 个主体封包，已读目录 {main.Count(r=>r.DirectoryReadable)} 个，共 {main.Sum(r=>r.DirectoryEntries):N0} 个目录条目";
        int sampled=main.Sum(r=>r.Sampled);
        if(sampled>0)text+=$"，内容抽验通过 {main.Sum(r=>r.Verified)}/{sampled} 项（主体 {main.Sum(r=>r.VerifiedContent)} 项）";
        int temporary=rows.Count-main.Count;
        if(temporary>0)text+=$"，另列 {temporary} 个临时文件";
        return text;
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
