namespace BlueBox.Core;

public sealed class ScanEvidence
{
    public string Kind { get; set; } = "";
    public string Path { get; set; } = "";
    public string Description { get; set; } = "";
}
public sealed class ScanStage
{
    public string Name { get; set; } = "";
    public string State { get; set; } = "unavailable";
    public string Description { get; set; } = "";
}
public sealed class ScanFormat
{
    public string Name { get; set; } = "";
    public int Files { get; set; }
    public long Entries { get; set; }
}
public sealed class ExecutableHint
{
    public string Path { get; set; } = "";
    public bool ValidPe { get; set; }
    public string Role { get; set; } = "candidate";
    public string Product { get; set; } = "";
    public string Description { get; set; } = "";
    public string OriginalName { get; set; } = "";
    public string Version { get; set; } = "";
    public string EngineHint { get; set; } = "";
    public long OverlayOffset { get; set; }
    public long OverlayBytes { get; set; }
    public int Rank { get; set; }
}
internal sealed class ScanFile
{
    public string? PeripheralKind { get; set; }
    public string? NscripterDirectoryIssue { get; set; }
    internal bool? PyInstallerCookieFound { get; set; }
    public string Path { get; init; } = "";
    public string Directory => System.IO.Path.GetDirectoryName(Path)!;
    public string Name => System.IO.Path.GetFileName(Path);
    public string Extension => System.IO.Path.GetExtension(Path).ToLowerInvariant();
    public long Length { get; init; }
    public ScanEvidence? AuxiliaryText { get; set; }
}
internal sealed class FormatFinding
{
    public ScanFile File { get; init; } = new();
    internal string? RecognitionRoot { get; init; }
    internal string[]? DiscCompanions { get; init; }
    internal DiscScanSummary? OpticalDisc { get; init; }
    public PackageCoverage? Coverage { get; init; }
    public string EngineId { get; init; } = "";
    public string Format { get; init; } = "";
    public string? ReaderKey { get; init; }
    public string Role { get; init; } = "resource";
    public string Description { get; init; } = "";
    public string Warning { get; set; } = "";
    public long Entries { get; init; }
    public long EmbeddedOffset { get; init; }
    public bool NativeReadable { get; init; }
    public bool Strong { get; init; }
}
