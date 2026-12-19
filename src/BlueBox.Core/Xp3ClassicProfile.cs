using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

internal enum Xp3ClassicKind
{
    Unknown, NoCrypt, FlyingShineCrypt, AppliqueCrypt, DieselmineCrypt, PoringSoftCrypt, SourireCrypt,
    NatsupochiCrypt, NephriteCrypt, PinPointCrypt, HighRunningCrypt, MizukakeCrypt, AlteredPinkCrypt,
    DameganeCrypt, ExaCrypt, FateCrypt, HaikuoCrypt, HibikiCrypt, Kano2Crypt, MiburoCrypt, OkibaCrypt,
    SeitenCrypt, SyangrilaSmartCrypt, TokidokiCrypt, CzCrypt, KissCrypt, HashCrypt, HybridCrypt,
    FestivalCrypt, XorCrypt, XorHashCrypt, AkabeiCrypt, MadoCrypt, SmxCrypt, SmileCrypt, StripeCrypt,
    NinkiSeiyuuCrypt, PuCaCrypt, CroixCrypt, GensouCrypt, ChainReactionCrypt, ChocolatCrypt,
    HachukanoCrypt, XanaduCrypt, SisMikoCrypt, PureMoreCrypt, RhapsodyCrypt
}

internal sealed partial record Xp3ClassicParameters
{
    public Xp3ClassicKind Kind { get; init; }
    public required string[] Titles { get; init; }
    public bool StartupTjsNotEncrypted { get; init; }
    public bool ObfuscatedIndex { get; init; }
}

internal sealed class Xp3ClassicProfile : IXp3PayloadProfile
{
    internal Xp3ClassicParameters Parameters { get; }
    internal Xp3ClassicKind Kind => Parameters.Kind;
    internal string Fingerprint { get; }
    internal bool HashAfterCrypt => Kind is Xp3ClassicKind.FateCrypt or Xp3ClassicKind.MizukakeCrypt or Xp3ClassicKind.TokidokiCrypt;
    internal bool HasEntryFilter => Kind is Xp3ClassicKind.CzCrypt or Xp3ClassicKind.KissCrypt;
    internal bool NamesOnly => Kind == Xp3ClassicKind.PureMoreCrypt;
    internal bool HasNameTable => Kind is Xp3ClassicKind.PureMoreCrypt or Xp3ClassicKind.RhapsodyCrypt;
    internal bool IsPlain => Kind == Xp3ClassicKind.NoCrypt;
    internal bool HasCompanion => Parameters.HasCompanion;
    internal bool HasCompanionParameters => Parameters.HasCompanionParameters;
    internal bool IsBroad => Kind is Xp3ClassicKind.HashCrypt or Xp3ClassicKind.XorCrypt or Xp3ClassicKind.XorHashCrypt or
        Xp3ClassicKind.HybridCrypt or Xp3ClassicKind.FestivalCrypt or Xp3ClassicKind.SmileCrypt or Xp3ClassicKind.StripeCrypt;
    internal int Priority => IsBroad ? 3 : HasCompanion ? 0 : HasCompanionParameters || IsParameterized(Kind) ? 1 : 2;
    internal bool SharesDefaultThreshold => !HasCompanion && Kind is Xp3ClassicKind.ChainReactionCrypt or Xp3ClassicKind.HachukanoCrypt;
    public string Label { get; }

    private Xp3ClassicProfile(Xp3ClassicParameters parameters, string fingerprint, string? label = null)
    {
        Parameters = parameters;
        Fingerprint = fingerprint;
        Label = label ?? $"XP3 GARbro {Kind}（{Parameters.Titles[0]}）";
    }

    internal static Xp3ClassicKind KindFor(string? name) => Enum.TryParse<Xp3ClassicKind>(name, out var value) &&
        name == Enum.GetName(value) ? value : Xp3ClassicKind.Unknown;

