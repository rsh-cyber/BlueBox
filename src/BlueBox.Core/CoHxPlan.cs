namespace BlueBox.Core;

internal sealed record CoHxCandidate(string Path, bool HasSignature, CoHxPlan Plan);

// Desktop-only binding. Never deserialize component paths, offsets or key material from a broker request.
internal sealed record CoHxPlan(string EditionId, string BootstrapSha256, string SourceSha256, string[] Packages)
{
    internal const string Component = "bootstrap-source";
    internal const string Action = "derive-hxv4-drip";
    internal const string Extract = "extract-hxv4";
    internal const string Compose = "compose-pimg";
    internal const string Audit = "audit-scripts-voices";
    internal const string Pipeline = "run-pipeline";
    internal static bool IsWriter(string? tool) => tool is Extract or Compose or Audit or Pipeline;

    private static bool ProtectedHx(KirikiriPackage package) =>
        package is { Family: "Hxv4", Stage: "name-index" or "profile-unverified" };

    internal static bool Eligible(KirikiriPackage p) => ProtectedHx(p) || p is
        { Family: "plain", Stage: "plain-readable", DirectoryReadable: true, ProtectedEntries: 0 };

    internal static bool Unreadable(KirikiriPackage package) =>
        package.Family == "malformed" || package.Stage is "directory-unreadable" or "missing-or-empty";

    // Static UI hint only. The actual preparation rechecks the source against the frozen task binding.
    internal static bool CanPreview(KirikiriEditionReport report, CancellationToken token, out string? diagnostic)
    {
        token.ThrowIfCancellationRequested();
        if (!report.Packages.Any(ProtectedHx))
        {
            diagnostic = "no-blocked-hxv4";
            return false;
        }
        return InspectBootstrap(report, [], token, out diagnostic, out _).Length > 0;
    }

