using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

internal static partial class AgentFormatDb
{
    private const int MaxCatalogBytes = 8 * 1024 * 1024;
    private const int MaxCachedCatalogs = 16;

    internal static readonly string[] ValidKinds =
    [
        "archive", "image", "audio", "script", "video", "model", "wrapper", "configuration", "protected", "program"
    ];

    internal static readonly string[] ValidCapabilities =
    [
        "extract", "decode", "convert", "parse-text", "restore-script", "inspect-only"
    ];

    private const string ExtensionIsNotProofNote =
        "扩展名或列表命中仅说明存在已知读取器，不证明当前发行版或加密变体可读；必须结合 inspect、scan 或 probe 实测。";

    private static readonly HashSet<string> NativeKeyedSchemes = new(StringComparer.Ordinal)
    {
        "kif", "pack/qlie", "rpa", "rgssad", "ypf", "nsa", "ns2"
    };

    private static readonly object CatalogCacheGate = new();
    private static readonly Dictionary<string, CatalogVerificationIndex> CatalogCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> CatalogCacheOrder = new();

    internal sealed record FormatCapabilities(
        bool ReadOnly,
        bool Repack,
        bool Extract,
        bool Decode,
        bool Convert,
        bool ParseText,
        bool RestoreScript,
        bool InspectOnly,
        string Recognition,
        string Encryption,
        string Verification);

    private sealed record FormatProjection(
        string Id,
        string Name,
        string Kind,
        string[] EngineIds,
        string[] Extensions,
        PublicSignature[] Signatures,
        string[] Operations,
        string? Notes,
        string? DecodeFormat,
        FormatCapabilities Capabilities);

    internal sealed class CatalogVerificationIndex
    {
        internal static readonly CatalogVerificationIndex Empty = new(
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));

        private readonly Dictionary<string, string?> byOwnerAndTag;
        private readonly Dictionary<string, string?> byOwner;
        private readonly Dictionary<string, string?> byUniqueTag;

        internal CatalogVerificationIndex(
            Dictionary<string, string?> byOwnerAndTag,
            Dictionary<string, string?> byOwner,
            Dictionary<string, string?> byUniqueTag)
        {
            this.byOwnerAndTag = byOwnerAndTag;
            this.byOwner = byOwner;
            this.byUniqueTag = byUniqueTag;
        }

        internal bool TryOwnerAndTag(string owner, string tag, out string verification)
        {
            if (byOwnerAndTag.TryGetValue(owner + "\0" + tag, out var value) && value != null)
            {
                verification = value;
                return true;
            }
            verification = "";
            return false;
        }

        internal bool TryOwner(string owner, out string verification)
        {
            if (byOwner.TryGetValue(owner, out var value) && value != null)
            {
                verification = value;
                return true;
            }
            verification = "";
            return false;
        }

