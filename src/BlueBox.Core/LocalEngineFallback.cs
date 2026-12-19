using System.Text.Json;

namespace BlueBox.Core;

public static class LocalEngineResolution
{
    public const string Official = "official";
    public const string Mechanical = "local-mechanical";
    public const string Recipe = "local-ai-recipe";
    public const string Independent = "independent-explore";
}

public sealed record LocalEngineMatch(string Id, string Name, string EngineId, string ExecutionKind,
    string Source, string ResolutionTier, string Summary, string? AlgorithmNotes, string? LineageId = null, int Revision = 1);

internal static class LocalEngineFallback
{
    internal const string EngineId = "local-engine";
    internal const string Format = "本机引擎库";
    private const int MaxMatchingFiles = 256;
    private const int MaxReaderTrials = 64;
    private const int MaxOfficialMediaChecks = 16;
    private const int MaxOfficialMediaBytes = 16 * 1024 * 1024;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    private sealed record Match(LocalEngineRecord Record, LocalEngineMatch Evidence);

    internal sealed class Extraction(string path, LocalEngineMatch match)
    {
        internal string Path { get; } = path;
        internal LocalEngineMatch Match { get; } = match;
        internal HashSet<string> ExportedIds { get; } = new(Paths);
        internal IReadOnlyList<AssetRecord> InvalidOfficialMedia { get; init; } = [];
        internal int Count { get; set; }
        internal bool Complete { get; set; }
        internal string? Error { get; set; }
    }

    internal static void AddToScan(ScanInventory scan, string portableRoot, bool allowed)
    {
        var report = scan.Report;
        var official = report.Candidates.Concat(report.Candidates.SelectMany(c => c.AdditionalEntrances)).ToArray();
        foreach (var candidate in official)
        {
            candidate.LocalEnginePortableRoot = portableRoot;
            candidate.LocalEngineFallbackAllowed = allowed;
            if (!OfficialEntry(candidate)) candidate.ResolutionTier = LocalEngineResolution.Independent;
        }
        if (!allowed || scan.Files.Count == 0 || official.Length == 0 && EngineProfiles.IsInstaller(scan, scan.Selected)) return;

        var known = scan.Findings.Where(f => f.NativeReadable)
            .Select(f => f.File.Path).ToHashSet(Paths);
        foreach (var candidate in official)
            foreach (var row in candidate.PackageCoverage.Where(p => p.DeferredContentSamples > 0))
                known.Add(Path.GetFullPath(row.Source, candidate.Root));
        var sources = scan.Files.Where(file => file.Length > 0 && file.AuxiliaryText == null && !known.Contains(file.Path));
        if (!sources.Any()) return;
        var library = ReadLibrary(portableRoot, scan.Note, scan.Token);
        if (library.Count == 0) return;

        var orderedPaths = sources.OrderByDescending(file => file.Length).ThenBy(file => file.Path, Paths).Select(file => file.Path);
        foreach (var hit in Find(orderedPaths, scan.Selected, library, scan.Note, scan.Token))
        {
            string path = hit.Evidence.Source;
            var owner = official.FirstOrDefault(candidate => OfficialEntry(candidate) &&
                (candidate.Packages.Contains(path, Paths) || candidate.IndependentSources.ContainsKey(path)));
            owner ??= report.Candidates.Where(candidate => OfficialEntry(candidate) && SafeFiles.Within(path, candidate.Root))
                .OrderByDescending(candidate => candidate.Root.Length).FirstOrDefault();
            bool mechanical = hit.Evidence.ResolutionTier == LocalEngineResolution.Mechanical;
            if (owner == null)
            {
                string directory = Path.GetDirectoryName(path)!;
                var existing = report.Candidates.Where(candidate => ScanInventory.Same(candidate.Root, directory)).ToArray();
                owner = existing.FirstOrDefault(candidate => candidate.LocalEngineId != null)
                    ?? existing.FirstOrDefault(candidate => candidate.EngineId == "unknown")
                    ?? existing.FirstOrDefault(candidate => candidate.ResolutionTier == LocalEngineResolution.Independent);
                if (owner == null)
                {
                    owner = new GameCandidate
                    {
                        Root = directory,
                        Title = Path.GetFileName(directory),
                        EngineId = "unknown",
                        TotalFiles = scan.Files.Count(file => SafeFiles.Within(file.Path, directory)),
                        LocalEnginePortableRoot = portableRoot,
                        LocalEngineFallbackAllowed = allowed
                    };
                    NativeCapabilityCatalog.Apply(owner, scan);
                    report.Candidates.Add(owner);
                }
                if (owner.LocalEngineId == null || mechanical && owner.ResolutionTier != LocalEngineResolution.Mechanical)
                    Promote(owner, hit, mechanical);
            }
            owner.LocalEngineMatches.Add(hit.Evidence);
            report.LocalEngineMatches.Add(hit.Evidence);
            owner.Evidence.Add(new ScanEvidence { Kind = hit.Evidence.ResolutionTier, Path = path,
                Description = Format + " · " + hit.Record.Name });
            if (!mechanical) continue;
            owner.LocalArchiveSources.Add(path);
            if (owner.EngineId != EngineId) continue;
            if (!owner.Packages.Contains(path, Paths))
            {
                owner.Packages.Add(path);
                owner.EstimatedEntries++;
            }
            string source = Path.GetRelativePath(owner.Root, path);
            string key = source.Replace('\\', '/');
            var coverage = owner.PackageCoverage.FirstOrDefault(row => Paths.Equals(row.Source.Replace('\\', '/'), key));
            if (coverage == null)
                owner.PackageCoverage.Add(coverage = new PackageCoverage { Source = source });
            coverage.PriorOfficial = coverage.RememberOfficial();
            if (coverage.Format == "待识别封包") coverage.Warning = "";
            coverage.Format = Format;
            coverage.DirectoryReadable = true;
        }
        if (report.LocalEngineMatches.Count > 0)
            report.Candidates = report.Candidates.OrderBy(candidate => OfficialEntry(candidate) ? 0 :
                candidate.ResolutionTier == LocalEngineResolution.Mechanical ? 1 :
                candidate.ResolutionTier == LocalEngineResolution.Recipe ? 2 : 3).ToList();
    }

