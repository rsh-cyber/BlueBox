using System.Text.Json;

namespace BlueBox.Core;

public sealed record LocalModelSource(string Name, string Url, bool IsDomesticMirror);

public sealed record LocalModelEntry(
    string Id,
    string DisplayName,
    string Description,
    string FileName,
    long ExpectedBytes,
    string ExpectedSha256,
    string RecommendedPromptPreset,
    IReadOnlyList<LocalModelSource> Sources,
    bool IsBuiltIn = true,
    string? CustomFilePath = null);

public sealed record CustomLocalModelRecord(
    string Id,
    string DisplayName,
    string FilePath,
    string RecommendedPromptPreset);

public sealed class LocalTranslationCatalog
{
    public const string EngineExecutableName = "llama-server.exe";
    private const string CustomManifestName = "local-models.json";
    private static readonly byte[] GgufMagic = "GGUF"u8.ToArray();

    public static readonly IReadOnlyList<LocalModelEntry> BuiltInModels =
    [
        new(
            Id: "sakura-1.5b-qwen2.5-v1.0",
            DisplayName: "Sakura 1.5B v1.0（Galgame 日→中首选）",
            Description: "专攻轻小说与 Galgame 日译中微调，支持术语表与换行保留；约 1.17 GB，核显或纯 CPU 均可流畅运行。",
            FileName: "sakura-1.5b-qwen2.5-v1.0-Q5KS.gguf",
            ExpectedBytes: 1_259_173_504L,
            ExpectedSha256: "6722487146c594984e4d222cae0b926c9715ffff712afb5f348b603417c01680",
            RecommendedPromptPreset: "sakura-v1.5",
            Sources:
            [
                new("HF-Mirror 国内加速", "https://hf-mirror.com/shing3232/Sakura-1.5B-Qwen2.5-v1.0-GGUF-IMX/resolve/main/sakura-1.5b-qwen2.5-v1.0-Q5KS.gguf", true),
                new("HuggingFace 官源", "https://huggingface.co/shing3232/Sakura-1.5B-Qwen2.5-v1.0-GGUF-IMX/resolve/main/sakura-1.5b-qwen2.5-v1.0-Q5KS.gguf", false),
            ]),
        new(
            Id: "qwen2.5-3b-instruct",
            DisplayName: "Qwen2.5 3B Instruct（魔搭官源 · 四语通用）",
            Description: "通义千问 3B 指令版（Q4_K_M），支持日 / 英 / 简中 / 繁中四语互译，适合英文或混合语种作品；约 1.96 GB。",
            FileName: "qwen2.5-3b-instruct-q4_k_m.gguf",
            ExpectedBytes: 2_104_932_768L,
            ExpectedSha256: "626b4a6678b86442240e33df819e00132d3ba7dddfe1cdc4fbb18e0a9615c62d",
            RecommendedPromptPreset: "galgame-general",
            Sources:
            [
                new("ModelScope 魔搭官源", "https://modelscope.cn/models/Qwen/Qwen2.5-3B-Instruct-GGUF/resolve/master/qwen2.5-3b-instruct-q4_k_m.gguf", true),
                new("HF-Mirror 国内加速", "https://hf-mirror.com/Qwen/Qwen2.5-3B-Instruct-GGUF/resolve/main/qwen2.5-3b-instruct-q4_k_m.gguf", true),
                new("HuggingFace 官源", "https://huggingface.co/Qwen/Qwen2.5-3B-Instruct-GGUF/resolve/main/qwen2.5-3b-instruct-q4_k_m.gguf", false),
            ]),
        new(
            Id: "hy-mt1.5-1.8b",
            DisplayName: "混元翻译 HY-MT1.5 1.8B（魔搭官源 · 轻量多语）",
            Description: "腾讯混元专职翻译小模型（Q4_K_M），体积仅约 1.06 GB，兼顾日/英/中多语翻译速度与质量。",
            FileName: "HY-MT1.5-1.8B-Q4_K_M.gguf",
            ExpectedBytes: 1_133_080_512L,
            ExpectedSha256: "4383ac0c3c8e476de98ff979c2a3f069f8c4fb385e7860cf2d28da896cc477c7",
            RecommendedPromptPreset: "galgame-general",
            Sources:
            [
                new("ModelScope 魔搭官源", "https://modelscope.cn/models/Tencent-Hunyuan/HY-MT1.5-1.8B-GGUF/resolve/master/HY-MT1.5-1.8B-Q4_K_M.gguf", true),
                new("HF-Mirror 国内加速", "https://hf-mirror.com/tencent/HY-MT1.5-1.8B-GGUF/resolve/main/HY-MT1.5-1.8B-Q4_K_M.gguf", true),
                new("HuggingFace 官源", "https://huggingface.co/tencent/HY-MT1.5-1.8B-GGUF/resolve/main/HY-MT1.5-1.8B-Q4_K_M.gguf", false),
            ]),
    ];

    public string PortableRoot { get; }
    public string EngineDirectory => Path.Combine(PortableRoot, "tools", "llama");
    public string EngineExecutablePath => Path.Combine(EngineDirectory, EngineExecutableName);
    public string ModelsDirectory => Path.Combine(PortableRoot, "models", "translation");
    private string CustomManifestPath => Path.Combine(ModelsDirectory, CustomManifestName);