        internal bool TryUniqueTag(string tag, out string verification)
        {
            if (byUniqueTag.TryGetValue(tag, out var value) && value != null)
            {
                verification = value;
                return true;
            }
            verification = "";
            return false;
        }
    }

    internal static string NormalizeKind(string value)
    {
        string normalized = value.Trim().ToLowerInvariant();
        if (Array.IndexOf(ValidKinds, normalized) < 0)
            throw new ArgumentException("--kind 需要有效的格式类别：" + string.Join(", ", ValidKinds) + "。");
        return normalized;
    }

    internal static string NormalizeCapability(string value)
    {
        string normalized = value.Trim().ToLowerInvariant();
        if (Array.IndexOf(ValidCapabilities, normalized) < 0)
            throw new ArgumentException("--capability 需要有效的能力名称：" + string.Join(", ", ValidCapabilities) + "。");
        return normalized;
    }

    private static FormatProjection[] ProjectFormats(string portableRoot)
    {
        var index = LoadVerificationIndex(portableRoot);
        var formats = Formats.Value;
        var projected = new FormatProjection[formats.Length];
        for (int i = 0; i < formats.Length; i++)
        {
            var row = formats[i];
            projected[i] = new FormatProjection(
                row.Id, row.Name, row.Kind, row.EngineIds, row.Extensions,
                row.Signatures, row.Operations, row.Notes, row.DecodeFormat,
                BuildCapabilities(row, index));
        }
        return projected;
    }

    private static FormatCapabilities BuildCapabilities(FormatInfo row, CatalogVerificationIndex index)
    {
        bool extract = row.Operations.Contains("extract", StringComparer.Ordinal);
        bool decode = row.DecodeFormat != null || row.Operations.Contains("decode", StringComparer.Ordinal);
        bool convert = row.Operations.Contains("convert", StringComparer.Ordinal);
        bool parseText = row.Operations.Contains("parse-text", StringComparer.Ordinal);
        bool restoreScript = row.Operations.Contains("restore-script", StringComparer.Ordinal);
        bool inspectOnly = !(extract || decode || convert || parseText || restoreScript);
        string recognition = row.Signatures.Length > 0 ? "signature" : "extension-or-structure";
        string encryption = row.Kind == "protected" && !extract ? "protected-no-native-read"
            : row.Id == "xp3" ? "profile-or-sandbox"
            : inspectOnly ? "inspect-only"
            : NativeKeyedSchemes.Contains(row.Id) ? "native-keyed-scheme"
            : "native-reader-verify-edition";
        string verification = ResolveVerification(row, index);
        return new FormatCapabilities(
            ReadOnly: true,
            Repack: false,
            Extract: extract,
            Decode: decode,
            Convert: convert,
            ParseText: parseText,
            RestoreScript: restoreScript,
            InspectOnly: inspectOnly,
            Recognition: recognition,
            Encryption: encryption,
            Verification: verification);
    }

    private static string ResolveVerification(FormatInfo row, CatalogVerificationIndex index)
    {
        if (row.IsBuiltinPrimary) return "builtin-core";
        if (row.CatalogOwner != null)
        {
            if (row.CatalogTag != null && index.TryOwnerAndTag(row.CatalogOwner, row.CatalogTag, out var exact))
                return exact;
            if (!string.IsNullOrEmpty(row.Name) && index.TryOwnerAndTag(row.CatalogOwner, row.Name, out var byName))
                return byName;
            if (index.TryOwner(row.CatalogOwner, out var byOwner))
                return byOwner;
        }
        if (row.CatalogTag != null && index.TryUniqueTag(row.CatalogTag, out var byTag))
            return byTag;
        if (!string.IsNullOrEmpty(row.Name) && index.TryUniqueTag(row.Name, out var byDisplay))
            return byDisplay;
        return "registered-only";
    }

    private static bool MatchesCapability(FormatCapabilities caps, string capability) => capability switch
    {
        "extract" => caps.Extract,
        "decode" => caps.Decode,
        "convert" => caps.Convert,
        "parse-text" => caps.ParseText,
        "restore-script" => caps.RestoreScript,
        "inspect-only" => caps.InspectOnly,
        _ => false
    };

    private static object BuildLocalEngineCapabilities(LocalEngineRecord row) => new
    {
        ReadOnly = true,
        Repack = false,
        Kind = "unspecified",
        Extract = row.ExecutionKind is "reader-route" or "declarative-archive",
        AiRecipeOnly = row.ExecutionKind == "ai-recipe",
        Recognition = !string.IsNullOrEmpty(row.MagicHex) ? "signature" : "extension-only",
        Verification = row.ExecutionKind == "ai-recipe" ? "local-ai-recipe" : "local-confirmed"
    };

    private static bool MatchesLocalEngineCapability(LocalEngineRecord row, string? capability) => capability switch
    {
        null => true,
        "extract" => row.ExecutionKind is "reader-route" or "declarative-archive",
        "inspect-only" => row.ExecutionKind == "ai-recipe",
        _ => false
    };

    private static object BuildMatrixSummary(IReadOnlyList<FormatProjection> rows, string scope)
    {
        int extract = 0, decode = 0, convert = 0, parseText = 0, restoreScript = 0, inspectOnly = 0;
        int signature = 0, extensionOrStructure = 0;
        var byEncryption = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["inspect-only"] = 0,
            ["native-keyed-scheme"] = 0,
            ["native-reader-verify-edition"] = 0,
            ["profile-or-sandbox"] = 0,
            ["protected-no-native-read"] = 0
        };
        var byVerification = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["builtin-core"] = 0,
            ["registered-only"] = 0,
            ["unverified-catalog"] = 0,
            ["verified-partial"] = 0
        };
        foreach (var row in rows)
        {
            var c = row.Capabilities;
            if (c.Extract) extract++;
            if (c.Decode) decode++;
            if (c.Convert) convert++;
            if (c.ParseText) parseText++;
            if (c.RestoreScript) restoreScript++;
            if (c.InspectOnly) inspectOnly++;
            if (c.Recognition == "signature") signature++;
            else extensionOrStructure++;
            byEncryption[c.Encryption] = byEncryption.GetValueOrDefault(c.Encryption) + 1;
            byVerification[c.Verification] = byVerification.GetValueOrDefault(c.Verification) + 1;
        }
        return new
        {
            Scope = scope,
            ReadOnly = true,
            RepackSupported = false,
            SingleSourceOfTruth = true,
            TotalFormats = rows.Count,
            ByCapability = new { Extract = extract, Decode = decode, Convert = convert, ParseText = parseText, RestoreScript = restoreScript, InspectOnly = inspectOnly },
            ByRecognition = new { Signature = signature, ExtensionOrStructure = extensionOrStructure },
            ByEncryption = byEncryption,
            ByVerification = byVerification,
            ExtensionIsNotProof = ExtensionIsNotProofNote
        };
    }

    private static string? ResolveCatalogPath(string portableRoot)
    {
        const string fileName = "格式兼容清单.json";
        if (BlindRoundPaths.Current?.Package is { } blindPackage)
        {
            try
            {
                string blindFile = SafeFiles.Child(blindPackage, fileName);
                return IsSafeRegularFile(blindFile) ? blindFile : null;
            }
            catch (Exception e) when (e is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
            {
                return null;
            }
        }
        if (!string.IsNullOrWhiteSpace(portableRoot))
        {
            try
            {
                string localFile = SafeFiles.Child(portableRoot, fileName);
                if (IsSafeRegularFile(localFile)) return localFile;
            }
            catch (Exception e) when (e is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
            {
                // Fall back to the application package directory when portableRoot is an isolated temp folder.
            }
        }
        try
        {
            string appFile = SafeFiles.Child(AppContext.BaseDirectory, fileName);
            return IsSafeRegularFile(appFile) ? appFile : null;
        }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsSafeRegularFile(string path)
    {
        if (!File.Exists(path)) return false;
        var info = new FileInfo(path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || (info.Attributes & FileAttributes.Directory) != 0)
            return false;
        for (var dir = info.Directory; dir != null; dir = dir.Parent)
        {
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
        }
        return true;
    }

    internal static CatalogVerificationIndex LoadVerificationIndex(string portableRoot)
    {
        string? path = ResolveCatalogPath(portableRoot);
        if (path == null) return CatalogVerificationIndex.Empty;
        try
        {
            string fullPath = Path.GetFullPath(path);
            if (!IsSafeRegularFile(fullPath)) return CatalogVerificationIndex.Empty;

            byte[] snapshot;
            using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var handleAttrs = File.GetAttributes(stream.SafeFileHandle);
                if ((handleAttrs & FileAttributes.ReparsePoint) != 0 || (handleAttrs & FileAttributes.Directory) != 0)
                    return CatalogVerificationIndex.Empty;
                long actualLength = stream.Length;
                if (actualLength is <= 0 or > MaxCatalogBytes)
                    return CatalogVerificationIndex.Empty;
                snapshot = new byte[(int)actualLength];
                int readTotal = 0;
                while (readTotal < snapshot.Length)
                {
                    int read = stream.Read(snapshot, readTotal, snapshot.Length - readTotal);
                    if (read == 0) return CatalogVerificationIndex.Empty;
                    readTotal += read;
                }
                if (stream.ReadByte() != -1) return CatalogVerificationIndex.Empty;
            }

            string digest = Convert.ToHexString(SHA256.HashData(snapshot));
            lock (CatalogCacheGate)
            {
                if (CatalogCache.TryGetValue(digest, out var cached))
                    return cached;
            }

            var index = ParseVerificationCatalog(snapshot);
            lock (CatalogCacheGate)
            {
                if (!CatalogCache.ContainsKey(digest))
                {
                    if (CatalogCacheOrder.Count >= MaxCachedCatalogs && CatalogCacheOrder.First is { } oldest)
                    {
                        CatalogCache.Remove(oldest.Value);
                        CatalogCacheOrder.RemoveFirst();
                    }
                    CatalogCacheOrder.AddLast(digest);
                    CatalogCache[digest] = index;
                }
            }
            return index;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidDataException or NotSupportedException)
        {
            return CatalogVerificationIndex.Empty;
        }
    }

    internal static CatalogVerificationIndex ParseVerificationCatalog(ReadOnlyMemory<byte> utf8Json)
    {
        if (utf8Json.IsEmpty) return CatalogVerificationIndex.Empty;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(utf8Json); }
        catch (JsonException) { return CatalogVerificationIndex.Empty; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return CatalogVerificationIndex.Empty;

            var byOwnerAndTag = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var byOwner = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var byUniqueTag = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            static void Merge(Dictionary<string, string?> map, string key, string value)
            {
                if (!map.TryGetValue(key, out var existing)) map[key] = value;
                else if (existing != null && !existing.Equals(value, StringComparison.Ordinal)) map[key] = null;
            }

            static string? OptionalText(JsonElement obj, string name) =>
                obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
                    ? prop.GetString()?.Trim() : null;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? supportRaw = OptionalText(item, "support");
                string? verification = supportRaw switch
                {
                    "partial" => "verified-partial",
                    "unverified" => "unverified-catalog",
                    _ => null
                };
                if (verification == null) continue;

                string? assembly = OptionalText(item, "assembly");
                string? fullName = OptionalText(item, "fullName");
                string? tag = OptionalText(item, "tag");

                string? owner = null;
                if (!string.IsNullOrEmpty(assembly) && !string.IsNullOrEmpty(fullName))
                {
                    string assemblyName = Path.GetFileNameWithoutExtension(assembly);
                    if (!string.IsNullOrEmpty(assemblyName))
                        owner = assemblyName + "|" + fullName;
                }

                if (owner != null)
                {
                    Merge(byOwner, owner, verification);
                    if (!string.IsNullOrEmpty(tag))
                        Merge(byOwnerAndTag, owner + "\0" + tag, verification);
                }
                if (!string.IsNullOrEmpty(tag))
                    Merge(byUniqueTag, tag, verification);
            }

            return new CatalogVerificationIndex(byOwnerAndTag, byOwner, byUniqueTag);
        }
    }
}
