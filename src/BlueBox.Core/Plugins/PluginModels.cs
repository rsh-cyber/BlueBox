using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

public static class PluginRiskLevels
{
    public const string Standard = "standard";
    public const string Elevated = "elevated";
    public const string Experimental = "experimental";

    public static bool IsValid(string? value) => value is Standard or Elevated or Experimental;
    public static bool RequiresRiskConsent(string? value) => value is Elevated or Experimental;
}

public static class PluginCategories
{
    public const string General = "general";
    public const string Sandbox = "sandbox";
    public const string Codec = "codec";
    public const string Experimental = "experimental";

    public static bool IsValid(string? value) => value is General or Sandbox or Codec or Experimental;
}

public sealed record PluginPreference
{
    public bool Enabled { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AcceptedRiskVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DateTime AcceptedRiskUtc { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PluginDiagnostic? LastDiagnostic { get; set; }
}

public sealed record PluginPackageDescriptor
{
    [JsonPropertyName("url"), JsonRequired]
    public string Url { get; init; } = "";

    [JsonPropertyName("sha256"), JsonRequired]
    public string Sha256 { get; init; } = "";

    [JsonPropertyName("bytes"), JsonRequired]
    public long Bytes { get; init; }
}

public sealed record PluginFileEntry
{
    [JsonPropertyName("path"), JsonRequired]
    public string Path { get; init; } = "";

    [JsonPropertyName("bytes"), JsonRequired]
    public long Bytes { get; init; }

    [JsonPropertyName("sha256"), JsonRequired]
    public string Sha256 { get; init; } = "";
}

public sealed record PluginCatalogEntry
{
    [JsonPropertyName("id"), JsonRequired]
    public string Id { get; init; } = "";

    [JsonPropertyName("name"), JsonRequired]
    public string Name { get; init; } = "";

    [JsonPropertyName("summary"), JsonRequired]
    public string Summary { get; init; } = "";

    [JsonPropertyName("version"), JsonRequired]
    public string Version { get; init; } = "";

    [JsonPropertyName("minAppVersion"), JsonRequired]
    public string MinAppVersion { get; init; } = "";

    [JsonPropertyName("maxAppVersion"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MaxAppVersion { get; init; }

    [JsonPropertyName("category"), JsonRequired]
    public string Category { get; init; } = "";

    [JsonPropertyName("license"), JsonRequired]
    public string License { get; init; } = "";

    [JsonPropertyName("licenseUrl"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LicenseUrl { get; init; }

    [JsonPropertyName("sourceOfferUrl"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceOfferUrl { get; init; }

    [JsonPropertyName("riskLevel"), JsonRequired]
    public string RiskLevel { get; init; } = PluginRiskLevels.Standard;

    [JsonPropertyName("riskWarnings"), JsonRequired]
    public IReadOnlyList<string> RiskWarnings
    {
        get;
        init => field = value is null ? [] : Array.AsReadOnly(value.ToArray());
    } = [];

    [JsonPropertyName("capabilities"), JsonRequired]
    public IReadOnlyList<string> Capabilities
    {
        get;
        init => field = value is null ? [] : Array.AsReadOnly(value.ToArray());
    } = [];

    [JsonPropertyName("package"), JsonRequired]
    public PluginPackageDescriptor Package { get; init; } = new();
}

public sealed record PluginCatalogManifest
{
    public const string DomainTag = "BlueBox.PluginCatalog.v1\n";
    public const string DefaultKeyId = "official-v1";
    public const string SupportedSignatureAlgorithm = AppUpdateManifest.SupportedSignatureAlgorithm;
    private const int MaxPluginsCount = 128;

    [JsonPropertyName("schemaVersion"), JsonRequired]
    public int SchemaVersion { get; init; } = 1;

    [JsonPropertyName("keyId"), JsonRequired]
    public string KeyId { get; init; } = DefaultKeyId;

    [JsonPropertyName("publishedAtUtc"), JsonRequired]
    public string PublishedAtUtc { get; init; } = "";

    [JsonPropertyName("plugins"), JsonRequired]
    public IReadOnlyList<PluginCatalogEntry> Plugins
    {
        get;
        init => field = value is null ? [] : Array.AsReadOnly(value.ToArray());
    } = [];

    [JsonPropertyName("signatureAlgorithm"), JsonRequired]
    public string SignatureAlgorithm { get; init; } = SupportedSignatureAlgorithm;

    [JsonPropertyName("signature"), JsonRequired]
    public string Signature { get; init; } = "";

    public static PluginCatalogManifest Parse(ReadOnlyMemory<byte> utf8Json)
    {
        var value = JsonSerializer.Deserialize<PluginCatalogManifest>(utf8Json.Span, PluginCrypto.ReadOptions)
            ?? throw new JsonException("插件目录 JSON 为空。");
        value.Validate();
        return value;
    }

    public void Validate()
    {
        if (SchemaVersion != 1 || SignatureAlgorithm != SupportedSignatureAlgorithm)
            throw new InvalidDataException("插件目录的格式版本或签名算法不受支持。");
        PluginMetadataValidator.ValidateKeyId(KeyId);
        PluginMetadataValidator.ValidateUtcTimestamp(PublishedAtUtc, "插件目录发布时间");
        if (Plugins is null || Plugins.Count > MaxPluginsCount)
            throw new InvalidDataException("插件目录列表无效或超过数量上限。");

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Plugins)
        {
            if (entry is null)
                throw new InvalidDataException("插件目录包含空条目。");
            PluginMetadataValidator.ValidateCatalogEntry(entry);
            if (!seenIds.Add(entry.Id))
                throw new InvalidDataException("插件目录包含重复插件 ID：" + entry.Id);
        }
    }

    public byte[] BuildSigningBytes()
    {
        var bytes = new ArrayBufferWriter<byte>();
        bytes.Write(PluginCrypto.StrictUtf8.GetBytes(DomainTag));
        using var writer = new Utf8JsonWriter(bytes, new JsonWriterOptions { Indented = true, NewLine = "\n" });
        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", SchemaVersion);
        writer.WriteString("keyId", KeyId);
        writer.WriteString("publishedAtUtc", PublishedAtUtc);
        writer.WriteStartArray("plugins");
        foreach (var entry in Plugins)
        {
            writer.WriteStartObject();
            PluginMetadataValidator.WriteCommonFields(writer, entry.Id, entry.Name, entry.Summary, entry.Version,
                entry.MinAppVersion, entry.MaxAppVersion, entry.Category, entry.License, entry.LicenseUrl,
                entry.SourceOfferUrl, entry.RiskLevel, entry.RiskWarnings, entry.Capabilities);
            writer.WritePropertyName("package");
            writer.WriteStartObject();
            writer.WriteString("url", entry.Package.Url);
            writer.WriteString("sha256", entry.Package.Sha256);
            writer.WriteNumber("bytes", entry.Package.Bytes);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteString("signatureAlgorithm", SignatureAlgorithm);
        writer.WriteEndObject();
        writer.Flush();
        return bytes.WrittenSpan.ToArray();
    }

    public bool VerifySignature(string publicKeyPem) => PluginCrypto.Verify(BuildSigningBytes, Validate, Signature, publicKeyPem);

    public PluginCatalogManifest Sign(string privateKeyPem)
    {
        Validate();
        return this with { Signature = PluginCrypto.Sign(BuildSigningBytes(), privateKeyPem) };
    }
}

public sealed record PluginPackageManifest
{
    public const string DomainTag = "BlueBox.PluginPackage.v1\n";
    public const string DefaultKeyId = PluginCatalogManifest.DefaultKeyId;
    public const string SupportedSignatureAlgorithm = AppUpdateManifest.SupportedSignatureAlgorithm;
    public const string FileName = "plugin.manifest.json";
    public const int MaxManifestBytes = 256 * 1024;
    public const int MaxFileCount = 2048;
    public const long MaxExpandedBytes = 512L * 1024 * 1024;
    public const long MaxArchiveBytes = 256L * 1024 * 1024;

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; init; } = 1;

    [JsonPropertyName("keyId")]
    public string KeyId { get; init; } = "";

    [JsonPropertyName("id"), JsonRequired]
    public string Id { get; init; } = "";

    [JsonPropertyName("name"), JsonRequired]
    public string Name { get; init; } = "";

    [JsonPropertyName("author"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Author { get; init; }

    [JsonPropertyName("summary")]
    public string Summary { get; init; } = "";

    [JsonPropertyName("version"), JsonRequired]
    public string Version { get; init; } = "";

    [JsonPropertyName("minAppVersion")]
    public string MinAppVersion { get; init; } = "1.0.0";

    [JsonPropertyName("maxAppVersion"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MaxAppVersion { get; init; }

    [JsonPropertyName("category")]
    public string Category { get; init; } = PluginCategories.General;

    [JsonPropertyName("license")]
    public string License { get; init; } = "";

    [JsonPropertyName("licenseUrl"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LicenseUrl { get; init; }

    [JsonPropertyName("sourceOfferUrl"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceOfferUrl { get; init; }

    [JsonPropertyName("riskLevel")]
    public string RiskLevel { get; init; } = PluginRiskLevels.Standard;

    [JsonPropertyName("riskWarnings")]
    public IReadOnlyList<string> RiskWarnings
    {
        get;
        init => field = value is null ? [] : Array.AsReadOnly(value.ToArray());
    } = [];

    [JsonPropertyName("capabilities")]
    public IReadOnlyList<string> Capabilities
    {
        get;
        init => field = value is null ? [] : Array.AsReadOnly(value.ToArray());
    } = [];

    [JsonPropertyName("entry"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Entry { get; init; }

    [JsonPropertyName("probeArgs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ProbeArgs
    {
        get;
        init => field = value is null ? null : Array.AsReadOnly(value.ToArray());
    }

    [JsonPropertyName("probeTimeoutMs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ProbeTimeoutMs { get; init; }

    [JsonPropertyName("files")]
    public IReadOnlyList<PluginFileEntry> Files
    {
        get;
        init => field = value is null ? [] : Array.AsReadOnly(value.ToArray());
    } = [];

    [JsonPropertyName("signatureAlgorithm")]
    public string SignatureAlgorithm { get; init; } = "";

    [JsonPropertyName("signature")]
    public string Signature { get; init; } = "";

    public static PluginPackageManifest Parse(ReadOnlyMemory<byte> utf8Json)
    {
        if (utf8Json.Length is 0 or > MaxManifestBytes)
            throw new InvalidDataException("插件清单文件大小无效。");
        var value = JsonSerializer.Deserialize<PluginPackageManifest>(utf8Json.Span, PluginCrypto.ReadOptions)
            ?? throw new JsonException("插件包清单 JSON 为空。");
        value.Validate();
        return value;
    }

    public void Validate() => ValidateCore(requireOfficialSigningFields: false);

    public void ValidateForSigning() => ValidateCore(requireOfficialSigningFields: true);

    private void ValidateCore(bool requireOfficialSigningFields)
    {
        if (SchemaVersion != 1)
            throw new InvalidDataException("插件包清单的格式版本不受支持。");
        if (requireOfficialSigningFields)
        {
            if (SignatureAlgorithm != SupportedSignatureAlgorithm)
                throw new InvalidDataException("插件包清单的签名算法不受支持。");
            PluginMetadataValidator.ValidateKeyId(KeyId);
        }
        else
        {
            if (!string.IsNullOrEmpty(SignatureAlgorithm) && SignatureAlgorithm != SupportedSignatureAlgorithm)
                throw new InvalidDataException("插件包清单的签名算法不受支持。");
            if (!string.IsNullOrEmpty(KeyId))
                PluginMetadataValidator.ValidateKeyId(KeyId);
        }
        if (Author is not null)
            PluginMetadataValidator.ValidateStrictText(Author, 120, "作者", allowEmpty: true);
        if (Entry is not null)
        {
            PluginMetadataValidator.ValidateStrictText(Entry, 260, "入口路径");
            UpdateInstallPathPolicy.ValidateRelative(Entry);
        }
        if (ProbeArgs is not null)
        {
            if (ProbeArgs.Count > 16)
                throw new InvalidDataException("插件试跑参数数量超过上限（最多 16 项）。");
            foreach (string arg in ProbeArgs)
                PluginMetadataValidator.ValidateStrictText(arg, 256, "试跑参数", allowEmpty: true);
        }
        if (ProbeTimeoutMs is int timeout && (timeout < PluginProbeRunner.MinProbeTimeoutMs || timeout > PluginProbeRunner.MaxProbeTimeoutMs))
            throw new InvalidDataException($"插件试跑超时须在 {PluginProbeRunner.MinProbeTimeoutMs}–{PluginProbeRunner.MaxProbeTimeoutMs} ms 之间。");

        PluginMetadataValidator.ValidateCommonMetadata(Id, Name, Summary, Version, MinAppVersion, MaxAppVersion,
            Category, License, LicenseUrl, SourceOfferUrl, RiskLevel, RiskWarnings, Capabilities,
            allowRelaxedLocal: !requireOfficialSigningFields);
        if (Files is null || Files.Count > MaxFileCount)
            throw new InvalidDataException("插件包文件清单超过文件数量上限。");
        if (requireOfficialSigningFields && Files.Count == 0)
            throw new InvalidDataException("官方插件包文件清单不得为空。");

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var file in Files)
        {
            if (file is null)
                throw new InvalidDataException("插件包文件清单包含空项。");
            UpdateInstallPathPolicy.ValidateRelative(file.Path);
            PluginMetadataValidator.ValidateStrictText(file.Path, 512, "文件路径");
            if (file.Path.Equals(FileName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("插件包文件清单不得包含清单文件自身。");
            if (!seenPaths.Add(file.Path))
                throw new InvalidDataException("插件包文件清单存在重复或大小写冲突的路径：" + file.Path);
            if (file.Bytes < 0 || file.Bytes > MaxExpandedBytes - total)
                throw new InvalidDataException("插件包声明的文件大小无效或超过总展开上限。");
            total += file.Bytes;
            PluginMetadataValidator.ValidateSha256(file.Sha256, "文件 SHA-256");
        }
        foreach (string path in seenPaths)
            UpdateInstallPathPolicy.RejectFileAncestor(path, seenPaths);
    }

    public byte[] BuildSigningBytes()
    {
        var bytes = new ArrayBufferWriter<byte>();
        bytes.Write(PluginCrypto.StrictUtf8.GetBytes(DomainTag));
        using var writer = new Utf8JsonWriter(bytes, new JsonWriterOptions { Indented = true, NewLine = "\n" });
        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", SchemaVersion);
        writer.WriteString("keyId", KeyId);
        PluginMetadataValidator.WriteCommonFields(writer, Id, Name, Summary, Version, MinAppVersion, MaxAppVersion,
            Category, License, LicenseUrl, SourceOfferUrl, RiskLevel, RiskWarnings, Capabilities);
        if (Author is not null) writer.WriteString("author", Author);
        if (Entry is not null) writer.WriteString("entry", Entry);
        if (ProbeArgs is not null)
        {
            writer.WriteStartArray("probeArgs");
            foreach (string arg in ProbeArgs) writer.WriteStringValue(arg);
            writer.WriteEndArray();
        }
        if (ProbeTimeoutMs is int probeTimeoutMs) writer.WriteNumber("probeTimeoutMs", probeTimeoutMs);
        writer.WriteStartArray("files");
        foreach (var file in Files)
        {
            writer.WriteStartObject();
            writer.WriteString("path", file.Path);
            writer.WriteNumber("bytes", file.Bytes);
            writer.WriteString("sha256", file.Sha256);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteString("signatureAlgorithm", SignatureAlgorithm);
        writer.WriteEndObject();
        writer.Flush();
        return bytes.WrittenSpan.ToArray();
    }

    public bool VerifySignature(string publicKeyPem) => PluginCrypto.Verify(BuildSigningBytes, ValidateForSigning, Signature, publicKeyPem);

    public PluginPackageManifest Sign(string privateKeyPem)
    {
        ValidateForSigning();
        return this with { Signature = PluginCrypto.Sign(BuildSigningBytes(), privateKeyPem) };
    }
}

public sealed record InstalledPluginInfo(
    PluginPackageManifest Manifest,
    bool Enabled,
    bool IntegrityVerified,
    string? IntegrityError,
    string? AcceptedRiskVersion,
    bool IsOfficial = true,
    string DirectoryName = "",
    string State = PluginStates.Disabled,
    string ReasonCode = PluginReasonCodes.Ready,
    PluginDiagnostic? Diagnostic = null);

public sealed record PluginCapabilitySummary(
    string Id,
    string Version,
    bool Enabled,
    string RiskLevel,
    string[] Capabilities,
    string Source = "official");

internal static class PluginCrypto
{
    private const DSASignatureFormat SignatureFormat = DSASignatureFormat.IeeeP1363FixedFieldConcatenation;
    internal static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    internal static readonly JsonSerializerOptions ReadOptions = new()
    {
        AllowDuplicateProperties = false,
        MaxDepth = 8,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static bool Verify(Func<byte[]> buildPayload, Action validate, string signatureBase64, string publicKeyPem)
    {
        try
        {
            validate();
            Span<byte> signature = stackalloc byte[64];
            if (string.IsNullOrEmpty(signatureBase64) ||
                !Convert.TryFromBase64String(signatureBase64, signature, out int length) ||
                length != signature.Length)
                return false;

            using ECDsa ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(publicKeyPem);
            return IsP256(ecdsa) && ecdsa.VerifyData(buildPayload(), signature, HashAlgorithmName.SHA256, SignatureFormat);
        }
        catch (Exception error) when (error is ArgumentException or CryptographicException or InvalidDataException)
        {
            return false;
        }
    }

    internal static string Sign(byte[] payload, string privateKeyPem)
    {
        using ECDsa ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(privateKeyPem);
        if (!IsP256(ecdsa))
            throw new CryptographicException("插件签名必须使用 ECDSA P-256 密钥。");
        return Convert.ToBase64String(ecdsa.SignData(payload, HashAlgorithmName.SHA256, SignatureFormat));
    }

    private static bool IsP256(ECDsa key) => key.KeySize == 256 &&
        key.ExportParameters(includePrivateParameters: false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value;
}

public static class PluginMetadataValidator
{
    private static readonly Regex PluginIdPattern = new(@"\A[a-z0-9][a-z0-9-]{1,47}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex CapabilityPattern = new(@"\A[a-z0-9][a-z0-9._-]{1,63}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex KeyIdPattern = new(@"\A[a-z0-9][a-z0-9._-]{1,31}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly HashSet<string> ReservedIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "co-worker", "co-trace", "co-emu", "llama", "ffmpeg", "webp", "student", "plugins", "data", "models",
        "con", "prn", "aux", "nul"
    };

    public static bool IsValidPluginId(string? id)
    {
        if (string.IsNullOrEmpty(id) || !PluginIdPattern.IsMatch(id) || id.EndsWith('-') || id.Contains("--", StringComparison.Ordinal))
            return false;
        if (ReservedIds.Contains(id))
            return false;
        if (id.Length == 4 && (id.StartsWith("com", StringComparison.Ordinal) || id.StartsWith("lpt", StringComparison.Ordinal)) && char.IsAsciiDigit(id[3]))
            return false;
        return true;
    }

    internal static void ValidateKeyId(string? keyId)
    {
        if (string.IsNullOrEmpty(keyId) || !KeyIdPattern.IsMatch(keyId))
            throw new InvalidDataException("签名密钥标识无效。");
    }

    internal static void ValidateUtcTimestamp(string? value, string label)
    {
        if (string.IsNullOrEmpty(value) ||
            (!value.EndsWith('Z') && !value.EndsWith("+00:00", StringComparison.Ordinal)) ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new InvalidDataException($"{label}必须是有效的 UTC 时间。");
    }

    internal static void ValidateStrictText(string? value, int maxLength, string label, bool allowEmpty = false)
    {
        if (value is null || (!allowEmpty && string.IsNullOrWhiteSpace(value)) || value.Length > maxLength)
            throw new InvalidDataException($"插件{label}为空或超过长度上限。");
        if (value.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            throw new InvalidDataException($"插件{label}包含控制字符。");
        try { _ = PluginCrypto.StrictUtf8.GetByteCount(value); }
        catch (EncoderFallbackException error) { throw new InvalidDataException($"插件{label}包含无效 Unicode 文本。", error); }
    }

    internal static void ValidateSha256(string? value, string label)
    {
        if (value is not { Length: 64 } || !value.All(char.IsAsciiHexDigit))
            throw new InvalidDataException($"插件{label}必须是 64 位十六进制字符串。");
    }

    public static void ValidateCommonMetadata(
        string id, string name, string summary, string version, string minAppVersion, string? maxAppVersion,
        string category, string license, string? licenseUrl, string? sourceOfferUrl,
        string riskLevel, IReadOnlyList<string> riskWarnings, IReadOnlyList<string> capabilities,
        bool allowRelaxedLocal = false)
    {
        if (!IsValidPluginId(id))
            throw new InvalidDataException("插件 ID 无效或使用了保留名称：" + id);
        ValidateStrictText(name, 120, "名称");
        ValidateStrictText(summary, 600, "简介", allowEmpty: allowRelaxedLocal);
        if (!AppSemanticVersion.TryParse(version, out _))
            throw new InvalidDataException("插件版本号不是合法的 SemVer：" + version);
        if (!AppSemanticVersion.TryParse(minAppVersion, out var minVersion))
            throw new InvalidDataException("插件最低兼容版本无效：" + minAppVersion);
        if (maxAppVersion is not null)
        {
            if (!AppSemanticVersion.TryParse(maxAppVersion, out var maxVersion) || minVersion.CompareTo(maxVersion) > 0)
                throw new InvalidDataException("插件最高兼容版本无效或低于最低兼容版本。");
        }
        if (!PluginCategories.IsValid(category))
            throw new InvalidDataException("插件分类不受支持：" + category);
        ValidateStrictText(license, 120, "许可证名称", allowEmpty: allowRelaxedLocal);
        if (licenseUrl is not null && !AppUpdateManifest.TryGetHttpsUri(licenseUrl, out _))
            throw new InvalidDataException("许可证链接必须是有效 HTTPS 地址。");
        if (sourceOfferUrl is not null && !AppUpdateManifest.TryGetHttpsUri(sourceOfferUrl, out _))
            throw new InvalidDataException("源码链接必须是有效 HTTPS 地址。");
        if (!PluginRiskLevels.IsValid(riskLevel))
            throw new InvalidDataException("插件风险等级不受支持：" + riskLevel);
        if (riskWarnings is null || riskWarnings.Count > 16)
            throw new InvalidDataException("插件风险说明数量无效。");
        if (PluginRiskLevels.RequiresRiskConsent(riskLevel) && riskWarnings.Count == 0)
            throw new InvalidDataException("高敏或实验性插件必须声明至少一条风险说明。");
        foreach (string warning in riskWarnings)
            ValidateStrictText(warning, 400, "风险说明");
        if (capabilities is null || capabilities.Count > 32)
            throw new InvalidDataException("插件能力声明数量无效。");
        var capSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (string cap in capabilities)
        {
            if (string.IsNullOrEmpty(cap) || !CapabilityPattern.IsMatch(cap) || !capSet.Add(cap))
                throw new InvalidDataException("插件能力标识无效或重复：" + cap);
        }
    }

    public static void ValidateCatalogEntry(PluginCatalogEntry entry)
    {
        ValidateCommonMetadata(entry.Id, entry.Name, entry.Summary, entry.Version, entry.MinAppVersion, entry.MaxAppVersion,
            entry.Category, entry.License, entry.LicenseUrl, entry.SourceOfferUrl, entry.RiskLevel, entry.RiskWarnings, entry.Capabilities);
        if (entry.Package is null || !AppUpdateManifest.TryGetHttpsUri(entry.Package.Url, out _) ||
            entry.Package.Bytes <= 0 || entry.Package.Bytes > PluginPackageManifest.MaxArchiveBytes)
            throw new InvalidDataException("插件安装包 HTTPS 地址或体积无效。");
        ValidateSha256(entry.Package.Sha256, "安装包 SHA-256");
    }

    public static void AssertCatalogMatchesPackage(PluginCatalogEntry catalog, PluginPackageManifest package)
    {
        if (!string.Equals(catalog.Id, package.Id, StringComparison.Ordinal) ||
            !string.Equals(catalog.Name, package.Name, StringComparison.Ordinal) ||
            !string.Equals(catalog.Summary, package.Summary, StringComparison.Ordinal) ||
            !string.Equals(catalog.Version, package.Version, StringComparison.Ordinal) ||
            !string.Equals(catalog.MinAppVersion, package.MinAppVersion, StringComparison.Ordinal) ||
            !string.Equals(catalog.MaxAppVersion, package.MaxAppVersion, StringComparison.Ordinal) ||
            !string.Equals(catalog.Category, package.Category, StringComparison.Ordinal) ||
            !string.Equals(catalog.License, package.License, StringComparison.Ordinal) ||
            !string.Equals(catalog.LicenseUrl, package.LicenseUrl, StringComparison.Ordinal) ||
            !string.Equals(catalog.SourceOfferUrl, package.SourceOfferUrl, StringComparison.Ordinal) ||
            !string.Equals(catalog.RiskLevel, package.RiskLevel, StringComparison.Ordinal) ||
            !catalog.RiskWarnings.SequenceEqual(package.RiskWarnings, StringComparer.Ordinal) ||
            !catalog.Capabilities.SequenceEqual(package.Capabilities, StringComparer.Ordinal))
            throw new InvalidDataException("插件包内签名元数据与插件目录不一致，已拒绝安装。");
    }

    public static bool IsCompatibleWithApp(string minAppVersion, string? maxAppVersion, string? currentAppVersion = null)
    {
        var current = AppSemanticVersion.Parse(currentAppVersion ?? AppUpdateService.CurrentVersion);
        var min = AppSemanticVersion.Parse(minAppVersion);
        if (current.CompareTo(min) < 0)
            return false;
        if (maxAppVersion is not null && current.CompareTo(AppSemanticVersion.Parse(maxAppVersion)) > 0)
            return false;
        return true;
    }

    internal static void WriteCommonFields(
        Utf8JsonWriter writer, string id, string name, string summary, string version, string minAppVersion,
        string? maxAppVersion, string category, string license, string? licenseUrl, string? sourceOfferUrl,
        string riskLevel, IReadOnlyList<string> riskWarnings, IReadOnlyList<string> capabilities)
    {
        writer.WriteString("id", id);
        writer.WriteString("name", name);
        writer.WriteString("summary", summary);
        writer.WriteString("version", version);
        writer.WriteString("minAppVersion", minAppVersion);
        if (maxAppVersion is not null) writer.WriteString("maxAppVersion", maxAppVersion);
        writer.WriteString("category", category);
        writer.WriteString("license", license);
        if (licenseUrl is not null) writer.WriteString("licenseUrl", licenseUrl);
        if (sourceOfferUrl is not null) writer.WriteString("sourceOfferUrl", sourceOfferUrl);
        writer.WriteString("riskLevel", riskLevel);
        writer.WriteStartArray("riskWarnings");
        foreach (string warning in riskWarnings) writer.WriteStringValue(warning);
        writer.WriteEndArray();
        writer.WriteStartArray("capabilities");
        foreach (string cap in capabilities) writer.WriteStringValue(cap);
        writer.WriteEndArray();
    }
}