    internal static CoTaskBinding Prepare(CoTaskBinding binding, KirikiriEditionReport report,
        CancellationToken token, out string? diagnostic)
    {
        token.ThrowIfCancellationRequested();
        diagnostic = null;
        if (!ScanInventory.Same(report.ResolvedRoot, binding.SourceRoot) ||
            !report.Packages.Any(ProtectedHx)) return binding;
        var skipped = report.Packages.Where(Unreadable).Select(p => p.RelativePath).ToArray();
        // Exclude unreadable inputs before policy capture, which opens even unselected packages.
        var excluded = skipped.Select(name => SafeFiles.Child(binding.SourceRoot, name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Scan coverage may include EXEs. A locked host is absent from Programs and must
        // not be opened a second time as a package during the policy's input capture.
        var programs = report.Programs.Select(p => SafeFiles.Child(binding.SourceRoot, p.RelativePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unavailable = binding.Packages.Values.Where(path =>
            path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !programs.Contains(path)).ToArray();
        excluded.UnionWith(unavailable);
        var packages = binding.Packages.Where(pair => !excluded.Contains(pair.Value)).ToDictionary();
        var eligible = report.Packages.Where(Eligible).Select(p => SafeFiles.Child(binding.SourceRoot, p.RelativePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = packages.Where(pair => eligible.Contains(pair.Value)).Select(pair => pair.Key).ToArray();
        if (ids.Length == 0) return binding;
        var choices = InspectBootstrap(report, ids, token, out diagnostic, out var warnings);
        if (choices.Length == 0) return binding;
        return binding with
        {
            HxPlan = choices[0].Plan, HxPlanCandidates = choices, HxSkippedPackages = skipped,
            HxWarnings = [.. warnings, .. unavailable.Select(path => $"{Path.GetFileName(path)} · 未能核对程序，已跳过")],
            Components = new(binding.Components) { [Component] = choices[0].Path }, Packages = packages,
            Tools = [.. binding.Tools, Action, Extract, Compose, Audit, Pipeline]
        };
    }

    // Compare the independently parsed bootstrap inputs. Different host EXEs may carry the same DLL,
    // and the startup prefix is supplied by the host, not by the DLL digest.
    private static bool SameBootstrap(Xp3BootstrapData left, Xp3BootstrapData right) =>
        left.DllSha256 == right.DllSha256 && left.CtorRva == right.CtorRva &&
        left.BootstrapRva == right.BootstrapRva && left.ArchiveRva == right.ArchiveRva &&
        left.Prefix == right.Prefix && left.Unique == right.Unique &&
        left.Parameters.AsSpan().SequenceEqual(right.Parameters) &&
        left.ArchiveText.AsSpan().SequenceEqual(right.ArchiveText) &&
        left.Seed.AsSpan().SequenceEqual(right.Seed);

    private static CoHxCandidate[] InspectBootstrap(KirikiriEditionReport report, string[] packages,
        CancellationToken token, out string? diagnostic, out string[] warnings)
    {
        diagnostic = null;
        var verified = new List<CoHxCandidate>();
        var seen = new List<Xp3BootstrapData>();
        var issues = new List<string>();
        var candidates = report.Programs.Where(p => p.Role is "main-executable" or "crack-or-loader" &&
            p.RelativePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.Role == "main-executable")
            .ThenByDescending(p => p.HasSignature)
            .ThenBy(p => p.RelativePath, StringComparer.Ordinal);
        foreach (var program in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (program.Architecture != "x86" || program.Sha256 == null)
            {
                issues.Add($"{program.RelativePath} · {program.Architecture} · 未通过架构或摘要检查");
                continue;
            }
            try
            {
                string path = AgentPaths.SourceMember(report.ResolvedRoot, program.RelativePath, false);
                using var pin = File.OpenRead(path);
                if (pin.Length != program.Bytes || SafeFiles.HashStream(pin, token) != program.Sha256)
                    throw new InvalidDataException("input-changed");
                var data = Xp3BresBootstrap.Read(path, token);
                if (data.CtorRva <= 0 || data.BootstrapRva <= 0 || data.ArchiveRva <= 0)
                    throw new InvalidDataException("bootstrap-layout");
                if (seen.Any(previous => SameBootstrap(previous, data))) continue;
                // Retain only comparison inputs until the end of this scan, never all the native images.
                seen.Add(data with { Dll = [], BootstrapBytes = [] });
                verified.Add(new(path, program.HasSignature,
                    new(report.EditionId, data.DllSha256, program.Sha256, packages)));
                continue;
            }
            catch (InvalidDataException e) { diagnostic = e.Message; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            { diagnostic = "bootstrap-unavailable"; }
            issues.Add($"{program.RelativePath} · {diagnostic}");
        }
        warnings = [.. issues];
        if (verified.Count == 0) diagnostic ??= "missing-bootstrap";
        else if (verified.Count > 1 || issues.Count > 0 || report.RecommendedRoute == "incomplete-or-ambiguous")
            diagnostic = $"可选主程序 {verified.Count} 个，未采用的异常或不适用程序 {issues.Count} 个。";
        else diagnostic = null;
        return [.. verified];
    }
}

internal sealed record CoHxTarget(string PackageId, string Path, string Sha256, string RelativePath)
{
    internal CoPackageProof? Proof { get; init; }
    internal bool Verify(FileStream stream, CancellationToken token) =>
        Proof?.Verify(stream, Sha256, token) ?? SafeFiles.HashStream(stream, token).Equals(Sha256, StringComparison.OrdinalIgnoreCase);
}

public sealed record CoHxRejectedMember(string Archive, int OuterIndex, string Status,
    string ExpectedAdler32, string ActualAdler32);

public sealed record CoHxPipelineSummary(string Status, string Stage, long BytesWritten, int FilesWritten)
{
    public string[] CompletedStages { get; init; } = [];
    public string[] RemainingStages { get; init; } = [];
    public CoHxCatalogPreview? CatalogPreview { get; init; }
    public int FailedCount { get; init; }
    public string[] PartialPackages { get; init; } = [];
    public CoHxRejectedMember[] FailedMembers { get; init; } = [];
    public bool FailedMembersTruncated { get; init; }
    public CoHxExtractSummary? VoiceExtraction { get; init; }
}

internal interface ICoPipelineExecutor
{
    // Only the local host supplies receipts. Test executors and broker messages cannot create them.
    CoPimgStage? HostStage => null;
    void ReleaseStage() { }
    Task<CoTaskOutput> RunPipelineAsync(CoTaskCommand command, CoHxPlan plan, string source,
        CoHxTarget[] targets, long bytesLeft, int filesLeft, CancellationToken token);
    CoCommitBatch CommitBatch(string taskId, string edition, CoHxTarget[] targets, CancellationToken token,
        Action<CoStepProgress>? progress = null);
}

internal interface ICoPimgExecutor
{
    Task<CoTaskOutput> ComposeAsync(CoTaskCommand command, string editionId, CoHxTarget[] targets,
        long bytesLeft, int filesLeft, CancellationToken token);
}

internal interface ICoHxExecutor
{
    Task<CoTaskOutput> ExecuteHxAsync(string callId, CoHxPlan plan, string source, string target, string targetSha256,
        CancellationToken token);
    Task<CoTaskOutput> ExecuteExtractAsync(CoTaskCommand command, CoHxPlan plan, string source, CoHxTarget[] targets,
        long bytesLeft, int filesLeft, CancellationToken token);
}