    internal static bool IsParameterized(Xp3ClassicKind kind) => kind is >= Xp3ClassicKind.XorCrypt and <= Xp3ClassicKind.GensouCrypt;

    internal static Xp3ClassicProfile? Create(Xp3ClassicParameters? parameters)
    {
        if (parameters == null || parameters.Kind is <= Xp3ClassicKind.Unknown or > Xp3ClassicKind.RhapsodyCrypt ||
            parameters.ObfuscatedIndex ||
            parameters.Titles is not { Length: > 0 and <= 128 } ||
            parameters.Titles.Any(title => title == null || !Xp3CxCatalog.ValidTitle(title)) ||
            IsParameterized(parameters.Kind) && !Xp3ClassicCrypt.ValidParameterized(parameters) ||
            !Xp3ClassicCompanions.Valid(parameters)) return null;

        string fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            parameters with { Titles = [] }, JsonOptions)));
        return new(parameters, fingerprint);
    }

    internal Xp3ClassicProfile WithCompanion(Xp3ClassicParameters parameters) => new(parameters, Fingerprint);
    internal Xp3ClassicProfile WithSharedThresholdLabel() =>
        new(Parameters, Fingerprint, "XP3 GARbro ChainReactionCrypt/HachukanoCrypt（默认阈值等效）");

    internal bool Skips(string name)
    {
        if (Parameters.StartupTjsNotEncrypted && PackageCoverage.IsBootstrap(name)) return true;
        return Kind == Xp3ClassicKind.GensouCrypt && Path.GetFileName(name).ToLowerInvariant() is
            "startup.tjs" or "initialize.tjs" or "btext.dll";
    }

    public void Transform(byte[] bytes, uint hash, CancellationToken token) =>
        Decrypt(bytes, new("", "", hash, bytes.Length, 0, Protected: true), token);

    public void Decrypt(byte[] bytes, Xp3EntryContext entry, CancellationToken token)
    {
        if (Skips(entry.Name) || IsPlain || NamesOnly || Kind == Xp3ClassicKind.CzCrypt) return;
        if (HasCompanionParameters)
        {
            Xp3ClassicCompanions.Decrypt(Parameters, entry.Hash, 0, bytes, token);
            return;
        }
        if (IsParameterized(Kind))
        {
            Xp3ClassicCrypt.DecryptParameterized(Parameters, entry, bytes, token);
            return;
        }
        byte? mask = Kind switch
        {
            Xp3ClassicKind.HashCrypt => (byte)entry.Hash,
            Xp3ClassicKind.HybridCrypt => (byte)(entry.Hash >> 5),
            Xp3ClassicKind.FestivalCrypt => (byte)~(entry.Hash >> 7),
            _ => null
        };
        if (mask is not { } key)
        {
            Xp3ClassicCrypt.DecryptStateless(Kind, entry, bytes, token);
            return;
        }
        for (int i = 0; i < bytes.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            bytes[i] ^= key;
        }
    }

    internal static readonly JsonSerializerOptions JsonOptions = new(DataJson.Options)
    {
        Converters = { new JsonStringEnumConverter<Xp3ClassicKind>(allowIntegerValues: false) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    internal static readonly Lazy<Xp3ClassicProfile[]> Catalog = new(() =>
    {
        using var stream = typeof(Xp3ClassicProfile).Assembly.GetManifestResourceStream("BlueBox.Xp3Classic")
            ?? throw new InvalidDataException("缺少内置 XP3 经典配置目录。");
        var rows = JsonSerializer.Deserialize<Xp3ClassicParameters[]>(stream, JsonOptions)
            ?? throw new InvalidDataException("内置 XP3 经典配置目录无效。");
        var wrapper = new Xp3ClassicParameters { Kind = Xp3ClassicKind.CzCrypt, Titles = ["cZLIB 条目滤镜"] };
        return rows.Append(wrapper).Select(row => Create(row) ?? throw new InvalidDataException("内置 XP3 经典配置记录无效。")).ToArray();
    });
}
