using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal sealed class Xp3CxProfile : IXp3PayloadProfile
{
    public int Mask { get; init; }
    public int Offset { get; init; }
    public required byte[] Leaves { get; init; }
    public required byte[] Pairs { get; init; }
    public required byte[] Singles { get; init; }
    public required byte[] Table { get; init; }
    public required string[] Titles { get; init; }
    private CxExpression? expression;

    public void Transform(byte[] bytes,uint hash,CancellationToken token)
    {
        var formula=LazyInitializer.EnsureInitialized(ref expression,() => {
            if(Table.Length!=4096)throw new InvalidDataException("Cx 参数表长度异常。");
            var words=new uint[1024];
            for(int i=0;i<words.Length;i++)words[i]=BinaryPrimitives.ReadUInt32LittleEndian(Table.AsSpan(i*4));
            return new CxExpression(words,Leaves,Pairs,Singles);
        });
        var split=(int)Math.Min(bytes.Length,(hash&(uint)Mask)+(long)Offset);
        CxMappedProfile.Transform(bytes,0,split,formula.Evaluate(hash),token);
        CxMappedProfile.Transform(bytes,split,bytes.Length,formula.Evaluate(hash^(hash>>16)),token);
    }

    public string Label=>$"XP3 Cx {Mask:X}/{Offset:X}（{Titles[0]}）";

    internal static readonly Lazy<Xp3CxProfile[]> Catalog=new(()=>{
        using var stream=typeof(Xp3CxProfile).Assembly.GetManifestResourceStream("BlueBox.Xp3Cx")!;
        return JsonSerializer.Deserialize<Xp3CxProfile[]>(stream,DataJson.Options)??[];
    });
}

internal static class Xp3CxCatalog
{
    private const string JsonFile = "Xp3Cx.user.json";
    private const string FormatsFile = "Formats.dat";
    internal const int MaxJsonBytes = 2 * 1024 * 1024;
    internal const int MaxFormatsBytes = 8 * 1024 * 1024;
    internal const int MaxExternalProfiles = 1024;
    private const int MaxTitles = 64;
    private const int MaxTitleLength = 256;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal sealed record Snapshot(IXp3PayloadProfile[] Profiles, string[] Diagnostics)
    {
        private readonly Dictionary<string, IXp3PayloadProfile> verified = new(StringComparer.OrdinalIgnoreCase);

        internal IXp3PayloadProfile? Prefer(string directory, uint tag)
        {
            lock (verified) return verified.GetValueOrDefault(CacheKey(directory, tag));
        }

        internal void Remember(string directory, uint tag, IXp3PayloadProfile profile)
        {
            lock (verified)
            {
                if (verified.Count == 64) verified.Clear();
                verified[CacheKey(directory, tag)] = profile;
            }
        }

        private static string CacheKey(string directory, uint tag) => $"{tag:X8}|{directory}";
    }
    internal sealed record SourceProfiles(List<IXp3PayloadProfile> Profiles, int Rejected)
    {
        internal int SourceRows { get; init; }
        internal int SourceClasses { get; init; }
        internal int UnknownRows { get; init; }
    }
    internal sealed record Counts(string Directory, int Loaded, int BuiltIn, int External, int Diagnostics);

    private static readonly IEqualityComparer<IXp3PayloadProfile> Equivalent =
        EqualityComparer<IXp3PayloadProfile>.Create(HaveSameParameters, ParameterHash);

    internal static Snapshot Load(CancellationToken token = default) =>
        Load(Path.Combine(BlindRoundPaths.DefaultState, "Data", "profiles"), token);

    internal static Counts PublicCounts(string portableRoot)
    {
        const string directory = "Data/profiles";
        int builtIn = Xp3NekoProfile.Profiles.Value.Length;
        var snapshot = Load(SafeFiles.Child(portableRoot, directory), default, portableRoot);
        return new(directory, snapshot.Profiles.Length, builtIn, snapshot.Profiles.Length - builtIn, snapshot.Diagnostics.Length);
    }

