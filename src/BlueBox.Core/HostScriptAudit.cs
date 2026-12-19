using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

// Private intake callback output. Not a field on an ingest or patch manifest.
public sealed record CoFailedAudio(string RelativePath, string Sha256, string DecodeStage, string Codec,
    long? DeclaredFrames, long? DecodedFrames, string? FailureReason);
public sealed record CoHostScript(string SourceId, string SourceSha256, string WitnessId, string WitnessSha256,
    int Lines, string RowsSha256);
public sealed record CoHostEvidence(CoFailedAudio[] AudioFailures, CoCgCoverage? CgCoverage, CoHostScript[] Scripts)
{
    public int VerifiedScripts => Scripts.Length;
    public CoPackageLedger[] PackageLedger { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CoPackageLedger[]? LastPackageBatch { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CoVerifiedPackage[]? VerifiedPackages { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CoCgCoverage[]? CgPatchBatches { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CoCgPatchOutput[]? CgPatchOutputs { get; init; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal CoHxReceipt[]? PendingCgSources { get; init; }
}

public sealed record HostScriptReview(int Recorded, int Verified, int Lines)
{
    public int Conflicts => Recorded - Verified;
    [JsonIgnore] internal HashSet<string> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonIgnore] internal HashSet<string> Witnesses { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal static class HostScriptAudit
{
    // Bind order, original reading, scope and provenance. Translations and playback are independent.
    internal static string RowHash(IEnumerable<DialogueLine> lines, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var row in lines)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                row.SourceScript, row.SourceLine, row.ScriptOffset, row.SourceScope, row.SourceLayer,
                row.PatchOnly, row.Kind, row.Speaker, row.Original, raw = ScriptWitnessAudit.Raw(row),
                row.ExternalSource?.Evidence
            }, DataJson.LineOptions));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static HostScriptReview? Review(ProjectSession project, CancellationToken token)
    {
        var origin = project.Document.CoExtraction;
        if (origin?.HostEvidence?.Scripts is not { Length: > 0 } proofs) return null;
        static bool Host(CoExtractionProvenance? p) => p is { Agent: "BlueBox", Tool: "C-07", Note: "Host verified" };
        if (!(origin.IntakeVerification == "host-verified" && Host(origin.Provenance)) &&
            !origin.Patches.Any(p => Host(p.Provenance))) return new(proofs.Length, 0, 0);
        var names = StringComparer.OrdinalIgnoreCase;
        var sourceIds = proofs.Where(p => p != null).ToLookup(p => p.SourceId, names);
        var witnessIds = proofs.Where(p => p != null).ToLookup(p => p.WitnessId, names);
        var assets = project.Assets.Where(a => sourceIds.Contains(a.Id) || witnessIds.Contains(a.Id))
            .ToLookup(a => a.Id, names);
        var rows = project.Lines.Where(l => witnessIds.Contains(l.SourceScript)).ToLookup(l => l.SourceScript, names);
        var result = new HostScriptReview(proofs.Length, 0, 0);
        int total = 0;
        foreach (var proof in proofs)
        {
            token.ThrowIfCancellationRequested();
            if (proof == null || proof.Lines <= 0 || sourceIds[proof.SourceId].Count() != 1 ||
                witnessIds[proof.WitnessId].Count() != 1 || assets[proof.SourceId].Count() != 1 ||
                assets[proof.WitnessId].Count() != 1) continue;
            var source = assets[proof.SourceId].Single();
            var witness = assets[proof.WitnessId].Single();
            var group = rows[proof.WitnessId];
            if (source.SourceBinding is not { Kind: "member" } member ||
                witness.SourceBinding is not { Kind: "derived" } derived ||
                member.Source != derived.Source || member.SourceSha256 != derived.SourceSha256 ||
                !source.Name.StartsWith("extract/", StringComparison.Ordinal) ||
                !witness.Name.StartsWith("w/", StringComparison.Ordinal) ||
                source.Sha256 != proof.SourceSha256 || witness.Sha256 != proof.WitnessSha256 ||
                group.Count() != proof.Lines || RowHash(group, token) != proof.RowsSha256) continue;
            try
            {
                ProjectOrganizer.CheckPath(project.Root, source.RawPath);
                using var original = File.OpenRead(source.RawPath);
                if (ScriptAudioProof.Hash(original, token) != proof.SourceSha256) continue;
                var text = CoExtractionProject.ReadVerifiedScript(project.Root, witness, token);
                if (text == null || text.Length != proof.Lines + 1 || text[^1] != "") continue;
                int seen = 0;
                foreach (var row in group)
                {
                    if (row.ExternalSource is not { Evidence: { } evidence } location ||
                        location.AssetId != proof.WitnessId || location.Sha256 != proof.WitnessSha256 ||
                        row.SourceLine != seen + 1 || !ScriptWitnessAudit.ValidReading(row)) break;
                    string suffix = $"\t{row.ScriptOffset}\t{ScriptWitnessAudit.Raw(row)}";
                    string entry = text[seen];
                    if (entry.Length <= suffix.Length || !entry.EndsWith(suffix, StringComparison.Ordinal) ||
                        !int.TryParse(entry.AsSpan(0, entry.Length - suffix.Length), out int position) || position < 1 ||
                        evidence != $"{source.Name} #{position} @{row.ScriptOffset}") break;
                    seen++;
                }
                if (seen != proof.Lines) continue;
                result.Sources.Add(source.Id);
                result.Witnesses.Add(witness.Id);
                total += seen;
            }
            catch (Exception error) when (ExternalIntake.IsInputWarning(error)) { }
        }
        return result with { Verified = result.Sources.Count, Lines = total };
    }
}
