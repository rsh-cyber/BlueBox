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
public sealed record DeclarativeArchiveSpec
{
    public static IReadOnlyList<string> CompressionModes { get; } = Array.AsReadOnly<string>(["none", .. LegacyCompression.StreamCodecs]);

    public string ByteOrder { get; init; } = "little";
    public DeclarativeArchiveField Count { get; init; } = new();
    public long? DirectoryOffset { get; init; }
    public DeclarativeArchiveField? DirectoryOffsetField { get; init; }
    public long? DirectoryOffsetFromEnd { get; init; }
    public DeclarativeArchiveEntrySpec Entries { get; init; } = new();
    public long PayloadOffsetBase { get; init; }
    public string? DirectoryXorHex { get; init; }
    public string? PayloadXorHex { get; init; }
    public string Compression { get; init; } = "none";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LocalEngineReaderRoute
{
    public string Family { get; init; } = "";
    public string Tag { get; init; } = "";
    public string? PayloadXorHex { get; init; }
}
