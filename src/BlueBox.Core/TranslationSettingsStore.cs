using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed record GlossaryEntry(string Source, string Target, string Note = "");

public sealed record ProviderProfile(
    string PresetId,
    string BaseUrl = "",
    string Model = "",
    string AppId = "",
    string Region = "ap-guangzhou",
    string EncryptedApiKey = "",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EncryptedApiKeyOrigin = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LocalModelId { get; init; }
}

public sealed record TranslationSettings
{
    public string PresetId { get; init; } = "ollama";
    public string BaseUrl { get; init; } = "";
    public string EncryptedApiKey { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EncryptedApiKeyOrigin { get; init; }
    public string Model { get; init; } = "";
    public string LocalModelId { get; init; } = "";
    public string AppId { get; init; } = "";
    public string Region { get; init; } = "ap-guangzhou";
    public bool GlossaryPlaceholderProtection { get; init; } = true;
    public string TargetLanguage { get; init; } = "zh-Hans";
    public string PromptPreset { get; init; } = "galgame-general";
    public string CustomSystemPrompt { get; init; } = "";
    public string CustomUserPrompt { get; init; } = "";
    public int ContextWindow { get; init; } = 3;
    public bool Stream { get; init; } = true;
    public double Temperature { get; init; } = 0.2;
    public int TimeoutSeconds { get; init; } = 90;
    public int RequestIntervalMs { get; init; }
    public int MaxConcurrency { get; init; } = 1;
    public List<GlossaryEntry> GlobalGlossary { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, ProviderProfile>? SavedProviders { get; init; }
}

public sealed class TranslationSettingsStore
{
    private const string InvalidSettingsMessage = "无法读取翻译设置。";
    private const string InvalidGlossaryMessage = "无法读取项目翻译术语表。";
    private static readonly JsonSerializerOptions ReadOptions = new(DataJson.Options)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
    private readonly TranslationStorageFile _file;

    public TranslationSettingsStore(string path) => _file = new(AgentPaths.Output(path, directory: false));

    public static string GetDefaultPath(string portableRoot) => Path.Combine(portableRoot, "Data", "translator-settings.json");

    public TranslationSettings Load() => _file.Access(ReadUnlocked);

    public TranslationSettings ClearRemovedLocalModelEndpoint(string modelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        return _file.Access(() =>
        {
            var current = ReadUnlocked();
            if (current.PresetId != "llama-server" || current.BaseUrl.Length == 0 ||
                !string.Equals(current.LocalModelId, modelId, StringComparison.OrdinalIgnoreCase))
                return current;

            string kind = TextTranslationEngine.ProviderKind(current.PresetId);
            var updated = current with { BaseUrl = "" };
            if (current.SavedProviders is { } profiles && profiles.TryGetValue(kind, out var profile) &&
                profile.PresetId == current.PresetId &&
                string.Equals(profile.LocalModelId ?? profile.Model, modelId, StringComparison.OrdinalIgnoreCase))
            {
                updated = updated with
                {
                    SavedProviders = new(profiles, StringComparer.Ordinal) { [kind] = profile with { BaseUrl = "" } }
                };
            }
            _file.Replace(output => JsonSerializer.Serialize(output, updated, DataJson.Options));
            return updated;
        });
    }

    public TranslationSettings Save(TranslationSettings settings, string? apiKey = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var validated = Validate(settings) with { GlobalGlossary = [.. settings.GlobalGlossary] };
        return _file.Access(() =>
        {
            var previous = ReadUnlocked();
            var profiles = BuildProviderMap(previous);
            string activeKind = TextTranslationEngine.ProviderKind(validated.PresetId);
            string previousKind = TextTranslationEngine.ProviderKind(previous.PresetId);

            (string Ciphertext, string? Origin) credential = apiKey switch
            {
                null when activeKind == previousKind => RetainStoredKey(previous),
                null => profiles.TryGetValue(activeKind, out var existingProfile)
                    ? RetainProfileKey(existingProfile)
                    : ("", null),
                "" => ("", null),
                _ => (EncryptApiKey(apiKey), EndpointOrigin(validated.BaseUrl, validated.PresetId) ?? "")
            };

            profiles[activeKind] = CreateProviderProfile(validated, credential.Ciphertext, credential.Origin);

            var saved = validated with
            {
                EncryptedApiKey = credential.Ciphertext,
                EncryptedApiKeyOrigin = credential.Origin,
                SavedProviders = profiles
            };
            _file.Replace(output => JsonSerializer.Serialize(output, saved, DataJson.Options));
            return saved;
        });
    }

    public TranslationSettings ClearApiKeyForEndpoint(string baseUrl, string? presetId = null) => _file.Access(() =>
    {
        var current = ReadUnlocked();
        string selectedPreset = string.IsNullOrEmpty(presetId) ? current.PresetId : presetId;
        var profile = FindEndpointProfile(current, baseUrl, selectedPreset);
        if (profile is null) return current;

        string kind = TextTranslationEngine.ProviderKind(selectedPreset);
        var updated = current;
        if (current.SavedProviders is { } providers && providers.ContainsKey(kind))
        {
            var remaining = new Dictionary<string, ProviderProfile>(providers, StringComparer.Ordinal)
            {
                [kind] = profile with { EncryptedApiKey = "", EncryptedApiKeyOrigin = null }
            };
            updated = updated with { SavedProviders = remaining };
        }
        if (TextTranslationEngine.ProviderKind(current.PresetId) == kind)
            updated = updated with { EncryptedApiKey = "", EncryptedApiKeyOrigin = null };

        _file.Replace(output => JsonSerializer.Serialize(output, updated, DataJson.Options));
        return updated;
    });

    public static ProviderProfile? GetSavedProvider(TranslationSettings settings, string presetId)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string kind = TextTranslationEngine.ProviderKind(presetId);
        if (TextTranslationEngine.ProviderKind(settings.PresetId) == kind)
            return CreateProviderProfile(settings, settings.EncryptedApiKey, settings.EncryptedApiKeyOrigin);
        return settings.SavedProviders != null && settings.SavedProviders.TryGetValue(kind, out var profile)
            ? profile
            : null;
    }

    public static string GetApiKeyForEndpoint(TranslationSettings settings, string baseUrl) =>
        GetApiKeyForEndpoint(settings, baseUrl, null);

    public static string GetApiKeyForEndpoint(TranslationSettings settings, string baseUrl, string? presetId) =>
        DecryptCiphertext(FindEndpointProfile(settings, baseUrl, presetId)?.EncryptedApiKey ?? "");

    public static bool HasSavedApiKeyForEndpoint(TranslationSettings settings, string baseUrl, string? presetId = null) =>
        FindEndpointProfile(settings, baseUrl, presetId) is not null;

    private static ProviderProfile? FindEndpointProfile(TranslationSettings settings, string baseUrl, string? presetId)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string effectivePreset = string.IsNullOrEmpty(presetId) ? settings.PresetId : presetId;
        var profile = GetSavedProvider(settings, effectivePreset);
        if (profile == null || string.IsNullOrEmpty(profile.EncryptedApiKey)) return null;
        string? origin = profile.EncryptedApiKeyOrigin ?? EndpointOrigin(profile.BaseUrl, profile.PresetId);
        return !string.IsNullOrEmpty(origin) && string.Equals(origin, EndpointOrigin(baseUrl, effectivePreset), StringComparison.OrdinalIgnoreCase)
            ? profile : null;
    }