    public LocalTranslationCatalog(string portableRoot)
    {
        PortableRoot = Path.GetFullPath(portableRoot);
    }

    public bool IsEngineBundled => File.Exists(EngineExecutablePath);

    public string GetModelFilePath(LocalModelEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.IsBuiltIn ? Path.Combine(ModelsDirectory, entry.FileName) : Path.GetFullPath(entry.CustomFilePath!);
    }

    public string GetPartialFilePath(LocalModelEntry entry) => GetModelFilePath(entry) + ".part";

    public bool IsDownloaded(LocalModelEntry entry)
    {
        string path = GetModelFilePath(entry);
        return File.Exists(path) && HasGgufMagic(path);
    }

    public long GetPartialBytes(LocalModelEntry entry) => entry.IsBuiltIn ? GetPartialBytes(GetPartialFilePath(entry)) : 0;

    internal static long GetPartialBytes(string path)
    {
        var file = new FileInfo(path);
        try { return file.Exists ? file.Length : 0; }
        catch (FileNotFoundException) { return 0; }
        catch (DirectoryNotFoundException) { return 0; }
    }

    public IReadOnlyList<LocalModelEntry> GetAllModels()
    {
        var list = new List<LocalModelEntry>(BuiltInModels);
        foreach (var custom in LoadCustomRecords())
        {
            long size = File.Exists(custom.FilePath) ? new FileInfo(custom.FilePath).Length : 0;
            list.Add(new LocalModelEntry(
                Id: custom.Id,
                DisplayName: custom.DisplayName,
                Description: $"本地导入的自定义 GGUF 模型（{custom.FilePath}）",
                FileName: Path.GetFileName(custom.FilePath),
                ExpectedBytes: size,
                ExpectedSha256: "",
                RecommendedPromptPreset: custom.RecommendedPromptPreset,
                Sources: [],
                IsBuiltIn: false,
                CustomFilePath: custom.FilePath));
        }
        return list;
    }

    public LocalModelEntry? FindById(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : GetAllModels().FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

    public LocalModelEntry ImportCustomModel(string filePath, string? displayName = null, string? promptPreset = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("请选择有效的 GGUF 模型文件。", nameof(filePath));
        string full = Path.GetFullPath(filePath);
        if (!File.Exists(full))
            throw new FileNotFoundException("找不到所选的 GGUF 模型文件。", full);
        if (!full.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || !HasGgufMagic(full))
            throw new InvalidDataException("所选文件不是有效的 GGUF 模型（文件头缺少 GGUF 标识）。");

        var records = LoadCustomRecords().ToList();
        var existing = records.FirstOrDefault(r => string.Equals(r.FilePath, full, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
            return FindById(existing.Id)!;

        string stem = Path.GetFileNameWithoutExtension(full);
        string chosenName = string.IsNullOrWhiteSpace(displayName) ? stem : displayName.Trim();
        string chosenPrompt = promptPreset ?? InferPromptPreset(stem);
        string id = "custom-" + SafeFiles.Slug(stem) + "-" + Guid.NewGuid().ToString("N")[..6];
        var record = new CustomLocalModelRecord(id, chosenName, full, chosenPrompt);
        records.Add(record);
        SaveCustomRecords(records);
        return FindById(id)!;
    }

    public void RemoveOrDeleteModel(LocalModelEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.IsBuiltIn)
        {
            string file = GetModelFilePath(entry);
            string part = GetPartialFilePath(entry);
            if (File.Exists(file)) File.Delete(file);
            if (File.Exists(part)) File.Delete(part);
            return;
        }

        var records = LoadCustomRecords().Where(r => !string.Equals(r.Id, entry.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        SaveCustomRecords(records);
    }

    public static bool HasGgufMagic(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[4];
            return stream.Read(header) == 4 && header.SequenceEqual(GgufMagic);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string InferPromptPreset(string fileName)
    {
        if (fileName.Contains("sakura", StringComparison.OrdinalIgnoreCase)) return "sakura-v1.5";
        if (fileName.Contains("galtransl", StringComparison.OrdinalIgnoreCase)) return "galtransl";
        return "galgame-general";
    }

    private IReadOnlyList<CustomLocalModelRecord> LoadCustomRecords()
    {
        if (!File.Exists(CustomManifestPath)) return [];
        try
        {
            var list = JsonSerializer.Deserialize<List<CustomLocalModelRecord>>(File.ReadAllText(CustomManifestPath), DataJson.Options);
            return list?.Where(r => r != null && !string.IsNullOrWhiteSpace(r.Id) && !string.IsNullOrWhiteSpace(r.FilePath)).ToArray() ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void SaveCustomRecords(List<CustomLocalModelRecord> records)
    {
        Directory.CreateDirectory(ModelsDirectory);
        string tmp = Path.Combine(ModelsDirectory, $"{CustomManifestName}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(records, DataJson.Options));
            File.Move(tmp, CustomManifestPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(tmp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
