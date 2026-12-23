using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed record AppUpdateManifest
{
    public const string SupportedSignatureAlgorithm = "ECDSA-P256-SHA256";
    private const int MaxStagedVersionLength = 200;
    private const DSASignatureFormat SignatureFormat = DSASignatureFormat.IeeeP1363FixedFieldConcatenation;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions ReadOptions = new() { AllowDuplicateProperties = false, MaxDepth = 8 };

    [JsonPropertyName("schemaVersion"), JsonRequired]
    public int SchemaVersion { get; init; } = 1;

    [JsonPropertyName("version"), JsonRequired]
    public string Version { get; init; } = "";

    [JsonPropertyName("publishedAtUtc"), JsonRequired]
    public string PublishedAtUtc { get; init; } = "";

    [JsonPropertyName("notes"), JsonRequired]
    public string Notes { get; init; } = "";

    [JsonPropertyName("releasePageUrl"), JsonRequired]
    public string ReleasePageUrl { get; init; } = "";

    [JsonPropertyName("minSupportedVersion")]
    public string? MinSupportedVersion { get; init; }

    [JsonPropertyName("patchPackage")]
    public AppUpdatePackage? PatchPackage { get; init; }

    [JsonPropertyName("fullPackage")]
    public AppUpdatePackage? FullPackage { get; init; }

    [JsonPropertyName("removedFiles"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RemovedFiles
    {
        get;
        init => field = value is null ? null : Array.AsReadOnly(value.ToArray());
    }

    [JsonPropertyName("allowedToolUpdates"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AllowedToolUpdates
    {
        get;
        init => field = value is null ? null : Array.AsReadOnly(value.ToArray());
    }

    [JsonPropertyName("signatureAlgorithm"), JsonRequired]
    public string SignatureAlgorithm { get; init; } = SupportedSignatureAlgorithm;

    [JsonPropertyName("signature"), JsonRequired]
    public string Signature { get; init; } = "";

    public static AppUpdateManifest Parse(ReadOnlyMemory<byte> utf8Json)
    {
        AppUpdateManifest value = JsonSerializer.Deserialize<AppUpdateManifest>(utf8Json.Span, ReadOptions)
            ?? throw new JsonException("更新清单 JSON 为空。");
        value.Validate();
        return value;
    }

    public void Validate()
    {
        if (SchemaVersion != 1 || SignatureAlgorithm != SupportedSignatureAlgorithm)
            throw new InvalidDataException("更新清单的格式版本或签名算法不受支持。");
        if (Version is null || Version.Length > MaxStagedVersionLength || !AppSemanticVersion.TryParse(Version, out var release))
            throw new InvalidDataException("更新清单包含无效的版本号。");
        if (!string.IsNullOrEmpty(MinSupportedVersion))
        {
            if (!AppSemanticVersion.TryParse(MinSupportedVersion, out var minimum))
                throw new InvalidDataException("更新清单包含无效的最低兼容版本号。");
            if (FullPackage is null && minimum.CompareTo(release) >= 0)
                throw new InvalidDataException("仅提供补丁包的清单要求最低兼容版本低于发布版本。");
        }
        if (string.IsNullOrEmpty(PublishedAtUtc) ||
            (!PublishedAtUtc.EndsWith('Z') && !PublishedAtUtc.EndsWith("+00:00", StringComparison.Ordinal)) ||
            !DateTimeOffset.TryParse(PublishedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new InvalidDataException("更新清单的发布时间必须是 UTC 日期和时间。");
        if (!TryGetHttpsUri(ReleasePageUrl, out _))
            throw new InvalidDataException("更新发布页必须是有效且不含凭据的 HTTPS 地址。");
        if (Notes is null || PatchPackage is null && FullPackage is null)
            throw new InvalidDataException("更新清单缺少更新说明字段或安装包。");

        ValidateText(Notes);
        ValidatePackage(PatchPackage);
        ValidatePackage(FullPackage);
        ValidateRemovedFiles(UpdateInstallPathPolicy.NormalizeTools(AllowedToolUpdates));
    }

    // The schema 1 signing format is JSON with this fixed field order, LF indentation,
    // and no signature property. Omit null extension fields for compatibility with existing signatures.
    public byte[] BuildCanonicalPayload()
    {
        var bytes = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(bytes, new JsonWriterOptions { Indented = true, NewLine = "\n" });
        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", SchemaVersion);
        writer.WriteString("version", Version);
        writer.WriteString("publishedAtUtc", PublishedAtUtc);
        writer.WriteString("minSupportedVersion", MinSupportedVersion);
        writer.WriteString("releasePageUrl", ReleasePageUrl);
        writer.WriteString("notes", Notes);
        WritePackage(writer, "patchPackage", PatchPackage);
        WritePackage(writer, "fullPackage", FullPackage);
        WriteOptionalArray(writer, "removedFiles", RemovedFiles);
        WriteOptionalArray(writer, "allowedToolUpdates", AllowedToolUpdates);
        writer.WriteString("signatureAlgorithm", SignatureAlgorithm);
        writer.WriteEndObject();
        writer.Flush();
        return bytes.WrittenSpan.ToArray();
    }

    public bool VerifySignature(string publicKeyPem)
    {
        try
        {
            Validate();
            Span<byte> signature = stackalloc byte[64];
            if (string.IsNullOrEmpty(Signature) || !Convert.TryFromBase64String(Signature, signature, out int length) || length != signature.Length)
                return false;

            using ECDsa ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(publicKeyPem);
            return IsP256(ecdsa) && ecdsa.VerifyData(BuildCanonicalPayload(), signature, HashAlgorithmName.SHA256, SignatureFormat);
        }
        catch (Exception error) when (error is ArgumentException or CryptographicException or InvalidDataException)
        {
            return false;
        }
    }

    public AppUpdateManifest Sign(string privateKeyPem)
    {
        Validate();
        using ECDsa ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(privateKeyPem);
        if (!IsP256(ecdsa))
            throw new CryptographicException("更新签名必须使用 ECDSA P-256 密钥。");
        return this with
        {
            Signature = Convert.ToBase64String(ecdsa.SignData(BuildCanonicalPayload(), HashAlgorithmName.SHA256, SignatureFormat)),
        };
    }

    internal static bool TryGetHttpsUri(string? value, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (value is null || !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            value.Contains('\\') || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var parsed) || !parsed.IsWellFormedOriginalString() ||
            parsed.Host.Length == 0 || parsed.UserInfo.Length > 0)
            return false;

        ReadOnlySpan<char> authority = value.AsSpan("https://".Length);
        int end = authority.IndexOfAny('/', '?', '#');
        if ((end < 0 ? authority : authority[..end]).Contains('@'))
            return false;
        uri = parsed;
        return true;
    }

    private static bool IsP256(ECDsa key) => key.KeySize == 256 &&
        key.ExportParameters(includePrivateParameters: false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value;

    private static void ValidatePackage(AppUpdatePackage? package)
    {
        if (package is null)
            return;
        if (string.IsNullOrWhiteSpace(package.FileName) || package.FileName.Length <= 4 ||
            !package.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            package.FileName.Any(c => char.IsControl(c) || "<>:\"|?*/\\".Contains(c)) ||
            !TryGetHttpsUri(package.Url, out _) || package.Size <= 0 ||
            package.Sha256 is not { Length: 64 } || !package.Sha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("更新清单中的安装包文件名、HTTPS 地址、大小或 SHA-256 无效。");

        ValidateText(package.FileName);
    }

    private static void ValidateText(string value)
    {
        try { _ = StrictUtf8.GetByteCount(value); }
        catch (EncoderFallbackException error)
        {
            throw new InvalidDataException("更新清单包含无效的 Unicode 文本。", error);
        }
    }

    private void ValidateRemovedFiles(IReadOnlyList<string> allowedTools)
    {
        if (RemovedFiles is null)
            return;
        if (RemovedFiles.Count > UpdateInstallPathPolicy.MaxDeletions)
            throw new InvalidDataException("更新清单中的待删除文件超过数量上限。");

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in RemovedFiles)
        {
            UpdateInstallPathPolicy.ValidateDeletion(path, allowedTools);
            ValidateText(path);
            if (!paths.Add(path))
                throw new InvalidDataException("更新清单重复列出同一待删除文件：" + path);
        }
        foreach (string path in paths)
            UpdateInstallPathPolicy.RejectFileAncestor(path, paths);
        UpdateInstallPathPolicy.ValidateTraceTriplet(paths);
        UpdateInstallPathPolicy.ValidateEmuSet(paths);
    }

    private static void WriteOptionalArray(Utf8JsonWriter writer, string name, IReadOnlyList<string>? values)
    {
        if (values is null)
            return;
        writer.WriteStartArray(name);
        foreach (string value in values)
            writer.WriteStringValue(value);
        writer.WriteEndArray();
    }

    private static void WritePackage(Utf8JsonWriter writer, string name, AppUpdatePackage? package)
    {
        if (package is null)
        {
            writer.WriteNull(name);
            return;
        }
        writer.WriteStartObject(name);
        writer.WriteString("fileName", package.FileName);
        writer.WriteString("url", package.Url);
        writer.WriteNumber("size", package.Size);
        writer.WriteString("sha256", package.Sha256);
        writer.WriteEndObject();
    }
}