    internal static Snapshot Load(string profilesDirectory, CancellationToken token = default, string? checkedRoot = null)
    {
        token.ThrowIfCancellationRequested();
        IXp3PayloadProfile[] embedded = Xp3NekoProfile.Profiles.Value;
        var profiles = new List<IXp3PayloadProfile>(embedded);
        var seen = new HashSet<IXp3PayloadProfile>(embedded, Equivalent);
        var diagnostics = new List<string>();

        Add(JsonFile, MaxJsonBytes, ReadJson);
        Add(FormatsFile, MaxFormatsBytes, Xp3CxGarbroProfiles.Read);
        return new(profiles.ToArray(), diagnostics.ToArray());

        void Add(string name, int byteLimit, Func<byte[], CancellationToken, SourceProfiles> read)
        {
            string prefix = $"XP3 配置 {name}：";
            try
            {
                string path = Path.Combine(profilesDirectory, name);
                if (checkedRoot != null) ProjectOrganizer.CheckPath(checkedRoot, path);
                byte[] bytes = ReadFile(path, byteLimit, token);
                SourceProfiles source = read(bytes, token);
                int overLimit = 0;
                foreach (var profile in source.Profiles)
                {
                    token.ThrowIfCancellationRequested();
                    if (!seen.Add(profile)) continue;
                    if (profiles.Count - embedded.Length >= MaxExternalProfiles) overLimit++;
                    else profiles.Add(profile);
                }
                if (source.Rejected != 0)
                    diagnostics.Add(prefix + $"跳过 {source.Rejected} 条参数不完整或结构无效的配置。");
                if (overLimit != 0)
                    diagnostics.Add(prefix + $"外置配置总量上限为 {MaxExternalProfiles} 条，跳过 {overLimit} 条。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (JsonException) { diagnostics.Add(prefix + "JSON 格式损坏或超出结构限制。"); }
            catch (InvalidDataException ex) { diagnostics.Add(prefix + ex.Message); }
            catch (IOException) { diagnostics.Add(prefix + "文件无法完整读取。"); }
            catch (UnauthorizedAccessException) { diagnostics.Add(prefix + "文件无法读取。"); }
        }
    }

    private static byte[] ReadFile(string path, int limit, CancellationToken token)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        long length = file.Length;
        if (length <= 0 || length > limit)
            throw new InvalidDataException($"文件长度超出 1 至 {limit} 字节的范围。");
        var bytes = new byte[(int)length];
        for (int offset = 0; offset < bytes.Length;)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(64 * 1024, bytes.Length - offset);
            file.ReadExactly(bytes.AsSpan(offset, count));
            offset += count;
        }
        if (file.ReadByte() != -1) throw new InvalidDataException("读取期间文件长度发生变化。");
        return bytes;
    }

