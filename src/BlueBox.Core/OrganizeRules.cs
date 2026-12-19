using System.IO.Enumeration;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

public sealed class OrganizeRules
{
    public const string FileName = "organize-rules.json";
    public const int SchemaVersion = 1;
    public const int MaxFileBytes = 256 * 1024;
    internal const int MaxRules = 256;
    internal const int MaxListItems = 64;
    internal const int MaxPathChars = 512;
    private const int MaxSegmentChars = 128;
    private const int MaxEvidenceChars = 1024;
    private const int MaxLogicalPathChars = 4096;
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> Kinds = new(["image", "audio", "video", "script", "other"], Comparer);
    private static readonly HashSet<string> ProtectedCategories = new(
        [MetaAssets.Image, MetaAssets.Document, MetaAssets.Audio, DynamicPortraitModels.Category], Comparer);
    private static readonly HashSet<string> ReservedOrganizerNames = new(
        [".bluebox-organizer", ".generated.json", ".generated.pending.json", ".generated.assets.pending.jsonl", "资源清单.jsonl", "整理报告.json"], Comparer);
    private static readonly string[] TranslationViewFiles =
        (from folder in new[] { ProjectOrganizer.LocalizedFolder, ProjectOrganizer.ExternalPatchFolder }
         from name in TranslationViewNames()
         select folder + "/" + name).ToArray();
    private static readonly string[] ReservedViewFiles =
    [
        "文案/文案与配音.jsonl", "文案/按脚本顺序/全文.txt", "文案/按章节阅读.html", "文案/剧情场景导航.html",
        .. TranslationViewFiles
    ];
    private static readonly HashSet<string> GenericCategories = new(
        ["", "其他图像", "其他音频", "其他资源", "其他", "图像", "待解码资源", "图像用途待验证"], Comparer);
    private static readonly HashSet<string> ImageCategories = new(
        ["CG", "CG候选", "立绘", "立绘候选", "背景", "背景候选", "图像部件", "场景图像", "界面", "头像与表情",
         "蒙版", "蒙版候选", "图像", "其他图像", "演出图像", "前景层候选", "背景层候选", "CG 缩略图", "SD", "SD图像",
         "多用途图像", "分层图像", "立绘合成", "本机覆盖图像", "备份版图像", "图像用途待验证"], Comparer);
    private static readonly HashSet<string> AudioCategories = new(
        ["语音", "角色语音", "系统语音", "音乐", "音效", "其他音频"], Comparer);
    private static readonly Dictionary<string, string> EngineNames = EngineProfiles.RegisteredNames
        .ToDictionary(engine => engine.Key, engine => engine.Value, Comparer);

    private static string CanonicalEngine(string engine) => EngineNames.GetValueOrDefault(engine, engine);

    private sealed record Layer(string Source, string Path, Dictionary<string, string> CategoryFolders,
        ClassificationRule[] Rules, TextViewChoices TextViews);

    internal sealed record RuleSource(string Source, string Path);
    internal sealed record TextViewSettings(bool ByScript = true, bool StoryFullText = true, bool BySpeaker = true,
        bool TranslationViews = true);
    private sealed record TextViewChoices(bool? ByScript, bool? StoryFullText, bool? BySpeaker, bool? TranslationViews)
    {
        internal TextViewSettings Apply(TextViewSettings lower) => new(ByScript ?? lower.ByScript,
            StoryFullText ?? lower.StoryFullText, BySpeaker ?? lower.BySpeaker, TranslationViews ?? lower.TranslationViews);
    }

