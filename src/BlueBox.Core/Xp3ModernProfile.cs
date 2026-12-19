using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

[JsonConverter(typeof(JsonStringEnumConverter<Xp3ModernKind>))]
internal enum Xp3ModernKind
{
    Unknown, HxCrypt, HxCryptLite, SenrenCxCrypt, CabbageCxCrypt, NanaCxCrypt, RiddleCxCrypt, YuzuCrypt
}

internal sealed record Xp3IndexKey(byte[] Key1, byte[] Key2);

internal sealed record Xp3ModernParameters
{
    public Xp3ModernKind Kind { get; init; }
    public required string[] Titles { get; init; }
    public int Mask { get; init; }
    public int Offset { get; init; }
    public byte[] Leaves { get; init; } = [];
    public byte[] Pairs { get; init; } = [];
    public byte[] Singles { get; init; } = [];
    public byte[] Table { get; init; } = [];
    public bool ObfuscatedIndex { get; init; }
    public bool StartupTjsNotEncrypted { get; init; }
    public byte[]? IndexKey1 { get; init; }
    public byte[]? IndexKey2 { get; init; }
    public Dictionary<string, Xp3IndexKey>? IndexKeys { get; init; }
    public ulong FilterKey { get; init; }
    public int RandomType { get; init; }
    public string? NamesFile { get; init; }
    public byte[]? HeaderKey { get; init; }
    public long HeaderSplitPosition { get; init; }
    public bool FileCryptFlag { get; init; }
    public uint RandomSeed { get; init; }
    public uint[]? NameListKey { get; init; }
    public uint Key1 { get; init; }
    public uint Key2 { get; init; }
}

// Offset is the first segment's physical position. Decrypt operates on the complete
// logical payload with packed segments already expanded and a logical start of zero.
internal readonly record struct Xp3EntryContext(string Name, string StoredName, uint Hash, long Length, long Offset,
    ulong? Id = null, ulong? Key = null, bool Protected = false, int SegmentCount = 1);

internal sealed class Xp3ModernProfile : IXp3PayloadProfile
{
    internal Xp3ModernParameters Parameters { get; }
    internal Xp3ModernKind Kind => Parameters.Kind;
    internal string Fingerprint { get; }
    public string Label => $"XP3 {Kind}（{Parameters.Titles[0]}）";

    internal uint IndexTag => Kind switch
    {
        Xp3ModernKind.HxCrypt => 0x34767848, // Hxv4
        Xp3ModernKind.SenrenCxCrypt => 0x3a6e6573, // sen:
        Xp3ModernKind.CabbageCxCrypt => 0x3a676263, // cbg:
        Xp3ModernKind.NanaCxCrypt => 0x3a736c64, // dls:
        Xp3ModernKind.RiddleCxCrypt => 0x3a7a7579, // yuz:
        _ => 0
    };

    internal bool MatchesIndexTag(uint tag) => tag == IndexTag ||
        (tag == 0x3a7a7579 && Kind == Xp3ModernKind.NanaCxCrypt);

    private Xp3ModernProfile(Xp3ModernParameters parameters)
    {
        Parameters = parameters;
        Fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            parameters with { Titles = [] }, JsonOptions)));
    }

    public void Transform(byte[] bytes, uint hash, CancellationToken token) =>
        Decrypt(bytes, new("", "", hash, bytes.Length, 0, Protected: true), token);

    public void Decrypt(byte[] bytes, Xp3EntryContext entry, CancellationToken token)
    {
        if (Parameters.StartupTjsNotEncrypted && entry.Name.Equals("startup.tjs", StringComparison.OrdinalIgnoreCase))
            return;
        if (Kind is Xp3ModernKind.HxCrypt or Xp3ModernKind.HxCryptLite)
            Xp3HxPayload.Decrypt(Parameters, entry, bytes, token);
        else
            Xp3Yuzu.Decrypt(Parameters, entry, bytes, token);
    }

    internal static readonly JsonSerializerOptions JsonOptions = new(DataJson.Options)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    internal static Xp3ModernProfile? Create(Xp3ModernParameters? parameters)
    {
        if (parameters == null || parameters.Kind is <= Xp3ModernKind.Unknown or > Xp3ModernKind.YuzuCrypt ||
            parameters.Titles is not { Length: > 0 and <= 64 } ||
            parameters.Titles.Any(title => title == null || !Xp3CxCatalog.ValidTitle(title)))
            return null;

        if (parameters.Kind != Xp3ModernKind.YuzuCrypt && (parameters.Mask < 0 || parameters.Offset < 0 ||
            parameters.Table == null || (parameters.Table.Length != 4096 &&
                !(parameters.Kind == Xp3ModernKind.HxCryptLite && parameters.Table.Length == 12288)) ||
            !Xp3CxCatalog.IsPermutation(parameters.Leaves, 3) || !Xp3CxCatalog.IsPermutation(parameters.Pairs, 6) ||
            !Xp3CxCatalog.IsPermutation(parameters.Singles, 8)))
            return null;

        if (parameters.Kind is Xp3ModernKind.NanaCxCrypt or Xp3ModernKind.RiddleCxCrypt &&
            parameters.NameListKey is not { Length: 6 })
            return null;

        if (parameters.Kind == Xp3ModernKind.HxCryptLite && parameters.HeaderKey is { Length: < 8 or > 64 })
            return null;

        if (parameters.Kind != Xp3ModernKind.HxCrypt) return new(parameters);

        var indexes = new Dictionary<string, Xp3IndexKey>(StringComparer.OrdinalIgnoreCase);
        if (parameters.IndexKeys is { } source)
        {
            if (source.Count > 128) return null;
            foreach (var (name, key) in source.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!IsLeaf(name) || key?.Key1 is not { Length: 32 } || key.Key2 is not { Length: 16 } ||
                    !indexes.TryAdd(name.ToLowerInvariant(), key)) return null;
            }
        }
        if ((parameters.NamesFile != null && !IsLeaf(parameters.NamesFile)) ||
            (parameters.IndexKey1 != null || parameters.IndexKey2 != null
                ? parameters.IndexKey1 is not { Length: 32 } || parameters.IndexKey2 is not { Length: 16 }
                : indexes.Count == 0))
            return null;

        return new(parameters with { IndexKeys = indexes.Count == 0 ? null : indexes });
    }

    private static bool IsLeaf(string value) =>
        value.Length is > 0 and <= 255 && value is not ("." or "..") &&
        !value.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|') &&
        value[^1] is not (' ' or '.');

    internal static readonly Lazy<Xp3ModernProfile[]> Catalog = new(() =>
    {
        using var stream = typeof(Xp3ModernProfile).Assembly.GetManifestResourceStream("BlueBox.Xp3Modern")
            ?? throw new InvalidDataException("缺少内置 XP3 现代配置目录。");
        var parameters = JsonSerializer.Deserialize<Xp3ModernParameters[]>(stream, JsonOptions)
            ?? throw new InvalidDataException("内置 XP3 现代配置目录无效。");
        return parameters.Select(row => Create(row) ?? throw new InvalidDataException("内置 XP3 现代配置记录无效。")).ToArray();
    });
}
