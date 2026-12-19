using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal sealed record CoStageInfo(string Stage, bool Protected, bool Published, bool ExternalOnly,
    bool Registered, string ProjectPath, string Reason);

// A host-only, local-user checkpoint. Never accept a broker payload, a JSONL descriptor or
// the project itself as authority to reconstruct a batch. Re-audit all dialogue and codecs.
internal static partial class CoStageRecovery
{
    internal const string FileName = "co-host-checkpoint.json";
    private const string PublishedFile = "co-host-publication.json";
    private const string ProtectedReason = "唯一未建库成果（尚未正式入库，请勿当作普通缓存删除）";
    private const int MaxCheckpoint = 384 << 20;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonSerializerOptions Json = new(CoTaskWire.Json) { MaxDepth = 32 };

    internal sealed record Original(CoHxReceipt Receipt, bool ExecutableFiltered, string? Alias)
    {
        // A missing field preserves the canonical representation of older signed checkpoints.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public CoPimgAlias? ResolvedAlias { get; init; }
    }
    private sealed record Archive(string PackageId, string Path, string Sha256);
    private sealed record FileProof(string RelativePath, long Bytes, string Sha256);
    private sealed record ScriptSummary(int Main, int Patch, int External, int Options, int Named, int Speakers,
        int VoiceReferences, int BoundLines, int BoundTracks, int MultipleTracks, string EvidenceSha256);
    private sealed record Checkpoint(int SchemaVersion, string TaskId, string SourceRoot, string EditionId,
        Archive[] AllowedPackages, Archive? Component, CoWritePolicy Policy, bool RegisterOnSuccess,
        string ProjectRoot, string PlannedOutputRoot, Original[] Originals, CoPimgOutput[] Images,
        string[] AmbiguousVoices, FileProof[] Evidence, ScriptSummary? Scripts)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public CoCgCoverage? CgCoverage { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public CoPackageLedger[]? PackageLedger { get; init; }
        public bool ExternalOnly { get; init; }
        public string PendingTarget { get; init; } = "";
        public string PublicationState { get; init; } = "unpublished";
        public string PublishedProjectId { get; init; } = "";
        public string PublishedProjectPath { get; init; } = "";
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? PublishedSnapshotId { get; init; }
        public bool Registered { get; init; }
        public bool Diagnosed { get; init; }
        public string Seal { get; init; } = "";
    }

    private static string Managed(string stateRoot, string stage)
    {
        string expected = Path.Combine(AgentPaths.Input(stateRoot, true), "Data", "co-tasks");
        string local = AgentPaths.Input(stage, true);
        if (!Path.IsPathFullyQualified(stage) || local.StartsWith(@"\\", StringComparison.Ordinal) ||
            !Names.Equals(local, Path.TrimEndingDirectorySeparator(stage)) ||
            !Names.Equals(expected, Path.GetDirectoryName(local)) || !Guid.TryParseExact(Path.GetFileName(local), "N", out _) ||
            BlindRoundPaths.Current != null)
            throw Invalid();
        for (string? parent = local; parent != null; parent = Path.GetDirectoryName(parent))
            if (File.Exists(Path.Combine(parent, "bluebox.project.json"))) throw Invalid();
        return local;
    }

    private static InvalidDataException Invalid() => new("verification-failed");
    private static string Child(string root, string relative) => AgentPaths.SourceMember(root, relative, false);

