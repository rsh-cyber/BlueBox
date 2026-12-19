using System.Security.Cryptography;
using System.Text.Json;

namespace BlueBox.Core.Workflows;

// The existence of an asset index does not imply that extraction, script
// parsing or publication finished. This small ledger is advanced only after
// the corresponding stage has returned and its files have been committed.
internal sealed class WorkflowCheckpoint(string root, GameCandidate game, ExtractionMode mode, bool compose,
    bool organize, bool semantic, OrganizeRules? rules, string? readerFingerprint, bool scanLimited)
{
    private sealed class Ledger
    {
        public int Schema { get; init; } = 1;
        public string ProjectId { get; set; } = "";
        public string RootBinding { get; init; } = "";
        public int ExpectedStages { get; init; }
        public string Entrance { get; set; } = "";
        public string Reader { get; set; } = "";
        public string Rules { get; set; } = "";
        public string Options { get; set; } = "";
        public Dictionary<string, string> Sources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Outputs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Stages { get; set; } = [];
        public string? Active { get; set; }
        public bool Complete { get; set; }
        public string[] Retryable { get; set; } = [];
        public TextParsingReport Text { get; set; } = new();
        public CompositionReport Composition { get; set; } = new();
        public OrganizationReport? Organization { get; set; }
    }

    private const string FileName = ".bluebox-resume.json";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly string[] stages = organize ? ["extract", "text", "convert", "compose", "organize"] :
        ["extract", "text", "convert", "compose"];
    private readonly string checkpoint = SafeFiles.CheckProjectPath(root, Path.Combine(root, FileName));
    private Ledger ledger = new();
    internal Dictionary<string, string> Published { get; } = new(Names);
    internal SourceLease VerifiedSources { get; } = new();
    private readonly List<string> executed = [];
    private int reused;
    private string action = "extracted";
    internal bool ReturnExisting { get; private set; }
    internal TextParsingReport Text { get => ledger.Text; set => ledger.Text = value; }
    internal CompositionReport Composition { get => ledger.Composition; set => ledger.Composition = value; }
    internal OrganizationReport? Organization { get => ledger.Organization; set => ledger.Organization = value; }
    internal HashSet<string>? SelectedPackages { get; private set; }
    internal bool ShouldRun(string stage) => !ledger.Stages.ContainsKey(stage);

    // A read-only UI hint, never permission to skip or write a project.
    // Recheck all inputs, assets and stage evidence in Prepare under the lock.
    internal static bool HasPendingStage(string projectRoot, string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId) || !Path.IsPathFullyQualified(projectRoot)) return false;
        try
        {
            string path = SafeFiles.CheckProjectPath(projectRoot, Path.Combine(projectRoot, FileName));
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var json = JsonDocument.Parse(input);
            var data = json.RootElement;
            if (data.GetProperty("schema").GetInt32() != 1 || data.GetProperty("projectId").GetString() != projectId ||
                data.GetProperty("rootBinding").GetString() != RootBinding(projectRoot) ||
                data.GetProperty("complete").GetBoolean()) return false;
            int expected = data.GetProperty("expectedStages").GetInt32();
            if (expected is not (4 or 5)) return false;
            var active = data.GetProperty("active").GetString();
            if (active != null)
                return active is "extract" or "text" or "convert" or "compose" || expected == 5 && active == "organize";
            var saved = data.GetProperty("stages");
            return saved.ValueKind == JsonValueKind.Object && saved.EnumerateObject().Count() < expected;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or
            ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return false;
        }
    }

    private static string RootBinding(string path) => Digest(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant());

    internal ProjectSession? Prepare(CancellationToken token)
    {
        string projectFile = SafeFiles.CheckProjectPath(root, Path.Combine(root, "bluebox.project.json"));
        bool existing = File.Exists(projectFile);
        if (!existing && mode == ExtractionMode.RetryFailed)
            throw new InvalidOperationException("此位置没有项目或失败记录，无法仅重试失败包。");
        if (existing)
        {
            ProjectMutationGate.VerifyNoPendingTransaction(root);
            AgentPaths.CheckProjectTree(root, token);
        }

        var signature = Inputs(token);
        if (!existing || mode == ExtractionMode.Default)
        {
            if (existing)
            {
                // A legacy project keeps its original physical paths. Fail before
                // touching diagnostics or indexes if the user moved a raw file.
                var prior = ProjectRepository.Open(root, token);
                VerifyAssets(prior, token, rawOnly: true);
                reused = prior.Assets.Count;
            }
            ledger = signature;
            return null;
        }

        var project = ProjectRepository.Open(root, token);
        ProjectMutationGate.VerifyCurrent(project);
        if (project.Document.Imported || CoExtractionProject.HasInstalledCoExtraction(project.Document))
            throw new InvalidDataException("导入或含共解补丁的项目不能原生续提，请使用新目录。");
        if (!File.Exists(checkpoint))
        {
            VerifyAssets(project, token);
            throw new InvalidDataException("旧项目缺少阶段和来源核验清单，未覆盖原件。请在新目录提取。");
        }
        ledger = DataJson.Load<Ledger>(checkpoint);
        if (ledger.Schema != 1 || ledger.RootBinding != signature.RootBinding || ledger.ExpectedStages != stages.Length ||
            ledger.Sources == null || ledger.Outputs == null || ledger.Stages == null ||
            ledger.Retryable == null || ledger.Text?.Errors == null || ledger.Composition == null ||
            ledger.Stages.Keys.Any(k => k != "previous-extract" && !stages.Contains(k)) ||
            ledger.Active != null && !stages.Contains(ledger.Active) ||
            ledger.Complete && (!ledger.Outputs.ContainsKey("bluebox.project.json") || !ledger.Outputs.ContainsKey("assets.jsonl") ||
                ledger.Active != null || ledger.Retryable.Length > 0 || ledger.Stages.Count != stages.Length) ||
            ledger.ProjectId != project.Document.ProjectId ||
            !Names.Equals(Path.GetFullPath(project.Document.SourceRoot), Path.GetFullPath(game.Root)))
            throw new InvalidDataException("项目标识或输入目录不一致，请选择原始来源。");
        foreach (var pair in ledger.Sources)
        {
            if (!signature.Sources.TryGetValue(pair.Key, out string? current))
                throw new InvalidDataException("来源缺失或入口已变化：" + pair.Key);
            if (pair.Value != current) throw new InvalidDataException("来源内容已变化，请新建项目：" + pair.Key);
        }
        if (signature.Sources.Keys.FirstOrDefault(k => !ledger.Sources.ContainsKey(k)) is { } added)
            throw new InvalidDataException("发现新增来源，请新建项目：" + added);
        if (signature.Entrance != ledger.Entrance) throw new InvalidDataException("提取入口已改变，请核对入口和选中的镜像。");
        if (signature.Reader != ledger.Reader) throw new InvalidDataException("读取器或读取器配置已改变，请新建项目复核。");
        if (signature.Rules != ledger.Rules) throw new InvalidDataException("整理规则已改变，请在新目录提取或单独整理。");
        if (scanLimited) throw new InvalidDataException("本次扫描不完整，无法安全核对原项目。");
        if (signature.Options != ledger.Options) throw new InvalidDataException("提取选项已改变，请核对自动合成、语义匹配和整理选项。");

        VerifyFiles(project, token);
        reused = project.Assets.Count;
        if (ledger.Complete && !stages.Any(ShouldRun) && ledger.Active == null && IsComplete(project))
            return Stop("skipped");
        if (mode != ExtractionMode.RetryFailed)
        {
            // A stage can return a report with failed work without throwing.
            // Resume that stage and its dependants, never a confirmed success.
            string? firstFailed = TextIncomplete(project) ? "text" : project.Document.PgdFailed > 0 ? "convert" :
                Composition.Failed > 0 ? "compose" : Organization?.VideoFailed > 0 ? "organize" : null;
            if (firstFailed != null)
                foreach (string stage in stages.SkipWhile(stage => stage != firstFailed)) ledger.Stages.Remove(stage);
        }
        if (mode == ExtractionMode.SkipExisting) return Stop("needs-resume");

        // A cancellation may have left a valid prefix of one or more packages.
        // Restrict re-reading to packages whose full set was not committed.
        if (ShouldRun("extract") && CanIsolatePackages && ledger.Retryable.Length == 0)
            ledger.Retryable = Unfinished(project);
        if (ledger.Retryable.Length > 0)
        {
            var names = PackageNames();
            if (!CanIsolatePackages || ledger.Retryable.Any(p => !names.Contains(p)))
                throw new InvalidDataException("待重试包不属于当前入口，已停止本次写入。");
            SelectedPackages = new(ledger.Retryable, Names);
            if (ledger.Stages.Remove("extract", out var previous)) ledger.Stages["previous-extract"] = previous;
        }
        else if (mode == ExtractionMode.RetryFailed || !stages.Any(ShouldRun))
            return Stop("no-retryable");
        action = mode == ExtractionMode.RetryFailed ? "retried" : "resumed";
        return project;

        ProjectSession Stop(string reason)
        {
            ReturnExisting = true;
            action = reason;
            return project;
        }
    }

    private bool CanIsolatePackages => game.AdditionalEntrances.Count == 0 && game.OpticalDiscs.Count == 0 &&
        game.SelectedDiscImage == null && game.LocalEngineId == null && !game.CanTrial &&
        game.LooseVideos.Count == 0 && game.LooseScenarios.Count == 0 && game.MetaLooseSources.Count == 0 &&
        game.LocalArchiveSources.Count == 0 && game.LocalEngineMatches.Count == 0 &&
        game.EngineId is "catalog-archives" or "kirikiri" or "livemaker" or "fvp" or "nscripter" or "rgss" or
            "bgi" or "renpy" or "yuris" or "valkyria" or "advdx" or "reallive-voice" or "systemnnn" or UnityGame.Id;

    private HashSet<string> PackageNames() => game.Packages.Concat(game.IndependentSources.Keys)
        .Select(p => Path.GetRelativePath(game.Root, p)).ToHashSet(Names);

    private string[] Unfinished(ProjectSession project)
    {
        var names = PackageNames();
        var counts = project.Assets.Where(a => a.ParentResource == null).ToLookup(a => a.Package, Names);
        return game.PackageCoverage.Where(p => names.Contains(p.Source) && p.DirectoryReadable && !p.Temporary &&
            p.DirectoryEntries > counts[p.Source].LongCount() && !p.DirectoryIsPartial)
            .Select(p => p.Source).Distinct(Names).ToArray();
    }

    private string[] Failed(ProjectSession project)
    {
        if (!CanIsolatePackages) return [];
        var names = PackageNames();
        var readable = game.PackageCoverage.Where(row => row.DirectoryReadable && !row.DirectoryIsPartial)
            .Select(row => row.Source).ToHashSet(Names);
        // PackageCoverage marks runtime I/O failures partial even if the same
        // package directory was read in full during the initial inventory.
        return project.Document.PackageCoverage.Where(p => names.Contains(p.Source) && p.Attempted &&
            readable.Contains(p.Source) && !p.Temporary && p.Incomplete &&
            p.Xp3Protection?.Status != "profile-unverified" &&
            p.Diagnostics?.Any(d => d.Reason is "archive-read-failed" or "member-unavailable" or "reader-rejected") == true &&
            !p.Diagnostics.Any(d => d.Reason is "unsupported-version" or "profile-unverified" or
                "payload-validation-failed" or "index-validation-failed"))
            .Select(p => p.Source).Distinct(Names).ToArray();
    }

    private Ledger Inputs(CancellationToken token)
    {
        var entries = new[] { game }.Concat(game.AdditionalEntrances).ToArray();
        var inputs = new Ledger
        {
            RootBinding = RootBinding(root), ExpectedStages = stages.Length,
            Entrance = Digest(entries.Select(e => new { e.EngineId, e.Engine, e.EntryKind, e.SelectedDiscImage,
                e.ResolutionTier, e.LocalEngineId, e.LocalEngineMatches, e.CanExtract, e.LocalEngineFallbackAllowed,
                looseScripts = e.LooseScenarios.OrderBy(p => p, Names), looseVideos = e.LooseVideos.OrderBy(p => p, Names),
                auxiliary = e.AuxiliarySources.OrderBy(p => p.Key, Names), origins = e.PackageOrigins.OrderBy(p => p.Key, Names),
                packages = e.Packages.OrderBy(p => p, Names), independent = e.IndependentSources.Keys.OrderBy(p => p, Names),
                coverage = e.PackageCoverage.Where(p => !p.Temporary).OrderBy(p => p.Source, Names)
                    .Select(p => new { p.Source, p.Format, p.DirectoryReadable, p.DirectoryEntries, p.SourceRole, p.DirectoryIsPartial }) })),
            Reader = Digest(new { readerFingerprint, ExtractionSource.CurrentRuntime.CoreModuleId,
                ExtractionSource.CurrentRuntime.CoreVersion, ExtractionSource.CurrentRuntime.CoreSha256,
                ExtractionSource.CurrentRuntime.BlindTest, round = BlindRoundPaths.Current?.RoundId,
                profiles = entries.Any(e => e.EngineId == "kirikiri") ? Xp3Profiles(token) : null,
                readers = entries.Select(e => new { e.EngineId, packages = e.PackageReaders.OrderBy(p => p.Key, Names),
                    independent = e.IndependentSources.OrderBy(p => p.Key, Names) }) }),
            Rules = Digest(new { rules?.CategoryFolders, rules?.ClassificationRules, rules?.TextViews, rules?.Warnings,
                sources = rules?.Sources.Select(r => new { r.Source, hash = Hash(r.Path, token) }) }),
            Options = Digest(new { projectRoot = root.ToUpperInvariant(), sourceRoot = Path.GetFullPath(game.Root).ToUpperInvariant(),
                compose, organize, semantic, scanLimited })
        };
        foreach (var entry in entries)
        {
            IEnumerable<string> paths = entry.Packages.Concat(entry.IndependentSources.Keys)
                .Concat(entry.LooseVideos).Concat(entry.LooseScenarios).Concat(entry.MetaLooseSources)
                .Concat(entry.DiscCompanions.Values.SelectMany(p => p));
            if (entry.SelectedDiscImage != null) paths = paths.Append(entry.SelectedDiscImage);
            foreach (var source in paths.Distinct(Names))
            {
                token.ThrowIfCancellationRequested();
                var path = Path.GetFullPath(source, game.Root);
                if (!SafeFiles.Within(path, game.Root)) throw new InvalidDataException("来源越出游戏目录。");
                SafeFiles.CheckProjectPath(game.Root, path);
                if (!File.Exists(path) && entry.OpticalDiscs.Count != 0) continue;
                var key = Path.GetRelativePath(game.Root, path);
                if (!File.Exists(path)) throw new FileNotFoundException("来源缺失：" + key);
                if (!inputs.Sources.ContainsKey(key)) inputs.Sources[key] = VerifiedSources.Read(path, token);
            }
        }
        return inputs;
    }

    private static string[] Xp3Profiles(CancellationToken token)
    {
        string folder = BlindRoundPaths.DefaultState;
        return new[] { "Xp3Cx.user.json", "Formats.dat" }.Select(name =>
        {
            string path = Path.Combine(folder, "Data", "profiles", name);
            if (!File.Exists(path)) return "";
            SafeFiles.CheckProjectPath(folder, path);
            return new FileInfo(path).Length > Xp3CxCatalog.MaxFormatsBytes ? "oversize" : Hash(path, token);
        }).ToArray();
    }

    internal void Begin(string stage, ProjectSession? project)
    {
        executed.Add(stage);
        ledger.Active = stage;
        ledger.Complete = false;
        if (project != null) Attach(project);
    }

    internal void Attach(ProjectSession project)
    {
        ledger.ProjectId = project.Document.ProjectId;
        DataJson.Save(checkpoint, ledger);
    }

    internal void Commit(string stage, ProjectSession project, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ProjectMutationGate.VerifyCurrent(project);
        string result = Digest(new
        {
            stage, project.Document.AssetCount, dialogue = stage == "extract" ? null : project.Document.DialogueHash,
            assets = project.Assets.Select(a => new { a.Id, a.Sha256,
                preview = stage == "extract" ? null : a.PreviewSha256, a.Error })
        });
        if (stage == "extract")
        {
            ledger.Retryable = Failed(project);
            // Unchanged bytes leave already committed downstream stages valid.
            if (ledger.Stages.GetValueOrDefault("previous-extract") != result)
                foreach (string dependent in stages.Skip(1)) ledger.Stages.Remove(dependent);
            ledger.Stages.Remove("previous-extract");
        }
        ledger.Stages[stage] = result;
        ledger.Active = null;
        ledger.ProjectId = project.Document.ProjectId;
        void Capture(string relative)
        {
            string path = SafeFiles.CheckProjectPath(root, Path.Combine(root, relative));
            if (File.Exists(path)) ledger.Outputs[relative] = Hash(path, token);
        }
        Capture("bluebox.project.json");
        if (stage is "extract" or "text" or "convert" or "organize") Capture("assets.jsonl");
        if (stage is "extract" or "convert" or "organize") Capture("分类索引.json");
        if (stage == "extract")
        {
            Capture(ArchiveMemberPaths.MapName);
            Capture(Path.Combine("诊断", "封包覆盖报告.json"));
        }
        if (stage is "text" or "organize") Capture(Path.Combine("文本", "台词与原语音.jsonl"));
        if (!stages.Any(ShouldRun))
        {
            ledger.Complete = IsComplete(project);
            foreach (var asset in project.Assets)
                if (asset.PreviewPath.Length > 0 && asset.PreviewSha256.Length != 64 && !Names.Equals(asset.RawPath, asset.PreviewPath))
                {
                    string path = SafeFiles.CheckProjectPath(root, asset.PreviewPath);
                    if (File.Exists(path)) ledger.Outputs[Path.GetRelativePath(root, path)] = Hash(path, token);
                    else ledger.Complete = false;
                }
            if (stage == "organize")
            {
                foreach (var key in ledger.Outputs.Keys.Where(k => k.StartsWith(ProjectOrganizer.Folder + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase)).ToArray()) ledger.Outputs.Remove(key);
                foreach (var entry in Published) ledger.Outputs[entry.Key] = entry.Value;
                Capture(Path.Combine(ProjectOrganizer.Folder, ".bluebox-organizer"));
                Capture(Path.Combine(ProjectOrganizer.Folder, ".generated.json"));
            }
        }
        DataJson.Save(checkpoint, ledger);
    }

    private bool TextIncomplete(ProjectSession project) =>
        Text.FailedScripts > 0 || Text.Errors.Count > 0 || project.Document.MissingDependencies > 0;

    private bool IsComplete(ProjectSession project)
    {
        var coverage = CoverageSummary.From(project.Document);
        return !scanLimited && (ledger.Sources.Count > 0 || project.Document.SourceFingerprints.Count > 0) &&
            CoverageSummary.HasOutput(project) && project.Assets.Count == project.Document.AssetCount &&
            project.Lines.Count == project.Document.DialogueCount && coverage.PrimaryGaps == 0 && coverage.Unknown == 0 &&
            project.Document.PackageCoverage.All(p => p.Temporary || !p.Incomplete && p.Xp3Protection?.Status != "profile-unverified") &&
            ledger.Outputs.TryGetValue("分类索引.json", out var index) && index == project.Document.CategoryIndexHash &&
            !TextIncomplete(project) && project.Document.PgdFailed == 0 && Composition.Failed == 0 &&
            Organization?.VideoFailed is null or 0 && Organization?.Issues.Count is null or 0;
    }

    private void VerifyFiles(ProjectSession project, CancellationToken token)
    {
        foreach (var pair in ledger.Outputs)
        {
            if (ledger.Active != null && pair.Key is "bluebox.project.json" or "assets.jsonl") continue;
            var file = SafeFiles.CheckProjectPath(root, SafeFiles.Child(root, pair.Key));
            if (ledger.Active == "extract" && pair.Key == ArchiveMemberPaths.MapName && File.Exists(file) &&
                ArchiveMemberPaths.Matches(project, file, token)) continue;
            if (pair.Key == "分类索引.json" && ledger.Active is "extract" or "convert" or "organize" &&
                project.Document.CategoryIndexHash.Length == 64)
                Verify(file, project.Document.CategoryIndexHash, token);
            else Verify(file, pair.Value, token);
        }
        foreach (var pair in project.Document.SourceFingerprints)
        {
            string source = SafeFiles.CheckProjectPath(game.Root, pair.Key);
            string relative = Path.GetRelativePath(game.Root, source);
            if (!File.Exists(source)) throw new FileNotFoundException("来源缺失：" + relative);
            string sha = ledger.Sources.GetValueOrDefault(relative) ?? Hash(source, token);
            if (sha != pair.Value) throw new InvalidDataException("来源内容已变化：" + relative);
        }
        VerifyAssets(project, token);
    }

    private void VerifyAssets(ProjectSession project, CancellationToken token, bool rawOnly = false)
    {
        var seen = new HashSet<string>(Names);
        foreach (var asset in project.Assets)
        {
            token.ThrowIfCancellationRequested();
            if (!seen.Add(asset.Id)) throw new InvalidDataException("索引有重复资源标识：" + asset.Id);
            string file = SafeFiles.CheckProjectPath(root, asset.RawPath);
            if (!File.Exists(file))
            {
                var issue = ProjectRepository.PreviewResourceRepairs(root, token).FirstOrDefault(i => i.AssetId == asset.Id);
                throw new InvalidDataException($"产物缺失或路径已调整（{issue?.Status}），请先预览修复：" + Path.GetRelativePath(root, file));
            }
            Verify(file, asset.Sha256, token);
            if (rawOnly) continue;
            if (asset.PreviewPath.Length > 0 && !Names.Equals(asset.PreviewPath, file))
            {
                string preview = SafeFiles.CheckProjectPath(root, asset.PreviewPath);
                if (asset.PreviewSha256.Length == 64) Verify(preview, asset.PreviewSha256, token);
                else if (!File.Exists(preview) || ledger.Complete && !ledger.Outputs.ContainsKey(Path.GetRelativePath(root, preview)))
                    throw new InvalidDataException("预览缺失或缺少校验信息：" + asset.Id);
            }
            if (asset.VideoMp4.Length > 0)
                Verify(SafeFiles.CheckProjectPath(root, SafeFiles.Child(root, asset.VideoMp4)), asset.VideoSha256, token);
            foreach (var frame in asset.HgFrames ?? [])
                Verify(SafeFiles.CheckProjectPath(root, SafeFiles.Child(root, frame.Path)), frame.Sha256, token);
        }
        if (!rawOnly)
            foreach (var output in project.Document.CompositionOutputs)
                Verify(SafeFiles.CheckProjectPath(root, output.Path), output.Sha256, token);
    }

    private void Verify(string path, string expected, CancellationToken token)
    {
        if (!File.Exists(path)) throw new InvalidDataException("项目产物缺失：" + Path.GetRelativePath(root, path));
        if (expected.Length != 64 || !Names.Equals(Hash(path, token), expected))
            throw new InvalidDataException("项目产物已修改，已停止覆盖：" + Path.GetRelativePath(root, path));
    }

    private static string Hash(string path, CancellationToken token)
    {
        using var stream = File.OpenRead(path);
        return SafeFiles.HashStream(stream, token);
    }
    private static string Digest<T>(T value)
    {
        using var hash = SHA256.Create();
        using var writer = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        JsonSerializer.Serialize(writer, value, DataJson.LineOptions);
        writer.FlushFinalBlock();
        return Convert.ToHexString(hash.Hash!);
    }

    // Reuse a hash only while this run still holds the exact source open
    // against replacement and modification. Never reuse an old timestamp.
    internal sealed class SourceLease : IDisposable
    {
        private readonly Dictionary<string, (FileStream Stream, string Hash)> leases = new(Names);

        internal string Read(string path, CancellationToken token)
        {
            if (!OperatingSystem.IsWindows() || leases.Count >= 32 || new FileInfo(path).Length < 8 * 1024 * 1024)
                return Hash(path, token);
            var stream = File.OpenRead(path);
            try
            {
                string sha = SafeFiles.HashStream(stream, token);
                leases.Add(path, (stream, sha));
                return sha;
            }
            catch { stream.Dispose(); throw; }
        }

        internal string? Get(string path) => leases.TryGetValue(path, out var entry) ? entry.Hash : null;

        public void Dispose()
        {
            foreach (var entry in leases.Values) entry.Stream.Dispose();
            leases.Clear();
        }
    }

    internal ProjectExtractionResult Result(ProjectSession project) => new(project, Text, Composition, Organization)
    {
        Execution = new(action, reused, SelectedPackages?.Count ?? 0, stages.Where(s => !ShouldRun(s)).ToArray(),
            ledger.Retryable, stages.Where(ShouldRun).ToArray())
        {
            ExecutedStages = executed.ToArray(),
            RetriedSources = SelectedPackages?.OrderBy(s => s, Names).ToArray() ?? []
        }
    };
}
