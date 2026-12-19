using System.Text.RegularExpressions;

namespace BlueBox.Core;

// This receipt lives on the asset index, never on a public intake manifest.
internal sealed record ProjectCgImageProof(string Renderer, string OutputId, string OutputSha256,
    string SourceId, string SourceSha256, string PackageSha256, int[] OrderedLayerIds, bool Resumed)
{
    private const string Version = "pimg-bgra-png-v1";

    internal static ProjectCgImageProof Create(AssetRecord image, AssetRecord source, int[] layers, bool resumed) =>
        new(Version, image.Id, image.Sha256, source.Id, source.Sha256, source.SourceBinding!.SourceSha256, layers, resumed);

    internal static string? VerifiedLabel(ProjectSession project, AssetRecord image, ILookup<string, AssetRecord> sources)
    {
        if (image.CgImageProof is not { Renderer: Version, OrderedLayerIds.Length: > 0 } proof ||
            image.Id != proof.OutputId || image.Sha256 != proof.OutputSha256 || image.Sha256.Length != 64 ||
            image is not { MediaInspected: true, Error.Length: 0, ExternalMediaFormat: "png" } ||
            image.SourceBinding is not { Kind: "derived" } output || output.Source != image.Package ||
            output.SourceSha256.Length != 64 || output.SourceSha256 != proof.PackageSha256 ||
            sources[proof.SourceId].Take(2).ToArray() is not [var source] ||
            source.Sha256.Length != 64 || source.Sha256 != proof.SourceSha256 || source.Package != image.Package ||
            source.SourceBinding is not { Kind: "member" } input ||
            input.Source != image.Package || input.SourceSha256 != proof.PackageSha256 ||
            project.Document.CoExtraction is not { } origin || image.ExternalClassification?.Evidence is not { } evidence)
            return null;
        bool patch = ExternalIntake.PatchIdOf(image.Id) is { } id &&
            image.Id == "ai_patch/" + id + "/" + image.Name &&
            origin.Patches.Any(p => p.Id == id && p.Provenance is { Agent: "BlueBox", Tool: "C-07", Note: "Host verified" });
        if (!patch && (image.Id != image.Name || origin.IntakeVerification != "host-verified" ||
            origin.Provenance is not { Agent: "BlueBox", Tool: "C-07", Note: "Host verified" })) return null;
        if (proof.Resumed)
            return !patch && image.Id.StartsWith("composed/resume_", StringComparison.Ordinal) &&
                evidence == "project-cg-resume sha256=" + image.Sha256 ? "项目内续合 · 已核验有序图层" : null;
        return Regex.IsMatch(evidence, @"\Acompose-pimg #[0-9]+ sha256=[0-9A-Fa-f]{64}\z", RegexOptions.CultureInvariant) &&
            evidence.EndsWith(image.Sha256, StringComparison.OrdinalIgnoreCase) ? "宿主核验的 PIMG 合成输出" : null;
    }
}
