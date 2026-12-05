using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

internal static class ExternalIngest
{
    internal const string ManifestName = "ingest-manifest.json";
    private const int MaxEntries = 200_000;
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
        CoExtractionProvenance? Provenance, Dictionary<string, Hint>? AssetHints, JsonElement Dialogue, string[]? Ignore);
    private sealed record Hint(string? Category, string? Group, string? Evidence, string? Package);

    internal sealed record Plan(string StagedRoot, string Target, string? SourceRoot, string? ManifestPath, string? RulesPath,
        string Title, string Engine, CoExtractionProvenance? Provenance, IReadOnlyList<ExternalAssetInput> Files,
        IReadOnlyList<ExternalDialogueInput> Dialogue, OrganizeRules Rules, bool SaveRules, bool Decode, List<string> Warnings);

    internal sealed record Result(ProjectSession Project, OrganizationReport Organization, IReadOnlyList<string> Warnings);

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

        var manifest = manifestPath == null ? null : ReadJson<Manifest>(manifestPath, 16 * 1024 * 1024);
        if (manifest != null && manifest.SchemaVersion != 1) throw new InvalidDataException("入库清单 schemaVersion 必须为 1。");
        if (sourceRoot != null) sourceRoot = AgentPaths.Input(sourceRoot, directory: true);
        else if (manifest?.SourceRoot is {} recorded)
        {
            if (Path.IsPathFullyQualified(recorded)) sourceRoot = AgentPaths.Input(recorded, directory: true);
            else sourceRoot = AgentPaths.Input(AgentPaths.SourceMember(staged, recorded, allowAbsolute: false), directory: true);
        }
        if (sourceRoot != null) AgentPaths.KeepDisjoint(target, sourceRoot);

        var ignored = new HashSet<string>(Names);
        var hints = new Dictionary<string, Hint>(Names);
        var warnings = new List<string>();
        ignored.Add(lateManifest);
        if (manifestPath != null) ignored.Add(manifestPath);
        if (rulesPath != null) ignored.Add(rulesPath);
        foreach (string relative in manifest?.Ignore ?? [])
            ignored.Add(AgentPaths.SourceMember(staged, relative, allowAbsolute: false));
        if (manifest?.AssetHints is {} rows)
        {
            foreach (var item in rows)
            {
                string file = AgentPaths.SourceMember(staged, item.Key, allowAbsolute: false);
                if (item.Value == null || !hints.TryAdd(file, item.Value))
                    throw new InvalidDataException("入库清单包含空资产提示或路径重复：" + item.Key);
                CheckText(item.Value.Evidence, 4096, "assetHints.evidence");
            }
        }

        var dialogue = new List<ExternalDialogueInput>();
        if (manifest is { Dialogue.ValueKind: JsonValueKind.Array })
        {
            foreach (var value in manifest.Dialogue.EnumerateArray())
                AddDialogue(ParseDialogue(value));
        }
        else if (manifest is { Dialogue.ValueKind: JsonValueKind.String })
        {
            string index = AgentPaths.Input(AgentPaths.SourceMember(staged, manifest.Dialogue.GetString()!, allowAbsolute: false), directory: false);
            ignored.Add(index);
            using var input = File.OpenRead(index);
            if (input.Length > 64 * 1024 * 1024) throw new InvalidDataException("外部台词 JSONL 超出 64 MiB。");
            using var reader = new StreamReader(input, Utf8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } line)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (line.Length > 128 * 1024) throw new InvalidDataException("外部台词 JSONL 单行超出预算。");
                AddDialogue(JsonSerializer.Deserialize<ExternalDialogueInput>(line, InputJson)
                    ?? throw new InvalidDataException("外部台词索引存在空记录。"));
            }
        }
        else if (manifest is not null && manifest.Dialogue.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new InvalidDataException("dialogue 必须为记录数组或暂存目录内的 JSONL 路径。");

        string projectTitle = title ?? manifest?.Title ?? Path.GetFileName(staged);
        string projectEngine = engine ?? manifest?.Engine ?? "AI 共解";
        CheckText(projectTitle, 512, "title");
        CheckText(projectEngine, 256, "engine");
        CheckProvenance(manifest?.Provenance);
        if (string.IsNullOrWhiteSpace(projectTitle) || string.IsNullOrWhiteSpace(projectEngine))
            throw new ArgumentException("作品名称和引擎名称不能为空。");

        var files = new List<ExternalAssetInput>();
        foreach (string file in Enumerate(staged, token))
        {
            if (IsIgnored(file)) continue;
            hints.Remove(file, out var hint);
            files.Add(new(ExternalIntake.Relative(staged, file), hint?.Category, hint?.Group, hint?.Evidence, hint?.Package));
        }
        warnings.AddRange(hints.Keys.Select(file => ExternalIntake.Relative(staged, file) + "：资产提示没有对应的可核验输入。"));
        var rules = OrganizeRules.Load(portableRoot, target, rulesPath);
        warnings.AddRange(rules.Warnings);
        return new(staged, target, sourceRoot, manifestPath, rulesPath, projectTitle, projectEngine, manifest?.Provenance,
            files.OrderBy(file => file.Path, Names).ToArray(), dialogue, rules, saveRules, decode, warnings);

        bool IsIgnored(string file)
        {
            for (string? path = file; path != null && !Names.Equals(path, staged); path = Path.GetDirectoryName(path))
                if (ignored.Contains(path)) return true;
            return false;
        }

        void AddDialogue(ExternalDialogueInput row)
        {
            token.ThrowIfCancellationRequested();
            if (dialogue.Count >= MaxEntries) throw new InvalidDataException("外部台词超过 200000 条。");
            CheckText(row.SourceScript, 2048, "sourceScript");
            CheckText(row.Speaker, 512, "speaker");
            CheckText(row.Original, 32_768, "original");
            CheckText(row.Translation, 32_768, "translation");
            CheckText(row.VoiceRelativePath, 2048, "voiceRelativePath");
            CheckText(row.Evidence, 4096, "evidence");
            dialogue.Add(row);
        }
    }

    internal static Result Run(Plan plan, IProgress<WorkProgress>? progress, CancellationToken token)
    {
        string target = plan.Target;
        CheckEmpty(target);
        string parent = Path.GetDirectoryName(target) ?? throw new ArgumentException("项目输出不能是卷根目录。");
        Directory.CreateDirectory(parent);
        string stage = SafeFiles.Child(parent, ".bluebox-ingest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        bool originalEmpty = Directory.Exists(target);
        try
        {
            var warnings = new List<string>(plan.Warnings);
            var document = new ProjectDocument
            {
                Title = plan.Title, Engine = plan.Engine, SourceRoot = plan.SourceRoot ?? plan.StagedRoot,
                Status = "外部共解项目", MetaRevision = MetaAssets.Revision,
                CoExtraction = new CoExtractionInfo { Origin = "ingest", StagedRoot = plan.StagedRoot, Provenance = plan.Provenance }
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

            var admitted = ExternalIntake.AddAssets(project, plan.StagedRoot, plan.Files, patchId: null, plan.Decode, warnings, token);
            var sources = admitted.ToDictionary(asset => asset.Id, Names);
            var scripts = new Dictionary<string, string[]?>(Names);
            var knownLines = new HashSet<(string Script, int Line, string Original)>();
            foreach (var input in plan.Dialogue)
            {
                var line = CoExtractionProject.MakeDialogue(project, input, "ingest:" + (project.Lines.Count + 1),
                    sources, warnings, token, scripts);
                if (line == null) continue;
                if (knownLines.Add((line.SourceScript, line.SourceLine, line.Original))) project.Lines.Add(line);
                else warnings.Add($"外部台词重复，已跳过 {line.SourceScript}:{line.SourceLine}。");
            }
            document.TextStatus = $"{project.Lines.Count:N0} 条外部共解文案";
            document.TextSupport = project.Lines.Count > 0 ? "partial" : "unavailable";
            document.VoiceSupport = project.Lines.Any(line => line.VoicePaths.Count > 0) ? "partial" : "unavailable";
            DynamicPortraitModels.Discover(project, token);
            CoExtractionProject.Save(project, token);
            var organization = ProjectOrganizer.Run(project, progress, token, rules: plan.Rules, allowExternalMediaTools: false);
            warnings.AddRange(organization.Issues);
            if (project.Assets.Count == 0) warnings.Add("没有可保留的外部资源。");
            warnings = warnings.Distinct(StringComparer.Ordinal).ToList();
            document.Status = warnings.Count == 0 ? "外部共解提取与整理完成" : "外部共解已整理，部分资源待核";
            DataJson.Save(SafeFiles.Child(stage, "诊断/外部共解入库.json"), new
            {
                schemaVersion = 1, stagedRoot = plan.StagedRoot, plan.ManifestPath, plan.SourceRoot, plan.Provenance,
                files = admitted.Select(asset => new { asset.Id, asset.Kind, asset.ExternalMediaFormat, asset.State, asset.Error, asset.Sha256 }),
                warnings
            });
            var guide = "蓝匣外部共解项目\n资源/ 保留来源字节。整理结果/ 按经校验的项目索引重建。\n待核项见 诊断/外部共解入库.json。\n";
            _ = SafeFiles.WriteNew(SafeFiles.Child(stage, "开始这里.txt"), Encoding.UTF8.GetBytes(guide));

            // Native index fields are absolute. Rebase only declared project-owned paths before publishing the directory.
            foreach (var asset in project.Assets) ExternalIntake.Relocate(asset, stage, target);
            foreach (var line in project.Lines)
                line.VoicePaths = line.VoicePaths.Select(path => SafeFiles.Child(target, ExternalIntake.Relative(stage, path))).ToList();
            if (!ResourceGroups.WriteIndex(project)) throw new IOException("暂存分类索引未能更新。");
            CoExtractionProject.Save(project, token, refreshStages: false);

            string checkedTarget = AgentPaths.Output(target, directory: true);
            CheckEmpty(checkedTarget);
            if (Directory.Exists(checkedTarget)) Directory.Delete(checkedTarget, recursive: false);
            Directory.Move(stage, checkedTarget);
            project.Root = checkedTarget;
            return new(project, organization, warnings);
        }
        catch
        {
            if (originalEmpty && !File.Exists(target) && !Directory.Exists(target))
                Directory.CreateDirectory(AgentPaths.Output(target, directory: true));
            throw;
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                AgentPaths.CheckProjectTree(stage, CancellationToken.None);
                Directory.Delete(stage, recursive: true);
            }
        }
    }

    private static T ReadJson<T>(string file, long maximum)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length > maximum) throw new InvalidDataException("外部清单超出读取预算。");
        using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: true);
        return JsonSerializer.Deserialize<T>(reader.ReadToEnd(), InputJson) ?? throw new InvalidDataException("外部清单为空。");
    }

    private static ExternalDialogueInput ParseDialogue(JsonElement item) =>
        item.Deserialize<ExternalDialogueInput>(InputJson) ?? throw new InvalidDataException("外部台词清单存在空记录。");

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
                if (++count > MaxEntries) throw new InvalidDataException("暂存目录超过 200000 个条目。");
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