    private static void Promote(GameCandidate candidate, Match hit, bool mechanical)
    {
        candidate.Engine = Format + " · " + hit.Record.Name;
        candidate.EngineId = mechanical ? EngineId : "unknown";
        candidate.Confidence = "confirmed-local";
        candidate.ResolutionTier = hit.Evidence.ResolutionTier;
        candidate.LocalEngineId = hit.Record.Id;
        candidate.LocalEngineName = hit.Record.Name;
        candidate.CanExtract = mechanical;
        candidate.Capability = mechanical ? "已使用本机规则独立试读，可提取。" : "已命中本机方案指引，可转 AI 共解。";
        candidate.Score = Math.Max(candidate.Score, 3000 + (candidate.RecommendedExe.Length > 0 ? 100 : 0) + (mechanical ? 50 : 0));
        SetStage("引擎识别", "available", candidate.Engine);
        SetStage("资源提取", mechanical ? "available" : "partial", candidate.Capability);

        void SetStage(string name, string state, string description)
        {
            var stage = candidate.Stages.FirstOrDefault(stage => stage.Name == name);
            if (stage == null)
                candidate.Stages.Add(stage = new ScanStage { Name = name });
            stage.State = state;
            stage.Description = description;
        }
    }

    internal static bool OfficialEntry(GameCandidate candidate) =>
        candidate.ResolutionTier != LocalEngineResolution.Mechanical &&
        (candidate.CanExtract || candidate.LooseVideos.Count > 0 ||
         candidate.EngineId == "kirikiri" && candidate.PackageCoverage.Any(row => row.DeferredContentSamples > 0));