    public static string DecryptApiKey(TranslationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return DecryptCiphertext(settings.EncryptedApiKey);
    }

    private static string DecryptCiphertext(string encryptedApiKey)
    {
        if (string.IsNullOrEmpty(encryptedApiKey)) return "";
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("仅支持在 Windows 上解密翻译 API 密钥。");

        try
        {
            byte[] encrypted = Convert.FromBase64String(encryptedApiKey);
            byte[] plaintext = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try { return StrictUtf8.GetString(plaintext); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        catch (Exception error) when (error is FormatException or CryptographicException or DecoderFallbackException)
        {
            throw new CryptographicException("当前 Windows 用户无法读取已保存的翻译 API 密钥，请重新输入或清除密钥。");
        }
    }

    public static IReadOnlyList<GlossaryEntry> LoadProjectGlossary(ProjectSession project)
    {
        var file = TranslationStorageFile.ForProject(project, "翻译术语表.json");
        return file.Access<IReadOnlyList<GlossaryEntry>>(() =>
        {
            var glossary = ReadJson<List<GlossaryEntry>>(file, InvalidGlossaryMessage);
            if (glossary == null) return [];
            if (!ValidGlossary(glossary)) throw new InvalidDataException(InvalidGlossaryMessage);
            return glossary.AsReadOnly();
        });
    }

    public static void SaveProjectGlossary(ProjectSession project, IEnumerable<GlossaryEntry> glossary)
    {
        TranslationStorageFile.EnsureWritable(project);
        ArgumentNullException.ThrowIfNull(glossary);
        var entries = glossary.ToList();
        if (!ValidGlossary(entries)) throw new ArgumentException("项目术语表包含无效词条。", nameof(glossary));
        var file = TranslationStorageFile.ForProject(project, "翻译术语表.json");
        file.Access(() =>
        {
            file.Replace(output => JsonSerializer.Serialize(output, entries, DataJson.Options));
            return true;
        });
    }

    public static IReadOnlyList<GlossaryEntry> MergeGlossary(IEnumerable<GlossaryEntry> global, IEnumerable<GlossaryEntry> project)
    {
        var combined = new Dictionary<string, GlossaryEntry>(StringComparer.Ordinal);
        foreach (var entry in global.Concat(project))
            if (!string.IsNullOrWhiteSpace(entry.Source)) combined[entry.Source] = entry;
        return Array.AsReadOnly(combined.Values.ToArray());
    }

    private TranslationSettings ReadUnlocked()
    {
        var settings = ReadJson<TranslationSettings>(_file, InvalidSettingsMessage);
        if (settings == null) return new();
        try { return Validate(settings); }
        catch (ArgumentException) { throw new InvalidDataException(InvalidSettingsMessage); }
    }

    private static T? ReadJson<T>(TranslationStorageFile file, string errorMessage) where T : class
    {
        using var input = file.OpenRead();
        if (input == null) return null;
        using var reader = new StreamReader(input, StrictUtf8, detectEncodingFromByteOrderMarks: false);
        try
        {
            return JsonSerializer.Deserialize<T>(reader.ReadToEnd(), ReadOptions)
                ?? throw new InvalidDataException(errorMessage);
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException)
        {
            // JSON errors may include the name of an untrusted property. Keep diagnostics free of its content.
            throw new InvalidDataException(errorMessage);
        }
    }

    private static TranslationSettings Validate(TranslationSettings settings)
    {
        if (!TextTranslationEngine.IsSupportedPreset(settings.PresetId))
            throw new ArgumentException("请选择支持的翻译接口预设。", nameof(settings));
        if (settings.PromptPreset is not ("galgame-general" or "sakura-v1.5" or "galtransl" or "custom"))
            throw new ArgumentException("请选择支持的翻译提示词模板。", nameof(settings));
        string language = TranslationStorageFile.LanguageKey(settings.TargetLanguage)
            ?? throw new ArgumentException("请选择支持的目标语种。", nameof(settings));
        if (settings.ContextWindow is < 0 or > 10 || !double.IsFinite(settings.Temperature) || settings.Temperature is < 0 or > 1.5 ||
            settings.TimeoutSeconds is < 5 or > 600 || settings.RequestIntervalMs is < 0 or > 10000 || settings.MaxConcurrency is < 1 or > 4)
            throw new ArgumentOutOfRangeException(nameof(settings), "翻译参数超出允许范围。");
        if (settings.BaseUrl == null || settings.Model == null || settings.LocalModelId == null || settings.AppId == null || settings.Region == null ||
            settings.CustomSystemPrompt == null || settings.CustomUserPrompt == null ||
            settings.GlobalGlossary == null || !ValidGlossary(settings.GlobalGlossary))
            throw new ArgumentException("翻译设置包含无效字段。", nameof(settings));
        if (settings.SavedProviders != null)
        {
            foreach (var pair in settings.SavedProviders)
            {
                var p = pair.Value;
                if (pair.Key is not ("openai" or "mymemory" or "libretranslate" or "deepl" or "baidu" or "tencent") || p == null ||
                    !TextTranslationEngine.IsSupportedPreset(p.PresetId) || p.BaseUrl == null || p.Model == null ||
                    p.AppId == null || p.Region == null || p.EncryptedApiKey == null)
                    throw new ArgumentException("翻译设置包含无效的服务配置。", nameof(settings));
            }
        }
        return language == settings.TargetLanguage ? settings : settings with { TargetLanguage = language };
    }

    private static bool ValidGlossary(IEnumerable<GlossaryEntry> entries) =>
        entries.All(entry => entry != null && entry.Source != null && entry.Target != null && entry.Note != null);

    private static Dictionary<string, ProviderProfile> BuildProviderMap(TranslationSettings previous)
    {
        var map = new Dictionary<string, ProviderProfile>(StringComparer.Ordinal);
        if (previous.SavedProviders != null)
        {
            foreach (var pair in previous.SavedProviders)
                map[pair.Key] = pair.Value;
        }
        string prevKind = TextTranslationEngine.ProviderKind(previous.PresetId);
        // The active llama settings have the explicit selection, even if a legacy profile omitted it.
        if (previous.PresetId == "llama-server" || !map.ContainsKey(prevKind) && (previous.BaseUrl.Length > 0 || previous.EncryptedApiKey.Length > 0 ||
            previous.Model.Length > 0 || previous.AppId.Length > 0))
        {
            map[prevKind] = CreateProviderProfile(previous, previous.EncryptedApiKey,
                previous.EncryptedApiKeyOrigin ?? EndpointOrigin(previous.BaseUrl, previous.PresetId));
        }
        return map;
    }

    private static ProviderProfile CreateProviderProfile(TranslationSettings settings, string ciphertext, string? origin) =>
        new(settings.PresetId, settings.BaseUrl, settings.Model, settings.AppId, settings.Region, ciphertext, origin)
        {
            LocalModelId = settings.PresetId == "llama-server" ? settings.LocalModelId : null
        };

    private static (string Ciphertext, string? Origin) RetainStoredKey(TranslationSettings previous)
    {
        string encrypted = previous.EncryptedApiKey;
        if (encrypted.Length == 0) return ("", null);
        try { _ = Convert.FromBase64String(encrypted); }
        catch (FormatException) { throw new InvalidDataException("已保存的翻译 API 密钥格式无效，请重新输入或清除密钥。"); }
        return (encrypted, previous.EncryptedApiKeyOrigin ?? EndpointOrigin(previous.BaseUrl, previous.PresetId) ?? "");
    }

    private static (string Ciphertext, string? Origin) RetainProfileKey(ProviderProfile profile)
    {
        string encrypted = profile.EncryptedApiKey;
        if (encrypted.Length == 0) return ("", null);
        try { _ = Convert.FromBase64String(encrypted); }
        catch (FormatException) { throw new InvalidDataException("已保存的翻译 API 密钥格式无效，请重新输入或清除密钥。"); }
        return (encrypted, profile.EncryptedApiKeyOrigin ?? EndpointOrigin(profile.BaseUrl, profile.PresetId) ?? "");
    }

    private static string? EndpointOrigin(string baseUrl, string? presetId)
    {
        try
        {
            var endpoint = TextTranslationEngine.NormalizeEndpointUri(baseUrl, presetId);
            return new UriBuilder(endpoint.Scheme, endpoint.IdnHost, endpoint.Port).Uri.GetLeftPart(UriPartial.Authority);
        }
        catch (ArgumentException) { return null; }
        catch (UriFormatException) { return null; }
    }

    private static string EncryptApiKey(string apiKey)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("仅支持在 Windows 上保存翻译 API 密钥。");

        try
        {
            byte[] plaintext = StrictUtf8.GetBytes(apiKey);
            try { return Convert.ToBase64String(ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        catch (Exception error) when (error is CryptographicException or EncoderFallbackException)
        {
            throw new CryptographicException("无法加密翻译 API 密钥，请重新输入密钥。");
        }
    }
}