    internal sealed record ClassificationRule(string Id, bool Enabled, int Priority, string[] Engines, string[] Kinds,
        string[] Extensions, string[] PathPrefixes, string[] PathSegments, string[] FileNameGlobs,
        int? MinWidth, int? MaxWidth, int? MinHeight, int? MaxHeight, long? MinBytes, long? MaxBytes,
        string TargetCategory, string? TargetGroup, string? Evidence, bool OverrideBuiltin, string Source, string Path)
    {
        private readonly HashSet<string> engineFilter = new(Engines.Select(CanonicalEngine), Comparer);

        internal bool Matches(AssetRecord asset, string canonicalEngine, string path, string fileName, string[] directories)
        {
            long bytes = asset.DecodedSize > 0 ? asset.DecodedSize : asset.StoredSize;
            return (engineFilter.Count == 0 || engineFilter.Contains(canonicalEngine)) &&
                (Kinds.Length == 0 || Kinds.Contains(asset.Kind, Comparer)) &&
                (MinWidth == null && MaxWidth == null || asset.Width > 0 && InRange(asset.Width, MinWidth, MaxWidth)) &&
                (MinHeight == null && MaxHeight == null || asset.Height > 0 && InRange(asset.Height, MinHeight, MaxHeight)) &&
                InRange(bytes, MinBytes, MaxBytes) &&
                (Extensions.Length == 0 || Extensions.Any(extension => fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))) &&
                (PathPrefixes.Length == 0 || PathPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) &&
                (PathSegments.Length == 0 || directories.Any(directory => PathSegments.Contains(directory, Comparer))) &&
                (FileNameGlobs.Length == 0 || path.Length > 0 && FileNameGlobs.Any(pattern =>
                    FileSystemName.MatchesSimpleExpression(pattern, pattern.Contains('/') ? path : fileName, ignoreCase: true)));
        }

