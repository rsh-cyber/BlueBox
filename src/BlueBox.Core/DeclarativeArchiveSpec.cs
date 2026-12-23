using System.Text.Json.Serialization;

namespace BlueBox.Core;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeclarativeArchiveField
{
    public int Offset { get; init; } = -1;
    public int Width { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeclarativeArchiveEntrySpec
{
    public string NameKind { get; init; } = "fixed";
    public string NameEncoding { get; init; } = "utf-8";
    public int NameOffset { get; init; }
    public int? NameLength { get; init; }
    public int? NameLengthWidth { get; init; }
    public int? RecordSize { get; init; }
    public DeclarativeArchiveField Offset { get; init; } = new();
    public DeclarativeArchiveField StoredLength { get; init; } = new();
    public DeclarativeArchiveField? ExpandedLength { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeclarativeTransformStep
{
    public static IReadOnlyList<string> Kinds { get; } = Array.AsReadOnly<string>(
        ["xor-const", "xor-rolling", "xor-lcg", "add-sub", "rot-bits", "sbox-xor", "sbox-sub"]);

    public string Kind { get; init; } = "";
    public string? KeyHex { get; init; }
    public int? Offset { get; init; }
    public uint? Seed { get; init; }
    public int? Step { get; init; }
    public string? Mode { get; init; }
    public uint? Mul { get; init; }
    public uint? Inc { get; init; }
    public int? Shift { get; init; }
    public int? Width { get; init; }
    public string? UpdateOrder { get; init; }
    public int? Delta { get; init; }
    public int? Bits { get; init; }
    public string? Direction { get; init; }
    public string? TableHex { get; init; }
    public int? IndexBias { get; init; }
    public int? IndexStep { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeclarativeCompressionParameters
{
    public int? WindowSize { get; init; }
    public int? RingStart { get; init; }
    public int? FillByte { get; init; }
    public bool? PositionThenLength { get; init; }
    public bool? CompleteStream { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeclarativeArchiveSpec
{
    public const int MaxTransformsPerStage = 4;
    public static IReadOnlyList<string> CompressionModes { get; } = Array.AsReadOnly<string>(["none", .. LegacyCompression.StreamCodecs]);

    public int SpecVersion { get; init; } = 1;
    public string ByteOrder { get; init; } = "little";
    public DeclarativeArchiveField Count { get; init; } = new();
    public long? DirectoryOffset { get; init; }
    public DeclarativeArchiveField? DirectoryOffsetField { get; init; }
    public long? DirectoryOffsetFromEnd { get; init; }
    public DeclarativeArchiveEntrySpec Entries { get; init; } = new();
    public long PayloadOffsetBase { get; init; }
    public string? DirectoryXorHex { get; init; }
    public string? PayloadXorHex { get; init; }
    public DeclarativeTransformStep[]? DirectoryTransforms { get; init; }
    public bool? DirectoryResetPerEntry { get; init; }
    public DeclarativeTransformStep[]? PayloadTransforms { get; init; }
    public DeclarativeCompressionParameters? CompressionParameters { get; init; }
    public string Compression { get; init; } = "none";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LocalEngineReaderRoute
{
    public string Family { get; init; } = "";
    public string Tag { get; init; } = "";
    public string? PayloadXorHex { get; init; }
}