    internal static void Describe(ScanResult report)
    {
        var entry = GameScanner.SelectDefaultExtractionCandidate(report.Candidates, scoped: false);
        report.ResolutionTier = entry is { } confirmed && OfficialEntry(confirmed) ? LocalEngineResolution.Official
            : report.LocalEngineMatches.Any(match => match.ResolutionTier == LocalEngineResolution.Mechanical) ? LocalEngineResolution.Mechanical
            : report.LocalEngineMatches.Count > 0 ? LocalEngineResolution.Recipe : LocalEngineResolution.Independent;
        if (report.ResolutionTier == LocalEngineResolution.Recipe)
            report.Guidance = "本机引擎库有已确认的方案指引，可在授权范围内核对格式并共解。";
        else if (report.ResolutionTier == LocalEngineResolution.Independent && report.FolderKind != "installer")
            report.Notes.Add("官方和本机库尚无可用读取办法。可按授权范围独立核对格式，经入库或补丁验真后提交提案。");
    }

    internal static IEnumerable<ResourceSlice> Extract(GameCandidate game, IEnumerable<AssetRecord> officialAssets,
        List<Extraction> used, List<string> notes, CancellationToken token)
    {
        if (!game.LocalEngineFallbackAllowed) yield break;
        var paths = game.Packages.Concat(game.IndependentSources.Keys).Concat(game.LocalArchiveSources).Distinct(Paths).ToArray();
        if (paths.Length == 0) yield break;
        var library = ReadLibrary(game.LocalEnginePortableRoot, notes.Add, token);
        if (library.Count == 0) yield break;
        var extensions = library.SelectMany(record => record.Extensions).ToHashSet(Paths);
        paths = paths.Where(path => extensions.Contains(Path.GetExtension(path))).ToArray();
        if (paths.Length == 0) yield break;
        string SourceKey(string path) => Path.GetRelativePath(game.Root, path).Replace('\\', '/');
        var sourceKeys = paths.Select(SourceKey).ToHashSet(Paths);
        var outputs = new Dictionary<string, List<AssetRecord>>(Paths);
        var failedOrPendingCounts = new Dictionary<string, int>(Paths);
        foreach (var asset in officialAssets)
        {
            token.ThrowIfCancellationRequested();
            if (asset.ParentResource != null || PackageCoverage.IsBootstrap(asset.Name)) continue;
            bool failedOrPending = asset.Error.Length > 0 || asset.Category == "待解码资源";
            string package = asset.Package.Replace('\\', '/');
            AddOutput(package, asset, failedOrPending);
            if (!Paths.Equals(package, asset.Id)) AddOutput(asset.Id, asset, failedOrPending);
        }
        void AddOutput(string key, AssetRecord asset, bool failedOrPending)
        {
            if (!sourceKeys.Contains(key)) return;
            if (failedOrPending)
            {
                failedOrPendingCounts[key] = failedOrPendingCounts.GetValueOrDefault(key) + 1;
                return;
            }
            if (!outputs.TryGetValue(key, out var rows)) outputs[key] = rows = [];
            rows.Add(asset);
        }
        var invalid = new Dictionary<string, List<AssetRecord>>(Paths);
        bool CanRetry(string path)
        {
            string key = SourceKey(path);
            if (!outputs.TryGetValue(key, out var assets)) return true;
            int validCount = assets.Count;
            int failedOrPendingCount = failedOrPendingCounts.GetValueOrDefault(key);
            bool lowValidRate = failedOrPendingCount >= 8 && validCount * 10L < validCount + (long)failedOrPendingCount;
            if (validCount > MaxOfficialMediaChecks) return lowValidRate;
            long remaining = MaxOfficialMediaBytes;
            foreach (var asset in assets)
            {
                if (asset.DecodedSize < 0 || asset.DecodedSize > remaining || !InvalidDirectMedia(asset, token)) return lowValidRate;
                remaining -= asset.DecodedSize;
            }
            invalid[path] = assets;
            return true;
        }
        foreach (var hit in Find(paths, game.Root, library, notes.Add, token, CanRetry))
        {
            if (hit.Evidence.ResolutionTier != LocalEngineResolution.Mechanical) continue;
            string path = hit.Evidence.Source;
            var outcome = new Extraction(path, hit.Evidence) { InvalidOfficialMedia = invalid.GetValueOrDefault(path) ?? [] };
            used.Add(outcome);
            using var rows = LocalEngineArchiveReader.Read(path, game.Root, hit.Record, token).GetEnumerator();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                ResourceSlice row;
                try
                {
                    if (!rows.MoveNext()) { outcome.Complete = true; break; }
                    row = rows.Current;
                    if (!Paths.Equals(path, row.Source)) throw new InvalidDataException("本机读取器返回意外来源。");
                    outcome.Count++;
                }
                catch (Exception error) when (IsFailure(error))
                {
                    outcome.Error = error.Message;
                    notes.Add(Path.GetFileName(path) + "：本机引擎库读取中止。" + error.Message);
                    break;
                }
                yield return row;
            }
        }
    }

    private static bool InvalidDirectMedia(AssetRecord asset, CancellationToken token)
    {
        string? expected = Path.GetExtension(asset.Name).ToLowerInvariant() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" => "image",
            ".wav" or ".ogg" or ".opus" or ".mp3" or ".m4a" => "audio",
            ".mp4" => "video",
            _ => null
        };
        if (expected == null || asset.PreviewPath.Length > 0 && !Paths.Equals(asset.PreviewPath, asset.RawPath)) return false;
        try
        {
            using var input = File.OpenRead(asset.RawPath);
            if (input.Length != asset.DecodedSize) return false;
            return ExternalMediaProbe.Inspect(input, asset.Name, asset.Sha256, token).Kind != expected;
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException or OverflowException or System.Text.DecoderFallbackException)
        {
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool CanRecover(GameCandidate game, string path, CancellationToken token)
    {
        if (!game.LocalEngineFallbackAllowed) return false;
        var library = ReadLibrary(game.LocalEnginePortableRoot, null, token);
        return library.Count > 0 && Find([path], game.Root, library, null, token)
            .Any(hit => hit.Evidence.ResolutionTier == LocalEngineResolution.Mechanical);
    }

    internal static (string Tier, IReadOnlyList<LocalEngineMatch> Matches) Diagnose(ProjectSession project, string portableRoot,
        CancellationToken token, Action<string>? warning = null)
    {
        var document = project.Document;
        bool complete = !document.Imported && document.CoExtraction?.Origin != "ingest" &&
            project.Assets.Count > 0 && !document.PackageCoverage.Any(p => !p.Temporary && p.Incomplete);
        if (complete && document.LocalEngineMatches is not { Count: > 0 } &&
            document.ResolutionTier is null or LocalEngineResolution.Official)
            return (LocalEngineResolution.Official, []);
        var active = ReadLibrary(portableRoot, warning, token);
        LocalEngineMatch[] matches = [];
        if (!document.Imported && Path.IsPathFullyQualified(document.SourceRoot) && active.Count > 0)
        {
            if (Directory.Exists(document.SourceRoot))
            {
                var sources = document.PackageCoverage.Where(p => !p.Temporary && p.Incomplete)
                    .Select(p => Path.GetFullPath(p.Source, document.SourceRoot))
                    .Concat((document.LocalEngineMatches ?? []).Select(match => match.Source))
                    .Concat(active.Where(record => record.BoundProjectId == document.ProjectId).Select(record => record.SourcePackagePath))
                    .Distinct(Paths);
                matches = Find(sources, document.SourceRoot, active, warning, token).Select(hit => hit.Evidence).ToArray();
            }
            else if (document.LocalEngineMatches is { Count: > 0 } stored)
            {
                var byId = active.ToDictionary(record => record.Id, StringComparer.Ordinal);
                var retained = new List<LocalEngineMatch>();
                foreach (var match in stored.OfType<LocalEngineMatch>())
                {
                    token.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(match.Id) || string.IsNullOrEmpty(match.Source) ||
                        !byId.TryGetValue(match.Id, out var record)) continue;
                    retained.Add(CreateMatch(match.Source, record).Evidence);
                }
                matches = retained.DistinctBy(match => (match.Id, match.Source)).ToArray();
                if (matches.Length > 0)
                    warning?.Invoke("原始游戏目录当前不可用。保留与现行签章记录对应的项目证据，未重新核对源封包。");
            }
        }
        string tier = matches.Any(match => match.ResolutionTier == LocalEngineResolution.Mechanical) ? LocalEngineResolution.Mechanical
            : matches.Length > 0 ? LocalEngineResolution.Recipe
            : (document.ResolutionTier is null or LocalEngineResolution.Official) &&
              complete
                ? LocalEngineResolution.Official : LocalEngineResolution.Independent;
        return (tier, matches);
    }

    internal static bool Complete(GameCandidate game, ProjectSession project, IReadOnlySet<string> verified,
        List<Extraction> reads, List<LocalEngineMatch> supplementary, List<PackageCoverage> coverageRows, CancellationToken token)
    {
        var document = project.Document;
        var evidence = supplementary.Where(match => match.ResolutionTier == LocalEngineResolution.Mechanical).ToList();
        var advisorySources = game.LocalEngineMatches.Concat(supplementary)
            .Where(match => match.ResolutionTier == LocalEngineResolution.Recipe)
            .Select(match => match.Source).Distinct(Paths).ToArray();
        if (game.LocalEngineFallbackAllowed && advisorySources.Length > 0)
        {
            var active = ReadLibrary(game.LocalEnginePortableRoot, document.Notes.Add, token);
            evidence.AddRange(Find(advisorySources, game.Root, active, document.Notes.Add, token)
                .Where(hit => hit.Evidence.ResolutionTier == LocalEngineResolution.Recipe).Select(hit => hit.Evidence));
        }
        var outputs = reads.Count == 0 ? null : project.Assets.ToDictionary(asset => asset.Id, Paths);
        bool changedIndex = false;
        bool applied = evidence.Any(match => match.ResolutionTier == LocalEngineResolution.Mechanical);
        foreach (var read in reads)
        {
            string source = Path.GetRelativePath(game.Root, read.Path);
            string key = source.Replace('\\', '/');
            var assets = read.ExportedIds.Select(id => outputs![id]).ToArray();
            var coverage = new PackageCoverage
            {
                Source = source, Format = Format, Attempted = true, DirectoryReadable = read.Count > 0 || read.Complete,
                DirectoryEntries = read.Count, ContentEntries = read.Count, DirectoryIsPartial = !read.Complete,
                Exported = Math.Min(read.Count, assets.Length), ExportedContent = Math.Min(read.Count,
                    assets.Count(asset => !PackageCoverage.IsBootstrap(asset.Name) && asset.Error.Length == 0)),
                RejectedEntries = read.Error == null ? 0 : 1, Warning = read.Error ?? ""
            };
            coverage.PriorOfficial = coverageRows.FirstOrDefault(row => Paths.Equals(row.Source.Replace('\\', '/'), key))?.RememberOfficial();
            coverageRows.RemoveAll(row => Paths.Equals(row.Source.Replace('\\', '/'), key));
            coverageRows.Add(coverage);
            if (coverage.ExportedContent == 0) continue;
            foreach (var retained in read.InvalidOfficialMedia)
            {
                retained.Kind = "other";
                retained.Category = "待解码资源";
                retained.State = "官方导出的原件未通过媒体校验，原件已保留";
                retained.Error = "官方导出的载荷未通过媒体格式校验。";
                retained.PreviewPath = "";
                retained.PreviewSha256 = "";
                retained.PreviewByteLength = 0;
                changedIndex = true;
            }
            evidence.Add(read.Match);
            applied = true;
        }
        if (applied) document.ResolutionTier = LocalEngineResolution.Mechanical;
        else if (evidence.Count > 0) document.ResolutionTier = LocalEngineResolution.Recipe;
        else if (game.CanTrial || game.EngineId == EngineId || verified.Count == 0)
            document.ResolutionTier = LocalEngineResolution.Independent;
        else document.ResolutionTier = null;
        document.LocalEngineMatches = evidence.Count == 0 ? null : evidence.Distinct().ToList();
        return changedIndex;
    }

    internal static IReadOnlyList<LocalEngineRecord> ReadLibrary(string portableRoot, Action<string>? warning, CancellationToken token)
    {
        if (BlindTestMode.IsActive) return [];
        try { return new LocalEngineStore(portableRoot).ReadConfirmed(token, warning); }
        catch (Exception error) when (IsFailure(error))
        {
            warning?.Invoke(Format + "读取失败：" + error.Message);
            return [];
        }
    }

    private static IEnumerable<Match> Find(IEnumerable<string> files, string root, IReadOnlyList<LocalEngineRecord> library,
        Action<string>? warning, CancellationToken token, Predicate<string>? shouldTry = null)
    {
        var byExtension = library.OrderByDescending(record => record.MagicHex?.Length ?? 0).ThenBy(record => record.Id, StringComparer.Ordinal)
            .SelectMany(record => record.Extensions.Select(extension => (extension, record)))
            .ToLookup(pair => pair.extension, pair => pair.record, Paths);
        int tested = 0;
        int readerTrials = 0;
        foreach (string file in files)
        {
            token.ThrowIfCancellationRequested();
            string extension = Path.GetExtension(file);
            if (!byExtension.Contains(extension)) continue;
            if (++tested > MaxMatchingFiles) { warning?.Invoke("本机引擎试读达到文件预算。"); yield break; }
            Match? selected = null;
            try
            {
                string path = AgentPaths.SourceMember(root, file, allowAbsolute: true);
                using var input = File.OpenRead(path);
                bool? eligible = null;
                PeImageLayout? layout = null;
                foreach (var record in byExtension[extension])
                {
                    token.ThrowIfCancellationRequested();
                    if (record.MagicHex == null || LocalEngineMagic.Check(input, record, ref layout) != null) continue;
                    if (!(eligible ??= shouldTry?.Invoke(path) ?? true)) break;
                    if (record.ExecutionKind == "ai-recipe")
                    {
                        selected ??= CreateMatch(path, record);
                        continue;
                    }
                    try
                    {
                        if (readerTrials >= MaxReaderTrials)
                        {
                            if (readerTrials++ == MaxReaderTrials) warning?.Invoke("本机引擎试读达到读取器预算。");
                            continue;
                        }
                        readerTrials++;
                        if (!LocalEngineArchiveReader.ReadSample(path, root, record, token)
                                .Any(slice => LocalEngineVerifier.IsVerifiedPayload(slice, token))) continue;
                        selected = CreateMatch(path, record);
                        break;
                    }
                    catch (Exception error) when (IsFailure(error))
                    {
                        warning?.Invoke(Path.GetFileName(path) + "：本机规则试读失败。" + error.Message);
                    }
                }
            }
            catch (Exception error) when (IsFailure(error))
            {
                warning?.Invoke(Path.GetFileName(file) + "：无法核对本机规则来源。" + error.Message);
            }
            if (selected != null) yield return selected;
        }
    }

    private static Match CreateMatch(string path, LocalEngineRecord record)
    {
        bool recipe = record.ExecutionKind == "ai-recipe";
        return new(record, new LocalEngineMatch(record.Id, record.Name, record.EngineId, record.ExecutionKind, path,
            recipe ? LocalEngineResolution.Recipe : LocalEngineResolution.Mechanical, record.Summary,
            recipe ? record.AlgorithmNotes : null, record.LineageId, record.Revision));
    }

    private static bool IsFailure(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
            FormatException or OverflowException or JsonException or NotSupportedException;
}