        private static bool InRange(long value, long? min, long? max) =>
            (!min.HasValue || value >= min.Value) && (!max.HasValue || value <= max.Value);
    }

    public IReadOnlyList<string> Warnings { get; }
    internal IReadOnlyList<RuleSource> Sources { get; }
    internal IReadOnlyDictionary<string, string> CategoryFolders { get; }
    internal IReadOnlyList<ClassificationRule> ClassificationRules { get; }
    internal TextViewSettings TextViews { get; }
    internal bool HasAssetRouting => CategoryFolders.Count > 0 || activeRules.Length > 0;
    internal bool HasClassificationRules => activeRules.Length > 0;
    private readonly ClassificationRule[] activeRules;

    private OrganizeRules(List<Layer> layers, IReadOnlyList<string> warnings)
    {
        var folders = new Dictionary<string, string>(Comparer);
        var views = new TextViewSettings();
        foreach (var layer in layers)
        {
            foreach (var folder in layer.CategoryFolders) folders[folder.Key] = folder.Value;
            views = layer.TextViews.Apply(views);
        }

        var ids = new HashSet<string>(Comparer);
        var highToLow = layers.AsEnumerable().Reverse().ToArray();
        ClassificationRules = highToLow.SelectMany(layer => layer.Rules.OrderBy(rule => rule.Priority))
            .Where(rule => ids.Add(rule.Id)).ToArray();
        activeRules = ClassificationRules.Where(rule => rule.Enabled).ToArray();
        Sources = highToLow.Select(layer => new RuleSource(layer.Source, layer.Path)).ToArray();
        Warnings = warnings;
        CategoryFolders = folders;
        TextViews = views;
    }

    public static OrganizeRules Load(string portableRoot, string? projectRoot = null, string? explicitPath = null,
        string? portableRulesPath = null) =>
        Load(portableRoot, projectRoot, explicitPath, portableRulesPath, expectedPortableRevision: null);

    internal static OrganizeRules Load(string portableRoot, string? projectRoot, string? explicitPath,
        string? portableRulesPath, string? expectedPortableRevision)
    {
        var layers = new List<Layer>();
        var warnings = new List<string>();

        void Add(string source, string path, bool optional, string? reviewedText = null)
        {
            try
            {
                if (reviewedText == null && optional && !EntryExists(path)) return;
                var layer = reviewedText == null ? Read(path, source) :
                    Parse(Encoding.UTF8.GetBytes(reviewedText), source, Path.GetFullPath(path));
                layers.Add(layer);
                try { new OrganizeRules(layers, []).ValidateDestinations(projectRoot); }
                catch { layers.RemoveAt(layers.Count - 1); throw; }
            }
            catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or JsonException or InvalidOperationException or UnauthorizedAccessException)
            {
                string message = $"整理规则 {source}（{path}）：{error.Message}";
                if (!optional) throw new ArgumentException(message, nameof(explicitPath), error);
                warnings.Add(message);
            }
        }

        string portable = portableRulesPath ?? Path.Combine(portableRoot, "Data", FileName);
        if (expectedPortableRevision == null) Add("portable", portable, optional: true);
        else if (OrganizeRuleFile.ReadReviewedText(portable, expectedPortableRevision) is { } reviewedText)
        {
            // Parse the same snapshot whose revision was confirmed. Do not reopen the rule file.
            Add("portable", portable, optional: true, reviewedText);
        }
        if (!string.IsNullOrWhiteSpace(projectRoot)) Add("project", Path.Combine(projectRoot, FileName), optional: true);
        if (explicitPath != null) Add("explicit", explicitPath, optional: false);
        return new OrganizeRules(layers, warnings.AsReadOnly());
    }

    internal static void ValidateFile(string path, string? projectRoot = null)
    {
        var layer = Read(path, "explicit");
        new OrganizeRules([layer], []).ValidateDestinations(projectRoot);
    }

    public static void ValidateJson(string json)
    {
        var encoding = new UTF8Encoding(false, true);
        if (encoding.GetByteCount(json) > MaxFileBytes) throw Error("文件", $"最多 {MaxFileBytes} 字节。");
        var layer = Parse(encoding.GetBytes(json), "portable", "");
        new OrganizeRules([layer], []).ValidateDestinations(null);
    }

    internal string? CategoryFolder(string category) => CategoryFolders.GetValueOrDefault(category) ??
        (Comparer.Equals(category, "其他资源") ? CategoryFolders.GetValueOrDefault("其他") : null);

    internal static bool IsProtectedCategory(string category) => ProtectedCategories.Contains(category);

    internal void Apply(AssetRecord asset, string engine, string builtInCategory)
    {
        if (activeRules.Length == 0) return;
        string path = LogicalPath(asset.OriginalName) ?? LogicalPath(asset.ArchiveMember) ?? LogicalPath(asset.Name) ?? "";
        string[] parts = path.Split('/');
        string fileName = parts[^1];
        string[] directories = parts[..^1];
        string canonicalEngine = CanonicalEngine(engine);
        bool generic = GenericCategories.Contains(builtInCategory) || builtInCategory.EndsWith("候选", StringComparison.Ordinal);

        foreach (var rule in activeRules)
        {
            if ((!rule.OverrideBuiltin && !generic) || !rule.Matches(asset, canonicalEngine, path, fileName, directories) ||
                !CanApplyCategory(asset, builtInCategory, rule.TargetCategory)) continue;
            if (rule.TargetGroup != null || !Comparer.Equals(asset.BrowseCategory, rule.TargetCategory))
                asset.BrowseGroup = rule.TargetGroup ?? "";
            asset.BrowseCategory = rule.TargetCategory;
            string marker = $"[规则:{rule.Id}]";
            asset.CategoryEvidence = string.IsNullOrEmpty(rule.Evidence) ? marker : $"{rule.Evidence} {marker}";
            break;
        }
    }

    private static bool CanApplyCategory(AssetRecord asset, string builtInCategory, string targetCategory)
    {
        bool pending = string.Equals(builtInCategory, "待解码资源", StringComparison.Ordinal);
        if (ImageCategories.Contains(targetCategory)) return asset.IsImage && (!pending || asset.CanPreview);
        if (AudioCategories.Contains(targetCategory)) return asset.IsAudio && !pending;
        return !Comparer.Equals(targetCategory, "视频") || (asset.Kind == "video" && !pending);
    }

    internal static bool TryExternalClassification(ExternalAssetClassification classification, out string? category, out string? group)
    {
        category = classification.Category;
        group = classification.Group;
        try
        {
            if (category != null) category = ValidateCategory(category, "category");
            if (group is { Length: > 0 }) group = ValidateRelative(group, "group");
            return IsValidEvidence(classification.Evidence);
        }
        catch (InvalidDataException) { return false; }
    }

    private void ValidateDestinations(string? projectRoot)
    {
        string? root = string.IsNullOrWhiteSpace(projectRoot) ? null : Path.Combine(projectRoot, ProjectOrganizer.Folder);

        void Check(string relative, string field)
        {
            if (ReservedViewFiles.Any(file => Comparer.Equals(relative, file) || relative.StartsWith(file + "/", StringComparison.OrdinalIgnoreCase)))
                throw Error(field, "占用了整理视图文件的路径。");
            if (root == null) return;
            try { _ = AgentPaths.Output(SafeFiles.Child(root, NativePath(relative)), directory: true); }
            catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException)
            {
                throw Error(field, error.Message);
            }
        }

        foreach (var (category, folder) in CategoryFolders) Check(folder, "categoryFolders." + category);
        foreach (var rule in activeRules)
        {
            string folder = CategoryFolder(rule.TargetCategory) ?? rule.TargetCategory;
            string relative = string.IsNullOrEmpty(rule.TargetGroup) ? folder : folder + "/" + rule.TargetGroup;
            Check(relative, $"classificationRules[{rule.Id}]");
        }
    }

    internal static string NativePath(string relative) => relative.Replace('/', Path.DirectorySeparatorChar);

    internal static bool IsGeneratedViewPath(string relative) =>
        ReservedViewFiles.Contains(relative.Replace('\\', '/'), Comparer);

    internal static bool IsTranslationViewPath(string relative) =>
        TranslationViewFiles.Contains(relative.Replace('\\', '/'), Comparer);

    private static IEnumerable<string> TranslationViewNames()
    {
        yield return ProjectOrganizer.ComparisonViewName;
        yield return ProjectOrganizer.PendingViewName;
        foreach (string language in new[] { "zh-Hans", "zh-Hant", "en", "ja", "other" })
            yield return ProjectOrganizer.LanguageComparisonViewName(language);
    }

    private static bool EntryExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static Layer Read(string path, string source)
    {
        path = AgentPaths.Input(path, directory: false);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = file.Length;
        if (length is <= 0 or > MaxFileBytes) throw Error("文件", $"大小须为 1–{MaxFileBytes} 字节。");
        byte[] bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        if (file.ReadByte() >= 0) throw Error("文件", "读取期间大小发生变化。");
        int offset = bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0;
        return Parse(bytes.AsMemory(offset), source, path);
    }

    private static Layer Parse(ReadOnlyMemory<byte> bytes, string source, string path)
    {
        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 12 });
        var root = json.RootElement;
        RequireFields(root, "规则文件", "schemaVersion", "categoryFolders", "classificationRules", "textViews");
        if (Integer(root, "schemaVersion", "规则文件", 0, int.MaxValue) != SchemaVersion)
            throw Error("schemaVersion", $"需要整数 {SchemaVersion}。");

        var folders = new Dictionary<string, string>(Comparer);
        if (root.TryGetProperty("categoryFolders", out var folderObject))
        {
            if (folderObject.ValueKind != JsonValueKind.Object) throw Error("categoryFolders", "需要对象。");
            foreach (var entry in folderObject.EnumerateObject())
            {
                if (folders.Count >= MaxRules) throw Error("categoryFolders", $"最多 {MaxRules} 个分类。");
                string key = ValidateCategory(entry.Name, "categoryFolders 的分类");
                string field = "categoryFolders." + key;
                string folder = ValidateRelative(ReadString(entry.Value, field, MaxPathChars), field);
                string top = folder.Split('/')[0];
                if (ProtectedCategories.Contains(top) || ReservedOrganizerNames.Contains(top))
                    throw Error(field, "占用了内置分类目录或整理控制文件的路径。");
                if (!folders.TryAdd(key, folder)) throw Error(field, "分类名称重复。");
            }
        }

        var rules = new List<ClassificationRule>();
        if (root.TryGetProperty("classificationRules", out var array))
        {
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > MaxRules)
                throw Error("classificationRules", $"需要数组，最多 {MaxRules} 条规则。");
            var ids = new HashSet<string>(Comparer);
            foreach (var value in array.EnumerateArray())
            {
                var rule = ReadRule(value, source, path, rules.Count);
                if (!ids.Add(rule.Id)) throw Error("classificationRules", $"规则 ID 重复：{rule.Id}。");
                rules.Add(rule);
            }
        }

        TextViewChoices views = new(null, null, null, null);
        if (root.TryGetProperty("textViews", out var text))
        {
            const string field = "textViews";
            RequireFields(text, field, "byScript", "storyFullText", "bySpeaker", "translationViews");
            views = new(Boolean(text, "byScript", field), Boolean(text, "storyFullText", field),
                Boolean(text, "bySpeaker", field), Boolean(text, "translationViews", field));
        }
        return new(source, path, folders, rules.ToArray(), views);
    }

    private static ClassificationRule ReadRule(JsonElement value, string source, string path, int index)
    {
        string where = $"classificationRules[{index}]";
        RequireFields(value, where, "id", "enabled", "priority", "engines", "kinds", "extensions", "pathPrefixes",
            "pathSegments", "fileNameGlobs", "minWidth", "maxWidth", "minHeight", "maxHeight", "minBytes", "maxBytes",
            "targetCategory", "targetGroup", "evidence", "overrideBuiltin");
        string id = Text(value, "id", where, 64) ?? throw Error(where + ".id", "缺少规则 ID。");
        string category = ValidateCategory(Text(value, "targetCategory", where, MaxSegmentChars)
            ?? throw Error(where + ".targetCategory", "缺少目标分类。"), where + ".targetCategory");
        string? targetGroup = Text(value, "targetGroup", where, MaxPathChars, allowEmpty: true);
        if (targetGroup is { Length: > 0 }) targetGroup = ValidateRelative(targetGroup, where + ".targetGroup");
        var width = Range(value, "Width", where, int.MaxValue);
        var height = Range(value, "Height", where, int.MaxValue);
        var bytes = Range(value, "Bytes", where, long.MaxValue);

        return new ClassificationRule(id, Boolean(value, "enabled", where) ?? true,
            (int)(Integer(value, "priority", where, int.MinValue, int.MaxValue) ?? 100),
            List(value, "engines", where, MaxSegmentChars),
            List(value, "kinds", where, 16, (item, field) => Kinds.Contains(item) ? item : throw Error(field, "未知资源类型。")),
            List(value, "extensions", where, 32, Extension),
            List(value, "pathPrefixes", where, MaxPathChars, Prefix),
            List(value, "pathSegments", where, MaxSegmentChars, Segment),
            List(value, "fileNameGlobs", where, MaxSegmentChars, Glob),
            (int?)width.Min, (int?)width.Max, (int?)height.Min, (int?)height.Max, bytes.Min, bytes.Max,
            category, targetGroup, Evidence(value, where),
            Boolean(value, "overrideBuiltin", where) ?? false, source, path);
    }

    private static (long? Min, long? Max) Range(JsonElement value, string name, string where, long upperBound)
    {
        var min = Integer(value, "min" + name, where, 0, upperBound);
        var max = Integer(value, "max" + name, where, 0, upperBound);
        if (min > max) throw Error(where + ".min" + name, "下界大于上界。");
        return (min, max);
    }

    private static string? LogicalPath(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxLogicalPathChars || name.Contains(':')) return null;
        string path = name.Replace('\\', '/');
        return path.Split('/').Any(part => part is "" or "." or "..") ? null : path;
    }

    private static string ValidateCategory(string category, string field)
    {
        if (ProtectedCategories.Contains(category)) throw Error(field, "该分类保留给内置证据。");
        if (ReservedOrganizerNames.Contains(category)) throw Error(field, "占用了整理控制文件的路径。");
        return Segment(category, field);
    }

    private static string Segment(string name, string field)
    {
        if (name.Contains('/') || name.Contains('\\')) throw Error(field, "需要单个路径段。");
        return ValidateRelative(name, field);
    }

    private static string ValidateRelative(string value, string field)
    {
        string path = value.Replace('\\', '/');
        if (path.Length > MaxPathChars || path.Split('/').Any(part => part.Length > MaxSegmentChars || part != part.Trim() ||
            part.Any(c => char.IsControl(c) || c is '<' or '>' or '"' or '|' or '?' or '*') ||
            ReservedConsoleName(part)))
            throw Error(field, "包含不安全的路径段。");
        try { _ = SafeFiles.Child(AppContext.BaseDirectory, NativePath(path)); }
        catch (InvalidDataException error) { throw Error(field, error.Message); }
        return path;
    }

    private static bool ReservedConsoleName(string part)
    {
        string stem = part.Split('.', 2)[0].TrimEnd();
        return Comparer.Equals(stem, "CONIN$") || Comparer.Equals(stem, "CONOUT$") ||
            Comparer.Equals(stem, "CLOCK$") || Comparer.Equals(stem, "CON") || Comparer.Equals(stem, "PRN") ||
            Comparer.Equals(stem, "AUX") || Comparer.Equals(stem, "NUL") ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            (char.IsDigit(stem[3]) || stem[3] is '¹' or '²' or '³');
    }

    private static string Prefix(string value, string field) => value.EndsWith('/') || value.EndsWith('\\')
        ? ValidateRelative(value[..^1], field) + "/" : ValidateRelative(value, field);

    private static string Extension(string value, string field)
    {
        if (value.Length < 2 || value[0] != '.' || !char.IsLetterOrDigit(value[^1]) ||
            value.Skip(1).Any(c => !char.IsLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw Error(field, "需要以点开头的扩展名。");
        return value;
    }

    private static string Glob(string value, string field)
    {
        _ = ValidateRelative(value.Replace('*', 'x').Replace('?', 'x'), field);
        return value.Replace('\\', '/');
    }

    private static string[] List(JsonElement obj, string name, string where, int maxChars,
        Func<string, string, string>? normalize = null)
    {
        if (!obj.TryGetProperty(name, out var value)) return [];
        string field = where + "." + name;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaxListItems)
            throw Error(field, $"需要字符串数组，最多 {MaxListItems} 项。");
        var result = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            string text = ReadString(item, field, maxChars);
            result.Add(normalize == null ? text : normalize(text, field));
        }
        return result.Distinct(Comparer).ToArray();
    }

    private static string? Text(JsonElement obj, string name, string where, int max, bool allowEmpty = false) =>
        obj.TryGetProperty(name, out var value) ? ReadString(value, where + "." + name, max, allowEmpty) : null;

    private static string? Evidence(JsonElement obj, string where)
    {
        if (!obj.TryGetProperty("evidence", out var value)) return null;
        string? evidence = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return evidence != null && IsValidEvidence(evidence) ? evidence :
            throw Error(where + ".evidence", $"需要至多 {MaxEvidenceChars} 个字符的说明。");
    }

    private static bool IsValidEvidence(string? value) => value == null || value.Length <= MaxEvidenceChars &&
        !value.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t'));

    private static string ReadString(JsonElement value, string field, int max, bool allowEmpty = false)
    {
        if (value.ValueKind != JsonValueKind.String) throw Error(field, "需要字符串。");
        string text = value.GetString()!;
        if (text.Length > max || text.Any(char.IsControl) || (text.Length != 0 || !allowEmpty) &&
            (string.IsNullOrWhiteSpace(text) || text != text.Trim()))
            throw Error(field, $"字符串为空、含非法字符或超过 {max} 个字符。");
        return text;
    }

    private static long? Integer(JsonElement obj, string name, string where, long min, long max)
    {
        if (!obj.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long number) || number < min || number > max)
            throw Error(where + "." + name, $"需要 {min}–{max} 间的整数。");
        return number;
    }

    private static bool? Boolean(JsonElement obj, string name, string where) => !obj.TryGetProperty(name, out var value) ? null :
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw Error(where + "." + name, "需要布尔值。");

    private static void RequireFields(JsonElement value, string where, params string[] allowed)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Error(where, "需要对象。");
        foreach (var field in value.EnumerateObject())
            if (!allowed.Contains(field.Name, StringComparer.Ordinal)) throw Error(where + "." + field.Name, "未知字段。");
    }

    private static InvalidDataException Error(string field, string message) => new($"{field}：{message}");
}