    private static byte[] Digest<T>(T value)
    {
        using var sha = SHA256.Create();
        using (var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write))
            JsonSerializer.Serialize(stream, value, Json);
        return sha.Hash!;
    }

    private static byte[] Entropy(string stage) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("BlueBox.CoHost.Recovery.v1/" + stage.ToUpperInvariant()));

    private static void Save(string stage, Checkpoint value, string name = FileName)
    {
        if (!OperatingSystem.IsWindows()) throw Invalid();
        var plain = value with { Seal = "" };
        byte[] digest = Digest(plain);
        var signed = plain with { Seal = Convert.ToBase64String(
            ProtectedData.Protect(digest, Entropy(stage), DataProtectionScope.CurrentUser)) };
        string temporary = Child(stage, Guid.NewGuid().ToString("N") + ".part");
        bool created = false;
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                JsonSerializer.Serialize(file, signed, Json);
                if (file.Length > MaxCheckpoint) throw Invalid();
                file.Flush(true);
            }
            File.Move(AgentPaths.Input(temporary, false), Child(stage, name), overwrite: true);
            created = false;
        }
        finally { if (created) File.Delete(temporary); }
    }

    private static Checkpoint? Read(string stage, bool useMarker = true)
    {
        string marker = Child(stage, PublishedFile);
        string path = useMarker && File.Exists(marker) ? marker : Child(stage, FileName);
        if (!File.Exists(path)) return null;
        if (!OperatingSystem.IsWindows()) throw Invalid();
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxCheckpoint) throw Invalid();
        var value = JsonSerializer.Deserialize<Checkpoint>(stream, Json) ?? throw Invalid();
        if (value.SchemaVersion != 1 || value.Seal is not { Length: > 0 and <= 4096 } ||
            value.PublicationState is not ("published" or "unpublished") ||
            path == marker && value.PublicationState != "published") throw Invalid();
        var digest = ProtectedData.Unprotect(Convert.FromBase64String(value.Seal), Entropy(stage),
            DataProtectionScope.CurrentUser);
        if (!CryptographicOperations.FixedTimeEquals(digest, Digest(value with { Seal = "" }))) throw Invalid();
        return value;
    }

    private static ScriptSummary? Summarize(CoScriptVoiceResult? audit)
    {
        if (audit == null || audit.Summary.SampleLimited || audit.Summary.Status != "verified") return null;
        var s = audit.Summary;
        // Preserve order of tracks as well as the original unresolved reference. Do not
        // store dialogue or accept journal text as a substitute for re-reading the script.
        var digest = Digest(audit.Lines.Select(l => new { l.SourceScript, l.SourceLayer, l.SourceScope,
            l.SourceLine, l.ScriptOffset, l.Kind, l.Original, l.Speaker, l.VoiceName, l.VoicePaths }));
        return new(s.MainDialogueCount, s.PatchDialogueCount, s.ExternalDialogueCount, s.ChoiceCount,
            s.NamedLineCount, s.SpeakerCount, s.VoiceReferences, audit.Lines.Count(l => l.VoicePaths.Count > 0),
            audit.Lines.Sum(l => l.VoicePaths.Count), audit.Lines.Count(l => l.VoicePaths.Count > 1),
            Convert.ToHexString(digest));
    }

    private static bool IsEvidence(string name) => name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("co-", StringComparison.OrdinalIgnoreCase) &&
        name.EndsWith("-summary.json", StringComparison.OrdinalIgnoreCase);

    private static FileProof[] Evidence(string stage, CancellationToken token)
    {
        var files = new List<FileProof>();
        foreach (string path in Directory.EnumerateFiles(stage).Order(Names))
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileName(path);
            if (!IsEvidence(name)) continue;
            using var stream = File.OpenRead(Child(stage, name));
            if (stream.Length > 512L << 20 || files.Count > 32) throw Invalid();
            files.Add(new(name, stream.Length, SafeFiles.HashStream(stream, token)));
        }
        return [.. files];
    }

    private static bool IsLegacy(string stage) =>
        new[] { "extract", "composed", "layers" }.Any(name => Directory.Exists(Child(stage, name))) ||
        Directory.EnumerateFiles(stage, "co-*-summary.json").Any() ||
        Directory.EnumerateFiles(stage, "co-*-manifest.jsonl").Any();

    internal static CoStageInfo Inspect(string stateRoot, string stage)
    {
        stage = Managed(stateRoot, stage);
        try
        {
            var saved = Read(stage);
            if (saved?.PublicationState == "published")
            {
                var current = ProjectMutationGate.ReadCurrent(AgentPaths.Input(saved.PublishedProjectPath, true));
                if (!saved.Diagnosed || current == null || current.ProjectId != saved.PublishedProjectId)
                    throw Invalid();
                return new(stage, false, true, saved.ExternalOnly, saved.Registered, saved.PublishedProjectPath,
                    "项目已发布，此暂存可安全清理");
            }
            if (saved == null && !IsLegacy(stage)) return new(stage, false, false, false, false, "", "");
            bool external = saved == null || saved.ExternalOnly;
            return new(stage, true, false, external, false, "", ProtectedReason + (external
                ? "。缺少受信检查点，仅可显式外部导入恢复。" : "。可重新验真并恢复建库。"));
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            return new(stage, true, false, false, false, "", "检查点或已发布项目未通过核验，禁止清理。");
        }
    }

    // A small durable marker survives checkpoint rollback or replacement after the atomic
    // project move. If either write fails the signed pending target still prevents replay.
    private static CoHxCommitSummary Published(string stage, Checkpoint saved, string target, CoHxCommitSummary result)
    {
        if (!result.Written) return result;
        var final = saved with { PublicationState = "published", PublishedProjectId = result.ProjectId,
            PublishedProjectPath = target, PublishedSnapshotId = result.SnapshotId ?? saved.PublishedSnapshotId,
            Registered = result.Registered, Diagnosed = result.Diagnosed, PendingTarget = "" };
        try
        {
            Save(stage, final with { Originals = [], Images = [], AmbiguousVoices = [], Evidence = [] }, PublishedFile);
            if (saved.Originals.Length == 0 && File.Exists(Child(stage, FileName)))
            {
                // Registration retry uses the compact marker. Keep the full evidence snapshot.
                var full = Read(stage, useMarker: false) ?? throw Invalid();
                final = final with { Originals = full.Originals, Images = full.Images,
                    AmbiguousVoices = full.AmbiguousVoices, Evidence = full.Evidence };
            }
            Save(stage, final);
            return result;
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            // Once the atomic move has happened, never report this as an unpublished failure.
            // A live retry can rewrite the marker but must not re-copy or re-register the project.
            return (result with { Status = "checkpoint-failed" })
                .Failed("atomic-publish", CoCommitIo.Category(ex, "atomic-publish"));
        }
    }
}
