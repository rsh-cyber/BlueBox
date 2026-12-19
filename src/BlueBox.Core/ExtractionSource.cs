using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace BlueBox.Core;

// These paths are local project metadata. A different --portable-root only selects data and settings.
public sealed record ExtractionRuntime(
    string EntryPath, string EntryVersion, string? EntrySha256,
    string CorePath, string CoreVersion, Guid? CoreModuleId, string? CoreSha256, bool BlindTest)
{
    internal static ExtractionRuntime Capture()
    {
        var core = typeof(ExtractionRuntime).Assembly;
        var entry = Assembly.GetEntryAssembly();
        return new(entry?.Location ?? "", VersionOf(entry), HashLoadedFile(entry),
            core.Location, VersionOf(core), core.ManifestModule.ModuleVersionId, HashLoadedFile(core),
            BlindTestMode.IsActive);
    }

    private static string VersionOf(Assembly? assembly) =>
        assembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ??
        assembly?.GetName().Version?.ToString() ?? "";

    private static string? HashLoadedFile(Assembly? assembly)
    {
        if (assembly == null || assembly.Location.Length == 0) return null;
        try
        {
            using var file = new FileStream(assembly.Location, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
            var metadata = pe.GetMetadataReader();
            if (metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != assembly.ManifestModule.ModuleVersionId) return null;
            file.Position = 0;
            return Convert.ToHexString(SHA256.HashData(file));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            // If an update replaced the DLL after startup, the loaded module ID still identifies this build.
            return null;
        }
    }
}

public sealed record ExtractionSource(string Operation, ExtractionRuntime[] Runs, bool EarlierSourceUnknown = false, string? EvidenceNote = null)
{
    private static readonly Lazy<ExtractionRuntime> Runtime = new(ExtractionRuntime.Capture);
    public static ExtractionRuntime CurrentRuntime => Runtime.Value;

    internal static ExtractionSource Native(ExtractionSource? previous, bool existing)
    {
        if (previous?.Operation == "diagnostic-attempt") previous = null;
        var runs = previous?.Runs ?? [];
        var current = CurrentRuntime;
        if (previous != null && runs.Contains(current)) return previous;
        return new("extract", [.. runs, current], previous?.EarlierSourceUnknown ?? existing, previous?.EvidenceNote);
    }

    internal static ExtractionSource DiagnosticAttempt() => new("diagnostic-attempt", [CurrentRuntime]);

    internal static ExtractionSource Ingest() => new("ingest", [CurrentRuntime]);

    public static string Describe(ExtractionSource? source)
    {
        if (source?.Runs is not { Length: > 0 } builds) return "提取程序来源未记录";
        string operation = source.Operation switch
        {
            "extract" => "原生提取程序",
            "diagnostic-attempt" => "读取尝试程序（零产物）",
            "ingest" => "外部素材入库程序",
            _ => "项目记录的程序"
        };
        var descriptions = builds.OfType<ExtractionRuntime>().Select(build =>
        {
            string fingerprint = build.CoreSha256 is { Length: >= 16 } hash
                ? $"Core SHA-256 {hash[..16]}…" : build.CoreModuleId is { } module ? $"Core MVID {module:D}" : "构建指纹未记录";
            string variant = build.BlindTest ? " · 盲测构建" : "";
            return $"{build.EntryPath} · {build.EntryVersion} · {fingerprint}{variant}";
        });
        return $"{operation}  {string.Join(" / ", descriptions)}" +
            (source.EarlierSourceUnknown ? "（此前提取程序未记录）" : "") +
            (string.IsNullOrWhiteSpace(source.EvidenceNote) ? "" : $"（事后核实，{source.EvidenceNote}）");
    }
}
