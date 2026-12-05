using System.Security.Cryptography;
using System.Text.Json;

namespace BlueBox.Core;

internal static class ScenarioResourceRoles
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static Dictionary<string, (string Category, string Evidence)> FromVerifiedScripts(
        ProjectSession project, ScriptAudioProof audio, CancellationToken token, StaticScenarioInventory? scopedInventory = null,
        StaticScenarioEvidence? existingEvidence = null)
    {
        var result = new Dictionary<string, (string Category, string Evidence)>(Names);
        if (project.Document.ScriptResourceUses is not { Count: > 0 } uses) return result;
        if (project.Document.Engine == BurikoArchive.Engine && project.Document.BurikoResourceInventorySha256 is { } inventory &&
            !Names.Equals(inventory, ArchiveInventoryHash(project, "bgi", token))) return result;
        bool liveMaker = project.Document.Engine == LiveMakerScripts.Engine || LiveMakerScripts.HasCatalogScripts(project);
        if (liveMaker && (project.Document.LiveMakerResourceInventorySha256 is not { } liveMakerInventory ||
            !Names.Equals(liveMakerInventory, ArchiveInventoryHash(project, "livemaker", token)))) return result;
        string? profile = StaticScenarioFiles.Profile(project);
        var staticEvidence = profile != null
            ? existingEvidence?.ForBrowseClassification(token) ?? new StaticScenarioEvidence(project, token, scopedInventory) : null;
        if (staticEvidence is { IsCurrent: false }) return result;
        var artemisTiles = profile == StaticScenarioFiles.Artemis ? new ArtemisScenarioPictures.TileProof(project, token) : null;
        var assets = project.Assets.ToLookup(a => a.Id, Names);
        var scripts = new Dictionary<string, bool>(Names);
        var browse = project.BrowseIndex;

        bool VerifyScript(string id)
        {
            if (scripts.TryGetValue(id, out bool verified)) return verified;
            var matches = assets[id].Take(2).ToArray();
            if (matches.Length != 1 || matches[0].Error.Length != 0 || matches[0].Sha256.Length != 64 ||
                (matches[0].Kind != "script" &&
                 (project.Document.Engine != BurikoArchive.Engine || !BurikoProgramImages.IsProgramAsset(matches[0]))))
                return scripts[id] = false;
            var script = matches[0];
            token.ThrowIfCancellationRequested();
            try
            {
                ProjectOrganizer.CheckPath(project.Root, script.RawPath);
                return scripts[id] = new FileInfo(script.RawPath).Length <= 64L * 1024 * 1024 &&
                    Names.Equals(SafeFiles.HashFile(script.RawPath), script.Sha256);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                return scripts[id] = false;
            }
        }

        foreach (var group in uses.GroupBy(use => use.AssetId, Names))
        {
            token.ThrowIfCancellationRequested();
            var matches = assets[group.Key].Take(2).ToArray();
            if (matches.Length != 1 || matches[0].Error.Length != 0) continue;
            var asset = matches[0];
            if (asset.Kind == "image" && liveMaker && !LiveMakerResources.VerifyImage(project, asset)) continue;
            if (asset.Kind == "image" && staticEvidence != null && !StaticScenarioEvidence.VerifyImage(project, asset, token, artemisTiles)) continue;
            var roles = group.Where(use => MatchesKind(asset.Kind, use.Category) && use.ByteOffset >= 0 &&
                (staticEvidence?.VerifyUse(use, asset) ?? (VerifyScript(use.ScriptId) &&
                    (use.SupportingScriptId is null || VerifyScript(use.SupportingScriptId)) &&
                    use.AdditionalSupportingScriptIds?.All(VerifyScript) != false)))
                .DistinctBy(use => use.Category).ToArray();
            if (roles.Length == 0 || asset.Kind == "audio" &&
                !(browse == null ? audio.IsVerified(asset) : asset.Sha256.Length == 64 && browse.AudioAvailable(asset)) ||
                asset.Kind == "video" && (staticEvidence == null || !VideoConversionService.VerifyScriptSource(project.Root, asset, token)))
                continue;
            if (roles.Length > 1 && asset.Kind == "image" && staticEvidence == null)
                roles = roles.Where(use => use.Category != "场景图像").ToArray();
            string category = roles.Length == 1 ? roles[0].Category : asset.Kind == "image" ? "多用途图像" : "其他音频";
            string evidence = string.Join(" · ", roles.Select(Evidence));
            if (asset.Kind == "audio" && browse != null) evidence += " · 音轨待核验";
            result.Add(asset.Id, (category, evidence));
        }
        return result;
    }

    private static string Evidence(ScriptResourceUse use)
    {
        string evidence = $"{use.Category}由 {use.ScriptId} @0x{use.ByteOffset:X} {use.Operation} 引用 {use.Reference}";
        if (use.SupportingScriptId is { } support) evidence += $" · 支持脚本 {support}";
        if (use.AdditionalSupportingScriptIds is { Count: > 0 } additional)
            evidence += $" · 支持脚本 {string.Join("、", additional)}";
        return evidence;
    }

    internal static string ArchiveInventoryHash(ProjectSession project, string engineId, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var row in project.Document.PackageCoverage.Where(row => !row.Temporary).OrderBy(row => row.Source, Names))
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                row.Source, row.Format, row.DirectoryReadable, row.DirectoryIsPartial, row.DirectoryEntries, row.Exported, row.RejectedEntries,
            }, DataJson.LineOptions));
        }
        foreach (var member in project.Assets.Where(asset => (asset.EntranceEngine is null || asset.EntranceEngine == engineId) && asset.ArchiveIndex.HasValue)
            .OrderBy(asset => asset.Id, Names))
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                member.Id, member.Package, member.ArchiveIndex, member.OriginalName, member.Sha256,
            }, DataJson.LineOptions));
            if (engineId == "livemaker")
                hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { member.ArchiveMember }, DataJson.LineOptions));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static bool MatchesKind(string kind, string category) => kind switch
    {
        "image" => category is "背景" or "立绘" or "CG" or "界面" or "场景图像",
        "audio" => category is "音乐" or "音效" or "语音",
        "video" => category == "视频",
        _ => false,
    };
}
