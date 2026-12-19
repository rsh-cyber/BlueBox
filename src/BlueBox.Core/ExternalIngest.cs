using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

internal static partial class ExternalIngest
{
    internal const string ManifestName = "ingest-manifest.json";
    private const int MaxEntries = CoIntakeLimits.MaxAssets;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions InputJson = new(DataJson.Options)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 24
    };

    private sealed record Manifest(int SchemaVersion, string? Title, string? Engine, string? SourceRoot,
        CoExtractionProvenance? Provenance, Dictionary<string, Hint>? AssetHints, JsonElement Dialogue, string[]? Ignore, string? NativeBaselineProject, ScriptWitness[]? ScriptWitnesses, ScriptMap[]? ScriptMaps = null);
    private sealed record Hint(string? Category, string? Group, string? Evidence, string? Package, string? SourcePackage, string? SourceKind,
        long? SourceOffset, long? SourceLength, bool? ByteExact = null, ExternalImageEvidence? ImageEvidence = null, string? TextRole = null);

    internal sealed record Plan(string StagedRoot, string Target, string? SourceRoot, string? ManifestPath, string? RulesPath,
        string Title, string Engine, CoExtractionProvenance? Provenance, IReadOnlyList<ExternalAssetInput> Files, NativeCoverageEvidence? NativeBaseline,
        IReadOnlyList<ExternalDialogueInput> Dialogue, ScriptWitness[]? ScriptWitnesses, ScriptMap[]? ScriptMaps, OrganizeRules Rules, bool SaveRules, bool Decode, List<string> Warnings, DialogueReview Review);

    internal sealed record Result(ProjectSession Project, OrganizationReport Organization, IReadOnlyList<string> Warnings,
        int Imported, int Rejected, IReadOnlyList<IntakeIssue> Issues);

    internal static Plan Prepare(string stagedPath, string output, string portableRoot, string? manifestPath, string? title,
        string? engine, string? sourceRoot, string? rulesPath, bool saveRules, bool decode, CancellationToken token)
    {
        string staged = AgentPaths.Input(stagedPath, directory: true);
        string target = Path.TrimEndingDirectorySeparator(AgentPaths.Output(output, directory: true));
        AgentPaths.KeepDisjoint(staged, target);
        CheckEmpty(target);
        string? lateManifest = SafeFiles.Child(staged, ManifestName);
        if (manifestPath != null) manifestPath = AgentPaths.Input(manifestPath, directory: false);
        else manifestPath = File.Exists(lateManifest) ? AgentPaths.Input(lateManifest, directory: false) : null;
        if (manifestPath != null) AgentPaths.KeepDisjoint(target, manifestPath);
        if (rulesPath != null)
        {
            rulesPath = AgentPaths.Input(rulesPath, directory: false);
            AgentPaths.KeepDisjoint(target, rulesPath);
        }
        if (saveRules && rulesPath == null) throw new ArgumentException("--save-rules 需要显式 --rules 文件。");

        string manifestHash = "";
        var manifest = manifestPath == null ? null : ReadJson<Manifest>(manifestPath, 16 * 1024 * 1024, out manifestHash);
        if (manifest != null && manifest.SchemaVersion != 1) throw new InvalidDataException("入库清单 schemaVersion 必须为 1。");
        sourceRoot = string.IsNullOrWhiteSpace(sourceRoot) ? null : AgentPaths.Input(sourceRoot, directory: true);
        if (sourceRoot == null && manifest?.SourceRoot is { } recorded && !string.IsNullOrWhiteSpace(recorded))
        {
            if (Path.IsPathFullyQualified(recorded)) sourceRoot = AgentPaths.Input(recorded, directory: true);
            else sourceRoot = AgentPaths.Input(AgentPaths.SourceMember(staged, recorded, allowAbsolute: false), directory: true);
        }
        if (BlindRoundPaths.Current is { } round)
        {
            round.CheckInput(sourceRoot);
            if (manifest?.NativeBaselineProject is { } suppliedBaseline)
                round.CheckOutput(suppliedBaseline, round.Work, round.Projects);
        }
        if (sourceRoot != null)
        {
            if (Names.Equals(staged, sourceRoot) || SafeFiles.Within(staged, sourceRoot) || SafeFiles.Within(sourceRoot, staged))
                throw new ArgumentException("提取暂存目录与原始游戏目录 --source-root 不能相同或互相包含：请先在独立暂存目录导出或解密可核验产物，再执行 ingest 并绑定原游戏目录。");
            AgentPaths.KeepDisjoint(target, sourceRoot);
        }

        var scan = ReadStaging(staged, manifestPath, rulesPath, manifest, manifestHash, token);
        var warnings = scan.Warnings;
        string projectTitle = title ?? manifest?.Title ?? Path.GetFileName(staged);
        string projectEngine = engine ?? manifest?.Engine ?? "AI 共解";
        CheckText(projectTitle, 512, "title");
        CheckText(projectEngine, 256, "engine");
        CheckProvenance(manifest?.Provenance);
        if (string.IsNullOrWhiteSpace(projectTitle) || string.IsNullOrWhiteSpace(projectEngine))
            throw new ArgumentException("作品名称和引擎名称不能为空。");

        var rules = OrganizeRules.Load(portableRoot, target, rulesPath);
        warnings.AddRange(rules.Warnings);
        return new(staged, target, sourceRoot, manifestPath, rulesPath, projectTitle, projectEngine, manifest?.Provenance?.AsExternal(),
            scan.Files, ProjectSourceCoverage.ReadBaseline(manifest?.NativeBaselineProject, sourceRoot, target, staged, token), scan.Dialogue, manifest?.ScriptWitnesses, manifest?.ScriptMaps, rules, saveRules, decode, warnings, scan.Review);
    }

    private sealed record Staging(ExternalAssetInput[] Files, List<ExternalDialogueInput> Dialogue,
        string[] Excluded, List<string> Warnings, DialogueReview Review, ScriptMappingReview? BinaryMappings);

    private static Staging ReadStaging(string staged, string? manifestPath, string? rulesPath, Manifest? manifest, string manifestHash, CancellationToken token)
    {
        var ignored = new HashSet<string>(Names);
        var hints = new Dictionary<string, Hint>(Names);
        var warnings = new List<string>();
        ignored.Add(SafeFiles.Child(staged, ManifestName));
        if (manifestPath != null) ignored.Add(manifestPath);
        if (rulesPath != null) ignored.Add(rulesPath);
        foreach (string relative in manifest?.Ignore ?? [])
            ignored.Add(AgentPaths.SourceMember(staged, relative, allowAbsolute: false));
        if (manifest?.AssetHints is {} rows)
        {
            foreach (var item in rows)
            {
                string file = ExternalIntake.LogicalInput(staged, item.Key);
                if (item.Value == null || !hints.TryAdd(file, item.Value))
                    throw new InvalidDataException("入库清单包含空资产提示或路径重复：" + item.Key);
                CheckText(item.Value.Evidence, 4096, "assetHints.evidence");
            }
        }

        ScriptWitnessAudit.Validate(manifest?.ScriptWitnesses);
        var dialogue = new List<ExternalDialogueInput>();
        var positions = new List<int>();
        string dialogueHash = "";
        if (manifest is { Dialogue.ValueKind: JsonValueKind.Array })
        {
            foreach (var value in manifest.Dialogue.EnumerateArray())
                AddDialogue(ParseDialogue(value, $"dialogue[{dialogue.Count}]"));
        }
        else if (manifest is { Dialogue.ValueKind: JsonValueKind.String })
        {
            string index = AgentPaths.Input(AgentPaths.SourceMember(staged, manifest.Dialogue.GetString()!, allowAbsolute: false), directory: false);
            ignored.Add(index);
            using var input = File.OpenRead(index);
            CoIntakeLimits.CheckDialogue(input.Length);
            dialogueHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input));
            input.Position = 0;
            using var reader = new StreamReader(input, Utf8, detectEncodingFromByteOrderMarks: true);
            int physicalLine = 0;
            while (reader.ReadLine() is { } line)
            {
                token.ThrowIfCancellationRequested();
                physicalLine++;
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (line.Length > 128 * 1024) throw new InvalidDataException("外部台词 JSONL 单行超出预算。");
                string location = $"{Path.GetFileName(index)}:{physicalLine}";
                try
                {
                    AddDialogue(JsonSerializer.Deserialize<ExternalDialogueInput>(line, InputJson)
                        ?? throw new InvalidDataException(location + "：外部台词索引存在空记录。"), physicalLine);
                }
                catch (JsonException error) { throw DialogueError(location, error); }
            }
        }
        else if (manifest is not null && manifest.Dialogue.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new InvalidDataException("dialogue 必须为记录数组或暂存目录内的 JSONL 路径。");

        var files = new List<ExternalAssetInput>();
        // Only the host's in-memory receipt map can supply virtual paths. The manifest
        // still addresses relative names and cannot point an external import elsewhere.
        var io = CoCommitIo.Current;
        IEnumerable<string> candidatesOnDisk = Enumerate(staged, token);
        if (io != null) candidatesOnDisk = candidatesOnDisk.Concat(io.VirtualFiles(staged));
        var inputs = candidatesOnDisk.Where(file => !IsIgnored(file)).ToDictionary(
            file => ExternalIntake.Relative(staged, file), file => file, Names);
        var excluded = new List<string>();
        foreach (var (relative, file) in inputs)
        {
            hints.Remove(file, out var hint);
            if (hint == null && Names.Equals(Path.GetFileName(file), "extract-manifest.json") &&
                IsExtractionReport(file, inputs, token))
            {
                excluded.Add(relative);
                warnings.Add(relative + "：有提取报告结构和匹配的文件指纹，已排除并保留暂存原件。请移到 evidence，若为游戏素材请在 assetHints 显式声明。");
                continue;
            }
            token.ThrowIfCancellationRequested();
            if (hint != null) CheckSourceHint(staged, relative, hint);
            if (ExternalMediaProbe.IsExecutable(io?.Resolve(staged, relative) ?? file, relative))
            {
                excluded.Add(relative);
                warnings.Add(relative + ExternalMediaProbe.ExecutableWarning);
                continue;
            }
            CoIntakeLimits.CheckAssets(files.Count + 1);
            files.Add(new(relative, hint?.Category, hint?.Group, hint?.Evidence, hint?.Package,
                hint?.SourcePackage, hint?.SourceKind, hint?.SourceOffset, hint?.SourceLength,
                hint?.ByteExact, hint?.ImageEvidence, hint?.TextRole));
        }
        warnings.AddRange(hints.Keys.Select(file => ExternalIntake.Relative(staged, file) + "：资产提示没有对应的可核验输入。"));
        var candidates = files.OrderBy(file => file.Path, Names).ToArray();
        var review = DialogueChecks.Review(staged, candidates, dialogue, positions, manifestHash, dialogueHash, token);
        ScriptMappingReview? mapping = null;
        if (manifest?.ScriptMaps is { } maps)
        {
            ValidateMapSources(candidates, dialogue, maps, manifest.ScriptWitnesses, ref review);
            mapping = ScriptMapAudit.CheckStage(maps, staged, token);
        }
        return new(candidates, dialogue, excluded.Order(Names).ToArray(), warnings, review, mapping);

        bool IsIgnored(string file)
        {
            for (string? path = file; path != null && !Names.Equals(path, staged); path = Path.GetDirectoryName(path))
                if (ignored.Contains(path)) return true;
            return false;
        }

        void AddDialogue(ExternalDialogueInput row, int inputLine = 0)
        {
            token.ThrowIfCancellationRequested();
            if (dialogue.Count >= MaxEntries) throw new InvalidDataException("外部台词超过 200000 条。");
            CheckText(row.SourceScript, 2048, "sourceScript");
            CheckText(row.Speaker, 512, "speaker");
            CheckText(row.Original, 32_768, "original");
            CheckText(row.RawOriginal, 32_768, "rawOriginal");
            CheckText(row.Translation, 32_768, "translation");
            CheckText(row.VoiceRelativePath, 2048, "voiceRelativePath");
            CheckText(row.Evidence, 4096, "evidence");
            dialogue.Add(row);
            positions.Add(inputLine);
        }
    }

    internal static Result Run(Plan plan, IProgress<WorkProgress>? progress, CancellationToken token, bool strict = false,
        Action<ProjectSession, CoExtractionProject.VoiceProofCache>? verifyIntake = null, IReadOnlySet<string>? rejectedAudio = null,
        Action<ProjectSession>? verifyExternal = null)
    {
        string target = plan.Target;
        CheckEmpty(target);
        string parent = Path.GetDirectoryName(target) ?? throw new ArgumentException("项目输出不能是卷根目录。");
        var io = CoCommitIo.Current;
        io?.Phase("ingest-copy");
        Directory.CreateDirectory(parent);
        string stage = SafeFiles.Child(parent, ".bluebox-ingest-" + Guid.NewGuid().ToString("N"));
        io?.Track(stage);
        Directory.CreateDirectory(stage);
        bool originalEmpty = Directory.Exists(target);
        bool published = false;
        try
        {
            var warnings = new List<string>(plan.Warnings);
            var document = new ProjectDocument
            {
                Title = plan.Title, Engine = plan.Engine, SourceRoot = plan.SourceRoot ?? plan.StagedRoot,
                Status = "外部共解项目", MetaRevision = MetaAssets.Revision,
                ExtractionSource = ExtractionSource.Ingest(),
                CoExtraction = new CoExtractionInfo { Origin = "ingest", IntakeVerification = "external-unverified",
                    StagedRoot = plan.StagedRoot, NativeBaseline = plan.NativeBaseline, Provenance = plan.Provenance?.AsExternal(),
                    ScriptWitnesses = plan.ScriptWitnesses }
            };
            var project = new ProjectSession { Root = stage, Document = document };
            foreach (string folder in new[] { "资源", "PNG", "诊断" })
                Directory.CreateDirectory(SafeFiles.Child(stage, folder));
            if (plan.SaveRules)
            {
                var rulesFile = AgentPaths.Input(plan.RulesPath!, directory: false);
                string copy = SafeFiles.Child(stage, "organize-rules.json");
                _ = SafeFiles.CopyRange(rulesFile, 0, new FileInfo(rulesFile).Length, copy, token);
                OrganizeRules.ValidateFile(copy, stage);
            }

            var aliases = io == null ? null : new ProjectAssetAliases(io);
            var admitted = ExternalIntake.AddAssets(project, plan.StagedRoot, plan.Files, patchId: null, plan.Decode, warnings, token,
                plan.SourceRoot, plan.Provenance?.Tool, rejectedAudio, aliases);
            io?.Phase("dialogue-bind", plan.Dialogue.Count);
            var sources = admitted.ToDictionary(asset => asset.Id, Names);
            var scripts = new Dictionary<string, string[]?>(Names);
            var verifiedVoices = new CoExtractionProject.VoiceProofCache();
            var knownLines = new HashSet<(string Script, int Line, string Original)>();
            foreach (var input in plan.Dialogue)
            {
                var line = CoExtractionProject.MakeDialogue(project, input, "ingest:" + (project.Lines.Count + 1),
                    sources, warnings, token, scripts, verifiedVoices);
                io?.Advance();
                if (line == null) continue;
                if (line.Kind == "choice" || knownLines.Add((line.SourceScript, line.SourceLine, line.Original))) project.Lines.Add(line);
                else warnings.Add($"外部台词重复，已跳过 {line.SourceScript}:{line.SourceLine}。");
            }
            int imported = project.Lines.Count;
            // Recovery may require exact byte coverage without granting any host provenance.
            verifyExternal?.Invoke(project);
            if (verifyIntake != null)
            {
                verifyIntake(project, verifiedVoices);
                document.CoExtraction.IntakeVerification = "host-verified";
                document.CoExtraction.Provenance = CoExtractionProvenance.VerifiedByHost();
            }
            int rejected = plan.Dialogue.Count - imported;
            io?.Phase("witness-verify", 3);
            ScriptMapAudit.Append(project, plan.ScriptMaps, token);
            io?.Advance();
            ScriptWitnessAudit.Refresh(project, warnings, token);
            io?.Advance();
            var acceptance = document.CoExtraction.ScriptAcceptance;
            if (strict && (rejected != 0 || IntakeDiagnostics.WitnessFailed(acceptance)))
                throw new DialogueDeclined(acceptance, rejected, imported);
            if (plan.Dialogue.Count != 0)
                document.CoExtraction.InitialIntake = new(plan.Dialogue.Count, imported, rejected,
                    rejected == 0 ? null : plan.Review.Issues.FirstOrDefault(p => p.Severity == "error")?.Code ?? "source-rejected");
            CoExtractionProject.RefreshExternalCoverage(project);
            DynamicPortraitModels.Discover(project, token);
            io?.Advance();
            if (verifyIntake != null)
            {
                io?.Phase("stand-recipes", 2);
                int count = KirikiriStandRecipes.Refresh(project, token);
                io?.Advance();
                project.Document.CoExtraction!.ImageReadiness = HostTlgPreviews.Measure(project, token, count);
                io?.Advance();
            }
            CoExtractionProject.Save(project, token, io: io);
            var organization = ProjectOrganizer.RunCore(project, progress, token, rules: plan.Rules,
                allowExternalMediaTools: false, aliases: aliases);
            io?.Phase("intake-report", 2);
            warnings.AddRange(organization.Issues);
            if (project.Assets.Count == 0) warnings.Add("没有可保留的外部资源。");
            var issues = IntakeDiagnostics.Summarize(plan.Review, admitted, acceptance, rejected);
            warnings = warnings.Distinct(StringComparer.Ordinal).ToList();
            document.Status = warnings.Count == 0 ? "外部共解入库与整理完成，整作覆盖待核" : "外部共解已整理，部分资源待核";
            DataJson.Save(SafeFiles.Child(stage, "诊断/外部共解入库.json"), new
            {
                schemaVersion = 1, stagedRoot = plan.StagedRoot, plan.ManifestPath, plan.SourceRoot,
                document.CoExtraction.ImageReadiness,
                document.CoExtraction.Provenance, document.CoExtraction.IntakeVerification, document.CoExtraction.HostEvidence,
                dialogueReview = plan.Review, imported, rejected, issueSummary = issues,
                quality = ProjectSourceCoverage.From(project).Quality,
                files = admitted.Select(asset => new { asset.Id, asset.Package, asset.Kind, asset.ExternalMediaFormat,
                    asset.ContentVerified, asset.State, asset.Error, asset.Sha256 }),
                warnings
            });
            io?.Advance();
            var guide = "蓝匣外部共解项目\n资源/ 保留来源字节。整理结果/ 按经校验的项目索引重建。\n待核项见 诊断/外部共解入库.json。\n";
            if (aliases != null)
                guide += "项目内的分类媒体、预览与原件可能共用同一文件。需要编辑时，请先复制到项目外。\n";
            _ = SafeFiles.WriteNew(SafeFiles.Child(stage, "开始这里.txt"), Encoding.UTF8.GetBytes(guide));
            io?.Advance();

            // Native index fields are absolute. Rebase only declared project-owned paths before publishing the directory.
            io?.Phase("path-relocate", project.Assets.Count + project.Lines.Count + 1);
            foreach (var asset in project.Assets)
            {
                token.ThrowIfCancellationRequested();
                ExternalIntake.Relocate(asset, stage, target);
                io?.Advance();
            }
            foreach (var line in project.Lines)
            {
                token.ThrowIfCancellationRequested();
                line.VoicePaths = line.VoicePaths.Select(path => SafeFiles.Child(target, ExternalIntake.Relative(stage, path))).ToList();
                io?.Advance();
            }
            if (!ResourceGroups.WriteIndex(project)) throw new IOException("暂存分类索引未能更新。");
            io?.Advance();
            CoExtractionProject.Save(project, token, refreshStages: false, io: io);

            io?.Phase("atomic-publish");
            string checkedTarget = AgentPaths.Output(target, directory: true);
            CheckEmpty(checkedTarget);
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(checkedTarget)) Directory.Delete(checkedTarget, recursive: false);
            Directory.Move(stage, checkedTarget);
            published = true;
            project.Root = checkedTarget;
            return new(project, organization, warnings, imported, rejected, issues);
        }
        catch
        {
            if (originalEmpty && !File.Exists(target) && !Directory.Exists(target))
                Directory.CreateDirectory(AgentPaths.Output(target, directory: true));
            throw;
        }
        finally
        {
            if (!published && Directory.Exists(stage))
            {
                try
                {
                    SafeFiles.CheckProjectPath(parent, stage);
                    AgentPaths.CheckProjectTree(stage, CancellationToken.None);
                    Directory.Delete(stage, recursive: true);
                }
                catch (Exception cleanup) when (io != null && ExternalIntake.IsInputFailure(cleanup))
                {
                    // CoCommitIo tracks this path as partial-cleanup. Keep the original
                    // exception and HRESULT rather than losing e.g. a disk-full diagnosis.
                }
            }
        }
    }

    private static T ReadJson<T>(string file, long maximum) => ReadJson<T>(file, maximum, out _);

    private static T ReadJson<T>(string file, long maximum, out string digest)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length > maximum) throw new InvalidDataException(CoIntakeLimits.IngestSize + "：入库主清单超过 16 MiB。");
        digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
        stream.Position = 0;
        using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: true);
        return JsonSerializer.Deserialize<T>(reader.ReadToEnd(), InputJson) ?? throw new InvalidDataException("外部清单为空。");
    }

    private static ExternalDialogueInput ParseDialogue(JsonElement item, string location)
    {
        try { return item.Deserialize<ExternalDialogueInput>(InputJson) ?? throw new InvalidDataException(location + "：外部台词清单存在空记录。"); }
        catch (JsonException error) { throw DialogueError(location, error); }
    }

    private static InvalidDataException DialogueError(string location, JsonException error) =>
        new($"{location} {error.Path}：{error.Message} 可用字段：sourceScript、sourceLine、speaker、original、rawOriginal、translation、kind、voiceRelativePath、evidence。", error);

    private static void CheckText(string? value, int maximum, string field)
    {
        if (value != null && (value.Length > maximum || value.Any(ch => char.IsControl(ch) && ch is not ('\n' or '\r' or '\t'))))
            throw new InvalidDataException(field + " 超出长度或包含非法控制字符。");
    }

    private static void CheckProvenance(CoExtractionProvenance? proof)
    {
        CheckText(proof?.Agent, 256, "provenance.agent");
        CheckText(proof?.Tool, 256, "provenance.tool");
        CheckText(proof?.Note, 4096, "provenance.note");
    }

    private static void CheckEmpty(string folder)
    {
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            throw new ArgumentException("入库输出必须为空目录或尚不存在。");
    }

    private static IEnumerable<string> Enumerate(string root, CancellationToken token)
    {
        var pending = new Stack<(string Directory, int Depth)>();
        pending.Push((root, 0));
        int count = 0;
        while (pending.TryPop(out var next))
        {
            token.ThrowIfCancellationRequested();
            foreach (var entry in new DirectoryInfo(next.Directory).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                // Directory nodes, ignored evidence and manifests do not consume the asset quota.
                if (++count > 2 * MaxEntries + 16) throw new InvalidDataException("staging-size：暂存目录遍历超过安全上限。");
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("暂存目录中存在重解析点：" + entry.FullName);
                string path = AgentPaths.SourceMember(root, ExternalIntake.Relative(root, entry.FullName), allowAbsolute: false);
                if ((entry.Attributes & FileAttributes.Directory) == 0) yield return path;
                else if (next.Depth < 32) pending.Push((path, next.Depth + 1));
                else throw new InvalidDataException("暂存目录超过 32 层。");
            }
        }
    }
}