    private static SourceProfiles ReadJson(byte[] data, CancellationToken token)
    {
        var json = data.AsMemory(data.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0);
        try { StrictUtf8.GetCharCount(json.Span); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("JSON 不是有效 UTF-8。", ex); }
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > MaxExternalProfiles)
            throw new InvalidDataException($"JSON 需要包含至多 {MaxExternalProfiles} 项配置的数组。");
        var profiles = new List<IXp3PayloadProfile>();
        int rejected = 0;
        foreach (var row in root.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            // JsonDocument validates token structure before decoding escaped text.
            IXp3PayloadProfile? profile;
            try
            {
                profile = ReadJsonEntry(row);
            }
            catch (InvalidOperationException) { profile = null; }
            catch (JsonException) { profile = null; }
            if (profile != null) profiles.Add(profile);
            else rejected++;
        }
        return new(profiles, rejected);
    }

    private static IXp3PayloadProfile? ReadJsonEntry(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object) return null;
        foreach (var field in row.EnumerateObject())
        {
            if (!field.Name.Equals("kind", StringComparison.OrdinalIgnoreCase)) continue;
            return field.Value.ValueKind == JsonValueKind.String &&
                Xp3ClassicProfile.KindFor(field.Value.GetString()) != Xp3ClassicKind.Unknown
                ? Xp3ClassicProfile.Create(row.Deserialize<Xp3ClassicParameters>(Xp3ClassicProfile.JsonOptions))
                : Xp3ModernProfile.Create(row.Deserialize<Xp3ModernParameters>(Xp3ModernProfile.JsonOptions));
        }
        return ReadJsonProfile(row);
    }

    private static Xp3CxProfile? ReadJsonProfile(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object) return null;
        var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in row.EnumerateObject())
            if (fields.Count == 7 || !fields.TryAdd(field.Name, field.Value))
                return null;

        byte[]? Bytes(string name, int length) => fields.TryGetValue(name, out var value) &&
            value.ValueKind == JsonValueKind.String && value.TryGetBytesFromBase64(out var bytes) &&
            bytes.Length == length ? bytes : null;
        int Integer(string name) => fields.TryGetValue(name, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int result) ? result : -1;

        int mask = Integer("mask");
        int offset = Integer("offset");
        if (mask < 0 || offset < 0 || Bytes("leaves", 3) is not { } leaves ||
            Bytes("pairs", 6) is not { } pairs || Bytes("singles", 8) is not { } singles ||
            Bytes("table", 4096) is not { } table || !fields.TryGetValue("titles", out var titles) ||
            titles.ValueKind != JsonValueKind.Array || titles.GetArrayLength() is < 1 or > MaxTitles)
            return null;
        var names = new List<string>();
        foreach (var title in titles.EnumerateArray())
        {
            if (title.ValueKind != JsonValueKind.String || title.GetString() is not { } name || !ValidTitle(name))
                return null;
            names.Add(name);
        }
        return CreateCx(mask, offset, leaves, pairs, singles, table, names.ToArray());
    }

    internal static bool ValidTitle(string title) => title.Length is > 0 and <= MaxTitleLength &&
        !string.IsNullOrWhiteSpace(title) && !title.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');

    internal static Xp3CxProfile? CreateCx(int mask, int offset, byte[] leaves, byte[] pairs, byte[] singles,
        byte[] table, string[] titles)
    {
        if (mask < 0 || offset < 0 || table.Length != 4096 ||
            !IsPermutation(leaves, 3) || !IsPermutation(pairs, 6) || !IsPermutation(singles, 8))
            return null;
        return new()
        {
            Mask = mask, Offset = offset, Leaves = leaves, Pairs = pairs,
            Singles = singles, Table = table, Titles = titles
        };
    }

    internal static bool IsPermutation(ReadOnlySpan<byte> values, int expectedLength)
    {
        if (values.Length != expectedLength) return false;
        int seen = 0;
        foreach (byte value in values)
        {
            if (value >= expectedLength || (seen & (1 << value)) != 0) return false;
            seen |= 1 << value;
        }
        return true;
    }

    private static bool HaveSameParameters(IXp3PayloadProfile? first, IXp3PayloadProfile? second) =>
        (first, second) switch
        {
            (Xp3CxProfile a, Xp3CxProfile b) => a.Mask == b.Mask && a.Offset == b.Offset &&
                a.Leaves.AsSpan().SequenceEqual(b.Leaves) && a.Pairs.AsSpan().SequenceEqual(b.Pairs) &&
                a.Singles.AsSpan().SequenceEqual(b.Singles) && a.Table.AsSpan().SequenceEqual(b.Table),
            (Xp3NekoProfile a, Xp3NekoProfile b) => a.Seed.AsSpan().SequenceEqual(b.Seed),
            (Xp3ClassicProfile a, Xp3ClassicProfile b) => a.Fingerprint == b.Fingerprint,
            (Xp3ModernProfile a, Xp3ModernProfile b) => a.Fingerprint == b.Fingerprint,
            _ => ReferenceEquals(first, second)
        };

    private static int ParameterHash(IXp3PayloadProfile profile)
    {
        var hash = new HashCode();
        if (profile is Xp3CxProfile cx)
        {
            hash.Add(cx.Mask);
            hash.Add(cx.Offset);
            hash.AddBytes(cx.Leaves);
            hash.AddBytes(cx.Pairs);
            hash.AddBytes(cx.Singles);
            hash.AddBytes(cx.Table);
        }
        else if (profile is Xp3NekoProfile neko) hash.AddBytes(neko.Seed);
        else if (profile is Xp3ClassicProfile classic) hash.Add(classic.Fingerprint);
        else if (profile is Xp3ModernProfile modern) hash.Add(modern.Fingerprint);
        return hash.ToHashCode();
    }
}
